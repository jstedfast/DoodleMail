// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	public partial class ComposerWindow
	{
		Paragraph? typedDashParagraph;
		bool automaticNumbering;
		bool automaticBullets;
		bool automaticLines;
		bool superscriptOrdinals;
		bool replaceFractions;
		bool replaceHyphens;
		bool updatingFont;

		void InitializeFormatting ()
		{
			FormatMenu.Attach (HtmlField, UpdateFont);
			FontList.ItemsSource = MailFontChoices.Families;
			SizeList.ItemsSource = MailFont.Sizes;

			var font = Preferences.User.Typography.Composing;
			var family = MailFontChoices.Families.Contains (font.Family) ? new FontFamily (font.Family) : FontFamily;

			BodyField.FontFamily = HtmlField.FontFamily = HtmlField.Document.FontFamily = family;
			BodyField.FontSize = HtmlField.FontSize = HtmlField.Document.FontSize = font.Points * 96 / 72;
			FontList.SelectionChanged += (_, _) => {
				if (!updatingFont && FontList.SelectedItem is string name)
					ApplySelection (TextElement.FontFamilyProperty, new FontFamily (name));
			};

			SizeList.SelectionChanged += (_, _) => {
				if (!updatingFont && SizeList.SelectedItem is double points)
					ApplySelection (TextElement.FontSizeProperty, points * 96 / 72);
			};

			HtmlField.SelectionChanged += (_, _) => UpdateFont ();

			superscriptOrdinals = Preferences.User.SuperscriptOrdinals;
			HtmlField.PreviewTextInput += OnOrdinalSpace;
			replaceHyphens = Preferences.User.ReplaceHyphens;
			HtmlField.PreviewTextInput += OnHyphen;
			BodyField.PreviewTextInput += OnHyphen;
			replaceFractions = Preferences.User.ReplaceFractions;
			HtmlField.PreviewTextInput += OnFractionSpace;
			BodyField.PreviewTextInput += OnFractionSpace;
			automaticBullets = Preferences.User.AutomaticBullets;
			automaticNumbering = Preferences.User.AutomaticNumbering;
			HtmlField.PreviewTextInput += OnListMarkerSpace;
			automaticLines = Preferences.User.AutomaticLines;

			InitializeEmojiSuggestions ();

			HtmlField.TextChanged += (_, _) => typedDashParagraph = null;
			HtmlField.PreviewKeyDown += OnHorizontalLine;

			UpdateFont ();

			HtmlField.PreviewKeyDown += (_, e) => {
				if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control) {
					OnInsertLink (HtmlField, e);
					e.Handled = true;
				} else if (e.Key is Key.Space or Key.Return or Key.Tab) {
					CompleteUrl ();
				}
			};

			HtmlField.LostKeyboardFocus += (_, _) => CompleteUrl ();
		}

		void UpdateFont ()
		{
			updatingFont = true;
			FormatMenu.UpdateFormatButtons (BoldButton, ItalicButton, UnderlineButton, StrikeButton);
			FontList.SelectedItem = (HtmlField.Selection.GetPropertyValue (TextElement.FontFamilyProperty) as FontFamily)?.Source;
			SizeList.SelectedItem = HtmlField.Selection.GetPropertyValue (TextElement.FontSizeProperty) is double size ? size * 72 / 96 : null;
			updatingFont = false;
		}

		void ApplySelection (DependencyProperty property, object? value)
		{
			HtmlField.Selection.ApplyPropertyValue (property, value);
			HtmlField.Focus ();
		}

		void OnStrike (object sender, RoutedEventArgs e)
		{
			FormatMenu.ToggleStrike ();
		}

		static double SingleLineHeight (Paragraph paragraph)
		{
			return paragraph.FontSize * paragraph.FontFamily.LineSpacing;
		}

		static double? ParagraphSpacing (Paragraph paragraph)
		{
			return double.IsNaN (paragraph.LineHeight) ? null : Math.Round (paragraph.LineHeight / SingleLineHeight (paragraph), 2);
		}

		void OnLineSpacing (object sender, RoutedEventArgs e)
		{
			if (e.OriginalSource is not MenuItem { Header: string value })
				return;

			var multiplier = double.Parse (value, CultureInfo.InvariantCulture);
			FormatMenu.ApplyToParagraphs (paragraph => paragraph.LineHeight = SingleLineHeight (paragraph) * multiplier);
		}

		void OnStyle (object sender, RoutedEventArgs e)
		{
			if (e.OriginalSource is MenuItem { Header: string style })
				FormatMenu.ApplyStyle (style);
		}

		void OnLinkOptionsOpened (object sender, RoutedEventArgs e)
		{
			RemoveLink.IsEnabled = ComposerLinkWindow.SelectedLink (HtmlField) != null;
		}

		void OnRemoveLink (object sender, RoutedEventArgs e)
		{
			ComposerLinkWindow.Remove (HtmlField);
		}

		void OnInsertLink (object sender, RoutedEventArgs e)
		{
			ComposerLinkWindow.Edit (HtmlField);
		}

		void CompleteUrl ()
		{
			var caret = HtmlField.CaretPosition;

			if (!HtmlField.Selection.IsEmpty || ComposerLinkWindow.LinkAt (caret) != null)
				return;

			var end = caret.GetInsertionPosition (LogicalDirection.Backward);

			if (end.GetPointerContext (LogicalDirection.Backward) != TextPointerContext.Text || ComposerLinkWindow.LinkAt (end) != null)
				return;

			// Only inspect the word being completed, even in a long single-paragraph draft.
			char[] buffer = new char[128];

			if (end.GetTextInRun (LogicalDirection.Forward, buffer, 0, 1) == 1 && !char.IsWhiteSpace (buffer[0]))
				return;

			var start = end;
			int count;

			while ((count = start.GetTextInRun (LogicalDirection.Backward, buffer, 0, buffer.Length)) > 0) {
				int i = count;

				while (i > 0 && !char.IsWhiteSpace (buffer[i - 1]))
					i--;

				start = start.GetPositionAtOffset (i - count)!;

				if (i > 0)
					break;
			}

			var word = new TextRange (start, end).Text;
			int offset = 0;

			while (TextUtils.TryFindUrl (word.AsSpan (offset), out int index, out int length, out var href)) {
				index += offset;
				offset = index + length;

				if (!Uri.TryCreate (href, UriKind.Absolute, out var uri) || !ComposerLinkWindow.Allowed (uri))
					continue;

				var from = end.GetPositionAtOffset (index - word.Length)!;
				var to = from.GetPositionAtOffset (length)!;

				using (HtmlField.DeclareChangeBlock ()) {
					var range = new TextRange (from, to);
					range.Text = "";

					var link = new Hyperlink (new Run (word.Substring (index, length)), range.Start) { NavigateUri = uri };

					if (offset == word.Length)
						ComposerLinkWindow.AfterLink (HtmlField, link);
				}

				return;
			}
		}
	}
}
