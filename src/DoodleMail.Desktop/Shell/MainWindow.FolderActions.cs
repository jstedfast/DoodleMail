// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop
{
	public partial class MainWindow
	{
		bool changingFolder;

		async Task<string> GetFolderCountsAsync (Location target)
		{
			var stop = deliveryStop.Token;

			if (target is not { Kind: Destination.Account, Account.Provider: not MailHost.Pop3 })
				return await FolderActions.CountsAsync (GetLocalFolder (target), stop);

			if (replicaAccount?.Account == target.Account && replicaFolders.FirstOrDefault (f => f.FullName == target.Folder)
				is { Count: int total, Unread: int unread })
				return FolderActions.FormatCounts (total, unread);

			var counts = new TaskCompletionSource<string> (TaskCreationOptions.RunContinuationsAsynchronously);

			QueueFolderWork (async previous => {
				try {
					await previous;

					stop.ThrowIfCancellationRequested ();

					var client = replicaAccount is { } owner && owner.Account == target.Account
						? await owner.ClientAsync (stop) : await SearchClientAsync (target, stop);
					var folder = await client.GetFolderAsync (target.Folder, stop);

					counts.SetResult (await FolderActions.CountsAsync (folder, stop, client));
				} catch (Exception ex) {
					counts.SetException (ex);
				}
			});

			return await counts.Task;
		}

		async void OnFolderAction (Location target, string action, string newName)
		{
			if (archive == null || changingFolder || emptyingFolder != null || !FolderTree.ContainsLocation (target)) {
				if (action == "rename")
					Status.Text = Localization.Shell.CannotRenameThisFolderRightNow;

				return;
			}

			if (action == "empty") {
				ConfirmEmptyFolder (target);
				return;
			}

			try {
				if (action == "downloads")
					await ConfigureDownloadsAsync (target);
				else if (action == "rename")
					QueueFolderAction (target, action, newName, null, FolderTree.FolderLabel (target));
				else
					await PromptFolderAction (target, action);
			} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException or ArgumentException) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.FolderAction, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async Task PromptFolderAction (Location target, string action)
		{
			bool remote = target is { Kind: Destination.Account, Account.Provider: not MailHost.Pop3 };
			string path = remote ? target.Folder : GetLocalFolder (target).FullName;
			string label = $"{path} ({target.Account?.Login ?? "Local Folders"})";
			Location? parent = null;
			string name = "";

			if (action == "delete") {
				if (await MessageBox.ShowAsync (this, string.Format (Localization.Shell.PermanentlyDeleteTheFolderAndAllMessagesIn, label),
					Localization.Shell.DeleteFolder, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;
			} else if (action == "move") {
				var dialog = new MoveFolderWindow (FolderTree.MoveTree (target));

				if (await dialog.ShowDialog<bool?> (this) != true)
					return;

				parent = dialog.Choice.Parent;
				name = dialog.Choice.NewFolder;

				if (parent != null && (parent.Account?.Id != target.Account?.Id || !FolderTree.ContainsLocation (parent)))
					throw new InvalidOperationException ("The selected destination is no longer available in this folder's store.");
			} else if (action == "create") {
				var dialog = new NewLocalFolderWindow ();

				dialog.ConfigureSubfolder (label);

				if (await dialog.ShowDialog<bool?> (this) != true)
					return;

				name = dialog.FolderName;
			}

			QueueFolderAction (target, action, name, parent, label);
		}

		void OnFolderDropped (Location target, Location? parent, Location? neighbor, bool after)
		{
			if (archive == null || changingFolder || emptyingFolder != null) {
				Status.Text = Localization.Shell.CannotMoveAFolderWhileAnotherFolderOperation;
				return;
			}

			QueueFolderAction (target, "move", "", parent, FolderTree.FolderLabel (target), neighbor, after);
		}

		void QueueFolderAction (Location target, string action, string name, Location? parent, string label, Location? neighbor = null, bool after = false)
		{
			bool remote = target is { Kind: Destination.Account, Account.Provider: not MailHost.Pop3 };
			changingFolder = true;

			if (FolderTree.SelectedLocation == target) {
				reading?.Cancel ();
				searchRequest?.Cancel ();
				summaryStop?.Cancel ();
			}

			var stop = deliveryStop.Token;

			QueueFolderWork (async previous => {
				try {
					await previous;

					stop.ThrowIfCancellationRequested ();

					var renamePosition = action == "rename" ? FolderTree.RenamePosition (target) : null;
					Location next;

					if (remote) {
						next = await ApplyRemoteFolderActionAsync (target, action, name, parent, stop);
					} else {
						var folder = GetLocalFolder (target);
						var destination = action != "move" ? null : parent != null ? GetLocalFolder (parent) :
							archive!.GetFolder (archive.PersonalNamespaces[0]);
						var result = await FolderActions.ApplyAsync (folder, action, name, destination, stop);

						next = action == "read" ? target : result is LocalFolder local ?
							new Location (Destination.Local, Folder: local.Name, LocalId: local.Id) : new Location (Destination.Inbox);
					}

					stop.ThrowIfCancellationRequested ();

					var selected = FolderTree.SelectedLocation;

					if (action != "read") {
						if (remote)
							UpdateBranches (target.Account!, action == "move" ? next.Folder : null);
						else
							await PopulateAsync (book.List ());

						if (renamePosition.HasValue)
							FolderTree.RestoreRenamePosition (next, renamePosition.Value);
					} else if (!remote) {
						FolderTree.SetUnread (target, GetLocalFolder (target).UnreadCount);
						UpdateLocalCounts ();
					}

					var wanted = selected == target ? next : selected;

					if (wanted != null && FolderTree.ContainsLocation (wanted)) {
						if (FolderTree.SelectedLocation != wanted)
							FolderTree.Select (wanted);
						else if (selected == target || location != wanted)
							OnFolderSelected (wanted);
					}

					if (neighbor != null)
						FolderTree.PlaceMovedFolder (next, neighbor, after);
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException or ArgumentException) {
					await MessageBox.ShowAsync (this, $"{label}: {ex.Message}", Localization.Shell.FolderAction, MessageBoxButton.OK, MessageBoxImage.Error);

					if (FolderTree.SelectedLocation == target || (action == "move" && FolderTree.SelectedLocation != location))
						OnFolderSelected (FolderTree.SelectedLocation);
				} finally {
					changingFolder = false;
					UpdateEmptyButton ();
				}
			});
		}

		/// <summary>
		/// Applies a folder action on the shared IMAP connection and reconciles the affected cache.
		/// </summary>
		/// <remarks>
		/// A move changes the server path before hierarchy discovery runs. If discovery fails, report
		/// the new path rather than implying the server rolled back the move.
		/// </remarks>
		async Task<Location> ApplyRemoteFolderActionAsync (Location target, string action, string name, Location? parent, CancellationToken cancellationToken)
		{
			const string refreshing = "Folder moved. Refreshing the folder list...";
			var account = target.Account!;
			var owner = replicaAccount?.Account == account ? replicaAccount : null;

			if (owner != null && action == "read") {
				await Task.Run (() => owner.QueueFolderReadAsync (target.Folder, cancellationToken), cancellationToken);

				try {
					var pending = await Task.Run (() => owner.ReplayAsync (cancellationToken), cancellationToken);

					if (pending != null)
						Status.Text = pending.Problem ?? Localization.Shell.ReplicaChangesQueued;
				} finally {
					await RefreshReplicaFoldersAsync (owner, cancellationToken);
				}

				return target;
			}

			var client = owner != null ? await owner.ClientAsync (cancellationToken) : await SearchClientAsync (target, cancellationToken);
			var folder = await client.GetFolderAsync (target.Folder, cancellationToken);
			char separator = folder.DirectorySeparator;
			IMailFolder? destination = null;

			if (action is "rename" or "move" or "delete") {
				string prefix = folder.FullName + folder.DirectorySeparator;

				if (new[] { account.Sent, account.Drafts, account.Archive }.Any (mapped => mapped == folder.FullName ||
					mapped?.StartsWith (prefix, StringComparison.Ordinal) == true))
					throw new InvalidOperationException ("This folder contains or is a configured filing destination.");
			}

			if (action == "move") {
				destination = parent != null ? await client.GetFolderAsync (parent.Folder, cancellationToken) :
					client.PersonalNamespaces.Count > 0 ? client.GetFolder (client.PersonalNamespaces[0]) :
					throw new InvalidOperationException ("This account has no personal namespace root.");
			}

			var result = await FolderActions.ApplyAsync (folder, action, name, destination, cancellationToken);

			if (action == "read") {
				acknowledgedFolders.Add (target);
				await RefreshFolderUnreadCountsAsync (target, client, cancellationToken);
			}

			if (action == "move") {
				FolderTree.ShowMovedBranch (target, folder.FullName);
				Status.Text = refreshing;
			}

			try {
				if (owner == null) {
					await Task.Run (() => ImapInbox.RefreshFolderCacheAsync (account, client, action == "read" ? folder.FullName : null, cancellationToken), cancellationToken);
				} else {
					replicaFolders = await Task.Run (() => {
						if (action is "rename" or "move")
							owner.RenameFolder (target.Folder, folder.FullName, separator);

						return owner.DiscoverAsync (client, null, cancellationToken);
					}, cancellationToken);
				}
			} catch (Exception ex) when (action == "move" && !cancellationToken.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException or ArgumentException)) {
				throw new InvalidOperationException ($"The server moved the folder to {folder.FullName}, but the local folder cache could not be refreshed: {ex.Message}", ex);
			} finally {
				if (action == "move" && Status.Text == refreshing)
					Status.Text = string.Empty;
			}

			return target with { Folder = result?.FullName ?? "INBOX" };
		}
	}
}
