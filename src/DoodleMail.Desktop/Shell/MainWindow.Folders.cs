// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Interactivity;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		LocalFolder? archiveTarget, junkTarget, trashTarget;
		Location? emptyingFolder;

		bool CanEmptyFolder (Location target)
		{
			if (changingFolder || emptyingFolder != null || archive == null || !FolderTree.ContainsLocation (target))
				return false;

			if (target is { Kind: Destination.Account, Account: { Provider: not MailHost.Pop3 } account }) {
				return target.Folder != account.Sent && target.Folder != account.Drafts && target.Folder != account.Archive &&
					FolderEmptying.CanEmpty (FolderTree.AccountFolderAttributes (target));
			}

			return target.Kind == Destination.Local && FolderEmptying.CanEmpty (GetLocalFolder (target).Attributes);
		}

		void OnEmptyFolder (object sender, RoutedEventArgs e)
		{
			if (FolderTree.SelectedSmartFolder == null && FolderTree.SelectedLocation == location)
				ConfirmEmptyFolder (location);
		}

		/// <summary>
		/// Confirms permanent removal from the entire target mailbox, independent of the current selection or filter.
		/// </summary>
		/// <remarks>
		/// Clearing the displayed list is only feedback. After the operation, reload the mailbox if it is still
		/// selected: even a failed expunge can leave different contents than the original list.
		/// </remarks>
		async void ConfirmEmptyFolder (Location target)
		{
			if (!CanEmptyFolder (target))
				return;

			var label = target.Account == null ? $"{target.Folder} (Local Folders)" : $"{target.Folder} ({target.Account.Login})";

			if (await MessageBox.ShowAsync (this, $"Permanently delete all messages in {label}, not just those shown? Subfolders will not be changed.",
				"Empty folder", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			emptyingFolder = target;
			EmptyFolder.IsEnabled = false;

			if (FolderTree.SelectedLocation == target)
				ShowEmptyingFolder (target);

			var stop = deliveryStop.Token;

			QueueFolderWork (async previous => {
				bool refreshRemoteCounts = false;

				try {
					await previous;

					stop.ThrowIfCancellationRequested ();

					if (target.Account is { } account) {
						var client = await SearchClientAsync (target, stop);
						await Task.Run (() => ImapInbox.EmptyFolderAsync (account, client, target.Folder, stop), stop);
						refreshRemoteCounts = true;
					} else {
						var folder = GetLocalFolder (target);

						await FolderEmptying.EmptyAsync (folder, stop);
						FolderTree.SetUnread (target, folder.UnreadCount);
					}
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException) {
					await MessageBox.ShowAsync (this, $"Could not finish emptying {label}: {ex.Message}", "Empty folder",
						MessageBoxButton.OK, MessageBoxImage.Error);
				} finally {
					emptyingFolder = null;
					EmptyFolder.IsEnabled = true;

					UpdateEmptyButton ();

					if (!stop.IsCancellationRequested && FolderTree.SelectedLocation == target)
						OnFolderSelected (target);

					if (refreshRemoteCounts && !stop.IsCancellationRequested)
						PollFolderCounts (target);
				}
			});
		}

		void ShowEmptyingFolder (Location target)
		{
			CancelAutoRead ();
			reading?.Cancel ();
			ResetSearch ();
			Messages.ItemsSource = null;
			Body.ShowEmpty ();
			UpdateFilingButtons ();
			Status.Text = $"Emptying {target.Folder}...";
		}

		void Populate (List<MailAccount> profiles)
		{
			notificationAccounts = profiles;

			if (badgedAccounts.RemoveWhere (id => !profiles.Any (account => account.Id == id)) != 0)
				UpdateTaskbarEnvelope ();

			archiveTarget = (LocalFolder?) archive!.GetFolder (SpecialFolder.Archive);
			junkTarget = (LocalFolder?) archive.GetFolder (SpecialFolder.Junk);
			trashTarget = (LocalFolder?) archive.GetFolder (SpecialFolder.Trash);

			var folders = archive.GetFolders ();

			FolderTree.Populate (profiles, folders, book.FolderExpansion (), folders.ToDictionary (f => f.Id, f => f.UnreadCount));

			foreach (var account in profiles.Where (a => a.Provider != MailHost.Pop3)) {
				StartImapIndexer (account);
				UpdateBranches (account);
			}

			ReloadSmartFolders ();
			UpdateLocalCounts ();
			lastAccount = profiles.Find (account => account.Id == lastAccount?.Id);
			SendEml.ItemsSource = profiles;
			SendEml.IsEnabled = profiles.Count != 0;
		}

		void OnAccountOrderChanged (Guid[] order)
		{
			var profiles = order.Join (notificationAccounts, id => id, account => account.Id, (_, account) => account).ToList ();

			notificationAccounts = profiles;
			SendEml.ItemsSource = profiles;
			FolderTree.SetAccountOrder (profiles);
		}

		void UpdateBranches (MailAccount account, string? movedTo = null)
		{
			var entries = ImapInbox.Folders (account);
			var counts = book.FolderUnreadCounts (account.Id);

			if (movedTo != null && !entries.Any (f => f.FullName == movedTo && !f.Attributes.HasFlag (FolderAttributes.NonExistent)))
				throw new InvalidOperationException ($"The server moved the folder to {movedTo}, but the refreshed folder list does not yet contain it.");

			FolderTree.UpdateBranches (account, entries, counts);

			if (location.Account?.Id == account.Id && counts.TryGetValue (location.Folder, out int unread))
				SetFolderTotals (location, unread: unread);

			UpdateFolderHeader ();
			UpdateEmptyButton ();
		}

		/// <summary>
		/// Shows the selected mailbox or smart folder name. Only a real mailbox has folder actions and totals.
		/// </summary>
		void UpdateFolderHeader ()
		{
			bool smart = FolderTree.SelectedSmartFolder != null || FolderTree.SelectedLocation?.Kind == Destination.UnifiedInbox;
			bool outbox = FolderTree.SelectedLocation?.Kind == Destination.Outbox;

			SendEml.IsVisible = !smart && outbox;
			Import.IsVisible = !smart && !outbox;

			// Keep the status text aligned when folder totals don't apply.
			FolderTotals.Opacity = !smart && FolderTree.SelectedLocation != null ? 1 : 0;

			if (FolderTree.SelectedSmartFolder is { } saved)
				Messages.SetFolderHeader (saved.Name, null);
			else if (FolderTree.SelectedLocation is { } target && FolderTree.ContainsLocation (target))
				Messages.SetFolderHeader (FolderTree.FolderLabel (target), FolderTree.FavoriteState (target));
			else
				Messages.SetFolderHeader (null, null);
		}

		void OnFavoriteRequested ()
		{
			if (FolderTree.SelectedLocation == location)
				FolderTree.ToggleFavorite (location);

			// Restore the saved state if the preference write failed.
			UpdateFolderHeader ();
		}

		void UpdateEmptyButton ()
		{
			EmptyFolder.IsVisible = FolderTree.SelectedSmartFolder == null && FolderTree.SelectedLocation == location && CanEmptyFolder (location);
		}

		void UpdateLocalCounts ()
		{
			var folder = !IsRemote && location.Kind != Destination.UnifiedInbox && FolderTree.SelectedLocation == location ? GetLocalFolder (location) : null;

			if (folder != null) {
				folder.Status (StatusItems.Count | StatusItems.Unread);
				SetFolderTotals (location, folder.Count, folder.Unread);

				if (folder.Id != LocalMailbox.Inbox)
					FolderTree.SetUnread (location, folder.Unread);
			}

			FolderTree.SetLocalUnread (folder?.Id == LocalMailbox.Inbox ? folder.Unread : archive!.InboxUnreadCount ());
		}

		/// <summary>
		/// Updates folder-wide status counts only if their mailbox is still selected.
		/// </summary>
		/// <param name="target">Mailbox the counts came from, not a filtered search result.</param>
		/// <param name="total">Message count, or null to leave the displayed total unchanged.</param>
		/// <param name="unread">Unread count, or null to leave the displayed unread count unchanged.</param>
		void SetFolderTotals (Location target, int? total = null, int? unread = null)
		{
			if (FolderTree.SelectedLocation != target)
				return;

			if (total.HasValue)
				FolderTotal.Text = $"Messages: {total.Value:N0}";

			if (unread.HasValue)
				FolderUnread.Text = $"Unread: {unread.Value:N0}";
		}

		LocalFolder GetLocalFolder (Location target)
		{
			if (target.Kind == Destination.UnifiedInbox)
				throw new InvalidOperationException ("Select a source mailbox in the Unified Inbox.");

			return archive!.GetFolder (target.Kind == Destination.Outbox ? LocalMailbox.Outbox : target.LocalId);
		}

		IFolderSource GetFolderSource (Location target, ReaderConnection? reader = null)
		{
			return target is { Kind: Destination.Account, Account.Provider: not MailHost.Pop3 }
				? new ImapFolderSource (target.Account!, target.Folder, book, reader ?? connection, cancellationToken => SearchClientAsync (target, cancellationToken),
					() => Dispatcher.UIThread.InvokeAsync (() => ServicePendingReadAsync (target)))
				: new LocalFolderSource (GetLocalFolder (target));
		}

		IEnumerable<(LocalFolder Folder, string Path)> LocalFolderPaths ()
		{
			var paths = new Dictionary<long, string> ();

			foreach (var folder in FolderActions.ParentsFirst (archive!.GetFolders ())) {
				string name = folder.Id == LocalMailbox.Inbox ? "Inbox" : folder.Name;
				string path = folder.ParentId is long parent ? $"{paths[parent]} › {name}" : name;

				paths.Add (folder.Id, path);

				yield return (folder, path);
			}
		}

		async void OnNewLocalFolder ()
		{
			using var action = ActionTiming.Begin ("MainWindow.NewLocalFolder");

			try {
				var dialog = new NewLocalFolderWindow ();

				dialog.SetParents (LocalFolderPaths (), null);

				if (await dialog.ShowDialog<bool?> (this) != true)
					return;

				var folder = archive!.CreateFolder (dialog.FolderName, dialog.ParentId);

				FolderTree.AddLocalFolder (folder);
				FolderTree.Select (new Location (Destination.Local, Folder: folder.Name, LocalId: folder.Id));
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				await MessageBox.ShowAsync (this, ex.Message, "Cannot create local folder", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		bool CanFileSelected (LocalFolder? target)
		{
			if (search is { Combined: true })
				return target != null && CanTransferSelection && SelectedHitFolders ().All (folder => folder.Account == null && folder.LocalId != target.Id);

			return target != null && FolderTree.SelectedLocation == location && !IsRemote &&
				location.Kind != Destination.Outbox && Messages.SelectedItem is ArchiveRow && location.LocalId != target.Id;
		}

		void UpdateFilingButtons ()
		{
			UpdateConversationButton ();
			UpdateUnsubscribeButtons ();
			Messages.Resources["CanQuickMove"] = CanQuickMove;
			Messages.Resources["CanQuickDelete"] = CanMoveSelection (SpecialFolder.Trash, singleRow: true);
			Messages.Resources["CanQuickArchive"] = CanMoveSelection (SpecialFolder.Archive, singleRow: true);
			ArchiveButton.IsEnabled = CanMoveSelection (SpecialFolder.Archive);
			MoveToButton.IsEnabled = CanTransferSelection && CanMoveFromView;
			ReadToggleButton.IsEnabled = FlagToggleButton.IsEnabled = !movingSelection && !changingFolder && CanMarkSelection;
			JunkButton.IsEnabled = CanFileSelected (junkTarget);
			DeleteButton.IsEnabled = CanMoveSelection (SpecialFolder.Trash);
		}

		async void OnFileSelected (object sender, RoutedEventArgs e)
		{
			if (search is { Combined: true } state && junkTarget != null && CanFileSelected (junkTarget)) {
				var target = junkTarget;
				var groups = SelectedHits ();

				if (Messages.SelectedResult is { } all && await MessageBox.ShowAsync (this, $"Move all {all.Count:N0} messages to Junk?",
					"Move to Junk", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;

				if (search == state && target == junkTarget && CanFileSelected (target))
					FileSearchHits (state, groups, "Move to Junk", new Location (Destination.Local, Folder: target.Name, LocalId: target.Id), true);

				return;
			}

			if (junkTarget != null && CanFileSelected (junkTarget) && Messages.SelectedItem is ArchiveRow row)
				FileLocalMessage (null, row, junkTarget, move: true);
		}

		async void FileLocalMessage (LocalFolder? source, ArchiveRow row, LocalFolder target, bool move)
		{
			try {
				source ??= GetLocalFolder (location);

				if (move)
					source.MoveTo (row.Uid, target);
				else
					source.CopyTo (row.Uid, target);

				if (target.Id != LocalMailbox.Inbox)
					FolderTree.SetUnread (new Location (Destination.Local, Folder: target.Name, LocalId: target.Id), target.UnreadCount);

				UpdateLocalCounts ();
				OnRefreshFolder (this, new RoutedEventArgs ());
			} catch (Exception ex) when (IsConnectionError (ex)) {
				await MessageBox.ShowAsync (this, ex.Message, "Cannot file message", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OnDeleteLocalMessage (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.DeleteLocalMessage");

			var folder = MessageFolder;

			if (Messages.SelectedItem is not IFolderEntry selected || Membership (selected) is not ArchiveRow row)
				return;

			if (await MessageBox.ShowAsync (this, $"Permanently remove “{row.Subject}” from this local folder?", "Delete local message",
				MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			try {
				GetLocalFolder (folder).Delete (row.Uid);
				FolderTree.SetUnread (folder, GetLocalFolder (folder).UnreadCount);
				UpdateLocalCounts ();
				OnRefreshFolder (sender, e);
			} catch (Exception ex) when (IsConnectionError (ex)) {
				await MessageBox.ShowAsync (this, ex.Message, "Cannot delete message", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void SaveExpansion (string key, bool expanded)
		{
			using var action = ActionTiming.Begin ("MainWindow.SaveExpansion");

			try {
				book.SetFolderExpanded (key, expanded);
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = $"Cannot save folder expansion: {ex.Message}";
			}
		}

		bool IsRemote {
			get {
				return location is { Kind: Destination.Account, Account.Provider: not MailHost.Pop3 };
			}
		}

		bool CanSearchImap => IsRemote || location.Kind == Destination.UnifiedInbox;

		void OnFolderSelected (Location? selected)
		{
			if (FolderTree.SelectedSmartFolder != null)
				LeaveSmartFolder ();

			OpenFolder (selected, null);
		}

		void OpenFolder (Location? selected, SavedSearch? saved)
		{
			if (selected != location) {
				MarkDisplayedOnLeave ();
				autoReadTimer.Stop ();
				LeaveSavedSearch ();
				Messages.ResetFilter ();
			}

			UpdateFolderHeader ();
			DeliveryPanel.IsVisible = false;

			if (selected != location || !FolderTotals.IsHitTestVisible) {
				FolderTotal.Text = "Messages: —";
				FolderUnread.Text = "Unread: —";
			}

			FolderTotals.IsHitTestVisible = selected != null;
			EmptyFolder.IsVisible = false;
			ArchiveButton.IsEnabled = JunkButton.IsEnabled = DeleteButton.IsEnabled = false;
			UnsubscribeButton.IsEnabled = UnsubscribeOptions.IsEnabled = false;
			ReplyButton.IsEnabled = ReplyAllButton.IsEnabled = ForwardButton.IsEnabled = false;

			if (archive == null)
				return;

			StopWatching ();
			reading?.Cancel ();

			if (selected == null) {
				summaryStop?.Cancel ();
				Messages.SetSelectableResult (null);
				searchRequest?.Cancel ();

				return;
			}

			var timing = ActionTiming.Start ("folder.open");
			bool refreshing = saved == null && selected == location && search is { Text.Length: 0 } current && current.Target == selected;

			ResetSearch ();
			location = selected;
			bool unified = selected.Kind == Destination.UnifiedInbox;

			ScopePicker.SetUnifiedInbox (unified);
			AcknowledgeTaskbarEnvelope (selected);
			UpdateDeletedVisibilityOption ();
			UpdateEmptyButton ();

			bool showRecipients = selected.Kind == Destination.Outbox || IsDraftFolder (selected) ||
				selected is { Kind: Destination.Local, LocalId: LocalMailbox.Sent or LocalMailbox.Outbox } ||
				selected is { Kind: Destination.Account, Account: { } owner } && (selected.Folder == owner.Sent ||
					(FolderTree.AccountFolderAttributes (selected) & (FolderAttributes.Sent | FolderAttributes.Drafts)) != 0);

			Messages.SetSortFolder (unified ? FolderSortPreference.UnifiedInbox :
				selected is { Kind: Destination.Account, Account: { } account }
				? FolderSortPreference.Account (account, selected.Folder)
				: FolderSortPreference.Local (selected.Kind == Destination.Outbox ? LocalMailbox.Outbox : selected.LocalId), showRecipients);

			Reconnect.IsVisible = selected.Account != null;

			if (selected.Account != null)
				lastAccount = selected.Account;

			if (saved != null) {
				areaBeforeSavedSearch = ScopePicker.Area;
				ScopePicker.Area = saved.Area;
				UpdateSearchHint (saved.Syntax);
				SearchBox.Text = saved.Text;
				Messages.ApplySavedSearch (saved);
			}

			if (unified || IsRemote) {
				Import.IsEnabled = false;

				StartSortedList (saved?.Text ?? string.Empty, timing, submittedSyntax: saved?.Syntax, preserveViewport: refreshing);

				if (unified)
					return;

				try {
					if (book.FolderUnreadCounts (selected.Account!.Id).TryGetValue (selected.Folder, out int unread))
						SetFolderTotals (selected, unread: unread);
				} catch (Exception ex) when (IsMailError (ex)) {
					Status.Text = $"Cannot read saved folder counts: {ex.Message}";
				}

				return;
			}

			try {
				UpdateLocalCounts ();
				LoadPage (timing, saved);
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = ex.Message;
			}
		}

	}
}
