// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;
using NUnit.Framework;
using Choice = DoodleMail.Desktop.SearchRefinement.Choice;
using Field = DoodleMail.Desktop.SearchRefinement.Field;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Compares complete, ordered offline searches on the same plain IMAP Inbox as #67.
		/// </summary>
		/// <remarks>
		/// First means after synchronization, not a cold OS cache. Time the UI-free paths up to
		/// a verified snapshot, its first page and an unread refinement, not provisional matches
		/// or rendering. Each store replays and reverses the same edits on the shared peer.
		/// </remarks>
		[Test, Explicit ("Compares schema 1 and replica search on 250,000 messages for #67.")]
		public Task CompareInboxSearch ()
		{
			return CompareInboxSearchAsync (250000, 7);
		}

		/// <summary>
		/// Exercises both search paths with more than one page and one invoice in the edited prefix.
		/// </summary>
		[Test, Explicit ("Checks search benchmark parity on a small Inbox.")]
		public Task SmokeInboxSearch ()
		{
			return CompareInboxSearchAsync (10000, 2);
		}

		static async Task SynchronizeInboxExtrasAsync (WalMeter meter, OfflineImapAccount cache, ImapClient client, Guid key,
			IEnumerable<UniqueId> ids, CancellationToken cancellationToken)
		{
			var headers = new HeaderSet ([.. ImapSortCache.ImportanceHeaders, "List-Id", "List-Post", "List-Unsubscribe", "Sender", "Reply-To"]);

			meter.Start ();
			cache.SetSummaryPolicy (key, new OfflineImapSummaryPolicy (previews: true, headers: headers));
			foreach (var batch in ids.Chunk (OfflineImapAccount.SummaryFetchBatchSize))
				await cache.RefreshCachedPageExtrasAsync (client, key, batch, cancellationToken);
			cache.SetSummaryPolicy (key, null);
			meter.Report ("Schema 1 headers and previews");
		}

		static Task CompareInboxSearchAsync (int count, int repeats)
		{
			var server = new Server (count, objectId: false);
			int selected = count / 100;

			return WithReplicaAsync (server, async (path, client, inbox, _, cancellationToken) => {
				var directory = Directory.CreateDirectory (Path.Combine (path, "schema1")).FullName;

				try {
					using var meter = new WalMeter (directory);
					var key = await SynchronizeAsync (directory, meter, client, count, cancellationToken);
					using var cache = new OfflineImapAccount (directory, AccountId, true);
					var folder = cache.GetFolders ().Single (item => item.Key == key);
					var ids = cache.GetCachedServerUids (key, Validity, cancellationToken);

					await SynchronizeInboxExtrasAsync (meter, cache, client, key, ids, cancellationToken);

					using var replicaMeter = new WalMeter (path, "replica.db");
					var store = new OfflineMailStore (path, Guid.NewGuid ());

					replicaMeter.Start ();
					await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, cancellationToken);
					replicaMeter.Report ("Replica inventory including headers and previews");

					var search = new InvoiceSearch (count, selected, cancellationToken);
					Func<bool, SearchTimes> legacy = read => search.Schema1 (directory, cache, folder, read);
					Func<bool, SearchTimes> replica = read => search.Replica (store, key, read);

					TestContext.Progress.WriteLine ($"subject:Invoice, UID descending, {search.Invoices.Length} matches, first {PageSize} rows");
					legacy (false).Report ("Schema 1 first");
					replica (false).Report ("Replica first");
					MeasureWarmSearch (legacy, replica, repeats);

					meter.Start ();
					var index = cache.SearchIndex (key, SearchQuery.SubjectContains ("Invoice"), cancellationToken: cancellationToken);
					meter.Report ("Schema 1 warm SearchIndex only (#67)");

					Assert.That ((index.Examined, index.UnknownCount), Is.EqualTo ((count, 0)));
					Assert.That (index.Matches.Select (id => cache.GetCachedMembership (id)!.Uid).OrderDescending (), Is.EqualTo (search.Invoices));

					var prefix = cache.CreateQuerySnapshot (key, Validity, ids.Take (selected).ToArray ());
					var keys = prefix.GetCachedPage (cache, 0, selected, cancellationToken).Rows.Select (row => row.Summary.Key).ToArray ();

					Assert.That (keys, Has.Length.EqualTo (selected));
					foreach (bool read in new[] { true, false }) {
						cache.QueueFlagDelta (keys, read ? StoreAction.Add : StoreAction.Remove, MessageFlags.Seen);
						await cache.ReplayFlagChangesAsync (client, cancellationToken);
						Assert.That (cache.HasJournalEntries, Is.False);
						legacy (read).Report ($"Schema 1 after marking {selected} {(read ? "read" : "unread")}");
					}

					await inbox.OpenAsync (FolderAccess.ReadWrite, cancellationToken);
					foreach (bool read in new[] { true, false }) {
						var page = store.ReadImapPage ([key], count - selected, selected);
						var members = page.Messages.Select (item => item.Memberships.Single ().Key).ToArray ();

						Assert.That (members, Has.Length.EqualTo (selected));
						store.QueueImapFlagBatch (page, members, MessageFlags.Seen, read, cancellationToken);
						var held = await store.ReplayImapEditsAsync (store.AccountId, key, inbox, client.Capabilities, cancellationToken);

						Assert.That (held, Is.Null);
						replica (read).Report ($"Replica after marking {selected} {(read ? "read" : "unread")}");
					}
				} finally {
					MailboxPositions.ReleasePool (directory);
				}
			}, TimeSpan.FromHours (2));
		}

		readonly record struct SearchTimes (double Snapshot, double Page, double Details, double Refine)
		{
			/// <summary>
			/// Reports non-overlapping elapsed times, excluding verification and flag replay.
			/// </summary>
			internal void Report (string label)
			{
				TestContext.Progress.WriteLine ($"{label}: snapshot {Snapshot:F3} ms, page {Page:F3} ms, details {Details:F3} ms, refine {Refine:F3} ms");
			}
		}

		static void MeasureWarmSearch (Func<bool, SearchTimes> legacy, Func<bool, SearchTimes> replica, int repeats)
		{
			var oldSamples = new List<SearchTimes> ();
			var newSamples = new List<SearchTimes> ();

			for (int i = 0; i < repeats; i++) {
				if (i % 2 == 0) {
					newSamples.Add (replica (false));
					oldSamples.Add (legacy (false));
				} else {
					oldSamples.Add (legacy (false));
					newSamples.Add (replica (false));
				}
			}

			ReportWarmSearch ("Schema 1", oldSamples);
			ReportWarmSearch ("Replica", newSamples);
		}

		static void ReportWarmSearch (string label, List<SearchTimes> samples)
		{
			var visible = samples.Select (s => s.Snapshot + s.Page).ToList ();

			ReportLatency ($"{label} warm ordered snapshot", samples.Select (s => s.Snapshot).ToList ());
			ReportLatency ($"{label} warm first {PageSize} rows", samples.Select (s => s.Page).ToList ());
			ReportLatency ($"{label} warm snapshot + first page ({visible.Min ():F3}-{visible.Max ():F3} ms)", visible);
			ReportLatency ($"{label} warm refinement details", samples.Select (s => s.Details).ToList ());
			ReportLatency ($"{label} warm unread counts + selection", samples.Select (s => s.Refine).ToList ());
			ReportLatency ($"{label} warm through unread selection", samples.Select (s => s.Snapshot + s.Page + s.Details + s.Refine).ToList ());
		}

		sealed class InvoiceSearch
		{
			readonly FolderQuery query = FolderQuery.Parse ("subject:Invoice", MailSortField.Index, true, FolderFilter.All, SearchSyntax.Gmail, true);
			readonly SearchRefinement.Source source = new SearchRefinement.Source (new Choice (Field.Accounts, AccountId), new Choice (Field.Folders, "INBOX"));
			readonly CancellationToken cancellationToken;
			readonly HashSet<Choice> unread = [new Choice (Field.Status, "Unread")];
			readonly int prefixLength;

			/// <summary>
			/// Gets the expected descending Inbox UIDs independently of either cache's local keys.
			/// </summary>
			internal readonly uint[] Invoices;

			/// <summary>
			/// Captures a single parsed query and the synthetic peer's one-in-a-hundred subject rule.
			/// </summary>
			internal InvoiceSearch (int count, int prefixLength, CancellationToken cancellationToken)
			{
				this.prefixLength = prefixLength;
				this.cancellationToken = cancellationToken;
				Invoices = Enumerable.Range (1, count / 100).Reverse ().Select (i => (uint) i * 100).ToArray ();
			}

			void Check (IEnumerable<UniqueId> matches, IEnumerable<UniqueId> page, IEnumerable<UniqueId> filtered, bool read)
			{
				var expected = Invoices.Select (uid => (Validity, uid));
				var kept = Invoices.Where (uid => uid <= prefixLength ? !read : uid % 3 == 0);

				Assert.That (matches.Select (uid => (uid.Validity, uid.Id)), Is.EqualTo (expected));
				Assert.That (page.Select (uid => (uid.Validity, uid.Id)), Is.EqualTo (expected.Take (PageSize)));
				Assert.That (filtered.Select (uid => (uid.Validity, uid.Id)), Is.EqualTo (kept.Select (uid => (Validity, uid))));
			}

			/// <summary>
			/// Includes inventory verification and ordering, not just the schema 1 membership scan.
			/// </summary>
			internal SearchTimes Schema1 (string path, OfflineImapAccount cache, OfflineImapFolder folder, bool read)
			{
				var timer = Stopwatch.StartNew ();
				var result = ImapInbox.SearchCachedSnapshot (path, cache, folder, query.Criteria (false), query.Field, query.Descending,
					(_, _) => { }, () => Assert.Fail ("The synchronized Inbox must not fall back to IMAP."), cancellationToken)
					?? throw new InvalidDataException ("Missing ordered schema 1 result.");
				double snapshot = timer.Elapsed.TotalMilliseconds;

				timer.Restart ();
				var page = result.Snapshot.GetCachedPage (cache, 0, PageSize, cancellationToken);
				double first = timer.Elapsed.TotalMilliseconds;

				timer.Restart ();
				var rows = SearchRefinement.ReadSnapshot (cache, result.Snapshot, source, cancellationToken);
				double details = timer.Elapsed.TotalMilliseconds;

				timer.Restart ();
				var filtered = SearchRefinement.Apply (rows, unread, true, cancellationToken);
				var kept = filtered.Positions!.Select (i => result.Uids[i]).ToArray ();
				var subset = cache.CreateQuerySnapshot (folder.Key, Validity, kept);
				double refine = timer.Elapsed.TotalMilliseconds;

				var selected = subset.GetCachedPage (cache, 0, subset.Count, cancellationToken);

				Assert.That (filtered.Partial, Is.False);
				Check (result.Uids, page.Rows.Select (row => row.Summary.UniqueId), selected.Rows.Select (row => row.Summary.UniqueId), read);
				return new SearchTimes (snapshot, first, details, refine);
			}

			/// <summary>
			/// Uses the single-folder replica snapshot and the desktop's 512-row refinement batches.
			/// </summary>
			internal SearchTimes Replica (OfflineMailStore store, Guid folder, bool read)
			{
				var timer = Stopwatch.StartNew ();
				var result = store.CaptureImapResults ([folder], query.Field, query.Descending,
					query.Plan!.WithCondition (query.MembershipFlags (false)), cancellationToken);
				double snapshot = timer.Elapsed.TotalMilliseconds;

				timer.Restart ();
				var page = result.ReadRows (0, PageSize, cancellationToken);
				double first = timer.Elapsed.TotalMilliseconds;

				timer.Restart ();
				var rows = new SearchRefinement.Row[result.Count];

				for (int start = 0; start < rows.Length; start += 512) {
					foreach (var item in result.ReadRows (start, 512, cancellationToken))
						rows[item.Thread.Position] = SearchRefinement.FromReplica (source, item);
				}
				double details = timer.Elapsed.TotalMilliseconds;

				timer.Restart ();
				var filtered = SearchRefinement.Apply (rows, unread, true, cancellationToken);
				var subset = result.SelectPositions (filtered.Positions!, cancellationToken);
				double refine = timer.Elapsed.TotalMilliseconds;

				Assert.That (result.IsComplete, Is.True);
				Assert.That (result.Unconfirmed, Is.Zero);
				Assert.That (filtered.Partial, Is.False);
				Check (result.ReadMergeKeys (cancellationToken).Select (item => item.Uid), page.Select (item => item.Thread.UniqueId),
					subset.ReadMergeKeys (cancellationToken).Select (item => item.Uid), read);
				return new SearchTimes (snapshot, first, details, refine);
			}
		}
	}
}
