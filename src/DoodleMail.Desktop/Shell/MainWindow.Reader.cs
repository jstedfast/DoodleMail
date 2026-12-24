// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;
using MimeKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly DispatcherTimer readTimer = new DispatcherTimer ();
		readonly DispatcherTimer autoReadTimer = new DispatcherTimer ();
		readonly ReaderConnection queryReader = new ReaderConnection ();
		(Location Folder, IFolderEntry Row, ReadReceiptRequest Request)? pendingReceipt;
		(Location Folder, AutoReadTarget Selection) autoReadTarget;
		AutoReadMode autoReadMode = Preferences.User.AutomaticRead;
		int autoReadSeconds = Preferences.User.AutoReadSeconds;
		bool keepUnreadInFilter = Preferences.User.KeepUnreadInFilter;
		bool RequiresExplicitRead => keepUnreadInFilter && Messages.Filter == FolderFilter.Unread;
		MessageReadProgress? readProgress;
		IFolderEntry? readOnLeave;
		Func<Task>? pendingRead;
		Task queryReaderWork = Task.CompletedTask;
		bool keepReader;
		IFolderEntry[] cards = [];
		IFolderEntry? activeCard;
		bool showingRecipient;
		ConversationRow? cardRoot;
		IFolderEntry? searchRoot;
		HashSet<(Guid Id, long Uid)>? searchMatches;
		CancellationTokenSource? loadingContext;
		CancellationTokenSource? refreshingMembers;
		CancellationTokenSource? prefetchStop;

		void PrefetchConversation ()
		{
			if (!IsRemote || activeCard == null || cardRoot == null || cards.Length < 2 || deliveryStop.IsCancellationRequested)
				return;

			prefetchStop?.Cancel ();

			var stop = prefetchStop = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var target = location;
			var members = cards;
			int index = Array.IndexOf (members, activeCard);

			QueueFolderWork (previous => PrepareNeighborsAsync (previous, target, members, index, stop), preview: true);
		}

		async Task PrepareNeighborsAsync (Task previous, Location target, IFolderEntry[] members, int index, CancellationTokenSource stop)
		{
			using var timing = ActionTiming.Begin ("conversation.body-prefetch");
			const int sizeLimit = 4 * 1024 * 1024;
			int remaining = 4;

			try {
				await previous;

				if (index < 0 || target.Account == null || connection.For (target.Account.Id) is not { IsAuthenticated: true } client)
					return;

				for (int distance = 1; distance <= 4; distance++) {
					foreach (int i in new[] { index + distance, index - distance }) {
						if (stop.IsCancellationRequested || location != target || !Body.IsDocumentVisible || remaining == 0)
							return;

						if ((uint) i >= members.Length || members[i] is not InboxRow { Size: <= sizeLimit } row || Body.CardSource (row) != null)
							continue;

						await Task.Run (() => ImapInbox.DownloadAsync (target.Account, client, target.Folder, row.Key, stop.Token, null), stop.Token);
						remaining--;
					}
				}
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			} catch (Exception ex) when (IsConnectionError (ex)) {
				System.Diagnostics.Trace.TraceWarning ("Conversation prefetch stopped ({0}); opening a card will retry.", ex.GetType ().Name);
			} finally {
				if (prefetchStop == stop)
					prefetchStop = null;

				stop.Dispose ();
			}
		}

		async void OnConversationMembersChanged ()
		{
			if (SearchContextSelected)
				return;

			if (!Preferences.User.ShowReaderConversation) {
				if (Body.VisibleCard is { } shown && Messages.SelectedItem is IFolderEntry restored &&
					ConversationRow.Key (shown) != ConversationRow.Key (restored))
					OnSelect ();
				return;
			}

			if (Messages.CollapsedSelection is not { } branch) {
				if (cardRoot == null)
					return;

				refreshingMembers?.Cancel ();

				if (Messages.ConversationIncomplete && ReaderBranchSelected)
					return;

				if (Body.VisibleCard is { } visible && Messages.SelectedItem is IFolderEntry single &&
					ConversationRow.Key (visible) == ConversationRow.Key (single)) {
					cardRoot = null;
					activeCard = null;
					cards = [];
					Body.ForgetExpandedCards ();
					Body.SetConversation (null, null, null, single);

					if (UsesReadTimer)
						ScheduleAutoRead ();
				} else {
					OnSelect ();
				}

				return;
			}

			activeCard ??= Body.VisibleCard;

			if (activeCard == null) {
				OnSelect ();
				return;
			}

			refreshingMembers?.Cancel ();

			using var stop = refreshingMembers = new CancellationTokenSource ();

			try {
				var members = await Messages.ReadConversationAsync (branch, stop.Token);

				if (stop.IsCancellationRequested || Messages.CollapsedSelection is not { } current ||
					ConversationRow.Key (current.Message) != ConversationRow.Key (branch.Message) || activeCard == null)
					return;

				var selected = Array.Find (members, m => ConversationRow.Key (m) == ConversationRow.Key (activeCard));

				if (Messages.ConversationIncomplete && (selected == null ||
					cards.Select (ConversationRow.Key).Except (members.Select (ConversationRow.Key)).Any ()))
					return;

				bool newTimedMembers = UsesReadTimer && (cardRoot == null || ConversationRow.Key (cardRoot.Message) != ConversationRow.Key (branch.Message) ||
					members.ExceptBy (cards.Select (ConversationRow.Key), ConversationRow.Key).Any ());

				cardRoot = branch;
				cards = members;

				if (selected == null) {
					OpenConversationCard (cards[0]);
				} else {
					activeCard = selected;
					ShowReaderCards ();

					if (newTimedMembers && (!autoReadTimer.IsEnabled || autoReadTarget != (location, ReadTarget (selected))))
						ScheduleAutoRead ();
				}
			} catch (OperationCanceledException) when (stop.IsCancellationRequested || !ReferenceEquals (Messages.CollapsedSelection, branch)) {
			} catch (Exception ex) when (IsConnectionError (ex)) {
				if (!stop.IsCancellationRequested)
					Status.Text = $"Cannot update conversation: {ex.Message}";
			} finally {
				if (refreshingMembers == stop)
					refreshingMembers = null;
			}
		}

		bool ReaderBranchSelected => cardRoot != null && Messages.SelectedItem is IFolderEntry current &&
			ConversationRow.Key (current) == ConversationRow.Key (cardRoot.Message);

		bool SearchContextSelected => searchRoot != null && Messages.SelectedItem is IFolderEntry current &&
			ConversationRow.Key (current) == ConversationRow.Key (searchRoot);

		IFolderEntry? ReaderEntry => ReaderBranchSelected || SearchContextSelected ? activeCard : Messages.SelectedItem as IFolderEntry;

		Location ReaderFolder => (ReaderEntry as SearchHit)?.Folder ?? location;

		bool UsesReadTimer => autoReadMode is AutoReadMode.AfterDelay or AutoReadMode.Immediately;

		bool CanAutoRead => MailWorkspace.IsVisible && Body.IsDocumentVisible && !RequiresExplicitRead && autoReadMode != AutoReadMode.Never &&
			!deliveryStop.IsCancellationRequested && FolderTree.SelectedLocation == location && Messages.SelectedResult == null;

		AutoReadTarget ReadTarget (IFolderEntry displayed)
		{
			var branch = UsesReadTimer && ReaderBranchSelected && Preferences.User.ShowReaderConversation ? Messages.CollapsedSelection : null;

			return new AutoReadTarget (ConversationRow.Key (branch?.Message ?? displayed), branch != null);
		}

		void UpdateReadProgress (object? sender, EventArgs e)
		{
			if (readProgress == null || reading?.IsCancellationRequested == true) {
				HideReadProgress ();
				return;
			}

			var state = readProgress.Current;

			ToolTip.SetTip (ReadPanel, state.Percent is int percent ? $"{state.Label}: {percent}%" : state.Label);
			AutomationProperties.SetName (ReadBar, state.Label);
			ReadBar.IsIndeterminate = state.Percent == null;
			ReadBar.Value = state.Percent ?? 0;

			if (!ReadPanel.IsVisible) {
				ReadPanel.IsVisible = true;
				readTimer.Interval = TimeSpan.FromMilliseconds (100);
			}
		}

		void HideReadProgress ()
		{
			readTimer.Stop ();
			readTimer.Tick -= UpdateReadProgress;
			readProgress = null;
			ReadPanel.IsVisible = false;
		}

		async Task ServicePendingReadAsync (Location target)
		{
			while (Equals (location, target) && pendingRead is { } service) {
				pendingRead = null;
				await service ();
			}
		}

		async void OnSelect ()
		{
			if (deliveryStop.IsCancellationRequested)
				return;

			var branch = Preferences.User.ShowReaderConversation ? Messages.CollapsedSelection : null;
			bool sameBranch = branch != null && cardRoot != null && ConversationRow.Key (cardRoot.Message) == ConversationRow.Key (branch.Message);

			if (sameBranch && activeCard != null && Body.IsDocumentVisible) {
				OnConversationMembersChanged ();
				return;
			}

			DeferPreviews ();
			autoReadTimer.Stop ();

			MessageMenu.Close ();
			MoveToMenu.Close ();
			MailActions.CloseOverflow ();

			ShowSubmission ();
			UpdateFilingButtons ();
			UpdateResponseButtons ();

			if (keepReader && Messages.SelectedItem == null)
				return;

			var previousCard = activeCard;
			CancelSearchContext ();
			searchRoot = null;
			searchMatches = null;
			Body.SetSearchContext (search is { Text.Length: > 0 } && Messages.SelectedItem is IFolderEntry ? "Show conversation" : null);
			refreshingMembers?.Cancel ();
			cardRoot = branch;
			activeCard = null;
			cards = [];

			if (!sameBranch) {
				prefetchStop?.Cancel ();
				Body.ForgetExpandedCards ();
			}

			Body.SetConversation (null, null, null, branch == null ? Messages.SelectedItem as IFolderEntry : null);

			if (branch != null) {
				using var load = new CancellationTokenSource ();

				if (!sameBranch && readOnLeave != null && ConversationRow.Key (readOnLeave) != ConversationRow.Key (branch.Message))
					MarkDisplayedOnLeave ();

				pendingReceipt = null;
				reading?.Cancel ();
				HideReadProgress ();
				reading = load;

				Body.ShowNotice ("Loading conversation...");

				try {
					var members = await Messages.ReadConversationAsync (branch, load.Token);

					if (load.IsCancellationRequested || Messages.CollapsedSelection is not { } current || ConversationRow.Key (current.Message) != ConversationRow.Key (branch.Message))
						return;

					cards = members;

					var selectedCard = sameBranch && previousCard != null ? Array.Find (cards, m => ConversationRow.Key (m) == ConversationRow.Key (previousCard)) : null;

					OpenConversationCard (selectedCard ?? cards[0]);
				} catch (OperationCanceledException) {
					if (!load.IsCancellationRequested && ReferenceEquals (Messages.CollapsedSelection, branch))
						Body.ShowNotice ("Conversation loading was canceled.");
				} catch (Exception ex) when (IsConnectionError (ex)) {
					if (!load.IsCancellationRequested)
						Body.ShowNotice ($"Cannot read conversation: {ex.Message}");
				} finally {
					if (reading == load)
						reading = null;
				}

				return;
			}

			ReadEntry (Messages.SelectedItem);
		}

		void OpenConversationCard (IFolderEntry entry)
		{
			if (!ReaderBranchSelected && !SearchContextSelected)
				return;

			var key = ConversationRow.Key (entry);
			var member = Array.Find (cards, card => ConversationRow.Key (card) == key);

			if (member == null)
				return;

			activeCard = member;

			if (!Body.IsDocumentVisible)
				Body.ShowNotice ("Loading message...");

			ShowReaderCards ();
			ReadEntry (member);
		}

		void ShowReaderCards ()
		{
			int index = Array.IndexOf (cards, activeCard);
			var before = cards.Take (index);
			var after = cards.Skip (index + 1);
			string subject = (searchRoot ?? (IFolderEntry) cardRoot!.Message).Subject;

			if (Preferences.User.ReaderNewestOnTop)
				Body.SetConversation (subject, before, after, activeCard, searchMatches);
			else
				Body.SetConversation (subject, after.Reverse (), before.Reverse (), activeCard, searchMatches);
		}

		void ApplyReaderConversation ()
		{
			if (SearchContextSelected) {
				ShowReaderCards ();
				return;
			}

			if (Messages.CollapsedSelection == null)
				return;

			if (Preferences.User.ShowReaderConversation && activeCard != null)
				ShowReaderCards ();
			else
				OnSelect ();
		}

		void UpdateLocalCardReadState (HashSet<long> uids, bool unread)
		{
			if (cardRoot == null && searchRoot == null || activeCard == null)
				return;

			bool changed = false;

			for (int i = 0; i < cards.Length; i++) {
				if (cards[i] is not ArchiveRow row || row.Unread == unread || !uids.Contains (row.Uid))
					continue;

				var replacement = row with { Unread = unread };

				cards[i] = replacement;

				if (ReferenceEquals (row, activeCard))
					activeCard = replacement;

				changed = true;
			}

			if (changed)
				ShowReaderCards ();
		}

		async void OnRecipientSelected (Guid? accountId, MailboxAddress mailbox)
		{
			if (showingRecipient)
				return;

			showingRecipient = true;
			try {
				var recipient = await Task.Run (() => RecipientContact.Find (book, accountId, mailbox));

				if (!IsVisible)
					return;

				var dialog = new ContactDetailsWindow (book, recipient);

				if (await dialog.ShowDialog<ContactAddress?> (this) is { } address)
					ComposeToContact (recipient.Account, [address]);
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex) || ex is NotSupportedException) {
				if (IsVisible)
					await MessageBox.ShowAsync (this, "Cannot open contact details: " + ex.Message, "Contact details");
			} finally {
				showingRecipient = false;
			}
		}

		void ReadEntry (object? selected)
		{
			prefetchStop?.Cancel ();
			autoReadTimer.Stop ();
			pendingReceipt = null;

			if (readOnLeave != null && (selected is not IFolderEntry current || ConversationRow.Key (current) != autoReadTarget.Selection.Key))
				MarkDisplayedOnLeave ();

			reading?.Cancel ();
			HideReadProgress ();

			var timing = selected is IFolderEntry ? ActionTiming.Start ("message.open") : null;

			if (selected is IFolderEntry display && Membership (display) is InboxRow summary) {
				timing?.Mark ("selected", requested: 1, messageBytes: summary.Size);
				Body.BeginMessageLoad (summary);
			} else if (Messages.SelectedResult is { } result) {
				Body.ShowNotice ($"All {result.Count:N0} messages selected.");
			} else if (Messages.SelectedCount > 1) {
				Body.ShowNotice ($"{Messages.SelectedCount:N0} messages selected.");
			} else if (selected == null) {
				Body.ShowEmpty ();
			} else if (selected is IFolderEntry) {
				Body.BeginMessageLoad (null);
			} else {
				Body.ShowNotice ("Loading message...");
			}

			if (selected is not IFolderEntry entry)
				return;

			var request = reading = new CancellationTokenSource ();
			var progress = readProgress = new MessageReadProgress ();

			readTimer.Tick += UpdateReadProgress;
			readTimer.Interval = TimeSpan.FromMilliseconds (300);
			readTimer.Start ();

			var target = entry is SearchHit hit ? hit.Folder : location;

			if (entry is SearchHit || IsRemote && search is { Busy: true } active && active.Target == target) {
				var previous = queryReaderWork;
				var independent = ReadSelectedAsync (target, entry, request, timing!, progress, previous, queryReader);

				// Cache hits and canceled waiters may finish before the previous download.
				// Keep the entire chain until it is safe to reuse or dispose the client.
				queryReaderWork = previous.IsCompletedSuccessfully ? independent : Task.WhenAll (previous, independent);
				return;
			}

			// Start the cache read now. If it misses, either the current queue owner or the queued
			// reader can grant the same task access to IMAP without fetching the body twice.
			var connectionReady = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var read = ReadSelectedAsync (target, entry, request, timing!, progress, connectionReady.Task);
			Func<Task> service = () => {
				connectionReady.TrySetResult ();
				return read;
			};

			pendingRead = service;

			QueueFolderWork (async previous => {
				await previous;

				try {
					await service ();
				} finally {
					if (pendingRead == service)
						pendingRead = null;
				}
			});
		}

		async Task ReadSelectedAsync (Location target, IFolderEntry selected, CancellationTokenSource request, ActionTiming timing, MessageReadProgress progress,
			Task connectionReady, ReaderConnection? reader = null)
		{
			using var context = timing.Activate ();
			var stop = request.Token;
			bool handedToReader = false;

			try {
				stop.ThrowIfCancellationRequested ();

				var source = GetFolderSource (target, reader);
				var row = Membership (selected);
				var content = await source.ReadAsync (row, stop, timing, progress, connectionReady);
				timing.Mark ("body-ready");

				stop.ThrowIfCancellationRequested ();

				if (ReaderEntry is not { } current || ConversationRow.Key (current) != ConversationRow.Key (selected)) {
					timing.Mark ("superseded");
					return;
				}

				var messageKey = row is InboxRow remote ? remote.Key : ((ArchiveRow) row).EmailId;

				content = content with { Headers = content.Headers with { AccountId = (row as InboxRow)?.Headers.AccountId, MessageKey = messageKey } };

				if (row is InboxRow)
					App.Current.MessageCached (messageKey);

				pendingReceipt = content.Receipt is { } receipt ? (target, selected, receipt) : null;
				progress.Update ("Rendering message");
				Body.ShowMessage (content, () => OpenAttachmentSourceAsync (source, row), timing, () => {
					if (readProgress == progress)
						HideReadProgress ();
				});

				handedToReader = true;
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				timing.Mark ("canceled");
			} catch (Exception ex) when (IsConnectionError (ex)) {
				timing.Mark ("failed");

				if (!stop.IsCancellationRequested)
					Body.ShowNotice ($"Cannot read message: {ex.Message}");
			} finally {
				if (reading == request) {
					reading = null;

					if (!handedToReader)
						HideReadProgress ();
				}

				request.Dispose ();
			}
		}

		void OnReceiptDocumentShown ()
		{
			var pending = pendingReceipt;

			pendingReceipt = null;

			// Leave the browser's load callback before opening a modal consent prompt.
			if (pending is { } item)
				Dispatcher.UIThread.Post (() => ProcessReadReceipt (item));
		}

		async void ProcessReadReceipt ((Location Folder, IFolderEntry Row, ReadReceiptRequest Request) item)
		{
			if (archive == null || !Body.IsVisible || !Body.IsDocumentVisible || deliveryStop.IsCancellationRequested ||
				ReaderFolder != item.Folder || FolderTree.SelectedLocation != location || ReaderEntry is not { } current ||
				ConversationRow.Key (current) != ConversationRow.Key (item.Row))
				return;

			if (!MailWorkspace.IsVisible) {
				pendingReceipt = item;
				return;
			}

			try {
				var policy = Preferences.User.ReadReceipts;
				var request = item.Request;
				var folder = item.Folder;

				if (policy == ReadReceiptPolicy.Never || folder.Kind == Destination.Outbox || IsDraftFolder (folder))
					return;

				if (folder is { Kind: Destination.Account, Account.Provider: not MailHost.Pop3 }) {
					var excluded = FolderAttributes.Junk | FolderAttributes.Trash | FolderAttributes.Drafts | FolderAttributes.Sent;

					if ((FolderTree.AccountFolderAttributes (folder) & excluded) != 0 || folder.Folder == folder.Account.Sent)
						return;
				} else if (folder.LocalId == LocalMailbox.Sent || folder.LocalId == junkTarget?.Id || folder.LocalId == trashTarget?.Id) {
					return;
				}

				var accounts = book.List ();
				var matches = accounts.Where (a => (folder.Account == null || folder.Account.Id == a.Id) &&
					request.Recipients.Contains (a.EmailAddress ?? a.Login, StringComparer.OrdinalIgnoreCase)).ToArray ();

				if (matches.Length != 1 || !MailboxAddress.TryParse (matches[0].EmailAddress ?? matches[0].Login, out var identity) ||
					accounts.Any (a => string.Equals (a.EmailAddress ?? a.Login, request.Destination.Address, StringComparison.OrdinalIgnoreCase)))
					return;

				var account = matches[0].Id;
				var key = request.MessageId != null ? "mid:" + request.MessageId : "row:" + ConversationRow.Key (Membership (current)).Id.ToString ("N");
				bool confirm = policy == ReadReceiptPolicy.Ask || !request.MatchesReturnPath;

				if (archive.HasReadReceiptDecision (account, key))
					return;

				if (confirm && await MessageBox.ShowAsync (this, $"Send a read receipt from {identity.Address} to {request.Destination.Address}?",
					"Read receipt", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) {
					archive.DecideReadReceipt (account, key, null);
					return;
				}

				using var message = request.CreateResponse (identity, confirm);
				using var bytes = new MemoryStream ();

				message.WriteTo (bytes);
				bytes.Position = 0;
				archive.DecideReadReceipt (account, key, bytes);
			} catch (Exception ex) when (IsMailError (ex) || ex is InvalidOperationException) {
				Status.Text = "Could not process the read receipt: " + ex.Message;
			}
		}

		void CancelAutoRead ()
		{
			autoReadTimer.Stop ();
			readOnLeave = null;
		}

		void MarkDisplayedOnLeave ()
		{
			var previous = readOnLeave;

			readOnLeave = null;

			// Capture the old membership, never the incoming selection or its ranges.
			if (previous is { Unread: true } && !RequiresExplicitRead && autoReadTarget.Folder == location && !deliveryStop.IsCancellationRequested)
				MarkSelection (true, automatic: true, explicitRows: [previous]);
		}

		void ScheduleAutoRead ()
		{
			CancelAutoRead ();

			if (!CanAutoRead || ReaderEntry is not { } row)
				return;

			var target = ReadTarget (row);

			if (!target.UnreadMembers (row, cards).Any ())
				return;

			autoReadTarget = (location, target);

			if (autoReadMode == AutoReadMode.OnSelectionChange) {
				readOnLeave = row;
				return;
			}

			autoReadTimer.Interval = autoReadMode == AutoReadMode.Immediately ? TimeSpan.Zero : TimeSpan.FromSeconds (autoReadSeconds);
			autoReadTimer.Start ();
		}

		void OnAutoRead (object? sender, EventArgs e)
		{
			autoReadTimer.Stop ();

			if (!CanAutoRead || !UsesReadTimer || !HasMarkableSelection || ReaderEntry is not { } row)
				return;

			var target = ReadTarget (row);

			if (autoReadTarget != (location, target))
				return;

			var unread = target.UnreadMembers (row, cards).ToArray ();

			if (unread.Length > 0)
				MarkSelection (true, automatic: true, explicitRows: unread);
		}

		/// <summary>
		/// Captures a local-only source for checking a sender's BIMI eligibility off the UI thread.
		/// </summary>
		/// <remarks>
		/// Opening the stream never borrows the IMAP client or downloads content. A missing body is
		/// a cache miss, not permission to fetch it. The caller must dispose the returned stream.
		/// </remarks>
		/// <param name="accountId">The IMAP account ID, or null for the local archive.</param>
		/// <param name="key">IMAP membership key or immutable archive message ID.</param>
		/// <returns>A stream factory, or null if the account is no longer available.</returns>
		internal Func<Stream>? CachedSenderSource (Guid? accountId, Guid key)
		{
			if (accountId == null)
				return archive is { } store ? () => store.OpenMessage (key) : null;

			var account = notificationAccounts.FirstOrDefault (candidate => candidate.Id == accountId);

			return account == null ? null : () => ImapInbox.OpenCachedContent (account, key);
		}

		/// <summary>
		/// Reopens the original MIME content for the captured entry, not the current selection.
		/// </summary>
		/// <returns>A stream owned by the caller, which must dispose it after reading.</returns>
		Task<Stream> OpenAttachmentSourceAsync (IFolderSource source, IFolderEntry selected)
		{
			var opened = new TaskCompletionSource<Stream> (TaskCreationOptions.RunContinuationsAsynchronously);

			QueueFolderWork (async previous => {
				try {
					await previous;

					var stream = await Task.Run (() => source.OpenContent (selected));
					opened.SetResult (stream);
				} catch (Exception ex) {
					opened.SetException (ex);
				}
			});

			return opened.Task;
		}
	}
}
