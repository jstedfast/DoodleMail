// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		readonly record struct LegacyExport (LabelInput[] Rows, Guid[] Folders, OfflineImapOperation[] Intent);

		/// <summary>
		/// Interrupts publication and replay on a disposable Split replica of a 250,000-message Inbox.
		/// </summary>
		/// <remarks>
		/// Requires the SQLite shell with JSON, FTS5 and readfile. The fixture captures confirmed
		/// memberships before queueing operations; GetSnapshot alone includes optimistic changes.
		/// The old account remains closed and untouched during cutover. This is not an upgrader.
		/// </remarks>
		[Test, Explicit ("Measures recovery after terminating isolated SQLite writers for #67.")]
		public Task CandidateRecovery ()
		{
			return ExerciseRecoveryAsync (250000);
		}

		/// <summary>
		/// Exercises the same publication, lost reply, dependency and generation checks at small scale.
		/// </summary>
		[Test, Explicit ("Checks offline recovery on disposable accounts using the SQLite shell.")]
		public Task SmokeRecovery ()
		{
			return ExerciseRecoveryAsync (2000);
		}

		static LabelInput ConfirmedRow (OfflineImapMessageSummary summary, int folder)
		{
			if (summary.Envelope is not { MessageId: { } mid, Subject: { } subject, Date: { } date } envelope ||
				summary.Flags == null || summary.InternalDate == null || summary.Size == null || summary.Body == null ||
				summary.EmailId == null || !summary.EmailId.StartsWith ("gmail:", StringComparison.Ordinal) || !summary.UniqueId.IsValid)
				throw new InvalidDataException ("Incomplete confirmed Gmail membership.");

			var row = new BaseRow (summary.Key, Guid.NewGuid (), folder, summary.UniqueId.Id, summary.Flags.Value, subject,
				envelope.From.ToString (), envelope.To.ToString (), date.UtcTicks, summary.InternalDate.Value.UtcTicks, mid,
				summary.References?.ToArray () ?? [], envelope.InReplyTo, summary.ThreadId, summary.Size.Value,
				summary.Body.ToString (), VisibleAttachments.Names (summary.Body).Any ());

			// No header/preview coverage is imported. Only the two observed placements are known.
			return new LabelInput (new Input (row, string.Empty, null, string.Empty), summary.EmailId, [folder == 0 ? "Inbox" : "Projects"]);
		}

		static async Task<LegacyExport> PrepareLegacyAsync (string path, int count, CancellationToken token, Action<LabelInput>? observe = null)
		{
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var server = new Server (count, objectId: false) { Gmail = true };
			var rows = new List<LabelInput> (observe == null ? count + count / 5 : 2);
			using var cache = new OfflineImapAccount (path, AccountId, true);

			listener.Start ();
			var peer = server.ServeAsync (listener, token);

			try {
				using var client = new ImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await cache.DiscoverFoldersAsync (client, token);
				var folders = new[] { "INBOX", "Projects" }.Select (name => cache.GetFolders ().Single (f => f.FullName == name).Key).ToArray ();

				for (int i = 0; i < folders.Length; i++) {
					var folder = await cache.OpenReadOnlyFolderAsync (client, folders[i], token);

					Assert.That (folder.UidValidity, Is.EqualTo (Validity + i));
					foreach (var ids in Enumerable.Range (1, folder.Count).Select (id => new UniqueId (folder.UidValidity, (uint) id))
						.Chunk (OfflineImapAccount.SummaryFetchBatchSize)) {
						cache.SeedMessageUids (folders[i], folder.UidValidity, ids, token);
						var page = cache.CreateQuerySnapshot (folders[i], folder.UidValidity, ids);
						var result = await page.GetPageAsync (cache, client, 0, ids.Length, token);

						if (!result.Rows.Select (item => item.Summary.UniqueId).SequenceEqual (ids))
							throw new InvalidDataException ("Incomplete migration source.");
						foreach (var item in result.Rows) {
							var row = ConfirmedRow (item.Summary, i);

							observe?.Invoke (row);
							if (observe == null || rows.Count < 2)
								rows.Add (row);
						}
					}
				}

				await cache.DownloadMessageAsync (client, rows[1].Item.Row.Key, token);
				await client.DisconnectAsync (true, token);

				// Between this confirmed capture and the export below, only these local edits are allowed.
				var seen = cache.QueueAddFlags (rows[0].Item.Row.Key, MessageFlags.Seen);
				var move = cache.QueueCopy (rows[1].Item.Row.Key, folders[1], move: true);
				using var original = new MemoryStream (Encoding.ASCII.GetBytes (new MultipartPeer ().Original));

				var star = cache.QueueAddFlags (move.ResultKey, MessageFlags.Flagged);
				var append = cache.QueueAppend (folders[1], original, MessageFlags.Draft);

				return new LegacyExport (rows.ToArray (), folders, [seen, move, star, append]);
			} finally {
				await peer;
			}
		}

		static void CopyLegacyMime (OfflineImapAccount source, Guid key, string path)
		{
			using var input = source.OpenContent (key);
			using var output = File.Open (path, FileMode.CreateNew);

			input.CopyTo (output);
			output.Flush (flushToDisk: true);
		}

		static OfflineImapOperation[] ExportIntent (string legacy, string path, LabelInput[] rows)
		{
			using var source = new OfflineImapAccount (legacy, AccountId, true);
			var snapshot = source.GetSnapshot ();
			var ops = snapshot.Operations.ToArray ();

			CheckProjection (snapshot, rows, ops);
			CopyLegacyOriginals (source, path, ops);
			WriteLegacyIntent (path, ops);
			return ops;
		}

		static void CheckProjection (OfflineImapState snapshot, LabelInput[] rows, OfflineImapOperation[] ops)
		{
			Assert.That (ops.Select (op => op.Kind), Is.EqualTo (new[] { OfflineImapOperationKind.AddFlags,
				OfflineImapOperationKind.Move, OfflineImapOperationKind.AddFlags, OfflineImapOperationKind.Append }));
			Assert.That (ops.All (op => op.Status == OfflineImapOperationStatus.Pending), Is.True);
			Assert.That (ops[2].MessageKey, Is.EqualTo (ops[1].ResultKey));
			Assert.That (ops[2].ExpectedUid, Is.Zero);
			Assert.That (rows[0].Item.Row.Flags.HasFlag (MessageFlags.Seen), Is.False);
			Assert.That (rows[1].Item.Row.Key, Is.EqualTo (ops[1].MessageKey));
			Assert.That (snapshot.Messages.Single (m => m.Key == ops[0].MessageKey).IsSeen, Is.True);
			Assert.That (snapshot.Messages.Any (m => m.Key == ops[1].MessageKey), Is.False);
			Assert.That (snapshot.Messages.Single (m => m.Key == ops[1].ResultKey).Uid, Is.Zero);
			Assert.That (snapshot.Messages.Single (m => m.Key == ops[3].ResultKey).Uid, Is.Zero);
		}

		static void CopyLegacyOriginals (OfflineImapAccount source, string path, OfflineImapOperation[] ops)
		{
			CopyLegacyMime (source, ops[1].MessageKey, Path.Combine (path, "move.eml"));
			CopyLegacyMime (source, ops[3].ResultKey, Path.Combine (path, "append.eml"));
		}

		static void WriteLegacyIntent (string path, OfflineImapOperation[] ops)
		{
			File.WriteAllBytes (Path.Combine (path, "intent.json"), JsonSerializer.SerializeToUtf8Bytes (ops));
		}

		// The shell is a separate, single-purpose writer. Wait for SQLite to execute the requested
		// boundary, then terminate that exact process without closing stdin or disposing its connection.
		static async Task InterruptWriterAsync (string path, string label, string sql, string expected, CancellationToken token)
		{
			string? sqlite = Environment.GetEnvironmentVariable ("DOODLEMAIL_BENCHMARK_SQLITE");
			var info = new ProcessStartInfo (string.IsNullOrEmpty (sqlite) ? "sqlite3" : sqlite) {
				WorkingDirectory = path,
				UseShellExecute = false,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				ArgumentList = { "-batch", "-bail", "-init", OperatingSystem.IsWindows () ? "NUL" : "/dev/null", "account.db" }
			};
			using var writer = Process.Start (info) ?? throw new InvalidOperationException ("Could not start SQLite writer.");
			var errors = writer.StandardError.ReadToEndAsync (token);
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (token);

			timeout.CancelAfter (TimeSpan.FromMinutes (1));
			try {
				await writer.StandardInput.WriteLineAsync ($"""
					PRAGMA foreign_keys=ON;
					PRAGMA synchronous=FULL;
					PRAGMA cache_size=64;
					{sql}
					SELECT CASE WHEN journal_mode='wal' AND ({expected}) THEN 'boundary' ELSE 'unexpected state' END
						FROM pragma_journal_mode;
					""");
				await writer.StandardInput.FlushAsync (timeout.Token);
				string? result = await writer.StandardOutput.ReadLineAsync (timeout.Token);

				if (result != "boundary")
					throw new InvalidDataException ($"{label}: {result ?? await errors}");
			} finally {
				if (!writer.HasExited)
					writer.Kill ();
				await writer.WaitForExitAsync (CancellationToken.None);
			}

			Assert.That (await errors, Is.Empty, label);
			TestContext.Progress.WriteLine ($"Interrupted: {label}");
		}

		static readonly string CopyOriginal = $"""
			BEGIN IMMEDIATE;
			INSERT INTO parts(owner,section,role,expected)
				SELECT owner,'1',{(int) (PartUse.Text | PartUse.Render)},8000 FROM targets WHERE folder=0 AND uid=2;
			INSERT INTO parts(owner,section,role,expected)
				SELECT owner,'',{(int) PartUse.Original},length(readfile('move.eml')) FROM targets WHERE folder=0 AND uid=2;
			INSERT INTO chunks SELECT id,0,readfile('move.eml') FROM parts WHERE section='';
			INSERT INTO pins SELECT owner,'pending move' FROM parts WHERE section='';
			""";

		static readonly string CopyJournal = $"""
			INSERT INTO journal(seq,operation,intent,status,bound_uid,mime)
				SELECT key,upper(value->>'Key'),value,value->>'Status',value->>'ExpectedUid',
					CASE WHEN value->>'Kind'={(int) OfflineImapOperationKind.Append} THEN readfile('append.eml') END
				FROM json_each(cast(readfile('intent.json') AS TEXT));
			UPDATE handoff SET phase=1;
			""";

		const string Activate = """
			UPDATE handoff SET phase=2,revision=1 WHERE phase=1
				AND (SELECT count(*) FROM journal)=4
				AND NOT EXISTS (SELECT 1 FROM journal j WHERE j.intent IS NOT json_extract(cast(readfile('intent.json') AS TEXT),'$['||j.seq||']')
					OR j.operation<>upper(j.intent->>'Key') OR j.bound_uid<>(j.intent->>'ExpectedUid') OR j.status IS NOT (j.intent->>'Status'))
				AND (SELECT mime FROM journal WHERE seq=3)=readfile('append.eml')
				AND (SELECT data FROM chunks JOIN parts ON id=part WHERE section='' AND complete)=readfile('move.eml')
				AND EXISTS (SELECT 1 FROM pins JOIN parts USING(owner) WHERE section='')
				AND NOT EXISTS (SELECT 1 FROM pragma_foreign_key_check);
			""";

		static void ExecuteRecovery (SqliteConnection db, string sql)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = sql;
			cmd.ExecuteNonQuery ();
		}

		static void StageReplica (string path, Guid[] folders, LabelInput[] rows, int count, CancellationToken token)
		{
			using var meter = new WalMeter (path);
			using var db = OpenCandidate (path);

			SeedLabelStore (db, Layout.Split, folders, meter, rows, count, token);
			CreateInventory (db, PayloadStore.RowId);
			BuildCoverage (db, meter);
			CreateHandoff (db);
			Assert.That (Scalar (db, "SELECT count(*) FROM members"), Is.EqualTo (rows.Length));
			Assert.That (Scalar (db, "SELECT count(DISTINCT owner) FROM targets WHERE uid IN (100,200) AND folder=0"), Is.EqualTo (2));
			Assert.That (Scalar (db, "SELECT count(DISTINCT message_id) FROM messages JOIN members ON message=messages.id WHERE uid IN (100,200) AND folder=0"), Is.EqualTo (1));
			Assert.That (Scalar (db, "SELECT count(*) FROM gmail"), Is.EqualTo (count));
			Assert.That (ReadKeys (db, "SELECT member FROM members ORDER BY folder,uid").SequenceEqual (rows.Select (item => item.Item.Row.Key)), Is.True);
		}

		static void CreateHandoff (SqliteConnection db)
		{
			ExecuteRecovery (db, """
				CREATE TABLE handoff (phase INTEGER NOT NULL,revision INTEGER NOT NULL);
				INSERT INTO handoff VALUES(0,0);
				CREATE TABLE journal (seq INTEGER PRIMARY KEY,operation TEXT UNIQUE NOT NULL,intent TEXT NOT NULL,
					status INTEGER,bound_uid INTEGER NOT NULL,receipt INTEGER,mime BLOB,
					CHECK((status IS NULL)=(receipt IS NOT NULL)));
				CREATE VIEW head AS SELECT seq,operation,intent,status,bound_uid,
					upper(intent->>'MessageKey') AS source,upper(intent->>'ResultKey') AS result
					FROM journal WHERE receipt IS NULL ORDER BY seq LIMIT 1;
				""");
		}

		static async Task CheckCutoverAsync (string path, OfflineImapOperation[] ops, int count, CancellationToken token)
		{
			(string Label, string Sql, int BeforeExit, int Recovered)[] cuts = [
				("before byte copy", "BEGIN IMMEDIATE;", 0, 0),
				("after original before journal", CopyOriginal, 0, 0),
				("before staging commit", CopyOriginal + CopyJournal, 1, 0),
				("after staging commit", CopyOriginal + CopyJournal + "COMMIT;", 1, 1),
				("reject a truncated local original", "BEGIN IMMEDIATE; UPDATE journal SET mime=substr(mime,1,1024) WHERE seq=3;" + Activate, 1, 1),
				("before cutover commit", "BEGIN IMMEDIATE;" + Activate, 2, 1),
				("after cutover commit", "BEGIN IMMEDIATE;" + Activate + "COMMIT;", 2, 2)
			];
			byte[] original = File.ReadAllBytes (Path.Combine (path, "move.eml"));
			byte[] append = File.ReadAllBytes (Path.Combine (path, "append.eml"));
			var first = new List<double> ();
			var second = new List<double> ();

			foreach (var (label, sql, beforeExit, phase) in cuts) {
				await InterruptWriterAsync (path, label, sql, $"(SELECT phase FROM handoff)={beforeExit}", token);
				for (int pass = 0; pass < 2; pass++) {
					long start = Stopwatch.GetTimestamp ();
					using var db = OpenCandidate (path);
					long actual = Scalar (db, "SELECT phase FROM handoff");
					var coverage = ReadTotals (db, false);

					(pass == 0 ? first : second).Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
					Assert.That (actual, Is.EqualTo (phase));
					Assert.That (Scalar (db, "SELECT revision FROM handoff"), Is.EqualTo (phase == 2 ? 1 : 0));
					Assert.That (coverage, Is.EqualTo (phase == 0 ? new BodyCoverage (0, 0, 0, count, 0, 0, 0, 0, 0) :
						new BodyCoverage (1, 0, 0, count - 1, 0, 1, 0, 1, original.Length)));
					Assert.That (Scalar (db, "SELECT count(*) FROM journal"), Is.EqualTo (phase == 0 ? 0 : ops.Length));
					Assert.That (Scalar (db, "SELECT count(*) FROM pins"), Is.EqualTo (phase == 0 ? 0 : 1));
					Assert.That (Scalar (db, "SELECT count(*) FROM chunks"), Is.EqualTo (phase == 0 ? 0 : 1));
					if (phase == 0)
						continue;

					if (phase == 1) {
						ExecuteRecovery (db, ClaimSql (ops[0]));
						Assert.That (Scalar (db, "SELECT status FROM head"), Is.EqualTo (Pending));
					}
					Assert.That (ReadKeys (db, "SELECT operation FROM journal ORDER BY seq"), Is.EqualTo (ops.Select (op => op.Key)));
					long owner = Scalar (db, "SELECT owner FROM targets WHERE folder=0 AND uid=2");
					using var cmd = db.CreateCommand ();

					Assert.That (ReadCompletePart (db, owner, string.Empty), Is.EqualTo (original));
					cmd.CommandText = "SELECT mime FROM journal WHERE seq=3";
					Assert.That (cmd.ExecuteScalar () is byte[] bytes && bytes.AsSpan ().SequenceEqual (append), Is.True);
				}
			}
			ReportLatency ("Open + selector + totals after interruption", first);
			ReportLatency ("Open + selector + totals again", second);
		}

		static async Task ExerciseRecoveryAsync (int count)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (1));
			var directory = Directory.CreateTempSubdirectory ("doodlemail-recovery-");
			string legacy = directory.CreateSubdirectory ("schema1").FullName;
			string path = directory.CreateSubdirectory ("candidate").FullName;

			try {
				var (rows, folders, intent) = await PrepareLegacyAsync (legacy, count, stop.Token);
				var ops = ExportIntent (legacy, path, rows);

				Assert.That (JsonSerializer.Serialize (ops), Is.EqualTo (JsonSerializer.Serialize (intent)));
				StageReplica (path, folders, rows, count, stop.Token);
				await CheckCutoverAsync (path, ops, count, stop.Token);
				await CheckReplayAsync (path, ops, count, stop.Token);
				using var source = new OfflineImapAccount (legacy, AccountId, true);
				using var local = source.OpenContent (ops[3].ResultKey);

				Assert.That (source.HasJournalEntries, Is.True);
				Assert.That (local.Length, Is.EqualTo (new FileInfo (Path.Combine (path, "append.eml")).Length));
			} finally {
				directory.Delete (true);
			}
		}
	}
}
