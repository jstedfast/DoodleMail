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

				return true;
			}, MarkOriginalAnsweredAsync, target => Dispatcher.UIThread.Post (() => ShowAnswered (target)), async (id, accountId, cancellationToken) => {
				var account = FilingAccount (accountId);

				if (store.BeginDraftUpload (id, account.Drafts) is not { } upload)
					return null;

				using var source = store.OpenMessage (id);
				using var message = MimeMessage.Load (source, MimeContentStorage.Source, cancellationToken);

				var receipt = await AccountSignIn.FileImapAsync (book, account, upload.Folder, message, id, true, upload.Retry, cancellationToken).ConfigureAwait (false);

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
				return await AccountSignIn.MarkAnsweredAsync (folder, new UniqueId (target.UidValidity, target.Uid), cancellationToken).ConfigureAwait (false);
			} catch (FolderNotFoundException) {
				return false;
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
					IsRemote && location.Account is { } account && (location.Folder == account.Sent || location.Folder == account.Drafts)))
					OnRefreshFolder (this, new RoutedEventArgs ());

				ShowSubmission ();
				Status.Text = notice;
			} catch (Exception ex) when (IsConnectionError (ex)) {
				Status.Text = "Cannot refresh delivery status: " + ex.Message;
			}
		}

		async Task<bool> OfferUndoSendAsync (ArchiveRow row, DateTimeOffset deadline, TimeSpan delay)
		{
			var title = string.IsNullOrWhiteSpace (row.Subject) ? "(No subject)" : row.Subject;
			var notice = new CountdownNotice (title, deadline, delay,
				seconds => seconds == 1 ? "Sending in 1 second" : $"Sending in {seconds} seconds", "Undo", "Send now");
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
				await MessageBox.ShowAsync (this, "Check Outbox or Sent before sending again. " + ex.Message,
					undo.Value ? "Cannot undo send" : "Cannot send now", MessageBoxButton.OK, MessageBoxImage.Error);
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

				DeliveryDetails.Text = item.Accepted ? "Sent; waiting to file in Sent." : item.Claimed ? "Sending…" : item.Error != null ? "On hold: " + item.Error :
					item.SendAt > DateTimeOffset.UtcNow ? $"Scheduled for {item.SendAt.ToLocalTime ():f}" : "Waiting to send";

				if (!item.Claimed && item.Error != null)
					RetryDelivery.IsVisible = true;
			} catch (Exception ex) when (IsConnectionError (ex)) {
				DeliveryDetails.Text = "Cannot read delivery status: " + ex.Message;
			}

			DeliveryPanel.IsVisible = true;
		}

		async void OnRetryDelivery (object sender, RoutedEventArgs e)
		{
			if (location.Kind != Destination.Outbox || Messages.SelectedItem is not ArchiveRow row)
				return;

			if (await MessageBox.ShowAsync (this, "If the SMTP connection was interrupted, the server may already have accepted this message. Send it now?",
				"Retry delivery", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			try {
				archive!.RetrySubmission (row.EmailId);

				OnRefreshFolder (sender, e);
			} catch (Exception ex) when (IsConnectionError (ex)) {
				await MessageBox.ShowAsync (this, ex.Message, "Cannot retry delivery", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}
	}
}
