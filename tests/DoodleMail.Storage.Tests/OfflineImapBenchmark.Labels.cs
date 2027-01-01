// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		readonly record struct LabelInput (Input Item, string Remote, string[] Labels);
		readonly record struct LabelTarget (Guid Hit, Guid Member, int Folder, uint Validity, uint Uid, MessageFlags Flags);
		const MessageFlags SharedFlags = MessageFlags.Seen | MessageFlags.Flagged;

		/// <summary>
		/// Compares two disposable candidate stores with 250,000 Inbox messages and 50,000 Projects placements.
		/// </summary>
		/// <remarks>
		/// Each database represents one account. A fixed Gmail snapshot supplies complete label observations;
		/// subsequent transactions model confirmed changes, not remote STORE, conflicts or journal replay.
		/// </remarks>
		[Test, Explicit ("Measures shared Gmail state and cross-label search for #67.")]
		public Task CandidateLabels ()
		{
			return CompareLabelsAsync (250000);
		}

		/// <summary>
		/// Checks shared state, scoped paging, label removal and independent IMAP copies on small databases.
		/// </summary>
		[Test, Explicit ("Checks the label comparison without estimating performance.")]
		public Task SmokeLabels ()
		{
			return CompareLabelsAsync (2000);
		}

		static async Task<(LabelInput[] Rows, byte[] Original)> CaptureLabelsAsync (int count, CancellationToken token, MultipartPeer? multipart = null)
		{
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var server = new Server (count, objectId: false) { Gmail = true, Multipart = multipart };
			var request = CandidateRequest (MessageSummaryItems.GMailMessageId | MessageSummaryItems.GMailThreadId | MessageSummaryItems.GMailLabels);
			var rows = new List<LabelInput> (count + count / 5);
			using var original = new MemoryStream ();

			listener.Start ();
			var peer = server.ServeAsync (listener, token);

			try {
				using var client = new ImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				Assert.That (client.Capabilities.Contains (ImapCapability.GMailExt1), Is.True);
				var folders = await client.GetFoldersAsync (client.PersonalNamespaces[0], cancellationToken: token);

				for (int i = 0; i < 2; i++) {
					var folder = folders.Single (folder => folder.FullName == (i == 0 ? "INBOX" : "Projects"));

					await folder.OpenAsync (FolderAccess.ReadOnly, token);
					Assert.That (folder.UidValidity, Is.EqualTo (Validity + i));
					Assert.That (folder.Count, Is.EqualTo (i == 0 ? count : count / 5));
					foreach (var batch in Enumerable.Range (1, folder.Count).Select (id => new UniqueId (folder.UidValidity, (uint) id)).Chunk (1024)) {
						var summaries = await folder.FetchAsync (batch, request, token);

						if (!summaries.Select (row => row.UniqueId).SequenceEqual (batch))
							throw new InvalidDataException ("Incomplete label inventory.");

						foreach (var summary in summaries) {
							if (summary.GMailMessageId is not ulong id || summary.GMailThreadId is not ulong thread || summary.GMailLabels == null)
								throw new InvalidDataException ("Missing Gmail identity or label coverage.");

							var item = Capture (summary, i);
							var row = item.Row with { Thread = thread.ToString (CultureInfo.InvariantCulture) };

							rows.Add (new LabelInput (item with { Row = row }, id.ToString ("X16", CultureInfo.InvariantCulture), summary.GMailLabels.ToArray ()));
						}
					}

					using var stream = await folder.GetStreamAsync (new UniqueId (folder.UidValidity, i == 0 ? 100u : 20u), token);

					if (i == 0) {
						await stream.CopyToAsync (original, token);
					} else {
						using var copy = new MemoryStream ();

						await stream.CopyToAsync (copy, token);
						Assert.That (copy.ToArray (), Is.EqualTo (original.ToArray ()));
					}
				}
				await client.DisconnectAsync (true, token);
				return (rows.ToArray (), original.ToArray ());
			} finally {
				await peer;
			}
		}

		const string LabelIndexes = """
			CREATE INDEX by_owner ON documents(owner);
			CREATE INDEX by_label ON labels(name,owner);
			""";

		static void CreateLabelStore (SqliteConnection db, Layout layout, Guid[] folders, bool deferIndexes = false)
		{
			CreateCandidate (db, layout, folders, sharedState: true, deferIndexes: deferIndexes);
			using var cmd = db.CreateCommand ();

			// The JSON control keeps one searchable document per placement. Split shares a document.
			// Both bind documents to the same kind of account-local, provider-backed flag owner.
			cmd.CommandText = $"""
				UPDATE folders SET validity={Validity + 1} WHERE id=1;
				CREATE TABLE gmail (id INTEGER PRIMARY KEY, remote TEXT NOT NULL UNIQUE,
					logical TEXT NOT NULL UNIQUE, flags INTEGER NOT NULL);
				CREATE TABLE documents (message INTEGER PRIMARY KEY REFERENCES messages ON DELETE CASCADE,
					owner INTEGER NOT NULL REFERENCES gmail);
				CREATE TABLE labels (owner INTEGER NOT NULL REFERENCES gmail, name TEXT NOT NULL,
					PRIMARY KEY(owner,name)) WITHOUT ROWID;
				{(deferIndexes ? string.Empty : LabelIndexes)}
				CREATE TABLE originals (owner INTEGER PRIMARY KEY REFERENCES gmail, content BLOB NOT NULL);
				CREATE VIEW targets AS SELECT coalesce(g.logical,p.member) AS hit,p.member,p.folder,f.validity,p.uid,
					p.flags | coalesce(g.flags,0) AS flags,p.message,g.id AS owner
					FROM members p JOIN folders f ON f.id=p.folder
					LEFT JOIN documents d ON d.message=p.message LEFT JOIN gmail g ON g.id=d.owner;
				""";
			cmd.ExecuteNonQuery ();
		}

		static void InsertLabels (SqliteConnection db, Layout layout, ArraySegment<LabelInput> batch)
		{
			using var tx = db.BeginTransaction ();

			InsertLabels (tx, layout, batch);
			tx.Commit ();
		}

		static void InsertLabels (SqliteTransaction tx, Layout layout, ArraySegment<LabelInput> batch)
		{
			var db = tx.Connection!;
			using var bind = db.CreateCommand ();
			using var link = db.CreateCommand ();
			using var label = db.CreateCommand ();
			var resolved = new Input[batch.Count];
			var owners = new long[batch.Count];

			bind.Transaction = link.Transaction = label.Transaction = tx;
			bind.CommandText = """
				INSERT INTO gmail(remote,logical,flags) VALUES($remote,$logical,$flags) ON CONFLICT(remote) DO NOTHING;
				SELECT id,logical FROM gmail WHERE remote=$remote
				""";
			var remote = bind.Parameters.Add ("$remote", SqliteType.Text);
			var logical = bind.Parameters.Add ("$logical", SqliteType.Text);
			var flags = bind.Parameters.Add ("$flags", SqliteType.Integer);

			for (int i = 0; i < batch.Count; i++) {
				var item = batch[i].Item;
				var row = item.Row;

				remote.Value = batch[i].Remote;
				logical.Value = row.LogicalId;
				flags.Value = (int) (row.Flags & SharedFlags);
				using var reader = bind.ExecuteReader ();

				if (!reader.Read ())
					throw new InvalidDataException ("Gmail ID was not bound.");
				owners[i] = reader.GetInt64 (0);
				resolved[i] = item with { Row = row with { LogicalId = reader.GetGuid (1), Flags = row.Flags & ~SharedFlags } };
			}

			InsertInputs (tx, layout, new ArraySegment<Input> (resolved));
			link.CommandText = """
				INSERT INTO documents SELECT id,$owner FROM messages WHERE source=$source ON CONFLICT(message) DO NOTHING
				""";
			label.CommandText = "INSERT INTO labels VALUES($owner,$name) ON CONFLICT(owner,name) DO NOTHING";
			var document = link.Parameters.Add ("$source", SqliteType.Text);
			var owner = link.Parameters.Add ("$owner", SqliteType.Integer);
			var assignment = label.Parameters.Add ("$owner", SqliteType.Integer);
			var name = label.Parameters.Add ("$name", SqliteType.Text);

			for (int i = 0; i < batch.Count; i++) {
				var row = resolved[i].Row;

				document.Value = layout == Layout.Split ? row.LogicalId : row.Key;
				owner.Value = assignment.Value = owners[i];
				link.ExecuteNonQuery ();
				foreach (var value in batch[i].Labels) {
					name.Value = value;
					label.ExecuteNonQuery ();
				}
			}
		}

		static LabelTarget[] SearchLabels (SqliteConnection db, bool projectsOnly = false, int limit = -1, int offset = 0)
		{
			using var cmd = db.CreateCommand ();
			var targets = new List<LabelTarget> ();

			cmd.CommandText = $"""
				WITH matches AS MATERIALIZED (
					SELECT t.hit,t.member,t.folder,t.validity,t.uid,t.flags,m.ticks
					FROM terms CROSS JOIN messages m ON m.id=terms.rowid CROSS JOIN targets t ON t.message=m.id
					WHERE terms MATCH 'subject:"INVOICE"' AND instr(upper(m.subject),'INVOICE')>0
					AND t.folder {(projectsOnly ? "=1" : "IN (0,1)")}
				), page AS (
					SELECT hit,max(ticks) AS newest FROM matches GROUP BY hit
					ORDER BY newest DESC,hit LIMIT $limit OFFSET $offset
				)
				SELECT p.hit,m.member,m.folder,m.validity,m.uid,m.flags FROM page p JOIN matches m ON m.hit=p.hit
				ORDER BY p.newest DESC,p.hit,m.folder,m.uid
				""";
			cmd.Parameters.AddWithValue ("$limit", limit);
			cmd.Parameters.AddWithValue ("$offset", offset);
			using var reader = cmd.ExecuteReader ();

			while (reader.Read ())
				targets.Add (new LabelTarget (reader.GetGuid (0), reader.GetGuid (1), reader.GetInt32 (2),
					(uint) reader.GetInt64 (3), (uint) reader.GetInt64 (4), (MessageFlags) reader.GetInt32 (5)));

			return targets.ToArray ();
		}

		static LabelTarget[] ExpectedInvoices (LabelInput[] rows, int count, MessageFlags flags)
		{
			var targets = new List<LabelTarget> ();

			for (int uid = count; uid >= 100; uid -= 100) {
				var inbox = rows[uid - 1].Item.Row;
				var project = rows[count + uid / 5 - 1].Item.Row;

				targets.Add (new LabelTarget (inbox.LogicalId, inbox.Key, 0, Validity, (uint) uid, flags));
				targets.Add (new LabelTarget (inbox.LogicalId, project.Key, 1, Validity + 1, (uint) uid / 5, flags));
			}

			return targets.ToArray ();
		}

		static void MeasureLabelPages (SqliteConnection db, int size, LabelTarget[] expected)
		{
			var samples = new List<double> ();

			for (int i = 0; i < 21; i++) {
				long start = Stopwatch.GetTimestamp ();
				var page = SearchLabels (db, limit: size);

				samples.Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
				Assert.That (page, Is.EqualTo (expected));
			}
			ReportLatency ($"Warm first {size} combined invoice hits", samples);
		}

		static void EditSharedState (SqliteConnection db, WalMeter meter, string operation, string sql, LabelTarget[] selected, bool repeat = false)
		{
			long before = Scalar (db, "SELECT total_changes()");
			using var cmd = db.CreateCommand ();

			cmd.CommandText = sql;
			var hit = cmd.Parameters.Add ("$hit", SqliteType.Text);

			meter.Start ();
			using (var tx = db.BeginTransaction ()) {
				cmd.Transaction = tx;
				foreach (var target in selected) {
					hit.Value = target.Hit;
					cmd.ExecuteNonQuery ();
				}
				tx.Commit ();
			}
			meter.Report (operation);
			Assert.That (Scalar (db, "SELECT total_changes()") - before, Is.EqualTo (repeat ? 0 : selected.Length));
			Assert.That (Scalar (db, "SELECT count(*) FROM dirty"), Is.Zero);
		}

		static void RemoveProjects (SqliteConnection db, Layout layout, IEnumerable<LabelTarget> targets)
		{
			using var tx = db.BeginTransaction ();
			using var remove = db.CreateCommand ();
			using var unlink = db.CreateCommand ();

			remove.Transaction = unlink.Transaction = tx;
			remove.CommandText = """
				DELETE FROM labels WHERE name='Projects' AND owner=(
					SELECT owner FROM targets WHERE member=$key AND hit=$hit AND folder=1 AND validity=$validity AND uid=$uid)
				""";
			unlink.CommandText = layout == Layout.Split ? "DELETE FROM members WHERE member=$key" : "DELETE FROM entries WHERE member=$key";
			var key = remove.Parameters.Add ("$key", SqliteType.Text);
			var hit = remove.Parameters.Add ("$hit", SqliteType.Text);
			var validity = remove.Parameters.Add ("$validity", SqliteType.Integer);
			var uid = remove.Parameters.Add ("$uid", SqliteType.Integer);
			var member = unlink.Parameters.Add ("$key", SqliteType.Text);

			foreach (var target in targets) {
				key.Value = member.Value = target.Member;
				hit.Value = target.Hit;
				validity.Value = target.Validity;
				uid.Value = target.Uid;

				if (target.Folder != 1 || remove.ExecuteNonQuery () != 1 || unlink.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("The Projects membership is stale.");
			}
			tx.Commit ();
		}

		static void MeasureLabels (SqliteConnection db, Layout layout, WalMeter meter, LabelInput[] rows, int count, byte[] original)
		{
			var expected = ExpectedInvoices (rows, count, MessageFlags.None);
			int size = Math.Min (PageSize, count / 200);
			using var save = db.CreateCommand ();

			save.CommandText = "INSERT INTO originals SELECT owner,$content FROM targets WHERE folder=1 AND uid=20";
			save.Parameters.AddWithValue ("$content", original);
			Assert.That (save.ExecuteNonQuery (), Is.EqualTo (1));

			meter.Start ();
			var first = SearchLabels (db, limit: size);
			meter.Report ($"First {size} combined invoice hits");
			Assert.That (first, Is.EqualTo (expected.Take (size * 2)));
			Assert.That (SearchLabels (db, limit: size, offset: size), Is.EqualTo (expected.Skip (size * 2).Take (size * 2)));
			MeasureLabelPages (db, size, first);

			meter.Start ();
			var all = SearchLabels (db);
			meter.Report ("All combined invoices");
			Assert.That (all.SequenceEqual (expected), Is.True);

			// The SQL page expands each hit back to its matching action targets. Select the
			// applicable membership from each result rather than acting on every placement.
			var hits = all.GroupBy (target => target.Hit).ToArray ();
			var inbox = hits.Select (hit => hit.Single (target => target.Folder == 0)).ToArray ();

			Assert.That (hits, Has.Length.EqualTo (count / 100));
			Assert.That (rows[99].Item.Row.MessageId, Is.EqualTo (rows[199].Item.Row.MessageId));
			meter.Start ();
			var projects = SearchLabels (db, projectsOnly: true);
			meter.Report ("Projects invoices only");
			Assert.That (projects.SequenceEqual (hits.Select (hit => hit.Single (target => target.Folder == 1))), Is.True);

			string read = $"UPDATE gmail SET flags=flags|{(int) MessageFlags.Seen} WHERE logical=$hit AND (flags & {(int) MessageFlags.Seen})=0";
			string star = $"UPDATE gmail SET flags=flags|{(int) MessageFlags.Flagged} WHERE logical=$hit AND (flags & {(int) MessageFlags.Flagged})=0";

			EditSharedState (db, meter, "Mark read via Projects", read, projects);
			meter.Start ();
			var seen = SearchLabels (db);
			meter.Report ("First combined search after read");
			Assert.That (seen.SequenceEqual (ExpectedInvoices (rows, count, MessageFlags.Seen)), Is.True);
			meter.Start ();
			UpdateOrdering (db);
			var sorted = ReadKeys (db, $"SELECT member FROM ordering WHERE folder=0 ORDER BY subject,uid LIMIT {PageSize}");
			meter.Report ("First subject page after read");
			Assert.That (sorted, Is.EqualTo (rows.Take (count).OrderBy (row => row.Item.Row.Subject, StringComparer.OrdinalIgnoreCase)
				.Take (PageSize).Select (row => row.Item.Row.Key)));
			EditSharedState (db, meter, "Repeat read via Inbox", read, inbox, repeat: true);
			EditSharedState (db, meter, "Star via Inbox", star, inbox);
			Assert.That (SearchLabels (db).SequenceEqual (ExpectedInvoices (rows, count, SharedFlags)), Is.True);
			Assert.That (Scalar (db, $"""
				SELECT count(*) FROM display WHERE ((folder=0 AND uid=100) OR (folder=1 AND uid=20)) AND flags={(int) SharedFlags}
				"""), Is.EqualTo (2));
			Assert.That (Scalar (db, $"""
				SELECT count(*) FROM inputs WHERE message_id='m100@example.test' AND status={(int) ConversationStatus.Flagged}
				"""), Is.EqualTo (4));

			const string add = "INSERT INTO labels SELECT id,'review' FROM gmail WHERE logical=$hit ON CONFLICT(owner,name) DO NOTHING";
			const string lookup = "SELECT logical FROM labels JOIN gmail ON gmail.id=labels.owner WHERE name='review'";
			const string remove = "DELETE FROM labels WHERE owner=(SELECT id FROM gmail WHERE logical=$hit) AND name='review'";

			EditSharedState (db, meter, "Assign review without a synchronized folder", add, projects);
			meter.Start ();
			var review = ReadKeys (db, lookup);
			meter.Report ("Lookup review");
			Assert.That (review, Is.EquivalentTo (inbox.Select (target => target.Hit)));
			Assert.That (Scalar (db, "SELECT count(*) FROM members"), Is.EqualTo (rows.Length));
			EditSharedState (db, meter, "Repeat assignment", add, inbox, repeat: true);
			EditSharedState (db, meter, "Remove review", remove, inbox);
			Assert.That (ReadKeys (db, lookup), Is.Empty);

			meter.Start ();
			RemoveProjects (db, layout, projects);
			meter.Report ("Remove Projects and retire its matching memberships");
			Assert.That (Scalar (db, "SELECT count(*) FROM dirty"), Is.EqualTo (projects.Length));
			meter.Start ();
			var survivors = SearchLabels (db);
			meter.Report ("First combined search after removal");
			Assert.That (survivors.SequenceEqual (ExpectedInvoices (rows, count, SharedFlags).Where (target => target.Folder == 0)), Is.True);
			meter.Start ();
			UpdateOrdering (db);
			meter.Report ("Refresh subject order after removal");
			Assert.That (Scalar (db, "SELECT count(*) FROM ordering"), Is.EqualTo (rows.Length - projects.Length));
		}

		static void CheckLabelRemoval (SqliteConnection db, Layout layout, LabelInput[] rows, int count, byte[] original)
		{
			using var read = db.CreateCommand ();

			read.CommandText = "SELECT content FROM originals JOIN targets USING(owner) WHERE folder=0 AND uid=100";
			Assert.That (read.ExecuteScalar (), Is.EqualTo (original));
			Assert.That (SearchLabels (db, projectsOnly: true), Is.Empty);
			Assert.That (Scalar (db, "SELECT count(*) FROM labels WHERE name='Later'"), Is.EqualTo (count / 10));
			Assert.That (Scalar (db, "SELECT count(*) FROM labels WHERE name='Projects'"), Is.EqualTo (count / 5 - count / 100));

			// The provider ID survives. Re-adding a label supplies a new locator, not a new message
			// or permission to apply an old command to its replacement.
			var old = rows[count + 19];
			var row = old.Item.Row with { Key = Guid.NewGuid (), Uid = (uint) count / 5 + 1, Flags = SharedFlags };
			var restored = old with { Item = old.Item with { Row = row } };
			var retired = ExpectedInvoices (rows, count, SharedFlags)[^1];

			InsertLabels (db, layout, new ArraySegment<LabelInput> ([restored]));
			Assert.Throws<InvalidOperationException> (() => RemoveProjects (db, layout, [retired]));
			Assert.That (SearchLabels (db, projectsOnly: true).Single (), Is.EqualTo (retired with { Member = row.Key, Uid = row.Uid }));
			Assert.That (Scalar (db, "SELECT count(*) FROM gmail"), Is.EqualTo (count));
			Assert.That (Scalar (db, "SELECT count(*) FROM pragma_foreign_key_check"), Is.Zero);
		}

		static void CheckIndependentCopies (string path, Layout layout, Input original)
		{
			using var db = OpenCandidate (path);
			var copy = original with { Row = original.Row with { Key = Guid.NewGuid (), Folder = 1, Uid = 20 } };
			var delivery = copy with { Row = copy.Row with { Key = Guid.NewGuid (), LogicalId = Guid.NewGuid (), Uid = 21 } };
			Input[] items = [original, copy, delivery];

			CreateLabelStore (db, layout, [Guid.NewGuid (), Guid.NewGuid (), Guid.NewGuid ()]);
			InsertInputs (db, layout, new ArraySegment<Input> (items));
			ApplyPatch (db, layout, new ArraySegment<Input> (items, 1, 1), Patch.Flags, (int) SharedFlags);

			var hits = SearchLabels (db);

			Assert.That (hits.Select (target => target.Hit), Is.EquivalentTo (items.Select (item => item.Row.Key)));
			Assert.That (hits.Single (target => target.Member == copy.Row.Key).Flags, Is.EqualTo (SharedFlags));
			Assert.That (hits.Where (target => target.Member != copy.Row.Key).Select (target => target.Flags), Is.All.EqualTo (MessageFlags.None));
			Assert.That (Scalar (db, "SELECT count(*) FROM messages"), Is.EqualTo (layout == Layout.Split ? 2 : 3));
		}

		static void SeedLabelStore (SqliteConnection db, Layout layout, Guid[] folders, WalMeter meter, LabelInput[] rows, int count, CancellationToken token)
		{
			meter.Start ();
			CreateLabelStore (db, layout, folders);
			for (int start = 0; start < rows.Length; start += 200) {
				token.ThrowIfCancellationRequested ();
				InsertLabels (db, layout, new ArraySegment<LabelInput> (rows, start, 200));
				if (start + 200 == count) {
					meter.Report ("Inbox");
					meter.Start ();
				}
			}
			meter.Report ("Add Projects");
		}

		static async Task CompareLabelsAsync (int count)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (1));
			var (rows, original) = await CaptureLabelsAsync (count, stop.Token);
			var directory = Directory.CreateTempSubdirectory ("doodlemail-labels-");
			Guid[] folders = [Guid.NewGuid (), Guid.NewGuid (), Guid.NewGuid ()];

			try {
				foreach (var layout in new[] { Layout.Selective, Layout.Split }) {
					var path = directory.CreateSubdirectory (layout.ToString ()).FullName;
					using var meter = new WalMeter (path);

					TestContext.Progress.WriteLine ($"{layout}: {count} messages, {rows.Length} memberships, WAL/FULL");
					using (var db = OpenCandidate (path)) {
						SeedLabelStore (db, layout, folders, meter, rows, count, stop.Token);
						Assert.That (Scalar (db, "SELECT count(*) FROM gmail"), Is.EqualTo (count));
						Assert.That (Scalar (db, "SELECT count(*) FROM gmail WHERE remote='FFFFFFFFFFFFFFFF'"), Is.EqualTo (1));
						Assert.That (Scalar (db, "SELECT count(*) FROM documents"), Is.EqualTo (layout == Layout.Split ? count : rows.Length));
						Assert.That (Scalar (db, "SELECT count(*) FROM labels WHERE name='Later'"), Is.EqualTo (count / 10));
						Assert.That (Scalar (db, "SELECT count(*) FROM targets WHERE owner IS NOT NULL"), Is.EqualTo (rows.Length));
						meter.Start ();
						UpdateOrdering (db);
						meter.Report ("Build subject order");
						MeasureLabels (db, layout, meter, rows, count, original);
					}
					await ReportIndexSizesAsync (path);
					using var reopened = OpenCandidate (path);

					CheckLabelRemoval (reopened, layout, rows, count, original);
					CheckIndependentCopies (directory.CreateSubdirectory ($"{layout}-plain").FullName, layout, rows[99].Item);
				}
			} finally {
				directory.Delete (true);
			}
		}
	}
}
