// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Interactivity;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		bool movingSelection;

		bool CanMoveSelection (SpecialFolder role, bool singleRow = false)
		{
			if (singleRow ? !CanQuickMove : movingSelection || emptyingFolder != null || changingFolder || !CanMarkSelection || !CanMoveFromView)
				return false;

			if (search is { Combined: true })
				return SearchHitsReady && (singleRow || SelectedHitFolders ().Any (folder => CanMoveHit (folder, role)));

			if (!IsRemote)
				return (role == SpecialFolder.Trash ? trashTarget : archiveTarget) is { } local && GetLocalFolder (location).Id != local.Id;

			if (search?.Server is not { } server || !ReferenceEquals (Messages.SelectableResult, server))
				return false;

			var attributes = FolderTree.AccountFolderAttributes (location);

			if (role == SpecialFolder.Trash)
				return !attributes.HasFlag (FolderAttributes.Trash);

			if (location.Account!.Archive is { } configured)
				return location.Folder != configured;

			return !attributes.HasFlag (FolderAttributes.Archive) && !(attributes.HasFlag (FolderAttributes.All) &&
				connection.For (location.Account.Id)?.Capabilities.Contains (ImapCapability.GMailExt1) == true);
		}

		bool CanMoveHit (Location folder, SpecialFolder role)
		{
			if (folder.Account == null)
				return (role == SpecialFolder.Trash ? trashTarget : archiveTarget) is { } local && folder.LocalId != local.Id;

			var attributes = FolderTree.AccountFolderAttributes (folder);

			if (role == SpecialFolder.Trash)
				return !attributes.HasFlag (FolderAttributes.Trash);

			if (folder.Account.Archive is { } configured)
				return folder.Folder != configured;

			return !attributes.HasFlag (FolderAttributes.Archive) && !(attributes.HasFlag (FolderAttributes.All) && folder.Account.Provider == MailHost.Gmail);
		}

		void OnTrashSelection (object sender, RoutedEventArgs e)
		{
			MoveSelection (SpecialFolder.Trash);
		}

		void OnArchiveSelection (object sender, RoutedEventArgs e)
		{
			MoveSelection (SpecialFolder.Archive);
		}

		/// <summary>
		/// Resolves the captured rows or result ranges to UIDs in the source folder.
		/// </summary>
		/// <remarks>
		/// Range endpoints are positions in the original result, not live IMAP sequence numbers.
		/// If any range is incomplete, the move stops before sending its first batch.
		/// </remarks>
		static async Task<List<UniqueId>> ResolveMoveUidsAsync (IMailFolder folder, FolderResult? result,
			(int Start, int End)[] ranges, IFolderEntry[] rows, CancellationToken cancellationToken)
		{
			if (result == null)
				return rows.Select (row => row is InboxRow inbox ? inbox.Uid : new UniqueId (folder.UidValidity, checked ((uint) ((ArchiveRow) row).Uid))).ToList ();

			var ids = new List<UniqueId> ();

			foreach (var (start, length) in SelectionBatches (ranges, 200)) {
				var batch = result.ReadUidsAsync is { } resolve ? await resolve (folder, start, length, cancellationToken) :
					await result.ReadKnownUidsAsync! (start, length, cancellationToken);

				if (batch.Count != length)
					throw new InvalidOperationException ("Some selected messages cannot be identified. Refresh the folder before moving them.");

				ids.AddRange (batch);
			}

			return ids;
		}

		/// <summary>
		/// Applies a move on the queue's IMAP connection and updates cached source memberships as each batch is confirmed.
		/// </summary>
		/// <remarks>
		/// A null destination means flag-only deletion: the memberships remain in the source folder.
		/// Cancellation does not undo earlier batches, and an uncertain move is not retried here.
		/// </remarks>
		async Task MoveRemoteUidsAsync (Location target, ImapClient client, IMailFolder folder, IMailFolder? destination, List<UniqueId> ids, CancellationToken cancellationToken)
		{
			try {
				await FolderActions.MoveSelectionAsync (folder, destination, ids, cancellationToken, batch =>
					Task.Run (() => ImapInbox.UpdateDeletedBatchAsync (target.Account!, client, folder.FullName, batch, destination != null, cancellationToken), cancellationToken));
			} finally {
				// Earlier batches may have moved even when the last command failed.
				acknowledgedFolders.Add (target);

				if (destination != null)
					acknowledgedFolders.Add (target with { Folder = destination.FullName });
			}
		}

		/// <summary>
		/// Previews removal of resident rows for a move, strikes them through for flag-only deletion, or clears the preview with null.
		/// The preview changes neither cached flags nor folder counts.
		/// </summary>
		static void SetMovePreview (InboxRow[] rows, bool? move)
		{
			foreach (var row in rows)
				row.PendingMove = move;
		}

		async void MoveSelection (SpecialFolder role, IFolderEntry? clicked = null, List<UniqueId>? unsubscribeIds = null)
		{
			if (!CanMoveSelection (role, singleRow: clicked != null))
				return;

			bool archiving = role == SpecialFolder.Archive;
			var localDestination = archiving ? archiveTarget : trashTarget;
			string verb = archiving ? "Archive" : "Delete";
			var result = clicked == null ? Messages.SelectedResult : null;
			var ranges = clicked == null ? Messages.SelectedRanges : [];
			var target = location;
			var state = search;

			if (state is { Combined: true }) {
				var hits = SelectedHits (clicked is SearchHit hit ? [hit] : null);
				var movable = hits.Where (item => CanMoveHit (item.Folder, role)).ToArray ();

				if (movable.Length == 0) {
					Status.Text = $"The selected messages are already in {role}.";
					return;
				}

				if (clicked == null && result != null && await MessageBox.ShowAsync (this, $"{verb} {movable.Sum (group => group.Count):N0} messages across folders?",
					$"{verb} messages", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;

				if (search == state && SearchHitsReady && !movingSelection)
					FileSearchHits (state, movable, verb, null, true, role: role);

				return;
			}

			if (ranges.Length > 0)
				result = Messages.SelectableResult;
			else if (result != null)
				ranges = [(0, result.Count)];

			IFolderEntry[] rows = clicked != null ? [clicked] : result == null ? Messages.CaptureSelectedMessages () : [];
			List<UniqueId>? replies = result == null && unsubscribeIds == null ? Messages.CaptureCollapsedReplies (clicked) : [];
			var stop = deliveryStop.Token;
			bool remote = IsRemote;

			if (replies == null) {
				Status.Text = $"Cannot {verb.ToLowerInvariant ()} an incomplete conversation. Wait for conversations to finish loading or refresh the folder.";
				return;
			}

			if (clicked == null && Messages.SelectedResult != null && await MessageBox.ShowAsync (this, $"{verb} all {result!.Count:N0} messages in this result?",
				$"{verb} messages", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			var selected = Messages.SelectedResult == null && (clicked == null || Messages.SelectedCount == 1 &&
				ReferenceEquals (clicked, Messages.SelectedItem)) ? Messages.SelectedItem : null;

			if (clicked == null || selected != null)
				CancelAutoRead ();

			movingSelection = true;

			var neighbor = selected != null ? Messages.CaptureMoveNeighbor (Preferences.User.AfterMovingMessage) : null;
			InboxRow[] preview = clicked is InboxRow single ? [single] : remote ? Messages.CaptureDeletePreview () : [];
			var timing = ActionTiming.Start (archiving ? "message.archive" : "message.delete");

			if (remote && connection.For (target.Account!.Id) is { } session)
				SetMovePreview (preview, archiving || !FolderActions.MarksDeletedInPlace (session));

			UpdateFilingButtons ();
			Status.Text = archiving ? "Archiving selected messages..." : "Deleting selected messages...";

			QueueFolderWork (async previous => {
				using var context = timing.Activate ();
				List<UniqueId>? removed = null;
				bool attempted = false;
				bool moved = false;
				UniqueId? next = null;

				try {
					await previous;

					stop.ThrowIfCancellationRequested ();
					timing.Mark ("dequeued");

					ImapClient? client = remote ? await SearchClientAsync (target, stop) : null;

					if (client != null && (archiving || !FolderActions.MarksDeletedInPlace (client)))
						client = await SynchronizeFlagChangesAsync (target, client, stop, deferCounts: true);

					timing.Mark ("flags-ready");

					IMailFolder folder = client != null ? await client.GetFolderAsync (target.Folder, stop) : GetLocalFolder (target);
					IMailFolder? destination = client == null ? localDestination! :
						await FolderActions.ResolveMoveDestinationAsync (client, role, stop, target.Account!.Archive);

					// List cleanup targets only the confirmed memberships, never a collapsed thread or a later selection.
					var ids = unsubscribeIds ?? await ResolveMoveUidsAsync (folder, result, ranges, rows, stop);

					foreach (var reply in replies)
						ids.Add (remote ? reply : new UniqueId (folder.UidValidity, reply.Id));

					if (neighbor != null)
						next = await neighbor (folder, stop);

					if (unsubscribeIds != null && (search != state || location != target || FolderTree.SelectedLocation != target))
						throw new InvalidOperationException ("The folder changed after the unsubscribe request was accepted. No messages were deleted.");

					attempted = true;
					timing.Mark ("move-start", requested: ids.Count);

					if (client != null) {
						await MoveRemoteUidsAsync (target, client, folder, destination, ids, stop);

						if (destination != null)
							removed = ids;
					} else {
						await FolderActions.MoveSelectionAsync (folder, destination, ids, stop);

						FolderTree.SetUnread (new Location (Destination.Local, Folder: localDestination!.Name, LocalId: localDestination.Id), localDestination.UnreadCount);
						FolderTree.SetUnread (target, ((LocalFolder) folder).UnreadCount);
						UpdateLocalCounts ();
					}

					moved = true;
					timing.Mark ("confirmed");

					if (location == target) {
						string action = archiving ? "Archived" : destination == null ? "Marked for deletion:" : "Deleted";

						Status.Text = "";

						ShowActionConfirmation ($"{action} {ids.Count:N0} {(ids.Count == 1 ? "message" : "messages")}.");
					}
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException or ArgumentException) {
					timing.Mark (ex.GetBaseException () is ImapCommandException command ? $"failed.imap.{command.Response}" : $"failed.{ex.GetType ().Name}");
					SetMovePreview (preview, null);

					var message = ex is ImapProtocolException && attempted
						? $"The server returned an invalid reply. The move outcome is unconfirmed; Doodle Mail will refresh the folder without retrying {verb}.\n\n{ex.Message}"
						: $"Could not finish {(archiving ? "archiving" : "deleting")} messages: {ex.Message}";

					if (location == target)
						Status.Text = message;

					await MessageBox.ShowAsync (this, message, $"{verb} messages", MessageBoxButton.OK, MessageBoxImage.Error);
				} finally {
					movingSelection = false;
					UpdateFilingButtons ();

					if (attempted && !stop.IsCancellationRequested)
						RefreshChangedFolder (target, state, remote ? new MovePreview (preview, removed) : null, moved ? selected : null, next);
					else
						SetMovePreview (preview, null);
				}
			});
		}
	}
}
