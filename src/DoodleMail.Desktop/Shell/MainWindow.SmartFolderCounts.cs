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

		async Task<(int Unread, bool Complete)> CountSmartFolderAsync (SavedSearch saved, CancellationToken token)
		{
			var target = FolderTree.SearchTarget (saved, location);

			if (target == null)
				return (0, false);

			var filter = saved.Filter == FolderFilter.Flagged ? FolderFilter.Flagged : FolderFilter.Unread;
			var search = WithSearchIdentities (FolderQuery.Parse (saved.Text, MailSortField.Index, false, filter, saved.Syntax, remote: true, searches: savedSearches));
			var folders = FolderTree.SearchFolders (target, saved.Area, search).ToArray ();
			bool complete = saved.Area.Scope != SearchScope.AllAccounts || !FolderTree.UnlistedAccounts (notificationAccounts, search).Any ();
			int unread = 0;

			bool combined = saved.Area.Scope != SearchScope.CurrentFolder;

			foreach (var group in folders.Where (folder => combined && folder.Query.SearchesThreads).GroupBy (folder => folder.Target.Account?.Id)) {
				var (matches, confirmed) = await SearchAccountConversationsAsync (group.ToArray (), null, null, token);

				complete &= confirmed;
				unread += matches.Count (hit => hit.Unread);
			}

			foreach (var (folder, _, query) in folders.Where (folder => !combined || !folder.Query.SearchesThreads)) {
				token.ThrowIfCancellationRequested ();

				if (!query.CanSearchCache) {
					complete = false;
					continue;
				}

				var source = await Task.Run (() => GetFolderSource (folder), token);

				if (source is ImapFolderSource remote) {
					complete &= await remote.SearchCachedAsync (query, (_, rows) => unread += rows.Count (row => row.Unread), token);
					continue;
				}

				var result = await source.QueryCachedAsync (query, token);

				if (filter == FolderFilter.Unread) {
					unread += result.Count;
					continue;
				}

				// The Flagged membership filter is already in use. Only count unread members of that result.
				for (int start = 0; start < result.Count; start += PageSize) {
					int length = Math.Min (PageSize, result.Count - start);
					var rows = await result.ReadRangeAsync (start, length, token);

					complete &= rows.Count == length;
					unread += rows.Values.OfType<IFolderEntry> ().Count (row => row.Unread);
				}
			}

			return (unread, complete);
		}
	}
}
