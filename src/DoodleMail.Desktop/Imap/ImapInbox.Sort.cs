// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Indicates that a page can no longer safely use the mailbox positions captured for its view.
	/// </summary>
	/// <remarks>
	/// Refresh the view instead of retrying the same range: an expunge can shift every later sequence index.
	/// </remarks>
	internal sealed class MailboxPositionsChangedException : InvalidOperationException
	{
		/// <summary>
		/// Creates an error instructing the caller to refresh the folder.
		/// </summary>
		/// <remarks>
		/// A new mailbox view is needed because retrying the old position might display a different message.
		/// </remarks>
		public MailboxPositionsChangedException () : base ("Mailbox positions changed. Refresh the folder before loading another page.")
		{
		}
	}

	internal static partial class ImapInbox
	{
		// IMAP ENVELOPE substitutes From for absent Sender and Reply-To headers.
		static readonly string[] CachedHeaders = [.. ImapSortCache.ImportanceHeaders, "List-Id", "List-Unsubscribe", "Sender", "Reply-To"];
		const int MetadataBatchSize = 256;

		/// <summary>
		/// Filters and sorts cached summaries without selecting a server mailbox.
		/// </summary>
		/// <remarks>
		/// Equal primary keys are ordered by ascending UID even for reverse sorts, matching IMAP SORT tie-breaking.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="name">Full mailbox name.</param>
		/// <param name="query">Search expression applied to the local index.</param>
		/// <param name="field">Primary summary field to compare.</param>
		/// <param name="descending">Whether to reverse the primary comparison.</param>
		/// <param name="cancellationToken">Cancellation token for searching and sorting.</param>
		/// <returns>The captured folder key, generation, and ordered membership keys for displayable summaries; empty for an unknown folder.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested sort field is unsupported.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public static (Guid FolderKey, uint Validity, Guid[] Keys) CachedSorted (MailAccount account, string name, ImapSearchCriteria query, MailSortField field, bool descending, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (!File.Exists (Path.Combine (DirectoryFor (account), "account.db")))
				return (Guid.Empty, 0, []);

			using var cacheLease = Open (account, cancellationToken: cancellationToken);
			var cache = cacheLease.Account;
			var folder = Find (cache, name);

			if (folder == null)
				return (Guid.Empty, 0, []);

			var candidates = query.Candidates;
			var excludeDeleted = !query.NeedsRefinement && candidates == SearchQuery.NotDeleted;
			var simple = !query.NeedsRefinement && (candidates == SearchQuery.All || excludeDeleted);
			var order = descending ? SortOrder.Descending : SortOrder.Ascending;

			if (field == MailSortField.Date && simple) {
				using var phase = ActionTiming.Measure ("cache.arrival-keys");

				return (folder.Key, folder.UidValidity, cache.GetCachedArrivalKeys (folder.Key, order, excludeDeleted, cancellationToken));
			}

			HashSet<Guid>? matches = null;

			if (!simple) {
				matches = [];
				if (query.ThreadFilters != null) {
					var inventory = cache.GetCachedServerUids (folder.Key, folder.UidValidity, cancellationToken);

					if (MailboxPositions.HasCompleteInventory (DirectoryFor (account), folder.Key, folder.UidValidity, inventory))
						query.SearchCached (cache, folder.Key, inventory.Count, (_, keys) => matches.UnionWith (keys), cancellationToken);
				} else {
					query.ScanCache (cache, folder.Key, (_, keys) => matches.UnionWith (keys), cancellationToken);
				}

				if (matches.Count == 0)
					return (folder.Key, folder.UidValidity, []);
			}

			OfflineImapSummaryOrder? summaryOrder = field switch {
				MailSortField.From => OfflineImapSummaryOrder.From,
				MailSortField.To => OfflineImapSummaryOrder.To,
				MailSortField.Subject => OfflineImapSummaryOrder.Subject,
				MailSortField.Size => OfflineImapSummaryOrder.Size,
				MailSortField.Importance => OfflineImapSummaryOrder.Importance,
				_ => null
			};

			if (summaryOrder.HasValue) {
				using var phase = ActionTiming.Measure ("cache.summary-order-keys");

				if (cache.TryGetCachedSummaryKeys (folder.Key, summaryOrder.Value, order, excludeDeleted, "DoodleMail.Importance.v1", MailImportance.Parse, out var keys, cancellationToken)) {
					if (matches == null)
						return (folder.Key, folder.UidValidity, keys);

					var filtered = new List<Guid> (matches.Count);

					foreach (var key in keys) {
						cancellationToken.ThrowIfCancellationRequested ();

						if (matches.Contains (key))
							filtered.Add (key);
					}

					return (folder.Key, folder.UidValidity, filtered.ToArray ());
				}
			}

			if (excludeDeleted) {
				matches = [];
				query.ScanCache (cache, folder.Key, (_, keys) => matches.UnionWith (keys), cancellationToken);
			}

			var hits = new List<SortHit<Guid>> ();

			for (int offset = 0; matches == null || matches.Count != 0;) {
				cancellationToken.ThrowIfCancellationRequested ();

				var page = cache.GetSummaries (folder.Key, offset, MetadataBatchSize, SortOrder.Ascending);

				foreach (var summary in page) {
					if ((matches == null || matches.Remove (summary.Key)) && summary.Envelope != null)
						hits.Add (SortValue (summary.Key, summary, field));
				}

				if (page.Count < MetadataBatchSize)
					break;

				offset += page.Count;
			}

			return (folder.Key, folder.UidValidity, SortedKeys (hits, descending, cancellationToken));
		}

		/// <summary>
		/// Resolves cached search hits by their captured membership keys, omitting deleted, moved, or unbound rows.
		/// </summary>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="name">Full mailbox name.</param>
		/// <param name="key">Folder key captured by the search.</param>
		/// <param name="validity">UIDVALIDITY captured by the search.</param>
		/// <param name="hits">Selected membership keys in result order.</param>
		/// <param name="cancellationToken">Cancels cache access and membership lookup.</param>
		/// <returns>Known UIDs in hit order, or an empty list if the mailbox generation no longer matches.</returns>
		/// <exception cref="OperationCanceledException">
		/// The cache lease request or the lookup of selected membership keys was canceled.
		/// </exception>
		internal static IList<UniqueId> CachedHitUids (MailAccount account, string name, Guid key, uint validity, IEnumerable<Guid> hits, CancellationToken cancellationToken)
		{
			using var lease = Open (account, cancellationToken: cancellationToken);
			var cache = lease.Account;
			var folder = Find (cache, name);

			if (validity == 0 || folder == null || folder.Key != key || folder.UidValidity != validity)
				return [];

			var ids = new UniqueIdSet (validity, SortOrder.None);

			foreach (var hit in hits) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (cache.GetCachedMembership (hit) is { Uid: > 0 } row && row.FolderKey == key)
					ids.Add (new UniqueId (validity, row.Uid));
			}

			return ids;
		}

		/// <summary>
		/// Captures the cached Inbox generation and sort values without borrowing the IMAP connection.
		/// </summary>
		/// <remarks>
		/// This is a provisional view, not evidence of server coverage. Use only cached envelopes
		/// and keep their UIDs paired with this folder key and UIDVALIDITY for later page reads.
		/// </remarks>
		internal static (Guid Folder, uint Validity, List<(long Uid, long Number, string? Text)> Keys) CachedInboxKeys (
			MailAccount account, FolderQuery query, bool hideDeleted, CancellationToken token)
		{
			var keys = new List<(long, long, string?)> ();

			if (!File.Exists (Path.Combine (DirectoryFor (account), "account.db")))
				return (Guid.Empty, 0, keys);

			using var lease = Open (account, cancellationToken: token);
			var cache = lease.Account;
			var folder = Find (cache, "INBOX");

			if (folder == null || folder.UidValidity == 0)
				return (Guid.Empty, 0, keys);

			if (query.Field == MailSortField.Date && !query.IsFiltered && !hideDeleted) {
				int count = cache.GetCachedEnvelopeCount (folder.Key);
				var dates = cache.GetIndexedInternalDates (folder.Key, folder.UidValidity, token);

				// Mailboxes previously viewed only in index order may not have an arrival index yet.
				if (count > 0 && dates.Count == 0) {
					cache.GetCachedArrivalKeys (folder.Key, SortOrder.Ascending, false, token);
					dates = cache.GetIndexedInternalDates (folder.Key, folder.UidValidity, token);
				}

				if (dates.Count == count) {
					foreach (var (uid, date) in dates) {
						token.ThrowIfCancellationRequested ();
						keys.Add ((uid, date.UtcTicks, null));
					}

					return (folder.Key, folder.UidValidity, keys);
				}
			}

			query.Criteria (hideDeleted).SearchCached (cache, folder.Key, null, (_, matches) => {
				foreach (var summary in ResolveCachedMatches (cache, folder, matches, token)) {
					var value = ImapSortCache.Value (summary, query.Field);

					keys.Add ((summary.UniqueId.Id, value.Number, value.Text));
				}
			}, token);

			return (folder.Key, folder.UidValidity, keys);
		}

		static OrderBy? NativeSort (MailSortField field, bool descending)
		{
			switch (field) {
			case MailSortField.Index: return descending ? OrderBy.ReverseIndex : OrderBy.Index;
			case MailSortField.Date: return descending ? OrderBy.ReverseArrival : OrderBy.Arrival;
			case MailSortField.From: return descending ? OrderBy.ReverseFrom : OrderBy.From;
			case MailSortField.To: return descending ? OrderBy.ReverseTo : OrderBy.To;
			case MailSortField.Subject: return descending ? OrderBy.ReverseSubject : OrderBy.Subject;
			case MailSortField.Size: return descending ? OrderBy.ReverseSize : OrderBy.Size;
			case MailSortField.Importance: return null;
			default: throw new ArgumentOutOfRangeException (nameof (field));
			}
		}

		static void CheckValidity (IMailFolder folder, uint validity)
		{
			if (validity == 0 || folder.UidValidity != validity)
				throw new InvalidOperationException ("Mailbox identity changed during sort.");
		}

		/// <summary>
		/// Creates a mailbox-order view over locally available summaries only.
		/// </summary>
		/// <remarks>
		/// A matching, fully seeded inventory supplies immutable historical UIDs for offline paging.
		/// Otherwise offsets address cached summaries, not server sequence numbers; only observed memberships can be selected safely.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="name">Full mailbox name.</param>
		/// <param name="descending">Whether to show the newest position first.</param>
		/// <param name="cancellationToken">Cancellation token for opening the cache.</param>
		/// <returns>The cached row count and an indexed local page reader.</returns>
		/// <exception cref="OperationCanceledException">
		/// The cache lookup was canceled.
		/// </exception>
		public static FolderResult CachedMailboxOrder (MailAccount account, string name, bool descending, CancellationToken cancellationToken)
		{
			var order = descending ? SortOrder.Descending : SortOrder.Ascending;
			var observed = new Dictionary<int, Guid> ();
			Guid key = Guid.Empty;
			uint validity = 0;
			int count = 0;

			if (File.Exists (Path.Combine (DirectoryFor (account), "account.db"))) {
				using var cacheLease = Open (account, cancellationToken: cancellationToken);
				var cache = cacheLease.Account;

				if (Find (cache, name) is { } folder) {
					key = folder.Key;
					validity = folder.UidValidity;

					cancellationToken.ThrowIfCancellationRequested ();

					if (cache.GetSummaries (key, 0, 1, SortOrder.Descending).FirstOrDefault () is { } newest) {
						// Even a descending page reports zero-based ascending cache indices, not IMAP sequence numbers.
						count = checked (newest.Index + 1);

						if (MailboxPositions.FindSeededPreview (DirectoryFor (account), key, validity, count, newest.UniqueId) is { } map)
							return CachedInventory (account, name, key, validity, count, descending, map);
					}
				}
			}

			static FolderResult CachedInventory (MailAccount account, string name, Guid key, uint validity, int count, bool descending, MailboxPositions map)
			{
				// Both display and selection use the immutable historical UID order, not offsets into today's cache.
				return new FolderResult (count, (start, length, operationCancellationToken) => Task.Run<IReadOnlyDictionary<int, object>> (() => {
					var ids = map.ReadSnapshot (start, length, descending);

					if (ids == null)
						return new Dictionary<int, object> ();

					using var lease = Open (account, cancellationToken: operationCancellationToken);
					var cache = lease.Account;
					var folder = Find (cache, name);

					if (folder == null || folder.Key != key || folder.UidValidity != validity)
						return new Dictionary<int, object> ();

					var snapshot = cache.CreateQuerySnapshot (key, validity, ids);

					return snapshot.GetCachedPage (cache, 0, ids.Length, operationCancellationToken).Rows.Where (row => row.Summary.Envelope != null)
						.ToDictionary (row => start + row.ResultIndex, row => (object) Row (account, row.Summary));
				}, operationCancellationToken), ReadKnownUidsAsync: (start, length, operationCancellationToken) => Task.Run (() =>
					ResolveSnapshotUids (account, name, key, validity, map.ReadSnapshot (start, length, descending) ?? [], false, operationCancellationToken), operationCancellationToken));
			}

			return new FolderResult (count, (start, length, operationCancellationToken) => Task.Run<IReadOnlyDictionary<int, object>> (() => {
				using var phase = ActionTiming.Measure ("cache.page");

				if (length == 0)
					return new Dictionary<int, object> ();

				using var cacheLease = Open (account);
				var cache = cacheLease.Account;
				var folder = Find (cache, name);

				if (folder == null || folder.Key != key || folder.UidValidity != validity)
					return new Dictionary<int, object> ();

				var page = cache.GetSummaries (folder.Key, start, length, order);
				var rows = new Dictionary<int, object> ();

				lock (observed) {
					for (int i = 0; i < page.Count; i++) {
						var summary = page[i];

						if (summary.UniqueId.IsValid && summary.UniqueId.Validity != 0)
							observed[start + i] = summary.Key;
						else
							observed.Remove (start + i);

						if (summary.Envelope != null)
							rows.Add (start + i, Row (account, summary));
					}
				}

				return rows;
			}, operationCancellationToken), ReadKnownUidsAsync: (start, length, operationCancellationToken) => Task.Run (() => {
				operationCancellationToken.ThrowIfCancellationRequested ();

				// Cache offsets can shift between reads; never resolve a selection by re-reading those offsets.
				Guid[] keys;

				lock (observed)
					keys = Enumerable.Range (start, length).Where (observed.ContainsKey).Select (i => observed[i]).ToArray ();

				return CachedHitUids (account, name, key, validity, keys, operationCancellationToken);
			}, operationCancellationToken));
		}

		static void CheckMailboxWindow (IMailFolder folder, uint validity, int total, UniqueId? next)
		{
			if (!folder.IsOpen || !MailboxPositions.Epoch.Observe (folder).CanReuse || folder.UidValidity != validity || folder.Count != total || folder.UidNext != next)
				throw new MailboxPositionsChangedException ();
		}

		/// <summary>
		/// Captures the selected mailbox's position range for on-demand paging.
		/// </summary>
		/// <remarks>
		/// Page readers check UIDVALIDITY, count, and UIDNEXT before trusting positions.
		/// They may throw <see cref="MailboxPositionsChangedException"/> when the range cannot be verified.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="getClient">Obtains an authenticated IMAP client for selection and later page reads.</param>
		/// <param name="name">Full mailbox name.</param>
		/// <param name="descending">Whether display position zero denotes the last server position.</param>
		/// <param name="cancellationToken">Cancellation token for opening the view.</param>
		/// <param name="refreshFirstPage">Whether the mailbox needs a fresh leading page even when its positions were cached.</param>
		/// <param name="removed">Verified removals from this mailbox, or null to disallow deriving a page from the previous window.</param>
		/// <returns>The server count and range readers for fetching or probing cached rows.</returns>
		/// <exception cref="MailboxPositionsChangedException">
		/// A subsequent page read cannot confirm the original mailbox positions, for example after a reconnect without a captured UIDNEXT.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder has not been discovered in the cache.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Selection was canceled.
		/// </exception>
		public static async Task<FolderResult> OpenMailboxOrderAsync (MailAccount account, Func<CancellationToken, Task<ImapClient>> getClient,
			string name, bool descending, CancellationToken cancellationToken, bool refreshFirstPage = false, IReadOnlyList<UniqueId>? removed = null)
		{
			var client = await getClient (cancellationToken).ConfigureAwait (false);
			using var cacheLease = Open (account, baseOnly: true);
			var cache = cacheLease.Account;
			var local = Find (cache, name) ?? throw new InvalidOperationException ($"Unknown cached folder: {name}");
			var folder = await ActionTiming.MeasureAsync ("imap.open-folder", () => cache.OpenReadOnlyFolderAsync (client, local.Key, cancellationToken)).ConfigureAwait (false);
			var epoch = MailboxPositions.Epoch.Observe (folder);
			long initialRevision = epoch.Revision;
			int total = folder.Count;

			ActionTiming.Connection (client).Mark ("reader.folder-open", total);
			ActionTiming.FolderSelected (total);

			uint validity = folder.UidValidity;
			var next = folder.UidNext;
			var offlineWindow = epoch.ObserveDisconnect (client, next);
			var map = new MailboxPositions (DirectoryFor (account), local.Key, validity, total, next?.Id ?? 0);
			var transient = new Dictionary<int, UniqueId> ();
			InboxUidWindow? original = null;

			return new FolderResult (total, (start, count, operationCancellationToken) => Task.Run<IReadOnlyDictionary<int, object>> (async () => {
				if (count == 0)
					return new Dictionary<int, object> ();

				var current = await getClient (operationCancellationToken).ConfigureAwait (false);

				if (current != client || !folder.IsOpen) {
					ActionTiming.Connection (client).Mark (current != client ? "reader.client-replaced" : "reader.folder-not-open");

					// Count alone cannot rule out an expunge followed by an arrival while disconnected.
					if (!next.HasValue)
						throw new MailboxPositionsChangedException ();

					using var reopenedLease = Open (account, baseOnly: true, cancellationToken: operationCancellationToken);
					var reopened = reopenedLease.Account;
					var selected = await ActionTiming.MeasureAsync ("imap.reopen-page-folder",
						() => reopened.OpenReadOnlyFolderAsync (current, local.Key, operationCancellationToken)).ConfigureAwait (false);

					ActionTiming.Connection (current).Mark ("reader.folder-reopened", selected.Count);
					CheckMailboxWindow (selected, validity, total, next);
					offlineWindow = MailboxPositions.Epoch.Observe (selected).ObserveDisconnect (current, next);
					client = current;
					folder = selected;
				}

				CheckMailboxWindow (folder, validity, total, next);

				if (!next.HasValue && epoch.Revision != initialRevision)
					throw new MailboxPositionsChangedException ();

				var mapped = map.ReadSnapshot (start, count, descending);
				bool derived = false;

				if (start == 0 && refreshFirstPage) {
					if (removed == null || local.UidValidity != validity) {
						mapped = null;
					} else if (mapped == null) {
						mapped = map.ReadAfterMove (removed, count, descending);
						derived = mapped != null;
					}
				}

				if (start == 0 && mapped == null && (refreshFirstPage || next.HasValue)) {
					using var pageCacheLease = Open (account, baseOnly: true, cancellationToken: operationCancellationToken);
					var pageCache = pageCacheLease.Account;
					var first = await ActionTiming.MeasureAsync ("imap-cache.first-page", () => pageCache.RefreshFirstPageAsync (client, local.Key,
						[descending ? OrderBy.ReverseIndex : OrderBy.Index], count, operationCancellationToken), total, count, rows => rows.Count).ConfigureAwait (false);

					CheckMailboxWindow (folder, validity, total, next);

					map.Save (first.Select (summary => new MailboxPositions.Entry (summary.Index, summary.UniqueId.Id, summary.Key)));

					return first.Where (summary => summary.Envelope != null)
						.ToDictionary (summary => descending ? total - 1 - summary.Index : summary.Index, summary => (object) Row (account, summary));
				}

				Dictionary<UniqueId, int> positions;

				if (mapped == null) {
					int min = descending ? total - start - count : start;
					var summaries = await ActionTiming.MeasureAsync ("imap.fetch-uids", () => folder.FetchAsync (min, min + count - 1, MessageSummaryItems.UniqueId, operationCancellationToken), total, count, rows => rows.Count).ConfigureAwait (false);

					CheckMailboxWindow (folder, validity, total, next);

					if (!next.HasValue && epoch.Revision != initialRevision)
						throw new MailboxPositionsChangedException ();

					positions = summaries.Where (summary => summary.UniqueId.IsValid && summary.Index >= min && summary.Index < min + count)
						.ToDictionary (summary => new UniqueId (validity, summary.UniqueId.Id), summary => descending ? total - 1 - summary.Index : summary.Index);
				} else {
					positions = mapped.Select ((uid, index) => (uid, index)).ToDictionary (pair => pair.uid, pair => start + pair.index);
				}

				using var localCacheLease = Open (account, baseOnly: true, cancellationToken: operationCancellationToken);
				var localCache = localCacheLease.Account;
				var uids = positions.Keys.ToArray ();
				var known = localCache.CreateQuerySnapshot (local.Key, validity, uids).GetCachedPage (localCache, 0, uids.Length, operationCancellationToken);
				var page = known.Rows.Where (row => row.Summary.Envelope != null).Select (row => Row (account, row.Summary)).ToList ();
				var missing = uids.Except (page.Select (row => row.Uid)).ToArray ();

				if (missing.Length > 0) {
					var snapshot = localCache.CreateQuerySnapshot (local.Key, validity, missing);
					var fetched = await ActionTiming.MeasureAsync ("imap-cache.fetch-page", () =>
						snapshot.GetPageAsync (localCache, client, 0, missing.Length, operationCancellationToken), total, missing.Length, page => page.Rows.Count).ConfigureAwait (false);

					page.AddRange (fetched.Rows.Where (row => row.Summary.Envelope != null).Select (row => Row (account, row.Summary)));
				}

				CheckMailboxWindow (folder, validity, total, next);

				if (derived && mapped != null && count == total) {
					var inventory = new SummaryBackfill (descending);

					inventory.NeedsPage (validity, total, next);
					inventory.Capture (mapped);
					map.SaveSnapshot (inventory.Snapshot!);
				} else if (mapped == null || derived) {
					map.Save (page.Select (row => new MailboxPositions.Entry (
						descending ? total - 1 - positions[row.Uid] : positions[row.Uid], row.Uid.Id, row.Key)));

					if (!next.HasValue) {
						lock (transient) {
							foreach (var row in page)
								transient[positions[row.Uid]] = row.Uid;
						}
					}
				}

				return page.ToDictionary (row => positions[row.Uid], row => (object) row);
			}, operationCancellationToken), (start, count, operationCancellationToken) => Task.Run<IReadOnlyDictionary<int, object>> (() => {
				// A disconnect does not change the captured UID snapshot. Only display known
				// memberships from it; the network reader still verifies the window on reopen.
				if (folder.IsOpen)
					CheckMailboxWindow (folder, validity, total, next);
				else if (!offlineWindow ())
					return new Dictionary<int, object> ();

				if (map.ReadSnapshot (start, count, descending) is { } mapped) {
					using var lease = Open (account);
					var range = lease.Account.CreateQuerySnapshot (local.Key, validity, mapped);
					var known = range.GetCachedPage (lease.Account, 0, count, operationCancellationToken);

					if (folder.IsOpen)
						CheckMailboxWindow (folder, validity, total, next);
					else if (!offlineWindow ())
						return new Dictionary<int, object> ();

					return known.Rows.Where (row => row.Summary.Envelope != null)
						.ToDictionary (row => start + row.ResultIndex, row => (object) Row (account, row.Summary));
				}

				var entries = map.Read (start, count, descending);
				var rows = new Dictionary<int, object> ();

				if (entries.Count > 0) {
					using var pageCacheLease = Open (account);
					var pageCache = pageCacheLease.Account;
					var uids = entries.Select (entry => new UniqueId (validity, entry.Uid)).ToArray ();
					var range = pageCache.CreateQuerySnapshot (local.Key, validity, uids);

					foreach (var hit in range.GetCachedPage (pageCache, 0, uids.Length, operationCancellationToken).Rows) {
						var entry = entries[hit.ResultIndex];

						if (hit.Summary.Key == entry.Key && hit.Summary.Envelope != null)
							rows.Add (entry.Index, Row (account, hit.Summary));
					}
				}

				if (folder.IsOpen)
					CheckMailboxWindow (folder, validity, total, next);
				else if (!offlineWindow ())
					return new Dictionary<int, object> ();

				return rows;
			}, operationCancellationToken), async (current, start, count, operationCancellationToken) => {
				if (!next.HasValue || validity == 0)
					throw new MailboxPositionsChangedException ();

				CheckMailboxWindow (current, validity, total, next);

				if (map.ReadSnapshot (start, count, descending) is { } captured)
					return captured;

				int min = descending ? total - start - count : start;
				var page = await current.FetchAsync (min, min + count - 1, MessageSummaryItems.UniqueId, operationCancellationToken).ConfigureAwait (false);

				CheckMailboxWindow (current, validity, total, next);

				var ids = page.Where (summary => summary.Index >= min && summary.Index < min + count && summary.UniqueId.IsValid)
					.Select (summary => new UniqueId (validity, summary.UniqueId.Id)).Distinct ().ToArray ();

				if (ids.Length != count)
					throw new MailboxPositionsChangedException ();

				return ids;
			}, (start, count, operationCancellationToken) => Task.Run (() => {
				operationCancellationToken.ThrowIfCancellationRequested ();

				if (!next.HasValue) {
					UniqueId[] known;

					lock (transient)
						known = Enumerable.Range (start, count).Where (transient.ContainsKey).Select (i => transient[i]).ToArray ();

					return ResolveSnapshotUids (account, name, local.Key, validity, known, false, operationCancellationToken);
				}

				var captured = original?.Read (start, count, descending) ?? map.ReadSnapshot (start, count, descending) ??
					map.Read (start, count, descending).OrderBy (entry => entry.Index).Select (entry => new UniqueId (validity, entry.Uid)).ToArray ();

				return ResolveSnapshotUids (account, name, local.Key, validity, captured,
					MailboxPositions.MatchesWindow (folder, validity, total, next) || offlineWindow (), operationCancellationToken);
			}, operationCancellationToken)) {
				MailboxOrder = next.HasValue ? (new UniqueId (validity, next.Value.Id), descending) : null,
				AppendAsync = next.HasValue && name.Equals ("INBOX", StringComparison.OrdinalIgnoreCase) ? async (remote, operationCancellationToken) => {
					original ??= await OriginalInboxAsync (map, remote, validity, total, next.Value.Id, operationCancellationToken).ConfigureAwait (false);

					return original == null ? null : await AppendInboxAsync (account, getClient, remote, local.Key, validity,
						next.Value.Id, descending, original, operationCancellationToken).ConfigureAwait (false);
				} : null
			};
		}

		/// <summary>
		/// Resolves captured UIDs in their original mailbox generation, omitting missing memberships unless the window is still current.
		/// </summary>
		/// <remarks>
		/// Treat the returned list as read-only: a current window can return a slice backed by the original snapshot.
		/// Cache-filtered batches preserve result order and store adjacent UIDs as ranges.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="name">Full mailbox name captured by the query.</param>
		/// <param name="key">Expected offline folder key.</param>
		/// <param name="validity">UIDVALIDITY of the captured mailbox.</param>
		/// <param name="ids">UIDs from the selected range, in result order.</param>
		/// <param name="maySeed">True if the snapshot is still current and previously uncached memberships may be seeded by the caller.</param>
		/// <param name="cancellationToken">Cancels cache access and batch resolution.</param>
		/// <returns>The captured UIDs if seeding is safe; otherwise only those still known to the cache.</returns>
		/// <exception cref="MailboxPositionsChangedException">
		/// The cached mailbox no longer matches the captured folder key and UIDVALIDITY.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested before resolution or while checking batches against the cache.
		/// </exception>
		internal static IList<UniqueId> ResolveSnapshotUids (MailAccount account, string name, Guid key, uint validity, IList<UniqueId> ids, bool maySeed, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (ids.Count == 0)
				return ids;

			using var lease = Open (account, cancellationToken: cancellationToken);
			var cache = lease.Account;
			var folder = Find (cache, name);

			if (folder == null || folder.Key != key || folder.UidValidity != validity)
				throw new MailboxPositionsChangedException ();

			if (maySeed)
				return ids;

			var known = new UniqueIdSet (validity, SortOrder.None);

			foreach (var batch in ids.Chunk (OfflineImapAccount.SummaryFetchBatchSize)) {
				cancellationToken.ThrowIfCancellationRequested ();

				// A later expunge may have removed a membership; never recreate it from stale evidence.
				var page = cache.CreateQuerySnapshot (key, validity, batch).GetCachedPage (cache, 0, batch.Length, cancellationToken);
				known.AddRange (page.Rows.Select (row => row.Summary.UniqueId));
			}

			return known;
		}

		static ImapSearchCriteria PrepareSearch (OfflineImapAccount cache, Guid key, uint validity, FolderQuery query,
			ImapSearchCriteria criteria, bool hideDeleted, ImapClient client, CancellationToken token)
		{
			if (query.PrefersServer (client.Capabilities))
				return criteria;

			if (!query.CanSearchCache)
				return criteria.WithCachedPatterns (cache, key, validity, token);

			// Gmail's raw translation can hide ordinary substring terms inside a server-only query.
			var local = client.Capabilities.Contains (ImapCapability.GMailExt1) ? query.Criteria (hideDeleted) : criteria;
			var prepared = local.WithCachedText (cache, key, validity, token);

			return prepared.HasCachedText ? prepared : criteria;
		}

		static async Task<UniqueId[]> SearchConditionAsync (MailAccount account, ImapClient client, IMailFolder folder,
			Guid folderKey, uint validity, UniqueId[] inventory, Func<bool> current, FolderQuery query, ImapSearchCriteria filter,
			bool hideDeleted, Func<Task> serviceRead, CancellationToken token, ImapAttachmentMatches? attachments, Action<UniqueId>? unknown = null)
		{
			ImapSearchCriteria inner;

			await serviceRead ().ConfigureAwait (false);

			if (!current ())
				throw new MailboxPositionsChangedException ();

			using (var lease = Open (account, baseOnly: true, cancellationToken: token))
				inner = PrepareSearch (lease.Account, folderKey, validity, query, filter, hideDeleted, client, token);

			var members = await inner.SearchMembersAsync (folder, validity, inventory, batch => {
				using var lease = Open (account, cancellationToken: token);
				var page = lease.Account.CreateQuerySnapshot (folderKey, validity, batch);

				return page.GetCachedPage (lease.Account, 0, batch.Length, token);
			}, serviceRead, token, attachments, unknown).ConfigureAwait (false);

			if (!current ())
				throw new MailboxPositionsChangedException ();

			return members;
		}

		/// <summary>
		/// Captures a filtered, ordered set of server UIDs for later paging.
		/// </summary>
		/// <remarks>
		/// Uses the native IMAP order when supported. Otherwise SEARCH supplies the candidates and batched
		/// FETCH commands retrieve sort keys for the refined matches without downloading bodies.
		/// Definite cached text decisions apply only to live UIDs in the same mailbox generation.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="client">Authenticated client for the account.</param>
		/// <param name="name">Full mailbox name.</param>
		/// <param name="query">Folder-specific search criteria and display order.</param>
		/// <param name="hideDeleted">Whether to exclude deleted messages from the live candidates.</param>
		/// <param name="serviceRead">Services pending reader work between search and metadata batches.</param>
		/// <param name="cancellationToken">Cancellation token for selection, search, and fetch.</param>
		/// <param name="attachments">Lookup for matching attachment names scoped to the returned snapshot.</param>
		/// <param name="unknown">Reports each live candidate that could not be classified without downloading content.</param>
		/// <param name="progress">Reports completed and total undecided UIDs for each server text check.</param>
		/// <param name="mergeKeys">When supplied, collect sort values for a cross-mailbox merge instead of ordering this snapshot.</param>
		/// <returns>The paging snapshot, its ordered UIDs, and a check for whether that captured mailbox window is still current.</returns>
		/// <exception cref="InvalidOperationException">
		/// The folder is unknown or its UID generation cannot be verified.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The sort field is unsupported.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server omitted a required sort key other than importance.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public static async Task<(OfflineImapQuerySnapshot Snapshot, UniqueId[] Uids, Func<bool> Current)> OpenSnapshotAsync (MailAccount account, ImapClient client,
			string name, FolderQuery query, bool hideDeleted, Func<Task> serviceRead, CancellationToken cancellationToken, ImapAttachmentMatches? attachments,
			Action<UniqueId>? unknown, Action<int, int>? progress, List<(long Uid, long Number, string? Text)>? mergeKeys = null)
		{
			var field = query.Field;
			var descending = query.Descending;
			var order = NativeSort (field, descending);
			var criteria = query.Criteria (hideDeleted, client.Capabilities);
			bool native = mergeKeys == null && order != null && (field == MailSortField.Index || client.Capabilities.Contains (ImapCapability.Sort));
			IMailFolder folder;
			Func<bool> current;
			Guid folderKey;
			uint validity;
			UniqueId[] matches;

			using (var cacheLease = Open (account, baseOnly: true, cancellationToken: cancellationToken)) {
				var cache = cacheLease.Account;
				var cached = Find (cache, name) ?? throw new InvalidOperationException ($"Unknown cached folder: {name}");

				folderKey = cached.Key;
				folder = await ActionTiming.MeasureAsync ("imap.open-folder", () => cache.OpenReadOnlyFolderAsync (client, folderKey, cancellationToken)).ConfigureAwait (false);
				current = ObserveSnapshot (client, folder);
				validity = folder.UidValidity;
				CheckValidity (folder, validity);

				if (cached.UidValidity == validity)
					criteria = PrepareSearch (cache, folderKey, validity, query, criteria, hideDeleted, client, cancellationToken);

				var candidates = criteria.Candidates;
				var result = native ?
					await ActionTiming.MeasureAsync ("imap-cache.open-query", () => folder.SortAsync (candidates, [order!], cancellationToken), returned: ids => ids.Count).ConfigureAwait (false) :
					await ActionTiming.MeasureAsync ("imap.search", () => folder.SearchAsync (candidates, cancellationToken), folder.Count, returned: ids => ids.Count).ConfigureAwait (false);

				CheckValidity (folder, validity);
				matches = result.Select (uid => new UniqueId (validity, uid.Id)).ToArray ();

				if (native && !criteria.NeedsRefinement)
					return SelectionSnapshot (cache, folderKey, validity, matches, current, cancellationToken);
			}

			// Resolve text before fetching fallback sort keys. Only live candidates can survive,
			// and no cache lease is held while servicing a queued reader between batches.
			if (criteria.NeedsRefinement && matches.Length != 0) {
				OfflineImapQuerySnapshot? snapshot = null;
				Dictionary<MailSearchPlan.ThreadQuery, HashSet<UniqueId>>? threads = null;

				if (criteria.ThreadFilters != null) {
					var ids = matches.Length == folder.Count ? matches : await folder.SearchAsync (SearchQuery.All, cancellationToken).ConfigureAwait (false);
					var inventory = ids.Select (uid => new UniqueId (validity, uid.Id)).OrderBy (uid => uid.Id).ToArray ();
					var summaries = new List<MessageSummary> (inventory.Length);

					if (!current () || inventory.Length != folder.Count)
						throw new MailboxPositionsChangedException ();

					foreach (var batch in inventory.Chunk (OfflineImapAccount.SummaryFetchBatchSize)) {
						await serviceRead ().ConfigureAwait (false);

						CheckValidity (folder, validity);

						using var lease = Open (account, baseOnly: true, cancellationToken: cancellationToken);

						if (!await TryAppendThreadPageAsync (lease.Account, client, folderKey, validity, batch, summaries, cancellationToken).ConfigureAwait (false))
							throw new MailboxPositionsChangedException ();
					}

					var index = new MailThreadIndex<UniqueId> (inventory, ConversationLayout.Threads (summaries, cancellationToken), cancellationToken);
					var uncertain = new Dictionary<MailSearchPlan.ThreadQuery, HashSet<UniqueId>> ();

					threads = [];
					foreach (var (group, filter) in criteria.ThreadFilters) {
						var pending = new List<UniqueId> ();
						var members = await SearchConditionAsync (account, client, folder, folderKey, validity, inventory, current,
							query.ForThread (group.Operand), filter, hideDeleted, serviceRead, cancellationToken, attachments, pending.Add).ConfigureAwait (false);

						threads.Add (group, index.Expand (members, cancellationToken));
						if (pending.Count > 0)
							uncertain.Add (group, index.Expand (pending, cancellationToken));
					}

					criteria = criteria with { UnknownThreads = uncertain };
				}

				matches = await criteria.RefineAsync (folder, validity, matches, (offset, count) => {
					using var lease = Open (account, cancellationToken: cancellationToken);

					snapshot ??= lease.Account.CreateQuerySnapshot (folderKey, validity, matches);
					return snapshot.GetCachedPage (lease.Account, offset, count, cancellationToken);
				}, serviceRead, cancellationToken, attachments, threads, unknown, progress).ConfigureAwait (false);
			}

			bool requireCurrent = criteria.HasCachedText || criteria.ThreadFilters != null;

			if (native)
				return await FinishSnapshotAsync (account, client, name, folderKey, validity, matches, current, requireCurrent, cancellationToken).ConfigureAwait (false);

			var hits = new List<SortHit<UniqueId>> (matches.Length);
			IEnumerable<UniqueId> missing = matches;

			// Small searches probe individual cached rows instead of scanning the whole arrival index.
			if (field == MailSortField.Date && matches.Length > MetadataBatchSize) {
				using var phase = ActionTiming.Measure ("cache.reuse-sort-dates", matches.Length);
				using var lease = Open (account, cancellationToken: cancellationToken);
				var dates = lease.Account.GetIndexedInternalDates (folderKey, validity, cancellationToken);
				var remaining = new List<UniqueId> ();

				foreach (var match in matches) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (dates.TryGetValue (match.Id, out var date))
						hits.Add (new SortHit<UniqueId> (new UniqueId (validity, match.Id), match.Id, date.UtcTicks, null));
					else
						remaining.Add (match);
				}

				missing = remaining;
			}

			using var sortCache = new ImapSortCache (DirectoryFor (account), folderKey, validity);

			foreach (var batch in missing.Chunk (MetadataBatchSize)) {
				// No IMAP command or cache owner is active here. Resume at the same batch after the read.
				cancellationToken.ThrowIfCancellationRequested ();

				await serviceRead ().ConfigureAwait (false);

				CheckValidity (folder, validity);

				var values = await sortCache.ResolveAsync (batch, field, ids => {
					using var lease = Open (account, cancellationToken: cancellationToken);
					var snapshot = lease.Account.CreateQuerySnapshot (folderKey, validity, ids);

					return snapshot.GetCachedPage (lease.Account, 0, ids.Length, cancellationToken).Rows
						.Select (row => ((IMessageSummary) row.Summary, row.Summary.FetchedHeaders));
				}, async (ids, request) => {
					CheckValidity (folder, validity);

					var rows = await ActionTiming.MeasureAsync ("imap.fetch-sort-batch", () => folder.FetchAsync (ids, request, cancellationToken),
						folder.Count, ids.Length, result => result.Count).ConfigureAwait (false);

					CheckValidity (folder, validity);

					return rows;
				}, cancellationToken).ConfigureAwait (false);

				CheckValidity (folder, validity);

				foreach (var (uid, value) in values)
					hits.Add (new SortHit<UniqueId> (new UniqueId (validity, uid.Id), uid.Id, value.Number, value.Text));
			}

			cancellationToken.ThrowIfCancellationRequested ();

			UniqueId[] sorted;

			if (mergeKeys != null) {
				// A server SORT returns only the order, not the values needed to interleave Inboxes.
				if (hits.Count != matches.Length || !current ())
					throw new MailboxPositionsChangedException ();

				foreach (var hit in hits)
					mergeKeys.Add ((hit.Uid, hit.Number, hit.Text));

				sorted = matches;
			} else {
				using (ActionTiming.Measure ("sort.local"))
					sorted = SortedKeys (hits, descending, cancellationToken);
			}

			return await FinishSnapshotAsync (account, client, name, folderKey, validity, sorted, current, requireCurrent, cancellationToken).ConfigureAwait (false);
		}

		static async Task<(OfflineImapQuerySnapshot, UniqueId[], Func<bool>)> FinishSnapshotAsync (MailAccount account, ImapClient client,
			string name, Guid folderKey, uint validity, UniqueId[] sorted, Func<bool> current, bool requireCurrent, CancellationToken cancellationToken)
		{
			using var reopenedLease = Open (account, baseOnly: true, cancellationToken: cancellationToken);
			var reopened = reopenedLease.Account;

			if (sorted.Length != 0 && Find (reopened, name)?.UidValidity == 0)
				await reopened.OpenReadOnlyFolderAsync (client, folderKey, cancellationToken).ConfigureAwait (false);

			if (requireCurrent && !current ())
				throw new MailboxPositionsChangedException ();

			return SelectionSnapshot (reopened, folderKey, validity, sorted, current, cancellationToken);
		}

		static Func<bool> ObserveSnapshot (ImapClient client, IMailFolder folder)
		{
			var epoch = MailboxPositions.Epoch.Observe (folder);
			long membershipRevision = epoch.MembershipRevision;
			long revision = epoch.Revision;
			uint validity = folder.UidValidity;
			int total = folder.Count;
			var next = folder.UidNext;

			return () => (folder.IsOpen && folder.UidValidity == validity && (epoch.Revision == revision || MailboxPositions.MatchesWindow (folder, validity, total, next))) ||
				(!client.IsConnected && epoch.MembershipRevision == membershipRevision);
		}

		static (OfflineImapQuerySnapshot, UniqueId[], Func<bool>) SelectionSnapshot (
			OfflineImapAccount cache, Guid key, uint validity, UniqueId[] ids, Func<bool> current, CancellationToken cancellationToken)
		{
			var snapshot = cache.CreateQuerySnapshot (key, validity, ids);

			if (ids.Length > 0 && current ())
				cache.SeedMessageUids (key, validity, new ArraySegment<UniqueId> (ids, 0, Math.Min (ids.Length, OfflineImapAccount.SummaryFetchBatchSize)), cancellationToken);

			return (snapshot, ids, current);
		}

		/// <summary>
		/// Resolves a page of an ordered UID snapshot to message-list rows.
		/// </summary>
		/// <remarks>
		/// Uses the snapshot's display order even if some summaries must be fetched. Reading this page does not download message bodies.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="client">Authenticated client for retrieving missing summaries.</param>
		/// <param name="snapshot">Snapshot defining the order and mailbox generation.</param>
		/// <param name="start">Zero-based result position of the first requested row.</param>
		/// <param name="count">Number of positions to read.</param>
		/// <param name="cancellationToken">Cancellation token for the page read.</param>
		/// <param name="attachments">Matching names and filename filters for this snapshot.</param>
		/// <returns>Available rows keyed by absolute result position, not by page offset or UID.</returns>
		/// <exception cref="OperationCanceledException">
		/// The read was canceled.
		/// </exception>
		public static async Task<IReadOnlyDictionary<int, object>> ReadSnapshotAsync (MailAccount account, ImapClient client,
			OfflineImapQuerySnapshot snapshot, int start, int count, CancellationToken cancellationToken, ImapAttachmentMatches? attachments)
		{
			using var cacheLease = Open (account, baseOnly: true);
			var cache = cacheLease.Account;
			var page = await ActionTiming.MeasureAsync ("imap-cache.snapshot-page", () => snapshot.GetPageAsync (cache, client, start, count, cancellationToken), requested: count, returned: page => page.Rows.Count).ConfigureAwait (false);

			return page.Rows.Where (row => row.Summary.Envelope != null).ToDictionary (row => row.ResultIndex, row => (object) Row (account, row.Summary, attachments));
		}

		/// <summary>
		/// Resolves an ordered snapshot page using only cached envelopes.
		/// </summary>
		/// <remarks>
		/// Unavailable envelopes leave gaps at their absolute snapshot positions rather than shifting the remaining rows.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="snapshot">Snapshot defining the order and mailbox generation.</param>
		/// <param name="start">Zero-based position of the first requested row.</param>
		/// <param name="count">Number of positions to inspect.</param>
		/// <param name="cancellationToken">Cancellation token for the cache read.</param>
		/// <param name="attachments">Matching names and filename filters for this snapshot.</param>
		/// <returns>Available rows keyed by absolute result position.</returns>
		/// <exception cref="OperationCanceledException">
		/// The page read was canceled.
		/// </exception>
		internal static IReadOnlyDictionary<int, object> ReadCachedSnapshot (MailAccount account, OfflineImapQuerySnapshot snapshot, int start, int count,
			CancellationToken cancellationToken, ImapAttachmentMatches? attachments)
		{
			using var cacheLease = Open (account);
			var cache = cacheLease.Account;
			var page = snapshot.GetCachedPage (cache, start, count, cancellationToken);

			return page.Rows.Where (row => row.Summary.Envelope != null).ToDictionary (row => row.ResultIndex, row => (object) Row (account, row.Summary, attachments));
		}
	}
}
