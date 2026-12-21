// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		TextBox? suggestionField;
		int suggestionVersion;
		int selectedSuggestion;

		static (int Start, int End) RecipientToken (string text, int caret)
		{
			int start = 0, end = text.Length, comments = 0;
			bool quoted = false, angle = false, literal = false;

			// A quoted display name, comment, or domain literal may contain list delimiters.
			for (int i = 0; i < end; i++) {
				char c = text[i];

				if ((quoted || comments > 0 || literal) && c == '\\') {
					i++;
				} else if (comments > 0) {
					if (c == '(')
						comments++;
					else if (c == ')')
						comments--;
				} else if (literal) {
					literal = c != ']';
				} else if (c == '"') {
					quoted = !quoted;
				} else if (!quoted) {
					switch (c) {
					case '(': comments++; break;
					case '[': literal = true; break;
					case '<': angle = true; break;
					case '>': angle = false; break;
					case ',': case ';': case ':':
						if (!angle) {
							if (i >= caret)
								end = i;
							else
								start = i + 1;
						}

						break;
					}
				}
			}

			// Trim leading and trailing whitespace from the token.
			while (start < end && char.IsWhiteSpace (text[start]))
				start++;

			while (end > start && char.IsWhiteSpace (text[end - 1]))
				end--;

			return (start, end);
		}

		void CloseRecipientSuggestions ()
		{
			suggestionVersion++;
			suggestionField = null;
			RecipientPopup.IsOpen = false;
			RecipientMatches.Children.Clear ();
		}

		void OnRecipientInputChanged (object? sender, AvaloniaPropertyChangedEventArgs e)
		{
			if (sender is TextBox { IsFocused: true } field && (e.Property == TextBox.TextProperty ||
				e.Property == TextBox.CaretIndexProperty || e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty))
				RefreshRecipientSuggestions (field);
		}

		async void RefreshRecipientSuggestions (TextBox field)
		{
			CloseRecipientSuggestions ();

			if (!IsActive || !field.IsFocused || field.SelectionStart != field.SelectionEnd ||
				field.Text is not { Length: > 0 } text || AccountList.SelectedItem is not MailAccount account)
				return;

			var (start, end) = RecipientToken (text, field.CaretIndex);
			if (end == start)
				return;

			suggestionField = field;

			int version = suggestionVersion;
			string query = text[start..end];

			await Task.Delay (150);
			if (version != suggestionVersion)
				return;

			IReadOnlyList<(ContactGroup List, ContactAddress[] Recipients)> lists;
			IReadOnlyList<ContactAddress> matches;

			try {
				(matches, lists) = await Task.Run (() => (AddressSuggestions.Search (account.Id, query), AddressSuggestions.SearchLists (account.Id, query)));
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				Trace.TraceWarning ("Local address suggestion lookup failed ({0}).", ex.GetType ().Name);

				if (version == suggestionVersion)
					CloseRecipientSuggestions ();

				return;
			}

			if (version != suggestionVersion || !field.IsFocused || account.Id != (AccountList.SelectedItem as MailAccount)?.Id)
				return;

			foreach (var match in matches) {
				if (!MailboxAddress.TryParse (match.Address, out var mailbox) || mailbox.Domain.Length == 0 ||
					match.Name?.IndexOfAny (['\r', '\n']) >= 0)
					continue;

				mailbox.Name = match.Name;

				string address = mailbox.ToString ();
				AddSuggestion (address, address);
			}

			foreach (var (list, recipients) in lists) {
				var source = list.AccountId == Guid.Empty ? "Local Contacts" : account.Login;

				AddSuggestion ($"List ({recipients.Length}): {list.Name} - {source}", recipients);
			}

			if (RecipientMatches.Children.Count == 0) {
				CloseRecipientSuggestions ();
				return;
			}

			selectedSuggestion = 0;
			RecipientPopup.PlacementTarget = field;
			RecipientPopup.IsOpen = true;
			HighlightRecipientSuggestion ();
		}

		/// <summary>
		/// Adds a mailbox or contact list to the composer suggestions.
		/// </summary>
		/// <remarks>
		/// The button retains the recipients separately from its label so a list can expand into multiple
		/// mailboxes without moving focus out of the address field.
		/// </remarks>
		/// <param name="title">The text to display in the popup.</param>
		/// <param name="addresses">A formatted mailbox string or the array of recipients in a list.</param>
		void AddSuggestion (string title, object addresses)
		{
			var label = new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis };
			var button = new Button {
				Content = label, Tag = addresses, Focusable = false, MinHeight = 24,
				HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left
			};

			button.Click += OnRecipientSuggestionClick;
			RecipientMatches.Children.Add (button);
		}

		void HighlightRecipientSuggestion ()
		{
			for (int i = 0; i < RecipientMatches.Children.Count; i++) {
				var button = (Button) RecipientMatches.Children[i];

				if (i == selectedSuggestion) {
					button.Bind (BackgroundProperty, button.GetResourceObservable ("SubtleFillColorTertiaryBrush"));
					button.BringIntoView ();
				} else {
					button.ClearValue (BackgroundProperty);
				}
			}
		}

		void OnRecipientSuggestionClick (object? sender, RoutedEventArgs e)
		{
			if (sender is Button button && RecipientMatches.Children.Contains (button))
				AcceptRecipientSuggestion (button);
		}

		void AcceptRecipientSuggestion (Button button)
		{
			if (suggestionField is not { } field || field.Text is not { } text)
				return;

			var (start, end) = RecipientToken (text, field.CaretIndex);
			string address;

			if (button.Tag is ContactAddress[] recipients) {
				try {
					using var message = ComposerMessage.CreateContactMessage (recipients);

					address = message.To.ToString ();
				} catch (FormatException ex) {
					CloseRecipientSuggestions ();
					_ = MessageBox.ShowAsync (this, ex.Message, "Cannot expand list", MessageBoxButton.OK, MessageBoxImage.Error);
					return;
				}
			} else if (button.Tag is string single) {
				address = single;
			} else {
				return;
			}

			field.Text = text[..start] + address + text[end..];

			if (!CommitRecipients (field))
				field.CaretIndex = start + address.Length;

			CloseRecipientSuggestions ();
		}

		bool OnRecipientSuggestionKey (KeyEventArgs e)
		{
			if (suggestionField is not { IsFocused: true } || e.KeyModifiers != KeyModifiers.None)
				return false;

			if (e.Key == Key.Escape) {
				CloseRecipientSuggestions ();
			} else if (!RecipientPopup.IsOpen) {
				return false;
			} else if (e.Key is Key.Enter or Key.Tab) {
				AcceptRecipientSuggestion ((Button) RecipientMatches.Children[selectedSuggestion]);
			} else if (e.Key is Key.Up or Key.Down) {
				int count = RecipientMatches.Children.Count;

				selectedSuggestion = (selectedSuggestion + (e.Key == Key.Down ? 1 : -1) + count) % count;
				HighlightRecipientSuggestion ();
			} else {
				return false;
			}

			e.Handled = true;
			return true;
		}
	}
}
