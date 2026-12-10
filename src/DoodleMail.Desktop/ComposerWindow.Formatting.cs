// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	public partial class ComposerWindow
	{
		bool updatingFont;

		void InitializeFormatting ()
		{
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
			FontList.SelectedItem = (HtmlField.Selection.GetPropertyValue (TextElement.FontFamilyProperty) as FontFamily)?.Source;
			SizeList.SelectedItem = HtmlField.Selection.GetPropertyValue (TextElement.FontSizeProperty) is double size ? size * 72 / 96 : null;
			updatingFont = false;
		}

		void ApplySelection (DependencyProperty property, object value)
		{
			HtmlField.Selection.ApplyPropertyValue (property, value);
			HtmlField.Focus ();
		}

		void OnStrike (object sender, RoutedEventArgs e)
		{
			var decorations = (HtmlField.Selection.GetPropertyValue (Inline.TextDecorationsProperty) as TextDecorationCollection)?.Clone () ?? [];
			if (decorations.FirstOrDefault (d => d.Location == TextDecorationLocation.Strikethrough) is { } strike)
				decorations.Remove (strike);
			else
				decorations.Add (TextDecorations.Strikethrough[0]);
			ApplySelection (Inline.TextDecorationsProperty, decorations);
		}

		void OnStyle (object sender, RoutedEventArgs e)
		{
			if (e.OriginalSource is not MenuItem { Header: string style })
				return;

			var selection = HtmlField.Selection;
			var first = selection.Start.Paragraph;
			var last = selection.IsEmpty ? first : selection.End.GetInsertionPosition (LogicalDirection.Backward).Paragraph;
			if (first == null || last == null)
				return;

			bool clear = style == "Clear formatting";
			using (HtmlField.DeclareChangeBlock ()) {
				var range = clear && !selection.IsEmpty ? selection : new TextRange (first.ContentStart, last.ContentEnd);
				range.ClearAllProperties ();
				for (var paragraph = first; paragraph != null; paragraph = paragraph.NextBlock as Paragraph) {
					if (clear && !selection.IsEmpty &&
						(selection.Start.GetInsertionPosition (LogicalDirection.Forward).CompareTo (paragraph.ContentStart.GetInsertionPosition (LogicalDirection.Forward)) > 0 ||
						 selection.End.GetInsertionPosition (LogicalDirection.Backward).CompareTo (paragraph.ContentEnd.GetInsertionPosition (LogicalDirection.Backward)) < 0)) {
						// Clear character overrides without changing the paragraph around a partial selection.
						if (paragraph == last)
							break;
						continue;
					}
					paragraph.Margin = style == "Quote" ? new Thickness (20, 4, 0, 4) : new Thickness (0);
					if (clear || style == "Normal") {
						paragraph.ClearValue (TextElement.FontSizeProperty);
						paragraph.ClearValue (TextElement.FontWeightProperty);
						paragraph.ClearValue (TextElement.FontStyleProperty);
					} else {
						paragraph.FontSize = style switch { "Heading 1" => 28, "Heading 2" => 24, "Heading 3" => 20, _ => HtmlField.FontSize };
						paragraph.FontWeight = style == "Quote" ? FontWeights.Normal : FontWeights.Bold;
						paragraph.FontStyle = style == "Quote" ? FontStyles.Italic : FontStyles.Normal;
					}
					if (paragraph == last)
						break;
				}
			}
			HtmlField.Focus ();
			UpdateFont ();
		}

		static Hyperlink? LinkAt (TextPointer position)
		{
			for (var element = position.Parent as TextElement; element != null; element = element.Parent as TextElement)
				if (element is Hyperlink link)
					return link;
			return null;
		}

		void AfterLink (Hyperlink link)
		{
			HtmlField.CaretPosition = new Run ("", link.ElementEnd).ContentStart;
		}

		void OnInsertLink (object sender, RoutedEventArgs e)
		{
			var selection = HtmlField.Selection;
			var existing = LinkAt (selection.Start);
			if (existing != null && selection.End.CompareTo (existing.ElementEnd) > 0)
				existing = null;
			var text = existing == null ? selection.Text : new TextRange (existing.ContentStart, existing.ContentEnd).Text;
			var dialog = new ComposerLinkWindow (text, existing?.NavigateUri?.AbsoluteUri ?? (Uri.TryCreate (text, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : "")) { Owner = this };
			if (dialog.ShowDialog () != true)
				return;

			using (HtmlField.DeclareChangeBlock ()) {
				if (existing == null) {
					selection.Text = "";
					var position = LinkAt (selection.Start)?.ElementEnd ?? selection.Start;
					existing = new Hyperlink (new Run (), position);
				}
				existing.Inlines.Clear ();
				existing.Inlines.Add (new Run (dialog.DisplayText));
				existing.NavigateUri = dialog.Destination;
				AfterLink (existing);
			}
			HtmlField.Focus ();
		}

		void CompleteUrl ()
		{
			var caret = HtmlField.CaretPosition;
			if (!HtmlField.Selection.IsEmpty || LinkAt (caret) != null)
				return;

			var end = caret.GetInsertionPosition (LogicalDirection.Backward);
			if (end.GetPointerContext (LogicalDirection.Backward) != TextPointerContext.Text || LinkAt (end) != null)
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
						AfterLink (link);
				}
				return;
			}
		}
	}
}
