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
		(Location Folder, (Guid Id, long Uid) Message) autoReadTarget;
		AutoReadMode autoReadMode = Preferences.User.AutomaticRead;
		int autoReadSeconds = Preferences.User.AutoReadSeconds;
		bool keepUnreadInFilter = Preferences.User.KeepUnreadInFilter;
		bool RequiresExplicitRead => keepUnreadInFilter && Messages.Filter == FolderFilter.Unread;
		MessageReadProgress? readProgress;
		IFolderEntry? readOnLeave;
		Func<Task>? pendingRead;
		Task queryReaderWork = Task.CompletedTask;
		bool keepReader;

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

		void OnSelect ()
		{
			if (deliveryStop.IsCancellationRequested)
				return;

			DeferPreviews ();
			autoReadTimer.Stop ();

			MessageMenu.Close ();
			MoveToMenu.Close ();

			ShowSubmission ();
			UpdateFilingButtons ();
			UpdateResponseButtons ();

			if (keepReader && Messages.SelectedItem == null)
				return;

			pendingReceipt = null;

			if (readOnLeave != null && (Messages.SelectedItem is not IFolderEntry current || ConversationRow.Key (current) != autoReadTarget.Message))
				MarkDisplayedOnLeave ();

			reading?.Cancel ();
			HideReadProgress ();

			var selected = Messages.SelectedItem;
			var timing = selected is IFolderEntry ? ActionTiming.Start ("message.open") : null;

			if (selected is InboxRow summary) {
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

			var target = location;
			if (IsRemote && search is { Busy: true } active && active.Target == target) {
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
				var content = await source.ReadAsync (selected, stop, timing, progress, connectionReady);
				timing.Mark ("body-ready");

				stop.ThrowIfCancellationRequested ();

				if (!ReferenceEquals (Messages.SelectedItem, selected) &&
					!(selected is InboxRow original && Messages.SelectedItem is InboxRow current && original.Key == current.Key)) {
					timing.Mark ("superseded");
					return;
				}

				if (selected is InboxRow remote)
					content = content with { Headers = content.Headers with { AccountId = remote.Headers.AccountId } };

				pendingReceipt = content.Receipt is { } receipt ? (target, selected, receipt) : null;
				progress.Update ("Rendering message");
				Body.ShowMessage (content, () => OpenAttachmentSourceAsync (source, selected), timing, () => {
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
				location != item.Folder || FolderTree.SelectedLocation != location || Messages.SelectedItem is not IFolderEntry current ||
				ConversationRow.Key (current) != ConversationRow.Key (item.Row))
				return;

			if (!MailWorkspace.IsVisible) {
				pendingReceipt = item;
				return;
			}

			try {
				var policy = Preferences.User.ReadReceipts;
				var request = item.Request;

				if (policy == ReadReceiptPolicy.Never || location.Kind == Destination.Outbox || IsDraftFolder (location))
					return;

				if (IsRemote) {
					var excluded = FolderAttributes.Junk | FolderAttributes.Trash | FolderAttributes.Drafts | FolderAttributes.Sent;

					if ((FolderTree.AccountFolderAttributes (location) & excluded) != 0 || location.Folder == location.Account!.Sent)
						return;
				} else if (location.LocalId == LocalMailbox.Sent || location.LocalId == junkTarget?.Id || location.LocalId == trashTarget?.Id) {
					return;
				}

				var accounts = book.List ();
				var matches = accounts.Where (a => (location.Account == null || location.Account.Id == a.Id) &&
					request.Recipients.Contains (a.EmailAddress ?? a.Login, StringComparer.OrdinalIgnoreCase)).ToArray ();

				if (matches.Length != 1 || !MailboxAddress.TryParse (matches[0].EmailAddress ?? matches[0].Login, out var identity) ||
					accounts.Any (a => string.Equals (a.EmailAddress ?? a.Login, request.Destination.Address, StringComparison.OrdinalIgnoreCase)))
					return;

				var account = matches[0].Id;
				var key = request.MessageId != null ? "mid:" + request.MessageId : "row:" + ConversationRow.Key (current).Id.ToString ("N");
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
				MarkSelection (true, automatic: true, clicked: previous);
		}

		void ScheduleAutoRead ()
		{
			CancelAutoRead ();

			if (!MailWorkspace.IsVisible || !Body.IsDocumentVisible || RequiresExplicitRead || autoReadMode == AutoReadMode.Never || deliveryStop.IsCancellationRequested || FolderTree.SelectedLocation != location ||
				Messages.SelectedResult != null || Messages.SelectedItem is not IFolderEntry { Unread: true } row)
				return;

			autoReadTarget = (location, ConversationRow.Key (row));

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

			if (!Body.IsDocumentVisible || RequiresExplicitRead || deliveryStop.IsCancellationRequested || Messages.SelectedResult != null || Messages.SelectedItem is not IFolderEntry { Unread: true } row ||
				FolderTree.SelectedLocation != location || autoReadTarget != (location, ConversationRow.Key (row)))
				return;

			if (HasMarkableSelection)
				MarkSelection (true, automatic: true);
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
