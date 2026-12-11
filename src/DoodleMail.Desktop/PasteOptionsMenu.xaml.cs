// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using AngleSharp.Html.Parser;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Offers plain and formatted paste for the text editor identified by the placement button.
	/// </summary>
	public partial class PasteOptionsMenu : ContextMenu
	{
		/// <summary>
		/// Initializes the shared clipboard menu.
		/// </summary>
		public PasteOptionsMenu ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Reports clipboard errors for display in the owning window.
		/// </summary>
		internal event Action<string>? PasteFailed;

		bool textOnlyRequested;

		void OnTextOnlyPaste (object sender, RoutedEventArgs e)
		{
			if (DataContext is not (TextBox or RichTextBox) || DataContext is not IInputElement target)
				return;

			textOnlyRequested = true;
			try {
				ApplicationCommands.Paste.Execute (null, target);
			} finally {
				textOnlyRequested = false;
			}
		}

		/// <summary>
		/// Applies the HTML message paste preference, falling back to Unicode text when there is no usable
		/// formatted text. Explicit text-only paste and drag-and-drop retain the native text-only path.
		/// </summary>
		internal void OnHtmlBodyPaste (object sender, DataObjectPastingEventArgs e)
		{
			try {
				var mode = textOnlyRequested || e.IsDragDrop ? HtmlPasteMode.TextOnly : Preferences.User.DefaultHtmlPaste;

				if (mode != HtmlPasteMode.TextOnly && PasteFormattedText ((RichTextBox) sender, e.DataObject, mode == HtmlPasteMode.MergeFormatting)) {
					e.CancelCommand ();
				} else if (e.DataObject.GetDataPresent (DataFormats.UnicodeText)) {
					e.FormatToApply = DataFormats.UnicodeText;
				} else {
					e.CancelCommand ();
					PasteFailed?.Invoke ("The clipboard does not contain supported text.");
				}
			} catch (Exception ex) when (ex is ExternalException or NotSupportedException or FormatException or InvalidDataException) {
				e.CancelCommand ();
				PasteFailed?.Invoke ("Cannot paste clipboard text: " + ex.Message);
			}
		}

		void OnPasteOpened (object sender, RoutedEventArgs e)
		{
			bool formatted = false, text = false;

			try {
				if ((DataContext is RichTextBox or TextBox) && Clipboard.GetDataObject () is { } data) {
					text = data.GetDataPresent (DataFormats.UnicodeText);
					formatted = DataContext is RichTextBox && (data.GetDataPresent (DataFormats.Html) || data.GetDataPresent (DataFormats.Rtf));
				}
			} catch (ExternalException ex) {
				PasteFailed?.Invoke ("Cannot read the clipboard: " + ex.Message);
			}

			KeepPaste.IsEnabled = MergePaste.IsEnabled = formatted;
			TextOnlyPaste.IsEnabled = text;
		}

		void OnFormattedPaste (object sender, RoutedEventArgs e)
		{
			if (DataContext is not RichTextBox editor)
				return;

			try {
				if (Clipboard.GetDataObject () is not { } data || !PasteFormattedText (editor, data, sender == MergePaste))
					PasteFailed?.Invoke ("The clipboard no longer contains formatted text.");
			} catch (Exception ex) when (ex is ExternalException or NotSupportedException or FormatException or InvalidDataException) {
				PasteFailed?.Invoke ("Cannot paste formatted text: " + ex.Message);
			}
		}

		static bool PasteFormattedText (RichTextBox editor, IDataObject data, bool merge)
		{
			string html;

			if (data.GetData (DataFormats.Html) is string markup) {
				const string startMarker = "<!--StartFragment-->", endMarker = "<!--EndFragment-->";
				int start = markup.IndexOf (startMarker, StringComparison.OrdinalIgnoreCase);
				int end = markup.LastIndexOf (endMarker, StringComparison.OrdinalIgnoreCase);
				int tag = markup.IndexOf ('<');

				if (start >= 0 && end >= start + startMarker.Length)
					html = markup[(start + startMarker.Length)..end];
				else if (markup.StartsWith ("Version:", StringComparison.OrdinalIgnoreCase) && tag >= 0)
					html = markup[tag..];
				else
					html = markup;
			} else if (data.GetData (DataFormats.Rtf) is string rtf) {
				html = new RtfToHtml { OutputHtmlFragment = true }.Convert (rtf);
			} else {
				return false;
			}

			using var parsed = new HtmlParser ().ParseDocument (html);
			var document = new FlowDocument ();

			if (parsed.Body != null)
				ComposerWindow.AddDraftBlocks (document.Blocks, parsed.Body, 0);

			var range = new TextRange (document.ContentStart.GetInsertionPosition (LogicalDirection.Forward),
				document.ContentEnd.GetInsertionPosition (LogicalDirection.Backward));

			if (range.IsEmpty || range.Text.Length == 0)
				return false;

			var selection = editor.Selection;

			if (merge) {
				var start = new TextRange (selection.Start, selection.Start);

				foreach (var property in new[] { TextElement.FontFamilyProperty, TextElement.FontSizeProperty,
					TextElement.ForegroundProperty, TextElement.BackgroundProperty }) {
					range.ApplyPropertyValue (property, start.GetPropertyValue (property));
				}
			}

			// Only serialize elements constructed by the HTML importer, never load clipboard XAML.
			using var stream = new MemoryStream ();
			range.Save (stream, DataFormats.Xaml);
			stream.Position = 0;

			selection.Load (stream, DataFormats.Xaml);
			selection.Select (selection.End, selection.End);
			editor.Focus ();

			return true;
		}
	}
}
