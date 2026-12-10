// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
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
		readonly ObservableCollection<ComposerAttachment> attachments;
		readonly MimeMessage? initial;
		readonly LocalStore store;
		readonly ReplyTarget? replyTarget;
		readonly string? draftHtml;
		readonly string compositionId;
		readonly DispatcherTimer autosave = new DispatcherTimer { Interval = TimeSpan.FromSeconds (30) };

		DraftRevision? revision;
		Task<string?>? backgroundSave;
		CancellationTokenSource? foregroundSave;
		long editVersion, savedVersion;
		bool busy, closing, completed, bodyEdited;

		/// <summary>
		/// Gets whether this editor committed any draft, including an automatic save.
		/// </summary>
		/// <value>True if the folder view may need refreshing when the editor closes.</value>
		internal bool SavedDraft { get; private set; }
		/// <summary>
		/// Gets the callback that opens folder assignment settings from the composer.
		/// </summary>
		/// <remarks>
		/// Accepting the settings reloads the account choices without discarding the message being composed.
		/// </remarks>
		/// <value>The account review callback, or null if folder review is unavailable.</value>
		internal Func<MailAccount, Window, Task<List<MailAccount>?>>? ReviewFolders { get; init; }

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

			this.store = store;
			this.initial = initial;
			this.revision = revision;
			replyTarget = target;
			compositionId = initial?.MessageId ?? MimeUtils.GenerateMessageId ();

			bool editingDraft = revision != null;
			draftHtml = editingDraft ? initial?.HtmlBody : null;

			WindowSizePreference.Attach (this, "composerWindowSize");

			AccountList.ItemsSource = accounts;
			AccountList.SelectedItem = accounts.FirstOrDefault (a => a.Id == preferred?.Id) ?? (editingDraft ? null : accounts.FirstOrDefault ());

			if (accounts.Count == 0)
				Status.Text = "No sending account is configured. You can still save a local draft.";

			ToField.Text = editingDraft ? ComposerMessage.DraftAddresses (initial!, HeaderId.To) : initial?.To.ToString () ?? "";
			CcField.Text = editingDraft ? ComposerMessage.DraftAddresses (initial!, HeaderId.Cc) : initial?.Cc.ToString () ?? "";
			BccField.Text = editingDraft ? ComposerMessage.DraftAddresses (initial!, HeaderId.Bcc) : initial?.Bcc.ToString () ?? "";

			if (BccField.Text.Length > 0)
				ShowBcc ();

			SubjectField.Text = initial?.Subject ?? "";
			BodyField.Text = initial?.TextBody ?? "";
			FormatList.SelectedIndex = (editingDraft ? draftHtml != null : Preferences.User.DefaultComposeFormat == TextFormat.Html) ? 0 : 1;

			if (editingDraft) {
				Title = "Edit draft";
				Status.Text = "Editing saved draft." +
					(AccountList.SelectedItem == null ? " Choose a sending account before sending." : "");
			}

			InitializeFormatting ();
			UpdateBodyEditor ();
			if (draftHtml != null) {
				if (ComposerMessage.DraftRichText (initial!)?.Content is { } content) {
					using var rtf = content.Open ();
					RichContent.Load (rtf, DataFormats.Rtf);
				} else {
					LoadDraftHtml (draftHtml);
					Status.Text += " Editing the body may simplify imported HTML formatting.";
				}
				HtmlField.CaretPosition = HtmlField.Document.ContentStart;
			}

			DataObject.AddPastingHandler (HtmlField, (_, e) => {
				// Paste text, not embedded objects that would need their own MIME parts.
				if (e.DataObject.GetDataPresent (DataFormats.UnicodeText))
					e.FormatToApply = DataFormats.UnicodeText;
				else
					e.CancelCommand ();
			});

			attachments = new ObservableCollection<ComposerAttachment> (ComposerAttachment.FromMessage (initial));
			AttachmentList.ItemsSource = attachments;

			UpdateAttachments ();

			Loaded += (_, _) => UpdateFolderSettings ();
			AccountList.SelectionChanged += (_, _) => {
				editVersion++;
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
			ContentRendered += (_, _) => Keyboard.Focus (ToField.Text.Length == 0 ? ToField : HtmlField.IsVisible ? HtmlField : BodyField);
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
				} else if (e.Key == Key.Escape && !AccountList.IsDropDownOpen && !FormatList.IsDropDownOpen && !FontList.IsDropDownOpen && !SizeList.IsDropDownOpen) {
					e.Handled = true;
					Close ();
				}
			};
		}

		void UpdateFolderSettings ()
		{
			FolderSettings.Visibility = ReviewFolders != null && AccountList.SelectedItem is MailAccount account &&
				account.Provider != MailHost.Pop3 && (string.IsNullOrEmpty (account.Sent) || string.IsNullOrEmpty (account.Drafts))
				? Visibility.Visible : Visibility.Collapsed;
		}

		async void OnReviewFolders (object sender, RoutedEventArgs e)
		{
			if (ReviewFolders != null && AccountList.SelectedItem is MailAccount account &&
				await ReviewFolders (account, this) is { } profiles) {
				AccountList.ItemsSource = profiles;
				AccountList.SelectedItem = profiles.FirstOrDefault (a => a.Id == account.Id);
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
			var text = RichContent.Text;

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

		void OnShowBcc (object sender, RoutedEventArgs e)
		{
			ShowBcc ();
			BccField.Focus ();
		}

		void OnMenu (object sender, RoutedEventArgs e)
		{
			var button = (Button) sender;
			button.ContextMenu.PlacementTarget = button;
			button.ContextMenu.IsOpen = true;
		}

		void OnAttach (object sender, RoutedEventArgs e)
		{
			var dialog = new OpenFileDialog { Multiselect = true, Title = "Attach files", Filter = "All files|*.*" };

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
			if (await SaveAsync (false) == null)
				Finish ();
		}

		void OnSchedule (object sender, RoutedEventArgs e)
		{
			ScheduleSendWindow dialog = new ScheduleSendWindow (time => SaveAsync (false, time)) { Owner = this };
			if (dialog.ShowDialog () == true)
				Finish ();
		}

		void Finish ()
		{
			completed = true;
			DialogResult = true;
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

		async Task<string?> PersistAsync (bool draft, DateTimeOffset? scheduled, CancellationToken stop = default)
		{
			using var action = ActionTiming.Begin (draft ? "ComposerWindow.SaveDraft" : "ComposerWindow.Queue");
			long version = editVersion;

			Status.Text = draft ? "Saving draft…" : scheduled.HasValue ? "Scheduling message…" : "Preparing to send…";

			try {
				bool html = FormatList.SelectedIndex == 0;
				using var rtf = new MemoryStream ();

				if (html)
					RichContent.Save (rtf, DataFormats.Rtf);

				var message = new ComposerMessage (AccountList.SelectedItem as MailAccount, ToField.Text, CcField.Text,
					BccField.Text, SubjectField.Text, html ? RichText () : BodyField.Text, html ? TextFormat.Html : TextFormat.Plain,
					attachments.ToArray (), initial, html ? rtf.ToArray () : null, html ? HtmlField.Document.FontFamily.Source : null) {
					DraftHtml = html && !bodyEdited ? draftHtml : null,
					CompositionId = compositionId
				};
				var directory = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Composition");

				var row = await Task.Run (() => message.Save (store, draft, directory, stop, scheduled, replyTarget, revision));
				if (draft) {
					revision = message.Account is { Provider: not MailHost.Pop3 } account
						? new DraftRevision (row.EmailId, row.Uid, account.Id, account.Drafts)
						: new DraftRevision (row.EmailId, row.Uid);
					savedVersion = version;
					SavedDraft = true;
					Status.Text = version == editVersion ? $"Draft saved at {DateTime.Now:t}." : "Draft saved; newer edits are not saved yet.";
				}
				return null;
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				return Status.Text = "Canceled. Your message is still open.";
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or
				ArgumentException or InvalidOperationException or KeyNotFoundException or SqliteException or NotSupportedException) {
				return Status.Text = (draft ? "Cannot save draft: " : scheduled.HasValue ? "Cannot schedule message: " : "Cannot send message: ") + ex.Message;
			}
		}
	}
}
