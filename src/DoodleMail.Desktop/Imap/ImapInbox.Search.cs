// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	internal static partial class ImapInbox
	{
		/// <summary>
		/// Holds just the values needed to sort a matching message without retaining its full summary.
		/// </summary>
		/// <remarks>
		/// Only the active sort value and message identifiers are retained. The UID breaks ties without keeping the entire MailKit summary in memory.
		/// </remarks>
		/// <typeparam name="T">Offline membership key or server UID returned to the caller.</typeparam>
		/// <param name="Key">Identity returned after sorting.</param>
		/// <param name="Uid">Numeric mailbox UID for breaking ties in ascending mailbox order.</param>
		/// <param name="Number">Numeric sort value used when there is no text sort value.</param>
		/// <param name="Text">Case-insensitive text sort value, or null for numeric ordering.</param>
		readonly record struct SortHit<T> (T Key, uint Uid, long Number, string? Text);

		static SortHit<T> SortValue<T> (T key, IMessageSummary summary, MailSortField field)
		{
			var value = ImapSortCache.Value (summary, field);

			return new SortHit<T> (key, summary.UniqueId.Id, value.Number, value.Text);
		}

		static T[] SortedKeys<T> (List<SortHit<T>> hits, bool descending, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			hits.Sort ((x, y) => {
				int cmp = x.Text != null ? StringComparer.OrdinalIgnoreCase.Compare (x.Text, y.Text) : x.Number.CompareTo (y.Number);

				if (cmp != 0)
					return descending ? -Math.Sign (cmp) : cmp;

				// Native SORT breaks ties by ascending mailbox index even for REVERSE.
				cmp = x.Uid.CompareTo (y.Uid);

				return cmp != 0 ? cmp : Comparer<T>.Default.Compare (x.Key, y.Key);
			});

			cancellationToken.ThrowIfCancellationRequested ();

			return hits.Select (h => h.Key).ToArray ();
		}

		static IEnumerable<OfflineImapMessageSummary> ResolveCachedMatches (OfflineImapAccount cache, OfflineImapFolder folder,
			IReadOnlyList<Guid> keys, CancellationToken token)
		{
			var ids = new Dictionary<UniqueId, Guid> (keys.Count);

			foreach (var key in keys) {
				token.ThrowIfCancellationRequested ();

				if (cache.GetCachedMembership (key) is { Uid: > 0 } item && item.FolderKey == folder.Key)
					ids.TryAdd (new UniqueId (folder.UidValidity, item.Uid), key);
			}

			if (ids.Count == 0)
				yield break;

			var snapshot = cache.CreateQuerySnapshot (folder.Key, folder.UidValidity, ids.Keys.ToArray ());
			var page = snapshot.GetCachedPage (cache, 0, ids.Count, token);

			foreach (var hit in page.Rows) {
				var summary = hit.Summary;

				if (summary.Envelope != null && ids[summary.UniqueId] == summary.Key)
					yield return summary;
			}
		}

		/// <summary>
		/// Streams provisional membership keys and builds an ordered UID snapshot only for a fully decidable search.
		/// </summary>
		/// <remarks>
		/// The caller owns the cache. A missing inventory lets the server start while the preview continues.
		/// Only matching summaries are resolved, and only their sort keys survive each batch.
		/// </remarks>
		/// <returns>The last synchronized window and its sorted matches, or null when IMAP must complete the search.</returns>
		internal static (MailboxPositions Window, OfflineImapQuerySnapshot Snapshot, UniqueId[] Uids)? SearchCachedSnapshot (
			string directory, OfflineImapAccount cache, OfflineImapFolder folder, ImapSearchCriteria query, MailSortField field,
			bool descending, Action<CachedSearchProgress, IReadOnlyList<Guid>> progress, Action incomplete, CancellationToken token)
		{
			token.ThrowIfCancellationRequested ();

			long revision = cache.Revision;
			var inventory = cache.GetCachedServerUids (folder.Key, folder.UidValidity, token);
			var window = MailboxPositions.FindCompleteInventory (directory, folder.Key, folder.UidValidity, inventory);

			if (window == null) {
				incomplete ();
				query.ScanCache (cache, folder.Key, progress, token);
				return null;
			}

			var matches = new List<Guid> ();
			bool complete = query.SearchCached (cache, folder.Key, inventory.Count, (coverage, keys) => {
				matches.AddRange (keys);
				progress (coverage, keys);
			}, token, incomplete);

			if (!complete || cache.Revision != revision)
				return null;

			var hits = new List<SortHit<UniqueId>> (matches.Count);

			foreach (var batch in matches.Chunk (OfflineImapAccount.SummaryFetchBatchSize)) {
				foreach (var summary in ResolveCachedMatches (cache, folder, batch, token)) {
					if (!ImapSortCache.Known (summary, field) || (field == MailSortField.Importance &&
						!ImapSortCache.ImportanceHeaders.All (summary.FetchedHeaders.Contains)))
						return null;

					hits.Add (SortValue (summary.UniqueId, summary, field));
				}
			}

			if (hits.Count != matches.Count)
				return null;

			var uids = SortedKeys (hits, descending, token);
			var snapshot = cache.CreateQuerySnapshot (folder.Key, folder.UidValidity, uids);

			return cache.Revision == revision ? (window, snapshot, uids) : null;
		}
	}
}
