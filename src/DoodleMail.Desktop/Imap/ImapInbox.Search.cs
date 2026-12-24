// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MimeKit;

namespace DoodleMail.Desktop {
	internal static partial class ImapInbox
	{
		/// <summary>
		/// Copies just the threading metadata, using the snapshot position rather than the IMAP sequence number.
		/// </summary>
		internal static MessageSummary ThreadSummary (IMessageSummary row, int position)
		{
			var references = row.References;

			if (references is not { Count: > 0 } && row.Envelope?.InReplyTo is { } parent)
				references = new MessageIdList { parent };

			return new MessageSummary (position) {
				ThreadId = row.ThreadId, Envelope = row.Envelope, References = references, InternalDate = row.InternalDate
			};
		}

		/// <summary>
		/// Appends one batch of threading headers in UID order, fetching only missing summaries.
		/// </summary>
		/// <remarks>
		/// The caller owns the base-summary cache and serialized client. A missing membership
		/// invalidates the conversation map rather than supplying evidence for a negative search.
		/// </remarks>
		/// <returns>False if a UID disappeared before the entire batch could be read.</returns>
		internal static async Task<bool> TryAppendThreadPageAsync (OfflineImapAccount cache, ImapClient client, Guid folder, uint validity,
			UniqueId[] batch, List<MessageSummary> summaries, CancellationToken token)
		{
			var snapshot = cache.CreateQuerySnapshot (folder, validity, batch);
			var page = snapshot.GetCachedPage (cache, 0, batch.Length, token);
			var known = page.Rows.Where (row => row.Summary.Envelope != null && row.Summary.References != null)
				.ToDictionary (row => row.Summary.UniqueId, row => row.Summary);
			var missing = batch.Where (uid => !known.ContainsKey (uid)).ToArray ();

			if (missing.Length != 0) {
				var pending = cache.CreateQuerySnapshot (folder, validity, missing);
				var fetched = await pending.GetPageAsync (cache, client, 0, missing.Length, token).ConfigureAwait (false);

				foreach (var row in fetched.Rows) {
					if (row.Summary.Envelope == null || row.Summary.References == null)
						throw new ImapProtocolException ("The server omitted threading headers needed for conversation search.");

					known.Add (row.Summary.UniqueId, row.Summary);
				}
			}

			if (known.Count != batch.Length)
				return false;

			foreach (var uid in batch) {
				token.ThrowIfCancellationRequested ();
				summaries.Add (ThreadSummary (known[uid], summaries.Count));
			}

			return true;
		}

		/// <summary>
		/// Finds a visible body match in a cached original or individually cached text sections.
		/// </summary>
		/// <remarks>
		/// The caller owns the cache. No cache miss queues a download, and neither attachments nor
		/// embedded messages supply preview text. The excerpt is never written to the summary.
		/// </remarks>
		/// <param name="cache">The open offline account for this result.</param>
		/// <param name="key">The membership key, not the mailbox UID or shared part cache key.</param>
		/// <param name="highlights">Positive terms for the resolved folder query.</param>
		/// <param name="token">Cancels parsing and section lookups.</param>
		/// <returns>A short excerpt, or null when no cached text explains the match.</returns>
		internal static async Task<string?> CachedExcerptAsync (OfflineImapAccount cache, Guid key, MailSearchHighlights highlights, CancellationToken token)
		{
			string? excerpt = null;

			await MatchCachedBodyAsync (cache, key, null, text => (excerpt = highlights.BodyExcerpt (text)) != null, token).ConfigureAwait (false);

			return excerpt;
		}

		/// <summary>
		/// Tests visible text in a cached original or its cached sections without scheduling any downloads.
		/// </summary>
		/// <remarks>
		/// A hit in any part is conclusive. A miss is conclusive only if every eligible part was available.
		/// The caller owns the cache and supplies a membership key, not a UID.
		/// </remarks>
		internal static async Task<bool?> MatchCachedBodyAsync (OfflineImapAccount cache, Guid key, BodyPart? root, Func<string, bool> matches, CancellationToken token)
		{
			token.ThrowIfCancellationRequested ();

			try {
				using var stream = cache.OpenContent (key);
				using var message = MimeMessage.Load (stream, MimeContentStorage.Source, token);
				using var parts = new MimeIterator (message);

				while (parts.MoveNext ()) {
					token.ThrowIfCancellationRequested ();

					if (parts.Current.IsAttachment || parts.Current is MessagePart)
						parts.SkipChildren ();
					else if (parts.Current is TextPart text && matches (FieldSearchQuery.BodyText (text)))
						return true;
				}

				return false;
			} catch (FileNotFoundException) {
				// The original may be absent even when individual sections are cached.
			}

			if (root == null && (cache.GetCachedMembership (key)?.BodyStructure is not { } structure ||
				!BodyPart.TryParse (structure, out root) || root == null))
				return null;

			using var sections = new BodyPartIterator (root);
			bool complete = true;

			while (sections.MoveNext ()) {
				token.ThrowIfCancellationRequested ();

				if (sections.Current is BodyPartMessage or BodyPartMultipart { ContentDisposition.IsAttachment: true }) {
					sections.SkipChildren ();
					continue;
				}

				if (sections.Current is not BodyPartText { IsAttachment: false } part)
					continue;

				using var entity = await cache.GetCachedSearchTextAsync (key, part, token).ConfigureAwait (false);

				if (entity is not TextPart { IsAttachment: false } text)
					complete = false;
				else if (matches (FieldSearchQuery.BodyText (text)))
					return true;
			}

			return complete ? false : null;
		}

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
