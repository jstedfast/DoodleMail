// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;

namespace DoodleMail.Desktop {
	public partial class ComposerWindow
	{
		void OnAutoFormatOptions (object sender, RoutedEventArgs e)
		{
			var dialog = new AutoFormatWindow (superscriptOrdinals, replaceHyphens, replaceFractions, automaticBullets, automaticNumbering, automaticLines, suggestEmoji) { Owner = this };

			if (dialog.ShowDialog () != true)
				return;

			try {
				if (superscriptOrdinals != dialog.Ordinals.IsChecked) {
					Preferences.User.SuperscriptOrdinals = dialog.Ordinals.IsChecked == true;
					superscriptOrdinals = dialog.Ordinals.IsChecked == true;
				}

				if (replaceHyphens != dialog.Dashes.IsChecked) {
					Preferences.User.ReplaceHyphens = dialog.Dashes.IsChecked == true;
					replaceHyphens = dialog.Dashes.IsChecked == true;
				}

				if (replaceFractions != dialog.Fractions.IsChecked) {
					Preferences.User.ReplaceFractions = dialog.Fractions.IsChecked == true;
					replaceFractions = dialog.Fractions.IsChecked == true;
				}

				if (automaticBullets != dialog.BulletedLists.IsChecked) {
					Preferences.User.AutomaticBullets = dialog.BulletedLists.IsChecked == true;
					automaticBullets = dialog.BulletedLists.IsChecked == true;
				}

				if (automaticNumbering != dialog.NumberedLists.IsChecked) {
					Preferences.User.AutomaticNumbering = dialog.NumberedLists.IsChecked == true;
					automaticNumbering = dialog.NumberedLists.IsChecked == true;
				}

				if (automaticLines != dialog.HorizontalLines.IsChecked) {
					Preferences.User.AutomaticLines = dialog.HorizontalLines.IsChecked == true;
					automaticLines = dialog.HorizontalLines.IsChecked == true;
				}

				if (suggestEmoji != dialog.EmojiSuggestions.IsChecked) {
					Preferences.User.SuggestEmoji = dialog.EmojiSuggestions.IsChecked == true;
					suggestEmoji = dialog.EmojiSuggestions.IsChecked == true;
				}
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Status.Text = "Cannot save auto format options: " + ex.Message;
			}
		}

		void OnListMarkerSpace (object sender, TextCompositionEventArgs e)
		{
			var selection = HtmlField.Selection;

			if ((!automaticBullets && !automaticNumbering) || e.Text != " " || !selection.IsEmpty || selection.Start.Paragraph is not { } paragraph || paragraph.Parent is ListItem)
				return;

			var end = paragraph.ContentEnd.GetInsertionPosition (LogicalDirection.Backward);
			var start = paragraph.ContentStart.GetInsertionPosition (LogicalDirection.Forward);
			var next = start.GetNextInsertionPosition (LogicalDirection.Forward);

			if (selection.Start.GetInsertionPosition (LogicalDirection.Backward).CompareTo (end) != 0 ||
				(next?.CompareTo (end) != 0 && next?.GetNextInsertionPosition (LogicalDirection.Forward)?.CompareTo (end) != 0))
				return;

			var command = new TextRange (start, end).Text switch {
				"*" or "-" when automaticBullets => EditingCommands.ToggleBullets,
				"1." when automaticNumbering => EditingCommands.ToggleNumbering,
				_ => null
			};

			if (command == null || !command.CanExecute (null, HtmlField))
				return;

			selection.Text = " ";
			HtmlField.CaretPosition = selection.End;

			using (HtmlField.DeclareChangeBlock ()) {
				new TextRange (paragraph.ContentStart, paragraph.ContentEnd).Text = "";
				HtmlField.CaretPosition = paragraph.ContentStart.GetInsertionPosition (LogicalDirection.Forward);
				command.Execute (null, HtmlField);
			}

			e.Handled = true;
		}

		void OnHorizontalLine (object sender, KeyEventArgs e)
		{
			if (!automaticLines || e.Key != Key.Return || Keyboard.Modifiers != ModifierKeys.None || !HtmlField.Selection.IsEmpty ||
				HtmlField.CaretPosition.Paragraph is not { } paragraph || paragraph.Parent is ListItem)
				return;

			var end = paragraph.ContentEnd.GetInsertionPosition (LogicalDirection.Backward);
			var start = paragraph.ContentStart.GetInsertionPosition (LogicalDirection.Forward);

			if (HtmlField.CaretPosition.GetInsertionPosition (LogicalDirection.Backward).CompareTo (end) != 0)
				return;

			var position = start;

			for (int i = 0; i < 3 && position.CompareTo (end) < 0; i++)
				position = position.GetNextInsertionPosition (LogicalDirection.Forward);

			if (position.CompareTo (end) != 0)
				return;

			var marker = new TextRange (start, end);

			if (marker.Text == "\u2014-" && typedDashParagraph == paragraph)
				marker.Text = "---";
			else if (marker.Text != "---")
				return;

			using (HtmlField.DeclareChangeBlock ()) {
				marker.Text = "";

				var next = paragraph.ContentEnd.InsertParagraphBreak ();
				paragraph.BorderBrush = System.Windows.Media.Brushes.Gray;
				paragraph.BorderThickness = new Thickness (0, 0, 0, 1);
				HtmlField.CaretPosition = next;
			}

			e.Handled = true;
		}

