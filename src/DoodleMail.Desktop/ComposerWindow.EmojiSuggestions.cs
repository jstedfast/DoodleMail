// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;

namespace DoodleMail.Desktop {
	public partial class ComposerWindow
	{
		sealed record EmojiAlias (string Glyph, string Alias);
		static readonly EmojiAlias[] emojiAliases = [
			new EmojiAlias ("🙂", "smile"), new EmojiAlias ("😀", "grin"), new EmojiAlias ("😂", "joy"),
			new EmojiAlias ("😉", "wink"), new EmojiAlias ("👍", "thumbsup"), new EmojiAlias ("👋", "wave"),
			new EmojiAlias ("❤️", "heart"), new EmojiAlias ("🎉", "party")
		];

		bool suggestEmoji;

		void InitializeEmojiSuggestions ()
		{
			suggestEmoji = Preferences.User.SuggestEmoji;

			foreach (var editor in new TextBoxBase[] { HtmlField, BodyField }) {
				editor.AddHandler (TextCompositionManager.TextInputEvent, new TextCompositionEventHandler (OnEmojiTextInput), true);
				editor.PreviewKeyDown += OnEmojiSuggestionKey;
				editor.SelectionChanged += (_, _) => EmojiPopup.IsOpen = false;
				editor.TextChanged += (_, _) => EmojiPopup.IsOpen = false;
				editor.LostKeyboardFocus += (_, _) => EmojiPopup.IsOpen = false;
				editor.AddHandler (ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler ((_, e) => {
					if (e.VerticalChange != 0 || e.HorizontalChange != 0)
						EmojiPopup.IsOpen = false;
				}));
			}

			Deactivated += (_, _) => EmojiPopup.IsOpen = false;
		}

		void OnEmojiTextInput (object sender, TextCompositionEventArgs e)
		{
			if (suggestEmoji && e.Text.Length == 1 && char.IsAsciiLetter (e.Text[0])) {
				var editor = (TextBoxBase) sender;

				// WPF can defer inserting composed text until after the routed input event.
				Dispatcher.BeginInvoke (DispatcherPriority.Background, () => ShowEmojiSuggestions (editor));
			}
		}

		string? EmojiPrefix (TextBoxBase editor)
		{
			ReadOnlySpan<char> before;
			const int limit = 32;

			if (editor == BodyField) {
				if (BodyField.SelectionLength != 0)
					return null;

				int caret = BodyField.CaretIndex;

				before = BodyField.Text.AsSpan (Math.Max (0, caret - limit), Math.Min (caret, limit));
			} else {
				if (!HtmlField.Selection.IsEmpty)
					return null;

				var end = HtmlField.CaretPosition.GetInsertionPosition (LogicalDirection.Backward);
				var buffer = new char[limit];
				int count = end.GetTextInRun (LogicalDirection.Backward, buffer, 0, limit);

				before = buffer.AsSpan (0, count);
			}

			int colon = before.LastIndexOf (':');

			if (colon < 0 || colon == before.Length - 1 ||
				(colon > 0 && !char.IsWhiteSpace (before[colon - 1]) && before[colon - 1] is not ('(' or '[')))
				return null;

			foreach (char c in before[(colon + 1)..]) {
				if (!char.IsAsciiLetter (c))
					return null;
			}

			return before[(colon + 1)..].ToString ();
		}

		void ShowEmojiSuggestions (TextBoxBase editor)
		{
			if (!suggestEmoji || !editor.IsKeyboardFocused || EmojiPrefix (editor) is not { } prefix)
				return;

			EmojiMatches.Children.Clear ();

			foreach (var item in emojiAliases) {
				if (!item.Alias.StartsWith (prefix, StringComparison.OrdinalIgnoreCase))
					continue;

				EmojiMatches.Children.Add (new Button {
					Content = $"{item.Glyph}  :{item.Alias}", Tag = item, Focusable = false,
					HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness (6, 2, 6, 2)
				});
			}

			var rect = editor == HtmlField ? HtmlField.CaretPosition.GetCharacterRect (LogicalDirection.Forward) :
				BodyField.GetRectFromCharacterIndex (BodyField.CaretIndex);

			if (rect.IsEmpty || EmojiMatches.Children.Count == 0)
				return;

			EmojiPopup.PlacementTarget = editor;
			EmojiPopup.HorizontalOffset = rect.Left;
			EmojiPopup.VerticalOffset = rect.Bottom;
			EmojiPopup.IsOpen = true;
		}

		void OnEmojiSuggestionKey (object sender, KeyEventArgs e)
		{
			if (!EmojiPopup.IsOpen || EmojiPopup.PlacementTarget != sender || Keyboard.Modifiers != ModifierKeys.None)
				return;

			if (e.Key == Key.Tab) {
				e.Handled = AcceptEmojiSuggestion ((Button) EmojiMatches.Children[0]);
			} else if (e.Key == Key.Escape) {
				EmojiPopup.IsOpen = false;
				e.Handled = true;
			}
		}

		void OnEmojiSuggestionClick (object sender, RoutedEventArgs e)
		{
			if (e.OriginalSource is Button button)
				AcceptEmojiSuggestion (button);
		}

		bool AcceptEmojiSuggestion (Button button)
		{
			EmojiPopup.IsOpen = false;

			if (EmojiPopup.PlacementTarget is not TextBoxBase editor || EmojiPrefix (editor) is not { } prefix ||
				button.Tag is not EmojiAlias { Alias: string name, Glyph: string emoji } || !name.StartsWith (prefix, StringComparison.OrdinalIgnoreCase))
				return false;

			int length = prefix.Length + 1;

			using (editor.DeclareChangeBlock ()) {
				if (editor == BodyField) {
					int start = BodyField.CaretIndex - length;

					BodyField.Select (start, length);
					BodyField.SelectedText = emoji;
					BodyField.CaretIndex = start + emoji.Length;
				} else {
					var end = HtmlField.CaretPosition.GetInsertionPosition (LogicalDirection.Backward);

					HtmlField.Selection.Select (end.GetPositionAtOffset (-length), end);
					HtmlField.Selection.Text = emoji;
					HtmlField.CaretPosition = HtmlField.Selection.End;
				}
			}

			return true;
		}
	}
}
