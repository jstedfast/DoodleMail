// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		bool automaticNumbering;
		bool automaticBullets;
		bool automaticLines;
		bool superscriptOrdinals;
		bool replaceFractions;
		bool replaceHyphens;
		bool updatingFont;

		void InitializeFormatting ()
		{
			FormatMenu.Attach (HtmlField);
			FontList.ItemsSource = MailFontChoices.Families;
			SizeList.ItemsSource = MailFont.Sizes;

			var font = Preferences.User.Typography.Composing;
			var family = MailFontChoices.Families.Contains (font.Family) ? font.Family : FontFamily.Name;

			HtmlField.SetDefaultFont (family, font.Points);
			BodyField.FontFamily = new Avalonia.Media.FontFamily (family);
			BodyField.FontSize = font.Points * 96 / 72;
			FontList.SelectionChanged += (_, _) => {
				if (!updatingFont && FontList.SelectedItem is string name) {
					HtmlField.ExecCommand ("fontName", MailFont.CssFamily (name));
					HtmlField.FocusEditor ();
				}
			};

			SizeList.SelectionChanged += (_, _) => {
				if (!updatingFont && SizeList.SelectedItem is double points) {
					HtmlField.ExecCommand ("fontSize", points);
					HtmlField.FocusEditor ();
				}
			};

			HtmlField.StateChanged += (_, state) => UpdateFont (state);

			superscriptOrdinals = Preferences.User.SuperscriptOrdinals;
			replaceHyphens = Preferences.User.ReplaceHyphens;
			replaceFractions = Preferences.User.ReplaceFractions;
			automaticBullets = Preferences.User.AutomaticBullets;
			automaticNumbering = Preferences.User.AutomaticNumbering;
			automaticLines = Preferences.User.AutomaticLines;
			BodyField.AddHandler (TextInputEvent, OnPlainTextInput, RoutingStrategies.Tunnel);

			InitializeEmojiSuggestions ();
			ApplyAutoFormat ();
		}

		void UpdateFont (HtmlEditorState state)
		{
			updatingFont = true;
			FormatMenu.UpdateFormatButtons (BoldButton, ItalicButton, UnderlineButton, StrikeButton);
			FontList.SelectedItem = MailFontChoices.Families.FirstOrDefault (name => string.Equals (name, state.Family, StringComparison.OrdinalIgnoreCase));
			SizeList.SelectedItem = MailFont.Sizes.Contains (state.Size) ? state.Size : null;
			updatingFont = false;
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

		void OnLineSpacing (object? sender, RoutedEventArgs e)
		{
			if (sender is not MenuItem { Header: string value })
				return;

			var multiplier = double.Parse (value, CultureInfo.InvariantCulture);

			HtmlField.ExecCommand ("lineHeight", multiplier.ToString (CultureInfo.InvariantCulture));
			HtmlField.FocusEditor ();
		}

		void OnStyle (object? sender, RoutedEventArgs e)
		{
			if (sender is MenuItem { Header: string style })
				FormatMenu.ApplyStyle (style);
		}

		void OnLinkOptionsOpening (object? sender, System.ComponentModel.CancelEventArgs e)
		{
			RemoveLink.IsEnabled = HtmlField.State?.Link == true;
		}

		void OnRemoveLink (object? sender, RoutedEventArgs e)
		{
			ComposerLinkWindow.Remove (HtmlField);
		}

		async void OnInsertLink (object? sender, RoutedEventArgs e)
		{
			await EditLinkAsync ();
		}

		Task EditLinkAsync ()
		{
			return ComposerLinkWindow.EditAsync (HtmlField);
		}
	}
}
