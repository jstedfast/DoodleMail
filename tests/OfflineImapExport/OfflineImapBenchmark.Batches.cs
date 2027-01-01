// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using MailKit;
using MailKit.Net.Imap.Offline;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Measures deferred migration throughput, rollback delay and foreground reads at five batch sizes in both orders.
		/// </summary>
		/// <remarks>
		/// Only the original, quiescent account serves foreground queries. Neither the frozen export
		/// nor any incomplete candidate is a user-visible store. Requires the isolated Export.targets build.
		/// </remarks>
		[Test, Explicit ("Compares deferred migration batch sizes over one 300,000-membership source for #67.")]
		public Task CandidateMigrationBatches ()
		{
			return CompareMigrationAsync (250000, 4096, sweep: true);
		}

		/// <summary>
		/// Exercises the foreground reader, intermediate checkpoints and mid-insert cancellation on small accounts.
		/// </summary>
		[Test, Explicit ("Checks the migration batch-size experiment without estimating performance.")]
		public Task SmokeMigrationBatches ()
		{
			return CompareMigrationAsync (2000, 512, sweep: true);
		}

		static double ReadDuringMigration (OfflineImapAccount original, Guid inbox, int count, int sample, CancellationToken token)
		{
			// Rotate through complete pages, avoiding the two UIDs affected by the journal.
			int newest = count - sample * 7919 % (count / PageSize - 1) * PageSize;
			var ids = Enumerable.Range (0, PageSize).Select (i => new UniqueId (Validity, (uint) (newest - i))).ToArray ();
			long start = Stopwatch.GetTimestamp ();
			var page = original.CreateQuerySnapshot (inbox, Validity, ids).GetCachedPage (original, 0, PageSize, token);
			double elapsed = Stopwatch.GetElapsedTime (start).TotalMilliseconds;

			if (page.Rows.Count != PageSize || page.Rows.Any (row => row.Summary.Envelope == null || row.Summary.UniqueId != ids[row.ResultIndex]))
				throw new InvalidDataException ("Foreground query lost a confirmed Inbox row.");
			return elapsed;
		}

		static long SampleLength (FileInfo file)
		{
			file.Refresh ();
			return file.Exists ? file.Length : 0;
		}

		static async Task ObserveMigrationAsync (Task writer, OfflineImapAccount original, Guid inbox, int count,
			string path, CancellationToken token)
		{
			var db = new FileInfo (Path.Combine (path, "account.db"));
			var wal = new FileInfo (db.FullName + "-wal");
			var shm = new FileInfo (db.FullName + "-shm");
			var pages = new List<double> ();
			long initial = Environment.WorkingSet;
			long peak = initial, maxWal = 0, maxFiles = 0;
			int samples = 0;

			try {
				do {
					token.ThrowIfCancellationRequested ();
					long log = SampleLength (wal);

					maxFiles = Math.Max (maxFiles, SampleLength (db) + log + SampleLength (shm));
					maxWal = Math.Max (maxWal, log);
					peak = Math.Max (peak, Environment.WorkingSet);
					if (samples++ % 4 == 0)
						pages.Add (ReadDuringMigration (original, inbox, count, pages.Count, token));
					await Task.WhenAny (writer, Task.Delay (50, token));
				} while (!writer.IsCompleted);
			} finally {
				await writer;
			}

			maxFiles = Math.Max (maxFiles, SampleLength (db) + SampleLength (wal) + SampleLength (shm));
			ReportLatency ("Original Inbox cached 50-row query", pages);
			TestContext.Progress.WriteLine ($"{samples} samples: host working set start/peak={initial}/{peak}, " +
				$"candidate DB + WAL + SHM peak={maxFiles}, WAL peak={maxWal} bytes");
		}

		static void RunBatchMigration (string copy, string path, string checkpoint, int limit, int pauseAfter,
			WalMeter meter, CancellationToken token)
		{
			var pages = new List<double> ();
			var terms = new List<double> ();
			long start = Stopwatch.GetTimestamp ();

			meter.Start ();
			StartMigration (copy, path, true, token);
			CopyMigrationPages (copy, path, limit, true, pauseAfter, false, pages, token);

			// Include the closed checkpoint copy in setup, but run cancellation trials separately.
			string database = Path.Combine (path, "account.db");

			if (new FileInfo (database + "-wal") is { Exists: true, Length: > 0 })
				throw new InvalidDataException ("The cancellation checkpoint still has outstanding WAL frames.");
			File.Copy (database, Path.Combine (checkpoint, "account.db"));
			CopyMigrationPages (copy, path, limit, true, null, false, pages, token);
			meter.Report ("Import with checkpoint copy and reopen");

			meter.Start ();
			using (var db = OpenCandidate (path))
				BackfillTerms (db, limit, false, token, terms);
			meter.Report ("FTS backfill");

			meter.Start ();
			BuildMigrationIndexes (path, limit, true, token);
			var elapsed = Stopwatch.GetElapsedTime (start);

			meter.Report ("Secondary indexes and subject ordering");
			TestContext.Progress.WriteLine ($"{limit} rows through final index commit: {elapsed.TotalSeconds:F3} s, {meter.Pages ()} pager writes");
			ReportLatency ("Membership page through commit", pages);
			ReportLatency ("FTS batch through commit", terms);
		}

		static void MeasureRollback (string copy, string checkpoint, int limit, int pauseAfter, CancellationToken token)
		{
			using var db = OpenCandidate (checkpoint);
			var cursor = ReadCursor (db);
			var delays = new List<double> ();

			CheckSource (db, copy, true, token);
			Assert.That (cursor.Folder, Is.Zero);
			Assert.That (cursor.Position, Is.EqualTo (pauseAfter));
			using var source = new OfflineImapAccount (copy, AccountId, deferMessageLoad: true);
			var (folders, _) = ReadExportHeader (source.ExportSchema1Manifest (token));
			var page = source.ExportSchema1Page (folders[0].Key, cursor.LastUid, limit, token);
			var rows = page.Select ((m, i) => ExportMembership (m, folders[0], 0, cursor.Position + i)).ToArray ();

			Assert.That (rows, Has.Length.EqualTo (limit));
			// Request cancellation from inside the actual INSERT, not on a wall-clock timer that might
			// fire before the transaction starts. The existing writer observes it just before commit.
			ExecuteRecovery (db, $"""
				CREATE TEMP TRIGGER cancel_batch AFTER INSERT ON members WHEN new.uid={rows[limit / 2 - 1].Item.Row.Uid}
					BEGIN SELECT request_cancel(); END;
				""");
			for (int i = 0; i < 21; i++) {
				token.ThrowIfCancellationRequested ();
				using var request = new CancellationTokenSource ();
				long signal = 0;

				db.CreateFunction ("request_cancel", () => {
					signal = Stopwatch.GetTimestamp ();
					request.Cancel ();
					return 0;
				});
				try {
					WriteMigrationBatch (db, cursor, rows, limit, request.Token);
					Assert.Fail ("The cancelled batch was committed.");
				} catch (OperationCanceledException ex) when (signal != 0 && ex.CancellationToken == request.Token) {
					delays.Add (Stopwatch.GetElapsedTime (signal).TotalMilliseconds);
				}
				Assert.That (ReadCursor (db), Is.EqualTo (cursor));
				Assert.That (Scalar (db, "SELECT count(*) FROM members"), Is.EqualTo (pauseAfter));
				Assert.That (Scalar (db, "SELECT count(*) FROM gmail"), Is.EqualTo (pauseAfter));
			}

			ReportLatency ("Halfway through member INSERTs to completed rollback", delays);
		}

		static async Task CompareBatchSizesAsync (string legacy, string copy, DirectoryInfo directory, int count, int largeBatch,
			LegacyExport expected, byte[] digest, CancellationToken token)
		{
			int pauseAfter = count == 2000 ? 1024 : 204800;
			int[] limits = count == 2000 ? [128, 256, largeBatch] : [1024, largeBatch, 512, 2048, 200];
			using var original = new OfflineImapAccount (legacy, AccountId, deferMessageLoad: true);
			var idle = new List<double> ();

			for (int i = 0; i < 101; i++)
				idle.Add (ReadDuringMigration (original, expected.Folders[0], count, i, token));
			ReportLatency ("Idle cached 50-row query", idle);

			// Pair the first and last slots for each size so a slow interval is visible in the comparison.
			foreach (var (index, limit) in limits.Concat (limits.Reverse ()).Index ()) {
				string path = directory.CreateSubdirectory ($"deferred-{index}-{limit}").FullName;
				string checkpoint = directory.CreateSubdirectory ($"rollback-{index}-{limit}").FullName;
				using var meter = new WalMeter (path);

				TestContext.Progress.WriteLine ($"Deferred migration {index + 1}: {limit} rows per transaction");
				var writer = Task.Run (() => RunBatchMigration (copy, path, checkpoint, limit, pauseAfter, meter, token), token);

				await ObserveMigrationAsync (writer, original, expected.Folders[0], count, path, token);
				MeasureRollback (copy, checkpoint, limit, pauseAfter, token);
				VerifyMigration (copy, path, true, count, expected, digest, meter, token);
			}
		}
	}
}
