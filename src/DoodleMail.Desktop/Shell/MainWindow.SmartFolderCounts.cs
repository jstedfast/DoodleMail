// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		Task smartCountWork = Task.CompletedTask;
		CancellationTokenSource? smartCountStop;

		void ScheduleSmartFolderCounts ()
		{
			smartCountStop?.Cancel ();

			if (FolderTree.SmartFolders.Count == 0 || !statusTimer.IsEnabled || deliveryStop.IsCancellationRequested)
				return;

			smartCountStop = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			smartCountWork = RefreshSmartFolderCountsAsync (smartCountWork, smartCountStop);
		}

		async Task RefreshSmartFolderCountsAsync (Task previous, CancellationTokenSource request)
		{
			var token = request.Token;

			try {
				// Coalesce batches of flag changes and let a canceled cache scan release its lease.
				await previous;
				await Task.Delay (750, token);

				foreach (var saved in FolderTree.SmartFolders.ToArray ()) {
					token.ThrowIfCancellationRequested ();

					try {
						var (unread, complete) = await CountSmartFolderAsync (saved, token);

						token.ThrowIfCancellationRequested ();
						FolderTree.SetSmartFolderUnread (saved, unread, complete);
					} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException) {
						token.ThrowIfCancellationRequested ();
						Trace.TraceWarning ("Smart folder count unavailable ({0}).", ex.GetType ().Name);
						FolderTree.SetSmartFolderUnread (saved, 0, false);
					}
				}
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
			} finally {
				if (smartCountStop == request)
					smartCountStop = null;

				request.Dispose ();
			}
		}

		async Task<(int Unread, bool Complete)> CountSmartFolderAsync (SavedSearch saved, CancellationToken cancellationToken)
		{
			var target = FolderTree.SearchTarget (saved, location);

			if (target == null)
				return (0, false);

			var filter = saved.Filter == FolderFilter.Flagged ? FolderFilter.Flagged : FolderFilter.Unread;
			var search = WithSearchIdentities (ParseListQuery (target, saved.Area, saved.Text, MailSortField.Index, false, filter, saved.Syntax, remote: true));

			// Counting candidates would include messages that do not survive local ranking.
			if (search.Natural != null)
				return (0, false);

			var folders = FolderTree.SearchFolders (target, saved.Area, search).ToArray ();
			bool complete = saved.Area.Scope != SearchScope.AllAccounts || !FolderTree.UnlistedAccounts (notificationAccounts, search).Any ();
			int unread = 0;

			bool combined = saved.Area.Scope != SearchScope.CurrentFolder;

			foreach (var owner in replicas.Values) {
				var scope = folders.Where (folder => folder.Target.Account == owner.Account).ToArray ();
				bool needsListing = ReplicaSearch.NeedsListing (owner.Account, owner.PublishedFolders, target, saved.Area, search);

				complete &= !needsListing;

				if (scope.Length > 0) {
					var hide = hideDeleted;

					folders = folders.Where (folder => folder.Target.Account != owner.Account).ToArray ();

					if (!(needsListing && scope[0].Query.SearchesThreads) && scope.All (folder => folder.Query.CanSearchReplica)) {
						var replica = await Task.Run (() => new ReplicaSearch (owner, scope, hide, cancellationToken), cancellationToken);

						complete &= replica.Complete;
						unread += filter == FolderFilter.Unread ? replica.Snapshot.Count :
							await Task.Run (() => replica.ReadHits (cancellationToken).Count (hit => hit.Unread), cancellationToken);
					} else {
						complete = false;
					}
				}
			}

			foreach (var group in folders.Where (folder => combined && folder.Query.SearchesThreads).GroupBy (folder => folder.Target.Account?.Id)) {
				var (matches, confirmed) = await SearchAccountConversationsAsync (group.ToArray (), null, null, cancellationToken);

				complete &= confirmed;
				unread += matches.Count (hit => hit.Unread);
			}

			foreach (var (folder, _, query) in folders.Where (folder => !combined || !folder.Query.SearchesThreads)) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!query.CanSearchCache) {
					complete = false;
					continue;
				}

				var source = await Task.Run (() => GetFolderSource (folder), cancellationToken);

				if (source is ImapFolderSource remote) {
					complete &= await remote.SearchCachedAsync (query, (_, rows) => unread += rows.Count (row => row.Unread), cancellationToken);
					continue;
				}

				var result = await source.QueryCachedAsync (query, cancellationToken);

				if (filter == FolderFilter.Unread) {
					unread += result.Count;
					continue;
				}

				// The Flagged membership filter is already in use. Only count unread members of that result.
				for (int start = 0; start < result.Count; start += PageSize) {
					int length = Math.Min (PageSize, result.Count - start);
					var rows = await result.ReadRangeAsync (start, length, cancellationToken);

					complete &= rows.Count == length;
					unread += rows.Values.OfType<IFolderEntry> ().Count (row => row.Unread);
				}
			}

			return (unread, complete);
		}
	}
}
