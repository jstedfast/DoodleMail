// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using System.Windows.Interop;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly DispatcherTimer statusTimer = new DispatcherTimer () { Interval = TimeSpan.FromMinutes (5) };
		readonly HashSet<Guid> badgedAccounts = new HashSet<Guid> ();
		IReadOnlyList<MailAccount> notificationAccounts = [];
		CancellationTokenSource? statusPoll;
		InboxArrivalTracker? arrivalTracker;
		System.Drawing.Icon? notificationIcon;
		

		void UpdateTaskbarEnvelope ()
		{
			TaskbarItemInfo.Overlay = badgedAccounts.Count == 0 ? null : (System.Windows.Media.ImageSource) FindResource ("TaskbarEnvelopeImage");
		}

		static bool IsDisplayedInbox (Location? selected, MailAccount account)
		{
			if (account.Provider == MailHost.Pop3)
				return selected?.Kind == Destination.Inbox || selected?.Account?.Provider == MailHost.Pop3;

			return selected?.Account?.Id == account.Id && string.Equals (selected.Folder, "INBOX", StringComparison.OrdinalIgnoreCase);
		}

		void AcknowledgeTaskbarEnvelope (Location? selected)
		{
			if (IsActive && badgedAccounts.Count != 0) {
				foreach (var account in notificationAccounts.Where (a => IsDisplayedInbox (selected, a)))
					badgedAccounts.Remove (account.Id);

				UpdateTaskbarEnvelope ();
			}
		}

		void UpdateNotificationStyle ()
		{
			bool desktop = Preferences.User.DesktopMailNotifications;
			bool badge = Preferences.User.TaskbarEnvelope;
			bool enabled = desktop || badge;

			if (!badge && badgedAccounts.Count != 0) {
				badgedAccounts.Clear ();
				UpdateTaskbarEnvelope ();
			}

			if (!desktop)
				DisposeNotificationIcon ();

			if (enabled == (arrivalTracker != null))
				return;

			arrivalTracker = enabled ? new InboxArrivalTracker () : null;

			if (enabled)
				PollFolderCounts (null);
		}

		void DisposeNotificationIcon ()
		{
			if (notificationIcon == null)
				return;

			MailAlert.Remove (new WindowInteropHelper (this).Handle);
			notificationIcon.Dispose ();
			notificationIcon = null;
		}

		void NotifyInboxArrival ()
		{
			if (notificationIcon == null) {
				using var stream = Application.GetResourceStream (new Uri ("Assets/Icons/DoodleMail.ico", UriKind.Relative)).Stream;
				using var icon = new System.Drawing.Icon (stream);

				notificationIcon = (System.Drawing.Icon) icon.Clone ();
			}

			if (!MailAlert.Show (new WindowInteropHelper (this).Handle, notificationIcon.Handle))
				Status.Text = "Windows could not show the new mail notification.";
			else if (Preferences.User.PlayMailSound && !MailAlert.PlayWindowsSound ())
				Status.Text = "Windows could not play the new mail sound.";
		}

		void PollVisibleFolders (object? sender, EventArgs e)
		{
			PollFolderCounts (null);
		}

		void PollFolderCounts (Location? changedFolder)
		{
			if (!IsVisible || !IsEnabled || (statusPoll != null && changedFolder == null))
				return;

			IEnumerable<Location> targets = changedFolder == null ? FolderTree.VisibleFolders : [changedFolder];

			var tracker = changedFolder == null ? arrivalTracker : null;

			if (tracker != null)
				targets = targets.Concat (notificationAccounts.Select (account => new Location (Destination.Account, account)));

			var groups = targets.GroupBy (l => l.Account!.Id)
				.Select (group => (Account: group.First ().Account!, Names: group.Select (l => l.Folder).Distinct ().ToArray ())).ToArray ();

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
							(uint Validity, uint Next)? mailbox = null;
							IList<string>? popIds = null;

							await Task.Run (() => AccountSignIn.ConnectAsync (book, account, null, true, null, null, request.Token,
								interactive: false, statusFolders: names, checkInbox: tracker == null ? null : async client => {
									if (client is Pop3Client pop) {
										popIds = await pop.GetMessageUidsAsync (request.Token);
									} else if (client is ImapClient imap) {
										var inbox = imap.Inbox;

										await inbox.StatusAsync (StatusItems.UidValidity | StatusItems.UidNext, request.Token);

										if (inbox.UidNext is { } next)
											mailbox = (inbox.UidValidity, next.Id);
									}
								}), request.Token);

							request.Token.ThrowIfCancellationRequested ();

							if (tracker != null && tracker == arrivalTracker &&
								(mailbox is { } sample && tracker.ObserveImap (account.Id, sample.Validity, sample.Next) ||
								 popIds != null && tracker.ObservePop (account.Id, popIds))) {
								if (Preferences.User.TaskbarEnvelope && !(IsActive && IsDisplayedInbox (FolderTree.SelectedLocation, account)) &&
									badgedAccounts.Add (account.Id))
									UpdateTaskbarEnvelope ();

								if (Preferences.User.DesktopMailNotifications)
									NotifyInboxArrival ();
							}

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
			int? cached, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (!cached.HasValue || cached.Value > folder.Count)
				cached = await Task.Run (() => ImapInbox.CachedEnvelopeCountAsync (state.Target.Account!, client, folder, cancellationToken), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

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

		async Task<bool> ShowInboxArrivalsAsync (FolderSearch state, IMailFolder folder, CancellationToken cancellationToken)
		{
			var previous = state.Server;

			if (previous?.AppendAsync is not { } append || folder.Count <= previous.Count ||
				Messages.ItemsSource is not VirtualMessageList list || Messages.SelectableResult != previous)
				return false;

			var result = await Task.Run (() => append (folder, cancellationToken), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			if (result?.ArrivalIds == null || state != search || state.Server != previous || Messages.ItemsSource != list)
				return false;

			// Keep the old list visible until the newest page of arrivals has real rows.
			int count = Math.Min (PageSize, result.Count - previous.Count);
			int start = state.Query.Descending ? 0 : result.Count - count;
			var epoch = MailboxPositions.Epoch.Observe (folder);
			long revision = epoch.Revision;
			uint validity = folder.UidValidity;

			var arrivals = await ImapWatchRecovery.WithDeadlineAsync (deadlineCancellationToken => result.ReadRangeAsync (start, count, deadlineCancellationToken), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			if (!await result.ArrivalIds.IsCurrentAsync (folder, validity, revision, cancellationToken))
				return false;

			cancellationToken.ThrowIfCancellationRequested ();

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
		async Task<bool> RefreshAfterRemovalAsync (FolderSearch state, ImapClient client, IMailFolder folder, CancellationToken cancellationToken)
		{
			var epoch = MailboxPositions.Epoch.Observe (folder);

			if (state.Removals == (epoch, epoch.RemovalRevision))
				return false;

			if (IsDraftFolder (state.Target)) {
				cancellationToken.ThrowIfCancellationRequested ();
				StartSortedList (state.Text, retainDraftRows: true);
				return true;
			}

			await Task.Run (() => ImapInbox.RefreshFolderCacheAsync (state.Target.Account!, client, folder.FullName, cancellationToken), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			acknowledgedFolders.Add (state.Target);

			RefreshChangedFolder (state.Target, state);

			return true;
		}

		async Task WatchFolderAsync (FolderSearch state, Location target, CancellationToken cancellationToken)
		{
			// A viewport cache miss queues foreground IMAP work and cancels this wait,
			// so the page never has to wait for the watcher that is waiting for it.
			if (Messages.ItemsSource is VirtualMessageList list)
				await list.ViewportWork.WaitAsync (cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			var client = connection.For (target.Account!.Id);

			if (client == null) {
				Status.Text = $"Reconnecting to {target.Folder}...";
				client = await Task.Run (() => SearchClientAsync (target, cancellationToken), cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				Status.Text = $"Reconnected to {target.Folder}.";
			}

			if (await ReplayMarksAsync (target, client, cancellationToken) is { } journalStatus)
				Status.Text = journalStatus;

			if (!client.IsConnected)
				throw new ServiceNotConnectedException ("Disconnected while synchronizing flag changes.");

			if (state.Server == null)
				return;

			var folder = await client.GetFolderAsync (target.Folder, cancellationToken);

			if (!folder.IsOpen && !cancellationToken.IsCancellationRequested)
				await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			// Foreground work may have consumed EXISTS while IDLE was suspended.
			if (await RefreshAfterRemovalAsync (state, client, folder, cancellationToken))
				return;

			int checkedCount = folder.Count;

			if (Messages.IsVirtual && state.Server.AppendAsync != null && folder.Count > state.Server.Count &&
				!await ShowInboxArrivalsAsync (state, folder, cancellationToken))
				Status.Text = $"{target.Folder} has changed. Refresh the folder to update this snapshot.";

			cancellationToken.ThrowIfCancellationRequested ();

			// The foreground queue has already published its first page. Discover stable selection
			// identities now, independently of IDLE support or the slower envelope backfill.
			if (!state.Query.IsFiltered && state.Query.Field == MailSortField.Index) {
				while (folder.Count == checkedCount && state.Backfill.NeedsPage (folder) && state.Backfill.SeedOffset < folder.Count) {
					cancellationToken.ThrowIfCancellationRequested ();
					await Task.Run (() => ImapInbox.BackfillPageAsync (target.Account, client, folder, state.Backfill, cancellationToken, identitiesOnly: true), cancellationToken);
				}
			}

			await UpdateCoverageAsync (state, client, folder, null, cancellationToken);

			var session = client.CreateIdleSession ();
			var epoch = MailboxPositions.Epoch.Observe (folder);
			bool allowBackfill = !state.Query.IsFiltered;

			while (!cancellationToken.IsCancellationRequested) {
				if (await RefreshAfterRemovalAsync (state, client, folder, cancellationToken))
					return;

				if (folder.Count != checkedCount) {
					checkedCount = folder.Count;

					if (Messages.IsVirtual && state.Server?.AppendAsync != null && checkedCount > state.Server.Count &&
						!await ShowInboxArrivalsAsync (state, folder, cancellationToken))
						Status.Text = $"{target.Folder} has changed. Refresh the folder to update this snapshot.";

					cancellationToken.ThrowIfCancellationRequested ();
				}

				using var idle = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
				uint validity = folder.UidValidity;
				long revision = epoch.Revision;
				ImapIdleChanges changes;

				if (allowBackfill && state.Backfill.NeedsPage (folder))
					idle.CancelAfter (TimeSpan.FromSeconds (2));

				try {
					changes = await ImapWatchRecovery.WaitForChangesAsync (client, session, idle.Token, cancellationToken);
				} catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && idle.IsCancellationRequested) {
					try {
						// Pay the idle grace period once per burst, not once per page.
						// Check for foreground work between FETCHes and revisit IDLE periodically.
						for (int batch = 0; batch < 8 && !cancellationToken.IsCancellationRequested && folder.Count == checkedCount &&
							state.Backfill.NeedsPage (folder); batch++) {

							int cached = await Task.Run (() => ImapInbox.BackfillPageAsync (target.Account, client, folder, state.Backfill, cancellationToken), cancellationToken);

							if (!cancellationToken.IsCancellationRequested)
								await UpdateCoverageAsync (state, client, folder, cached, cancellationToken);
						}
					} catch (Exception ex) when (!cancellationToken.IsCancellationRequested && client.IsConnected &&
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
						var unread = await Task.Run (() => ImapInbox.RefreshSeenAsync (target.Account, client, folder, flags, validity, cancellationToken), cancellationToken);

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

					await RefreshMarkedCountsAsync (target, client, cancellationToken);
				}

				if (await RefreshAfterRemovalAsync (state, client, folder, cancellationToken))
					return;

				var filterFlag = state.Query.Filter == FolderFilter.Unread ? MessageFlags.Seen : MessageFlags.Flagged;

				if ((HideDeleted.IsChecked && (flags.DeletionChanged || flags.RefreshList)) ||
					(state.Query.Filter != FolderFilter.All && (flags.RefreshList || (flags.ChangedFilterFlags & filterFlag) != 0))) {
					cancellationToken.ThrowIfCancellationRequested ();
					StartSortedList (state.Text, retainDraftRows: IsDraftFolder (target));
					return;
				}

				if (!flags.RefreshList)
					continue;

				if (changes.Events.OfType<CountChangedIdleEvent> ().Any (change => change.Folder == folder))
					await UpdateCoverageAsync (state, client, folder, null, cancellationToken);

				if (Messages.IsVirtual || state.Query.IsFiltered) {
					checkedCount = folder.Count;

					if (state.Server?.AppendAsync != null && changes.Events.Any (e => e.Folder == folder && e is CountChangedIdleEvent change && change.Count > change.PreviousCount)) {
						// An arrival doesn't account for an expunge or an unresolved flag update.
						var other = changes.Events.Where (e => e is not CountChangedIdleEvent &&
							e is not FolderStatusChangedIdleEvent { Item: StatusItems.Recent or StatusItems.UidNext or StatusItems.Size });

						if (!new ImapFlagChanges (other, folder, validity, epoch.Revision == revision).RefreshList &&
							await ShowInboxArrivalsAsync (state, folder, cancellationToken))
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
					snapshot = await ImapWatchRecovery.WithDeadlineAsync (deadlineCancellationToken => ((ImapFolderSource) state.Folder).QueryServerAsync (state.Query, deadlineCancellationToken), cancellationToken);

				int count = (int) Math.Min (snapshot.Count, Math.Max (PageSize, rows.Count + arrivals));
				var page = new List<InboxRow> (count);

				for (int offset = 0; offset < count && !cancellationToken.IsCancellationRequested; offset += PageSize) {
					var range = await ImapWatchRecovery.WithDeadlineAsync (deadlineCancellationToken => snapshot.ReadRangeAsync (offset, Math.Min (PageSize, count - offset), deadlineCancellationToken), cancellationToken);
					page.AddRange (range.OrderBy (p => p.Key).Select (p => (InboxRow) p.Value));
				}

				if (!cancellationToken.IsCancellationRequested && Equals (location, target) && ReferenceEquals (Messages.ItemsSource, rows)) {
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
