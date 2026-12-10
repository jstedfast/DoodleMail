// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Windows.Controls;
using System.Windows;
using System.IO;
using System.Windows.Threading;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly DispatcherTimer readTimer = new DispatcherTimer () { Interval = TimeSpan.FromMilliseconds (100) };
		readonly DispatcherTimer autoReadTimer = new DispatcherTimer ();
		(Location Folder, (Guid Id, long Uid) Message) autoReadTarget;
		AutoReadMode autoReadMode = Preferences.User.AutomaticRead;
		int autoReadSeconds = Preferences.User.AutoReadSeconds;
		MessageReadProgress? readProgress;
		Func<Task>? pendingRead;
		bool keepReader;

		void UpdateReadProgress (object? sender, EventArgs e)
		{
			if (readProgress == null || reading?.IsCancellationRequested != false) {
				HideReadProgress ();
				return;
			}

			var state = readProgress.Current;

			ReadLabel.Text = state.Percent is int percent ? $"{state.Label}: {percent}%" : state.Label;
			ReadBar.IsIndeterminate = state.Percent == null;
			ReadBar.Value = state.Percent ?? 0;
		}

		void HideReadProgress ()
		{
			readTimer.Stop ();
			readTimer.Tick -= UpdateReadProgress;
			readProgress = null;
			ReadPanel.Visibility = Visibility.Collapsed;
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
			autoReadTimer.Stop ();

			MessageMenu.IsOpen = false;

			ShowSubmission ();
			UpdateFilingButtons ();
			UpdateResponseButtons ();

			if (keepReader && Messages.SelectedItem == null)
				return;

			reading?.Cancel ();
			HideReadProgress ();

			var selected = Messages.SelectedItem;
			var timing = selected is IFolderEntry ? ActionTiming.Start ("message.open") : null;

			if (selected is InboxRow summary) {
				timing?.Mark ("selected", requested: 1, messageBytes: summary.Size);
				Body.ShowPreview (summary);
			} else if (Messages.SelectedResult is { } result) {
				Body.ShowNotice ($"All {result.Count:N0} messages selected.");
			} else if (Messages.SelectedCount > 1) {
				Body.ShowNotice ($"{Messages.SelectedCount:N0} messages selected.");
			} else if (selected == null) {
				Body.ShowEmpty ();
			} else {
				Body.ShowNotice ("Loading message...");
			}

			if (selected is not IFolderEntry entry)
				return;

			var request = reading = new CancellationTokenSource ();
			var progress = readProgress = new MessageReadProgress ();

			ReadPanel.Visibility = Visibility.Visible;
			UpdateReadProgress (null, EventArgs.Empty);
			readTimer.Tick += UpdateReadProgress;
			readTimer.Interval = TimeSpan.FromMilliseconds (100);
			readTimer.Start ();

			var target = location;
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

		async Task ReadSelectedAsync (Location target, IFolderEntry selected, CancellationTokenSource request, ActionTiming timing, MessageReadProgress progress, Task connectionReady)
		{
			using var context = timing.Activate ();
			var stop = request.Token;

			try {
				stop.ThrowIfCancellationRequested ();

				var source = GetFolderSource (target);
				var content = source is ImapFolderSource remoteSource && search is { Busy: true, Query.IsFiltered: true } active && active.Target == target
					? await remoteSource.ReadDuringSearchAsync ((InboxRow) selected, stop, timing, progress)
					: await source.ReadAsync (selected, stop, timing, progress, connectionReady);
				timing.Mark ("body-ready");

				stop.ThrowIfCancellationRequested ();

				if (!ReferenceEquals (Messages.SelectedItem, selected) &&
					!(selected is InboxRow original && Messages.SelectedItem is InboxRow current && original.Key == current.Key)) {
					timing.Mark ("superseded");
					return;
				}

				if (selected is InboxRow remote)
					content = content with { Headers = content.Headers with { AccountId = remote.Headers.AccountId } };

				Body.ShowMessage (content, () => OpenAttachmentSourceAsync (source, selected), timing);
				progress.Update ("Message loaded", 100);
				UpdateReadProgress (null, EventArgs.Empty);
				readTimer.Interval = TimeSpan.FromMilliseconds (750);
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				timing.Mark ("canceled");
			} catch (Exception ex) when (IsConnectionError (ex)) {
				timing.Mark ("failed");

				if (!stop.IsCancellationRequested)
					Body.ShowNotice ($"Cannot read message: {ex.Message}");
			} finally {
				if (reading == request) {
					reading = null;
					if (progress.Current.Percent != 100)
						HideReadProgress ();
				}

				request.Dispose ();
			}
		}

		void ScheduleAutoRead ()
		{
			autoReadTimer.Stop ();

			if (!Body.IsDocumentVisible || autoReadMode == AutoReadMode.Never || deliveryStop.IsCancellationRequested || FolderTree.SelectedLocation != location ||
				Messages.SelectedResult != null || Messages.SelectedItem is not IFolderEntry { Unread: true } row)
				return;

			autoReadTarget = (location, ConversationRow.Key (row));
			autoReadTimer.Interval = autoReadMode == AutoReadMode.Immediately ? TimeSpan.Zero : TimeSpan.FromSeconds (autoReadSeconds);
			autoReadTimer.Start ();
		}

		void OnAutoRead (object? sender, EventArgs e)
		{
			autoReadTimer.Stop ();

			if (!Body.IsDocumentVisible || deliveryStop.IsCancellationRequested || Messages.SelectedResult != null || Messages.SelectedItem is not IFolderEntry { Unread: true } row ||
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
