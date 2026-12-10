// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly DispatcherTimer statusTimer = new DispatcherTimer () { Interval = TimeSpan.FromMinutes (5) };
		CancellationTokenSource? statusPoll;

		void PollVisibleFolders (object? sender, EventArgs e)
		{
			PollFolderCounts (null);
		}

		void PollFolderCounts (Location? changedFolder)
		{
			if (!IsVisible || !IsEnabled || (statusPoll != null && changedFolder == null))
				return;

			IEnumerable<Location> targets = changedFolder == null ? FolderTree.VisibleFolders : [changedFolder];
			var groups = targets.GroupBy (l => l.Account!)
				.Select (group => (Account: group.Key, Names: group.Select (l => l.Folder).ToArray ())).ToArray ();

			if (groups.Length == 0)
				return;

			var request = new CancellationTokenSource ();

			QueueFolderWork (async previous => {
				try {
					await previous;

					foreach (var (account, names) in groups) {
						if (request.IsCancellationRequested)
							break;

						try {
							await Task.Run (() => AccountSignIn.ConnectAsync (book, account, null, true, null, null, request.Token,
								interactive: false, statusFolders: names), request.Token);

							var counts = book.FolderUnreadCounts (account.Id);

							foreach (string name in names) {
								if (counts.TryGetValue (name, out int count)) {
									var target = new Location (Destination.Account, account, name);

									ShowFolderUnread (target, count);
								}
							}
						} catch (OperationCanceledException) when (request.IsCancellationRequested) {
							break;
						} catch (Exception ex) when (IsConnectionError (ex)) {
							Status.Text = $"Cannot refresh unread counts for {account.Login}: {ex.Message}";
						}
					}
				} finally {
					if (statusPoll == request)
						statusPoll = null;

					request.Dispose ();
				}
			});

			statusPoll = request;
		}

		Task folderWork = Task.CompletedTask;
		CancellationTokenSource? watching;

		void ShowCoverage (FolderSearch state, int cached, int total)
		{
			if (state != search || !Equals (location, state.Target))
				return;

			SetFolderTotals (state.Target, total: total);
			CoveragePanel.Visibility = Visibility.Visible;

			bool complete = cached == total;
			double percent = total > 0 ? 100d * cached / total : 0;

			CoverageBar.Value = Math.Min (100, percent);
			CoverageLabel.Text = complete ? "All message summaries cached" :
				cached > total ? "Cached summaries out of date" : "Synchronizing folder...";
			CoverageBar.Visibility = cached < total ? Visibility.Visible : Visibility.Collapsed;
			CoveragePercent.Visibility = !complete && cached < total ? Visibility.Visible : Visibility.Collapsed;
			CoveragePercent.Text = $"{percent:F2}%";
			CoveragePanel.ToolTip = $"{cached:N0} message {(cached == 1 ? "summary" : "summaries")} cached; {total:N0} {(total == 1 ? "message" : "messages")} on server";
		}

		async Task UpdateCoverageAsync (FolderSearch state, ImapClient client, IMailFolder folder,
			int? cached, CancellationToken stop)
		{
			stop.ThrowIfCancellationRequested ();

			if (!cached.HasValue || cached.Value > folder.Count)
				cached = await Task.Run (() => ImapInbox.CachedEnvelopeCountAsync (state.Target.Account!, client, folder, stop), stop);

			stop.ThrowIfCancellationRequested ();

			ShowCoverage (state, cached.Value, folder.Count);
		}

		/// <summary>
		/// Interrupts background monitoring and queues work on the shared folder connection.
		/// </summary>
		/// <param name="work">Receives the previous queue task. Await it before issuing IMAP commands;
		/// cache-only work need not wait. Do not release the queue slot while a command is still running.</param>
		void QueueFolderWork (Func<Task, Task> work)
		{
			statusPoll?.Cancel ();
			watching?.Cancel ();

			var next = watching = new CancellationTokenSource ();

			folderWork = WorkThenWatchAsync (folderWork, work, location, next);
		}

		async Task WorkThenWatchAsync (Task previous, Func<Task, Task> work, Location target, CancellationTokenSource watch)
		{
			var stop = watch.Token;

			try {
				// Publish the queue tail before WPF selection events can enqueue more work.
				await Task.Yield ();
				await work (previous);

				if (stop.IsCancellationRequested || search is not { } state || !IsVisible || target.Account == null || !IsRemote ||
					!Equals (location, target))
					return;

				if (state.Server == null && !acknowledgedFolders.Any (entry => entry.Account!.Id == target.Account.Id) &&
					!await Task.Run (() => ImapInbox.HasPendingChanges (target.Account), stop))
					return;

				await ImapWatchRecovery.RunAsync (() => WatchFolderAsync (state, target, stop), (ex, delay) => {
					connection.Dispose ();

					if (!stop.IsCancellationRequested)
						Status.Text = $"Lost connection to {target.Folder}. Retrying in {delay.TotalSeconds:0}s: {ex.Message}";
				}, stop);
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			} catch (Exception ex) when (IsConnectionError (ex)) {
				if (!stop.IsCancellationRequested)
					Status.Text = $"Stopped watching {target.Folder}: {ex.Message}";
			} finally {
				if (watching == watch)
					watching = null;

				watch.Dispose ();
			}
		}

		async Task<bool> ShowInboxArrivalsAsync (FolderSearch state, IMailFolder folder, CancellationToken stop)
		{
			var previous = state.Server;

			if (previous?.AppendAsync is not { } append || folder.Count <= previous.Count ||
				Messages.ItemsSource is not VirtualMessageList list || Messages.SelectableResult != previous)
				return false;

			var result = await Task.Run (() => append (folder, stop), stop);

			stop.ThrowIfCancellationRequested ();

			if (result?.ArrivalIds == null || state != search || state.Server != previous || Messages.ItemsSource != list)
				return false;

			// Keep the old list visible until the newest page of arrivals has real rows.
			int count = Math.Min (PageSize, result.Count - previous.Count);
			int start = state.Query.Descending ? 0 : result.Count - count;
			var epoch = MailboxPositions.Epoch.Observe (folder);
			long revision = epoch.Revision;
			uint validity = folder.UidValidity;

			var arrivals = await ImapWatchRecovery.WithDeadlineAsync (token => result.ReadRangeAsync (start, count, token), stop);

			stop.ThrowIfCancellationRequested ();

			if (!await result.ArrivalIds.IsCurrentAsync (folder, validity, revision, stop))
				return false;

			stop.ThrowIfCancellationRequested ();

			if (state != search || state.Server != previous || Messages.ItemsSource != list)
				return false;

			state.Backfill.Append (folder, previous.Count, result.ArrivalIds);
			state.Server = result;

			Messages.ShowAppendedResult (result, state.Query.Descending, arrivals, seed => ShowVirtualResults (state, seed));
			UpdateMarkMenu ();

			Status.Text = FolderListStatus (state);

			return true;
		}

		/// <summary>
		/// Reconciles the cache when the selected mailbox has seen removals not covered by the displayed query.
		/// </summary>
		/// <returns>True if the old snapshot must no longer be watched; false if its removal revision still matches.</returns>
		async Task<bool> RefreshAfterRemovalAsync (FolderSearch state, ImapClient client, IMailFolder folder, CancellationToken stop)
		{
			var epoch = MailboxPositions.Epoch.Observe (folder);

			if (state.Removals == (epoch, epoch.RemovalRevision))
				return false;

			if (IsDraftFolder (state.Target)) {
				stop.ThrowIfCancellationRequested ();
				StartSortedList (state.Text, retainDraftRows: true);
				return true;
			}

			await Task.Run (() => ImapInbox.RefreshFolderCacheAsync (state.Target.Account!, client, folder.FullName, stop), stop);

			stop.ThrowIfCancellationRequested ();

			acknowledgedFolders.Add (state.Target);

			RefreshChangedFolder (state.Target, state);

			return true;
		}

		async Task WatchFolderAsync (FolderSearch state, Location target, CancellationToken stop)
		{
			// A viewport cache miss queues foreground IMAP work and cancels this wait,
			// so the page never has to wait for the watcher that is waiting for it.
			if (Messages.ItemsSource is VirtualMessageList list)
				await list.ViewportWork.WaitAsync (stop);

			stop.ThrowIfCancellationRequested ();

			var client = connection.For (target.Account!.Id);

			if (client == null) {
				Status.Text = $"Reconnecting to {target.Folder}...";
				client = await Task.Run (() => SearchClientAsync (target, stop), stop);

				stop.ThrowIfCancellationRequested ();

				Status.Text = $"Reconnected to {target.Folder}.";
			}

			if (await ReplayMarksAsync (target, client, stop) is { } journalStatus)
				Status.Text = journalStatus;

			if (!client.IsConnected)
				throw new ServiceNotConnectedException ("Disconnected while synchronizing flag changes.");

			if (state.Server == null)
				return;

			var folder = await client.GetFolderAsync (target.Folder, stop);

			if (!folder.IsOpen && !stop.IsCancellationRequested)
				await folder.OpenAsync (FolderAccess.ReadOnly, stop);

			stop.ThrowIfCancellationRequested ();

			// Foreground work may have consumed EXISTS while IDLE was suspended.
			if (await RefreshAfterRemovalAsync (state, client, folder, stop))
				return;

			int checkedCount = folder.Count;

			if (Messages.IsVirtual && state.Server.AppendAsync != null && folder.Count > state.Server.Count &&
				!await ShowInboxArrivalsAsync (state, folder, stop))
				Status.Text = $"{target.Folder} has changed. Refresh the folder to update this snapshot.";

			stop.ThrowIfCancellationRequested ();

			// The foreground queue has already published its first page. Discover stable selection
			// identities now, independently of IDLE support or the slower envelope backfill.
			if (!state.Query.IsFiltered && state.Query.Field == MailSortField.Index) {
				while (folder.Count == checkedCount && state.Backfill.NeedsPage (folder) && state.Backfill.SeedOffset < folder.Count) {
					stop.ThrowIfCancellationRequested ();
					await Task.Run (() => ImapInbox.BackfillPageAsync (target.Account, client, folder, state.Backfill, stop, identitiesOnly: true), stop);
				}
			}

			await UpdateCoverageAsync (state, client, folder, null, stop);

			var session = client.CreateIdleSession ();
			var epoch = MailboxPositions.Epoch.Observe (folder);
			bool allowBackfill = !state.Query.IsFiltered;

			while (!stop.IsCancellationRequested) {
				if (await RefreshAfterRemovalAsync (state, client, folder, stop))
					return;

				if (folder.Count != checkedCount) {
					checkedCount = folder.Count;

					if (Messages.IsVirtual && state.Server?.AppendAsync != null && checkedCount > state.Server.Count &&
						!await ShowInboxArrivalsAsync (state, folder, stop))
						Status.Text = $"{target.Folder} has changed. Refresh the folder to update this snapshot.";

					stop.ThrowIfCancellationRequested ();
				}

				using var idle = CancellationTokenSource.CreateLinkedTokenSource (stop);
				uint validity = folder.UidValidity;
				long revision = epoch.Revision;
				ImapIdleChanges changes;

				if (allowBackfill && state.Backfill.NeedsPage (folder))
					idle.CancelAfter (TimeSpan.FromSeconds (2));

				try {
					changes = await ImapWatchRecovery.WaitForChangesAsync (client, session, idle.Token, stop);
				} catch (OperationCanceledException) when (!stop.IsCancellationRequested && idle.IsCancellationRequested) {
					try {
						// Pay the idle grace period once per burst, not once per page.
						// Check for foreground work between FETCHes and revisit IDLE periodically.
						for (int batch = 0; batch < 8 && !stop.IsCancellationRequested && folder.Count == checkedCount &&
							state.Backfill.NeedsPage (folder); batch++) {

							int cached = await Task.Run (() => ImapInbox.BackfillPageAsync (target.Account, client, folder, state.Backfill, stop), stop);

							if (!stop.IsCancellationRequested)
								await UpdateCoverageAsync (state, client, folder, cached, stop);
						}
					} catch (Exception ex) when (!stop.IsCancellationRequested && client.IsConnected &&
						!ImapWatchRecovery.IsTransportFailure (ex) && IsConnectionError (ex)) {
						allowBackfill = false;
						Status.Text = $"Paused background summary caching: {ex.Message}";
					}

					continue;
				}

				if (!changes.Events.Any (change => change.Folder == folder))
					continue;

				var flags = new ImapFlagChanges (changes.Events, folder, validity, epoch.Revision == revision);

				if (flags.RefreshCount) {
					acknowledgedFolders.Add (target);

					if (folder.UidValidity == validity && (flags.Uids.Count != 0 || flags.Indexes.Count != 0)) {
						var unread = await Task.Run (() => ImapInbox.RefreshSeenAsync (target.Account, client, folder, flags, validity, stop), stop);

						if (search == state && location == target && folder.UidValidity == validity) {
							foreach (var row in Messages.CaptureLoadedInboxRows ()) {
								if (row.Uid.Validity == validity && unread.TryGetValue (row.Uid, out bool value))
									ShowJournalUnread (row, value);

								if (row.Uid.Validity == validity && flags.UpdatedFlags.TryGetValue (row.Uid, out var current)) {
									row.Deleted = (current & MessageFlags.Deleted) != 0;
									row.Flagged = (current & MessageFlags.Flagged) != 0;
									row.Answered = (current & MessageFlags.Answered) != 0;
								}
							}

							UpdateMarkMenu ();
						}
					}

					await RefreshMarkedCountsAsync (target, client, stop);
				}

				if (await RefreshAfterRemovalAsync (state, client, folder, stop))
					return;

				var filterFlag = state.Query.Filter == FolderFilter.Unread ? MessageFlags.Seen : MessageFlags.Flagged;

				if ((HideDeleted.IsChecked && (flags.DeletionChanged || flags.RefreshList)) ||
					(state.Query.Filter != FolderFilter.All && (flags.RefreshList || (flags.ChangedFilterFlags & filterFlag) != 0))) {
					stop.ThrowIfCancellationRequested ();
					StartSortedList (state.Text, retainDraftRows: IsDraftFolder (target));
					return;
				}

				if (!flags.RefreshList)
					continue;

				if (changes.Events.OfType<CountChangedIdleEvent> ().Any (change => change.Folder == folder))
					await UpdateCoverageAsync (state, client, folder, null, stop);

				if (Messages.IsVirtual || state.Query.IsFiltered) {
					checkedCount = folder.Count;

					if (state.Server?.AppendAsync != null && changes.Events.Any (e => e.Folder == folder && e is CountChangedIdleEvent change && change.Count > change.PreviousCount)) {
						// An arrival doesn't account for an expunge or an unresolved flag update.
						var other = changes.Events.Where (e => e is not CountChangedIdleEvent &&
							e is not FolderStatusChangedIdleEvent { Item: StatusItems.Recent or StatusItems.UidNext or StatusItems.Size });

						if (!new ImapFlagChanges (other, folder, validity, epoch.Revision == revision).RefreshList &&
							await ShowInboxArrivalsAsync (state, folder, stop))
							continue;
					}

					Status.Text = $"{target.Folder} has changed. Refresh the folder to update this snapshot.";
					continue;
				}

				if (Messages.ItemsSource is not ObservableCollection<InboxRow> rows)
					continue;

				long arrivals = changes.Events.OfType<CountChangedIdleEvent> ().Where (e => e.Folder == folder)
					.Sum (e => (long) Math.Max (0, e.Count - e.PreviousCount));

				var snapshot = state.Server!;

				if (folder.Count != snapshot.Count || arrivals != 0)
					snapshot = await ImapWatchRecovery.WithDeadlineAsync (token => ((ImapFolderSource) state.Folder).QueryServerAsync (state.Query, token), stop);

				int count = (int) Math.Min (snapshot.Count, Math.Max (PageSize, rows.Count + arrivals));
				var page = new List<InboxRow> (count);

				for (int offset = 0; offset < count && !stop.IsCancellationRequested; offset += PageSize) {
					var range = await ImapWatchRecovery.WithDeadlineAsync (token => snapshot.ReadRangeAsync (offset, Math.Min (PageSize, count - offset), token), stop);
					page.AddRange (range.OrderBy (p => p.Key).Select (p => (InboxRow) p.Value));
				}

				if (!stop.IsCancellationRequested && Equals (location, target) && ReferenceEquals (Messages.ItemsSource, rows)) {
					state.Server = snapshot;
					state.Offset = count;
					Messages.UpdateVisibleRows (rows, page.ToArray ());
					Messages.SetSelectableResult (snapshot);
					QueueExtras (state, rows);
				}
			}
		}
	}
}
