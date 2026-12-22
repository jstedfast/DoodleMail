// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		CancellationTokenSource? searchLookup;
		bool searchSuggestionsPending;
		SearchSyntax searchSyntax;

		void CloseSearchSuggestions ()
		{
			searchLookup?.Cancel ();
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
				searchLookup?.Cancel ();
				searchSuggestionsPending = true;
				Dispatcher.UIThread.Post (RefreshSearchSuggestions);
			}
		}

		IFolderEntry[] CaptureSearchSummaries ()
		{
			if (search == null || search.Target != location || (search.Combined && search.Area != searchArea))
				return [];

			var source = Messages.ItemsSource is VirtualMessageList list ? list.ResidentRows : Messages.ItemsSource;
			var loaded = source?.OfType<IFolderEntry> ().Take (FirstSummaryWindow) ?? [];

			// Include the unfiltered page when refining a search with few or no results.
			return loaded.Concat ((search.FolderPreview ?? []).OfType<IFolderEntry> ())
				.Select (Membership).OrderByDescending (row => ((IMessageListItem) row).Received).ToArray ();
		}

		static IEnumerable<MailboxAddress> RecentCorrespondents (IFolderEntry row)
		{
			if (row is InboxRow remote) {
				var addresses = remote.Headers.Addresses;

				return addresses.From.Mailboxes.Concat (addresses.To.Mailboxes).Concat (addresses.Cc.Mailboxes);
			}

			return row is ArchiveRow local ? ArchiveCorrespondents (local) : [];
		}

		static IEnumerable<MailboxAddress> ArchiveCorrespondents (ArchiveRow row)
		{
			foreach (var header in new[] { row.Sender, row.To, row.Cc }) {
				if (header.Length == 0)
					continue;

				foreach (var value in header.Split ('\n')) {
					if (InternetAddressList.TryParse (value, out var addresses)) {
						foreach (var mailbox in addresses.Mailboxes)
							yield return mailbox;
					}
				}
			}
		}

		static IEnumerable<string?> CachedListHeaders (IFolderEntry row)
		{
			if (row is InboxRow remote)
				return [remote.ListIdHeader];

			return row is ArchiveRow local ? local.ListIdHeaders.Split ('\n', StringSplitOptions.RemoveEmptyEntries) : [];
		}

		List<SearchSuggestion> FindSearchValues (SearchValueRequest request, IFolderEntry[] rows, Guid accountId, Guid[] others, CancellationToken stop)
		{
			if (request.Kind == SearchValueKind.ListId)
				return request.ListIds (rows.SelectMany (CachedListHeaders));

			var contacts = new List<ContactAddress> ();

			if (request.Prefix.Length > 0) {
				try {
					contacts.AddRange (book.SearchRecipientContacts (accountId, request.Prefix));

					foreach (var id in others) {
						stop.ThrowIfCancellationRequested ();
						contacts.AddRange (book.SearchContacts (id, request.Prefix));
					}
				} catch (Exception ex) when (ex is not OperationCanceledException && AddressSuggestions.IsSyncError (ex)) {
					Trace.TraceWarning ("Local search contact lookup failed ({0}).", ex.GetType ().Name);
				}
			}

			stop.ThrowIfCancellationRequested ();
			return request.Addresses (contacts, rows.SelectMany (RecentCorrespondents));
		}

		async void RefreshSearchSuggestions ()
		{
			if (!searchSuggestionsPending)
				return;

			searchSuggestionsPending = false;

			if (!IsActive || !SearchBox.IsFocused || SearchBox.SelectionStart != SearchBox.SelectionEnd ||
				SearchBox.Text is not { Length: > 0 } text) {
				CloseSearchSuggestions ();
				return;
			}

			var target = location;
			var area = searchArea;
			bool all = area.Scope == SearchScope.AllAccounts;
			var matches = SearchSuggestion.Find (text, SearchBox.CaretIndex, searchSyntax, IsRemote || all, out var request);

			if (request != null) {
				CloseSearchSuggestions ();

				using var lookup = searchLookup = new CancellationTokenSource ();

				try {
					await Task.Delay (150, lookup.Token);

					var rows = CaptureSearchSummaries ();
					var accountId = target.Account?.Id ?? Guid.Empty;
					var others = all && request.Kind == SearchValueKind.Address
						? notificationAccounts.Select (account => account.Id).Where (id => id != accountId).ToArray () : [];

					matches = await Task.Run (() => FindSearchValues (request, rows, accountId, others, lookup.Token), lookup.Token);

					if (lookup.IsCancellationRequested || location != target || searchArea != area || !SearchBox.IsFocused || !IsActive)
						return;
				} catch (OperationCanceledException) when (lookup.IsCancellationRequested) {
					return;
				} finally {
					if (searchLookup == lookup)
						searchLookup = null;
				}
			}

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
			if (suggestion.IsDatePicker) {
				ShowSearchCalendar (suggestion);
				return;
			}

			InsertSearchSuggestion (suggestion, suggestion.Text);
		}

		void ShowSearchCalendar (SearchSuggestion suggestion)
		{
			var text = SearchBox.Text;
			var syntax = searchSyntax;
			var calendar = new Calendar { SelectedDate = DateTime.Today };
			var insert = new Button { Content = "_Insert date", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
			var flyout = new Flyout {
				Content = new StackPanel { Spacing = 8, Children = { calendar, insert } }
			};

			insert.Click += (_, _) => {
				flyout.Hide ();

				if (calendar.SelectedDate is DateTime day && SearchBox.Text == text && searchSyntax == syntax) {
					SearchBox.Focus ();
					InsertSearchSuggestion (suggestion, FolderQuery.FormatDate (DateOnly.FromDateTime (day), syntax));
				}
			};

			CloseSearchSuggestions ();
			flyout.ShowAt (SearchBox);
		}

		void InsertSearchSuggestion (SearchSuggestion suggestion, string value)
		{
			SearchBox.SelectionStart = suggestion.Start;
			SearchBox.SelectionEnd = suggestion.End;
			SearchBox.SelectedText = value;
			SearchBox.CaretIndex = suggestion.Start + value.Length;

			if (value.EndsWith (':'))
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
