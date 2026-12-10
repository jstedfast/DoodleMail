// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		bool movingSelection;

		bool CanMoveSelection (SpecialFolder role)
		{
			if (movingSelection || emptyingFolder != null || changingFolder || !CanMarkSelection || location.Kind == Destination.Outbox)
				return false;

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
			(int Start, int End)[] ranges, IFolderEntry[] rows, CancellationToken stop)
		{
			if (result == null)
				return rows.Select (row => row is InboxRow inbox ? inbox.Uid : new UniqueId (folder.UidValidity, checked ((uint) ((ArchiveRow) row).Uid))).ToList ();

			var ids = new List<UniqueId> ();

			foreach (var (start, length) in SelectionBatches (ranges, 200)) {
				var batch = result.ReadUidsAsync is { } resolve ? await resolve (folder, start, length, stop) :
					await result.ReadKnownUidsAsync! (start, length, stop);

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
		async Task MoveRemoteUidsAsync (Location target, ImapClient client, IMailFolder folder, IMailFolder? destination, List<UniqueId> ids, CancellationToken stop)
		{
			try {
				await FolderActions.MoveSelectionAsync (folder, destination, ids, stop, batch =>
					Task.Run (() => ImapInbox.UpdateDeletedBatchAsync (target.Account!, client, folder.FullName, batch, destination != null, stop), stop));
			} finally {
				// Earlier batches may have moved even when the last command failed.
				acknowledgedFolders.Add (target);

				if (destination != null)
					acknowledgedFolders.Add (target with { Folder = destination.FullName });
			}
		}

		/// <summary>
		/// Hides resident rows for a move, strikes them through for flag-only deletion, or clears the preview with null.
		/// The preview changes neither cached flags nor folder counts.
		/// </summary>
		static void SetMovePreview (InboxRow[] rows, bool? move)
		{
			foreach (var row in rows)
				row.PendingMove = move;
		}

		void MoveSelection (SpecialFolder role)
		{
			if (!CanMoveSelection (role))
				return;

			bool archiving = role == SpecialFolder.Archive;
			var localDestination = archiving ? archiveTarget : trashTarget;
			string verb = archiving ? "Archive" : "Delete";
			var result = Messages.SelectedResult;
			var ranges = Messages.SelectedRanges;
			var target = location;
			var state = search;

			if (ranges.Length > 0)
				result = Messages.SelectableResult;
			else if (result != null)
				ranges = [(0, result.Count)];

			var rows = result == null ? Messages.CaptureSelectedMessages () : [];
			var stop = deliveryStop.Token;
			bool remote = IsRemote;

			if (Messages.SelectedResult != null && MessageBox.Show (this, $"{verb} all {result!.Count:N0} messages in this result?",
				$"{verb} messages", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			autoReadTimer.Stop ();
			movingSelection = true;

			var preview = remote ? Messages.CaptureDeletePreview () : [];

			if (remote && connection.For (target.Account!.Id) is { } session)
				SetMovePreview (preview, archiving || !FolderActions.MarksDeletedInPlace (session));

			UpdateFilingButtons ();
			Status.Text = archiving ? "Archiving selected messages..." : "Deleting selected messages...";

			QueueFolderWork (async previous => {
				bool attempted = false;

				try {
					await previous;

					stop.ThrowIfCancellationRequested ();

					ImapClient? client = remote ? await SearchClientAsync (target, stop) : null;
					IMailFolder folder = client != null ? await client.GetFolderAsync (target.Folder, stop) : GetLocalFolder (target);
					IMailFolder? destination = client == null ? localDestination! :
						await FolderActions.ResolveMoveDestinationAsync (client, role, stop, target.Account!.Archive);

					var ids = await ResolveMoveUidsAsync (folder, result, ranges, rows, stop);

					attempted = true;

					if (client != null) {
						await MoveRemoteUidsAsync (target, client, folder, destination, ids, stop);
					} else {
						await FolderActions.MoveSelectionAsync (folder, destination, ids, stop);

						FolderTree.SetUnread (new Location (Destination.Local, Folder: localDestination!.Name, LocalId: localDestination.Id), localDestination.UnreadCount);
						FolderTree.SetUnread (target, ((LocalFolder) folder).UnreadCount);
						UpdateLocalCounts ();
					}
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException or ArgumentException) {
					SetMovePreview (preview, null);

					var message = ex is ImapProtocolException && attempted
						? $"The server returned an invalid reply. The move outcome is unconfirmed; DoodleMail will refresh the folder without retrying {verb}.\n\n{ex.Message}"
						: $"Could not finish {(archiving ? "archiving" : "deleting")} messages: {ex.Message}";

					if (location == target)
						Status.Text = message;

					MessageBox.Show (this, message, $"{verb} messages", MessageBoxButton.OK, MessageBoxImage.Error);
				} finally {
					movingSelection = false;
					UpdateFilingButtons ();

					if (attempted && !stop.IsCancellationRequested)
						RefreshChangedFolder (target, state, remote ? preview : null);
					else
						SetMovePreview (preview, null);
				}
			});
		}
	}
}
