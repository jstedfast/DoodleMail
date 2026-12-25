// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly DispatcherTimer statusTimer = new DispatcherTimer () { Interval = TimeSpan.FromMinutes (5) };
		readonly HashSet<Guid> badgedAccounts = new HashSet<Guid> ();
		IReadOnlyList<MailAccount> notificationAccounts = [];
		CancellationTokenSource? statusPoll;
		(Guid AccountId, string Message)? pollFailure;
		InboxArrivalTracker? arrivalTracker;
		bool notificationShown;

		const string WindowTitle = "Doodle Mail";

		/// <summary>
		/// Marks the window title while any account has unacknowledged Inbox arrivals.
		/// </summary>
		/// <remarks>
		/// Avalonia has no taskbar overlay icon, so the envelope badge becomes a title prefix that the
		/// taskbar and window switcher show on every desktop.
		/// </remarks>
		void UpdateTaskbarEnvelope ()
		{
			Title = badgedAccounts.Count == 0 ? WindowTitle : "New mail - " + WindowTitle;
		}

		static bool IsDisplayedInbox (Location? selected, MailAccount account)
		{
			if (selected?.Kind == Destination.UnifiedInbox)
				return true;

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
				RemoveNotification ();

			if (enabled == (arrivalTracker != null))
				return;

			arrivalTracker = enabled ? new InboxArrivalTracker () : null;

			if (enabled)
				PollFolderCounts (null);
		}

		void RemoveNotification ()
		{
			if (!notificationShown)
				return;

			MailAlert.Remove (this);
			notificationShown = false;
		}

		void NotifyInboxArrival ()
		{
			notificationShown = true;

			if (MailAlert.Show (this, Preferences.User.PlayMailSound) is { } problem)
				Status.Text = problem;
		}

		void PollVisibleFolders (object? sender, EventArgs e)
		{
			PollFolderCounts (null);
			ScheduleSmartFolderCounts ();
		}

		void PollFolderCounts (Location? changedFolder)
		{
			if (!IsVisible || !IsEnabled || (statusPoll != null && changedFolder == null))
				return;

			IEnumerable<Location> targets = changedFolder == null ? FolderTree.VisibleFolders : [changedFolder];

			var tracker = changedFolder == null ? arrivalTracker : null;
			var unified = changedFolder == null && search is { Busy: false } state ? state.Unified : null;

			if (tracker != null)
				targets = targets.Concat (notificationAccounts.Select (account => new Location (Destination.Account, account)));
			else if (unified != null)
				targets = targets.Concat (unified.Sources.Where (source => source.Target.Account != null).Select (source => source.Target));

			var groups = targets.GroupBy (l => l.Account!.Id)
				.Select (group => (Account: group.First ().Account!, Names: group.Select (l => l.Folder).Distinct ().ToArray ())).ToArray ();

			if (groups.Length == 0)
				return;

			var request = new CancellationTokenSource ();

			QueueFolderWork (async previous => {
				bool inboxChanged = false;

				try {
					await previous;

					foreach (var (account, names) in groups) {
						if (request.IsCancellationRequested)
							break;

						try {
							var source = unified?.Sources.FirstOrDefault (item => item.Target.Account?.Id == account.Id);
							(uint Validity, uint Next)? mailbox = null;
							IList<string>? popIds = null;

							await Task.Run (() => AccountSignIn.ConnectAsync (book, account, null, true, null, null, request.Token,
								interactive: false, statusFolders: names, checkInbox: tracker == null && source == null ? null : async client => {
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

							if (source != null && mailbox is { } current && (!source.Online || current.Validity != source.Validity ||
								source.Next.HasValue && source.Next != current.Next))
								inboxChanged = true;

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

							if (pollFailure is { } failure && failure.AccountId == account.Id) {
								if (Status.Text == failure.Message)
									Status.Text = search is { } state && state.Target == location ? FolderListStatus (state) : string.Empty;

								pollFailure = null;
							}
						} catch (OperationCanceledException) when (request.IsCancellationRequested) {
							break;
						} catch (Exception ex) when (IsConnectionError (ex)) {
							var message = $"Cannot refresh unread counts for {account.Login}: {ex.Message}";

							pollFailure = (account.Id, message);
							Status.Text = message;
						}
					}

					if (inboxChanged && !request.IsCancellationRequested && search?.Unified == unified && FolderTree.SelectedLocation == location) {
						if (Messages.SelectedCount == 0 && Messages.SelectedResult == null)
							StartSortedList (string.Empty, preserveViewport: true);
						else
							Status.Text = "Unified Inbox has changed. Refresh to see the latest messages.";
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
		CancellationTokenSource? activeWatchCommand;
		Task summaryWork = Task.CompletedTask;
		CancellationTokenSource? summaryStop;
		bool downloadForSearch = Preferences.User.DownloadForSearch;
		long searchCacheMiB = Preferences.User.SearchCacheMiB;
		const int FirstSummaryWindow = 200;

		void StartSummaryDownload (FolderSearch state, (uint Validity, int Count, UniqueId? Next) window)
		{
			state.ListCache = null;
			state.ObservedWindow = state.DownloadWindow = window;
			UpdateUnsubscribeButtons ();

			state.CoreReady = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			state.FillingNewFolder = true;
			summaryStop = new CancellationTokenSource ();
			summaryWork = FillNewFolderAsync (summaryWork, state, window.Validity, summaryStop);
		}

		async Task FillNewFolderAsync (Task previous, FolderSearch state, uint validity, CancellationTokenSource request)
		{
			var cancellationToken = request.Token;
			var progress = new SummaryBackfill (state.Backfill.Descending);
			var initial = state.ObservedWindow;
			ActionTiming? attempt = null;

			try {
				await previous;
				await ImapWatchRecovery.RunAsync (async () => {
					using var client = ImapDiagnostics.CreateClient ();

					ActionTiming.TrackConnection (client, "sync.connecting");
					attempt = ActionTiming.Connection (client);

					await DownloadFolderAsync (state, client, validity, progress, cancellationToken);
					attempt.Mark ("sync.finished");
				}, (ex, delay) => {
					attempt?.Mark ($"sync.retry.{ex.GetType ().Name}.{delay.TotalSeconds:0}s");

					if (state == search && !cancellationToken.IsCancellationRequested)
						ShowTemporaryStatus ($"Background sync will retry in {delay.TotalSeconds:0}s.");
				}, cancellationToken);
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				attempt?.Mark ("sync.canceled");
			} catch (Exception ex) when (IsConnectionError (ex)) {
				attempt?.Mark ($"sync.stopped.{ex.GetType ().Name}");

				if (state == search && !cancellationToken.IsCancellationRequested)
					Status.Text = $"Cannot finish background summary download: {ex.Message}";
			} finally {
				state.CoreReady.TrySetResult ();
				state.Indexing = null;
				state.FillingNewFolder = false;

				if (summaryStop == request)
					summaryStop = null;

				request.Dispose ();
			}

			// The foreground watcher may have seen an arrival after the worker's last command.
			if (state == search && !cancellationToken.IsCancellationRequested && state.ObservedWindow is { Count: > 0 } latest &&
				latest != initial && latest != state.DownloadWindow)
				StartSummaryDownload (state, latest);
		}

		async Task DownloadFolderAsync (FolderSearch state, ImapClient client, uint validity, SummaryBackfill progress, CancellationToken cancellationToken)
		{
			var account = state.Target.Account!;
			var timing = ActionTiming.Connection (client);

			await Task.Run (() => AccountSignIn.ConnectIndependentClientAsync (book, account, client, cancellationToken), cancellationToken);
			timing.Mark ("sync.connected");

			var folder = await client.GetFolderAsync (state.Target.Folder, cancellationToken);
			await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken);
			timing.Mark ("sync.folder-open", folder.Count);

			do {
				if (folder.UidValidity != validity)
					return;

				// A reconnect during previews can select the same, already covered window.
				int covered = folder.Count;
				int total = folder.Count;
				var indexed = new Progress<int> (count => {
					if (cancellationToken.IsCancellationRequested || state != search || !state.FillingNewFolder ||
						!folder.IsOpen || folder.UidValidity != validity || folder.Count != total || count >= total) {
						return;
					}

					state.Indexing = (count, total);
					ShowCoverage (state, covered, total);
				});

				await progress.FillAsync (folder, validity, async () => {
					var viewport = Messages.ViewportWork;

					if (!viewport.IsCompleted)
						timing.Mark ("sync.wait-viewport");

					await viewport.WaitAsync (cancellationToken);
					timing.Mark ("sync.batch-start", folder.Count);

					return await Task.Run (() => ImapInbox.BackfillPageAsync (account, client, folder, progress, cancellationToken, dedicated: true, indexed: indexed), cancellationToken);
				}, cached => {
					covered = cached;
					timing.Mark ("sync.coverage", folder.Count, returned: cached);

					if (progress.SeedOffset >= folder.Count)
						state.Indexing = null;

					ShowCoverage (state, cached, folder.Count);
				}, cancellationToken);

				state.CoreReady.TrySetResult ();

				if (folder.UidValidity != validity || covered != folder.Count)
					break;

				state.ListCache = null;
				state.DownloadWindow = (validity, folder.Count, folder.UidNext);
				UpdateUnsubscribeButtons ();

				await FillListHeadersAsync (state, account, client, folder, progress, covered, cancellationToken);

				if (!state.Query.IsFiltered)
					await FillFolderPreviewsAsync (state, account, client, folder, progress, validity, covered, cancellationToken);

				if (downloadForSearch)
					await FillSearchOriginalsAsync (state, account, client, folder, progress, validity, covered, cancellationToken);
			} while (progress.NeedsPage (folder));

			if (!cancellationToken.IsCancellationRequested && folder.UidValidity == validity)
				state.Backfill = progress;
		}

		async Task FillListHeadersAsync (FolderSearch state, MailAccount account, ImapClient client, IMailFolder folder,
			SummaryBackfill progress, int total, CancellationToken cancellationToken)
		{
			const int batch = 256;
			var candidates = new List<UniqueId> ();
			Guid key = Guid.Empty;

			for (int offset = 0; offset < total; offset += batch) {
				await Messages.ViewportWork.WaitAsync (cancellationToken);

				if (progress.NeedsPage (folder))
					return;

				int count = Math.Min (batch, total - offset);
				var page = await Task.Run (() => ImapWatchRecovery.WithDeadlineAsync (stop =>
					ImapInbox.CacheListPageAsync (account, client, folder, progress, offset, count, stop), cancellationToken), cancellationToken);

				if (offset > 0 && key != page.Folder)
					throw new MailboxPositionsChangedException ();

				key = page.Folder;
				candidates.AddRange (page.Candidates);
			}

			cancellationToken.ThrowIfCancellationRequested ();

			if (state == search && total > 0 && !progress.NeedsPage (folder)) {
				state.ListCache = (key, candidates.ToArray ());
				UpdateUnsubscribeButtons ();
			}
		}

		async Task FillFolderPreviewsAsync (FolderSearch state, MailAccount account, ImapClient client, IMailFolder folder,
			SummaryBackfill progress, uint validity, int covered, CancellationToken cancellationToken)
		{
			int batch = client.Capabilities.Contains (ImapCapability.Preview) ? 128 : 16;
			const int scan = 256;

			await Messages.ConversationWork.WaitAsync (cancellationToken);

			while (folder.UidValidity == validity && !progress.NeedsPage (folder) && progress.PreviewOffset < covered) {
				int offset = progress.PreviewOffset;
				int count = Math.Min (scan, covered - offset);
				var page = await Task.Run (() => ImapInbox.FindMissingExtras (account, folder, progress, offset, count, cancellationToken), cancellationToken);

				foreach (var ids in page.Missing.Chunk (batch)) {
					await Messages.ViewportWork.WaitAsync (cancellationToken);

					while (foregroundRequests > 0 || reading != null || loadingExtras != null)
						await Task.Delay (150, cancellationToken);

					if (folder.UidValidity != validity || progress.NeedsPage (folder))
						return;

					var extras = await Task.Run (() => ImapInbox.BackfillExtrasAsync (account, client, page.Folder, ids, cancellationToken), cancellationToken);

					cancellationToken.ThrowIfCancellationRequested ();

					if (state == search && location == state.Target) {
						foreach (var row in Messages.CaptureLoadedInboxRows ()) {
							if (row.Uid.Validity == validity && extras.TryGetValue (row.Key, out var updated))
								row.ApplyExtras (updated);
						}
					}
				}

				progress.PreviewOffset += count;
			}
		}

		async Task FillSearchOriginalsAsync (FolderSearch state, MailAccount account, ImapClient client, IMailFolder folder,
			SummaryBackfill progress, uint validity, int covered, CancellationToken cancellationToken)
		{
			const int batch = 32;

			await Messages.ConversationWork.WaitAsync (cancellationToken);

			for (int offset = 0; offset < covered; offset += batch) {
				await Messages.ViewportWork.WaitAsync (cancellationToken);

				while (foregroundRequests > 0 || reading != null || loadingExtras != null)
					await Task.Delay (150, cancellationToken);

				if (state != search || !downloadForSearch || folder.UidValidity != validity || progress.NeedsPage (folder))
					return;

				int count = Math.Min (batch, covered - offset);
				long size = searchCacheMiB;

				await Task.Run (() => ImapWatchRecovery.WithDeadlineAsync (stop =>
					ImapInbox.PrefetchOriginalsAsync (account, client, folder, progress, offset, count, size, stop), cancellationToken), cancellationToken);
			}
		}

		void ShowCoverage (FolderSearch state, int cached, int total)
		{
			if (state != search || !Equals (location, state.Target))
				return;

			SetFolderTotals (state.Target, total: total);

			int? indexed = state.Indexing is { } indexing && indexing.Total == total ? indexing.Indexed : null;
			int done = indexed ?? cached;

			CoveragePanel.IsVisible = done != total;

			if (done == total)
				return;

			double percent = total > 0 ? 100d * done / total : 0;

			CoverageBar.Value = Math.Min (100, percent);
			CoverageLabel.Text = indexed.HasValue ? "Indexing folder..." : cached > total ? "Cached summaries out of date" : "Synchronizing folder...";
			CoverageBar.IsVisible = done < total;
			CoveragePercent.IsVisible = done < total;
			CoveragePercent.Text = $"{percent:F2}%";
			ToolTip.SetTip (CoveragePanel, indexed.HasValue ? $"{done:N0} of {total:N0} message IDs indexed" :
				cached > total ? $"{cached:N0} cached; {total:N0} on server" :
				$"{cached:N0} of {total:N0} message {(total == 1 ? "summary" : "summaries")} synchronized");
		}

		async Task<int> UpdateCoverageAsync (FolderSearch state, IMailFolder folder,
			int? cached, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (!cached.HasValue || cached.Value > folder.Count)
				cached = await Task.Run (() => ImapInbox.CachedEnvelopeCountAsync (state.Target.Account!, folder, cancellationToken), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			ShowCoverage (state, cached.Value, folder.Count);

			var window = (folder.UidValidity, folder.Count, folder.UidNext);

			if (state.ObservedWindow != window) {
				state.ObservedWindow = window;
				UpdateUnsubscribeButtons ();
			}

			if (state == search && !state.FillingNewFolder && folder.Count > 0 && state.DownloadWindow != window)
				StartSummaryDownload (state, window);

			return cached.Value;
		}

		void StopWatching (bool optional = false)
		{
			ImapWatchRecovery.RequestHandoff (watching, () => activeWatchCommand, optional);
		}

		/// <summary>
		/// Interrupts background monitoring and queues work on the shared folder connection.
		/// </summary>
		/// <param name="work">Receives the previous queue task. Await it before issuing IMAP commands;
		/// cache-only work need not wait. Do not release the queue slot while a command is still running.</param>
		/// <param name="preview">True for optional idle work that must yield to foreground requests.</param>
		void QueueFolderWork (Func<Task, Task> work, bool preview = false)
		{
			if (!preview) {
				prefetchStop?.Cancel ();
				foregroundRequests++;
				DeferPreviews ();
				statusPoll?.Cancel ();
			}

			StopWatching (optional: preview);
			var next = watching = new CancellationTokenSource ();
			var operation = WorkThenWatchAsync (folderWork, work, location, next, preview);

			folderWork = ImapWatchRecovery.WaitForReleaseAsync (folderWork, operation, ex => {
				System.Diagnostics.Trace.TraceError ("Folder operation failed ({0}).", ex.GetType ().Name);
				Status.Text = $"Folder operation failed: {ex.Message}";
			});
		}

		async Task WorkThenWatchAsync (Task previous, Func<Task, Task> work, Location target, CancellationTokenSource watch, bool preview)
		{
			var stop = watch.Token;

			try {
				// Publish the queue tail before UI selection events can enqueue more work.
				await Task.Yield ();

				try {
					await work (previous);
				} finally {
					if (!preview) {
						foregroundRequests--;
						SchedulePreviews ();
					}
				}

				if (stop.IsCancellationRequested || search is not { Combined: false } state || !IsVisible || target.Account == null || !IsRemote ||
					!Equals (location, target))
					return;

				if (state.Server == null && !acknowledgedFolders.Any (entry => entry.Account!.Id == target.Account.Id) &&
					!await Task.Run (() => ImapInbox.HasPendingChanges (target.Account), stop))
					return;

				using var command = activeWatchCommand = new CancellationTokenSource ();

				try {
					await ImapWatchRecovery.RunAsync (() => WatchFolderAsync (state, target, stop, command.Token), (ex, delay) => {
						connection.Dispose ();

						if (!stop.IsCancellationRequested)
							Status.Text = $"Lost connection to {target.Folder}. Retrying in {delay.TotalSeconds:0}s: {ex.Message}";
					}, stop);
				} finally {
					activeWatchCommand = null;
				}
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

		void RefreshWatchedFolder (FolderSearch state, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (search == state && location == state.Target)
				StartSortedList (state.Text, retainDraftRows: IsDraftFolder (state.Target), preserveViewport: true);
		}

		async Task<bool> RefreshAfterArrivalAsync (FolderSearch state, IMailFolder folder, CancellationToken cancellationToken)
		{
			// A foreground FETCH or backfill can consume EXISTS outside IDLE. Only
			// compare the server count with a snapshot of the entire mailbox.
			if (!Messages.IsVirtual || state.Server is not { } result || folder.Count <= result.Count ||
				(result.MailboxOrder == null && result.AppendAsync == null))
				return false;

			if (await ShowInboxArrivalsAsync (state, folder, cancellationToken))
				return false;

			RefreshWatchedFolder (state, cancellationToken);
			return true;
		}

		/// <summary>
		/// Reconciles the cache when the selected mailbox has seen removals not covered by the displayed query.
		/// </summary>
		/// <returns>True if a replacement was requested; false if the watcher can keep the current result.</returns>
		async Task<bool> RefreshAfterRemovalAsync (FolderSearch state, ImapClient client, IMailFolder folder, CancellationToken cancellationToken)
		{
			var epoch = MailboxPositions.Epoch.Observe (folder);
			var checkpoint = (epoch, epoch.RemovalRevision);

			if (state.Removals == checkpoint)
				return false;

			if (!IsDraftFolder (state.Target) && state.Removals.Epoch is { } previous && previous != epoch &&
				previous.RemovalRevision == state.Removals.Revision && state.Server is { MailboxOrder: { } order } snapshot &&
				MailboxPositions.MatchesWindow (folder, order.Next.Validity, snapshot.Count, order.Next)) {
				state.Removals = checkpoint;
				ActionTiming.Connection (client).Mark ("watch.reused-mailbox-window", snapshot.Count);
				acknowledgedFolders.Add (state.Target);
				await RefreshFolderUnreadCountsAsync (state.Target, client, cancellationToken);
				return false;
			}

			if (IsDraftFolder (state.Target)) {
				RefreshWatchedFolder (state, cancellationToken);
				return true;
			}

			if (!await Task.Run (() => ImapInbox.ReconcileRemovalsAsync (state.Target.Account!, folder, cancellationToken), cancellationToken))
				await Task.Run (() => ImapInbox.RefreshFolderCacheAsync (state.Target.Account!, client, folder.FullName, cancellationToken), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			acknowledgedFolders.Add (state.Target);

			RefreshChangedFolder (state.Target, state);

			return true;
		}

		async Task WatchFolderAsync (FolderSearch state, Location target, CancellationToken yieldToken, CancellationToken cancellationToken)
		{
			using var timing = ActionTiming.Begin ("folder.watch");

			// A viewport cache miss queues foreground IMAP work and cancels this wait,
			// so the page never has to wait for the watcher that is waiting for it.
			await Messages.ViewportWork.WaitAsync (yieldToken);

			yieldToken.ThrowIfCancellationRequested ();

			var client = connection.For (target.Account!.Id);

			if (client == null) {
				Status.Text = $"Reconnecting to {target.Folder}...";
				client = await Task.Run (() => SearchClientAsync (target, cancellationToken), cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				ShowTemporaryStatus ($"Reconnected to {target.Folder}.");
			}

			if (await ReplayFlagChangesAsync (target, client, cancellationToken) is { } journalStatus)
				Status.Text = journalStatus;

			if (!client.IsConnected)
				throw new ServiceNotConnectedException ("Disconnected while synchronizing flag changes.");

			if (state.Server == null)
				return;

			var folder = await client.GetFolderAsync (target.Folder, cancellationToken);

			if (!folder.IsOpen && !cancellationToken.IsCancellationRequested) {
				ActionTiming.Connection (client).Mark ("watch.reopening-folder");
				await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken);
				ActionTiming.Connection (client).Mark ("watch.folder-reopened", folder.Count);
			}

			cancellationToken.ThrowIfCancellationRequested ();

			if (await RefreshAfterRemovalAsync (state, client, folder, cancellationToken))
				return;

			int checkedCount = folder.Count;

			if (await RefreshAfterArrivalAsync (state, folder, cancellationToken))
				return;

			cancellationToken.ThrowIfCancellationRequested ();

			await UpdateCoverageAsync (state, folder, null, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			// The foreground queue has already published its first page. Discover stable selection
			// identities now, independently of IDLE support or the slower envelope backfill.
			if (!state.FillingNewFolder && !state.Query.IsFiltered && state.Query.Field == MailSortField.Index) {
				while (folder.Count == checkedCount && state.Backfill.NeedsPage (folder) && state.Backfill.SeedOffset < folder.Count) {
					yieldToken.ThrowIfCancellationRequested ();

					await Task.Run (() => ImapInbox.BackfillPageAsync (target.Account, client, folder, state.Backfill, cancellationToken, identitiesOnly: true), cancellationToken);
				}
			}

			bool allowBackfill = !state.Query.IsFiltered;
			var session = client.CreateIdleSession ();
			var epoch = MailboxPositions.Epoch.Observe (folder);

			while (!yieldToken.IsCancellationRequested) {
				if (await RefreshAfterRemovalAsync (state, client, folder, cancellationToken))
					return;

				if (folder.Count != checkedCount) {
					checkedCount = folder.Count;

					await UpdateCoverageAsync (state, folder, null, cancellationToken);

					if (await RefreshAfterArrivalAsync (state, folder, cancellationToken))
						return;

					cancellationToken.ThrowIfCancellationRequested ();
				}

				using var idle = CancellationTokenSource.CreateLinkedTokenSource (yieldToken);
				uint validity = folder.UidValidity;
				long revision = epoch.Revision;
				ImapIdleChanges changes;

				if (allowBackfill && !state.FillingNewFolder && state.Backfill.NeedsPage (folder))
					idle.CancelAfter (TimeSpan.FromSeconds (2));

				try {
					changes = await ImapWatchRecovery.WaitForChangesAsync (client, session, idle.Token, cancellationToken,
						() => ActionTiming.Connection (client).Mark ("watch.force-disconnect.idle-grace-expired"));
				} catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && idle.IsCancellationRequested) {
					if (yieldToken.IsCancellationRequested)
						return;

					try {
						// Pay the idle grace period once per burst, not once per page.
						// Check for foreground work between FETCHes and revisit IDLE periodically.
						for (int batch = 0; batch < 8 && !yieldToken.IsCancellationRequested && folder.Count == checkedCount &&
							state.Backfill.NeedsPage (folder); batch++) {

							int cached = await Task.Run (() => ImapInbox.BackfillPageAsync (target.Account, client, folder, state.Backfill, cancellationToken), cancellationToken);

							if (!cancellationToken.IsCancellationRequested)
								await UpdateCoverageAsync (state, folder, cached, cancellationToken);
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
							foreach (var (uid, value) in unread)
								Messages.UpdateConversationStatus (new UniqueId (validity, uid.Id), unread: value);

							foreach (var (uid, current) in flags.UpdatedFlags)
								Messages.UpdateConversationStatus (new UniqueId (validity, uid.Id), flagged: (current & MessageFlags.Flagged) != 0,
									answered: (current & MessageFlags.Answered) != 0);

							foreach (var row in Messages.CaptureLoadedInboxRows ()) {
								if (row.Uid.Validity == validity && unread.TryGetValue (row.Uid, out bool value)) {
									ShowJournalUnread (row, value);
									Messages.UpdateConversationStatus (row.Uid, unread: row.Unread);
								}

								if (row.Uid.Validity == validity && flags.UpdatedFlags.TryGetValue (row.Uid, out var current)) {
									row.Deleted = (current & MessageFlags.Deleted) != 0;
									row.Flagged = (current & MessageFlags.Flagged) != 0;
									Messages.UpdateConversationStatus (row.Uid, flagged: row.Flagged);
									row.Answered = (current & MessageFlags.Answered) != 0;
								}
							}

							UpdateMarkMenu ();
						}
					}

					await RefreshFolderUnreadCountsAsync (target, client, cancellationToken);
				}

				if (await RefreshAfterRemovalAsync (state, client, folder, cancellationToken))
					return;

				var filterFlag = state.Query.Filter == FolderFilter.Unread ? MessageFlags.Seen : MessageFlags.Flagged;

				if ((hideDeleted && (flags.DeletionChanged || flags.RefreshList)) ||
					(state.Query.Filter != FolderFilter.All && (flags.RefreshList || (flags.ChangedFilterFlags & filterFlag) != 0))) {
					RefreshWatchedFolder (state, cancellationToken);
					return;
				}

				if (!flags.RefreshList)
					continue;

				if (changes.Events.OfType<CountChangedIdleEvent> ().Any (change => change.Folder == folder))
					await UpdateCoverageAsync (state, folder, null, cancellationToken);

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

					RefreshWatchedFolder (state, cancellationToken);
					return;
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
					SchedulePreviews ();
				}
			}
		}
	}
}
