// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		SearchSyntax searchSyntax;
		bool searchSuggestionsPending;

		void CloseSearchSuggestions ()
		{
			searchSuggestionsPending = false;
			SearchPopup.IsOpen = false;
			SearchMatches.ItemsSource = null;
		}

		void OnSearchInputChanged (object? sender, AvaloniaPropertyChangedEventArgs e)
		{
			if (!SearchBox.IsFocused || searchSuggestionsPending)
				return;

			if (e.Property == TextBox.TextProperty || e.Property == TextBox.CaretIndexProperty ||
				e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty) {
				// Text, selection and caret changes for one keystroke arrive separately.
				searchSuggestionsPending = true;
				Dispatcher.UIThread.Post (RefreshSearchSuggestions);
			}
		}

		void RefreshSearchSuggestions ()
		{
			if (!searchSuggestionsPending)
				return;

			searchSuggestionsPending = false;

			if (!IsActive || !SearchBox.IsFocused || SearchBox.SelectionStart != SearchBox.SelectionEnd ||
				SearchBox.Text is not { Length: > 0 } text) {
				CloseSearchSuggestions ();
				return;
			}

			var matches = SearchSuggestion.Find (text, SearchBox.CaretIndex, searchSyntax, IsRemote || searchArea.Scope == SearchScope.AllAccounts);

			if (matches.Count == 0) {
				CloseSearchSuggestions ();
				return;
			}

			SearchMatches.ItemsSource = matches;
			SearchMatches.SelectedIndex = -1;
			SearchPopup.IsOpen = true;
			SearchMatches.ScrollIntoView (0);
		}

		void OnSearchSuggestionClick (object? sender, RoutedEventArgs e)
		{
			if (!searchSuggestionsPending && e.Source is Button { DataContext: SearchSuggestion suggestion })
				AcceptSearchSuggestion (suggestion);
		}

		void AcceptSearchSuggestion (SearchSuggestion suggestion)
		{
			SearchBox.SelectionStart = suggestion.Start;
			SearchBox.SelectionEnd = suggestion.End;
			SearchBox.SelectedText = suggestion.Text;
			SearchBox.CaretIndex = suggestion.Start + suggestion.Text.Length;

			if (suggestion.Text.EndsWith (':'))
				RefreshSearchSuggestions ();
			else
				CloseSearchSuggestions ();
		}

		bool OnSearchSuggestionKey (KeyEventArgs e)
		{
			if (e.KeyModifiers != KeyModifiers.None)
				return false;

			if (searchSuggestionsPending)
				RefreshSearchSuggestions ();

			if (!SearchPopup.IsOpen)
				return false;

			int index = SearchMatches.SelectedIndex;
			int count = SearchMatches.ItemCount;

			if (e.Key == Key.Escape) {
				CloseSearchSuggestions ();
			} else if (e.Key is Key.Up or Key.Down) {
				index = e.Key == Key.Down ? (index + 1) % count : index <= 0 ? count - 1 : index - 1;
				SearchMatches.SelectedIndex = index;
				SearchMatches.ScrollIntoView (index);
			} else if (e.Key == Key.Tab || (e.Key == Key.Enter && index >= 0)) {
				if (SearchMatches.Items[Math.Max (index, 0)] is SearchSuggestion suggestion)
					AcceptSearchSuggestion (suggestion);
			} else {
				return false;
			}

			e.Handled = true;
			return true;
		}
	}
}
