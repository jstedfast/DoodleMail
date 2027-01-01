// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using DoodleMail.Desktop;
using DoodleMail.Storage;
using MailKit;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		enum OrderBuild { Dirty, IndexLast, Sequential }

		readonly record struct SortRow (Guid Member, int Folder, uint Uid, long Received, string From, string To, string Subject);

		static readonly (MailSortField Field, string Column, bool Descending)[] SortFields = [
			(MailSortField.Index, "uid", true), (MailSortField.Date, "received", true),
			(MailSortField.From, "sender", false), (MailSortField.To, "recipient", false),
			(MailSortField.Subject, "subject", false)
		];

		static string SortExpression (string column, bool descending)
		{
			return column + (descending ? " DESC" : " ASC") + (column == "uid" ? string.Empty : ",uid");
		}

		static string SortIndex (string column, bool descending)
		{
			return $"CREATE INDEX sort_{column} ON sort_rows(folder,{SortExpression (column, descending)},member)";
		}

		static readonly string SequentialOrderRows = $"""
			SELECT p.member,p.folder,m.subject,p.uid FROM members p NOT INDEXED
			CROSS JOIN messages m ON m.id=p.message WHERE (p.flags & {(int) MessageFlags.Deleted})=0
			ORDER BY p.member
			""";

		/// <summary>
		/// Isolates first-build costs and compares page and complete membership orders for a large IMAP Inbox.
		/// </summary>
		/// <remarks>
		/// Uses pre-parsed sort values from one generation of the synthetic mailbox. The covering indexes are
		/// alternative designs on a static snapshot, not a synchronized sidecar or a production cache.
		/// </remarks>
		[Test, Explicit ("Compares sort plans on 250,000 synthetic plain IMAP messages for #67.")]
		public Task CandidateSorts ()
		{
			return CompareSortsAsync (250000);
		}

		/// <summary>
		/// Checks sort plans, UID tie-breaking and incremental changes on small disposable databases.
		/// </summary>
		[Test, Explicit ("Checks the sort workload without estimating performance.")]
		public Task SmokeSorts ()
		{
			return CompareSortsAsync (2000);
		}

		static SortRow CaptureSortRow (BaseRow row, IMessageSummary summary)
		{
			return new SortRow (row.Key, row.Folder, row.Uid, ImapSortCache.Value (summary, MailSortField.Date).Number,
				SortText (summary, MailSortField.From), SortText (summary, MailSortField.To), SortText (summary, MailSortField.Subject));
		}

		static string SortText (IMessageSummary summary, MailSortField field)
		{
			return ImapSortCache.Value (summary, field).Text ?? throw new InvalidDataException ($"Missing {field} sort key.");
		}

		static async Task CompareSortsAsync (int count)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (1));
			var directory = Directory.CreateTempSubdirectory ("doodlemail-sorts-");
			Guid[] folders = [Guid.NewGuid (), Guid.NewGuid (), Guid.NewGuid ()];
			var captured = new List<SortRow> (count + 202);

			try {
				var inputs = await CaptureInputsAsync (directory.FullName, count, stop.Token, captured);
				var rows = captured.GetRange (0, count + 2);
				var inbox = rows.Where (row => row.Folder == 0).ToArray ();
				var expected = ExpectedOrder (inbox, MailSortField.Subject, false);
				var work = directory.CreateSubdirectory ("work").FullName;

				Assert.That (inbox, Has.Length.EqualTo (count));
				Assert.That (inbox.Select (row => row.Received), Is.Not.Ordered);
				Assert.That (inbox.Select (row => row.Received).Distinct ().Count (), Is.LessThan (count));
				Assert.That (inbox.Any (row => row.To.Length == 0), Is.True);
				TestContext.Progress.WriteLine ($"{count} messages, distinct From={inbox.Select (r => r.From).Distinct ().Count ()}, " +
					$"To={inbox.Select (r => r.To).Distinct ().Count ()}, WAL/FULL");

				foreach (var layout in new[] { Layout.Selective, Layout.Split }) {
					var path = directory.CreateSubdirectory (layout.ToString ()).FullName;
					using var db = OpenCandidate (path);

					CreateCandidate (db, layout, folders);
					for (int start = 0; start < count; start += 200) {
						stop.Token.ThrowIfCancellationRequested ();
						InsertInputs (db, layout, new ArraySegment<Input> (inputs, start, 200));
					}
					InsertInputs (db, layout, new ArraySegment<Input> (inputs, count, 2));
				}

				// Reopen a fresh copy of the same closed seed for each build. Reverse the second pass.
				(Layout Layout, OrderBuild Build)[] trials = [
					(Layout.Selective, OrderBuild.Dirty), (Layout.Split, OrderBuild.Dirty),
					(Layout.Split, OrderBuild.IndexLast), (Layout.Split, OrderBuild.Sequential),
					(Layout.Selective, OrderBuild.Sequential)
				];

				foreach (var (layout, build) in trials.Concat (trials.Reverse ())) {
					stop.Token.ThrowIfCancellationRequested ();
					File.Copy (Path.Combine (directory.FullName, layout.ToString (), "account.db"), Path.Combine (work, "account.db"), true);
					MeasureFirstOrder (work, layout, build, inputs, expected);
				}

				var split = Path.Combine (directory.FullName, Layout.Split.ToString ());

				MeasureSortFields (split, rows, inbox);
				await ReportIndexSizesAsync (split);
			} finally {
				directory.Delete (true);
			}
		}

		static string OrderPlan (SqliteConnection db, string sql)
		{
			using var cmd = db.CreateCommand ();
			var steps = new List<string> ();

			cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
			using var reader = cmd.ExecuteReader ();

			while (reader.Read ())
				steps.Add (reader.GetString (3));

			return string.Join (" -> ", steps);
		}

		static void MeasureFirstOrder (string path, Layout layout, OrderBuild build, Input[] inputs, Guid[] expected)
		{
			using var meter = new WalMeter (path);
			using var db = OpenCandidate (path);
			string source = build == OrderBuild.Sequential ? SequentialOrderRows : DirtyOrderRows;
			const string query = "SELECT member FROM ordering WHERE folder=0 ORDER BY subject,uid";

			TestContext.Progress.WriteLine ($"{layout} {build}, SQLite {db.ServerVersion}");
			TestContext.Progress.WriteLine (OrderPlan (db, source));
			Assert.That (Scalar (db, "SELECT EXISTS(SELECT 1 FROM ordering)"), Is.Zero);
			int before = meter.CacheMisses ();

			meter.Start ();
			if (build == OrderBuild.Dirty) {
				UpdateOrdering (db);
			} else {
				// Only a new, empty projection can defer the secondary index until all ordered rows exist.
				using var tx = db.BeginTransaction ();
				using var cmd = db.CreateCommand ();

				cmd.Transaction = tx;
				cmd.CommandText = $"""
					DROP INDEX subjects;
					INSERT INTO ordering {source};
					{SubjectIndex};
					DELETE FROM dirty;
					""";
				cmd.ExecuteNonQuery ();
				tx.Commit ();
			}
			meter.Report ("Build subject order");
			TestContext.Progress.WriteLine ($"Pager misses: {meter.CacheMisses () - before}");
			meter.Start ();
			var keys = ReadKeys (db, query);
			meter.Report ("Read subject order");
			Assert.That (keys.SequenceEqual (expected), Is.True);
			Assert.That (Scalar (db, "SELECT count(*) FROM dirty"), Is.Zero);

			ApplyPatch (db, layout, new ArraySegment<Input> (inputs, 0, 1), Patch.Subject, "Invoice 000");
			Assert.That (Scalar (db, "SELECT count(*) FROM dirty"), Is.EqualTo (1));
			UpdateOrdering (db);
			Assert.That (ReadKeys (db, query + " LIMIT 1"), Is.EqualTo (new[] { inputs[0].Row.Key }));
		}

		static Guid[] ExpectedOrder (SortRow[] inbox, MailSortField field, bool descending)
		{
			IOrderedEnumerable<SortRow> sorted;

			if (field is MailSortField.Index or MailSortField.Date) {
				Func<SortRow, long> number = field == MailSortField.Index ? row => row.Uid : row => row.Received;

				sorted = descending ? inbox.OrderByDescending (number) : inbox.OrderBy (number);
			} else {
				Func<SortRow, string> text = field switch {
					MailSortField.From => row => row.From,
					MailSortField.To => row => row.To,
					MailSortField.Subject => row => row.Subject,
					_ => throw new ArgumentOutOfRangeException (nameof (field))
				};

				sorted = descending ? inbox.OrderByDescending (text, StringComparer.OrdinalIgnoreCase) :
					inbox.OrderBy (text, StringComparer.OrdinalIgnoreCase);
			}

			return sorted.ThenBy (row => row.Uid).Select (row => row.Member).ToArray ();
		}

		static void WriteSortRows (SqliteConnection db, IEnumerable<SortRow> rows)
		{
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = """
				CREATE TABLE sort_rows (folder INTEGER NOT NULL, uid INTEGER NOT NULL, member TEXT NOT NULL,
					received INTEGER NOT NULL, sender TEXT NOT NULL COLLATE IMAP_TEXT,
					recipient TEXT NOT NULL COLLATE IMAP_TEXT, subject TEXT NOT NULL COLLATE IMAP_TEXT,
					PRIMARY KEY(folder,uid)) WITHOUT ROWID
				""";
			cmd.ExecuteNonQuery ();
			InsertSortRows (tx, rows);
			tx.Commit ();
		}

		static void InsertSortRows (SqliteTransaction tx, IEnumerable<SortRow> rows)
		{
			using var cmd = tx.Connection!.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = "INSERT INTO sort_rows VALUES ($folder,$uid,$member,$received,$sender,$recipient,$subject)";
			foreach (var name in new[] { "$folder", "$uid", "$member", "$received", "$sender", "$recipient", "$subject" })
				cmd.Parameters.AddWithValue (name, DBNull.Value);

			foreach (var row in rows) {
				cmd.Parameters["$folder"].Value = row.Folder;
				cmd.Parameters["$uid"].Value = row.Uid;
				cmd.Parameters["$member"].Value = row.Member;
				cmd.Parameters["$received"].Value = row.Received;
				cmd.Parameters["$sender"].Value = row.From;
				cmd.Parameters["$recipient"].Value = row.To;
				cmd.Parameters["$subject"].Value = row.Subject;
				cmd.ExecuteNonQuery ();
			}
		}

		static void MeasureSortFields (string path, List<SortRow> rows, SortRow[] inbox)
		{
			using var meter = new WalMeter (path);
			using var db = OpenCandidate (path);
			using var cmd = db.CreateCommand ();
			string visible = $"folder=0 AND (flags & {(int) MessageFlags.Deleted})=0";

			db.CreateCollation ("IMAP_TEXT", StringComparer.OrdinalIgnoreCase.Compare);
			MeasureOrderRead (db, "Existing Index", $"SELECT member FROM members WHERE {visible} ORDER BY uid DESC",
				ExpectedOrder (inbox, MailSortField.Index, true), samplePages: true);
			MeasureOrderRead (db, "Existing Date", $"""
				SELECT p.member FROM members p JOIN messages m ON m.id=p.message
				WHERE {visible} ORDER BY m.ticks DESC,p.uid
				""", ExpectedOrder (inbox, MailSortField.Date, true));

			MeasureProjection (db, meter, rows, inbox, SortFields);

			// Compare alternative single-index choices. IMAP REVERSE ARRIVAL keeps mailbox ties ascending;
			// reversing the entire local list also reverses the UIDs within each group.
			var oldest = ExpectedOrder (inbox, MailSortField.Date, false);
			var newest = ExpectedOrder (inbox, MailSortField.Date, true);
			var reversed = oldest.Reverse ().ToArray ();
			const string chronological = "SELECT member FROM sort_rows INDEXED BY sort_chronological WHERE folder=0 ORDER BY received";

			Assert.That (reversed.SequenceEqual (newest), Is.False);
			cmd.CommandText = "CREATE INDEX sort_chronological ON sort_rows(folder,received,uid,member)";
			meter.Start ();
			cmd.ExecuteNonQuery ();
			meter.Report ("Alternative Date index");
			MeasureOrderRead (db, "Chronological", chronological + " ASC,uid ASC", oldest, samplePages: true);
			MeasureOrderRead (db, "Reverse arrival", chronological + " DESC,uid ASC", newest, samplePages: true);
			MeasureOrderRead (db, "Reverse list", chronological + " DESC,uid DESC", reversed, samplePages: true);
		}

		static void MeasureProjection (SqliteConnection db, WalMeter meter, IEnumerable<SortRow> rows, SortRow[] inbox,
			IEnumerable<(MailSortField Field, string Column, bool Descending)> fields)
		{
			using var cmd = db.CreateCommand ();

			meter.Start ();
			WriteSortRows (db, rows);
			meter.Report ("Write visible sort values");

			foreach (var (field, column, descending) in fields) {
				foreach (bool reverse in new[] { false, true }) {
					bool desc = descending != reverse;
					var expected = ExpectedOrder (inbox, field, desc);
					string order = SortExpression (column, desc);
					string sql = $"SELECT member FROM sort_rows WHERE folder=0 ORDER BY {order}";

					if (field != MailSortField.Index && !reverse) {
						MeasureOrderRead (db, $"Unindexed {field}", sql, expected);
						cmd.CommandText = SortIndex (column, desc);
						meter.Start ();
						cmd.ExecuteNonQuery ();
						meter.Report ($"Index {field}");
					}
					MeasureOrderRead (db, $"Indexed {field} {(desc ? "DESC" : "ASC")}", sql, expected, samplePages: true);
				}
			}
		}

		static void MeasureOrderRead (SqliteConnection db, string label, string sql, Guid[] expected, bool samplePages = false)
		{
			string page = sql + $" LIMIT {PageSize}";
			var timer = Stopwatch.StartNew ();
			var first = ReadKeys (db, page);
			double firstPage = timer.Elapsed.TotalMilliseconds;

			Assert.That (first, Is.EqualTo (expected[..PageSize]));
			timer.Restart ();
			var keys = ReadKeys (db, sql);
			double full = timer.Elapsed.TotalMilliseconds;

			Assert.That (keys.SequenceEqual (expected), Is.True, label);
			timer.Restart ();
			keys = ReadKeys (db, sql);
			timer.Stop ();
			Assert.That (keys.SequenceEqual (expected), Is.True, label);
			TestContext.Progress.WriteLine ($"{label}: first {PageSize} {firstPage:F3} ms, all {full:F2} ms, repeat {timer.Elapsed.TotalMilliseconds:F2} ms");
			var plan = OrderPlan (db, sql);
			var pagePlan = OrderPlan (db, page);

			TestContext.Progress.WriteLine (plan);
			if (pagePlan != plan)
				TestContext.Progress.WriteLine ($"Page plan: {pagePlan}");

			if (samplePages) {
				var samples = new List<double> ();

				for (int i = 0; i < 31; i++) {
					timer.Restart ();
					var result = ReadKeys (db, page);
					timer.Stop ();
					samples.Add (timer.Elapsed.TotalMilliseconds);
					Assert.That (result, Is.EqualTo (first));
				}
				ReportLatency ("Warm first page", samples);
			}
		}
	}
}
