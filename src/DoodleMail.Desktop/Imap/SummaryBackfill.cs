// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics;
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
		int seedBatchSize = OfflineImapAccount.SummaryFetchBatchSize;
		(uint Generation, int Count, UniqueId? Next) window;
		(MailboxPositions.Epoch?, long) observed;
		(int Start, int End) processed;
		InboxUidWindow? arrivals;
		Guid? coverageToken;
		int verified, checkpoint;

		/// <summary>
		/// Removes cached server memberships absent from an unfiltered UID search of the same mailbox generation.
		/// </summary>
		/// <remarks>
		/// Capture candidates before the search so a concurrent append cannot be mistaken for a removal.
		/// Local-only rows and merely flagged-deleted messages are not expunged.
		/// </remarks>
		/// <param name="cache">The caller's offline account containing the memberships to reconcile.</param>
		/// <param name="folder">The cached folder whose server UIDs are candidates for removal.</param>
		/// <param name="remote">The corresponding mailbox selected on the caller's authenticated connection.</param>
		/// <param name="cancellationToken">Cancels the cache read, server search or removal.</param>
		/// <returns>A task that completes after pruning or without changes if the mailbox generation cannot be confirmed.</returns>
		/// <exception cref="OperationCanceledException">
		/// Reconciliation was canceled.
		/// </exception>
		internal static async Task PruneMissingAsync (OfflineImapAccount cache, OfflineImapFolder folder, IMailFolder remote, CancellationToken cancellationToken)
		{
			if (!remote.IsOpen || folder.UidValidity == 0 || remote.UidValidity != folder.UidValidity)
				return;

			var cached = cache.GetCachedServerUids (folder.Key, folder.UidValidity, cancellationToken);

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
		/// <remarks>
		/// A newest-first scan revisits the new front of the mailbox and skips the previously processed span.
		/// Preview scanning restarts at the newest UID regardless of summary direction.
		/// </remarks>
		/// <param name="folder">The selected Inbox after the arrivals were verified.</param>
		/// <param name="previous">The number of positions before the append.</param>
		/// <param name="ids">The verified window containing the old prefix and new arrivals.</param>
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
			PreviewOffset = 0;
			window = (folder.UidValidity, ids.Count, folder.UidNext);
			coverageToken = null;
			verified = checkpoint = 0;
			observed = (epoch, epoch.Revision);
			arrivals = ids;
			Snapshot = null;
		}

		/// <summary>
		/// Indicates whether pages can be read from an in-memory UID inventory.
		/// </summary>
		/// <value>True when a packed snapshot or a verified arrival window is available without reading the positions database.</value>
		internal bool HasInventory {
			get {
				return Snapshot != null || arrivals != null;
			}
		}

		/// <summary>
		/// Fetches a bounded list of missing summaries for a single mailbox generation.
		/// </summary>
		/// <remarks>
		/// Snapshot paging can reuse the selected mailbox, but splits large requests into worker-sized commands.
		/// Send a larger batch as a UID page instead; its UIDs carry the generation for verification on reselect.
		/// </remarks>
		/// <param name="cache">The caller's offline account in which to store the summaries.</param>
		/// <param name="client">The borrowed authenticated client for this mailbox.</param>
		/// <param name="folderKey">The persistent folder key in the offline account.</param>
		/// <param name="validity">The mailbox UIDVALIDITY used to construct the query snapshot.</param>
		/// <param name="missing">UIDs in that generation whose cached envelopes are missing.</param>
		/// <param name="cancellationToken">Cancels the page request and cache work.</param>
		/// <returns>The number of returned rows containing envelopes, which can be less than the requested count.</returns>
		/// <exception cref="OperationCanceledException">
		/// The summary request was canceled.
		/// </exception>
		internal static async Task<int> FetchEnvelopesAsync (OfflineImapAccount cache, ImapClient client, Guid folderKey, uint validity, IList<UniqueId> missing, CancellationToken cancellationToken)
		{
			if (missing.Count > OfflineImapAccount.SummaryFetchBatchSize) {
				var rows = await cache.RefreshUidPageAsync (client, folderKey, missing, cancellationToken).ConfigureAwait (false);
				return rows.Count (row => row.Envelope != null);
			}

			var page = cache.CreateQuerySnapshot (folderKey, validity, missing);
			var result = await page.GetPageAsync (cache, client, 0, page.Count, cancellationToken).ConfigureAwait (false);

			return result.Rows.Count (row => row.Summary.Envelope != null);
		}

		/// <summary>
		/// Fills the selected mailbox one page at a time, publishing committed coverage between fetches.
		/// </summary>
		/// <remarks>
		/// The caller owns the connection and cursor exclusively. A replacement mailbox must start its own download;
		/// canceling a view suppresses late progress notifications without rolling back previously committed pages.
		/// </remarks>
		/// <param name="folder">The selected mailbox whose live state determines whether more pages are needed.</param>
		/// <param name="validity">The UIDVALIDITY for which progress may be published.</param>
		/// <param name="fetch">Processes the next page, advances this cursor and returns the cached envelope count.</param>
		/// <param name="report">Receives each completed count while the same generation is selected.</param>
		/// <param name="cancellationToken">Checked before and after each fetch; the delegate controls in-flight cancellation.</param>
		/// <returns>A task that completes when no page remains or the mailbox generation changes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Backfill was canceled before or during a page, or before reporting its progress.
		/// </exception>
		internal async Task FillAsync (IMailFolder folder, uint validity, Func<Task<int>> fetch, Action<int> report, CancellationToken cancellationToken)
		{
			while (folder.UidValidity == validity && NeedsPage (folder)) {
				cancellationToken.ThrowIfCancellationRequested ();

				int cached = await fetch ();

				cancellationToken.ThrowIfCancellationRequested ();

				if (folder.UidValidity == validity)
					report (cached);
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
		/// Gets the maximum number of missing envelopes to fetch in one dedicated background command.
		/// </summary>
		/// <value>The adaptive batch size, initially the offline account's summary fetch batch size.</value>
		internal int FetchLimit { get; private set; } = OfflineImapAccount.SummaryFetchBatchSize;

		/// <summary>
		/// Adjusts the next batch toward half a second of fetch and commit time, growing only after a full batch.
		/// </summary>
		/// <param name="requested">The number of missing envelopes requested in the completed command.</param>
		/// <param name="elapsed">The measured time to fetch and commit that batch.</param>
		internal void ObserveFetch (int requested, TimeSpan elapsed)
		{
			double estimate = requested * 500d / Math.Max (1, elapsed.TotalMilliseconds);

			if (elapsed.TotalMilliseconds > 500 || requested == FetchLimit)
				FetchLimit = (int) Math.Clamp (estimate, 32, Math.Min (1000, FetchLimit * 2));
		}

		/// <summary>
		/// Gets or sets the number of newest-first positions fully checked for previews in this window.
		/// </summary>
		/// <value>The next preview offset from the highest UID, independent of the core summary cursor.</value>
		internal int PreviewOffset { get; set; }

		/// <summary>
		/// Gets the packed identifiers captured for the current window.
		/// </summary>
		/// <remarks>
		/// The array is shared with snapshot persistence; treat it as read-only. UIDVALIDITY belongs to the window rather than the packed bytes.
		/// </remarks>
		/// <value>Ascending little-endian 32-bit UIDs, or null until capture.</value>
		internal byte[]? Snapshot { get; private set; }

		/// <summary>
		/// Gets the committed prefix of identity seeds.
		/// </summary>
		/// <value>The number of ascending positions with committed memberships, or -1 before checking saved progress.</value>
		internal int SeedOffset { get; private set; } = -1;

		/// <summary>
		/// Obtains the UID inventory after the first display page, then seeds a bounded number of identity batches.
		/// </summary>
		/// <remarks>
		/// The caller owns the serialized IMAP session. A completed SEARCH is discarded if membership
		/// changed during the command. Only committed seed batches advance the durable cursor.
		/// </remarks>
		/// <param name="map">The UID inventory and checkpoint store for the selected window.</param>
		/// <param name="search">Searches for every UID if no reusable inventory exists.</param>
		/// <param name="current">Checks whether the mailbox still matches the captured window and revision.</param>
		/// <param name="seed">Commits local memberships for an ascending batch of generation-qualified UIDs.</param>
		/// <param name="cancellationToken">Cancels discovery or further seeding without undoing committed batches.</param>
		/// <param name="indexed">Optionally receives the total seeded position count after each commit.</param>
		/// <returns>True when all positions have membership keys; false when more work remains or the window changed.</returns>
		/// <exception cref="InvalidDataException">
		/// The UID inventory is incomplete, inconsistent with the mailbox window or replaced during seeding.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Inventory discovery or seeding was canceled.
		/// </exception>
		internal async Task<bool> DiscoverAsync (MailboxPositions map, Func<Task<IList<UniqueId>>> search, Func<bool> current,
			Action<UniqueId[]> seed, CancellationToken cancellationToken, IProgress<int>? indexed = null)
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

			// Bound a scheduling slice independently of the size of each SQLite transaction.
			int remaining = Math.Min (4096, window.Count - SeedOffset);

			while (remaining > 0) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!current ())
					return false;

				int count = Math.Min (seedBatchSize, remaining);
				var ids = arrivals != null ? arrivals.Read (SeedOffset, count, false) : Snapshot is { } captured ?
					Decode (captured.AsSpan (SeedOffset * sizeof (uint), count * sizeof (uint)), window.Generation, false) :
					map.ReadSnapshot (SeedOffset, count, false) ?? throw new InvalidDataException ("The saved UID inventory was replaced.");

				long started = Stopwatch.GetTimestamp ();
				seed (ids);
				double elapsed = Stopwatch.GetElapsedTime (started).TotalMilliseconds;

				if (elapsed > 75 || count == seedBatchSize)
					seedBatchSize = (int) Math.Clamp (count * 75d / Math.Max (1, elapsed), 64, Math.Min (seedBatchSize * 2, OfflineImapAccount.MembershipSeedBatchSize));

				SeedOffset += count;
				remaining -= count;

				// Replaying a committed membership lookup reuses the same key. Checkpoint once
				// per slice rather than flushing a second database after every transaction.
				if (arrivals == null && (remaining == 0 || cancellationToken.IsCancellationRequested))
					map.SaveSeedProgress (SeedOffset);

				indexed?.Report (SeedOffset);
			}

			return SeedOffset == window.Count;
		}

		/// <summary>
		/// Checks the live mailbox epoch as well as its SELECT-time window before reusing a cursor.
		/// </summary>
		/// <remarks>
		/// An interrupted observation without a reusable UIDNEXT invalidates the old cursor, even when the count is unchanged.
		/// </remarks>
		/// <param name="folder">The selected mailbox supplying the current generation, count, UIDNEXT and event history.</param>
		/// <returns>True when UIDVALIDITY is known and positions remain to be processed.</returns>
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
		/// <param name="folder">The reselected mailbox after the caller has confirmed UIDVALIDITY, count and UIDNEXT.</param>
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
		/// fetch. Compare membership UIDs and count again; refreshing every summary here holds the
		/// shared cache lock while loading the whole mailbox, blocking visible pages.
		/// </remarks>
		/// <param name="cache">The account's offline cache.</param>
		/// <param name="local">Cached mailbox corresponding to the selected server folder.</param>
		/// <param name="remote">Selected server mailbox supplying the live count and UIDVALIDITY.</param>
		/// <param name="cancellationToken">Cancellation token for membership reconciliation.</param>
		/// <returns>The cached envelope count for this mailbox generation.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal static async Task<int> CountCachedAsync (OfflineImapAccount cache, OfflineImapFolder local,
			IMailFolder remote, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (local.UidValidity != remote.UidValidity)
				return 0;

			int cached = cache.GetCachedEnvelopeCount (local.Key);

			if (cached <= remote.Count)
				return cached;

			await PruneMissingAsync (cache, local, remote, cancellationToken).ConfigureAwait (false);

			return local.UidValidity == remote.UidValidity ? cache.GetCachedEnvelopeCount (local.Key) : 0;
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
				PreviewOffset = 0;
				SeedOffset = -1;
				coverageToken = null;
				verified = checkpoint = 0;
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
		/// Downloads missing small originals for offline search from a completed UID inventory.
		/// </summary>
		/// <remarks>
		/// The caller owns the cache and dedicated connection and checks the mailbox window between
		/// batches. The account budget covers automatic copies across all folders, not reader downloads.
		/// </remarks>
		/// <returns>The number of new originals cached in this batch.</returns>
		internal Task<int> PrefetchOriginalsAsync (OfflineImapAccount cache, ImapClient client, Guid folderKey, MailboxPositions map,
			int offset, int count, long cacheMiB, CancellationToken cancellationToken)
		{
			const int maxMessageSize = 16 * 1024;
			long accountBudget = checked (cacheMiB * 1024 * 1024);
			var ids = ReadNewest (map, offset, count);

			return cache.PrefetchMessagesAsync (client, folderKey, ids, maxMessageSize, accountBudget, cancellationToken);
		}

		/// <summary>
		/// Reads a newest-first batch without disturbing the core summary cursor.
		/// </summary>
		/// <param name="map">The matching persisted window to consult if no inventory is held in memory.</param>
		/// <param name="offset">The number of positions to skip from the highest UID.</param>
		/// <param name="count">The number of positions to copy within this window.</param>
		/// <returns>The requested UIDs in descending order, qualified by the captured UIDVALIDITY.</returns>
		/// <exception cref="InvalidOperationException">
		/// The core summary pass has not processed every position.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The required saved UID inventory no longer matches this window.
		/// </exception>
		internal UniqueId[] ReadNewest (MailboxPositions map, int offset, int count)
		{
			if (Offset < window.Count)
				throw new InvalidOperationException ("The core summary pass is not complete.");

			if (arrivals != null)
				return arrivals.Read (offset, count, true);

			if (Snapshot != null)
				return Decode (Snapshot.AsSpan ((window.Count - offset - count) * sizeof (uint), count * sizeof (uint)), window.Generation, true);

			return map.ReadSnapshot (offset, count, true) ?? throw new InvalidDataException ("The saved UID inventory was replaced.");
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
		/// Restores only a verified prefix of this exact mailbox window, before the first page probe.
		/// </summary>
		/// <remarks>
		/// A live arrival window, a scan already in progress or a missing UIDNEXT or coverage token prevents resumption.
		/// </remarks>
		/// <param name="map">The checkpoint store for this mailbox generation, count and UIDNEXT.</param>
		/// <param name="token">The current envelope coverage token, or null when the cache cannot establish coverage.</param>
		internal void ResumeCoverage (MailboxPositions map, Guid? token)
		{
			if (Offset != 0 || arrivals != null || window.Next == null || token == null)
				return;

			coverageToken = token;
			Offset = verified = checkpoint = map.ReadSummaryProgress (Descending, token.Value);
		}

		/// <summary>
		/// Periodically saves complete pages in traversal order. A hole ends the provable prefix,
		/// even when the live download continues with subsequent pages.
		/// </summary>
		/// <remarks>
		/// Call before advancing the cursor. The checkpoint never includes a position beyond the first incomplete page.
		/// </remarks>
		/// <param name="map">The store in which to checkpoint coverage for the current window and direction.</param>
		/// <param name="count">The number of positions examined, including envelopes already cached.</param>
		/// <param name="complete">True if every position in this page has an envelope.</param>
		internal void VerifyPage (MailboxPositions map, int count, bool complete)
		{
			if (coverageToken is not { } token || Offset != verified)
				return;

			if (complete)
				verified += count;

			if (verified > checkpoint && (!complete || verified == window.Count || verified - checkpoint >= 4096)) {
				map.SaveSummaryProgress (Descending, token, verified);
				checkpoint = verified;
			}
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
