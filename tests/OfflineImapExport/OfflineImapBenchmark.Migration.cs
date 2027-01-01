// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MailKit;
using MailKit.Net.Imap.Offline;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Compares two commit sizes and deferred indexing on the same frozen schema 1 account.
		/// </summary>
		/// <remarks>
		/// Requires Export.targets. Only the two observed mailboxes and four operations of the recovery
		/// fixture are supported. The migration cursor never authorizes replay.
		/// </remarks>
		[Test, Explicit ("Measures restartable migration of 300,000 memberships for #67.")]
		public Task CandidateMigration ()
		{
			return CompareMigrationAsync (250000, 4096);
		}

		/// <summary>
		/// Checks batch rollback, changed-source refusal, index interruption and replay on small replicas.
		/// </summary>
		[Test, Explicit ("Exercises the bounded schema 1 migration and its publication gates.")]
		public Task SmokeMigration ()
		{
			return CompareMigrationAsync (2000, 512);
		}

		static string FrozenIdentity (string copy, CancellationToken token)
		{
			string metadata = Path.Combine (copy, "account.db");
			using var hash = IncrementalHash.CreateHash (HashAlgorithmName.SHA256);

			// This fixture uses a closed, checkpointed SQLite database and unprotected MIME files.
			if (!File.Exists (metadata) || new FileInfo (metadata + "-wal") is { Exists: true, Length: > 0 } ||
				File.Exists (metadata + "-journal"))
				throw new InvalidDataException ("Expected a closed, fully checkpointed schema 1 source.");

			foreach (string file in Directory.EnumerateFiles (Path.Combine (copy, "messages")).Order (StringComparer.Ordinal).Prepend (metadata)) {
				token.ThrowIfCancellationRequested ();
				using var input = File.OpenRead (file);

				hash.AppendData (JsonSerializer.SerializeToUtf8Bytes (Path.GetRelativePath (copy, file)));
				hash.AppendData (SHA256.HashData (input));
			}

			return Convert.ToHexString (hash.GetHashAndReset ());
		}

		static void StartMigration (string copy, string path, bool deferred, CancellationToken token)
		{
			string identity = FrozenIdentity (copy, token);
			using var source = new OfflineImapAccount (copy, AccountId, deferMessageLoad: true);
			var (folders, _) = ReadExportHeader (source.ExportSchema1Manifest (token));
			using var db = OpenCandidate (path);

			CreateLabelStore (db, Layout.Split, [folders[0].Key, folders[1].Key], deferred);
			ExecuteRecovery (db, $"""
				CREATE TABLE migration (identity TEXT PRIMARY KEY, deferred INTEGER NOT NULL, folder INTEGER NOT NULL,
					last_uid INTEGER NOT NULL, position INTEGER NOT NULL, copied INTEGER NOT NULL,
					indexed_id INTEGER NOT NULL, ready INTEGER NOT NULL);
				INSERT INTO migration VALUES('{identity}',{(deferred ? 1 : 0)},0,0,0,0,0,0);
				""");
		}

		static void CheckSource (SqliteConnection db, string copy, bool deferred, CancellationToken token)
		{
			string identity = FrozenIdentity (copy, token);

			if (Scalar (db, $"SELECT count(*) FROM migration WHERE identity='{identity}' AND deferred={(deferred ? 1 : 0)}") != 1)
				throw new InvalidDataException ("The frozen account or migration plan changed. Discard the incomplete candidate.");
		}

		readonly record struct MigrationCursor (int Folder, uint LastUid, int Position);

		static MigrationCursor ReadCursor (SqliteConnection db)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT folder,last_uid,position FROM migration";
			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidDataException ("Missing migration checkpoint.");
			return new MigrationCursor (reader.GetInt32 (0), checked((uint) reader.GetInt64 (1)), reader.GetInt32 (2));
		}

		static void WriteMigrationBatch (SqliteConnection db, MigrationCursor cursor, LabelInput[] rows, int limit, CancellationToken token)
		{
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();
			var next = rows.Length < limit ? new MigrationCursor (cursor.Folder + 1, 0, 0) :
				new MigrationCursor (cursor.Folder, rows[^1].Item.Row.Uid, cursor.Position + rows.Length);

			InsertLabels (tx, Layout.Split, new ArraySegment<LabelInput> (rows));
			cmd.Transaction = tx;
			cmd.CommandText = $"""
				UPDATE migration SET folder={next.Folder},last_uid={next.LastUid},position={next.Position},copied=copied+{rows.Length}
					WHERE folder={cursor.Folder} AND last_uid={cursor.LastUid} AND position={cursor.Position} AND ready=0
				""";
			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidDataException ("Stale membership checkpoint.");
			token.ThrowIfCancellationRequested ();
			tx.Commit ();
		}

		static void CopyMigrationPages (string copy, string path, int limit, bool deferred, int? pauseAfter, bool testRollback,
			List<double> latencies, CancellationToken token)
		{
			using var db = OpenCandidate (path);

			CheckSource (db, copy, deferred, token);
			using var source = new OfflineImapAccount (copy, AccountId, deferMessageLoad: true);
			var (folders, _) = ReadExportHeader (source.ExportSchema1Manifest (token));
			long maxBytes = 0;
			long readBytes = 0;
			long readTicks = 0;

			while (ReadCursor (db) is { Folder: < 2 } cursor) {
				token.ThrowIfCancellationRequested ();
				long allocated = GC.GetAllocatedBytesForCurrentThread ();
				long start = Stopwatch.GetTimestamp ();
				var folder = folders[cursor.Folder];
				var page = source.ExportSchema1Page (folder.Key, cursor.LastUid, limit, token);
				var rows = new LabelInput[page.Count];

				for (int i = 0; i < page.Count; i++)
					rows[i] = ExportMembership (page[i], folder, cursor.Folder, cursor.Position + i);
				readTicks += Stopwatch.GetTimestamp () - start;
				readBytes += GC.GetAllocatedBytesForCurrentThread () - allocated;

				if (testRollback && cursor.Position != 0) {
					// Deliver cancellation after writing the next page and advancing its cursor, before COMMIT.
					Assert.Throws<OperationCanceledException> (() => WriteMigrationBatch (db, cursor, rows, limit, new CancellationToken (true)));
					Assert.That (ReadCursor (db), Is.EqualTo (cursor));
					break;
				}
				WriteMigrationBatch (db, cursor, rows, limit, token);
				if (page.Count != 0)
					latencies.Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
				maxBytes = Math.Max (maxBytes, GC.GetAllocatedBytesForCurrentThread () - allocated);
				if (!testRollback && cursor.Position + page.Count >= pauseAfter)
					break;
			}

			TestContext.Progress.WriteLine ($"Read + conversion {readTicks * 1000.0 / Stopwatch.Frequency:F2} ms, " +
				$"{readBytes} bytes allocated; max through commit for one page {maxBytes} bytes");
		}

		static void BackfillTerms (SqliteConnection db, int limit, bool pause, CancellationToken token, List<double>? latencies = null)
		{
			long last = Scalar (db, "SELECT indexed_id FROM migration WHERE folder=2 AND deferred=1 AND ready=0");
			long end = Scalar (db, "SELECT max(id) FROM messages");

			while (last < end) {
				token.ThrowIfCancellationRequested ();
				long start = Stopwatch.GetTimestamp ();
				long next = Math.Min (end, last + limit);
				using var tx = db.BeginTransaction ();
				using var cmd = db.CreateCommand ();

				cmd.Transaction = tx;
				cmd.CommandText = $"""
					INSERT INTO terms(rowid,subject,author,recipient)
						SELECT id,upper(subject),upper(author),upper(recipient) FROM messages
						WHERE id>{last} AND id<={next} ORDER BY id;
					UPDATE migration SET indexed_id={next};
					""";
				cmd.ExecuteNonQuery ();
				token.ThrowIfCancellationRequested ();
				tx.Commit ();
				latencies?.Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
				last = next;
				if (pause)
					break;
			}
		}

		static string FinishIndexes (bool deferred)
		{
			string restore = deferred ? MessageIndexes + LabelIndexes + IndexNewMessages + TrackNewMembers : string.Empty;

			return $"""
				{restore}
				DROP INDEX subjects;
				INSERT INTO ordering {SequentialOrderRows};
				{SubjectIndex};
				DELETE FROM dirty;
				UPDATE migration SET ready=1 WHERE folder=2 AND copied=(SELECT count(*) FROM members)
					AND (deferred=0 OR indexed_id=(SELECT max(id) FROM messages));
				""";
		}

		static void BuildMigrationIndexes (string path, int limit, bool deferred, CancellationToken token)
		{
			using var db = OpenCandidate (path);

			if (Scalar (db, "SELECT ready FROM migration WHERE folder=2") == 1)
				return;
			if (deferred)
				BackfillTerms (db, limit, false, token);

			token.ThrowIfCancellationRequested ();
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = FinishIndexes (deferred);
			cmd.ExecuteNonQuery ();
			cmd.CommandText = "SELECT ready FROM migration";
			if (cmd.ExecuteScalar () is not 1L)
				throw new InvalidDataException ("Cannot publish incomplete migration indexes.");
			token.ThrowIfCancellationRequested ();
			tx.Commit ();
		}

		static void HashMembership (IncrementalHash hash, string remote, BaseRow row)
		{
			// Compare the destination with the wire capture without retaining an input array or generated logical IDs.
			hash.AppendData (JsonSerializer.SerializeToUtf8Bytes (remote));
			hash.AppendData (JsonSerializer.SerializeToUtf8Bytes (row with { LogicalId = Guid.Empty }));
		}

		static byte[] ReadMigrationDigest (SqliteConnection db, CancellationToken token)
		{
			using var hash = IncrementalHash.CreateHash (HashAlgorithmName.SHA256);
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT g.remote,t.member,t.folder,t.uid,t.flags,m.subject,m.author,m.recipient,m.sent,m.ticks,
					m.message_id,m.refs,m.parent,m.thread,m.size,m.structure,m.attached
				FROM targets t JOIN messages m ON m.id=t.message JOIN gmail g ON g.id=t.owner AND g.logical=m.source
				JOIN labels l ON l.owner=g.id AND l.name=CASE t.folder WHEN 0 THEN 'Inbox' ELSE 'Projects' END
				ORDER BY t.folder,t.uid
				""";
			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				token.ThrowIfCancellationRequested ();
				var row = new BaseRow (reader.GetGuid (1), Guid.Empty, reader.GetInt32 (2), checked((uint) reader.GetInt64 (3)),
					(MessageFlags) reader.GetInt32 (4), reader.GetString (5), reader.GetString (6), reader.GetString (7),
					reader.GetInt64 (8), reader.GetInt64 (9), reader.GetString (10),
					JsonSerializer.Deserialize<string[]> (reader.GetString (11)) ?? throw new InvalidDataException ("Missing references."),
					reader.IsDBNull (12) ? null : reader.GetString (12), reader.IsDBNull (13) ? null : reader.GetString (13),
					reader.GetInt64 (14), reader.GetString (15), reader.GetBoolean (16));

				HashMembership (hash, reader.GetString (0), row);
			}
			return hash.GetHashAndReset ();
		}

		static void CheckIndexMaintenance (SqliteConnection db, int count)
		{
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = $"""
				INSERT INTO messages(source,subject,author,recipient,ticks,message_id,attached,sent,size,structure)
					VALUES('probe','After migration','','',0,'probe',0,0,0,'');
				INSERT INTO members(member,folder,uid,flags,message)
					SELECT 'probe',0,{count + 1},0,id FROM messages WHERE source='probe';
				SELECT count(*) FROM terms JOIN members ON members.message=terms.rowid JOIN dirty USING(member)
					WHERE terms MATCH 'subject:"MIGRATION"' AND member='probe';
				""";
			Assert.That (cmd.ExecuteScalar (), Is.EqualTo (1L));
			tx.Rollback ();
		}

		static OfflineImapOperation[] VerifyMigration (string copy, string path, bool deferred, int count, LegacyExport expected,
			byte[] digest, WalMeter meter, CancellationToken token)
		{
			using var db = OpenCandidate (path);

			CheckSource (db, copy, deferred, token);
			Assert.That (Scalar (db, "SELECT ready FROM migration WHERE folder=2"), Is.EqualTo (1));
			Assert.That (Scalar (db, "SELECT count(*) FROM members"), Is.EqualTo (count + count / 5));
			Assert.That (Scalar (db, "SELECT count(*) FROM labels"), Is.EqualTo (count + count / 5));
			Assert.That (Scalar (db, "SELECT count(*) FROM gmail"), Is.EqualTo (count));
			Assert.That (ReadKeys (db, $"SELECT stable FROM folders WHERE validity={Validity}+id ORDER BY id"), Is.EqualTo (expected.Folders));
			Assert.That (ReadMigrationDigest (db, token), Is.EqualTo (digest));
			Assert.That (Scalar (db, "SELECT count(*) FROM dirty"), Is.Zero);
			Assert.That (Scalar (db, "SELECT count(*) FROM ordering"), Is.EqualTo (count + count / 5));
			Assert.That (Scalar (db, """
				SELECT count(*) FROM ordering o JOIN members p USING(member) JOIN messages m ON m.id=p.message
					WHERE (o.folder,o.uid,o.subject)=(p.folder,p.uid,m.subject)
				"""), Is.EqualTo (count + count / 5));
			Assert.That (Scalar (db, "SELECT count(*) FROM terms"), Is.EqualTo (count));
			Assert.That (FindInvoices (db), Is.EqualTo (ReadKeys (db, "SELECT member FROM members WHERE folder=0 AND uid%100=0 ORDER BY uid")));
			Assert.That (Scalar (db, "SELECT count(*) FROM pragma_foreign_key_check"), Is.Zero);
			CheckIndexMaintenance (db, count);

			using var source = new OfflineImapAccount (copy, AccountId, deferMessageLoad: true);
			var (_, ops) = ReadExportHeader (source.ExportSchema1Manifest (token));

			Assert.That (JsonSerializer.Serialize (ops), Is.EqualTo (JsonSerializer.Serialize (expected.Intent)));
			ExportOriginals (source, copy, path, ops);
			CreateInventory (db, PayloadStore.RowId);
			BuildCoverage (db, meter);
			CheckTotals (db);
			CreateHandoff (db);
			return ops;
		}

		static async Task MeasureMigrationAsync (string copy, string path, int count, int limit, bool deferred,
			LegacyExport expected, byte[] digest, CancellationToken token)
		{
			bool smoke = count == 2000;
			var latencies = new List<double> ();
			using var meter = new WalMeter (path);
			string label = $"{limit} rows, {(deferred ? "deferred" : "eager")}";
			long start = Stopwatch.GetTimestamp ();
			long allocated = GC.GetAllocatedBytesForCurrentThread ();

			meter.Start ();
			StartMigration (copy, path, deferred, token);
			CopyMigrationPages (copy, path, limit, deferred, limit, smoke, latencies, token);
			using (var db = OpenCandidate (path)) {
				Assert.That (Scalar (db, "SELECT copied FROM migration"), Is.EqualTo (limit));
				Assert.That (Scalar (db, "SELECT count(*) FROM members"), Is.EqualTo (limit));
				Assert.That (Scalar (db, "SELECT ready FROM migration"), Is.Zero);
				if (smoke && deferred) {
					string changed = Directory.CreateDirectory (Path.Combine (path, "changed")).FullName;

					CopyFrozenAccount (copy, changed);
					using (var other = new OfflineImapAccount (changed, AccountId, true))
						other.QueueAddFlags (expected.Rows[0].Item.Row.Key, MessageFlags.Flagged);
					Assert.Throws<InvalidDataException> (() => CheckSource (db, changed, deferred, token));
				}
			}
			CopyMigrationPages (copy, path, limit, deferred, null, false, latencies, token);
			long pageBytes = GC.GetAllocatedBytesForCurrentThread () - allocated;

			meter.Report ($"{label} through membership commits");
			ReportLatency ("Read, convert and commit page", latencies);
			meter.Start ();
			if (deferred) {
				using (var db = OpenCandidate (path))
					BackfillTerms (db, limit, true, token);
				using var resumed = OpenCandidate (path);

				Assert.That (Scalar (resumed, "SELECT indexed_id FROM migration"), Is.EqualTo (limit));
				Assert.That (Scalar (resumed, "SELECT count(*) FROM terms"), Is.EqualTo (limit));
				Assert.That (Scalar (resumed, "SELECT ready FROM migration"), Is.Zero);
			}
			if (smoke && deferred) {
				using (var db = OpenCandidate (path))
					BackfillTerms (db, limit, false, token);
				await InterruptWriterAsync (path, "before index commit", "BEGIN IMMEDIATE;" + FinishIndexes (true),
					"(SELECT ready FROM migration)=1", token);
				using var dbAfterCrash = OpenCandidate (path);

				Assert.That (Scalar (dbAfterCrash, "SELECT ready FROM migration"), Is.Zero);
				Assert.That (Scalar (dbAfterCrash, "SELECT count(*) FROM ordering"), Is.Zero);
			}

			BuildMigrationIndexes (path, limit, deferred, token);
			var elapsed = Stopwatch.GetElapsedTime (start);

			meter.Report ($"{label} finish indexes");
			TestContext.Progress.WriteLine ($"{label} through index commit: {elapsed.TotalSeconds:F3} s, " +
				$"{meter.Pages ()} pager writes, {pageBytes} thread-allocated bytes through membership commits");
			var ops = VerifyMigration (copy, path, deferred, count, expected, digest, meter, token);

			if (deferred) {
				await CheckCutoverAsync (path, ops, count, token);
				await CheckReplayAsync (path, ops, count, token);
			}
		}

		static async Task CompareMigrationAsync (int count, int largeBatch, bool sweep = false)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (2));
			using var hash = IncrementalHash.CreateHash (HashAlgorithmName.SHA256);
			var directory = Directory.CreateTempSubdirectory ("doodlemail-migration-");
			string legacy = directory.CreateSubdirectory ("source").FullName;
			string copy = directory.CreateSubdirectory ("frozen").FullName;

			try {
				var expected = await PrepareLegacyAsync (legacy, count, stop.Token, item => HashMembership (hash, item.Remote, item.Item.Row));
				byte[] digest = hash.GetHashAndReset ();

				CopyFrozenAccount (legacy, copy);
				if (sweep) {
					await CompareBatchSizesAsync (legacy, copy, directory, count, largeBatch, expected, digest, stop.Token);
					return;
				}

				foreach (var (size, deferred) in new[] { (200, false), (largeBatch, false), (largeBatch, true) }) {
					string path = directory.CreateSubdirectory ($"batch-{size}-{deferred}").FullName;

					await MeasureMigrationAsync (copy, path, count, size, deferred, expected, digest, stop.Token);
				}
			} finally {
				directory.Delete (true);
			}
		}
	}
}
