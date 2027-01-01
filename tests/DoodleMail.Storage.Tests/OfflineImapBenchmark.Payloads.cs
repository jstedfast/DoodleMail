// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		enum PayloadStore { Keyed, RowId, Pack }

		/// <summary>
		/// Compares three payload layouts and the cost of maintaining scoped coverage on one Split snapshot.
		/// </summary>
		/// <remarks>
		/// The external pack has one exclusive writer and no concurrent readers during reclamation.
		/// Flushing before SQLite commit and testing rollback do not simulate power loss.
		/// </remarks>
		[Test, Explicit ("Measures offline IMAP payload and coverage alternatives for #67.")]
		public Task CandidatePayloads ()
		{
			return ComparePayloadsAsync (250000);
		}

		/// <summary>
		/// Verifies payload round trips, rollback, compaction and coverage maintenance on small copies.
		/// </summary>
		[Test, Explicit ("Checks payload alternatives without estimating performance.")]
		public Task SmokePayloads ()
		{
			return ComparePayloadsAsync (2000);
		}

		static (long Part, byte[] Data)[] TextBatch (SqliteConnection db)
		{
			var batch = new List<(long, byte[])> ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT p.id,(t.uid-1)%100<10 FROM targets t JOIN parts p ON p.owner=t.owner
				WHERE t.folder=0 AND (t.uid-1)%100<20 ORDER BY t.uid
				""";
			using var reader = cmd.ExecuteReader ();

			while (reader.Read ())
				batch.Add ((reader.GetInt64 (0), reader.GetBoolean (1) ? CompleteText : PartialText));
			return batch.ToArray ();
		}

		static void WritePayloads (SqliteConnection db, FileStream? pack, (long Part, byte[] Data)[] batch,
			long position = 0, bool rollback = false)
		{
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = pack == null ? "INSERT INTO chunks VALUES ($part,$position,$data)" :
				"INSERT INTO chunks VALUES ($part,$position,$offset,$size)";
			cmd.Parameters.AddWithValue ("$position", position);
			var part = cmd.Parameters.Add ("$part", SqliteType.Integer);

			if (pack == null) {
				var data = cmd.Parameters.Add ("$data", SqliteType.Blob);

				foreach (var item in batch) {
					part.Value = item.Part;
					data.Value = item.Data;
					cmd.ExecuteNonQuery ();
				}
			} else {
				var offset = cmd.Parameters.Add ("$offset", SqliteType.Integer);
				var size = cmd.Parameters.Add ("$size", SqliteType.Integer);

				pack.Position = pack.Length;
				foreach (var item in batch) {
					part.Value = item.Part;
					offset.Value = pack.Position;
					size.Value = item.Data.Length;
					pack.Write (item.Data);
					cmd.ExecuteNonQuery ();
				}
				pack.Flush (flushToDisk: true);
			}

			if (rollback)
				tx.Rollback ();
			else
				tx.Commit ();
		}

		static string PackPath (SqliteConnection db)
		{
			return $"{db.DataSource}.{Scalar (db, "SELECT generation FROM active_pack")}.pack";
		}

		static byte[] ReadPayload (SqliteConnection db, FileStream? pack, long part)
		{
			using var cmd = db.CreateCommand ();
			using var buffer = new MemoryStream ();
			string columns = pack == null ? "data" : "offset,size";

			cmd.CommandText = $"SELECT position,{columns} FROM chunks WHERE part=$part ORDER BY position";
			cmd.Parameters.AddWithValue ("$part", part);
			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				if (reader.GetInt64 (0) != buffer.Length)
					throw new InvalidDataException ("Non-contiguous benchmark payload.");
				if (pack == null) {
					buffer.Write ((byte[]) reader[1]);
				} else {
					var data = new byte[reader.GetInt32 (2)];

					pack.Position = reader.GetInt64 (1);
					pack.ReadExactly (data);
					buffer.Write (data);
				}
			}
			return buffer.ToArray ();
		}

		static void MeasurePayloadReads (SqliteConnection db, bool packed, (long Part, byte[] Data)[] batch)
		{
			using var pack = packed ? File.OpenRead (PackPath (db)) : null;
			var samples = new List<double> ();
			var random = new Random (67);

			for (int i = 0; i < Math.Min (1000, batch.Length); i++) {
				var item = batch[random.Next (batch.Length)];
				long start = Stopwatch.GetTimestamp ();
				var data = ReadPayload (db, pack, item.Part);

				samples.Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
				Assert.That (data.AsSpan ().SequenceEqual (item.Data), Is.True);
			}
			ReportLatency ("Random section reads (complete and prefix)", samples);
		}

		static void CompactPack (SqliteConnection db, WalMeter meter, long expected)
		{
			string old = PackPath (db);
			var live = new List<(long Part, long Position, long Offset, int Size)> ();
			using var cmd = db.CreateCommand ();

			meter.Start ();
			using (var tx = db.BeginTransaction ()) {
				cmd.Transaction = tx;
				cmd.CommandText = "SELECT part,position,offset,size FROM chunks ORDER BY offset";
				using (var reader = cmd.ExecuteReader ()) {
					while (reader.Read ())
						live.Add ((reader.GetInt64 (0), reader.GetInt64 (1), reader.GetInt64 (2), reader.GetInt32 (3)));
				}

				// The generation switch is not visible until all new offsets and bytes are ready.
				cmd.CommandText = "UPDATE active_pack SET generation=generation+1 RETURNING generation";
				string next = $"{db.DataSource}.{cmd.ExecuteScalar ()}.pack";
				using var input = File.OpenRead (old);
				using var output = File.Open (next, FileMode.CreateNew);
				var buffer = new byte[live.Max (item => item.Size)];

				cmd.CommandText = "UPDATE chunks SET offset=$offset WHERE part=$part AND position=$position";
				var offset = cmd.Parameters.Add ("$offset", SqliteType.Integer);
				var part = cmd.Parameters.Add ("$part", SqliteType.Integer);
				var position = cmd.Parameters.Add ("$position", SqliteType.Integer);

				foreach (var item in live) {
					input.Position = item.Offset;
					input.ReadExactly (buffer, 0, item.Size);
					part.Value = item.Part;
					position.Value = item.Position;
					offset.Value = output.Position;
					output.Write (buffer, 0, item.Size);
					cmd.ExecuteNonQuery ();
				}
				output.Flush (flushToDisk: true);
				tx.Commit ();
			}
			File.Delete (old);
			meter.Report ($"Compact pack to {expected} bytes and retire old generation");

			using var pack = File.OpenRead (PackPath (db));

			Assert.That (pack.Length, Is.EqualTo (expected));
			foreach (var item in live) {
				var data = ReadPayload (db, pack, item.Part);

				Assert.That (data.AsSpan ().SequenceEqual (item.Size == CompleteText.Length ? CompleteText : PartialText), Is.True);
			}
		}

		static void CheckPayloadResume (string path, bool packed, bool projected)
		{
			long part;
			byte[] suffix = CompleteText[PartialText.Length..];

			using (var db = OpenCandidate (path)) {
				using var pack = packed ? File.Open (PackPath (db), FileMode.Open) : null;

				part = Scalar (db, "SELECT p.id FROM parts p JOIN targets t USING(owner) WHERE t.folder=0 AND t.uid=15");
				WritePayloads (db, pack, [(part, suffix)], PartialText.Length, rollback: true);
			}

			using (var db = OpenCandidate (path)) {
				using var pack = packed ? File.Open (PackPath (db), FileMode.Open) : null;

				if (pack != null) {
					long end = Scalar (db, "SELECT max(offset+size) FROM chunks");

					Assert.That (pack.Length, Is.EqualTo (end + suffix.Length));
					pack.SetLength (end);
				}

				Assert.That (Scalar (db, $"SELECT available FROM parts WHERE id={part}"), Is.EqualTo (PartialText.Length));
				Assert.That (ReadPayload (db, pack, part), Is.EqualTo (PartialText));
				if (projected)
					CheckTotals (db);
				WritePayloads (db, pack, [(part, suffix)], PartialText.Length);
			}

			using var reopened = OpenCandidate (path);
			using var input = packed ? File.OpenRead (PackPath (reopened)) : null;

			Assert.That (Scalar (reopened, $"SELECT complete FROM parts WHERE id={part}"), Is.EqualTo (1));
			Assert.That (ReadPayload (reopened, input, part), Is.EqualTo (CompleteText));
			if (projected)
				CheckTotals (reopened);
		}

		static async Task MeasurePayloadStoreAsync (string path, PayloadStore store, bool projected, LabelInput[] rows, int count)
		{
			using var meter = new WalMeter (path);
			bool packed = store == PayloadStore.Pack;
			var combined = TextCoverage (count);
			var projects = TextCoverage (count / 5);
			(long Part, byte[] Data)[] batch;

			TestContext.Progress.WriteLine ($"Split {store}, projected={projected}, {count} messages, WAL/FULL");
			using (var db = OpenCandidate (path)) {
				CreateInventory (db, store);
				SeedSections (db, meter);
				if (projected)
					BuildCoverage (db, meter);
				batch = TextBatch (db);
				Assert.That (batch, Has.Length.EqualTo (count / 5));

				meter.Start ();
				using (var pack = packed ? File.Open (PackPath (db), FileMode.CreateNew) : null)
					WritePayloads (db, pack, batch);
				meter.Report ($"Store {batch.Length} sections in one transaction");
				if (packed) {
					long size = new FileInfo (PackPath (db)).Length;

					TestContext.Progress.WriteLine ($"External pack: {size} bytes");
					Assert.That (size, Is.EqualTo (combined.Bytes));
				}
			}

			var sizes = await ReadDbStatAsync (path, """
				SELECT name,pgsize FROM dbstat WHERE aggregate=1 AND
					(name IN ('chunks','parts','facts','totals','active_pack') OR name LIKE 'sqlite_autoindex_chunks%')
				""");

			if (sizes != null)
				TestContext.Progress.WriteLine ($"Content B-trees (bytes):\n{sizes}");
			using (var db = OpenCandidate (path)) {
				MeasurePayloadReads (db, packed, batch);
				if (projected) {
					foreach (bool only in new[] { false, true }) {
						var expected = only ? projects : combined;

						MeasureCoverage (db, meter, only, expected, 21);
						MeasureCoverage (db, meter, only, expected, 21, "owner scan", ScanFacts);
						MeasureCoverage (db, meter, only, expected, 21, "totals", ReadTotals);
					}
				}
				MeasureScopeChanges (db, meter, rows, count, projected);
				NarrowWindow (db, rows[count - 1].Item.Row.Ticks, count, combined);
			}

			using (var db = OpenCandidate (path)) {
				var remaining = MeasureEviction (db, meter, count, projects, packed);

				if (projected)
					CheckTotals (db);
				if (packed) {
					Assert.That (new FileInfo (PackPath (db)).Length, Is.EqualTo (combined.Bytes));
					CompactPack (db, meter, remaining.Bytes);
				}
			}
			CheckPayloadResume (path, packed, projected);
		}

		static async Task ComparePayloadsAsync (int count)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (1));
			var multipart = new MultipartPeer ();
			var (rows, _) = await CaptureLabelsAsync (count, stop.Token, multipart);
			var directory = Directory.CreateTempSubdirectory ("doodlemail-payload-");
			Guid[] folders = [Guid.NewGuid (), Guid.NewGuid (), Guid.NewGuid ()];

			try {
				using (var meter = new WalMeter (directory.FullName))
				using (var db = OpenCandidate (directory.FullName))
					SeedLabelStore (db, Layout.Split, folders, meter, rows, count, stop.Token);

				(PayloadStore Store, bool Projected)[] trials = [
					(PayloadStore.Keyed, false), (PayloadStore.RowId, false), (PayloadStore.Pack, false), (PayloadStore.RowId, true)
				];

				int run = 0;

				foreach (var (store, projected) in trials.Concat (trials.Reverse ())) {
					string work = directory.CreateSubdirectory ($"trial-{++run}").FullName;

					stop.Token.ThrowIfCancellationRequested ();
					File.Copy (Path.Combine (directory.FullName, "account.db"), Path.Combine (work, "account.db"));
					await MeasurePayloadStoreAsync (work, store, projected, rows, count);
					if (projected) {
						await ExerciseMultipartAsync (work, multipart, rows[MultipartPeer.Uid - 1].Item.Row, count, stop.Token);
						using var db = OpenCandidate (work);

						CheckTotals (db);
					}
				}
			} finally {
				directory.Delete (true);
			}
		}
	}
}
