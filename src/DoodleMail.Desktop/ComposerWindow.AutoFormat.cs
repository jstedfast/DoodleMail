// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		/// <summary>
		/// Sends the current auto format options to the HTML editor, which applies them while typing.
		/// </summary>
		/// <remarks>
		/// The editor page implements the rules: ordinal superscripts, hyphen pairs to an em dash, common fractions,
		/// "*", "-" or "1." and a space to start a list, and "---" and Enter for a horizontal line. The plain-text body
		/// applies only the dash and fraction rules, as before.
		/// </remarks>
		void ApplyAutoFormat ()
		{
			HtmlField.SetAutoFormat (superscriptOrdinals, replaceHyphens, replaceFractions, automaticBullets, automaticNumbering, automaticLines, suggestEmoji);
		}

		async void OnAutoFormatOptions (object? sender, RoutedEventArgs e)
		{
			var dialog = new AutoFormatWindow (superscriptOrdinals, replaceHyphens, replaceFractions, automaticBullets, automaticNumbering, automaticLines, suggestEmoji);

			if (await dialog.ShowDialog<bool?> (this) != true)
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

			ApplyAutoFormat ();
		}

		void OnPlainTextInput (object? sender, TextInputEventArgs e)
		{
			if (e.Text == "-" && replaceHyphens)
				e.Handled = ReplacePlainText (1, "-", _ => "—", before => before.EndsWith ('-'));
			else if (e.Text == " " && replaceFractions)
				e.Handled = ReplacePlainText (3, " ", before => FractionCharacter (before) + " ", before => FractionCharacter (before) != null);
		}

		/// <summary>
		/// Replaces the characters before the caret and the typed text in the plain-text body.
		/// </summary>
		/// <param name="count">How many characters before the caret to replace.</param>
		/// <param name="typed">The text being typed.</param>
		/// <param name="replacement">Computes the replacement from the text before the caret.</param>
		/// <param name="applies">Checks the text before the caret.</param>
		/// <returns>Whether the text was replaced, in which case the typed text was consumed.</returns>
		bool ReplacePlainText (int count, string typed, Func<string, string> replacement, Func<string, bool> applies)
		{
			var text = BodyField.Text ?? "";
			int caret = BodyField.CaretIndex;

			if (BodyField.SelectionStart != BodyField.SelectionEnd || caret < count || caret > text.Length)
				return false;

			var before = text[..caret];

			if (!applies (before))
				return false;

			// Commit the typed text first so that Undo restores the literal characters.
			BodyField.SelectedText = typed;

			var value = replacement (before);

			BodyField.SelectionStart = caret - count;
			BodyField.SelectionEnd = caret + typed.Length;
			BodyField.SelectedText = value;
			BodyField.CaretIndex = caret - count + value.Length;

			return true;
		}

		static string? FractionCharacter (ReadOnlySpan<char> beforeCaret)
		{
			if (beforeCaret.Length < 3 || (beforeCaret.Length >= 4 && !char.IsWhiteSpace (beforeCaret[^4]) && beforeCaret[^4] is not ('(' or '[' or '"' or '\'')))
				return null;

			return beforeCaret[^3..] switch {
				"1/2" => "½", "1/4" => "¼", "3/4" => "¾", _ => null
			};
		}
	}
}