		void OnHyphen (object sender, TextCompositionEventArgs e)
		{
			if (!replaceHyphens || e.Text != "-")
				return;

			// Commit the typed hyphen before replacing the pair so Undo restores literal "--".
			if (sender == BodyField) {
				int caret = BodyField.CaretIndex;

				if (BodyField.SelectionLength != 0 || caret == 0 || BodyField.Text[caret - 1] != '-')
					return;

				BodyField.SelectedText = "-";
				BodyField.CaretIndex = caret + 1;

				using (BodyField.DeclareChangeBlock ()) {
					BodyField.Select (caret - 1, 2);
					BodyField.SelectedText = "\u2014";
					BodyField.CaretIndex = caret;
				}
			} else {
				var selection = HtmlField.Selection;
				var end = HtmlField.CaretPosition.GetInsertionPosition (LogicalDirection.Backward);
				var start = end.GetNextInsertionPosition (LogicalDirection.Backward);

				if (automaticLines && typedDashParagraph != null && typedDashParagraph == end.Paragraph && selection.IsEmpty &&
					start != null && new TextRange (start, end).Text == "\u2014") {
					selection.Text = "-";
					HtmlField.CaretPosition = selection.End;
					typedDashParagraph = end.Paragraph;
					e.Handled = true;
					return;
				}

				if (!selection.IsEmpty || start == null || new TextRange (start, end).Text != "-")
					return;

				selection.Text = "-";
				HtmlField.CaretPosition = selection.End;

				using (HtmlField.DeclareChangeBlock ()) {
					selection.Select (start, HtmlField.CaretPosition);
					selection.Text = "\u2014";
					HtmlField.CaretPosition = selection.End;
				}

				typedDashParagraph = HtmlField.CaretPosition.Paragraph;
			}

			e.Handled = true;
		}

		static string? FractionCharacter (ReadOnlySpan<char> beforeCaret)
		{
			if (beforeCaret.Length < 3 || (beforeCaret.Length >= 4 && !char.IsWhiteSpace (beforeCaret[^4]) && beforeCaret[^4] is not ('(' or '[' or '"' or '\'')))
				return null;

			return beforeCaret[^3..] switch {
				"1/2" => "\u00bd", "1/4" => "\u00bc", "3/4" => "\u00be", _ => null
			};
		}

		void OnFractionSpace (object sender, TextCompositionEventArgs e)
		{
			if (!replaceFractions || e.Text != " ")
				return;

			if (sender == BodyField) {
				int caret = BodyField.CaretIndex;

				if (BodyField.SelectionLength != 0 || FractionCharacter (BodyField.Text.AsSpan (0, caret)) is not { } fraction)
					return;

				BodyField.SelectedText = " ";
				BodyField.CaretIndex = caret + 1;

				using (BodyField.DeclareChangeBlock ()) {
					BodyField.Select (caret - 3, 3);
					BodyField.SelectedText = fraction;
					BodyField.CaretIndex = caret - 1;
				}
			} else {
				var selection = HtmlField.Selection;
				var end = HtmlField.CaretPosition.GetInsertionPosition (LogicalDirection.Backward);

				if (!selection.IsEmpty || ComposerLinkWindow.LinkAt (end) != null)
					return;

				var start = end;

				for (int i = 0; i < 3; i++) {
					start = start.GetNextInsertionPosition (LogicalDirection.Backward);

					if (start == null || start.Paragraph != end.Paragraph)
						return;
				}

				var previous = start.GetNextInsertionPosition (LogicalDirection.Backward);
				var context = previous?.Paragraph == end.Paragraph && previous != null ? previous : start;

				if (new TextRange (start, end).Text.Length != 3 || FractionCharacter (new TextRange (context, end).Text) is not { } fraction)
					return;

				selection.Text = " ";
				HtmlField.CaretPosition = selection.End;

				using (HtmlField.DeclareChangeBlock ()) {
					var space = HtmlField.CaretPosition.GetNextInsertionPosition (LogicalDirection.Backward);
					new TextRange (start, space).Text = fraction;
				}
			}

			e.Handled = true;
		}

		void OnOrdinalSpace (object sender, TextCompositionEventArgs e)
		{
			if (!superscriptOrdinals || e.Text != " " || !HtmlField.Selection.IsEmpty)
				return;

			var end = HtmlField.CaretPosition.GetInsertionPosition (LogicalDirection.Backward);

			if (ComposerLinkWindow.LinkAt (end) != null || end.GetPointerContext (LogicalDirection.Backward) != TextPointerContext.Text)
				return;

			var buffer = new char[128];
			int length = end.GetTextInRun (LogicalDirection.Backward, buffer, 0, buffer.Length);
			int lastDigit = length - 3;

			if (lastDigit < 0 || !char.IsAsciiDigit (buffer[lastDigit]))
				return;

			int first = lastDigit;

			while (first > 0 && char.IsAsciiDigit (buffer[first - 1]))
				first--;

			if (first == 0 ? length == buffer.Length : !char.IsWhiteSpace (buffer[first - 1]) && buffer[first - 1] is not ('(' or '[' or '"' or '\''))
				return;

			string expected = lastDigit > first && buffer[lastDigit - 1] == '1' ? "th" : buffer[lastDigit] switch {
				'1' => "st", '2' => "nd", '3' => "rd", _ => "th"
			};

			if (!buffer.AsSpan (length - 2, 2).Equals (expected, StringComparison.OrdinalIgnoreCase))
				return;

			var start = end.GetPositionAtOffset (-2);

			using (HtmlField.DeclareChangeBlock ()) {
				HtmlField.Selection.Text = " ";
				HtmlField.CaretPosition = HtmlField.Selection.End;

				var suffix = new TextRange (start, start.GetPositionAtOffset (2));
				suffix.ApplyPropertyValue (Typography.VariantsProperty, FontVariants.Superscript);
			}

			e.Handled = true;
		}
	}
}
