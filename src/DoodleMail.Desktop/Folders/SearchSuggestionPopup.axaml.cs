// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Looks up addresses or mailing list IDs from cached data for the current search scope.
	/// </summary>
	internal delegate Task<List<SearchSuggestion>> SearchValueLookup (SearchArea area, SearchValueRequest request, CancellationToken stop);

	/// <summary>
	/// Displays search completions without taking focus from the active query or value editor.
	/// </summary>
	internal partial class SearchSuggestionPopup : Popup
	{
		CancellationTokenSource? pending;

		/// <summary>
		/// Initializes the completion list and its mouse selection handler.
		/// </summary>
		public SearchSuggestionPopup ()
		{
			InitializeComponent ();

			Matches.AddHandler (Button.ClickEvent, (_, e) => {
				if (IsOpen && PlacementTarget is TextBox editor && e.Source is Button { DataContext: SearchSuggestion item })
					Accepted?.Invoke (editor, item);
			});
		}

		/// <summary>
		/// Raised with the original editor and selected suggestion on mouse or keyboard acceptance.
		/// </summary>
		internal event Action<TextBox, SearchSuggestion>? Accepted;

		/// <summary>
		/// Cancels a value lookup without closing the popup between successive operator prefixes.
		/// </summary>
		internal void CancelLookup ()
		{
			pending?.Cancel ();
		}

		/// <summary>
		/// Cancels pending work and releases the previous editor and matches.
		/// </summary>
		internal void Dismiss ()
		{
			CancelLookup ();
			IsOpen = false;
			Matches.ItemsSource = null;
			PlacementTarget = null;
		}

		/// <summary>
		/// Replaces the list for an editor, leaving Enter available to search until a row is selected.
		/// </summary>
		internal void ShowMatches (TextBox editor, List<SearchSuggestion> matches)
		{
			if (matches.Count == 0) {
				Dismiss ();
				return;
			}

			PlacementTarget = editor;
			Matches.ItemsSource = matches;
			Matches.SelectedIndex = -1;
			IsOpen = true;
			Matches.ScrollIntoView (0);
		}

		/// <summary>
		/// Requests cached values after a short typing pause. Only the latest focused editor may display results.
		/// </summary>
		internal async Task SuggestValuesAsync (TextBox editor, SearchArea area, SearchValueRequest request, SearchValueLookup lookup)
		{
			using var source = new CancellationTokenSource ();

			Dismiss ();
			pending = source;

			try {
				await Task.Delay (150, source.Token);
				var matches = await lookup (area, request, source.Token);

				if (!source.IsCancellationRequested && editor.IsFocused)
					ShowMatches (editor, matches);
			} catch (OperationCanceledException) when (source.IsCancellationRequested) {
				return;
			} finally {
				if (pending == source)
					pending = null;
			}
		}

		/// <summary>
		/// Navigates or accepts completions, or dismisses the list before the editor handles Escape.
		/// </summary>
		/// <returns>True if the popup consumed the key.</returns>
		internal bool HandleKey (KeyEventArgs e)
		{
			if (!IsOpen || e.KeyModifiers != KeyModifiers.None || PlacementTarget is not TextBox editor)
				return false;

			int index = Matches.SelectedIndex;
			int count = Matches.ItemCount;

			if (e.Key == Key.Escape) {
				Dismiss ();
			} else if (e.Key is Key.Up or Key.Down) {
				index = e.Key == Key.Down ? (index + 1) % count : index <= 0 ? count - 1 : index - 1;
				Matches.SelectedIndex = index;
				Matches.ScrollIntoView (index);
			} else if (e.Key == Key.Tab || (e.Key == Key.Enter && index >= 0)) {
				if (Matches.Items[Math.Max (index, 0)] is SearchSuggestion suggestion)
					Accepted?.Invoke (editor, suggestion);
			} else {
				return false;
			}

			e.Handled = true;
			return true;
		}
	}
}
