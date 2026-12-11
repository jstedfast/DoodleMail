// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits a named rich-text signature without changing the saved copy until Save is accepted.
	/// </summary>
	public partial class SignatureWindow : Window
	{
		readonly HashSet<string> otherNames;
		bool updatingFont;

		/// <summary>
		/// Gets the accepted name and RTF body, or null if the edit was cancelled.
		/// </summary>
		internal MailSignature? Signature { get; private set; }

		/// <summary>
		/// Opens a new signature or an editable copy, reserving names already used by other signatures.
		/// </summary>
		internal SignatureWindow (MailSignature? original, IEnumerable<string> otherNames)
		{
			InitializeComponent ();
			FormatMenu.Attach (Body, UpdateFont);
			FormatMenu.PopulateHighlightPalette (HighlightPalette);
			PasteMenu.PasteFailed += message => Error.Text = message;
			this.otherNames = new HashSet<string> (otherNames, StringComparer.OrdinalIgnoreCase);

			DataObject.AddPastingHandler (Body, (_, e) => {
				if (e.DataObject.GetDataPresent (DataFormats.UnicodeText))
					e.FormatToApply = DataFormats.UnicodeText;
				else
					e.CancelCommand ();
			});
			if (original != null) {
				using var stream = new MemoryStream (original.Rtf, false);
				Title = "Edit signature";
				SignatureName.Text = original.Name;
				NewMessageDefault.IsChecked = original.DefaultForNewMessages;
				ResponseDefault.IsChecked = original.DefaultForResponses;
				Body.IsUndoEnabled = false;
				var content = new TextRange (Body.Document.ContentStart, Body.Document.ContentEnd);
				content.Load (stream, DataFormats.Rtf);
				ComposerWindow.RestorePictures (content, original.Pictures);
				Body.IsUndoEnabled = true;
			}
			FontList.ItemsSource = MailFontChoices.Families;
			SizeList.ItemsSource = MailFont.Sizes;
			FontList.SelectionChanged += OnFontChanged;
			SizeList.SelectionChanged += OnSizeChanged;
			Body.SelectionChanged += (_, _) => UpdateFont ();
			UpdateFont ();
			UpdateNameValidation (false);
			SignatureName.TextChanged += (_, _) => UpdateNameValidation (true);
			Body.TextChanged += OnBodyTextChanged;
			Loaded += (_, _) => SignatureName.Focus ();
		}

		void UpdateNameValidation (bool showWarning)
		{
			bool missing = string.IsNullOrWhiteSpace (SignatureName.Text);

			SaveButton.IsEnabled = !missing;
			NameWarning.Visibility = missing && showWarning ? Visibility.Visible : Visibility.Collapsed;
		}

		void OnBodyTextChanged (object sender, TextChangedEventArgs e)
		{
			if (SaveButton.IsEnabled || NameWarning.Visibility == Visibility.Visible)
				return;

			var content = new TextRange (Body.Document.ContentStart, Body.Document.ContentEnd);
			if (!string.IsNullOrWhiteSpace (content.Text) || ComposerWindow.Elements<InlineUIContainer> (Body.Document).Any () ||
				ComposerWindow.Elements<Table> (Body.Document).Any ())
				UpdateNameValidation (true);
		}

		void OnStrike (object sender, RoutedEventArgs e)
		{
			FormatMenu.ToggleStrike ();
		}

		void UpdateFont ()
		{
			updatingFont = true;
			FormatMenu.UpdateFormatButtons (BoldButton, ItalicButton, UnderlineButton, StrikeButton);
			FontList.SelectedItem = (Body.Selection.GetPropertyValue (TextElement.FontFamilyProperty) as FontFamily)?.Source;
			double? points = Body.Selection.GetPropertyValue (TextElement.FontSizeProperty) is double size ? size * 72 / 96 : null;
			if (points is double current && !SizeList.Items.Contains (current))
				SizeList.ItemsSource = MailFont.Sizes.Append (current).Order ().ToArray ();
			else if (points == null || MailFont.Sizes.Contains (points.Value))
				SizeList.ItemsSource = MailFont.Sizes;
			SizeList.SelectedItem = points;
			UpdateSizeSteps ();
			updatingFont = false;
		}

		void OnFontChanged (object sender, SelectionChangedEventArgs e)
		{
			if (!updatingFont && FontList.SelectedItem is string name) {
				Body.Selection.ApplyPropertyValue (TextElement.FontFamilyProperty, new FontFamily (name));
				Body.Focus ();
			}
		}

		void OnSizeChanged (object sender, SelectionChangedEventArgs e)
		{
			if (!updatingFont && SizeList.SelectedItem is double points) {
				Body.Selection.ApplyPropertyValue (TextElement.FontSizeProperty, points * 96 / 72);
				UpdateSizeSteps ();
				Body.Focus ();
			}
		}

		void UpdateSizeSteps ()
		{
			int index = SizeList.SelectedIndex;

			DecreaseSize.IsEnabled = index > 0;
			IncreaseSize.IsEnabled = index >= 0 && index < SizeList.Items.Count - 1;
		}

		void OnSizeStep (object sender, RoutedEventArgs e)
		{
			SizeList.SelectedIndex += sender == IncreaseSize ? 1 : -1;
		}

		void OnOptions (object sender, RoutedEventArgs e)
		{
			var button = (Button) sender;
			button.ContextMenu.PlacementTarget = button;
			button.ContextMenu.IsOpen = true;
		}

		void OnLinkOptionsOpened (object sender, RoutedEventArgs e)
		{
			RemoveLink.IsEnabled = ComposerLinkWindow.SelectedLink (Body) != null;
		}

		void OnRemoveLink (object sender, RoutedEventArgs e)
		{
			ComposerLinkWindow.Remove (Body);
		}

		void OnInsertLink (object sender, RoutedEventArgs e)
		{
			ComposerLinkWindow.Edit (Body);
		}

		void OnInsertPicture (object sender, RoutedEventArgs e)
		{
			ComposerWindow.ChoosePicture (Body, Error);
		}

		void OnBodyKey (object sender, KeyEventArgs e)
		{
			if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control) {
				e.Handled = true;
				ComposerLinkWindow.Edit (Body);
			}
		}

		/// <summary>
		/// Focuses the signature name on Alt+N or the body on Alt+T, independently of the visible toolbar tab.
		/// </summary>
		protected override void OnPreviewKeyDown (KeyEventArgs e)
		{
			base.OnPreviewKeyDown (e);
			if (!e.Handled && Keyboard.Modifiers == ModifierKeys.Alt) {
				if (e.SystemKey == Key.N)
					e.Handled = SignatureName.Focus ();
				else if (e.SystemKey == Key.T)
					e.Handled = Body.Focus ();
			}
		}

		void OnSave (object sender, RoutedEventArgs e)
		{
			var name = SignatureName.Text.Trim ();
			var range = new TextRange (Body.Document.ContentStart, Body.Document.ContentEnd);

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
			if (string.IsNullOrWhiteSpace (range.Text) && !ComposerWindow.Elements<InlineUIContainer> (Body.Document).Any ()) {
				Error.Text = "Enter signature text.";
				Body.Focus ();
				return;
			}

			try {
				var snapshot = ComposerWindow.CaptureRichBody (Body.Document);
				Signature = new MailSignature (name, snapshot.Rtf) {
					Pictures = snapshot.Pictures,
					DefaultForNewMessages = NewMessageDefault.IsChecked == true,
					DefaultForResponses = ResponseDefault.IsChecked == true
				};
			} catch (Exception ex) when (ex is FormatException or IOException or NotSupportedException) {
				Error.Text = "Cannot save signature: " + ex.Message;
				return;
			}
			DialogResult = true;
		}
	}
}
