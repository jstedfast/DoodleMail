// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Keeps the latest read-state preview separate from the last journaled state of each membership.
	/// </summary>
	internal sealed class PendingReadMarks
	{
		readonly Dictionary<Guid, (CancellationToken Owner, bool Preview, bool Saved)> entries =
			new Dictionary<Guid, (CancellationToken, bool, bool)> ();

		/// <summary>
		/// Replaces the preview without treating a superseded preview as saved.
		/// </summary>
		/// <param name="key">Offline folder membership key, not the MIME Message-Id.</param>
		/// <param name="cancellationToken">Token identifying the edit that may clear this preview.</param>
		/// <param name="unread">Unread state to display immediately.</param>
		/// <param name="previous">State to restore if no earlier preview already tracks a saved state.</param>
		internal void Preview (Guid key, CancellationToken cancellationToken, bool unread, bool previous)
		{
			entries[key] = (cancellationToken, unread, entries.TryGetValue (key, out var pending) ? pending.Saved : previous);
		}

		/// <summary>
		/// Records a cache update and returns the state to display while newer edits are pending.
		/// </summary>
		/// <param name="key">Offline membership whose cache state changed.</param>
		/// <param name="saved">Unread state observed in the local cache, not necessarily confirmed by IMAP.</param>
		/// <returns>The latest pending preview, or <paramref name="saved"/> when there is none.</returns>
		internal bool Observe (Guid key, bool saved)
		{
			if (!entries.TryGetValue (key, out var pending))
				return saved;

			entries[key] = (pending.Owner, pending.Preview, saved);
			return pending.Preview;
		}

		/// <summary>
		/// Reveals the last saved state when the latest owner finishes; older owners leave its preview alone.
		/// </summary>
		/// <param name="key">Offline membership whose edit finished.</param>
		/// <param name="cancellationToken">Token supplied when the edit was previewed.</param>
		/// <returns>The saved unread state, or null if this edit no longer owns a preview.</returns>
		internal bool? Complete (Guid key, CancellationToken cancellationToken)
		{
			if (!entries.TryGetValue (key, out var pending) || pending.Owner != cancellationToken)
				return null;

			entries.Remove (key);
			return pending.Saved;
		}
	}

	/// <summary>
	/// Collects flag refresh targets from one selected mailbox's IDLE response.
	/// </summary>
	internal sealed class ImapFlagChanges
	{
		internal readonly Dictionary<UniqueId, MessageFlags> UpdatedFlags = new Dictionary<UniqueId, MessageFlags> ();
		internal readonly HashSet<UniqueId> Uids = new HashSet<UniqueId> ();
		internal readonly HashSet<int> Indexes = new HashSet<int> ();

		/// <summary>
		/// Indicates that a refreshed deletion flag can change membership of an UNDELETED search.
		/// </summary>
		internal bool DeletionChanged { get; private set; }

		/// <summary>
		/// Gets the flag changes that can add or remove members of a filtered list.
		/// </summary>
		/// <value>The relevant flag bits accumulated during refresh, or none if membership is unchanged.</value>
		internal MessageFlags ChangedFilterFlags { get; private set; }

		/// <summary>
		/// Indicates that the server's unread count should be refreshed once for the batch.
		/// </summary>
		internal bool RefreshCount { get; private set; }

		/// <summary>
		/// Indicates that handling flags alone cannot account for the reported changes.
		/// </summary>
		internal bool RefreshList { get; private set; }

		/// <summary>
		/// Coalesces repeated notifications without treating an index as a persistent identity.
		/// </summary>
		internal ImapFlagChanges (IEnumerable<ImapIdleEvent> events, IMailFolder folder, uint validity, bool stablePositions)
		{
			foreach (var change in events.Where (e => e.Folder == folder)) {
				switch (change) {
				case MessageChangedIdleEvent { Message: var message } when message.Flags.HasValue:
					RefreshCount = true;

					if (message.UniqueId.IsValid && validity != 0 && (message.UniqueId.Validity == 0 || message.UniqueId.Validity == validity))
						Uids.Add (new UniqueId (validity, message.UniqueId.Id));
					else if (!message.UniqueId.IsValid && stablePositions && validity != 0 && message.Index >= 0 && message.Index < folder.Count)
						Indexes.Add (message.Index);
					else
						RefreshList = true;

					if ((message.Fields & ~(MessageSummaryItems.Flags | MessageSummaryItems.UniqueId | MessageSummaryItems.ModSeq)) != 0)
						RefreshList = true;
					break;
				case FolderStatusChangedIdleEvent status when (status.Item & ~(StatusItems.Unread | StatusItems.HighestModSeq)) == 0:
					RefreshCount |= (status.Item & StatusItems.Unread) != 0;
					break;
				default:
					RefreshList = true;
					break;
				}
			}
		}

		/// <summary>
		/// Refreshes notified UIDs in the captured mailbox generation and reads back their journal-projected unread state.
		/// </summary>
		internal async Task<Dictionary<UniqueId, bool>> RefreshAsync (OfflineImapAccount cache, OfflineImapFolder? local,
			ImapClient client, IMailFolder folder, uint validity, CancellationToken cancellationToken)
		{
			var states = new Dictionary<UniqueId, bool> ();

			if (validity == 0 || local?.UidValidity != validity || folder.UidValidity != validity)
				return states;

			foreach (var indexes in Indexes.Chunk (OfflineImapAccount.SummaryFetchBatchSize)) {
				// Ask for current identities; never apply an old FLAGS value to a guessed UID.
				var resolved = await folder.FetchAsync (indexes, MessageSummaryItems.UniqueId, cancellationToken).ConfigureAwait (false);

				foreach (var message in resolved) {
					if (message.UniqueId.IsValid && indexes.Contains (message.Index))
						Uids.Add (new UniqueId (validity, message.UniqueId.Id));
				}
			}

			foreach (var batch in Uids.Chunk (OfflineImapAccount.SummaryFetchBatchSize)) {
				var snapshot = cache.CreateQuerySnapshot (local.Key, validity, batch);
				var before = snapshot.GetCachedPage (cache, 0, batch.Length, cancellationToken).Rows.ToDictionary (row => row.Summary.UniqueId,
					row => row.Summary.Flags);

				await cache.RefreshUidPageAsync (client, local.Key, batch, cancellationToken).ConfigureAwait (false);

				foreach (var hit in snapshot.GetCachedPage (cache, 0, batch.Length, cancellationToken).Rows) {
					if (hit.Summary.Flags is MessageFlags current) {
						UpdatedFlags[hit.Summary.UniqueId] = current;

						var changed = before.GetValueOrDefault (hit.Summary.UniqueId) is MessageFlags old ? old ^ current :
							MessageFlags.Seen | MessageFlags.Flagged | MessageFlags.Deleted;

						DeletionChanged |= (changed & MessageFlags.Deleted) != 0;
						ChangedFilterFlags |= changed & (MessageFlags.Seen | MessageFlags.Flagged);
					}

					if (hit.Summary.IsSeen is bool seen)
						states[hit.Summary.UniqueId] = !seen;
				}
			}

			return states;
		}
	}
}
