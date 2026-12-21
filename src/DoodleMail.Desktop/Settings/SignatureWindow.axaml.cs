// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits a named formatted signature without changing the saved copy until Save is accepted.
	/// </summary>
	/// <remarks>
	/// The body is edited in an <see cref="HtmlEditor"/> and saved in <see cref="MailSignature.Html"/>, with
	/// pictures referenced as <c>cid:</c> URLs of <see cref="MailSignature.Pictures"/>.
	/// </remarks>
	internal partial class SignatureWindow : Window
	{
		readonly HashSet<string> otherNames;
		bool updatingFont;
		bool saving;

		/// <summary>
		/// Gets the result of the signature edit.
		/// </summary>
		/// <value>The accepted signature, including its pictures and default selections, or null until Save succeeds.</value>
		internal MailSignature? Signature { get; private set; }

		/// <summary>
		/// Initializes the editor for a new signature or an editable copy.
		/// </summary>
		/// <remarks>
		/// The dialog compares reserved names without regard to case. The caller is responsible
		/// for saving the accepted <see cref="Signature"/> to preferences.
		/// </remarks>
		/// <param name="original">The signature to copy into the editor, or null for a blank signature.</param>
		/// <param name="otherNames">Names already in use, excluding the signature being edited.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="otherNames"/> is null.
		/// </exception>
		internal SignatureWindow (MailSignature? original, IEnumerable<string> otherNames)
		{
			InitializeComponent ();
			FormatMenu.Attach (Body);
			FormatMenu.PopulateHighlightPalette (HighlightPalette);
			PasteMenu.Attach (Body);
			PasteMenu.PasteFailed += message => Error.Text = message;
			TableMenu.Editor = Body;
			this.otherNames = new HashSet<string> (otherNames, StringComparer.OrdinalIgnoreCase);

			// Keyboard paste inserts plain text; the paste options menu offers formatted paste.
			Body.PasteRequested += (_, e) => PasteMenu.PasteIntoEditor (Body, e.Html, e.Text, HtmlPasteMode.TextOnly);

			var font = Preferences.User.Typography.Composing;

			Body.SetDefaultFont (MailFontChoices.Families.Contains (font.Family) ? font.Family : FontFamily.Name, font.Points);
			Body.SetAutoFormat (false, false, false, false, false, false, false);

			if (original != null) {
				Title = "Edit signature";
				SignatureName.Text = original.Name;
				NewMessageDefault.IsChecked = original.DefaultForNewMessages;
				ResponseDefault.IsChecked = original.DefaultForResponses;

				try {
					Body.SetHtml (original.Html, original.Pictures);
				} catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException) {
					Error.Text = "Cannot read signature: " + ex.Message;
				}
			}

			FontList.ItemsSource = MailFontChoices.Families;
			SizeList.ItemsSource = MailFont.Sizes;
			FontList.SelectionChanged += OnFontChanged;
			SizeList.SelectionChanged += OnSizeChanged;
			Body.StateChanged += (_, state) => UpdateFont (state);
			UpdateSizeSteps ();
			UpdateNameValidation (false);
			SignatureName.TextChanged += (_, _) => UpdateNameValidation (true);
			Body.ContentChanged += OnBodyTextChanged;
			Opened += (_, _) => SignatureName.Focus ();
			Closed += (_, _) => Body.Close ();
			AddHandler (KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
		}

		void UpdateNameValidation (bool showWarning)
		{
			bool missing = string.IsNullOrWhiteSpace (SignatureName.Text);

			SaveButton.IsEnabled = !missing;
			NameWarning.IsVisible = missing && showWarning;
		}

		async void OnBodyTextChanged (object? sender, EventArgs e)
		{
			if (SaveButton.IsEnabled || NameWarning.IsVisible)
				return;

			try {
				if (!await Body.IsBlankAsync ())
					UpdateNameValidation (true);
			} catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) {
			}
		}

		void OnBold (object? sender, RoutedEventArgs e)
		{
			FormatMenu.Execute ("bold");
		}

		void OnItalic (object? sender, RoutedEventArgs e)
		{
			FormatMenu.Execute ("italic");
		}

		void OnUnderline (object? sender, RoutedEventArgs e)
		{
			FormatMenu.Execute ("underline");
		}

		void OnStrike (object? sender, RoutedEventArgs e)
		{
			FormatMenu.ToggleStrike ();
		}

		void OnUndo (object? sender, RoutedEventArgs e)
		{
			Body.ExecCommand ("undo");
		}

		void OnRedo (object? sender, RoutedEventArgs e)
		{
			Body.ExecCommand ("redo");
		}

		async void OnPaste (object? sender, RoutedEventArgs e)
		{
			if (TopLevel.GetTopLevel (this)?.FocusManager?.GetFocusedElement () is TextBox box)
				box.Paste ();
			else
				await PasteMenu.PasteClipboardAsync (Body, HtmlPasteMode.TextOnly);
		}

		void UpdateFont (HtmlEditorState state)
		{
			updatingFont = true;

			FormatMenu.UpdateFormatButtons (BoldButton, ItalicButton, UnderlineButton, StrikeButton);
			FontList.SelectedItem = MailFontChoices.Families.FirstOrDefault (name => string.Equals (name, state.Family, StringComparison.OrdinalIgnoreCase));

			double points = state.Size;

			if (!MailFont.Sizes.Contains (points))
				SizeList.ItemsSource = MailFont.Sizes.Append (points).Order ().ToArray ();
			else if (SizeList.ItemCount != MailFont.Sizes.Length)
				SizeList.ItemsSource = MailFont.Sizes;

			SizeList.SelectedItem = points;
			UpdateSizeSteps ();
			updatingFont = false;
		}

		void OnFontChanged (object? sender, SelectionChangedEventArgs e)
		{
			if (!updatingFont && FontList.SelectedItem is string name)
				FormatMenu.Execute ("fontName", MailFont.CssFamily (name));
		}

		void OnSizeChanged (object? sender, SelectionChangedEventArgs e)
		{
			if (!updatingFont && SizeList.SelectedItem is double points) {
				FormatMenu.Execute ("fontSize", points);
				UpdateSizeSteps ();
			}
		}

		void UpdateSizeSteps ()
		{
			int index = SizeList.SelectedIndex;

			DecreaseSize.IsEnabled = index > 0;
			IncreaseSize.IsEnabled = index >= 0 && index < SizeList.ItemCount - 1;
		}

		void OnSizeStep (object? sender, RoutedEventArgs e)
		{
			SizeList.SelectedIndex += sender == IncreaseSize ? 1 : -1;
		}

		void OnOptions (object? sender, RoutedEventArgs e)
		{
			var button = (Button) sender!;

			if (button.ContextMenu is not { } menu)
				return;

			if (menu == PasteMenu)
				PasteMenu.Target = TopLevel.GetTopLevel (this)?.FocusManager?.GetFocusedElement ();

			menu.Open (button);
		}

		void OnLinkOptionsOpening (object? sender, CancelEventArgs e)
		{
			RemoveLink.IsEnabled = Body.State?.Link == true;
		}

		void OnRemoveLink (object? sender, RoutedEventArgs e)
		{
			ComposerLinkWindow.Remove (Body);
		}

		async void OnInsertLink (object? sender, RoutedEventArgs e)
		{
			await ComposerLinkWindow.EditAsync (Body);
		}

		async void OnInsertPicture (object? sender, RoutedEventArgs e)
		{
			await ComposerWindow.ChoosePictureAsync (Body, Error);
		}

		/// <summary>
		/// Focuses the signature name on Alt+N or the body on Alt+T, independently of the visible toolbar tab, and
		/// edits the link on Ctrl+K in the body.
		/// </summary>
		async void OnWindowKeyDown (object? sender, KeyEventArgs e)
		{
			if (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.N) {
				e.Handled = true;
				SignatureName.Focus ();
			} else if (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.T) {
				e.Handled = true;
				Body.FocusEditor ();
			} else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.K && Body.IsKeyboardFocusWithin) {
				e.Handled = true;
				await ComposerLinkWindow.EditAsync (Body);
			}
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}

		async void OnSave (object? sender, RoutedEventArgs e)
		{
			var name = (SignatureName.Text ?? "").Trim ();

			if (saving)
				return;

			if (name.Length == 0) {
				UpdateNameValidation (true);
				SignatureName.Focus ();
				return;
			}

			if (otherNames.Contains (name)) {
				Error.Text = "A signature already uses that name.";
				SignatureName.Focus ();
				return;
			}

			saving = true;

			try {
				if (await Body.IsBlankAsync ()) {
					Error.Text = "Enter signature text.";
					Body.FocusEditor ();
					return;
				}

				var content = await Body.CaptureAsync ();

				Signature = new MailSignature (name, content.Html) {
					Pictures = content.Pictures,
					DefaultForNewMessages = NewMessageDefault.IsChecked == true,
					DefaultForResponses = ResponseDefault.IsChecked == true
				};
			} catch (Exception ex) when (ex is FormatException or IOException or NotSupportedException or OperationCanceledException or TimeoutException) {
				Error.Text = "Cannot save signature: " + ex.Message;
				return;
			} finally {
				saving = false;
			}

			Close (true);
		}
	}
}
