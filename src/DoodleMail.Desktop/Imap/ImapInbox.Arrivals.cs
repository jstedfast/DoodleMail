// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;

namespace DoodleMail.Desktop {
	internal static partial class ImapInbox
	{
		static async Task<InboxUidWindow?> OriginalInboxAsync (MailboxPositions map, IMailFolder folder, uint validity, int count,
			uint next, CancellationToken cancellationToken)
		{
			if (folder.UidValidity != validity || validity == 0)
				return null;

			var saved = map.ReadSnapshot (0, count, false);
			if (saved != null || count == 0)
				return new InboxUidWindow (saved ?? []);

			// The first EXISTS can beat background discovery. Recover only the original UID
			// interval: if any old membership is missing, a later arrival cannot replace it.
			if (next <= 1)
				return null;

			var range = new UniqueIdRange (new UniqueId (1), new UniqueId (next - 1));
			cancellationToken.ThrowIfCancellationRequested ();
			var found = await ImapWatchRecovery.WithDeadlineAsync (deadlineCancellationToken => folder.SearchAsync (range, SearchQuery.All, deadlineCancellationToken), cancellationToken).ConfigureAwait (false);
			cancellationToken.ThrowIfCancellationRequested ();
			var ids = found.Where (id => id.IsValid && id.Id < next && (id.Validity == 0 || id.Validity == validity))
				.Select (id => new UniqueId (validity, id.Id)).Distinct ().OrderBy (id => id.Id).ToArray ();

			return ids.Length == count ? new InboxUidWindow (ids) : null;
		}

		static async Task<FolderResult?> AppendInboxAsync (MailAccount account, Func<CancellationToken, Task<ImapClient>> getClient,
			IMailFolder folder, Guid key, uint validity, uint firstNewUid, bool descending, InboxUidWindow prefix, CancellationToken cancellationToken)
		{
			var ids = await prefix.AppendAsync (folder, validity, firstNewUid, cancellationToken).ConfigureAwait (false);
			if (ids == null)
				return null;

			var current = ObserveSnapshot (await getClient (cancellationToken).ConfigureAwait (false), folder);
			var name = folder.FullName;

			return new FolderResult (ids.Count, (start, count, operationCancellationToken) => Task.Run (async () => {
				using var lease = Open (account, baseOnly: true, cancellationToken: operationCancellationToken);
				var page = lease.Account.CreateQuerySnapshot (key, validity, ids.Read (start, count, descending));
				var rows = await page.GetPageAsync (lease.Account, await getClient (operationCancellationToken), 0, count, operationCancellationToken);
				return (IReadOnlyDictionary<int, object>) rows.Rows.Where (r => r.Summary.Envelope != null)
					.ToDictionary (r => start + r.ResultIndex, r => (object) Row (account, r.Summary));
			}, operationCancellationToken), (start, count, operationCancellationToken) => Task.Run<IReadOnlyDictionary<int, object>> (() => {
				using var lease = Open (account, cancellationToken: operationCancellationToken);
				var page = lease.Account.CreateQuerySnapshot (key, validity, ids.Read (start, count, descending));
				return page.GetCachedPage (lease.Account, 0, count, operationCancellationToken).Rows.Where (r => r.Summary.Envelope != null)
					.ToDictionary (r => start + r.ResultIndex, r => (object) Row (account, r.Summary));
			}, operationCancellationToken), (_, start, count, _) => Task.FromResult (ids.Read (start, count, descending)),
				(start, count, operationCancellationToken) => Task.Run (() => ResolveSnapshotUids (account, name, key, validity,
					ids.Read (start, count, descending), current (), operationCancellationToken), operationCancellationToken)) {
				ArrivalIds = ids,
				AppendAsync = ids.Last == uint.MaxValue ? null : (remote, operationCancellationToken) => AppendInboxAsync (account, getClient, remote, key,
					validity, ids.Last + 1, descending, ids, operationCancellationToken)
			};
		}
	}
}
