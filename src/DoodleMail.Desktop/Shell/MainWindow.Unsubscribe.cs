// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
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
			bool ready = search is { Combined: false } state && (state.Folder is ReplicaFolderSource ?
				ReplicaTargets?.HasListHeaders == true : !IsRemote || HasListCache (state));

			UnsubscribeButton.IsEnabled = UnsubscribeOptions.IsEnabled = enabled;
			UnsubscribeMessage.IsEnabled = enabled && command?.OneClick != null && CanMoveSelection (SpecialFolder.Trash, singleRow: true);
			UnsubscribeList.IsEnabled = UnsubscribeMessage.IsEnabled && ready;
			UnsubscribeList.IsVisible = command?.ListId != null || command?.CleanupUri != null;
			ToolTip.SetTip (UnsubscribeList, ready ? Localization.Shell.DeleteAllMessagesFromThisListInThe :
				Localization.Shell.AvailableAfterMailingListHeadersHaveSyncedFor);

			if (!UnsubscribeOptions.IsEnabled)
				UnsubscribeOptions.Flyout?.Hide ();
		}

		bool IsUnsubscribeTarget (FolderSearch state, Func<Task<Stream>> source, IFolderEntry row)
		{
			return search == state && location == state.Target && FolderTree.SelectedLocation == location &&
				Body.OriginalSource == source && ReaderEntry is { } current && ConversationRow.Key (current) == ConversationRow.Key (row);
		}

		/// <summary>
		/// Describes an unconfirmed one-click request without exposing the personalized URL or server text.
		/// </summary>
		/// <param name="error">The POST failure, excluding cancellation by the user.</param>
		/// <returns>A localized explanation using only the HTTP status or failure category.</returns>
		internal static string UnsubscribePostFailure (Exception error)
		{
			return error switch {
				HttpRequestException { StatusCode: { } status } when (int) status is >= 300 and < 400 =>
					string.Format (Localization.Shell.UnsubscribeRedirect, (int) status),
				HttpRequestException { StatusCode: { } status } => string.Format (Localization.Shell.UnsubscribeHttpError, (int) status),
				OperationCanceledException or TimeoutException => Localization.Shell.UnsubscribeTimeout,
				HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => Localization.Shell.UnsubscribeSecureConnectionFailed,
				HttpRequestException => Localization.Shell.UnsubscribeConnectionFailed,
				_ => Localization.Shell.TheListDidNotConfirmTheUnsubscribeRequest
			};
		}

		async Task OfferManualUnsubscribeAsync (ListUnsubscribe command, string reason)
		{
			bool mail = command.Manual.StartsWith ("mailto:", StringComparison.OrdinalIgnoreCase);
			string action = mail ? Localization.Shell.OpenAMessageToReviewAndSendThe :
				string.Format (Localization.Shell.OpenInYourBrowserToFinishUnsubscribing, new Uri (command.Manual).IdnHost);

			if (await MessageBox.ShowAsync (this, string.Format (Localization.Shell.ExistingMessagesWillNotBeDeleted, reason, action),
				Localization.Shell.Unsubscribe, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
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

		async Task<(List<UniqueId> Ids, ImapReplicaPage? Page)?> ConfirmListCleanupAsync (FolderSearch state, Func<Task<Stream>> source, IFolderEntry row,
			UniqueId uid, ListUnsubscribe command, CancellationToken stop)
		{
			var target = state.Target;
			var folder = IsRemote ? target.Folder : GetLocalFolder (target).FullName;
			ImapReplicaPage? page = null;
			List<UniqueId> ids;

			Status.Text = Localization.Shell.CountingMailingListMessagesInThisFolder;

			if (state.Folder is ReplicaFolderSource replica) {
				if (state.Cached is not { } view || Membership (row) is not InboxRow selected)
					throw new MailboxPositionsChangedException ();

				page = await Task.Run (() => replica.CaptureList (view, selected, command, stop), stop);
				ids = page.Messages.SelectMany (message => message.Memberships).Select (member => member.UniqueId).ToList ();
			} else if (IsRemote) {
				if (!HasListCache (state) || state.ListCache is not { } cache || state.DownloadWindow is not { } window ||
					uid.Validity != window.Validity)
					throw new MailboxPositionsChangedException ();

				ids = await Task.Run (() => ImapInbox.FindCachedList (target.Account!, folder, cache, window.Validity, window.Count, command, stop), stop);

				if (stop.IsCancellationRequested || !IsUnsubscribeTarget (state, source, row))
					return null;

				if (!HasListCache (state) || state.ListCache != cache || state.DownloadWindow != window)
					throw new MailboxPositionsChangedException ();
			} else {
				ids = await FindLocalListMessagesAsync (target, command, stop);
			}

			if (!IsUnsubscribeTarget (state, source, row) || stop.IsCancellationRequested)
				return null;

			if (!ids.Any (id => id.Validity == uid.Validity && id.Id == uid.Id))
				throw new InvalidOperationException ("The folder search could not confirm this message. Refresh the folder and try again.");

			string list = command.ListId ?? string.Format (Localization.Shell.TheListAt, command.OneClick!.IdnHost);
			string match = command.ListId == null ? Localization.Shell.OnlyMessagesWithoutAListIdAndWith : "";
			string question = Plural.Format (nameof (Localization.Counts.UnsubscribeOther), page?.Messages.Count ?? ids.Count, list, folder) + "\n\n" + match +
				Localization.Shell.ThisIncludesMatchesHiddenByTheCurrentSearch;
			var answer = await MessageBox.ShowAsync (this, question, Localization.Shell.UnsubscribeAndDelete, MessageBoxButton.YesNo,
				MessageBoxImage.Question, MessageBoxResult.No);

			return answer == MessageBoxResult.Yes ? (ids, page) : null;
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
			var view = state.Cached;
			List<UniqueId>? ids = null;
			ImapReplicaPage? page = null;
			string problem = Localization.Shell.CouldNotCheckTheMailingListSignature;
			bool accepted = false;

			unsubscribing = true;
			UpdateUnsubscribeButtons ();

			try {
				if (command.OneClick == null) {
					await OfferManualUnsubscribeAsync (command, Localization.Shell.ThisListRequiresAnotherStep);
					return;
				}

				OneClickUnsubscribe? verified;

				Status.Text = Localization.Shell.CheckingTheMailingListSignature;
				using (var stream = await source ())
					verified = await Task.Run (() => OneClickUnsubscribe.VerifyAsync (command, stream, new DkimDnsResolver (), stop), stop);

				if (!IsUnsubscribeTarget (state, source, row) || stop.IsCancellationRequested)
					return;

				if (verified == null) {
					await OfferManualUnsubscribeAsync (command, Localization.Shell.DoodleMailCouldNotVerifyOneClickUnsubscribe);
					return;
				}

				if (cleanup) {
					problem = Localization.Shell.CouldNotPrepareTheMessageDeletion;

					if (!CanMoveSelection (SpecialFolder.Trash, singleRow: true))
						throw new InvalidOperationException ("Deletion is not available in this folder.");

					var entry = Membership (row);
					var uid = entry is InboxRow inbox ? inbox.Uid : new UniqueId (GetLocalFolder (target).UidValidity, checked ((uint) ((ArchiveRow) entry).Uid));

					if (!uid.IsValid || uid.Validity == 0)
						throw new InvalidOperationException ("Refresh the folder before deleting this message.");

					if (sender == UnsubscribeList) {
						problem = Localization.Shell.CouldNotCountMailingListMessagesInThis;
						if (await ConfirmListCleanupAsync (state, source, row, uid, command, stop) is not { } confirmed)
							return;

						(ids, page) = confirmed;
					} else {
						ids = [uid];
					}

					if (!IsUnsubscribeTarget (state, source, row) || !CanMoveSelection (SpecialFolder.Trash, singleRow: true) ||
						page != null && !ReferenceEquals (view, state.Cached))
						return;
				}

				stop.ThrowIfCancellationRequested ();

				Status.Text = Localization.Shell.SendingUnsubscribeRequest;

				try {
					await verified.PostAsync (RemoteImageDownload.Client, stop);
				} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
					if (stop.IsCancellationRequested)
						return;

					string reason = UnsubscribePostFailure (ex);

					if (IsUnsubscribeTarget (state, source, row))
						await OfferManualUnsubscribeAsync (command, reason);
					else
						await MessageBox.ShowAsync (this, string.Format (Localization.Shell.NoMessagesWereDeleted, reason), Localization.Shell.Unsubscribe, MessageBoxButton.OK, MessageBoxImage.Error);
					return;
				}

				accepted = true;
				if (stop.IsCancellationRequested)
					return;

				if (ids != null && (!IsUnsubscribeTarget (state, source, row) || !CanMoveSelection (SpecialFolder.Trash, singleRow: true) ||
					page != null && !ReferenceEquals (view, state.Cached))) {
					await MessageBox.ShowAsync (this, Localization.Shell.TheListAcceptedTheUnsubscribeRequestTheFolder, Localization.Shell.Unsubscribe);
					return;
				}

				ShowActionConfirmation (Localization.Shell.UnsubscribeRequestAccepted);

				if (page != null)
					FileReplica (state, CaptureFilingSelection (row), ReplicaTargets?.Special (SpecialFolder.Trash), [], cleanup: page);
				else if (ids != null)
					MoveSelection (SpecialFolder.Trash, row, ids);
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or FolderNotFoundException) {
				if (!accepted && !IsUnsubscribeTarget (state, source, row))
					return;

				problem = accepted ? Localization.Shell.UnsubscribeRequestAccepted :
					string.Format (Localization.Shell.UnsubscribeFailed, problem, ex is IOException ? ex.GetBaseException ().Message : ex.Message);

				await MessageBox.ShowAsync (this, string.Format (Localization.Shell.NoMessagesWereDeleted, problem), Localization.Shell.Unsubscribe, MessageBoxButton.OK, MessageBoxImage.Error);
			} finally {
				unsubscribing = false;
				UpdateUnsubscribeButtons ();

				if (search == state && !movingSelection && !stop.IsCancellationRequested)
					Status.Text = FolderListStatus (state);
			}
		}
	}
}
