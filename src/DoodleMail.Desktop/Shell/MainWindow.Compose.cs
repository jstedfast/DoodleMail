// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text.Json;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Cryptography;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly HashSet<ComposerWindow> composers = [];
		bool preparingResponse;

		void UpdateResponseButtons ()
		{
			bool selected = !preparingResponse && Messages.SelectedItem is IFolderEntry && FolderTree.SelectedLocation == location;
			bool enabled = selected && Body.OriginalSource != null;

			ReplyButton.IsEnabled = ReplyAllButton.IsEnabled = ForwardButton.IsEnabled = enabled;
			Body.SetCardResponsesEnabled (enabled);
			ContextReply.IsEnabled = ContextReplyAll.IsEnabled = ContextForward.IsEnabled = singleContextMessage && enabled;
			ContextSave.IsEnabled = singleContextMessage && Body.CanSave;
			EditDraftButton.IsVisible = ContextEditDraft.IsVisible = IsDraftFolder (MessageFolder);
			EditDraftButton.IsEnabled = selected;
			ContextEditDraft.IsEnabled = singleContextMessage && selected;
		}

		static bool IsDraftFolder (Location folder)
		{
			return folder is { Kind: Destination.Local, LocalId: LocalMailbox.Drafts } ||
				folder is { Kind: Destination.Account, Account: { Provider: not MailHost.Pop3 } account } && folder.Folder == account.Drafts;
		}

		async Task ShowComposerAsync (IReadOnlyList<SendingIdentity> identities, MailAccount? preferred, MimeMessage? initial = null,
			ReplyTarget? target = null, DraftRevision? revision = null, bool response = false,
			bool? originalDraftUsesPgp = null, bool focusSubjectOnOpen = false, MimeMessage? replyTo = null, ReadOnlyMemory<char> replyBody = default)
		{
			var composer = new ComposerWindow (archive!, identities, preferred, initial, target, revision, response, replyTo) {
				ReviewFolders = async (account, owner) => await ShowAccountAsync (account, owner, true) is { } profiles
					? book.GetSendingIdentities (profiles) : null,
				OpenMailSettings = ShowSettings,
				OfferUndoSendAsync = OfferUndoSendAsync,
				OriginalDraftUsesPgp = originalDraftUsesPgp,
				FocusSubjectOnOpen = focusSubjectOnOpen
			};

			if (replyTo != null && !replyBody.IsEmpty)
				Scout.AttachReply (composer, composer.DraftWithScout, composer.ReplyPopup, replyBody);

			var closed = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			composer.Closed += (_, _) => closed.TrySetResult ();
			composers.Add (composer);

			try {
				composer.Show ();

				// The caller keeps source-backed MIME parts alive until the editor is finished.
				await closed.Task;
			} finally {
				composers.Remove (composer);
			}

			if (deliveryStop.IsCancellationRequested || (!composer.Queued && !composer.SavedDraft))
				return;

			RefreshCompositionFolders ();
		}

		void RefreshCompositionFolders ()
		{
			try {
				var drafts = archive!.GetFolder (LocalMailbox.Drafts);

				FolderTree.SetUnread (new Location (Destination.Local, Folder: drafts.Name, LocalId: drafts.Id), drafts.UnreadCount);
				FolderTree.SetUnread (new Location (Destination.Outbox), archive.GetFolder (LocalMailbox.Outbox).UnreadCount);

				if (location.Kind == Destination.Outbox || IsDraftFolder (MessageFolder))
					OnRefreshFolder (this, new RoutedEventArgs ());
			} catch (Exception ex) when (IsConnectionError (ex)) {
				ShowTemporaryStatus ("Cannot refresh Drafts and Outbox: " + ex.Message);
			}
		}

		async void OnNewMail (object sender, RoutedEventArgs e)
		{
			try {
				await ShowComposerAsync (book.GetSendingIdentities (book.List ()), location.Account ?? lastAccount);
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotComposeMessage, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		MailAccount? ContactSendingAccount (List<MailAccount> accounts, MailAccount? account)
		{
			return account == null ? location.Account ?? lastAccount :
				accounts.Find (item => item.Id == account.Id) ?? throw new InvalidOperationException ("This account no longer exists.");
		}

		async void ShareContact (MailAccount? account, IReadOnlyList<CachedContact> contacts)
		{
			try {
				var accounts = book.List ();
				var preferred = ContactSendingAccount (accounts, account);
				using var initial = ComposerMessage.CreateContactShare (contacts);

				await ShowComposerAsync (book.GetSendingIdentities (accounts), preferred, initial);
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotShareContact, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void ComposeToContact (MailAccount? account, IReadOnlyList<ContactAddress> recipients, string? listName = null)
		{
			try {
				var accounts = book.List ();
				var preferred = ContactSendingAccount (accounts, account);
				using var initial = ComposerMessage.CreateContactMessage (recipients, listName);

				await ShowComposerAsync (book.GetSendingIdentities (accounts), preferred, initial, focusSubjectOnOpen: true);
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or FormatException) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotComposeMessage, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OnReaderLink (string destination)
		{
			try {
				if (destination.StartsWith ("mailto:", StringComparison.OrdinalIgnoreCase)) {
					using var initial = ReaderLink.CreateMessage (destination);

					await ShowComposerAsync (book.GetSendingIdentities (book.List ()), location.Account ?? lastAccount, initial,
						focusSubjectOnOpen: string.IsNullOrWhiteSpace (initial.Subject));
				} else if (!DesktopLauncher.Open (destination)) {
					throw new InvalidOperationException ("The system could not open the default web browser.");
				}
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or FormatException or NotSupportedException or System.ComponentModel.Win32Exception) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotOpenLink, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OnReply (object sender, RoutedEventArgs e)
		{
			await ComposeResponseAsync (sender == ReplyAllButton || sender == ContextReplyAll ? ResponseKind.ReplyAll : ResponseKind.Reply);
		}

		void OnForwardMenu (object sender, RoutedEventArgs e)
		{
			ForwardButton.ContextMenu?.Open (ForwardButton);
		}

		async void OnForward (object sender, RoutedEventArgs e)
		{
			await ComposeResponseAsync (sender == ForwardAttachment ? ResponseKind.ForwardAttachment : ResponseKind.Forward);
		}

		async void OnEditDraft (object? sender, RoutedEventArgs e)
		{
			var folder = MessageFolder;

			if (preparingResponse || !IsDraftFolder (folder) || FolderTree.SelectedLocation != location ||
				Messages.SelectedItem is not IFolderEntry display)
				return;

			var row = Membership (display);

			e.Handled = true;

			bool preparing = true;
			preparingResponse = true;
			UpdateResponseButtons ();

			try {
				var accounts = book.List ();
				var identities = book.GetSendingIdentities (accounts);
				var preferred = folder.Account;

				if (row is ArchiveRow local) {
					var accountId = archive!.GetDraftAccount (local.EmailId, local.Uid);

					preferred = accounts.FirstOrDefault (a => a.Id == accountId);
				}

				using var stream = await OpenDraftSourceAsync (MessageSource (folder, display), row);
				using var draft = await Task.Run (() => MimeMessage.Load (stream, MimeContentStorage.Source));

				if (!IsVisible || deliveryStop.IsCancellationRequested || FolderTree.SelectedLocation != location || MessageFolder != folder ||
					Messages.SelectedItem is not IFolderEntry current || ConversationRow.Key (current) != ConversationRow.Key (display))
					return;

				var revision = row switch {
					ArchiveRow saved => new DraftRevision (saved.EmailId, saved.Uid),
					InboxRow remote when remote.Uid.IsValid && remote.Uid.Validity != 0 && folder.Account != null =>
						new DraftRevision (Guid.Empty, 0, folder.Account.Id, folder.Folder, remote.Uid.Validity, remote.Uid.Id),
					_ => throw new InvalidOperationException ("Refresh Drafts before editing this message.")
				};

				if (composers.FirstOrDefault (window => window.CurrentRevision == revision ||
					(revision.EmailId != Guid.Empty && window.CurrentRevision?.EmailId == revision.EmailId)) is { } existing) {
					existing.Activate ();
					return;
				}

				bool? originalDraftUsesPgp = null;

				if (draft.Body is MultipartEncrypted || draft.Body is ApplicationPkcs7Mime { SecureMimeType: SecureMimeType.EnvelopedData or SecureMimeType.Unknown }) {
					if (preferred == null && draft.From.Count == 1 && draft.From[0] is MailboxAddress from) {
						var matches = identities.Where (identity => identity.Address.Equals (from.Address, StringComparison.OrdinalIgnoreCase)).ToList ();

						if (matches.Count == 1)
							preferred = matches[0].Account;
					}

					bool pgp = draft.Body is MultipartEncrypted;

					if (!await DecryptDraftAsync (draft, preferred, pgp, deliveryStop.Token))
						return;

					if (!IsVisible || deliveryStop.IsCancellationRequested || FolderTree.SelectedLocation != location || MessageFolder != folder ||
						Messages.SelectedItem is not IFolderEntry selected || ConversationRow.Key (selected) != ConversationRow.Key (display))
						return;

					originalDraftUsesPgp = pgp;
				}

				if (!ComposerMessage.CanEditDraft (draft))
					throw new NotSupportedException ("This draft has a MIME body the editor cannot preserve. The original draft has not been changed.");

				ComposerMessage.TakeFilingId (draft);
				preparing = preparingResponse = false;
				UpdateResponseButtons ();

				await ShowComposerAsync (identities, preferred, draft, archive!.GetDraftReplyTarget (revision), revision, originalDraftUsesPgp: originalDraftUsesPgp);
			} catch (OperationCanceledException) when (deliveryStop.IsCancellationRequested) {
				return;
			} catch (Exception ex) when (IsConnectionError (ex) || OpenPgpProfile.IsKeyError (ex) || ex is PrivateKeyNotFoundException) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotEditDraft, MessageBoxButton.OK, MessageBoxImage.Error);
			} finally {
				if (preparing) {
					preparingResponse = false;
					UpdateResponseButtons ();
				}
			}
		}

		async Task<bool> DecryptDraftAsync (MimeMessage draft, MailAccount? account, bool pgp, CancellationToken cancellationToken)
		{
			if (!pgp) {
				await Task.Run (() => {
					using var context = MailSecurity.CreateContext ();
					ComposerMessage.DecryptDraft (draft, context, cancellationToken);
				}, cancellationToken);

				return true;
			}

			var keys = IncomingAutocrypt.Keys;
			var fingerprint = account == null ? null : keys.GetPreferredFingerprint (account.Id);

			if (account == null || fingerprint == null)
				throw new InvalidOperationException ("Select the personal key for this draft's account in Settings → Mail → OpenPGP.");

			var dialog = new UnlockSigningKeyWindow (account.EmailAddress ?? account.Login, fingerprint, decrypt: true);
			var passphrase = await dialog.ShowDialog<char[]?> (this);

			if (passphrase == null)
				return false;

			try {
				await Task.Run (() => {
					var ring = keys.ReadPersonalKeyRing (fingerprint, OpenPgpProfile.UnprotectSecret);
					using var context = new OfflineOpenPgpContext (password: _ => new string (passphrase), personal: ring);

					ComposerMessage.DecryptDraft (draft, context, cancellationToken);
				}, cancellationToken);

				return true;
			} finally {
				Array.Clear (passphrase);
			}
		}

		/// <summary>
		/// Encrypts the draft body for the sending account alone, without signing or resolving recipient keys.
		/// </summary>
		/// <remarks>
		/// Only the MIME body, including attachments, is protected. The caller retains the original
		/// body and is responsible for inserting the encrypted entity into the saved draft.
		/// </remarks>
		/// <param name="account">Selected sending account whose email address or login identifies the draft owner.</param>
		/// <param name="body">Complete unencrypted MIME body of the draft.</param>
		/// <param name="pgp">True for the account's preferred OpenPGP key; false for its S/MIME certificate.</param>
		/// <param name="cancellationToken">Cancels encryption of the draft body.</param>
		/// <returns>A new OpenPGP or S/MIME entity encrypted to the draft owner.</returns>
		/// <exception cref="InvalidOperationException">
		/// No sending mailbox can be determined, or the account lacks a usable personal key or certificate for the selected format.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Draft encryption was canceled.
		/// </exception>
		internal static MimeEntity EncryptDraftBody (MailAccount? account, MimeEntity body, bool pgp, CancellationToken cancellationToken)
		{
			if (account == null || !MailboxAddress.TryParse (account.EmailAddress ?? account.Login, out var mailbox))
				throw new InvalidOperationException ("Choose a sending account before saving this encrypted draft.");

			if (!pgp) {
				using var context = new OutgoingSecureMimeContext ();
				return context.EncryptDraft (mailbox, body, cancellationToken);
			}

			var keys = IncomingAutocrypt.Keys;
			var fingerprint = keys.GetPreferredFingerprint (account.Id);

			if (fingerprint == null || keys.ResolvePersonalEncryptionKey (account.Id, mailbox, fingerprint, OpenPgpProfile.UnprotectSecret) is not { } key)
				throw new InvalidOperationException ("A usable personal OpenPGP encryption key is required to save this encrypted draft.");

			return ComposerMessage.EncryptOpenPgp (body, [key.Key], cancellationToken);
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
		async Task ComposeResponseAsync (ResponseKind kind, IFolderEntry? card = null)
		{
			var source = card == null ? Body.OriginalSource : Body.CardSource (card);
			var row = card ?? ReaderEntry;
			var folder = (row as SearchHit)?.Folder ?? location;

			if (source == null || preparingResponse || row == null || FolderTree.SelectedLocation != location)
				return;

			bool preparing = true;

			preparingResponse = true;
			UpdateResponseButtons ();

			try {
				bool replying = kind is ResponseKind.Reply or ResponseKind.ReplyAll;
				var target = replying ? CaptureReplyTarget (folder, Membership (row)) : null;
				var selection = replying ? await Body.SelectedTextAsync (card) : null;

				using var stream = await source ();
				using var original = await Task.Run (() => MimeMessage.Load (stream, MimeContentStorage.Source));

				if ((card == null ? Body.OriginalSource : Body.CardSource (card)) != source || FolderTree.SelectedLocation != location ||
					(card == null && ReaderFolder != folder) || Messages.SelectedItem is not IFolderEntry)
					return;

				var identities = book.GetSendingIdentities (book.List ());
				var recipients = original.To.Mailboxes.Concat (original.Cc.Mailboxes).Select (m => m.Address).ToHashSet (StringComparer.OrdinalIgnoreCase);
				var preferred = folder.Account ?? identities.FirstOrDefault (identity => recipients.Contains (identity.Address))?.Account
					?? lastAccount;

				using var initial = await Task.Run (() => MessageResponse.Create (original, kind, selection, identities.Select (identity => identity.Address)));

				if (IsVisible && (card == null ? Body.OriginalSource : Body.CardSource (card)) == source && FolderTree.SelectedLocation == location &&
					(card != null || ReaderFolder == folder && ReaderEntry is { } current && ConversationRow.Key (current) == ConversationRow.Key (row)) && !deliveryStop.IsCancellationRequested) {
					preparing = preparingResponse = false;
					UpdateResponseButtons ();

					await ShowComposerAsync (identities, preferred, initial, target, response: true, replyTo: replying ? original : null,
						replyBody: replying ? Body.ReplyBody (card) : default);
				}
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or JsonException) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotPrepareMessage, MessageBoxButton.OK, MessageBoxImage.Error);
			} finally {
				if (preparing) {
					preparingResponse = false;
					UpdateResponseButtons ();
				}
			}
		}
	}
}
