// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		bool unsubscribing;

		static bool HasListCache (FolderSearch state)
		{
			return state.ListCache != null && state.DownloadWindow == state.ObservedWindow &&
				state.Removals.Epoch?.RemovalRevision == state.Removals.Revision;
		}

		void UpdateUnsubscribeButtons ()
		{
			var command = Body.Unsubscribe;
			bool enabled = !unsubscribing && command != null && ReaderEntry != null &&
				search?.Target == location && FolderTree.SelectedLocation == location;
			bool ready = search is { Combined: false } state && (!IsRemote || HasListCache (state));

			UnsubscribeButton.IsEnabled = UnsubscribeOptions.IsEnabled = enabled;
			UnsubscribeMessage.IsEnabled = enabled && command?.OneClick != null && CanMoveSelection (SpecialFolder.Trash, singleRow: true);
			UnsubscribeList.IsEnabled = UnsubscribeMessage.IsEnabled && ready;
			UnsubscribeList.IsVisible = command?.ListId != null || command?.CleanupUri != null;
			ToolTip.SetTip (UnsubscribeList, ready ? "Delete all messages from this list in the current folder" :
				"Available after mailing list headers have synced for the entire folder");

			if (!UnsubscribeOptions.IsEnabled)
				UnsubscribeOptions.Flyout?.Hide ();
		}

		bool IsUnsubscribeTarget (FolderSearch state, Func<Task<Stream>> source, IFolderEntry row)
		{
			return search == state && location == state.Target && FolderTree.SelectedLocation == location &&
				Body.OriginalSource == source && ReaderEntry is { } current && ConversationRow.Key (current) == ConversationRow.Key (row);
		}

		async Task OfferManualUnsubscribeAsync (ListUnsubscribe command)
		{
			bool mail = command.Manual.StartsWith ("mailto:", StringComparison.OrdinalIgnoreCase);
			string action = mail ? "Open a message to review and send the unsubscribe request?" :
				$"Open {new Uri (command.Manual).IdnHost} in your browser to finish unsubscribing?";
			string reason = command.OneClick == null ? "This list requires another step." : "Doodle Mail could not verify one-click unsubscribe.";

			if (await MessageBox.ShowAsync (this, $"{reason}\n\n{action}\n\nExisting messages will not be deleted.",
				"Unsubscribe", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
				OnReaderLink (command.Manual);
		}

		Task<List<UniqueId>> FindLocalListMessagesAsync (Location target, ListUnsubscribe command, CancellationToken stop)
		{
			var result = new TaskCompletionSource<List<UniqueId>> (TaskCreationOptions.RunContinuationsAsynchronously);

			QueueFolderWork (async previous => {
				try {
					await previous;

					stop.ThrowIfCancellationRequested ();

					result.SetResult (await ListCleanup.FindAsync (GetLocalFolder (target), command, stop));
				} catch (Exception ex) {
					result.SetException (ex);
				}
			});

			return result.Task;
		}

		async Task<List<UniqueId>?> ConfirmListCleanupAsync (FolderSearch state, Func<Task<Stream>> source, IFolderEntry row,
			UniqueId uid, ListUnsubscribe command, CancellationToken stop)
		{
			var target = state.Target;
			var folder = IsRemote ? target.Folder : GetLocalFolder (target).FullName;
			List<UniqueId> ids;

			Status.Text = "Counting mailing list messages in this folder...";

			if (IsRemote) {
				if (!HasListCache (state) || state.ListCache is not { } cache)
					throw new MailboxPositionsChangedException ();

				ids = await Task.Run (() => ImapInbox.FindCachedList (target.Account!, folder, cache.Folder, cache.Candidates, command, stop), stop);

				if (stop.IsCancellationRequested || !IsUnsubscribeTarget (state, source, row))
					return null;

				if (!HasListCache (state) || state.ListCache != cache)
					throw new MailboxPositionsChangedException ();
			} else {
				ids = await FindLocalListMessagesAsync (target, command, stop);
			}

			if (!IsUnsubscribeTarget (state, source, row) || stop.IsCancellationRequested)
				return null;

			if (!ids.Any (id => id.Validity == uid.Validity && id.Id == uid.Id))
				throw new InvalidOperationException ("The folder search could not confirm this message. Refresh the folder and try again.");

			string list = command.ListId ?? $"the list at {command.OneClick!.IdnHost}";
			string match = command.ListId == null ? "Only messages without a List-Id and with the exact same unsubscribe link are included.\n\n" : "";
			string question = $"Unsubscribe from {list} and delete {ids.Count:N0} {(ids.Count == 1 ? "message" : "messages")} in \"{folder}\"?\n\n{match}" +
				"This includes matches hidden by the current search or filter. Other folders will not be searched.";
			var answer = await MessageBox.ShowAsync (this, question, "Unsubscribe and delete", MessageBoxButton.YesNo,
				MessageBoxImage.Question, MessageBoxResult.No);

			return answer == MessageBoxResult.Yes ? ids : null;
		}

		async void OnUnsubscribe (object? sender, RoutedEventArgs e)
		{
			bool cleanup = sender == UnsubscribeMessage || sender == UnsubscribeList;

			if (!UnsubscribeButton.IsEnabled || cleanup && !UnsubscribeMessage.IsEnabled || sender == UnsubscribeList && !UnsubscribeList.IsEnabled ||
				Body.Unsubscribe is not { } command ||
				search is not { } state || Body.OriginalSource is not { } source || ReaderEntry is not { } row ||
				!IsUnsubscribeTarget (state, source, row))
				return;

			var stop = deliveryStop.Token;
			var target = (row as SearchHit)?.Folder ?? state.Target;
			List<UniqueId>? ids = null;
			string problem = "Could not check the mailing list signature";
			bool posting = false;

			unsubscribing = true;
			UpdateUnsubscribeButtons ();

			try {
				if (command.OneClick == null) {
					await OfferManualUnsubscribeAsync (command);
					return;
				}

				OneClickUnsubscribe? verified;

				Status.Text = "Checking the mailing list signature...";
				using (var stream = await source ())
					verified = await Task.Run (() => OneClickUnsubscribe.VerifyAsync (command, stream, new DkimDnsResolver (), stop), stop);

				if (!IsUnsubscribeTarget (state, source, row) || stop.IsCancellationRequested)
					return;

				if (verified == null) {
					await OfferManualUnsubscribeAsync (command);
					return;
				}

				if (cleanup) {
					problem = "Could not prepare the message deletion";

					if (!CanMoveSelection (SpecialFolder.Trash, singleRow: true))
						throw new InvalidOperationException ("Deletion is not available in this folder.");

					var entry = Membership (row);
					var uid = entry is InboxRow inbox ? inbox.Uid : new UniqueId (GetLocalFolder (target).UidValidity, checked ((uint) ((ArchiveRow) entry).Uid));

					if (!uid.IsValid || uid.Validity == 0)
						throw new InvalidOperationException ("Refresh the folder before deleting this message.");

					if (sender == UnsubscribeList) {
						problem = "Could not count mailing list messages in this folder";
						ids = await ConfirmListCleanupAsync (state, source, row, uid, command, stop);
						if (ids == null)
							return;
					} else {
						ids = [uid];
					}

					if (!IsUnsubscribeTarget (state, source, row) || !CanMoveSelection (SpecialFolder.Trash, singleRow: true))
						return;
				}

				stop.ThrowIfCancellationRequested ();

				Status.Text = "Sending unsubscribe request...";
				posting = true;

				await verified.PostAsync (RemoteImageDownload.Client, stop);

				if (stop.IsCancellationRequested)
					return;

				if (ids != null && (!IsUnsubscribeTarget (state, source, row) || !CanMoveSelection (SpecialFolder.Trash, singleRow: true))) {
					await MessageBox.ShowAsync (this, "The list accepted the unsubscribe request. The folder or selection changed, so no messages were deleted.", "Unsubscribe");
					return;
				}

				ShowActionConfirmation ("Unsubscribe request accepted.");

				if (ids != null)
					MoveSelection (SpecialFolder.Trash, row, ids);
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or FolderNotFoundException) {
				if (!posting && !IsUnsubscribeTarget (state, source, row))
					return;

				problem = posting ? "The list did not confirm the unsubscribe request." :
					$"{problem}: {(ex is IOException ? ex.GetBaseException ().Message : ex.Message)}\n\nNo unsubscribe request was sent.";

				await MessageBox.ShowAsync (this, $"{problem}\n\nNo messages were deleted.", "Unsubscribe", MessageBoxButton.OK, MessageBoxImage.Error);
			} finally {
				unsubscribing = false;
				UpdateUnsubscribeButtons ();

				if (search == state && !movingSelection && !stop.IsCancellationRequested)
					Status.Text = FolderListStatus (state);
			}
		}
	}
}
