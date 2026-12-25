// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Text;
using MimeKit.Utils;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Composes a message for local drafts or the local submission queue.
	/// </summary>
	/// <remarks>
	/// Saving serializes the editor contents as a MIME message. Queueing that message is
	/// separate from SMTP submission, so closing the editor does not cancel a queued send.
	/// The formatted body is edited as HTML in an <see cref="HtmlEditor"/>; reading it is asynchronous,
	/// so saving, sending and printing capture the body before serializing it.
	/// </remarks>
	internal partial class ComposerWindow : Window
	{
		readonly DispatcherTimer autosave = new DispatcherTimer { Interval = TimeSpan.FromSeconds (30) };
		readonly ObservableCollection<ComposerAttachment> attachments;
		readonly MimeMessage? initial;
		readonly MailAccount? draftOwner;
		readonly LocalStore store;
		readonly ReplyTarget? replyTarget;
		readonly string compositionId;
		readonly string? draftHtml;

		(ArchiveRow Row, DateTimeOffset Deadline, TimeSpan Delay)? pendingSend;
		CancellationTokenSource? foregroundSave;
		Task<string?>? backgroundSave;
		MessageImportance importance;
		DraftRevision? revision;
		string? plainSnapshot;
		string plainSignature = "";
		bool signatureFormatChanged;
		bool requestDeliveryReceipt;
		bool requestReadReceipt;
		string? sensitivity;
		long savedVersion;
		long editVersion;
		bool bodyEdited;
		bool sign;
		bool pgpSign;
		bool encrypt;
		bool completed;
		bool closing;
		bool busy;

		/// <summary>
		/// Gets whether this editor committed any draft, including an automatic save.
		/// </summary>
		/// <value>True if the folder view may need refreshing when the editor closes.</value>
		internal bool SavedDraft { get; private set; }

		/// <summary>
		/// Gets whether this editor queued a message for immediate or scheduled submission.
		/// </summary>
		/// <value>True after the Outbox entry is committed, regardless of whether SMTP has accepted the message.</value>
		internal bool Queued { get; private set; }

		/// <summary>
		/// Gets the host's nonmodal Undo Send prompt.
		/// </summary>
		/// <remarks>
		/// The editor stays hidden with its source-backed parts alive until the host confirms
		/// cancellation or the deadline passes. Only a committed cancellation resumes editing.
		/// </remarks>
		/// <value>A callback taking the queued membership, UTC deadline and original delay, or null to send immediately.</value>
		internal Func<ArchiveRow, DateTimeOffset, TimeSpan, Task<bool>>? OfferUndoSendAsync { get; init; }

		/// <summary>
		/// Gets the original envelope protocol so reopened encrypted drafts never fall back to plaintext.
		/// </summary>
		/// <value>True for OpenPGP, false for S/MIME, or null if no encrypted draft was opened.</value>
		internal bool? OriginalDraftUsesPgp { get; init; }

		/// <summary>
		/// Gets whether a pre-addressed message should open with the caret in the subject field.
		/// </summary>
		/// <value>True to focus the subject instead of the body when the To field is populated.</value>
		internal bool FocusSubjectOnOpen { get; init; }

		/// <summary>
		/// Gets the draft revision being edited, including a replacement created by autosave.
		/// </summary>
		/// <value>The current draft membership, or null if the composition has no saved revision.</value>
		internal DraftRevision? CurrentRevision => revision;

		/// <summary>
		/// Gets the callback that opens folder assignment settings from the composer.
		/// </summary>
		/// <remarks>
		/// Accepting the settings reloads the account choices without discarding the message being composed.
		/// </remarks>
		/// <value>The account review callback, or null if folder review is unavailable.</value>
		internal Func<MailAccount, Window, Task<List<SendingIdentity>?>>? ReviewFolders { get; init; }

		SendingIdentity? SelectedSender {
			get { return AccountList.SelectedItem as SendingIdentity; }
		}

		/// <summary>
		/// Gets the account whose signatures apply to the selected From address, including aliases.
		/// </summary>
		internal Guid? SendingAccountId => SelectedSender?.Account.Id;

		/// <summary>
		/// Gets the callback that opens Mail settings with this composer as the owner, optionally focusing signatures.
		/// </summary>
		/// <value>A callback taking the owner and a flag to select signatures, or null to disable the settings commands.</value>
		internal Action<Window, bool>? OpenMailSettings { get; init; }

		/// <summary>
		/// Refreshes the compose surfaces when the window's resolved background changes with the theme.
		/// </summary>
		/// <param name="change">The property that changed and its old and new values.</param>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);

			if (change.Property == BackgroundProperty && IsLoaded)
				ApplyComposeSurfaces ();
		}

		bool IsDarkCompose => !SystemTheme.HighContrast && Background is ISolidColorBrush { Color: { R: < 128, G: < 128, B: < 128 } };

		void ApplyComposeSurfaces ()
		{
			bool dark = IsDarkCompose;
			IBrush? surface = dark ? new SolidColorBrush (Color.FromRgb (0x29, 0x29, 0x29)) :
				this.TryFindResource ("SolidBackgroundFillColorQuarternaryBrush", ActualThemeVariant, out var value) ? value as IBrush : null;

			Resources["ComposeSurface"] = surface ?? Brushes.Transparent;
			Resources["ComposeToolbarStrip"] = dark ? new SolidColorBrush (Color.FromRgb (0x14, 0x14, 0x14)) : Brushes.Transparent;
			UpdateEmojiTheme ();
		}

		/// <summary>
		/// Prepares the editor for a new message or a prepopulated reply or forward.
		/// </summary>
		/// <remarks>
		/// MimeKit entities from <paramref name="initial"/> can be serialized again on save.
		/// Keep any streams backing those entities open and unchanged while the editor is in use.
		/// </remarks>
		/// <param name="store">The local destination store.</param>
		/// <param name="accounts">The available sender identities.</param>
		/// <param name="preferred">The identity to select if available.</param>
		/// <param name="initial">Optional initial message. The caller retains ownership and keeps it available until the dialog closes.</param>
		public ComposerWindow (LocalStore store, IReadOnlyList<MailAccount> accounts, MailAccount? preferred, MimeMessage? initial = null)
			: this (store, accounts.Select (SendingIdentity.FromAccount).ToArray (), preferred, initial, null, null, initial != null, null)
		{
		}

		/// <summary>
		/// Opens an editor with the captured reply membership, optionally continuing an existing draft.
		/// </summary>
		/// <remarks>
		/// The caller owns the initial message and its attachments until the dialog closes. A reopened draft
		/// never defaults to an unrelated account if its original sending profile is unavailable.
		/// </remarks>
		/// <param name="store">Local store for drafts and queued submissions.</param>
		/// <param name="identities">Available From addresses and their owning accounts.</param>
		/// <param name="preferred">The preferred sending profile or the owner of the draft.</param>
		/// <param name="initial">Borrowed message supplying the initial content, or null for a blank message.</param>
		/// <param name="target">Original membership to mark Answered after acceptance, or null for a message that is not a tracked reply.</param>
		/// <param name="revision">Membership of the draft being edited, or null for a new composition.</param>
		/// <param name="response">Whether a new composition uses the reply or forward signature.</param>
		/// <param name="replyTo">Original message whose recipients guide the initial From choice for a reply.</param>
		internal ComposerWindow (LocalStore store, IReadOnlyList<SendingIdentity> identities, MailAccount? preferred, MimeMessage? initial,
			ReplyTarget? target, DraftRevision? revision, bool response, MimeMessage? replyTo)
		{
			InitializeComponent ();
			Loaded += (_, _) => ApplyComposeSurfaces ();
			PasteMenu.PasteFailed += message => Status.Text = message;
			PasteMenu.Attach (HtmlField);
			TableMenu.Editor = HtmlField;
			HtmlField.PasteRequested += (_, e) => PasteMenu.PasteIntoEditor (HtmlField, e.Html, e.Text, Preferences.User.DefaultHtmlPaste);

			this.store = store;
			this.initial = initial;
			this.revision = revision;
			replyTarget = target;
			compositionId = initial?.MessageId ?? MimeUtils.GenerateMessageId ();

			bool editingDraft = revision != null;

			pgpMode = ComposerMessage.ReadEncryptionMode (editingDraft ? initial : null);
			encrypt = (editingDraft ? initial?.Headers[ComposerMessage.EncryptionDraftHeader] : null) switch {
				"yes" => true,
				"no" => false,
				_ => Preferences.User.EncryptByDefault
			};

			sign = (editingDraft ? initial?.Headers[ComposerMessage.SigningDraftHeader] : null) switch {
				"yes" => true,
				"no" or "openpgp" => false,
				_ => Preferences.User.SignByDefault
			};

			pgpSign = editingDraft && initial?.Headers[ComposerMessage.SigningDraftHeader] == "openpgp";

			UpdateSecurityLabel ();
			SetImportance (editingDraft && initial != null ? initial.Importance : MessageImportance.Normal);

			sensitivity = editingDraft ? initial?.Headers[HeaderId.Sensitivity] : null;
			requestReadReceipt = editingDraft && initial != null && ComposerMessage.RequestsReadReceipt (initial);
			requestDeliveryReceipt = editingDraft && initial?.Headers[AccountSignIn.DeliveryReceiptHeader] == "yes";

			string emptyTitle = editingDraft ? "Edit draft" : Title ?? "";
			draftHtml = editingDraft ? initial?.HtmlBody : null;

			WindowSizePreference.Attach (this, "composerWindowSize");

			AccountList.ItemsSource = identities;
			AccountList.SelectedItem = ComposerMessage.SelectSender (identities, preferred?.Id, editingDraft ? initial : null, replyTo);

			if (editingDraft)
				draftOwner = identities.FirstOrDefault (identity => identity.Account.Id == preferred?.Id)?.Account;

			if (identities.Count == 0)
				Status.Text = "No sending account is configured. You can still save a local draft.";

			ToField.Text = editingDraft ? ComposerMessage.DraftAddresses (initial!, HeaderId.To) : ComposerMessage.FormatRecipients (initial?.To ?? []);
			CcField.Text = editingDraft ? ComposerMessage.DraftAddresses (initial!, HeaderId.Cc) : ComposerMessage.FormatRecipients (initial?.Cc ?? []);
			BccField.Text = editingDraft ? ComposerMessage.DraftAddresses (initial!, HeaderId.Bcc) : ComposerMessage.FormatRecipients (initial?.Bcc ?? []);

			if (BccField.Text.Length > 0 || Preferences.User.AlwaysShowBcc)
				ShowBcc ();

			RecipientMatches.AddHandler (Button.ClickEvent, OnRecipientSuggestionClick);

			foreach (var field in new[] { ToField, CcField, BccField }) {
				CommitRecipients (field, true);

				field.TextChanged += (_, _) => UpdateSendActions ();
				field.PropertyChanged += OnRecipientInputChanged;
				field.GotFocus += (_, _) => RefreshRecipientSuggestions (field);
				field.LostFocus += (_, _) => {
					CloseRecipientSuggestions ();
					CommitRecipients (field);
				};
				field.AddHandler (KeyDownEvent, OnRecipientKey, RoutingStrategies.Tunnel);
				field.AddHandler (TextInputEvent, OnRecipientText, RoutingStrategies.Tunnel);
			}

			foreach (var row in new[] { ToRow, CcRow, BccFieldRow })
				row.PointerPressed += OnRecipientRowClick;

			UpdateSendActions ();

			Title = emptyTitle;
			SubjectField.TextChanged += (_, _) => Title = string.IsNullOrWhiteSpace (SubjectField.Text) ? emptyTitle : SubjectField.Text;
			SubjectField.Text = initial?.Subject ?? "";
			BodyField.Text = initial?.TextBody ?? "";
			FormatList.SelectedIndex = (editingDraft ? draftHtml != null : Preferences.User.DefaultComposeFormat == TextFormat.Html) ? 0 : 1;

			if (editingDraft) {
				Status.Text = "Editing saved draft." +
					(SelectedSender == null ? " Choose an available From address before sending." : "");
			}

			InitializeFormatting ();
			UpdateBodyEditor ();
			if (draftHtml != null && !LoadDraftHtml (draftHtml, ComposerMessage.ReadDraftPictures (initial!)))
				Status.Text += " Editing the body may simplify imported HTML formatting.";

			var signatureAccount = SendingAccountId;

			if (!editingDraft)
				InsertDefaultSignature (response);

			attachments = new ObservableCollection<ComposerAttachment> (ComposerAttachment.FromMessage (initial));
			AttachmentList.ItemsSource = attachments;

			UpdateAttachments ();

			Loaded += (_, _) => UpdateFolderSettings ();
			Loaded += (_, _) => FileSettings.IsEnabled = OpenMailSettings != null;

			AccountList.SelectionChanged += (_, _) => {
				CloseRecipientSuggestions ();

				if (!editingDraft && !signatureFormatChanged && SendingAccountId is { } account && account != signatureAccount) {
					signatureAccount = account;
					InsertDefaultSignature (response);
				}

				foreach (var field in new[] { ToField, CcField, BccField }) {
					if (field.IsFocused)
						RefreshRecipientSuggestions (field);
				}

				editVersion++;
				UpdateSendActions (recipientsEdited: false);
				UpdateFolderSettings ();
			};

			FormatList.SelectionChanged += (_, _) => OnFormatChanged ();

			HtmlField.ContentChanged += (_, _) => {
				bodyEdited = true;
				editVersion++;
			};

			foreach (var field in new[] { ToField, CcField, BccField, SubjectField, BodyField })
				field.PropertyChanged += OnDraftFieldChanged;

			Closing += OnClosing;
			Deactivated += (_, _) => {
				CloseRecipientSuggestions ();

				foreach (var field in new[] { ToField, CcField, BccField })
					CommitRecipients (field);
			};

			Activated += (_, _) => RefreshRecipientLocks (keepPreview: true);
			autosave.Tick += OnAutosave;
			Loaded += (_, _) => autosave.Start ();

			Closed += (_, _) => {
				CloseRecipientSuggestions ();

				lookupVersion++;
				autosave.Stop ();
				DisposeEmojiBrowser ();
				HtmlField.Close ();
			};

			Opened += (_, _) => {
				if (RecipientText (ToField).Length == 0)
					ToField.Focus ();
				else if (FocusSubjectOnOpen)
					SubjectField.Focus ();
				else
					FocusBody ();
			};

			AddHandler (KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
		}

		void OnDraftFieldChanged (object? sender, AvaloniaPropertyChangedEventArgs e)
		{
			// TextChanged is queued and can report constructor assignments after tracking starts.
			if (e.Property != TextBox.TextProperty)
				return;

			if (sender == BodyField)
				bodyEdited = true;

			editVersion++;
		}

		async void OnWindowKeyDown (object? sender, KeyEventArgs e)
		{
			if (ClosePrompt.IsVisible && e.Key == Key.Escape) {
				e.Handled = true;
				ResumeEditing ();
				return;
			}

			if (OnRecipientSuggestionKey (e) || OnEmojiSuggestionKey (e))
				return;

			bool inBody = HtmlField.IsKeyboardFocusWithin || e.Source == HtmlField;
			bool primary = e.KeyModifiers == KeyModifiers.Control || (OperatingSystem.IsMacOS () && e.KeyModifiers == KeyModifiers.Meta);

			if (e.Key == Key.S && primary) {
				e.Handled = true;
				await SaveAsync (true);
			} else if (e.Key == Key.K && primary && inBody) {
				e.Handled = true;
				await EditLinkAsync ();
			} else if (e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.A or Key.L or Key.P) {
				// The former access keys of the attachment, link and picture buttons.
				e.Handled = true;
				if (e.Key == Key.A)
					OnAttach (AttachButton, e);
				else if (FormatList.SelectedIndex == 0 && e.Key == Key.L)
					await EditLinkAsync ();
				else if (FormatList.SelectedIndex == 0)
					OnInsertPicture (InsertPictureButton, e);
			} else if (e.Key == Key.Tab && inBody && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift) {
				// The body does not accept tabs; move focus like the former rich-text box did.
				e.Handled = true;
				HtmlField.CompleteUrl ();

				var next = FocusManager?.FindNextElement (e.KeyModifiers == KeyModifiers.Shift ? NavigationDirection.Previous : NavigationDirection.Next,
					new FindNextElementOptions { FocusedElement = HtmlField });
				next?.Focus (NavigationMethod.Tab);
			} else if (e.Key == Key.Escape && !FileMenu.IsSubMenuOpen && !EmojiPopup.IsOpen && !AccountList.IsDropDownOpen &&
				!FormatList.IsDropDownOpen && !FontList.IsDropDownOpen && !SizeList.IsDropDownOpen) {
				e.Handled = true;

				if (EmojiPane.IsVisible)
					CloseEmojiPane ();
				else
					Close ();
			}
		}

		void FocusBody ()
		{
			if (FormatList.SelectedIndex == 0)
				HtmlField.FocusEditor ();
			else
				BodyField.Focus ();
		}

		void UpdateFolderSettings ()
		{
			FolderSettings.IsVisible = ReviewFolders != null && SelectedSender?.Account is { } account &&
				account.Provider != MailHost.Pop3 && (string.IsNullOrEmpty (account.Sent) || string.IsNullOrEmpty (account.Drafts));
			FromSelector.IsVisible = !(AccountList.ItemCount == 1 && AccountList.SelectedItem != null && !Preferences.User.AlwaysShowFrom);
			FromRow.IsVisible = FromSelector.IsVisible || FolderSettings.IsVisible;
		}

		async void OnReviewFolders (object? sender, RoutedEventArgs e)
		{
			try {
				if (ReviewFolders == null || SelectedSender is not { } selected ||
					await ReviewFolders (selected.Account, this) is not { } identities)
					return;

				AccountList.ItemsSource = identities;
				AccountList.SelectedItem = identities.Find (identity => identity.Account.Id == selected.Account.Id &&
					identity.Address.Equals (selected.Address, StringComparison.OrdinalIgnoreCase));
				UpdateFolderSettings ();
			} catch (Exception ex) when (MainWindow.IsConnectionError (ex)) {
				Status.Text = "Cannot reload sending identities: " + ex.Message;
			}
		}

		void UpdateAttachments ()
		{
			AttachmentPanel.IsVisible = attachments.Count > 0;
		}

		async void OnFormatChanged ()
		{
			// A converted body no longer has the original automatic signature boundaries.
			signatureFormatChanged = true;
			bodyEdited = true;
			await UpdateBodyEditorAsync ();
			editVersion++;
		}

		void UpdateBodyEditor ()
		{
			bool html = FormatList.SelectedIndex == 0;

			if (html)
				HtmlField.SetText (BodyField.Text ?? string.Empty);

			HtmlField.IsVisible = html;
			BodyField.IsVisible = !html;
		}

		async Task UpdateBodyEditorAsync ()
		{
			bool html = FormatList.SelectedIndex == 0;

			// Converting back unchanged text would discard the formatting it was converted from.
			if (html && BodyField.Text != plainSnapshot) {
				HtmlField.SetText (BodyField.Text ?? string.Empty);
			} else if (!html && HtmlField.IsVisible) {
				try {
					BodyField.Text = plainSnapshot = await HtmlField.GetTextAsync ();
				} catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) {
					Status.Text = "Cannot convert the formatted body: " + ex.Message;
				}
			}

			HtmlField.IsVisible = html;
			BodyField.IsVisible = !html;
			FocusBody ();
		}

		void ShowBcc ()
		{
			BccRow.IsVisible = true;
			ShowBccButton.IsVisible = false;
		}

		void OnShowBcc (object? sender, RoutedEventArgs e)
		{
			ShowBcc ();
			BccField.Focus ();
		}

		void SetImportance (MessageImportance value)
		{
			importance = value;
			HighImportance.IsChecked = value == MessageImportance.High;
			LowImportance.IsChecked = value == MessageImportance.Low;
		}

		void OnImportance (object? sender, RoutedEventArgs e)
		{
			var value = sender == HighImportance ? MessageImportance.High : MessageImportance.Low;
			var next = importance == value ? MessageImportance.Normal : value;

			// The menu may toggle the check mark itself after this handler; settle it afterwards.
			Dispatcher.UIThread.Post (() => SetImportance (next));
			importance = next;
			editVersion++;
		}

		void OnFileSettings (object? sender, RoutedEventArgs e)
		{
			OpenMailSettings?.Invoke (this, false);
		}

		async void OnMessageOptions (object? sender, RoutedEventArgs e)
		{
			var dialog = new MessageOptionsWindow (sensitivity, requestReadReceipt, requestDeliveryReceipt);

			if (await dialog.ShowDialog<bool?> (this) != true)
				return;

			if ((dialog.SensitivityList.SelectedItem as ComboBoxItem)?.Tag is string value && !string.Equals (sensitivity ?? "normal", value, StringComparison.OrdinalIgnoreCase)) {
				sensitivity = value == "normal" ? null : value;
				editVersion++;
			}
			if (requestReadReceipt != (dialog.ReadReceipt.IsChecked == true)) {
				requestReadReceipt = dialog.ReadReceipt.IsChecked == true;
				editVersion++;
			}
			if (requestDeliveryReceipt != (dialog.DeliveryReceipt.IsChecked == true)) {
				requestDeliveryReceipt = dialog.DeliveryReceipt.IsChecked == true;
				editVersion++;
			}
		}

		void UpdateSecurityLabel ()
		{
			SignMessage.IsChecked = sign;
			EncryptMessage.IsChecked = encrypt;
			PgpSignMessage.IsChecked = pgpSign;
			SigningOff.IsChecked = !pgpSign && !sign;
			PgpSignMessage.IsEnabled = !encrypt;
			EncryptMessage.IsEnabled = !pgpSign;
			SignMessage.IsEnabled = pgpMode != PgpEncryptionMode.Require;
			PgpRequire.IsEnabled = !sign;
			PgpRequire.IsChecked = !encrypt && pgpMode == PgpEncryptionMode.Require;
			EncryptionOff.IsChecked = !encrypt && pgpMode == PgpEncryptionMode.Off;
			PgpAutomatic.IsChecked = !encrypt && pgpMode == PgpEncryptionMode.Automatic;

			bool pgpRequired = pgpMode == PgpEncryptionMode.Require;
			EncryptedShield.IsVisible = encrypt || pgpRequired || displayedPlan?.Encrypt == true;
			SigningSeal.IsVisible = sign || pgpSign;

			EncryptionTipRow.IsVisible = EncryptedShield.IsVisible;
			SigningTipRow.IsVisible = SigningSeal.IsVisible;
			NoSecurityTip.IsVisible = !EncryptionTipRow.IsVisible && !SigningTipRow.IsVisible;
			EncryptionTipText.Text = encrypt ? "Encrypt with S/MIME." : pgpRequired ? "Encrypt with OpenPGP." : "Automatically encrypt with OpenPGP.";
			SigningTipText.Text = sign ? "Digitally sign using S/MIME." : "Digitally sign using OpenPGP.";

			var description = "Message security:" + (EncryptionTipRow.IsVisible ? " " + EncryptionTipText.Text : string.Empty) +
				(SigningTipRow.IsVisible ? " " + SigningTipText.Text : string.Empty) + (NoSecurityTip.IsVisible ? " " + NoSecurityTip.Text : string.Empty);
			Avalonia.Automation.AutomationProperties.SetName (SecurityButton, description);
		}

		void OnSecurityChoice (object? sender, RoutedEventArgs e)
		{
			if (sender == PgpRequire || sender == EncryptionOff || sender == PgpAutomatic || sender == EncryptMessage) {
				encrypt = sender == EncryptMessage;
				pgpMode = sender == PgpRequire ? PgpEncryptionMode.Require : sender == PgpAutomatic ? PgpEncryptionMode.Automatic : PgpEncryptionMode.Off;
			} else if (sender == PgpSignMessage || sender == SignMessage || sender == SigningOff) {
				sign = sender == SignMessage;
				pgpSign = sender == PgpSignMessage;
			}

			RefreshRecipientLocks ();
			Dispatcher.UIThread.Post (UpdateSecurityLabel);
			editVersion++;
		}

		void OnMenu (object? sender, RoutedEventArgs e)
		{
			var button = (Button) sender!;

			if (button.ContextMenu is not { } menu)
				return;

			if (menu == PasteMenu)
				PasteMenu.Target = TopLevel.GetTopLevel (this)?.FocusManager?.GetFocusedElement ();

			menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
			menu.Open (button);
		}

		void OnUndo (object? sender, RoutedEventArgs e)
		{
			if (TopLevel.GetTopLevel (this)?.FocusManager?.GetFocusedElement () is TextBox box)
				box.Undo ();
			else if (HtmlField.IsVisible)
				HtmlField.ExecCommand ("undo");
		}

		void OnRedo (object? sender, RoutedEventArgs e)
		{
			if (TopLevel.GetTopLevel (this)?.FocusManager?.GetFocusedElement () is TextBox box)
				box.Redo ();
			else if (HtmlField.IsVisible)
				HtmlField.ExecCommand ("redo");
		}

		async void OnPaste (object? sender, RoutedEventArgs e)
		{
			if (TopLevel.GetTopLevel (this)?.FocusManager?.GetFocusedElement () is TextBox box)
				box.Paste ();
			else if (HtmlField.IsVisible)
				await PasteMenu.PasteClipboardAsync (HtmlField, Preferences.User.DefaultHtmlPaste);
		}

		void InsertEmoji (string glyph)
		{
			if (FormatList.SelectedIndex == 0) {
				HtmlField.InsertText (glyph);
				HtmlField.FocusEditor ();
			} else {
				BodyField.SelectedText = glyph;
				BodyField.Focus ();
			}
		}

		void OnPrepareSignatures (object? sender, ItemsControl menu)
		{
			menu.Items.Clear ();

			try {
				foreach (var signature in Preferences.User.GetSignatures (SendingAccountId)) {
					var item = new MenuItem { Header = new TextBlock { Text = signature.Name }, Tag = signature };
					item.Click += OnInsertSignature;
					menu.Items.Add (item);
				}
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Status.Text = "Cannot read signatures: " + ex.Message;
			}

			if (menu.Items.Count > 0)
				menu.Items.Add (new Separator ());

			var manage = new MenuItem { Header = "Signatures...", IsEnabled = OpenMailSettings != null };
			manage.Click += (_, _) => OpenMailSettings?.Invoke (this, true);
			menu.Items.Add (manage);
		}

		void OnInsertSignature (object? sender, RoutedEventArgs e)
		{
			if (sender is not MenuItem { Tag: MailSignature signature })
				return;

			try {
				if (FormatList.SelectedIndex == 0) {
					HtmlField.InsertHtml (signature.Html, signature.Pictures);
					HtmlField.FocusEditor ();
				} else {
					BodyField.SelectedText = SignatureText (signature.Html);
					BodyField.Focus ();
				}
			} catch (Exception ex) when (ex is ArgumentException or IOException or FormatException or NotSupportedException) {
				Status.Text = "Cannot insert signature: " + ex.Message;
			}
		}

		void InsertDefaultSignature (bool response)
		{
			try {
				var signatures = Preferences.User.GetSignatures (SendingAccountId);
				var signature = signatures.FirstOrDefault (s => response ? s.DefaultForResponses : s.DefaultForNewMessages);

				if (FormatList.SelectedIndex == 0) {
					HtmlField.SetDefaultSignature (signature, response);
					return;
				}

				var body = BodyField.Text ?? "";
				var quote = response ? initial?.TextBody ?? "" : "";
				var suffix = plainSignature + quote;

				// Only replace an intact automatic signature, never text the sender has edited.
				if (!body.EndsWith (suffix, StringComparison.Ordinal))
					return;

				int caret = BodyField.CaretIndex;

				plainSignature = signature == null ? "" : Environment.NewLine + SignatureText (signature.Html);
				BodyField.Text = body[..^suffix.Length] + plainSignature + quote;
				BodyField.CaretIndex = Math.Min (caret, body.Length - suffix.Length);
			} catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or FormatException or NotSupportedException) {
				Status.Text = "Cannot load the default signature: " + ex.Message;
			}
		}

		async void OnAttach (object? sender, RoutedEventArgs e)
		{
			var files = await StorageProvider.OpenFilePickerAsync (new FilePickerOpenOptions {
				AllowMultiple = true,
				Title = "Attach file",
				FileTypeFilter = [new FilePickerFileType ("All files") { Patterns = ["*"] }]
			});

			try {
				foreach (var file in files) {
					if (file.TryGetLocalPath () is not { } path)
						continue;

					attachments.Add (ComposerAttachment.FromFile (path));
					editVersion++;
				}
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Status.Text = "Cannot attach file: " + ex.Message;
			}

			UpdateAttachments ();
		}

		void OnRemove (object? sender, RoutedEventArgs e)
		{
			if (sender is MenuItem { DataContext: ComposerAttachment attachment }) {
				attachments.Remove (attachment);
				editVersion++;
				UpdateAttachments ();
			}
		}

		async void OnClosing (object? sender, WindowClosingEventArgs e)
		{
			if (completed || Queued)
				return;

			if (closing || busy) {
				e.Cancel = true;
				if (foregroundSave != null) {
					foregroundSave.Cancel ();
					Status.Text = "Stopping preparation if the message has not yet been filed…";
				}
				return;
			}

			if (backgroundSave == null && editVersion == savedVersion)
				return;

			e.Cancel = true;
			closing = true;
			Editor.IsEnabled = false;

			// Allow this Closing event to return before a completed autosave closes the window.
			await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);
			if (backgroundSave != null)
				await backgroundSave;
			if (editVersion == savedVersion) {
				CompleteClose ();
				return;
			}

			ClosePrompt.IsVisible = true;
			SaveAndClose.Focus ();
		}

		async void OnSaveAndClose (object? sender, RoutedEventArgs e)
		{
			ClosePrompt.IsVisible = false;
			if (await PersistAsync (true, null) == null)
				CompleteClose ();
			else
				ResumeEditing ();
		}

		void OnDiscardAndClose (object? sender, RoutedEventArgs e)
		{
			CompleteClose ();
		}

		void CompleteClose ()
		{
			completed = true;
			Close ();
		}

		void OnCancelClose (object? sender, RoutedEventArgs e)
		{
			ResumeEditing ();
		}

		void ResumeEditing ()
		{
			ClosePrompt.IsVisible = false;
			Editor.IsEnabled = true;
			closing = false;
			FocusBody ();
		}

		async void OnAutosave (object? sender, EventArgs e)
		{
			if (busy || closing || completed || Queued || backgroundSave != null || editVersion == savedVersion)
				return;

			backgroundSave = PersistAsync (true, null);
			try {
				await backgroundSave;
			} finally {
				backgroundSave = null;
			}
		}

		async void OnDraft (object? sender, RoutedEventArgs e)
		{
			await SaveAsync (true);
		}

		async void OnSend (object? sender, RoutedEventArgs e)
		{
			if (!await ConfirmSendAsync () || await SaveAsync (false) != null)
				return;

			if (pendingSend is { } pending && OfferUndoSendAsync != null) {
				Queued = true;
				pendingSend = null;
				revision = null;
				autosave.Stop ();
				Hide ();

				if (await OfferUndoSendAsync (pending.Row, pending.Deadline, pending.Delay)) {
					// Queueing retired the old draft, even when the text hasn't changed.
					Queued = false;
					savedVersion = -1;
					DraftSavedAt.Text = string.Empty;
					Status.Text = "Send canceled.";
					Show ();
					autosave.Start ();
					Activate ();
					return;
				}
			}

			Finish ();
		}

		/// <summary>
		/// Asks for confirmation when the body mentions an attachment but none is attached.
		/// </summary>
		/// <remarks>
		/// The former spelling review is not offered: Chromium's spell checker marks errors in the page but does not
		/// expose them to scripts, so the composer cannot tell whether the body still contains a mistake.
		/// </remarks>
		async Task<bool> ConfirmSendAsync ()
		{
			if (attachments.Count == 0 && Preferences.User.WarnMissingAttachment) {
				string text;

				try {
					text = HtmlField.IsVisible ? await HtmlField.GetTextAsync (true) : BodyField.Text ?? string.Empty;
				} catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) {
					text = string.Empty;
				}

				if (ComposerMessage.MentionsAttachment (text)) {
					var prompt = new SendReviewWindow ("Missing attachment?", "Your message mentions an attachment, but no file is attached.");
					if (await prompt.ShowDialog<bool?> (this) != true)
						return false;
				}
			}

			return true;
		}

		async void OnSchedule (object? sender, RoutedEventArgs e)
		{
			if (!await ConfirmSendAsync ())
				return;

			var dialog = new ScheduleSendWindow (time => SaveAsync (false, time));
			if (await dialog.ShowDialog<bool?> (this) == true)
				Finish ();
		}

		void Finish ()
		{
			Queued = true;
			CompleteClose ();
		}

		async Task<string?> SaveAsync (bool draft, DateTimeOffset? scheduled = null)
		{
			if (busy || closing || completed || Queued)
				return "A save is already in progress.";

			busy = true;
			Editor.IsEnabled = false;

			using var stop = new CancellationTokenSource ();
			foregroundSave = stop;

			try {
				if (backgroundSave != null)
					await backgroundSave;
				if (stop.IsCancellationRequested)
					return Status.Text = "Canceled. Your message is still open.";
				if (draft && revision != null && savedVersion == editVersion)
					return null;
				return await PersistAsync (draft, scheduled, stop.Token);
			} finally {
				foregroundSave = null;
				Editor.IsEnabled = true;
				busy = false;
			}
		}

		async Task<ComposerMessage> CaptureMessageAsync (bool draft)
		{
			bool html = FormatList.SelectedIndex == 0;
			var content = html ? await HtmlField.CaptureAsync () : null;
			var identity = SelectedSender;
			var account = identity?.Account ?? (draft ? draftOwner : null);

			return new ComposerMessage (account, RecipientText (ToField), RecipientText (CcField),
				RecipientText (BccField), SubjectField.Text ?? string.Empty, content?.Text ?? BodyField.Text ?? string.Empty, html ? TextFormat.Html : TextFormat.Plain,
				attachments.ToArray (), initial) {
				Identity = identity,
				DraftHtml = html && !bodyEdited ? draftHtml : null,
				Html = content == null ? null : DraftDocument (content.Html),
				Pictures = content?.Pictures ?? [],
				Importance = importance,
				Sensitivity = sensitivity,
				RequestReadReceipt = requestReadReceipt,
				RequestDeliveryReceipt = requestDeliveryReceipt,
				Encrypt = encrypt,
				OriginalDraftUsesPgp = OriginalDraftUsesPgp,
				ProtectDraftBody = (pgp, body, token) => MainWindow.EncryptDraftBody (account, body, pgp, token),
				EncryptionMode = pgpMode,
				Sign = sign,
				SignWithOpenPgp = pgpSign,
				CompositionId = compositionId
			};
		}

		async void OnExportMessage (object? sender, RoutedEventArgs e)
		{
			if (busy || closing || completed)
				return;

			using var stop = new CancellationTokenSource ();

			busy = true;

			try {
				var file = await StorageProvider.SaveFilePickerAsync (new FilePickerSaveOptions {
					Title = "Save message as",
					SuggestedFileName = ReaderAttachment.MessageFileName (SubjectField.Text ?? string.Empty),
					DefaultExtension = "eml",
					ShowOverwritePrompt = true,
					FileTypeChoices = [new FilePickerFileType ("Email messages (*.eml)") { Patterns = ["*.eml"] }]
				});

				if (file?.TryGetLocalPath () is not { } path)
					return;

				Editor.IsEnabled = false;
				foregroundSave = stop;

				if (backgroundSave != null)
					await backgroundSave;

				stop.Token.ThrowIfCancellationRequested ();

				var message = await CaptureMessageAsync (true);

				Status.Text = "Exporting message…";
				await Task.Run (() => message.ExportTo (path, stop.Token));
				Status.Text = "Message exported.";
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				Status.Text = "Export canceled.";
			} catch (Exception ex) when (OpenPgpProfile.IsKeyError (ex) || ex is TimeoutException) {
				Status.Text = "Cannot export message: " + ex.Message;
			} finally {
				foregroundSave = null;
				Editor.IsEnabled = true;
				busy = false;
			}
		}

		async Task<string?> PersistAsync (bool draft, DateTimeOffset? scheduled, CancellationToken cancellationToken = default)
		{
			using var action = ActionTiming.Begin (draft ? "ComposerWindow.SaveDraft" : "ComposerWindow.Queue");
			long version = editVersion;
			char[]? passphrase = null;

			Status.Text = draft ? "Saving draft…" : scheduled.HasValue ? "Scheduling message…" : "Preparing to send…";

			try {
				var message = await CaptureMessageAsync (draft);
				var directory = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Composition");
				Func<MimeEntity, CancellationToken, MultipartSigned>? signer = null;
				var preview = displayedPlan;
				var owner = OwnedWindows.OfType<ScheduleSendWindow> ().FirstOrDefault () as Window ?? this;
				EncryptionPlan? plan = null;

				if (!draft && message.SignWithOpenPgp) {
					var account = message.Account ?? throw new FormatException ("Choose a sending account.");
					var mailbox = message.Identity?.Address ?? account.EmailAddress ?? account.Login;
					var keys = new OpenPgpKeyStore (Path.GetDirectoryName (directory)!);
					var fingerprint = keys.GetPreferredFingerprint (account.Id) ?? throw new InvalidOperationException (
						"Select a personal key for this account in Settings → Mail → OpenPGP.");
					var dialog = new UnlockSigningKeyWindow (mailbox, fingerprint);

					passphrase = await dialog.ShowDialog<char[]?> (owner);

					if (passphrase == null)
						return Status.Text = "Signing canceled. Your message has not been queued.";

					signer = (body, token) => {
						var key = keys.GetPersonalSigningKey (account.Id, mailbox, fingerprint, OpenPgpProfile.UnprotectSecret);
						return ComposerMessage.SignOpenPgp (body, key, passphrase, token);
					};
				}

				if (!draft && (message.Encrypt || (!message.Sign && message.EncryptionMode != PgpEncryptionMode.Off &&
					(message.EncryptionMode == PgpEncryptionMode.Require || preview?.Encrypt == true || Preferences.User.AutoEncryptOpenPgp)))) {
					var check = await Task.Run (() => CheckSubmission (message, preview, cancellationToken), cancellationToken);

					cancellationToken.ThrowIfCancellationRequested ();

					if (check.Problems.Count != 0) {
						var dialog = new EncryptionProblemsWindow (message.Encrypt ? "S/MIME" : "OpenPGP", check.Problems);
						await dialog.ShowDialog (owner);
						RefreshRecipientLocks ();
						return Status.Text = "Encryption is required. Your message has not been queued.";
					}

					plan = check.Plan;
					message = message with { EncryptWithOpenPgp = plan.Encrypt };
				}

				var delay = !draft && !scheduled.HasValue && OfferUndoSendAsync != null
					? TimeSpan.FromSeconds (Preferences.User.UndoSendSeconds) : TimeSpan.Zero;
				var (row, deadline) = await Task.Run (() => message.SaveWithDelay (store, draft, directory, cancellationToken, delay,
					scheduled, replyTarget, revision, signer, plan?.Keys));

				if (deadline.HasValue) {
					pendingSend = (row, deadline.Value, delay);
				} else if (draft) {
					revision = message.Account is { Provider: not MailHost.Pop3 } account
						? new DraftRevision (row.EmailId, row.Uid, account.Id, account.Drafts)
						: new DraftRevision (row.EmailId, row.Uid);
					savedVersion = version;
					SavedDraft = true;
					DraftSavedAt.Text = $"Draft saved at {DateTime.Now:t}";
					Status.Text = version == editVersion ? "" : "Newer edits are not saved yet.";
				}

				return null;
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				return Status.Text = "Canceled. Your message is still open.";
			} catch (Exception ex) when (OpenPgpProfile.IsKeyError (ex) || ex is TimeoutException) {
				if (!draft)
					RefreshRecipientLocks ();
				return Status.Text = (draft ? "Cannot save draft: " : scheduled.HasValue ? "Cannot schedule message: " : "Cannot send message: ") + ex.Message;
			} finally {
				if (passphrase != null)
					Array.Clear (passphrase);
			}
		}

		/// <summary>
		/// Wraps an editor fragment in the document sent as the HTML body, carrying the editor's default font.
		/// </summary>
		/// <remarks>
		/// The marker attribute lets <see cref="LoadDraftHtml"/> unwrap the fragment again when the draft is reopened.
		/// </remarks>
		string DraftDocument (string fragment)
		{
			return "<html><body><div " + DraftBodyAttribute + "=\"1\" style=\"font-family:" + WebUtility.HtmlEncode (MailFont.CssFamily (HtmlField.DefaultFamily)) +
				";font-size:" + HtmlField.DefaultPoints.ToString (System.Globalization.CultureInfo.InvariantCulture) + "pt\">" + fragment + "</div></body></html>";
		}
	}
}
