// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using System.IO;
using System.Text.Json;
using System.Windows;
using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		bool preparingResponse;

		void UpdateResponseButtons ()
		{
			bool selected = !preparingResponse && Messages.SelectedItem is IFolderEntry && FolderTree.SelectedLocation == location;
			bool enabled = selected && Body.OriginalSource != null;

			ReplyButton.IsEnabled = ReplyAllButton.IsEnabled = ForwardButton.IsEnabled = enabled;
			ContextReply.IsEnabled = ContextReplyAll.IsEnabled = ContextForward.IsEnabled = singleContextMessage && enabled;
			ContextSave.IsEnabled = singleContextMessage && Body.CanSave;
			EditDraftButton.Visibility = ContextEditDraft.Visibility = IsDraftFolder (location) ? Visibility.Visible : Visibility.Collapsed;
			EditDraftButton.IsEnabled = selected;
			ContextEditDraft.IsEnabled = singleContextMessage && selected;
		}

		static bool IsDraftFolder (Location folder)
		{
			return folder is { Kind: Destination.Local, LocalId: LocalMailbox.Drafts } ||
				folder is { Kind: Destination.Account, Account: { Provider: not MailHost.Pop3 } account } && folder.Folder == account.Drafts;
		}

		void ShowComposer (IReadOnlyList<MailAccount> accounts, MailAccount? preferred, MimeMessage? initial = null,
			ReplyTarget? target = null, DraftRevision? revision = null)
		{
			var composer = new ComposerWindow (archive!, accounts, preferred, initial, target, revision) {
				Owner = this,
				ReviewFolders = (account, owner) => ShowAccountAsync (account, owner, true)
			};

			if (composer.ShowDialog () != true && !composer.SavedDraft)
				return;

			var drafts = archive!.GetFolder (LocalMailbox.Drafts);

			FolderTree.SetUnread (new Location (Destination.Local, Folder: drafts.Name, LocalId: drafts.Id), drafts.UnreadCount);
			FolderTree.SetUnread (new Location (Destination.Outbox), archive.GetFolder (LocalMailbox.Outbox).UnreadCount);

			if (location.Kind == Destination.Outbox || IsDraftFolder (location))
				OnRefreshFolder (this, new RoutedEventArgs ());
		}

		void OnNewMail (object sender, RoutedEventArgs e)
		{
			try {
				ShowComposer (book.List (), location.Account ?? Accounts.SelectedItem as MailAccount);
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				MessageBox.Show (this, ex.Message, "Cannot compose message", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OnReply (object sender, RoutedEventArgs e)
		{
			await ComposeResponseAsync (sender == ReplyAllButton || sender == ContextReplyAll ? ResponseKind.ReplyAll : ResponseKind.Reply);
		}

		void OnForwardMenu (object sender, RoutedEventArgs e)
		{
			ForwardButton.ContextMenu.PlacementTarget = ForwardButton;
			ForwardButton.ContextMenu.IsOpen = true;
		}

		async void OnForward (object sender, RoutedEventArgs e)
		{
			await ComposeResponseAsync (sender == ForwardAttachment ? ResponseKind.ForwardAttachment : ResponseKind.Forward);
		}

		async void OnEditDraft (object sender, RoutedEventArgs e)
		{
			var folder = location;

			if (preparingResponse || !IsDraftFolder (folder) || FolderTree.SelectedLocation != folder ||
				Messages.SelectedItem is not IFolderEntry row)
				return;

			e.Handled = true;
			preparingResponse = true;
			UpdateResponseButtons ();

			try {
				var accounts = book.List ();
				var preferred = folder.Account;

				if (row is ArchiveRow local) {
					var accountId = archive!.GetDraftAccount (local.EmailId, local.Uid);

					preferred = accounts.FirstOrDefault (a => a.Id == accountId);
				}

				using var stream = await OpenDraftSourceAsync (GetFolderSource (folder), row);
				using var draft = await Task.Run (() => MimeMessage.Load (stream, MimeContentStorage.Source));

				if (!IsVisible || deliveryStop.IsCancellationRequested || FolderTree.SelectedLocation != folder ||
					Messages.SelectedItem is not IFolderEntry current || ConversationRow.Key (current) != ConversationRow.Key (row))
					return;

				if (!ComposerMessage.CanEditDraft (draft))
					throw new NotSupportedException ("This draft has a MIME body the editor cannot preserve. The original draft has not been changed.");

				ComposerMessage.TakeFilingId (draft);

				var revision = row switch {
					ArchiveRow saved => new DraftRevision (saved.EmailId, saved.Uid),
					InboxRow remote when remote.Uid.IsValid && remote.Uid.Validity != 0 && folder.Account != null =>
						new DraftRevision (Guid.Empty, 0, folder.Account.Id, folder.Folder, remote.Uid.Validity, remote.Uid.Id),
					_ => throw new InvalidOperationException ("Refresh Drafts before editing this message.")
				};

				ShowComposer (accounts, preferred, draft, archive!.GetDraftReplyTarget (revision), revision);
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				MessageBox.Show (this, ex.Message, "Cannot edit draft", MessageBoxButton.OK, MessageBoxImage.Error);
			} finally {
				preparingResponse = false;
				UpdateResponseButtons ();
			}
		}

		async Task<Stream> OpenDraftSourceAsync (IFolderSource source, IFolderEntry row)
		{
			try {
				return await Task.Run (() => source.OpenContent (row));
			} catch (FileNotFoundException) when (row is InboxRow && !deliveryStop.IsCancellationRequested) {
				// The selection's queued reader downloads a missing IMAP body before this retry.
				return await OpenAttachmentSourceAsync (source, row);
			}
		}

		ReplyTarget? CaptureReplyTarget (Location folder, IFolderEntry row)
		{
			if (row is ArchiveRow local) {
				var mailbox = GetLocalFolder (folder);
				return new ReplyTarget (mailbox.Id, null, null, mailbox.UidValidity, checked ((uint) local.Uid));
			}

			if (row is InboxRow remote && remote.Uid.IsValid && remote.Uid.Validity != 0 && folder.Account is { } account)
				return new ReplyTarget (null, account.Id, folder.Folder, remote.Uid.Validity, remote.Uid.Id);

			return null;
		}

		/// <summary>
		/// Builds a reply or forward from the original MIME message rather than the reader's rendered preview.
		/// </summary>
		/// <remarks>
		/// Reading the source and preparing attachments can outlast the selection. Only open the composer
		/// if the reader still points to the source for which the command was issued.
		/// </remarks>
		async Task ComposeResponseAsync (ResponseKind kind)
		{
			var source = Body.OriginalSource;
			var folder = location;

			if (source == null || preparingResponse || Messages.SelectedItem is not IFolderEntry row || FolderTree.SelectedLocation != folder)
				return;

			preparingResponse = true;
			UpdateResponseButtons ();

			try {
				bool replying = kind is ResponseKind.Reply or ResponseKind.ReplyAll;
				var target = replying ? CaptureReplyTarget (folder, row) : null;
				var selection = replying ? await Body.SelectedTextAsync () : null;

				using var stream = await source ();
				using var original = await Task.Run (() => MimeMessage.Load (stream, MimeContentStorage.Source));

				if (Body.OriginalSource != source || FolderTree.SelectedLocation != folder || Messages.SelectedItem is not IFolderEntry)
					return;

				var accounts = book.List ();
				var identities = accounts.Select (a => a.EmailAddress ?? a.Login);
				var recipients = original.To.Mailboxes.Concat (original.Cc.Mailboxes).Select (m => m.Address).ToHashSet (StringComparer.OrdinalIgnoreCase);
				var preferred = folder.Account ?? accounts.FirstOrDefault (a => recipients.Contains (a.EmailAddress ?? a.Login))
					?? Accounts.SelectedItem as MailAccount;

				using var initial = await Task.Run (() => MessageResponse.Create (original, kind, selection, identities));

				if (IsVisible && Body.OriginalSource == source && FolderTree.SelectedLocation == folder &&
					Messages.SelectedItem is IFolderEntry current && ConversationRow.Key (current) == ConversationRow.Key (row))
					ShowComposer (accounts, preferred, initial, target);
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or COMException or JsonException) {
				MessageBox.Show (this, ex.Message, "Cannot prepare message", MessageBoxButton.OK, MessageBoxImage.Error);
			} finally {
				preparingResponse = false;
				UpdateResponseButtons ();
			}
		}
	}
}
