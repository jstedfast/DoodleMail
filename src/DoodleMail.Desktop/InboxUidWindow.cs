// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Immutable;
using MailKit;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Keeps the original ascending Inbox inventory and shares its unchanged prefix across live results.
	/// </summary>
	internal sealed class InboxUidWindow
	{
		readonly ImmutableList<UniqueId> tail;
		readonly UniqueId[] original;

		/// <summary>
		/// Takes ownership of a verified ascending inventory for the selected mailbox generation.
		/// </summary>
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
		internal int Count {
			get { return original.Length + tail.Count; }
		}

		/// <summary>
		/// Gets the highest UID, or zero for an empty mailbox.
		/// </summary>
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
		/// Checks the old boundary and fetches only appended UIDs. Returns null on expunge, generation
		/// change, incomplete response or any membership change during verification.
		/// </summary>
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
