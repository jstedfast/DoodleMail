// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Replays the same parsed plain IMAP input against three disposable storage layouts.
		/// </summary>
		/// <remarks>
		/// Measures storage and index work, not protocol traffic, journal replay or migration.
		/// The JSON control models unconditional projection replacement, not the full MailKit implementation.
		/// </remarks>
		[Test, Explicit ("Compares storage write amplification and deferred index work with 250,000 messages.")]
		public Task CandidateLayouts ()
		{
			return CompareLayoutsAsync (250000);
		}

		/// <summary>
		/// Checks identical membership, query, coverage and thread results on small disposable databases.
		/// </summary>
		[Test, Explicit ("Checks the storage comparison harness without estimating performance.")]
		public Task SmokeLayouts ()
		{
			return CompareLayoutsAsync (2000);
		}

		static Input Capture (IMessageSummary summary, int folder)
		{
			if (summary.Envelope is not { MessageId: { } mid, Subject: { } subject, Date: { } date } envelope ||
				summary.Flags == null || summary.InternalDate == null || summary.Size == null || summary.Body == null ||
				summary.References == null || summary.Headers == null || summary.PreviewText == null)
				throw new InvalidDataException ("The comparison requires complete synthetic summaries.");

			var row = new BaseRow (Guid.NewGuid (), Guid.NewGuid (), folder, summary.UniqueId.Id, summary.Flags.Value, subject,
				envelope.From.ToString (), envelope.To.ToString (), date.UtcTicks, summary.InternalDate.Value.UtcTicks,
				mid, summary.References.ToArray (), envelope.InReplyTo, summary.ThreadId, summary.Size.Value,
				summary.Body.ToString (), VisibleAttachments.Names (summary.Body).Any ());
			var values = summary.Headers.Where (header => header.Id is HeaderId.ListId or HeaderId.ListUnsubscribe)
				.GroupBy (header => header.Field.ToUpperInvariant ()).ToDictionary (group => group.Key, group => group.Select (h => h.Value).ToArray ());

			// A complete result for the two requested names may have no occurrences.
			return new Input (row, JsonSerializer.Serialize (values), ListUnsubscribe.ReadListId (summary.Headers), summary.PreviewText);
		}

		static FetchRequest CandidateRequest (MessageSummaryItems extra)
		{
			return new FetchRequest (MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Envelope |
				MessageSummaryItems.InternalDate | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure |
				MessageSummaryItems.References | MessageSummaryItems.PreviewText | extra, new[] { "List-Id", "List-Unsubscribe" });
		}

		static async Task<Input[]> CaptureInputsAsync (string directory, int count, CancellationToken token, List<SortRow>? orders = null)
		{
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var server = new Server (count, objectId: false) { VarySortFields = orders != null };
			var request = CandidateRequest (MessageSummaryItems.None);
			var inputs = new List<Input> (count + 202);

			listener.Start ();
			var peer = server.ServeAsync (listener, token);
			try {
				using var client = new ImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				Assert.That (client.Capabilities.Contains (ImapCapability.ObjectID), Is.False);
				var folders = await client.GetFoldersAsync (client.PersonalNamespaces[0], cancellationToken: token);
				string[] names = ["INBOX", "Projects", "Sent"];

				for (int i = 0; i < names.Length; i++) {
					var folder = folders.Single (folder => folder.FullName == names[i]);

					await folder.OpenAsync (FolderAccess.ReadOnly, token);
					Assert.That (folder.UidValidity, Is.EqualTo (Validity));
					foreach (var batch in Enumerable.Range (1, i == 0 ? count : 1).Select (id => new UniqueId (Validity, (uint) id)).Chunk (1024)) {
						var rows = await folder.FetchAsync (batch, request, token);

						if (!rows.Select (row => row.UniqueId).SequenceEqual (batch))
							throw new InvalidDataException ("The peer did not return the ordered benchmark inventory.");

						foreach (var row in rows) {
							var item = Capture (row, i);

							inputs.Add (item);
							orders?.Add (CaptureSortRow (item.Row, row));
						}
					}
				}

				await client.Inbox.OpenAsync (FolderAccess.ReadOnly, token);
				foreach (var item in inputs.GetRange (count - 8, 8)) {
					using var stream = await client.Inbox.GetStreamAsync (new UniqueId (Validity, item.Row.Uid), token);
					using var file = File.Create (Path.Combine (directory, $"{item.Row.Key:N}.eml"));

					await stream.CopyToAsync (file, token);
				}

				server.Arrivals = 200;
				await client.NoOpAsync (token);
				var arrivals = Enumerable.Range (count + 1, 200).Select (id => new UniqueId (Validity, (uint) id)).ToArray ();
				var added = await client.Inbox.FetchAsync (arrivals, request, token);

				Assert.That (added.Select (row => row.UniqueId), Is.EqualTo (arrivals));
				foreach (var row in added) {
					var item = Capture (row, 0);

					inputs.Add (item);
					orders?.Add (CaptureSortRow (item.Row, row));
				}
				await client.DisconnectAsync (true, token);
				return inputs.ToArray ();
			} finally {
				await peer;
			}
		}

		static async Task CompareLayoutsAsync (int count)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (2));
			var directory = Directory.CreateTempSubdirectory ("doodlemail-layouts-");
			Guid[] folders = [Guid.NewGuid (), Guid.NewGuid (), Guid.NewGuid ()];

			try {
				var inputs = await CaptureInputsAsync (directory.FullName, count, stop.Token);
				var expected = inputs.Take (count).OrderBy (item => item.Row.Subject, StringComparer.OrdinalIgnoreCase)
					.ThenBy (item => item.Row.Uid).Select (item => item.Row.Key).ToArray ();

				TestContext.Progress.WriteLine ($"{count} plain IMAP messages, WAL/FULL");
				foreach (var layout in Enum.GetValues<Layout> ()) {
					var path = directory.CreateSubdirectory (layout.ToString ()).FullName;

					TestContext.Progress.WriteLine ($"Layout: {layout}");
					using var meter = new WalMeter (path);

					meter.Start ();
					using (var writer = OpenCandidate (path)) {
						CreateCandidate (writer, layout, folders);
						for (int start = 0; start < count; start += 200) {
							stop.Token.ThrowIfCancellationRequested ();
							InsertInputs (writer, layout, new ArraySegment<Input> (inputs, start, 200));
						}
						InsertInputs (writer, layout, new ArraySegment<Input> (inputs, count, 2));
					}
					meter.Report ("Initial storage");

					meter.Start ();
					using (var db = OpenCandidate (path)) {
						ReadVisible (db, inputs, count - PageSize);
						meter.Report ("Reopen + visible page");
						TestContext.Progress.WriteLine ($"SQLite {db.ServerVersion}");
						await MeasureUpdatesAsync (db, meter, layout, inputs, count, expected, path, directory.FullName, stop.Token);
						MeasureThreadInputs (db, folders, inputs, count, stop.Token);
						MeasureChurn (db, meter, layout, inputs, count);
					}
					await ReportIndexSizesAsync (path);
					using var reopened = OpenCandidate (path);

					VerifyChanges (reopened, layout, folders, inputs, count);
				}
			} finally {
				directory.Delete (true);
			}
		}

		static long Scalar (SqliteConnection db, string sql)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = sql;
			return (long) (cmd.ExecuteScalar () ?? throw new InvalidDataException ("Missing benchmark result."));
		}

		static Guid[] ReadKeys (SqliteConnection db, string sql)
		{
			using var cmd = db.CreateCommand ();
			var keys = new List<Guid> ();

			cmd.CommandText = sql;
			using var reader = cmd.ExecuteReader ();

			while (reader.Read ())
				keys.Add (reader.GetGuid (0));

			return keys.ToArray ();
		}

		static readonly string DirtyOrderRows = $"""
			SELECT p.member,p.folder,m.subject,p.uid FROM dirty d
			CROSS JOIN members p ON p.member=d.member JOIN messages m ON m.id=p.message
			WHERE (p.flags & {(int) MessageFlags.Deleted})=0
			""";

		static void UpdateOrdering (SqliteConnection db)
		{
			if (Scalar (db, "SELECT EXISTS(SELECT 1 FROM dirty)") == 0)
				return;

			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = $"""
				DELETE FROM ordering WHERE member IN (SELECT member FROM dirty);
				INSERT INTO ordering {DirtyOrderRows};
				DELETE FROM dirty;
				""";
			cmd.ExecuteNonQuery ();
			tx.Commit ();
		}

		static Guid[] FindInvoices (SqliteConnection db)
		{
			return ReadKeys (db, $"""
				SELECT p.member FROM terms CROSS JOIN messages m ON m.id=terms.rowid
				CROSS JOIN members p ON p.message=m.id WHERE terms MATCH 'subject:"INVOICE"'
				AND instr(upper(m.subject),'INVOICE')>0 AND p.folder=0 AND (p.flags & {(int) MessageFlags.Deleted})=0
				ORDER BY p.uid
				""");
		}

		static void MeasureIndexes (SqliteConnection db, WalMeter meter, string label, Guid[] invoices, Guid[] expected)
		{
			meter.Start ();
			var matches = FindInvoices (db);
			meter.Report ($"Search: {label}");
			Assert.That (matches.SequenceEqual (invoices), Is.True, "Invoice membership or order changed.");

			meter.Start ();
			UpdateOrdering (db);
			var ordered = ReadKeys (db, "SELECT member FROM ordering WHERE folder=0 ORDER BY subject,uid");
			meter.Report ($"Sort: {label}");
			Assert.That (ordered.SequenceEqual (expected), Is.True, "Incorrect subject order.");
		}

		static void ReadVisible (SqliteConnection db, Input[] inputs, int start)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"""
				SELECT member,uid,flags,message_id,subject,author,ticks,preview FROM display
				WHERE folder=0 AND uid>$start ORDER BY uid LIMIT {PageSize}
				""";
			cmd.Parameters.AddWithValue ("$start", start);
			using var reader = cmd.ExecuteReader ();
			int i = start;

			while (reader.Read ()) {
				var item = inputs[i++];
				var row = item.Row;

				if (reader.GetGuid (0) != row.Key || reader.GetInt64 (1) != row.Uid || reader.GetInt32 (2) != (int) row.Flags ||
					reader.GetString (3) != row.MessageId || reader.GetString (4) != row.Subject || reader.GetString (5) != row.Author ||
					reader.GetInt64 (6) != row.Ticks || (!reader.IsDBNull (7) && reader.GetString (7) != item.Preview))
					throw new InvalidDataException ("The display page does not match its captured UID range.");
			}
			if (i != start + PageSize)
				throw new InvalidDataException ("Incomplete visible page.");
		}

		static void OpenOriginal (SqliteConnection db, string directory, BaseRow row)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT message_id FROM display WHERE member=$key AND folder=0 AND uid=$uid";
			cmd.Parameters.AddWithValue ("$key", row.Key);
			cmd.Parameters.AddWithValue ("$uid", row.Uid);
			var mid = cmd.ExecuteScalar () as string;
			using var stream = File.OpenRead (Path.Combine (directory, $"{row.Key:N}.eml"));
			using var message = MimeMessage.Load (stream);

			if (mid != row.MessageId || message.MessageId != mid)
				throw new InvalidDataException ("Original does not belong to the selected membership.");
		}

		static async Task MeasureUpdatesAsync (SqliteConnection db, WalMeter meter, Layout layout, Input[] inputs,
			int count, Guid[] expected, string path, string directory, CancellationToken token)
		{
			var invoices = inputs.Take (count).Where (item => item.Row.Subject.StartsWith ("Invoice", StringComparison.Ordinal))
				.Select (item => item.Row.Key).ToArray ();
			var list = inputs.Take (count).Where (item => item.ListId == "updates.example.test").Select (item => item.Row.Key).ToArray ();

			MeasureIndexes (db, meter, "first", invoices, expected);
			MeasureIndexes (db, meter, "warm", invoices, expected);
			Assert.That (Scalar (db, "SELECT count(*) FROM lists WHERE folder=0"), Is.Zero);
			meter.Start ();
			for (int start = 0; start < count; start += 200) {
				token.ThrowIfCancellationRequested ();
				ApplyPatch (db, layout, new ArraySegment<Input> (inputs, start, 200), Patch.Headers);
			}
			meter.Report ("List headers + index");
			Assert.That (Scalar (db, "SELECT count(*) FROM dirty"), Is.EqualTo (layout == Layout.Rewrite ? count : 0));
			meter.Start ();
			var covered = Scalar (db, "SELECT count(*) FROM lists WHERE folder=0");
			meter.Report ("Header coverage");
			Assert.That (covered, Is.EqualTo (count));
			meter.Start ();
			var matches = ReadKeys (db, "SELECT member FROM lists WHERE folder=0 AND list_id='updates.example.test' ORDER BY uid");
			meter.Report ("List lookup");
			Assert.That (matches.Length, Is.EqualTo (count / 20));
			Assert.That (matches.SequenceEqual (list), Is.True);
			MeasureIndexes (db, meter, "after headers", invoices, expected);

			await MeasureCandidatePreviewsAsync (db, meter, layout, inputs, count, path, directory, token);
			Assert.That (Scalar (db, "SELECT count(*) FROM dirty"), Is.EqualTo (layout == Layout.Rewrite ? count : 0));
			Assert.That (Scalar (db, "SELECT count(preview) FROM display WHERE folder=0"), Is.EqualTo (count));
			MeasureIndexes (db, meter, "after previews", invoices, expected);

			if (layout != Layout.Rewrite) {
				var batch = new ArraySegment<Input> (inputs, 0, 200);
				long changes = Scalar (db, "SELECT total_changes()");

				ApplyPatch (db, layout, batch, Patch.Headers);
				ApplyPatch (db, layout, batch, Patch.Preview);
				Assert.That (Scalar (db, "SELECT total_changes()"), Is.EqualTo (changes), "Repeated enrichment rewrote cached data.");
			}

			var selection = new ArraySegment<Input> (inputs, 0, count / 100);
			foreach (var (label, seen) in new[] { ("read", true), ("repeat read", true), ("unread", false) }) {
				long changes = Scalar (db, "SELECT total_changes()");

				meter.Start ();
				ApplyPatch (db, layout, selection, Patch.Flags, seen ? (int) MessageFlags.Seen : 0);
				meter.Report ($"Flags: {label}");
				long writes = Scalar (db, "SELECT total_changes()") - changes;
				long dirty = Scalar (db, "SELECT count(*) FROM dirty");

				TestContext.Progress.WriteLine ($"Changed rows including triggers={writes}, pending sort keys={dirty}");
				Assert.That (dirty, Is.EqualTo (layout == Layout.Rewrite ? selection.Count : 0));
				if (layout != Layout.Rewrite)
					Assert.That (writes, Is.EqualTo (label == "repeat read" ? 0 : selection.Count * (layout == Layout.Split ? 1 : 2)));
				MeasureIndexes (db, meter, $"after {label}", invoices, expected);
				Assert.That (Scalar (db, $"""
					SELECT count(*) FROM inputs WHERE folder=(SELECT stable FROM folders WHERE id=0)
					AND uid<={selection.Count} AND (status & {(int) ConversationStatus.Unread})=0
					"""),
					Is.EqualTo (seen ? selection.Count : 0));
				Assert.That (Scalar (db, "SELECT status FROM inputs WHERE folder=(SELECT stable FROM folders WHERE id=1)"), Is.Zero);
			}
		}

		static async Task MeasureCandidatePreviewsAsync (SqliteConnection db, WalMeter meter, Layout layout, Input[] inputs,
			int count, string path, string directory, CancellationToken token)
		{
			using var foreground = OpenCandidate (path);
			var pages = new List<double> ();
			var opens = new List<double> ();

			meter.Start ();
			var sync = Task.Run (() => {
				for (int start = 0; start < count; start += 200) {
					token.ThrowIfCancellationRequested ();
					ApplyPatch (db, layout, new ArraySegment<Input> (inputs, start, 200), Patch.Preview);
				}
			}, token);

			try {
				while (!sync.IsCompleted) {
					long before = Stopwatch.GetTimestamp ();

					ReadVisible (foreground, inputs, pages.Count * 7919 % (count / PageSize) * PageSize);
					pages.Add (Stopwatch.GetElapsedTime (before).TotalMilliseconds);
					before = Stopwatch.GetTimestamp ();
					OpenOriginal (foreground, directory, inputs[count - 1 - opens.Count % 8].Row);
					opens.Add (Stopwatch.GetElapsedTime (before).TotalMilliseconds);
					await Task.WhenAny (sync, Task.Delay (10, token));
				}
			} finally {
				await sync;
			}
			meter.Report ("Preview backfill with reader");
			ReportLatency ("Visible page", pages);
			ReportLatency ("Open original", opens);
		}

		static void MeasureThreadInputs (SqliteConnection db, Guid[] folders, Input[] inputs, int count, CancellationToken token)
		{
			using var tx = db.BeginTransaction (deferred: true);
			var ids = inputs.Take (count).Select (item => new UniqueId (Validity, item.Row.Uid)).ToArray ();
			UniqueId[] one = [new UniqueId (Validity, 1)];
			IThreadSnapshot<Membership>[] snapshots = [
				new ProjectedSnapshot (tx, folders[0], Validity, ids),
				new ProjectedSnapshot (tx, folders[1], Validity, one),
				new ProjectedSnapshot (tx, folders[2], Validity, one)
			];
			var result = ThreadSnapshotBenchmark.Measure ("Thread snapshot", snapshots, ConversationStatus.Unread, token);

			for (int i = 0; i < result.Rows.Length; i++) {
				var row = inputs[i].Row;
				var actual = result.Rows[i];

				if (actual.Key != new Membership (folders[row.Folder], row.Key) || actual.Uid.Id != row.Uid || actual.Uid.Validity != Validity ||
					actual.Status.HasFlag (ConversationStatus.Unread) == row.Flags.HasFlag (MessageFlags.Seen) ||
					actual.MessageId != row.MessageId || actual.Subject != row.Subject || actual.Received?.UtcTicks != row.Ticks ||
					actual.InReplyTo != row.Parent || actual.ThreadId != row.Thread || !row.References.SequenceEqual (actual.References!))
					Assert.Fail ($"Incorrect thread input at {i}.");
			}
		}

		static void MeasureChurn (SqliteConnection db, WalMeter meter, Layout layout, Input[] inputs, int count)
		{
			var arrivals = new ArraySegment<Input> (inputs, count + 2, 200);
			var removed = new ArraySegment<Input> (inputs, 0, 200);
			var live = inputs.Skip (200).Where (item => item.Row.Folder == 0).ToArray ();
			var invoices = live.Where (item => item.Row.Subject.StartsWith ("Invoice", StringComparison.Ordinal)).Select (item => item.Row.Key).ToArray ();
			var order = live.OrderBy (item => item.Row.Subject, StringComparer.OrdinalIgnoreCase).ThenBy (item => item.Row.Uid).Select (item => item.Row.Key).ToArray ();

			meter.Start ();
			InsertInputs (db, layout, arrivals);
			meter.Report ("200 arrivals");
			meter.Start ();
			ApplyPatch (db, layout, removed, Patch.Expunge);
			meter.Report ("200 expunges");
			MeasureIndexes (db, meter, "after churn", invoices, order);
			Assert.That (Scalar (db, "SELECT count(*) FROM lists WHERE folder=0"), Is.EqualTo (count - 200));
			Assert.That (ReadKeys (db, "SELECT member FROM members WHERE folder=1 AND uid=1"), Is.EqualTo (new[] { inputs[count].Row.Key }));

			// A real sort/search input change must not be skipped by either optimization.
			var changed = new ArraySegment<Input> (inputs, 200, 1);

			ApplyPatch (db, layout, changed, Patch.Subject, "Invoice 000");
			Assert.That (Scalar (db, "SELECT count(*) FROM dirty"), Is.EqualTo (1));
			Assert.That (FindInvoices (db), Is.EqualTo (invoices.Prepend (inputs[200].Row.Key)));
			UpdateOrdering (db);
			Assert.That (ReadKeys (db, "SELECT member FROM ordering WHERE folder=0 ORDER BY subject,uid LIMIT 1"),
				Is.EqualTo (new[] { inputs[200].Row.Key }));
		}

		static void VerifyChanges (SqliteConnection db, Layout layout, Guid[] folders, Input[] inputs, int count)
		{
			using (var cmd = db.CreateCommand ()) {
				cmd.CommandText = layout == Layout.Split ? """
					SELECT headers,preview FROM extras e JOIN members p ON p.message=e.message
					WHERE p.folder=0 AND p.uid IN (219,220) ORDER BY p.uid
					""" : """
					SELECT payload->>'Headers',payload->>'Preview' FROM entries e JOIN members p ON p.member=e.member
					WHERE p.folder=0 AND p.uid IN (219,220) ORDER BY p.uid
					""";
				using var reader = cmd.ExecuteReader ();

				foreach (var item in inputs[218..220]) {
					Assert.That (reader.Read (), Is.True);
					Assert.That ((reader.GetString (0), reader.GetString (1)), Is.EqualTo ((item.Headers, item.Preview)));
				}
			}

			using (var tx = db.BeginTransaction ()) {
				UniqueId[] ids = [new UniqueId (Validity, 1), new UniqueId (Validity, 201), new UniqueId (Validity, (uint) count + 1)];
				var inbox = new ProjectedSnapshot (tx, folders[0], Validity, ids);
				var page = inbox.Read (0, ids.Length, default).ToArray ();
				var projects = new ProjectedSnapshot (tx, folders[1], Validity, [ids[0]]);
				var survivor = projects.Read (0, 1, default).Single ();

				Assert.That (page.Select (row => row.Position), Is.EqualTo (new[] { 1, 2 }));
				Assert.That (page[0].Subject, Is.EqualTo ("Invoice 000"));
				Assert.That (page[1].Key.LocalKey, Is.EqualTo (inputs[count + 2].Row.Key));
				Assert.That ((survivor.Key.LocalKey, survivor.MessageId, survivor.Status),
					Is.EqualTo ((inputs[count].Row.Key, inputs[0].Row.MessageId, ConversationStatus.None)));

				// Discard the old Projects mapping and change the generation in one transaction.
				ApplyPatch (tx, layout, new ArraySegment<Input> (inputs, count, 1), Patch.Expunge);
				using var reset = db.CreateCommand ();

				reset.Transaction = tx;
				reset.CommandText = "UPDATE folders SET validity=validity+1 WHERE id=1";
				reset.ExecuteNonQuery ();
				tx.Commit ();
			}

			// Unlike the unproven Message-Id match above, simulate a known COPYUID pairing.
			var original = inputs[219];
			var copy = original with {
				Row = original.Row with { Key = Guid.NewGuid (), Folder = 1, Uid = 1, Flags = MessageFlags.Flagged | MessageFlags.Answered }
			};

			InsertInputs (db, layout, new ArraySegment<Input> ([copy]));
			if (layout == Layout.Split)
				Assert.That (Scalar (db, "SELECT count(DISTINCT message) FROM members WHERE (folder=0 AND uid=220) OR folder=1"), Is.EqualTo (1));
			ApplyPatch (db, layout, new ArraySegment<Input> (inputs, 219, 1), Patch.Expunge);
			UpdateOrdering (db);
			Assert.That (ReadKeys (db, "SELECT member FROM ordering WHERE folder=1"), Is.EqualTo (new[] { copy.Row.Key }));

			using var read = db.BeginTransaction (deferred: true);
			var old = new ProjectedSnapshot (read, folders[1], Validity, [new UniqueId (Validity, 1)]);
			var current = new ProjectedSnapshot (read, folders[1], Validity + 1, [new UniqueId (Validity + 1, 1)]);
			var row = current.Read (0, 1, default).Single ();

			Assert.That (old.Read (0, 1, default), Is.Empty);
			Assert.That ((row.Key.LocalKey, row.MessageId), Is.EqualTo ((copy.Row.Key, original.Row.MessageId)));
			Assert.That (row.Status, Is.EqualTo (ConversationStatus.Unread | ConversationStatus.Flagged | ConversationStatus.Answered));
		}
	}
}
