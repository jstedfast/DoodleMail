// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using DoodleMail.Storage;
using MailKit;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		enum LiveIndexes { Mailbox, Received, All }

		/// <summary>
		/// Compares the ongoing cost of mailbox order, adding received order, and maintaining all five orders.
		/// </summary>
		/// <remarks>
		/// Replays identical edits against copies of a closed Split seed. Each transaction starts with a fresh
		/// connection and WAL so that the optional dbstat audit can attribute writes to existing index pages.
		/// </remarks>
		[Test, Explicit ("Measures incremental sort maintenance on a 250,000-message plain IMAP Inbox for #67.")]
		public Task CandidateMaintenance ()
		{
			return CompareMaintenanceAsync (250000);
		}

		/// <summary>
		/// Checks the live sort projections, search results and write isolation on small disposable databases.
		/// </summary>
		[Test, Explicit ("Checks the maintenance workload without estimating performance.")]
		public Task SmokeMaintenance ()
		{
			return CompareMaintenanceAsync (2000);
		}

		static SqliteConnection OpenMaintenance (string path)
		{
			var db = OpenCandidate (path);

			db.CreateCollation ("IMAP_TEXT", StringComparer.OrdinalIgnoreCase.Compare);
			return db;
		}

		static async Task CompareMaintenanceAsync (int count)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (1));
			var directory = Directory.CreateTempSubdirectory ("doodlemail-maintenance-");
			var orders = new List<SortRow> (count + 202);

			try {
				var inputs = await CaptureInputsAsync (directory.FullName, count, stop.Token, orders);
				var seed = directory.CreateSubdirectory ("seed").FullName;

				using (var db = OpenMaintenance (seed)) {
					using var cmd = db.CreateCommand ();

					CreateCandidate (db, Layout.Split, [Guid.NewGuid (), Guid.NewGuid (), Guid.NewGuid ()]);
					// Replace the earlier lazy subject-only experiment rather than measuring both at once.
					cmd.CommandText = """
						DROP TRIGGER new_order;
						DROP TRIGGER lost_order;
						DROP TRIGGER visibility;
						DROP TRIGGER subject_change;
						DROP TABLE dirty;
						DROP TABLE ordering;
						""";
					cmd.ExecuteNonQuery ();
					for (int start = 0; start < count; start += 200) {
						stop.Token.ThrowIfCancellationRequested ();
						InsertInputs (db, Layout.Split, new ArraySegment<Input> (inputs, start, 200));
					}
					InsertInputs (db, Layout.Split, new ArraySegment<Input> (inputs, count, 2));
					WriteSortRows (db, orders.GetRange (0, count + 2));
					cmd.CommandText = """
						CREATE TRIGGER remove_sort AFTER DELETE ON members BEGIN
							DELETE FROM sort_rows WHERE folder=old.folder AND uid=old.uid;
						END
						""";
					cmd.ExecuteNonQuery ();
				}

				foreach (var indexes in Enum.GetValues<LiveIndexes> ()) {
					var path = directory.CreateSubdirectory (indexes.ToString ()).FullName;

					File.Copy (Path.Combine (seed, "account.db"), Path.Combine (path, "account.db"));
					TestContext.Progress.WriteLine ($"{count} messages, {indexes} indexes, WAL/FULL");
					using var meter = new WalMeter (path);

					using (var db = OpenMaintenance (path)) {
						using var cmd = db.CreateCommand ();

						foreach (var (field, column, descending) in SortFields) {
							if (field == MailSortField.Index || indexes == LiveIndexes.Mailbox ||
								(indexes == LiveIndexes.Received && field != MailSortField.Date))
								continue;

							cmd.CommandText = SortIndex (column, descending);
							cmd.ExecuteNonQuery ();
						}
					}
					var run = new MaintenanceRun (path, meter, orders.Take (count).ToArray (), stop.Token);

					await run.ReplayAsync (inputs, orders.GetRange (count + 2, 200));
					await ReportIndexSizesAsync (path);
				}
			} finally {
				directory.Delete (true);
			}
		}

		sealed class MaintenanceRun
		{
			static readonly string[] allTrees = ["sort_rows", "sort_received", "sort_sender", "sort_recipient", "sort_subject"];
			readonly string path;
			readonly WalMeter meter;
			readonly CancellationToken token;
			SortRow[] inbox;

			/// <summary>
			/// Keeps an independent, UID-ordered reference inventory for one clone of the initial database.
			/// </summary>
			internal MaintenanceRun (string path, WalMeter meter, SortRow[] inbox, CancellationToken token)
			{
				this.path = path;
				this.meter = meter;
				this.inbox = inbox;
				this.token = token;
			}

			/// <summary>
			/// Replays flag edits, individual sort field corrections, arrivals and expunges with no protocol I/O.
			/// </summary>
			internal async Task ReplayAsync (Input[] inputs, List<SortRow> arrivals)
			{
				int count = inbox.Length;
				var prefix = new ArraySegment<Input> (inputs, 0, count / 100);
				var scattered = inputs.Take (count).Chunk (100).Select (block => block.First (item => item.Row.Flags == MessageFlags.None)).ToArray ();

				await SetSeenAsync ("Contiguous read", prefix, true);
				await SetSeenAsync ("Contiguous unread", prefix, false);
				await SetSeenAsync ("Scattered read", scattered, true);
				await SetSeenAsync ("Repeat read", scattered, true, repeat: true);
				await SetSeenAsync ("Scattered unread", scattered, false);
				await CorrectFieldsAsync (inputs);

				inbox = [.. inbox, .. arrivals];
				await MeasureAsync ("200 arrivals", tx => {
					InsertInputs (tx, Layout.Split, new ArraySegment<Input> (inputs, count + 2, 200));
					InsertSortRows (tx, arrivals);
				}, allTrees);

				inbox = inbox[200..];
				await MeasureAsync ("200 expunges", tx => ApplyPatch (tx, Layout.Split, new ArraySegment<Input> (inputs, 0, 200), Patch.Expunge), allTrees);
				using var db = OpenMaintenance (path);

				Assert.That (ReadKeys (db, "SELECT member FROM sort_rows WHERE folder<>0 ORDER BY folder"),
					Is.EqualTo (new[] { inputs[count].Row.Key, inputs[count + 1].Row.Key }));
			}

			async Task SetSeenAsync (string label, ArraySegment<Input> batch, bool seen, bool repeat = false)
			{
				int flags = seen ? (int) MessageFlags.Seen : 0;

				await MeasureAsync (label, tx => ApplyPatch (tx, Layout.Split, batch, Patch.Flags, flags), [], repeat ? 0 : batch.Count);
				using var db = OpenMaintenance (path);
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "SELECT flags FROM members WHERE member=$member";
				var member = cmd.Parameters.Add ("$member", SqliteType.Text);

				foreach (var item in batch) {
					member.Value = item.Row.Key;
					Assert.That (cmd.ExecuteScalar (), Is.EqualTo (flags));
				}
			}

			async Task CorrectFieldsAsync (Input[] inputs)
			{
				const string subject = "Re: Invoice 000";
				var summary = new MessageSummary (0) {
					Envelope = new Envelope { Subject = subject },
					InternalDate = new DateTimeOffset (2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
				};
				var positions = Enumerable.Range (0, 200).Select (i => i * inbox.Length / 200).ToArray ();

				summary.Envelope.From.Add (new MailboxAddress ("Revised author", "fixedfrom@example.test"));
				summary.Envelope.To.Add (new MailboxAddress ("Revised recipient", "fixedto@example.test"));
				var value = CaptureSortRow (inputs[0].Row, summary);

				foreach (var (field, column, _) in SortFields.Skip (1)) {
					(string Source, object Raw, object Key) correction = field switch {
						MailSortField.Date => ("ticks", value.Received, value.Received),
						MailSortField.From => ("author", summary.Envelope.From.ToString (), value.From),
						MailSortField.To => ("recipient", summary.Envelope.To.ToString (), value.To),
						MailSortField.Subject => ("subject", subject, value.Subject),
						_ => throw new ArgumentOutOfRangeException (nameof (field))
					};
					foreach (int i in positions) {
						var old = inbox[i];

						inbox[i] = field switch {
							MailSortField.Date => old with { Received = value.Received },
							MailSortField.From => old with { From = value.From },
							MailSortField.To => old with { To = value.To },
							MailSortField.Subject => old with { Subject = value.Subject },
							_ => throw new ArgumentOutOfRangeException (nameof (field))
						};
					}

					Action<SqliteTransaction> correct = tx => {
						using var cmd = tx.Connection!.CreateCommand ();

						cmd.Transaction = tx;
						cmd.CommandText = $"""
							UPDATE messages SET {correction.Source}=$raw WHERE id=(SELECT message FROM members WHERE member=$member)
								AND {correction.Source} IS NOT $raw;
							UPDATE sort_rows SET {column}=$key WHERE (folder,uid) IN
								(SELECT folder,uid FROM members WHERE message=(SELECT message FROM members WHERE member=$member))
								AND {column} IS NOT $key;
							""";
						cmd.Parameters.AddWithValue ("$raw", correction.Raw);
						cmd.Parameters.AddWithValue ("$key", correction.Key);
						var member = cmd.Parameters.Add ("$member", SqliteType.Text);

						foreach (int i in positions) {
							member.Value = inbox[i].Member;
							cmd.ExecuteNonQuery ();
						}
					};

					await MeasureAsync ($"Correct {field}", correct, ["sort_rows", $"sort_{column}"],
						field == MailSortField.Date ? 2 * positions.Length : null);
					if (field is MailSortField.From or MailSortField.To) {
						using var db = OpenMaintenance (path);
						string term = field == MailSortField.From ? "author:FIXEDFROM" : "recipient:FIXEDTO";
						var matches = ReadKeys (db, $"""
							SELECT p.member FROM terms JOIN members p ON p.message=terms.rowid
							WHERE terms MATCH '{term}' AND p.folder=0 ORDER BY p.uid
							""");

						Assert.That (matches, Is.EqualTo (positions.Select (i => inbox[i].Member)));
					}
					if (field == MailSortField.Subject)
						await MeasureAsync ("Repeat subject", correct, [], 0);
				}
			}

			async Task MeasureAsync (string label, Action<SqliteTransaction> write, string[] affected, int? expectedChanges = null)
			{
				token.ThrowIfCancellationRequested ();
				var map = await ReadDbStatAsync (path, "SELECT name,pageno FROM dbstat WHERE name GLOB 'sort_*'");

				using (var db = OpenMaintenance (path)) {
					long before = Scalar (db, "SELECT total_changes()");

					if (map != null && new FileInfo (db.DataSource + "-wal") is { Exists: true, Length: > 0 })
						throw new InvalidDataException ("The write audit requires a fresh WAL.");

					meter.Start ();
					using (var tx = db.BeginTransaction ()) {
						write (tx);
						tx.Commit ();
					}
					meter.Report (label);
					if (expectedChanges.HasValue)
						Assert.That (Scalar (db, "SELECT total_changes()") - before, Is.EqualTo (expectedChanges.Value));
					if (map != null)
						CheckWrites (db, map, affected);
				}

				using var reader = OpenMaintenance (path);

				meter.Start ();
				var hits = FindInvoices (reader);
				meter.Report ("First search");

				Assert.That (hits.SequenceEqual (inbox.Where (row => row.Subject.StartsWith ("Invoice", StringComparison.Ordinal))
					.Select (row => row.Member)), Is.True, "Stale subject search results.");
				foreach (var (field, column, descending) in SortFields) {
					token.ThrowIfCancellationRequested ();
					string sql = $"SELECT member FROM sort_rows WHERE folder=0 ORDER BY {SortExpression (column, descending)}";
					var expected = ExpectedOrder (inbox, field, descending);
					var timer = Stopwatch.StartNew ();
					var page = ReadKeys (reader, sql + $" LIMIT {PageSize}");
					double first = timer.Elapsed.TotalMilliseconds;

					timer.Restart ();
					var keys = ReadKeys (reader, sql);
					timer.Stop ();
					TestContext.Progress.WriteLine ($"{field}: first {PageSize} {first:F3} ms, all {timer.Elapsed.TotalMilliseconds:F2} ms");
					Assert.That (page, Is.EqualTo (expected[..PageSize]));
					Assert.That (keys.SequenceEqual (expected), Is.True, $"Stale {field} order after {label}.");
				}
			}

			static void CheckWrites (SqliteConnection db, string map, string[] affected)
			{
				var pages = WrittenPages (db);
				var trees = map.Split ('\n', StringSplitOptions.RemoveEmptyEntries).Select (line => line.Split ('|'))
					.GroupBy (row => row[0]).ToArray ();
				var touched = trees.Where (tree => tree.Any (row => pages.Contains (int.Parse (row[1])))).Select (tree => tree.Key).ToArray ();

				TestContext.Progress.WriteLine ($"Existing sort trees written: [{string.Join (", ", touched)}]");
				Assert.That (touched, Is.EquivalentTo (affected.Intersect (trees.Select (tree => tree.Key))));
			}
		}
	}
}
