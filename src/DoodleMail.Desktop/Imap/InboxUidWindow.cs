// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Immutable;
using MailKit;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Keeps the original ascending Inbox inventory and shares its unchanged prefix across live results.
	/// </summary>
	/// <remarks>
	/// Each window represents a single mailbox generation. A verified append produces a new window
	/// with an immutable tail, leaving existing display positions in the earlier window intact.
	/// </remarks>
	internal sealed class InboxUidWindow
	{
		readonly ImmutableList<UniqueId> tail;
		readonly UniqueId[] original;

		/// <summary>
		/// Takes ownership of a verified ascending inventory for the selected mailbox generation.
		/// </summary>
		/// <remarks>
		/// The array is retained without copying. Do not modify its elements after handing it to this window.
		/// </remarks>
		/// <param name="original">The selected Inbox's UIDs in ascending server position order.</param>
		internal InboxUidWindow (UniqueId[] original) : this (original, ImmutableList<UniqueId>.Empty)
		{
		}

		InboxUidWindow (UniqueId[] original, ImmutableList<UniqueId> tail)
		{
			this.original = original;
			this.tail = tail;
		}

		/// <summary>
		/// Gets the number of stable positions in this result.
		/// </summary>
		/// <value>The combined length of the original inventory and all verified appends.</value>
		internal int Count {
			get { return original.Length + tail.Count; }
		}

		/// <summary>
		/// Gets the highest UID, or zero for an empty mailbox.
		/// </summary>
		/// <value>The numeric UID at the last ascending position, or zero if no positions exist.</value>
		internal uint Last {
			get { return tail.Count != 0 ? tail[^1].Id : original.Length != 0 ? original[^1].Id : 0; }
		}

		/// <summary>
		/// Checks that the verified arrival window still owns the same positions after loading its summaries.
		/// </summary>
		/// <remarks>
		/// Reselecting the Inbox can repeat EXISTS without changing membership. If observation was
		/// interrupted, the same last UID at the same position proves the prefix survived the reselect.
		/// </remarks>
		/// <param name="folder">The selected Inbox on the caller's connection.</param>
		/// <param name="validity">The UIDVALIDITY of this window.</param>
		/// <param name="revision">The folder revision captured before loading summaries.</param>
		/// <param name="cancellationToken">Cancels verification of the last position when a fetch is necessary.</param>
		/// <returns>True if the open mailbox still matches the window and its positions can be confirmed.</returns>
		/// <exception cref="OperationCanceledException">
		/// The boundary check was canceled.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// The boundary fetch exceeded the background command deadline.
		/// </exception>
		internal async Task<bool> IsCurrentAsync (IMailFolder folder, uint validity, long revision, CancellationToken cancellationToken)
		{
			var epoch = MailboxPositions.Epoch.Observe (folder);

			if (!folder.IsOpen || folder.UidValidity != validity || folder.Count != Count)
				return false;

			if (epoch.Revision == revision)
				return true;

			long checking = epoch.Revision;
			int lastIndex = Count - 1;
			var boundary = await ImapWatchRecovery.WithDeadlineAsync (deadlineCancellationToken => folder.FetchAsync (lastIndex, lastIndex,
				MessageSummaryItems.UniqueId, deadlineCancellationToken), cancellationToken).ConfigureAwait (false);

			cancellationToken.ThrowIfCancellationRequested ();

			return epoch.Revision == checking && folder.IsOpen && folder.Count == Count && folder.UidValidity == validity &&
				boundary.Any (row => row.Index == lastIndex && row.UniqueId.Id == Last);
		}

		/// <summary>
		/// Checks the old boundary and fetches the appended UIDs.
		/// </summary>
		/// <remarks>
		/// The old highest UID must remain at its original index. A failed or canceled verification
		/// leaves this window unchanged; the caller retains ownership of the selected connection.
		/// </remarks>
		/// <param name="folder">The selected Inbox reporting the larger count.</param>
		/// <param name="validity">The nonzero UIDVALIDITY of the original inventory.</param>
		/// <param name="firstNewUid">The lowest numeric UID permitted for an arrival.</param>
		/// <param name="cancellationToken">Cancels verification between or during batched UID reads.</param>
		/// <returns>A new window, or null if an append-only change cannot be established for the same generation.</returns>
		/// <exception cref="OperationCanceledException">
		/// Verification was canceled.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// A UID fetch exceeded the background command deadline.
		/// </exception>
		internal async Task<InboxUidWindow?> AppendAsync (IMailFolder folder, uint validity, uint firstNewUid, CancellationToken cancellationToken)
		{
			int total = folder.Count;
			var epoch = MailboxPositions.Epoch.Observe (folder);
			long revision = epoch.Revision;
			var builder = tail.ToBuilder ();
			uint last = Last;

			if (!folder.IsOpen || folder.UidValidity != validity || validity == 0 || total <= Count || last >= firstNewUid)
				return null;

			// With strictly increasing UIDs, the old last UID still at the old last index
			// proves that none of the preceding memberships disappeared.
			for (int start = Math.Max (0, Count - 1); start < total;) {
				int length = Math.Min (OfflineImapAccount.SummaryFetchBatchSize, total - start);

				cancellationToken.ThrowIfCancellationRequested ();

				var fetched = await ImapWatchRecovery.WithDeadlineAsync (deadlineCancellationToken => folder.FetchAsync (start, start + length - 1,
					MessageSummaryItems.UniqueId, deadlineCancellationToken), cancellationToken).ConfigureAwait (false);

				cancellationToken.ThrowIfCancellationRequested ();

				var ordered = fetched.Where (s => s.Index >= start && s.Index < start + length).OrderBy (s => s.Index).ToArray ();

				if (ordered.Length != length || folder.UidValidity != validity || folder.Count != total || epoch.Revision != revision)
					return null;

				for (int i = 0; i < length; i++) {
					var uid = ordered[i].UniqueId;

					if (ordered[i].Index != start + i || !uid.IsValid || (uid.Validity != 0 && uid.Validity != validity))
						return null;

					if (start + i < Count) {
						if (uid.Id != last)
							return null;
					} else {
						if (uid.Id <= last || uid.Id < firstNewUid)
							return null;

						builder.Add (new UniqueId (validity, uid.Id));
						last = uid.Id;
					}
				}

				start += length;
			}

			return new InboxUidWindow (original, builder.ToImmutable ());
		}

		/// <summary>
		/// Resolves a display range to its original UIDs without loading summaries or touching the network.
		/// </summary>
		/// <param name="start">The zero-based first position in display order.</param>
		/// <param name="count">The number of positions to copy within this window.</param>
		/// <param name="descending">True to display the highest UID first.</param>
		/// <returns>A new array of UIDs in display order, including any requested positions from the appended tail.</returns>
		internal UniqueId[] Read (int start, int count, bool descending)
		{
			int first = descending ? Count - start - count : start;
			int fromOriginal = Math.Clamp (original.Length - first, 0, count);
			var page = new UniqueId[count];

			if (fromOriginal > 0)
				Array.Copy (original, first, page, 0, fromOriginal);

			if (fromOriginal < count)
				tail.CopyTo (Math.Max (0, first - original.Length), page, fromOriginal, count - fromOriginal);

			if (descending)
				Array.Reverse (page);

			return page;
		}
	}
}
