// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Tracks which page of a mailbox's UID snapshot still needs summary backfill.
	/// </summary>
	/// <remarks>
	/// A change to UIDVALIDITY, count, or UIDNEXT invalidates the cursor, even when the count alone stays the same.
	/// </remarks>
	internal sealed class SummaryBackfill
	{
		(uint Generation, int Count, UniqueId? Next) window;
		(MailboxPositions.Epoch?, long) observed;
		(int Start, int End) processed;
		InboxUidWindow? arrivals;

		/// <summary>
		/// Removes cached server memberships absent from an unfiltered UID search of the same mailbox generation.
		/// </summary>
		/// <remarks>
		/// Capture candidates before the search so a concurrent append cannot be mistaken for a removal.
		/// Local-only rows and merely flagged-deleted messages are not expunged.
		/// </remarks>
		internal static async Task PruneMissingAsync (OfflineImapAccount cache, OfflineImapFolder folder, IMailFolder remote, CancellationToken cancellationToken)
		{
			if (!remote.IsOpen || folder.UidValidity == 0 || remote.UidValidity != folder.UidValidity)
				return;

			var cached = new UniqueIdSet (folder.UidValidity, SortOrder.Ascending);
			const int batch = 256;

			for (int offset = 0;; offset += batch) {
				cancellationToken.ThrowIfCancellationRequested ();

				var page = cache.GetSummaries (folder.Key, offset, batch, SortOrder.Ascending);

				foreach (var row in page) {
					if (row.UniqueId.IsValid && row.UniqueId.Validity == folder.UidValidity)
						cached.Add (row.UniqueId);
				}

				if (page.Count < batch)
					break;
			}

			if (cached.Count == 0)
				return;

			var present = await remote.SearchAsync (SearchQuery.All, cancellationToken).ConfigureAwait (false);

			if (remote.UidValidity != folder.UidValidity)
				return;

			var live = present as UniqueIdSet ?? new UniqueIdSet (present);
			var missing = cached.Where (uid => !live.Contains (uid)).ToArray ();

			if (missing.Length > 0)
				cache.RemoveExpungedUids (folder.Key, missing, cancellationToken);
		}

		/// <summary>
		/// Adopts a verified append-only inventory without reseeding the already committed prefix.
		/// </summary>
		internal void Append (IMailFolder folder, int previous, InboxUidWindow ids)
		{
			var epoch = MailboxPositions.Epoch.Observe (folder);
			bool samePrefix = window.Generation == folder.UidValidity && window.Count == previous;
			int added = ids.Count - previous;

			// In newest-first order, revisit the new front page, then step over the
			// previously processed span rather than rescanning a fully cached Inbox.
			if (samePrefix && Descending) {
				if (Offset >= processed.End - processed.Start)
					processed = (0, Offset);

				processed = (added + processed.Start, added + processed.End);
			} else {
				processed = default;
			}

			SeedOffset = samePrefix ? Math.Max (0, SeedOffset) : 0;
			Offset = samePrefix && !Descending ? Offset : 0;
			window = (folder.UidValidity, ids.Count, folder.UidNext);
			observed = (epoch, epoch.Revision);
			arrivals = ids;
			Snapshot = null;
		}

		/// <summary>
		/// Indicates whether pages can be read from an in-memory UID inventory.
		/// </summary>
		internal bool HasInventory {
			get {
				return Snapshot != null || arrivals != null;
			}
		}

		/// <summary>
		/// Gets the processing direction for UID pages.
		/// </summary>
		/// <remarks>
		/// Direction changes the order returned by paging, not the order used to store the snapshot.
		/// </remarks>
		/// <value>True to process the largest UIDs first.</value>
		internal bool Descending { get; }

		/// <summary>
		/// Gets the number of positions already processed in the current window.
		/// </summary>
		/// <remarks>
		/// Counts already cached positions as well as newly fetched ones and resets when the window changes.
		/// </remarks>
		/// <value>Zero-based offset of the next position in processing order.</value>
		internal int Offset { get; private set; }

		/// <summary>
		/// Gets the packed identifiers captured for the current window.
		/// </summary>
		/// <remarks>
		/// The array is shared with snapshot persistence; treat it as read-only. UIDVALIDITY belongs to the window rather than the packed bytes.
		/// </remarks>
		/// <value>Ascending little-endian 32-bit UIDs, or null until capture.</value>
		internal byte[]? Snapshot { get; private set; }

		/// <summary>
		/// Gets or sets the committed prefix of identity seeds, or -1 before reading the checkpoint.
		/// </summary>
		internal int SeedOffset { get; private set; } = -1;

		/// <summary>
		/// Obtains the UID inventory after the first display page, then seeds a bounded number of identity batches.
		/// </summary>
		/// <remarks>
		/// The caller owns the serialized IMAP session. A completed SEARCH is discarded if membership
		/// changed during the command. Only committed seed batches advance the durable cursor.
		/// </remarks>
		internal async Task<bool> DiscoverAsync (MailboxPositions map, Func<Task<IList<UniqueId>>> search, Func<bool> current,
			Action<UniqueId[]> seed, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (SeedOffset < 0)
				SeedOffset = map.ReadSeedProgress ();

			if (!HasInventory && map.ReadSnapshot (0, 0, false) == null) {
				var ids = await search ().ConfigureAwait (false);

				cancellationToken.ThrowIfCancellationRequested ();

				if (!current ())
					return false;

				Capture (ids);

				try {
					map.SaveSnapshot (Snapshot!);
				} catch {
					Snapshot = null;
					throw;
				}
			}

			for (int i = 0; i < 16 && SeedOffset < window.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!current ())
					return false;

				int count = Math.Min (OfflineImapAccount.SummaryFetchBatchSize, window.Count - SeedOffset);
				var ids = arrivals != null ? arrivals.Read (SeedOffset, count, false) : Snapshot is { } captured ?
					Decode (captured.AsSpan (SeedOffset * sizeof (uint), count * sizeof (uint)), window.Generation, false) :
					map.ReadSnapshot (SeedOffset, count, false) ?? throw new InvalidDataException ("The saved UID inventory was replaced.");

				seed (ids);
				SeedOffset += count;

				if (arrivals == null)
					map.SaveSeedProgress (SeedOffset);
			}

			return SeedOffset == window.Count;
		}

		/// <summary>
		/// Checks the live mailbox epoch as well as its SELECT-time window before reusing a cursor.
		/// </summary>
		internal bool NeedsPage (IMailFolder folder)
		{
			var epoch = MailboxPositions.Epoch.Observe (folder);
			var current = (epoch, epoch.Revision);

			if (arrivals != null && epoch.CanReuse && folder.UidValidity == window.Generation &&
				folder.Count == window.Count && folder.UidNext?.Id == (long) arrivals.Last + 1)
				window.Next = folder.UidNext;

			if (observed != current) {
				if (!epoch.CanReuse || folder.UidNext == null)
					window = default;

				observed = current;
			}

			return NeedsPage (folder.UidValidity, folder.Count, folder.UidNext);
		}

		/// <summary>
		/// Retains progress over immutable UIDs when fetching them reselected the same window.
		/// </summary>
		internal void ObserveUidFetch (IMailFolder folder)
		{
			var epoch = MailboxPositions.Epoch.Observe (folder);

			if (epoch.CanReuse)
				observed = (epoch, epoch.Revision);
		}

		/// <summary>
		/// Starts an empty backfill cursor.
		/// </summary>
		/// <remarks>
		/// Call <see cref="NeedsPage(IMailFolder)"/> with the selected mailbox before capturing search results.
		/// </remarks>
		/// <param name="descending">Whether to process the largest UIDs first.</param>
		public SummaryBackfill (bool descending = false)
		{
			Descending = descending;
		}

		/// <summary>
		/// Measures envelope coverage against the selected mailbox, reconciling expunged memberships when necessary.
		/// </summary>
		/// <remarks>
		/// Fetching more pages cannot fix an overfull cache, and an empty mailbox has no pages to
		/// fetch. Refresh the mailbox read-only and count again rather than rounding down the cached count.
		/// </remarks>
		/// <param name="cache">The account's offline cache.</param>
		/// <param name="local">Cached mailbox corresponding to the selected server folder.</param>
		/// <param name="client">Authenticated IMAP session, not used concurrently.</param>
		/// <param name="remote">Selected server mailbox supplying the live count and UIDVALIDITY.</param>
		/// <param name="cancellationToken">Cancellation token for membership reconciliation.</param>
		/// <returns>The cached envelope count for this mailbox generation.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal static async Task<int> CountCachedAsync (OfflineImapAccount cache, OfflineImapFolder local, ImapClient client,
			IMailFolder remote, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (local.UidValidity != remote.UidValidity)
				return 0;

			int cached = cache.GetCachedEnvelopeCount (local.Key);

			if (cached <= remote.Count)
				return cached;

			await cache.RefreshFolderAsync (client, local.Key, cancellationToken).ConfigureAwait (false);

			return cache.GetCachedEnvelopeCount (local.Key);
		}

		/// <summary>
		/// Checks for remaining positions and resets the cursor if the mailbox window changed.
		/// </summary>
		/// <remarks>
		/// Check each time the mailbox is selected. A changed UIDNEXT invalidates prior positions even when the message count is unchanged.
		/// </remarks>
		/// <param name="generation">Mailbox UIDVALIDITY, or zero if unknown.</param>
		/// <param name="count">Current message count.</param>
		/// <param name="next">Current UIDNEXT, or null if not advertised.</param>
		/// <returns>True if the mailbox generation is known and there are unprocessed positions.</returns>
		public bool NeedsPage (uint generation, int count, UniqueId? next)
		{
			if (window != (generation, count, next)) {
				window = (generation, count, next);
				Snapshot = null;
				arrivals = null;
				processed = default;
				Offset = 0;
				SeedOffset = -1;
			}

			return generation != 0 && Offset < count;
		}

		/// <summary>
		/// Captures all message UIDs for the current mailbox window.
		/// </summary>
		/// <remarks>
		/// SEARCH results need not arrive sorted. Identifiers without an explicit validity are accepted in the selected window.
		/// </remarks>
		/// <param name="result">Complete UID result of searching the selected mailbox.</param>
		/// <exception cref="InvalidDataException">
		/// The count differs from the window, or a UID is zero, duplicated, or explicitly belongs to another generation.
		/// </exception>
		internal void Capture (IList<UniqueId> result)
		{
			if (result.Count != window.Count)
				throw new InvalidDataException ("The IMAP search did not return a UID for every message.");

			var data = new byte[checked (window.Count * sizeof (uint))];
			var ids = MemoryMarshal.Cast<byte, uint> (data.AsSpan ());
			bool ordered = true;
			uint previous = 0;
			int index = 0;

			foreach (var uid in result) {
				if (uid.Id == 0 || uid.Id == previous || (uid.Validity != 0 && uid.Validity != window.Generation))
					throw new InvalidDataException ("Invalid UID in the mailbox snapshot.");

				ordered &= uid.Id > previous;
				ids[index++] = uid.Id;
				previous = uid.Id;
			}

			if (!ordered) {
				ids.Sort ();

				for (int i = 1; i < ids.Length; i++) {
					if (ids[i] == ids[i - 1])
						throw new InvalidDataException ("Invalid UID in the mailbox snapshot.");
				}
			}

			if (!BitConverter.IsLittleEndian)
				BinaryPrimitives.ReverseEndianness (ids, ids);

			Snapshot = data;
		}

		/// <summary>
		/// Reads the next page from the captured UID snapshot without advancing.
		/// </summary>
		/// <remarks>
		/// Call after capture, then advance only after the returned positions have been processed. The last page can be shorter.
		/// </remarks>
		/// <param name="size">Maximum number of UIDs to return.</param>
		/// <returns>The page in the configured processing order.</returns>
		internal UniqueId[] Page (int size)
		{
			int count = Math.Min (size, window.Count - Offset);

			if (Offset < processed.Start)
				count = Math.Min (count, processed.Start - Offset);

			int first = Descending ? window.Count - Offset - count : Offset;

			if (arrivals != null)
				return arrivals.Read (Offset, count, Descending);

			return Decode (Snapshot!.AsSpan (first * sizeof (uint), count * sizeof (uint)), window.Generation, Descending);
		}

		/// <summary>
		/// Expands packed mailbox UIDs into MailKit identifiers.
		/// </summary>
		/// <remarks>
		/// The bytes store only numeric UIDs. The caller supplies the matching mailbox generation so IDs are not mistaken for those from another window.
		/// </remarks>
		/// <param name="bytes">A sequence of little-endian 32-bit UIDs in ascending order.</param>
		/// <param name="validity">UIDVALIDITY of the captured mailbox.</param>
		/// <param name="descending">Whether to reverse the stored order.</param>
		/// <returns>The decoded UIDs in the requested direction.</returns>
		internal static UniqueId[] Decode (ReadOnlySpan<byte> bytes, uint validity, bool descending)
		{
			var ids = new UniqueId[bytes.Length / sizeof (uint)];

			for (int i = 0; i < ids.Length; i++)
				ids[descending ? ids.Length - 1 - i : i] = new UniqueId (validity, BinaryPrimitives.ReadUInt32LittleEndian (bytes.Slice (i * sizeof (uint))));

			return ids;
		}

		/// <summary>
		/// Moves past processed positions in the captured window.
		/// </summary>
		/// <remarks>
		/// Advance by page positions rather than newly fetched summaries: some positions may already have envelopes.
		/// </remarks>
		/// <param name="count">Number of processed positions in the current page.</param>
		internal void Advance (int count)
		{
			Offset += count;

			if (Offset >= processed.Start && Offset < processed.End)
				Offset = processed.End;
		}
	}
}
