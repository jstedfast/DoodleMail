// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MimeKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly CancellationTokenSource deliveryStop = new CancellationTokenSource ();
		readonly HashSet<Location> pendingDeliveryRefreshes = [];
		Task delivery = Task.CompletedTask;

		MailAccount FilingAccount (Guid id)
		{
			return book.List ().FirstOrDefault (a => a.Id == id)
				?? throw new InvalidOperationException ("The selected account no longer exists.");
		}

		/// <summary>
		/// Starts the Outbox worker with separate callbacks for SMTP submission and IMAP filing.
		/// </summary>
		/// <remarks>
		/// Both callbacks reopen the committed message from the archive. Keeping submission separate lets
		/// the dispatcher retry filing an accepted message without sending it again. Servers that save
		/// their own Sent copy need no append; drafts still need to be uploaded.
		/// </remarks>
		void StartDelivery (LocalStore store, string directory)
		{
			var dispatcher = new OutboxDispatcher (store, directory, async (item, cancellationToken) => {
				var account = FilingAccount (item.AccountId);

				FilingFolder.For (account, false);

				using var source = store.OpenMessage (item.EmailId);
				using var message = MimeMessage.Load (source, MimeContentStorage.Source, cancellationToken);

				await AccountSignIn.SendSmtpAsync (book, account, message, cancellationToken).ConfigureAwait (false);
			}, (notice, filed) => {
				if (!deliveryStop.IsCancellationRequested)
					Dispatcher.UIThread.Post (() => DeliveryChanged (notice, filed));
			}, ex => IsConnectionError (ex) || ex is ArgumentException, async (id, accountId, draft, cancellationToken) => {
				var account = FilingAccount (accountId);
				var folder = FilingFolder.For (account, draft);

				if (folder == null)
					return false;

				if (draft || !account.ServerSavesSent) {
					using var source = store.OpenMessage (id);
					using var message = MimeMessage.Load (source, MimeContentStorage.Source, cancellationToken);

					await AccountSignIn.FileImapAsync (book, account, folder, message, id, draft, cancellationToken).ConfigureAwait (false);
				}

				NotifyReplicaDelivery (account, folder);
				return true;
			}, MarkOriginalAnsweredAsync, target => Dispatcher.UIThread.Post (() => ShowAnswered (target)), async (id, accountId, cancellationToken) => {
				var account = FilingAccount (accountId);

				if (store.BeginDraftUpload (id, account.Drafts) is not { } upload)
					return null;

				using var source = store.OpenMessage (id);
				using var message = MimeMessage.Load (source, MimeContentStorage.Source, cancellationToken);

				var receipt = await AccountSignIn.FileImapAsync (book, account, upload.Folder, message, id, true, upload.Retry, cancellationToken).ConfigureAwait (false);

				NotifyReplicaDelivery (account, upload.Folder);
				return (receipt?.Validity ?? 0, receipt?.Id ?? 0);
			}, DeletePreviousDraftAsync);

			delivery = Task.Run (() => dispatcher.RunAsync (deliveryStop.Token));
		}

		async Task DeletePreviousDraftAsync (DraftRevision revision, CancellationToken cancellationToken)
		{
			var account = book.List ().FirstOrDefault (item => item.Id == revision.RemoteAccount);

			if (account == null)
				return;

			using var client = ImapDiagnostics.CreateClient ();

			await AccountSignIn.ConnectIndependentClientAsync (book, account, client, cancellationToken).ConfigureAwait (false);

			try {
				var folder = await client.GetFolderAsync (revision.RemoteFolder!, cancellationToken).ConfigureAwait (false);
				var uid = new UniqueId (revision.Validity, revision.RemoteUid);

				await AccountSignIn.DeleteDraftAsync (folder, uid, () => client.Capabilities.Contains (ImapCapability.UidPlus), cancellationToken).ConfigureAwait (false);
				NotifyReplicaDelivery (account, revision.RemoteFolder!);
			} catch (FolderNotFoundException) {
				// The captured mailbox no longer exists. Do not consult today's Drafts mapping.
			}
		}

		async Task<bool> MarkOriginalAnsweredAsync (ReplyTarget target, CancellationToken cancellationToken)
		{
			var account = book.List ().FirstOrDefault (item => item.Id == target.AccountId);

			if (account == null)
				return false;

			using var client = ImapDiagnostics.CreateClient ();
			await AccountSignIn.ConnectIndependentClientAsync (book, account, client, cancellationToken).ConfigureAwait (false);

			try {
				var folder = await client.GetFolderAsync (target.Folder!, cancellationToken).ConfigureAwait (false);
				var applied = await AccountSignIn.MarkAnsweredAsync (folder, new UniqueId (target.UidValidity, target.Uid), cancellationToken).ConfigureAwait (false);

				NotifyReplicaDelivery (account, target.Folder!);
				return applied;
			} catch (FolderNotFoundException) {
				return false;
			}
		}

		void NotifyReplicaDelivery (MailAccount account, string folder)
		{
			// Cache maintenance must never turn a successful remote write into a filing retry.
			Dispatcher.UIThread.Post (() => {
				if (deliveryStop.IsCancellationRequested || ReplicaFor (account) is not { } owner)
					return;

				var target = new Location (Destination.Account, account, folder);

				if (pendingDeliveryRefreshes.Add (target))
					QueueFolderWork (previous => RefreshDeliveryAsync (previous, owner, target), preview: true);
			});
		}

		async Task RefreshDeliveryAsync (Task previous, ReplicaAccount owner, Location target)
		{
			await previous;
			pendingDeliveryRefreshes.Remove (target);

			var stop = deliveryStop.Token;

			if (stop.IsCancellationRequested || owner != ReplicaFor (target.Account))
				return;

			string? warning = null;

			try {
				await Task.Run (() => owner.RefreshDeliveryAsync (target.Folder, stop), stop);
				await RefreshReplicaFoldersAsync (owner, stop);
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				return;
			} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException) {
				warning = string.Format (Localization.Shell.ReplicaSyncFailed, ex.Message);
				ShowTemporaryStatus (warning);
			}

			if (stop.IsCancellationRequested || owner != ReplicaFor (target.Account) || search is not { Busy: false } state || state.Target != location)
				return;

			// Even an interrupted inventory can invalidate positions in other mailboxes.
			if (state.Combined) {
				if (state.Replicas.GetValueOrDefault (owner.Account.Id)?.Owner == owner)
					StartSortedList (state.Text, preserveViewport: true);
			} else if (state.Folder is ReplicaFolderSource source && source.Account == owner) {
				await ShowReplicaAsync (state, source, warning ?? state.ReplicaWarning, stop);
			}
		}

		void ShowAnswered (ReplyTarget target)
		{
			if (deliveryStop.IsCancellationRequested || location != FolderTree.SelectedLocation)
				return;

			if (search is { Combined: true }) {
				foreach (var hit in ResidentHits ()) {
					if (CaptureReplyTarget (hit.Folder, hit.Entry) == target) {
						hit.UpdateFlags (answered: true);
						RefreshRefinementStatus (false);
					}
				}
			} else if (!IsRemote && target.LocalMailboxId == (location.Kind == Destination.Outbox ? LocalMailbox.Outbox : location.LocalId)) {
				Messages.SetArchiveRowAnswered (target.Uid);
				RefreshRefinementStatus (false);
			} else if (IsRemote && target.AccountId == location.Account!.Id && target.Folder == location.Folder) {
				Messages.UpdateConversationStatus (new UniqueId (target.UidValidity, target.Uid), answered: true);

				foreach (var row in Messages.CaptureLoadedInboxRows ().Where (r => r.Uid.Id == target.Uid && r.Uid.Validity == target.UidValidity))
					row.Answered = true;

				RefreshRefinementStatus (false);
			}
		}

		void DeliveryChanged (string notice, bool filed)
		{
			if (deliveryStop.IsCancellationRequested)
				return;

			try {
				if (location.Kind == Destination.Outbox || filed && (location is { Kind: Destination.Local, LocalId: LocalMailbox.Sent or LocalMailbox.Drafts } ||
					IsRemote && location.Account is { } account && (location.Folder == account.Sent || location.Folder == account.Drafts) &&
					search is not { Combined: false, Folder: ReplicaFolderSource } && search?.Replicas.ContainsKey (account.Id) != true))
					OnRefreshFolder (this, new RoutedEventArgs ());

				ShowSubmission ();
				Status.Text = notice;
			} catch (Exception ex) when (IsConnectionError (ex)) {
				Status.Text = string.Format (Localization.Shell.CannotRefreshDeliveryStatus, ex.Message);
			}
		}

		async Task<bool> OfferUndoSendAsync (ArchiveRow row, DateTimeOffset deadline, TimeSpan delay)
		{
			var title = string.IsNullOrWhiteSpace (row.Subject) ? Localization.Outbox.NoSubject : row.Subject;
			var notice = new CountdownNotice (title, deadline, delay,
				seconds => Plural.Format (nameof (Localization.Counts.SendingInOther), seconds), Localization.Outbox.Undo, Localization.Outbox.SendNow);
			bool? undo;

			ActionNotices.Items.Insert (0, notice);

			try {
				RefreshCompositionFolders ();
				undo = await notice.WaitAsync (deliveryStop.Token);
			} finally {
				ActionNotices.Items.Remove (notice);
			}

			if (!undo.HasValue || deliveryStop.IsCancellationRequested)
				return false;

			try {
				var changed = undo.Value ? archive!.TryCancelSubmission (row.EmailId, deadline) : archive!.TrySendNow (row.EmailId, deadline);

				if (!changed) {
					ShowTemporaryStatus ("This send is no longer pending. Check Outbox or Sent.");
					return false;
				}

				if (undo.Value)
					RefreshCompositionFolders ();

				return undo.Value;
			} catch (Exception ex) when (IsConnectionError (ex)) {
				await MessageBox.ShowAsync (this, string.Format (Localization.Shell.CheckOutboxOrSentBeforeSendingAgain, ex.Message),
					undo.Value ? Localization.Shell.CannotUndoSend : Localization.Shell.CannotSendNow, MessageBoxButton.OK, MessageBoxImage.Error);
				return false;
			}
		}

		void ShowSubmission ()
		{
			DeliveryPanel.IsVisible = false;
			DeliveryDetails.Text = string.Empty;
			RetryDelivery.IsVisible = false;

			if (location.Kind != Destination.Outbox || Messages.SelectedItem is not ArchiveRow row)
				return;

			try {
				var item = archive?.GetSubmission (row.EmailId);

				if (item == null)
					return;

				DeliveryDetails.Text = item.Accepted ? Localization.Shell.SentWaitingToFileInSent : item.Claimed ? Localization.Shell.Sending : item.Error != null ? string.Format (Localization.Outbox.OnHold, item.Error) :
					item.SendAt > DateTimeOffset.UtcNow ? string.Format (Localization.Shell.ScheduledFor, item.SendAt.ToLocalTime ()) : Localization.Shell.WaitingToSend;

				if (!item.Claimed && item.Error != null)
					RetryDelivery.IsVisible = true;
			} catch (Exception ex) when (IsConnectionError (ex)) {
				DeliveryDetails.Text = string.Format (Localization.Shell.CannotReadDeliveryStatus, ex.Message);
			}

			DeliveryPanel.IsVisible = true;
		}

		async void OnRetryDelivery (object sender, RoutedEventArgs e)
		{
			if (location.Kind != Destination.Outbox || Messages.SelectedItem is not ArchiveRow row)
				return;

			if (await MessageBox.ShowAsync (this, Localization.Shell.IfTheSMTPConnectionWasInterruptedTheServer,
				Localization.Shell.RetryDeliveryLabel, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			try {
				archive!.RetrySubmission (row.EmailId);

				OnRefreshFolder (sender, e);
			} catch (Exception ex) when (IsConnectionError (ex)) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotRetryDelivery, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}
	}
}
