// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using MimeKit;
using MimeKit.Text;
using MimeKit.Utils;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Composes a message for local drafts or the local submission queue.
	/// </summary>
	/// <remarks>
	/// Saving serializes the editor contents as a MIME message. Queueing that message is
	/// separate from SMTP submission, so closing the editor does not cancel a queued send.
	/// </remarks>
	public partial class ComposerWindow : Window
	{
		readonly DispatcherTimer autosave = new DispatcherTimer { Interval = TimeSpan.FromSeconds (30) };
		readonly ObservableCollection<ComposerAttachment> attachments;
		readonly MimeMessage? initial;
		readonly LocalStore store;
		readonly ReplyTarget? replyTarget;
		readonly string compositionId;
		readonly string? draftHtml;

		CancellationTokenSource? foregroundSave;
		Task<string?>? backgroundSave;
		MessageImportance importance;
		DraftRevision? revision;
		bool requestDeliveryReceipt;
		bool requestReadReceipt;
		string? sensitivity;
		long savedVersion;
		long editVersion;
		bool bodyEdited;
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
		internal bool Queued { get; private set; }

		/// <summary>
		/// Gets the draft revision being edited, including a replacement created by autosave.
		/// </summary>
		internal DraftRevision? CurrentRevision => revision;

		/// <summary>
		/// Gets the callback that opens folder assignment settings from the composer.
		/// </summary>
		/// <remarks>
		/// Accepting the settings reloads the account choices without discarding the message being composed.
		/// </remarks>
		/// <value>The account review callback, or null if folder review is unavailable.</value>
		internal Func<MailAccount, Window, Task<List<MailAccount>?>>? ReviewFolders { get; init; }

		/// <summary>
		/// Gets the callback that opens Mail settings with this composer as the owner, optionally focusing signatures.
		/// </summary>
		internal Action<Window, bool>? OpenMailSettings { get; init; }

		/// <summary>
		/// Refreshes the compose surfaces when the window's resolved theme changes.
		/// </summary>
		/// <param name="e">The property that changed and its old and new values.</param>
		protected override void OnPropertyChanged (DependencyPropertyChangedEventArgs e)
		{
			base.OnPropertyChanged (e);

			if (e.Property == BackgroundProperty && IsLoaded)
				ApplyComposeSurfaces ();
		}

		bool IsDarkCompose => !SystemParameters.HighContrast && Background is SolidColorBrush { Color: { R: < 128, G: < 128, B: < 128 } };

		void ApplyComposeSurfaces ()
		{
			bool dark = IsDarkCompose;
			var surface = dark ? new SolidColorBrush (Color.FromRgb (0x29, 0x29, 0x29)) : FindResource ("SolidBackgroundFillColorQuarternaryBrush");

			Resources["ComposeSurface"] = surface;
			Resources["ComposeToolbarStrip"] = dark ? new SolidColorBrush (Color.FromRgb (0x14, 0x14, 0x14)) : Brushes.Transparent;
			UpdateEmojiTheme ();

			foreach (var field in new[] { ToField, CcField, BccField, SubjectField, BodyField }) {
				if (dark) {
					field.SetResourceReference (Control.BackgroundProperty, "ComposeSurface");
					field.SetResourceReference (Control.ForegroundProperty, "TextFillColorPrimaryBrush");
				} else {
					field.ClearValue (Control.BackgroundProperty);
					field.ClearValue (Control.ForegroundProperty);
				}

				foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" }) {
					if (dark)
						field.Resources[key] = surface;
					else
						field.Resources.Remove (key);
				}
			}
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
			: this (store, accounts, preferred, initial, null, null)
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
		/// <param name="accounts">Available sender identities.</param>
		/// <param name="preferred">Sender to select if its profile is still available.</param>
		/// <param name="initial">Borrowed message supplying the initial content, or null for a blank message.</param>
		/// <param name="target">Original membership to mark Answered after acceptance, or null for a message that is not a tracked reply.</param>
		/// <param name="revision">Membership of the draft being edited, or null for a new composition.</param>
		internal ComposerWindow (LocalStore store, IReadOnlyList<MailAccount> accounts, MailAccount? preferred, MimeMessage? initial,
			ReplyTarget? target, DraftRevision? revision)
		{
			InitializeComponent ();
			Loaded += (_, _) => ApplyComposeSurfaces ();
			PasteMenu.PasteFailed += message => Status.Text = message;
			AccessKeyManager.Register ("A", AttachButton);
			AccessKeyManager.Register ("L", InsertLinkButton);
			AccessKeyManager.Register ("P", InsertPictureButton);

			this.store = store;
			this.initial = initial;
			this.revision = revision;
			replyTarget = target;
			compositionId = initial?.MessageId ?? MimeUtils.GenerateMessageId ();

			bool editingDraft = revision != null;
			EncryptMessage.IsChecked = (editingDraft ? initial?.Headers[ComposerMessage.EncryptionDraftHeader] : null) switch {
				"yes" => true,
				"no" => false,
				_ => Preferences.User.EncryptByDefault
			};
			SignMessage.IsChecked = (editingDraft ? initial?.Headers[ComposerMessage.SigningDraftHeader] : null) switch {
				"yes" => true,
				"no" => false,
				_ => Preferences.User.SignByDefault
			};
			UpdateSecurityLabel ();
			SetImportance (editingDraft && initial != null ? initial.Importance : MessageImportance.Normal);
			sensitivity = editingDraft ? initial?.Headers[HeaderId.Sensitivity] : null;
			requestReadReceipt = editingDraft && initial != null && ComposerMessage.RequestsReadReceipt (initial);
			requestDeliveryReceipt = editingDraft && initial?.Headers[AccountSignIn.DeliveryReceiptHeader] == "yes";
			string emptyTitle = editingDraft ? "Edit draft" : Title;
			draftHtml = editingDraft ? initial?.HtmlBody : null;

			WindowSizePreference.Attach (this, "composerWindowSize");

			AccountList.ItemsSource = accounts;
			AccountList.SelectedItem = accounts.FirstOrDefault (a => a.Id == preferred?.Id) ?? (editingDraft ? null : accounts.FirstOrDefault ());

			if (accounts.Count == 0)
				Status.Text = "No sending account is configured. You can still save a local draft.";

			ToField.Text = editingDraft ? ComposerMessage.DraftAddresses (initial!, HeaderId.To) : initial?.To.ToString () ?? "";
			CcField.Text = editingDraft ? ComposerMessage.DraftAddresses (initial!, HeaderId.Cc) : initial?.Cc.ToString () ?? "";
			BccField.Text = editingDraft ? ComposerMessage.DraftAddresses (initial!, HeaderId.Bcc) : initial?.Bcc.ToString () ?? "";

			if (BccField.Text.Length > 0 || Preferences.User.AlwaysShowBcc)
				ShowBcc ();

			foreach (var field in new[] { ToField, CcField, BccField }) {
				CommitRecipients (field, true);
				field.TextChanged += (_, _) => UpdateSendActions ();
			}

			UpdateSendActions ();

			Title = emptyTitle;
			SubjectField.TextChanged += (_, _) => Title = string.IsNullOrWhiteSpace (SubjectField.Text) ? emptyTitle : SubjectField.Text;
			SubjectField.Text = initial?.Subject ?? "";
			BodyField.Text = initial?.TextBody ?? "";
			FormatList.SelectedIndex = (editingDraft ? draftHtml != null : Preferences.User.DefaultComposeFormat == TextFormat.Html) ? 0 : 1;

			if (editingDraft) {
				Status.Text = "Editing saved draft." +
					(AccountList.SelectedItem == null ? " Choose a sending account before sending." : "");
			}

			InitializeFormatting ();
			UpdateBodyEditor ();
			if (draftHtml != null) {
				if (ComposerMessage.DraftRichText (initial!)?.Content is { } content) {
					using var rtf = content.Open ();
					RichContent.Load (rtf, DataFormats.Rtf);
					RestoreLineSpacing (draftHtml);
					RestorePictures (RichContent, ComposerMessage.ReadDraftPictures (initial!));
				} else {
					LoadDraftHtml (draftHtml);
					Status.Text += " Editing the body may simplify imported HTML formatting.";
				}
				HtmlField.CaretPosition = HtmlField.Document.ContentStart;
			}

			if (!editingDraft)
				InsertDefaultSignature (initial != null);

			DataObject.AddPastingHandler (HtmlField, PasteMenu.OnHtmlBodyPaste);

			attachments = new ObservableCollection<ComposerAttachment> (ComposerAttachment.FromMessage (initial));
			AttachmentList.ItemsSource = attachments;

			UpdateAttachments ();

			Loaded += (_, _) => UpdateFolderSettings ();
			Loaded += (_, _) => FileSettings.IsEnabled = OpenMailSettings != null;
			AccountList.SelectionChanged += (_, _) => {
				editVersion++;
				UpdateSendActions ();
				UpdateFolderSettings ();
			};
			FormatList.SelectionChanged += (_, _) => {
				bodyEdited = true;
				UpdateBodyEditor ();
				editVersion++;
			};
			HtmlField.TextChanged += (_, _) => {
				bodyEdited = true;
				editVersion++;
			};

			foreach (var field in new[] { ToField, CcField, BccField, SubjectField, BodyField })
				field.TextChanged += (_, _) => editVersion++;

			BodyField.TextChanged += (_, _) => bodyEdited = true;
			Closing += OnClosing;
			autosave.Tick += OnAutosave;
			Loaded += (_, _) => autosave.Start ();
			Closed += (_, _) => autosave.Stop ();
			Closed += (_, _) => DisposeEmojiBrowser ();
			ContentRendered += (_, _) => Keyboard.Focus (RecipientText (ToField).Length == 0 ? ToField : HtmlField.IsVisible ? HtmlField : BodyField);
			PreviewKeyDown += async (_, e) => {
				if (ClosePrompt.IsVisible && e.Key == Key.Escape) {
					e.Handled = true;
					ResumeEditing ();
					return;
				}
				if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) {
					e.Handled = true;
					if (!e.IsRepeat)
						await SaveAsync (true);
				} else if (e.Key == Key.Escape && !FileMenu.IsSubmenuOpen && !EmojiPopup.IsOpen && !AccountList.IsDropDownOpen && !FormatList.IsDropDownOpen && !FontList.IsDropDownOpen && !SizeList.IsDropDownOpen) {
					e.Handled = true;
					if (EmojiPane.IsVisible)
						CloseEmojiPane ();
					else
						Close ();
				}
			};
		}

		void UpdateFolderSettings ()
		{
			FolderSettings.Visibility = ReviewFolders != null && AccountList.SelectedItem is MailAccount account &&
				account.Provider != MailHost.Pop3 && (string.IsNullOrEmpty (account.Sent) || string.IsNullOrEmpty (account.Drafts))
				? Visibility.Visible : Visibility.Collapsed;
			FromSelector.Visibility = AccountList.Items.Count == 1 && AccountList.SelectedItem != null && !Preferences.User.AlwaysShowFrom
				? Visibility.Collapsed : Visibility.Visible;
			FromRow.Visibility = FromSelector.Visibility == Visibility.Visible ? Visibility.Visible : FolderSettings.Visibility;
		}

		async void OnReviewFolders (object sender, RoutedEventArgs e)
		{
			if (ReviewFolders != null && AccountList.SelectedItem is MailAccount account &&
				await ReviewFolders (account, this) is { } profiles) {
				AccountList.ItemsSource = profiles;
				AccountList.SelectedItem = profiles.FirstOrDefault (a => a.Id == account.Id);
				UpdateFolderSettings ();
			}
		}

		void UpdateAttachments ()
		{
			AttachmentPanel.Visibility = attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
		}

		TextRange RichContent {
			get {
				return new TextRange (HtmlField.Document.ContentStart, HtmlField.Document.ContentEnd);
			}
		}

		string RichText ()
		{
			return TrimFinalBreak (RichContent.Text);
		}

		static string TrimFinalBreak (string text)
		{
			// WPF includes the final paragraph terminator even in an empty document.
			return text.EndsWith ("\r\n", StringComparison.Ordinal) ? text[..^2] : text;
		}

		void UpdateBodyEditor ()
		{
			bool html = FormatList.SelectedIndex == 0;

			if (html && BodyField.Text != RichText ()) {
				HtmlField.Document.Blocks.Clear ();
				RichContent.Text = BodyField.Text;
				HtmlField.CaretPosition = HtmlField.Document.ContentStart;
			} else if (!html && HtmlField.Visibility == Visibility.Visible) {
				BodyField.Text = RichText ();
			}

			HtmlField.Visibility = Formatting.Visibility = html ? Visibility.Visible : Visibility.Collapsed;
			BodyField.Visibility = html ? Visibility.Collapsed : Visibility.Visible;
		}

		void ShowBcc ()
		{
			BccRow.Visibility = Visibility.Visible;
			ShowBccButton.Visibility = Visibility.Collapsed;
		}

		void OnRecipientLabelClick (object sender, MouseButtonEventArgs e)
		{
			if (sender is Label { Target: { } target })
				e.Handled = target.Focus ();
		}

		void OnShowBcc (object sender, RoutedEventArgs e)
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

		void OnImportance (object sender, RoutedEventArgs e)
		{
			var value = sender == HighImportance ? MessageImportance.High : MessageImportance.Low;
			SetImportance (((MenuItem) sender).IsChecked ? value : MessageImportance.Normal);
			editVersion++;
		}

		void OnFileSettings (object sender, RoutedEventArgs e)
		{
			OpenMailSettings?.Invoke (this, false);
		}

		void OnMessageOptions (object sender, RoutedEventArgs e)
		{
			var dialog = new MessageOptionsWindow (sensitivity, requestReadReceipt, requestDeliveryReceipt) { Owner = this };
			if (dialog.ShowDialog () != true)
				return;

			if (dialog.SensitivityList.SelectedValue is string value && !string.Equals (sensitivity ?? "normal", value, StringComparison.OrdinalIgnoreCase)) {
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
			SecurityLabel.Text = (SignMessage.IsChecked, EncryptMessage.IsChecked) switch {
				(true, true) => "Sign and encrypt",
				(true, false) => "Sign on send",
				(false, true) => "Encrypt on send",
				_ => "Security"
			};
		}

		void OnSecurityChoice (object sender, RoutedEventArgs e)
		{
			UpdateSecurityLabel ();
			editVersion++;
		}

		void OnMenu (object sender, RoutedEventArgs e)
		{
			var button = (Button) sender;
			button.ContextMenu.PlacementTarget = button;
			button.ContextMenu.IsOpen = true;
		}

		void InsertEmoji (string glyph)
		{
			if (FormatList.SelectedIndex == 0) {
				HtmlField.Selection.Text = glyph;
				HtmlField.CaretPosition = HtmlField.Selection.End;
				HtmlField.Focus ();
			} else {
				BodyField.SelectedText = glyph;
				BodyField.CaretIndex = BodyField.SelectionStart + BodyField.SelectionLength;
				BodyField.Focus ();
			}
		}

		void OnSignatureMenuOpened (object sender, RoutedEventArgs e)
		{
			var menu = (ContextMenu) sender;
			menu.Items.Clear ();

			try {
				foreach (var signature in Preferences.User.Signatures) {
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

		void OnInsertSignature (object sender, RoutedEventArgs e)
		{
			if (sender is MenuItem { Tag: MailSignature signature })
				InsertSignature (signature, false);
		}

		void InsertDefaultSignature (bool response)
		{
			try {
				if (Preferences.User.Signatures.FirstOrDefault (s => response ? s.DefaultForResponses : s.DefaultForNewMessages) is { } signature)
					InsertSignature (signature, true);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Status.Text = "Cannot load the default signature: " + ex.Message;
			}
		}

		void InsertSignature (MailSignature signature, bool belowMessage)
		{
			try {
				var document = new FlowDocument ();
				using var source = new MemoryStream (signature.Rtf, false);
				new TextRange (document.ContentStart, document.ContentEnd).Load (source, DataFormats.Rtf);

				// Exclude the RTF document's terminating paragraph break, not breaks within the signature.
				var content = new TextRange (document.ContentStart.GetInsertionPosition (LogicalDirection.Forward),
					document.ContentEnd.GetInsertionPosition (LogicalDirection.Backward));
				if (FormatList.SelectedIndex == 0) {
					using var stream = new MemoryStream ();
					content.Save (stream, DataFormats.Xaml);
					stream.Position = 0;
					if (belowMessage)
						HtmlField.CaretPosition = HtmlField.Document.ContentStart.GetInsertionPosition (LogicalDirection.Forward).InsertParagraphBreak ();
					HtmlField.Selection.Load (stream, DataFormats.Xaml);
					RestorePictures (HtmlField.Selection, signature.Pictures);
					HtmlField.CaretPosition = belowMessage ? HtmlField.Document.ContentStart : HtmlField.Selection.End;
					if (!belowMessage)
						HtmlField.Focus ();
				} else {
					if (belowMessage)
						BodyField.Select (0, 0);
					var text = content.Text;
					foreach (var picture in signature.Pictures)
						text = text.Replace (picture.Marker, "[Picture]", StringComparison.Ordinal);
					BodyField.SelectedText = belowMessage ? Environment.NewLine + text : text;
					BodyField.CaretIndex = belowMessage ? 0 : BodyField.SelectionStart + BodyField.SelectionLength;
					if (!belowMessage)
						BodyField.Focus ();
				}
			} catch (Exception ex) when (ex is ArgumentException or IOException or FormatException or NotSupportedException) {
				Status.Text = "Cannot insert signature: " + ex.Message;
			}
		}

		void OnAttach (object sender, RoutedEventArgs e)
		{
			var dialog = new OpenFileDialog { Multiselect = true, Title = "Attach file", Filter = "All files|*.*" };

			if (dialog.ShowDialog (this) != true)
				return;

			try {
				foreach (var path in dialog.FileNames) {
					attachments.Add (ComposerAttachment.FromFile (path));
					editVersion++;
				}
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Status.Text = "Cannot attach file: " + ex.Message;
			}

			UpdateAttachments ();
		}

		void OnRemove (object sender, RoutedEventArgs e)
		{
			if (sender is MenuItem { DataContext: ComposerAttachment attachment }) {
				attachments.Remove (attachment);
				editVersion++;
				UpdateAttachments ();
			}
		}

		async void OnClosing (object? sender, CancelEventArgs e)
		{
			if (completed)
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
			await Dispatcher.Yield ();
			if (backgroundSave != null)
				await backgroundSave;
			if (editVersion == savedVersion) {
				CompleteClose ();
				return;
			}

			ClosePrompt.Visibility = Visibility.Visible;
			SaveAndClose.Focus ();
		}

		async void OnSaveAndClose (object sender, RoutedEventArgs e)
		{
			ClosePrompt.Visibility = Visibility.Collapsed;
			if (await PersistAsync (true, null) == null)
				CompleteClose ();
			else
				ResumeEditing ();
		}

		void OnDiscardAndClose (object sender, RoutedEventArgs e)
		{
			CompleteClose ();
		}

		void CompleteClose ()
		{
			completed = true;
			Close ();
		}

		void OnCancelClose (object sender, RoutedEventArgs e)
		{
			ResumeEditing ();
		}

		void ResumeEditing ()
		{
			ClosePrompt.Visibility = Visibility.Collapsed;
			Editor.IsEnabled = true;
			closing = false;
			Keyboard.Focus (HtmlField.IsVisible ? HtmlField : BodyField);
		}

		async void OnAutosave (object? sender, EventArgs e)
		{
			if (busy || closing || completed || backgroundSave != null || editVersion == savedVersion)
				return;

			backgroundSave = PersistAsync (true, null);
			try {
				await backgroundSave;
			} finally {
				backgroundSave = null;
			}
		}

		async void OnDraft (object sender, RoutedEventArgs e)
		{
			await SaveAsync (true);
		}

		async void OnSend (object sender, RoutedEventArgs e)
		{
			if (ConfirmSend () && await SaveAsync (false) == null)
				Finish ();
		}

		bool ConfirmSend ()
		{
			if (attachments.Count == 0 && Preferences.User.WarnMissingAttachment) {
				var text = HtmlField.Visibility == Visibility.Visible ? UnquotedRichText () : BodyField.Text;

				if (ComposerMessage.MentionsAttachment (text)) {
					var prompt = new SendReviewWindow ("Missing attachment?", "Your message mentions an attachment, but no file is attached.") { Owner = this };
					if (prompt.ShowDialog () != true)
						return false;
				}
			}

			return ConfirmSpelling ();
		}

		string UnquotedRichText ()
		{
			var start = HtmlField.Document.ContentStart;
			var end = HtmlField.Document.ContentEnd;
			var text = new System.Text.StringBuilder ();
			var pos = start;

			while (pos != null && pos.CompareTo (end) < 0) {
				if (pos.GetPointerContext (LogicalDirection.Forward) == TextPointerContext.ElementStart &&
					pos.GetAdjacentElement (LogicalDirection.Forward) is Section { Tag: "blockquote" } quote) {
					text.AppendLine (new TextRange (start, pos).Text);
					start = pos = quote.ElementEnd;
				} else {
					pos = pos.GetNextContextPosition (LogicalDirection.Forward);
				}
			}

			return text.Append (new TextRange (start, end).Text).ToString ();
		}

		bool ConfirmSpelling ()
		{
			if (!Preferences.User.CheckSpellingBeforeSending)
				return true;

			TextRange? richError = null;
			int plainStart = -1;

			if (HtmlField.Visibility == Visibility.Visible) {
				var position = HtmlField.GetNextSpellingErrorPosition (HtmlField.Document.ContentStart, LogicalDirection.Forward);
				if (position == null || (richError = HtmlField.GetSpellingErrorRange (position)) == null)
					return true;
			} else {
				if (BodyField.Text.Length == 0)
					return true;
				plainStart = BodyField.GetNextSpellingErrorCharacterIndex (0, LogicalDirection.Forward);
				if (plainStart < 0)
					return true;
			}

			var prompt = new SendReviewWindow ("Check spelling", "The message body contains a possible spelling mistake.") { Owner = this };
			if (prompt.ShowDialog () == true)
				return true;

			if (richError != null) {
				HtmlField.Focus ();
				HtmlField.Selection.Select (richError.Start, richError.End);
			} else {
				BodyField.Focus ();
				BodyField.Select (plainStart, BodyField.GetSpellingErrorLength (plainStart));
				BodyField.ScrollToLine (BodyField.GetLineIndexFromCharacterIndex (plainStart));
			}

			return false;
		}

		void OnSchedule (object sender, RoutedEventArgs e)
		{
			if (!ConfirmSend ())
				return;

			ScheduleSendWindow dialog = new ScheduleSendWindow (time => SaveAsync (false, time)) { Owner = this };
			if (dialog.ShowDialog () == true)
				Finish ();
		}

		void Finish ()
		{
			Queued = true;
			CompleteClose ();
		}

		async Task<string?> SaveAsync (bool draft, DateTimeOffset? scheduled = null)
		{
			if (busy || closing || completed)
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

		ComposerMessage CaptureMessage ()
		{
			bool html = FormatList.SelectedIndex == 0;
			var snapshot = html ? CaptureRichBody (HtmlField.Document) : (Rtf: null, Text: BodyField.Text, Pictures: Array.Empty<ComposerPicture> ());

			return new ComposerMessage (AccountList.SelectedItem as MailAccount, RecipientText (ToField), RecipientText (CcField),
				RecipientText (BccField), SubjectField.Text, snapshot.Text, html ? TextFormat.Html : TextFormat.Plain,
				attachments.ToArray (), initial, snapshot.Rtf, html ? HtmlField.Document.FontFamily.Source : null) {
				DraftHtml = html && !bodyEdited && snapshot.Pictures.Length == 0 ? draftHtml : null,
				Pictures = snapshot.Pictures,
				ParagraphFormats = html ? Elements<Paragraph> (HtmlField.Document)
					.Select (p => (ParagraphSpacing (p), (string?) p.TextAlignment.ToString ().ToLowerInvariant (), p.FlowDirection == FlowDirection.RightToLeft, p.BorderThickness.Bottom > 0)).ToArray () : [],
				Importance = importance,
				Sensitivity = sensitivity,
				RequestReadReceipt = requestReadReceipt,
				RequestDeliveryReceipt = requestDeliveryReceipt,
				Encrypt = EncryptMessage.IsChecked,
				Sign = SignMessage.IsChecked,
				CompositionId = compositionId
			};
		}

		async void OnExportMessage (object sender, RoutedEventArgs e)
		{
			if (busy || closing || completed)
				return;

			var dialog = new SaveFileDialog { Title = "Save message as", FileName = ReaderAttachment.MessageFileName (SubjectField.Text),
				DefaultExt = ".eml", Filter = "Email messages (*.eml)|*.eml", OverwritePrompt = true };
			using var stop = new CancellationTokenSource ();

			busy = true;
			try {
				if (dialog.ShowDialog (this) != true)
					return;

				Editor.IsEnabled = false;
				foregroundSave = stop;
				if (backgroundSave != null)
					await backgroundSave;

				stop.Token.ThrowIfCancellationRequested ();
				var path = dialog.FileName;
				var message = CaptureMessage ();
				Status.Text = "Exporting message…";
				await Task.Run (() => message.ExportTo (path, stop.Token));
				Status.Text = "Message exported.";
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				Status.Text = "Export canceled.";
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException) {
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

			Status.Text = draft ? "Saving draft…" : scheduled.HasValue ? "Scheduling message…" : "Preparing to send…";

			try {
				var message = CaptureMessage ();
				var directory = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Composition");

				var row = await Task.Run (() => message.Save (store, draft, directory, cancellationToken, scheduled, replyTarget, revision));
				if (draft) {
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
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or
				ArgumentException or InvalidOperationException or KeyNotFoundException or SqliteException or NotSupportedException) {
				return Status.Text = (draft ? "Cannot save draft: " : scheduled.HasValue ? "Cannot schedule message: " : "Cannot send message: ") + ex.Message;
			}
		}
	}
}
