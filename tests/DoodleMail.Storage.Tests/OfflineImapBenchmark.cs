// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	/// <summary>
	/// Measures the schema 1 cache through the desktop's UI-free IMAP paths on disposable synthetic mail.
	/// </summary>
	[TestFixture, NonParallelizable]
	public partial class OfflineImapBenchmark
	{
		const uint Validity = 17;
		const int PageSize = 50;
		const string AccountId = "offline-benchmark";

		/// <summary>
		/// Runs the primary 250,000-message workload without server object or thread identifiers.
		/// </summary>
		[Test, Explicit ("Creates a large disposable IMAP cache without OBJECTID.")]
		public Task Schema1Plain ()
		{
			return RunAsync (250000, objectId: false);
		}

		/// <summary>
		/// Runs the original 250,000-message OBJECTID workload for issue #67.
		/// </summary>
		[Test, Explicit ("Creates a large disposable IMAP cache and measures foreground reads during synchronization.")]
		public Task Schema1 ()
		{
			return RunAsync (250000, objectId: true);
		}

		/// <summary>
		/// Exercises the plain IMAP workload, including client-side threading, with a small Inbox.
		/// </summary>
		[Test, Explicit ("Checks the benchmark without OBJECTID on a small cache.")]
		public Task SmokePlain ()
		{
			return RunAsync (2000, objectId: false);
		}

		/// <summary>
		/// Exercises the OBJECTID workload with a small Inbox to check the harness, not to estimate performance.
		/// </summary>
		[Test, Explicit ("Checks the benchmark and its synthetic peer on a small cache.")]
		public Task Smoke ()
		{
			return RunAsync (2000, objectId: true);
		}

		static async Task RunAsync (int count, bool objectId)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (2));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var server = new Server (count, objectId);
			var directory = Directory.CreateTempSubdirectory ("doodlemail-schema1-");

			TestContext.Progress.WriteLine (objectId ? "IMAP with OBJECTID" : "IMAP without OBJECTID");
			listener.Start ();
			try {
				using var meter = new WalMeter (directory.FullName);
				var port = ((IPEndPoint) listener.LocalEndpoint).Port;
				var peer = server.ServeAsync (listener, stop.Token);
				Guid interrupted;

				try {
					using var client = new ImapClient ();

					await client.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.None, stop.Token);
					Assert.That (client.Capabilities.Contains (ImapCapability.ObjectID), Is.EqualTo (objectId));
					var folder = await SynchronizeAsync (directory.FullName, meter, client, count, stop.Token);

					MailboxPositions.ReleasePool (directory.FullName);
					interrupted = await MeasureCacheAsync (directory.FullName, meter, client, server, folder, count, stop.Token);
				} finally {
					await peer;
				}

				server.InterruptStore = false;
				var retry = server.ServeAsync (listener, stop.Token);
				try {
					using var reconnected = new ImapClient ();
					int before = server.Stores;

					await reconnected.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.None, stop.Token);
					meter.Start ();
					using var cache = new OfflineImapAccount (directory.FullName, AccountId, true);

					await cache.ReplayFlagChangesAsync (reconnected, stop.Token);
					meter.Report ("Reopen + recover interrupted STORE");
					Assert.That (cache.HasJournalEntries, Is.False);
					Assert.That (cache.GetCachedMembership (interrupted)?.IsSeen, Is.False);
					Assert.That (server.Stores, Is.EqualTo (before), "The peer applied the interrupted STORE; do not send it twice.");
					await reconnected.DisconnectAsync (true, stop.Token);
				} finally {
					await retry;
				}

				await ReportIndexSizesAsync (directory.FullName);
			} finally {
				MailboxPositions.ReleasePool (directory.FullName);
				directory.Delete (true);
			}
		}

		static async Task<Guid> SynchronizeAsync (string directory, WalMeter meter, ImapClient client, int count, CancellationToken token)
		{
			using var cache = new OfflineImapAccount (directory, AccountId, true);
			var cursor = new SummaryBackfill (descending: true);

			TestContext.Progress.WriteLine ($"{count} messages, {RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}, " +
				$"{Environment.ProcessorCount} processors, SQLite {SQLitePCL.raw.sqlite3_libversion ().utf8_to_string ()}");
			meter.Start ();
			await cache.DiscoverFoldersAsync (client, token);
			var key = cache.GetFolders ().Single (folder => folder.FullName == "INBOX").Key;
			var inbox = await cache.OpenReadOnlyFolderAsync (client, key, token);
			var map = new MailboxPositions (directory, key, Validity, count, (uint) count + 1);

			Assert.That (inbox.Count, Is.EqualTo (count));
			cursor.NeedsPage (inbox);
			while (!await cursor.DiscoverAsync (map, () => inbox.SearchAsync (SearchQuery.All, token),
				() => map.MatchesWindow (inbox), ids => cache.SeedMessageUids (key, Validity, ids, token), token)) {
				Assert.That (map.MatchesWindow (inbox), Is.True);
			}
			meter.Report ("Discover + seed UID inventory");
			Assert.That (map.ReadSeedProgress (), Is.EqualTo (count));

			meter.Start ();
			cursor.ResumeCoverage (map, cache.GetEnvelopeCoverageToken (key));
			while (cursor.Offset < count) {
				var page = cursor.Page (OfflineImapAccount.SummaryFetchBatchSize);
				var missing = cache.CreateQuerySnapshot (key, Validity, page).GetMissingEnvelopeUids (cache, token);
				int fetched = await SummaryBackfill.FetchEnvelopesAsync (cache, client, key, Validity, missing, token);

				if (fetched != page.Length)
					throw new InvalidDataException ("Initial synchronization returned an incomplete page.");

				cursor.VerifyPage (map, page.Length, true);
				cursor.Advance (page.Length);
			}
			meter.Report ("Initial base summaries");
			Assert.That (cache.GetCachedEnvelopeCount (key), Is.EqualTo (count));
			return key;
		}

		static OfflineImapQueryPage VisiblePage (OfflineImapAccount cache, MailboxPositions map, Guid key, int offset, CancellationToken token)
		{
			var ids = map.ReadSnapshot (offset, PageSize, true) ?? throw new InvalidDataException ("Missing UID snapshot.");
			var page = cache.CreateQuerySnapshot (key, Validity, ids).GetCachedPage (cache, 0, PageSize, token);

			if (page.Rows.Count != PageSize || page.Rows.Any (row => row.Summary.Envelope == null || row.Summary.UniqueId != ids[row.ResultIndex]))
				throw new InvalidDataException ("The visible page does not match the synchronized window.");

			return page;
		}

		static void ReportLatency (string label, List<double> samples)
		{
			Assert.That (samples, Is.Not.Empty);
			samples.Sort ();
			double median = (samples[(samples.Count - 1) / 2] + samples[samples.Count / 2]) / 2;
			double p95 = samples[(int) Math.Ceiling (0.95 * samples.Count) - 1];

			TestContext.Progress.WriteLine ($"{label}: n={samples.Count}, median {median:F3} ms, p95 {p95:F3} ms");
		}

		static async Task BackfillAsync (OfflineImapAccount cache, ImapClient client, Guid key, UniqueId[] ids, bool previews, CancellationToken token)
		{
			var policy = previews ? new OfflineImapSummaryPolicy (previews: true) :
				new OfflineImapSummaryPolicy (headers: new HeaderSet (["List-Id", "List-Unsubscribe"]));

			cache.SetSummaryPolicy (key, policy);
			foreach (var batch in ids.Chunk (OfflineImapAccount.SummaryFetchBatchSize)) {
				if (previews)
					await cache.RefreshCachedPageExtrasAsync (client, key, batch, token);
				else
					await ListCleanup.CachePageAsync (cache, client, key, batch, token);
			}
		}

		static async Task MeasurePreviewsAsync (WalMeter meter, OfflineImapAccount cache, ImapClient client, Guid key,
			MailboxPositions map, UniqueId[] ids, OfflineImapMessageSummary[] originals, CancellationToken token)
		{
			var pages = new List<double> ();
			var opens = new List<double> ();

			meter.Start ();
			var sync = BackfillAsync (cache, client, key, ids, true, token);
			try {
				while (!sync.IsCompleted) {
					// Give each operation its own chance to contend with the writer.
					if (pages.Count == opens.Count) {
						int offset = pages.Count * 7919 % (ids.Length / PageSize) * PageSize;
						long start = Stopwatch.GetTimestamp ();

						VisiblePage (cache, map, key, offset, token);
						pages.Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
					} else {
						var row = originals[opens.Count % originals.Length];
						long start = Stopwatch.GetTimestamp ();
						var membership = cache.GetCachedMembership (row.Key);
						using var stream = cache.OpenRetainedContent (row.Key, token);
						using var message = MimeMessage.Load (stream, token);

						opens.Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
						if (message.MessageId != membership?.MessageId || membership?.Uid != row.UniqueId.Id)
							throw new InvalidDataException ("The cached original did not match the selected membership.");
					}

					await Task.WhenAny (sync, Task.Delay (10, token));
				}
			} finally {
				await sync;
			}
			meter.Report ("Preview backfill with reader");
			ReportLatency ("Visible 50-row page", pages);
			ReportLatency ("Open + parse cached original", opens);
			Assert.That (VisiblePage (cache, map, key, 0, token).Rows.All (row => !string.IsNullOrEmpty (row.Summary.PreviewText)), Is.True);
		}

		static void Query (WalMeter meter, OfflineImapAccount cache, Guid key, int count, string label, CancellationToken token)
		{
			meter.Start ();
			var search = cache.SearchIndex (key, SearchQuery.SubjectContains ("Invoice"), cancellationToken: token);
			meter.Report ($"Search: {label}");
			Assert.That ((search.Examined, search.Matches.Count, search.UnknownCount), Is.EqualTo ((count, count / 100, 0)));

			meter.Start ();
			bool indexed = cache.TryGetCachedSummaryKeys (key, OfflineImapSummaryOrder.Subject, SortOrder.Ascending,
				true, "DoodleMail.Importance.v1", MailImportance.Parse, out var keys, token);
			meter.Report ($"Sort: {label}");
			Assert.That (indexed, Is.True);
			Assert.That (keys, Has.Length.EqualTo (count));
			Assert.That (cache.GetCachedMembership (keys[0])?.MessageId, Is.EqualTo ("m100@example.test"));
		}

		static async Task MeasureSortCacheAsync (string directory, WalMeter meter, OfflineImapAccount cache, IMailFolder inbox,
			Guid key, UniqueId[] ids, CancellationToken token)
		{
			foreach (var label in new[] { "missing", "warm" }) {
				int resolved = 0;
				meter.Start ();
				using var sort = new ImapSortCache (directory, key, Validity);

				foreach (var batch in ids.Chunk (256)) {
					var values = await sort.ResolveAsync (batch, MailSortField.Importance, missing => {
						var snapshot = cache.CreateQuerySnapshot (key, Validity, missing);
						return snapshot.GetCachedPage (cache, 0, missing.Length, token).Rows
							.Select (row => ((IMessageSummary) row.Summary, row.Summary.FetchedHeaders));
					}, (uids, request) => inbox.FetchAsync (uids, request, token), token);

					resolved += values.Count;
				}
				meter.Report ($"Importance keys: {label}");
				Assert.That (resolved, Is.EqualTo (ids.Length));
			}
		}

		static async Task<Guid> MeasureCacheAsync (string directory, WalMeter meter, ImapClient client, Server server, Guid key, int count, CancellationToken token)
		{
			meter.Start ();
			using var cache = new OfflineImapAccount (directory, AccountId, true);
			var folder = cache.GetFolders ().Single (folder => folder.FullName == "INBOX");
			var map = new MailboxPositions (directory, folder.Key, folder.UidValidity, count, (uint) count + 1);
			var first = VisiblePage (cache, map, key, 0, token);
			meter.Report ("Warm reopen + first page");
			Assert.That (folder.Key, Is.EqualTo (key));

			var ids = map.ReadSnapshot (0, count, false) ?? throw new InvalidDataException ("Missing Inbox inventory.");
			var originals = first.Rows.Take (8).Select (row => row.Summary).ToArray ();

			foreach (var row in originals)
				await cache.DownloadMessageAsync (client, row.Key, token);

			await MeasureSortCacheAsync (directory, meter, cache, client.Inbox, key, ids, token);
			meter.Start ();
			await BackfillAsync (cache, client, key, ids, false, token);
			meter.Report ("List headers + index");
			meter.Start ();
			var coverage = ListCleanup.Coverage (cache, key, Validity, token);
			int envelopes = cache.GetCachedEnvelopeCount (key);
			meter.Report ("List + envelope coverage");
			Assert.That ((coverage.Count, envelopes), Is.EqualTo ((count, count)));

			var command = ListUnsubscribe.FromHeaders (VisiblePage (cache, map, key, 0, token).Rows[0].Summary.Headers!);
			Assert.That (command, Is.Not.Null);
			meter.Start ();
			var matches = ListCleanup.FindCached (cache, key, Validity, coverage, command!, token);
			meter.Report ("Mailing-list lookup");
			Assert.That (matches, Has.Count.EqualTo (count / 20));

			await MeasurePreviewsAsync (meter, cache, client, key, map, ids, originals, token);
			cache.SetSummaryPolicy (key, null);
			Query (meter, cache, key, count, "first", token);
			Query (meter, cache, key, count, "warm", token);

			var selection = ids[..(count / 100)];
			var keys = cache.CreateQuerySnapshot (key, Validity, selection).GetCachedPage (cache, 0, selection.Length, token)
				.Rows.Select (row => row.Summary.Key).ToArray ();

			Assert.That (keys, Has.Length.EqualTo (selection.Length));
			foreach (var action in new[] { StoreAction.Add, StoreAction.Remove }) {
				string label = action == StoreAction.Add ? "read" : "unread";

				meter.Start ();
				cache.QueueFlagDelta (keys, action, MessageFlags.Seen);
				await cache.ReplayFlagChangesAsync (client, token);
				meter.Report ($"Mark {keys.Length} {label} + replay");
				Assert.That (cache.HasJournalEntries, Is.False);
				Assert.That (keys.All (k => cache.GetCachedMembership (k)?.IsSeen == (action == StoreAction.Add)), Is.True);
				Query (meter, cache, key, count, $"after {label}", token);
				Query (meter, cache, key, count, $"repeat {label}", token);
			}

			await MeasureChangesAsync (meter, cache, client, server, folder, count, originals[0], token);
			return originals[0].Key;
		}

		static void MeasureThreads (WalMeter meter, OfflineImapAccount cache, Guid inbox, int count, OfflineImapMessageSummary[] rows, CancellationToken token)
		{
			var keys = new List<Guid> (count + 2);
			var summaries = new List<MessageSummary> (count);

			meter.Start ();
			while (summaries.Count < count) {
				token.ThrowIfCancellationRequested ();
				var page = cache.GetSummaries (inbox, summaries.Count, 256, SortOrder.Ascending);

				if (page.Count == 0)
					throw new InvalidDataException ("Incomplete Inbox inventory for conversation search.");

				foreach (var row in page) {
					if (row.UniqueId.Id != summaries.Count + 1 || row.UniqueId.Validity != Validity)
						throw new InvalidDataException ("Unexpected Inbox UID in the threading inventory.");
					if (row.Envelope == null || row.References == null)
						throw new InvalidDataException ("Missing cached threading headers.");

					keys.Add (row.Key);
					summaries.Add (ImapInbox.ThreadSummary (row, summaries.Count));
				}
			}
			meter.Report ("Read cached Inbox threading headers");
			Assert.That (summaries, Has.Count.EqualTo (count));
			Assert.That (keys[0], Is.EqualTo (rows[0].Key));

			// Each folder has UID 1. The account-wide index must preserve all three memberships.
			var projects = ImapInbox.ThreadSummary (rows[1], count);
			var sent = ImapInbox.ThreadSummary (rows[2], count + 1);

			keys.Add (rows[1].Key);
			keys.Add (rows[2].Key);
			meter.Start ();
			var threads = ConversationLayout.AccountThreads ([summaries, [projects], [sent]], token);
			var index = new MailThreadIndex<Guid> (keys, threads, token);
			var members = index.Expand ([rows[2].Key], token);
			meter.Report ("Build account thread index + expand Sent reply");
			Assert.That (members, Is.EquivalentTo (keys.Take (4).Append (rows[1].Key).Append (rows[2].Key)));
		}

		static async Task<(Guid Folder, Guid Key)> MeasureMembershipsAsync (WalMeter meter, OfflineImapAccount cache, ImapClient client,
			Guid inbox, int count, CancellationToken token)
		{
			var folders = cache.GetFolders ();
			var projects = folders.Single (f => f.FullName == "Projects").Key;
			var sent = folders.Single (f => f.FullName == "Sent").Key;
			UniqueId[] ids = [new UniqueId (Validity, 1)];

			await cache.RefreshUidPageAsync (client, projects, ids, token);
			await cache.RefreshUidPageAsync (client, sent, ids, token);

			meter.Start ();
			var rows = new[] { inbox, projects, sent }.Select (key =>
				cache.CreateQuerySnapshot (key, Validity, ids).GetCachedPage (cache, 0, 1, token).Rows.Single ().Summary).ToArray ();
			meter.Report ("Inbox, second membership + Sent reply");
			Assert.That (rows.Select (row => row.Key).Distinct ().Count (), Is.EqualTo (3));
			Assert.That (rows.Select (row => row.Envelope?.MessageId), Is.EqualTo (new[] { "m1@example.test", "m1@example.test", "reply@example.test" }));
			Assert.That (rows.Select (row => row.IsSeen), Is.EqualTo (new[] { false, true, false }));
			if (client.Capabilities.Contains (ImapCapability.ObjectID)) {
				Assert.That (rows.Select (row => row.EmailId), Is.EqualTo (new[] { "m1", "m1", "reply" }));
				Assert.That (rows.Select (row => row.ThreadId), Is.All.EqualTo ("t1"));
			} else {
				Assert.That (folders.All (folder => folder.ServerId == null), Is.True);
				Assert.That (rows.All (row => row.EmailId == null && row.ThreadId == null), Is.True);
			}

			MeasureThreads (meter, cache, inbox, count, rows, token);
			return (projects, rows[1].Key);
		}

		static async Task MeasureChangesAsync (WalMeter meter, OfflineImapAccount cache, ImapClient client, Server server,
			OfflineImapFolder folder, int count, OfflineImapMessageSummary newest, CancellationToken token)
		{
			var key = folder.Key;
			var copy = await MeasureMembershipsAsync (meter, cache, client, key, count, token);
			var inbox = await cache.OpenReadOnlyFolderAsync (client, key, token);
			var arrivals = Enumerable.Range (count + 1, 200).Select (id => new UniqueId (Validity, (uint) id)).ToArray ();

			server.Arrivals = arrivals.Length;
			meter.Start ();
			await client.NoOpAsync (token);
			await cache.RefreshUidPageAsync (client, key, arrivals, token);
			meter.Report ("200 arrivals");
			Assert.That (cache.GetCachedEnvelopeCount (key), Is.EqualTo (count + arrivals.Length));

			server.Expunges = arrivals.Length;
			meter.Start ();
			await client.NoOpAsync (token);
			await SummaryBackfill.PruneMissingAsync (cache, folder, inbox, token);
			meter.Report ("200 expunges + reconciliation");
			var live = cache.GetCachedServerUids (key, Validity, token);
			Assert.That ((live.Count, live.First ().Id, live.Last ().Id), Is.EqualTo ((count, 201u, (uint) count + 200)));
			var survivor = cache.GetCachedMembership (copy.Key);
			Assert.That ((survivor?.FolderKey, survivor?.Uid, survivor?.MessageId), Is.EqualTo ((copy.Folder, 1u, "m1@example.test")));
			Assert.That (survivor?.IsSeen, Is.True);
			if (client.Capabilities.Contains (ImapCapability.ObjectID))
				Assert.That (survivor?.EmailId, Is.EqualTo ("m1"));

			var partial = cache.GetSummaries (key, 0, 1, SortOrder.Ascending)[0];
			Assert.That (partial.PreviewText, Is.Not.Empty);
			Assert.Throws<FileNotFoundException> (() => cache.OpenContent (partial.Key).Dispose ());
			meter.Start ();
			long retained = cache.TrimContent (0);
			meter.Report ("Evict cached originals");
			Assert.That (retained, Is.Zero);
			Assert.Throws<FileNotFoundException> (() => cache.OpenContent (newest.Key).Dispose ());
			Assert.That (cache.GetCachedMembership (newest.Key)?.PreviewText, Is.Not.Empty);

			// Simulate a lost tagged reply after a successful mutation. Recover on a fresh connection.
			int before = server.Stores;
			server.InterruptStore = true;
			cache.QueueFlagDelta ([newest.Key], StoreAction.Remove, MessageFlags.Seen);
			await cache.ReplayFlagChangesAsync (client, token);
			Assert.That (server.Stores, Is.EqualTo (before + 1));
			Assert.That (cache.HasJournalEntries, Is.True);
		}
	}
}
