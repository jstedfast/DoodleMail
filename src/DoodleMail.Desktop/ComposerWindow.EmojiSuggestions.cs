// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		sealed record EmojiAlias (string Glyph, string Alias);
		static readonly EmojiAlias[] emojiAliases = [
			new EmojiAlias ("🙂", "smile"), new EmojiAlias ("😀", "grin"), new EmojiAlias ("😂", "joy"),
			new EmojiAlias ("😉", "wink"), new EmojiAlias ("👍", "thumbsup"), new EmojiAlias ("👋", "wave"),
			new EmojiAlias ("❤️", "heart"), new EmojiAlias ("🎉", "party")
		];

		Control? emojiTarget;
		int emojiSelection;
		bool plainLetterTyped;
		bool suggestEmoji;

		void InitializeEmojiSuggestions ()
		{
			suggestEmoji = Preferences.User.SuggestEmoji;

			HtmlField.EmojiQuery += (_, e) => ShowEmojiSuggestions (HtmlField, e.Before, e.Caret);
			HtmlField.EmojiClosed += (_, _) => CloseEmojiSuggestions ();
			HtmlField.LostFocus += (_, _) => CloseEmojiSuggestions ();

			BodyField.AddHandler (TextInputEvent, (_, e) => plainLetterTyped = suggestEmoji && e.Text is { Length: 1 } text && char.IsAsciiLetter (text[0]),
				RoutingStrategies.Tunnel);
			BodyField.TextChanged += (_, _) => Dispatcher.UIThread.Post (ShowPlainEmojiSuggestions, DispatcherPriority.Background);
			BodyField.LostFocus += (_, _) => CloseEmojiSuggestions ();
			BodyField.AddHandler (PointerPressedEvent, (_, _) => CloseEmojiSuggestions (), RoutingStrategies.Tunnel, true);

			Deactivated += (_, _) => CloseEmojiSuggestions ();
		}

		void CloseEmojiSuggestions ()
		{
			if (emojiTarget == HtmlField)
				HtmlField.SetSuggestionsVisible (false);
			EmojiPopup.IsOpen = false;
			emojiTarget = null;
		}

		static string? EmojiPrefix (ReadOnlySpan<char> before)
		{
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

		string? PlainTextBeforeCaret ()
		{
			const int limit = 32;
			var text = BodyField.Text ?? "";
			int caret = BodyField.CaretIndex;

			if (BodyField.SelectionStart != BodyField.SelectionEnd || caret > text.Length)
				return null;

			return text.Substring (Math.Max (0, caret - limit), Math.Min (caret, limit));
		}

		void ShowPlainEmojiSuggestions ()
		{
			bool typed = plainLetterTyped;

			plainLetterTyped = false;

			if (!typed || !BodyField.IsKeyboardFocusWithin || PlainTextBeforeCaret () is not { } before ||
				BodyField.GetVisualDescendants ().OfType<TextPresenter> ().FirstOrDefault () is not { } presenter) {
				if (emojiTarget == BodyField)
					CloseEmojiSuggestions ();
				return;
			}

			var caret = presenter.TextLayout.HitTestTextPosition (BodyField.CaretIndex);

			if (presenter.TranslatePoint (caret.TopLeft, BodyField) is not { } point) {
				CloseEmojiSuggestions ();
				return;
			}

			ShowEmojiSuggestions (BodyField, before, new Rect (point, new Size (1, caret.Height)));
		}

		void ShowEmojiSuggestions (Control target, string before, Rect caret)
		{
			if (!suggestEmoji || EmojiPrefix (before) is not { } prefix) {
				CloseEmojiSuggestions ();
				return;
			}

			EmojiMatches.Children.Clear ();

			foreach (var item in emojiAliases) {
				if (!item.Alias.StartsWith (prefix, StringComparison.OrdinalIgnoreCase))
					continue;

				var button = new Button {
					Content = $"{item.Glyph}  :{item.Alias}", Tag = item, Focusable = false,
					HorizontalAlignment = HorizontalAlignment.Stretch,
					HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness (6, 2, 6, 2), MinHeight = 0
				};

				button.Click += OnEmojiSuggestionClick;
				EmojiMatches.Children.Add (button);
			}

			if (EmojiMatches.Children.Count == 0) {
				CloseEmojiSuggestions ();
				return;
			}

			emojiTarget = target;
			emojiSelection = 0;
			HighlightEmojiSuggestion ();
			EmojiPopup.PlacementTarget = target;
			EmojiPopup.Placement = PlacementMode.AnchorAndGravity;
			EmojiPopup.PlacementRect = caret;
			EmojiPopup.PlacementAnchor = PopupAnchor.BottomLeft;
			EmojiPopup.PlacementGravity = PopupGravity.BottomRight;
			EmojiPopup.IsOpen = true;
			if (target == HtmlField)
				HtmlField.SetSuggestionsVisible (true);
		}

		void HighlightEmojiSuggestion ()
		{
			for (int i = 0; i < EmojiMatches.Children.Count; i++) {
				var button = (Button) EmojiMatches.Children[i];

				if (i == emojiSelection)
					button.Bind (BackgroundProperty, button.GetResourceObservable ("SubtleFillColorTertiaryBrush"));
				else
					button.ClearValue (BackgroundProperty);
			}
		}

		/// <summary>
		/// Handles suggestion keys before the editor sees them: Tab accepts, Up and Down choose, Escape dismisses.
		/// </summary>
		/// <returns>Whether the key was consumed.</returns>
		bool OnEmojiSuggestionKey (KeyEventArgs e)
		{
			if (!EmojiPopup.IsOpen || emojiTarget == null || (!emojiTarget.IsKeyboardFocusWithin && e.Source != emojiTarget) || e.KeyModifiers != KeyModifiers.None)
				return false;

			switch (e.Key) {
			case Key.Tab:
				e.Handled = true;
				_ = AcceptEmojiSuggestionAsync ((Button) EmojiMatches.Children[emojiSelection]);
				break;
			case Key.Escape:
				e.Handled = true;
				CloseEmojiSuggestions ();
				break;
			case Key.Up or Key.Down:
				e.Handled = true;
				emojiSelection = (emojiSelection + (e.Key == Key.Down ? 1 : -1) + EmojiMatches.Children.Count) % EmojiMatches.Children.Count;
				HighlightEmojiSuggestion ();
				break;
			case Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Enter:
				CloseEmojiSuggestions ();
				break;
			}

			return e.Handled;
		}

		async void OnEmojiSuggestionClick (object? sender, RoutedEventArgs e)
		{
			if (sender is Button button)
				await AcceptEmojiSuggestionAsync (button);
		}

		async Task AcceptEmojiSuggestionAsync (Button button)
		{
			var target = emojiTarget;

			CloseEmojiSuggestions ();

			if (button.Tag is not EmojiAlias { Alias: string name, Glyph: string emoji })
				return;

			if (target == HtmlField) {
				// The page checks that the typed prefix is still before the caret.
				var before = await HtmlField.GetTextBeforeCaretAsync ();

				if (EmojiPrefix (before) is { } prefix && name.StartsWith (prefix, StringComparison.OrdinalIgnoreCase))
					await HtmlField.ReplaceBeforeCaretAsync (":" + prefix, emoji);

				HtmlField.FocusEditor ();
			} else if (target == BodyField && PlainTextBeforeCaret () is { } before && EmojiPrefix (before) is { } prefix &&
				name.StartsWith (prefix, StringComparison.OrdinalIgnoreCase)) {
				int length = prefix.Length + 1;
				int start = BodyField.CaretIndex - length;

				BodyField.SelectionStart = start;
				BodyField.SelectionEnd = start + length;
				BodyField.SelectedText = emoji;
				BodyField.CaretIndex = start + emoji.Length;
				BodyField.Focus ();
			}
		}
	}
}
