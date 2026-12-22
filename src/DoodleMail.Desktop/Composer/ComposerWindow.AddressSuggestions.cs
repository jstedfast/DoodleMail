// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		TextBox? suggestionField;
		int suggestionVersion;

		/// <summary>
		/// Displays a suggested mailbox or contact list in a recipient field.
		/// </summary>
		/// <remarks>
		/// For a list, the label names the group and the members capture its recipients at lookup time.
		/// </remarks>
		/// <param name="Label">The name or address on the first line.</param>
		/// <param name="Subtitle">The distinct email address or the list's size and source.</param>
		/// <param name="Avatar">The identity used for the photo or initials.</param>
		/// <param name="Mailbox">The formatted mailbox to insert, or an empty string for a list.</param>
		/// <param name="Members">The recipients in a list, or <see langword="null"/> for a mailbox.</param>
		sealed record RecipientSuggestion (string Label, string Subtitle, object Avatar, string Mailbox, ContactAddress[]? Members = null) : IRecipientRow;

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
			RecipientMatches.ItemsSource = null;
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

			var suggestions = new List<RecipientSuggestion> (matches.Count + lists.Count);

			foreach (var match in matches) {
				if (!MailboxAddress.TryParse (match.Address, out var mailbox) || mailbox.Domain.Length == 0 ||
					match.Name?.IndexOfAny (['\r', '\n']) >= 0)
					continue;

				mailbox.Name = match.Name;

				var label = SenderBadge.NameOf (mailbox);
				var subtitle = label == mailbox.Address ? string.Empty : mailbox.Address;
				var avatar = SenderBadge.ForRecipient (label, mailbox.Address, account.Id);

				suggestions.Add (new RecipientSuggestion (label, subtitle, avatar, mailbox.ToString ()));
			}

			foreach (var (list, recipients) in lists) {
				var source = list.AccountId == Guid.Empty ? "Local Contacts" : account.Login;
				var avatar = SenderBadge.ForRecipient (list.Name, null, account.Id);

				suggestions.Add (new RecipientSuggestion (list.Name, $"List ({recipients.Length}) - {source}", avatar, string.Empty, recipients));
			}

			if (suggestions.Count == 0) {
				CloseRecipientSuggestions ();
				return;
			}

			RecipientMatches.ItemsSource = suggestions;
			RecipientMatches.SelectedIndex = 0;
			RecipientPopup.PlacementTarget = field;
			RecipientPopup.IsOpen = true;
			RecipientMatches.ScrollIntoView (0);
		}

		/// <summary>
		/// Accepts the recipient clicked in the suggestion list.
		/// </summary>
		/// <remarks>
		/// The clicked row can differ from the keyboard selection.
		/// </remarks>
		/// <param name="sender">The suggestion list.</param>
		/// <param name="e">The click routed from the chosen row.</param>
		void OnRecipientSuggestionClick (object? sender, RoutedEventArgs e)
		{
			if (e.Source is Button { Content: RecipientSuggestion suggestion })
				AcceptRecipientSuggestion (suggestion);
		}

		/// <summary>
		/// Replaces the address at the caret with a mailbox or one named contact list.
		/// </summary>
		/// <remarks>
		/// Invalid list members leave the field unchanged. Incomplete input elsewhere in the field
		/// keeps the group editable until all recipients can be committed.
		/// </remarks>
		/// <param name="suggestion">The row chosen with the keyboard or pointer.</param>
		void AcceptRecipientSuggestion (RecipientSuggestion suggestion)
		{
			if (suggestionField is not { } field || field.Text is not { } text)
				return;

			var (start, end) = RecipientToken (text, field.CaretIndex);
			string address = suggestion.Mailbox;

			if (suggestion.Members is { } recipients) {
				try {
					using var message = ComposerMessage.CreateContactMessage (recipients, suggestion.Label);

					address = ComposerMessage.FormatRecipients (message.To);
				} catch (FormatException ex) {
					CloseRecipientSuggestions ();
					_ = MessageBox.ShowAsync (this, ex.Message, "Cannot add list", MessageBoxButton.OK, MessageBoxImage.Error);
					return;
				}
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
			} else if (e.Key is Key.Enter or Key.Tab && RecipientMatches.SelectedItem is RecipientSuggestion suggestion) {
				AcceptRecipientSuggestion (suggestion);
			} else if (e.Key is Key.Up or Key.Down) {
				int count = RecipientMatches.ItemCount;

				RecipientMatches.SelectedIndex = (RecipientMatches.SelectedIndex + (e.Key == Key.Down ? 1 : -1) + count) % count;
				RecipientMatches.ScrollIntoView (RecipientMatches.SelectedIndex);
			} else {
				return false;
			}

			e.Handled = true;
			return true;
		}
	}
}
