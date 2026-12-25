// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		bool searchSuggestionsPending;
		SearchSyntax searchSyntax;

		void CloseSearchSuggestions ()
		{
			searchSuggestionsPending = false;
			SearchPopup.Dismiss ();
		}

		void OnSearchInputChanged (object? sender, AvaloniaPropertyChangedEventArgs e)
		{
			if (!SearchBox.IsFocused || searchSuggestionsPending)
				return;

			if (e.Property == TextBox.TextProperty || e.Property == TextBox.CaretIndexProperty ||
				e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty) {
				// Text, selection and caret changes for one keystroke arrive separately.
				SearchPopup.CancelLookup ();
				searchSuggestionsPending = true;
				Dispatcher.UIThread.Post (RefreshSearchSuggestions);
			}
		}

		IFolderEntry[] CaptureSearchSummaries (SearchArea area)
		{
			if (search == null || search.Target != location || (search.Combined && search.Area != area))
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

			if (request.Kind == SearchValueKind.MessageId)
				return request.MessageIds (rows.SelectMany (row => row.ThreadReferences.Prepend (row.MessageId)));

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

		IEnumerable<(string Value, string Description)> AccountSuggestions (Location target, SearchArea area)
		{
			bool all = area.Scope == SearchScope.AllAccounts || target.Kind == Destination.UnifiedInbox;

			if (all || target.Account == null || target.Account.Provider == MailHost.Pop3)
				yield return ("Local Folders", "Local archive and POP mail");

			foreach (var account in notificationAccounts) {
				if (account.Provider == MailHost.Pop3 || (!all && account.Id != target.Account?.Id))
					continue;

				var address = account.EmailAddress ?? account.Login;
				var label = account.Description.Trim ();

				if (label.Length > 0)
					yield return (label, address);

				yield return (address, label.Length > 0 ? label : "Account");
			}
		}

		IEnumerable<(string Value, string Description)> FolderSuggestions (Location target, SearchArea area)
		{
			foreach (var (folder, _) in FolderTree.SearchFolders (target, area)) {
				var (name, path) = FolderTree.SearchFolderName (folder);

				yield return (name, "All folders with this name");

				if (path != name)
					yield return (path, "Full folder path");
			}
		}

		SearchValueLookup CreateSearchLookup ()
		{
			var target = location;
			var original = ScopePicker.Area;
			var accountId = target.Account?.Id ?? Guid.Empty;

			return async (area, request, stop) => {
				if (location != target || ScopePicker.Area != original)
					return [];

				if (request.Kind == SearchValueKind.SavedSearch)
					return request.SavedSearches (savedSearches);

				if (request.Kind == SearchValueKind.Account)
					return request.ScopeValues (AccountSuggestions (target, area));

				if (request.Kind == SearchValueKind.Folder)
					return request.ScopeValues (FolderSuggestions (target, area));

				var rows = CaptureSearchSummaries (area);
				var others = (area.Scope == SearchScope.AllAccounts || target.Kind == Destination.UnifiedInbox) && request.Kind == SearchValueKind.Address
					? notificationAccounts.Select (account => account.Id).Where (id => id != accountId).ToArray () : [];
				var matches = await Task.Run (() => FindSearchValues (request, rows, accountId, others, stop), stop);

				return location == target && ScopePicker.Area == original ? matches : [];
			};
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

			var area = ScopePicker.Area;
			var matches = SearchSuggestion.Find (text, SearchBox.CaretIndex, searchSyntax, area.CanSearchRemote (CanSearchImap), out var request);

			if (request != null)
				await SearchPopup.SuggestValuesAsync (SearchBox, area, request, CreateSearchLookup ());
			else
				SearchPopup.ShowMatches (SearchBox, matches);
		}

		void AcceptSearchSuggestion (SearchSuggestion suggestion)
		{
			if (searchSuggestionsPending)
				return;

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
			var flyout = new SearchDateFlyout (syntax, null, value => {
				if (SearchBox.Text == text && searchSyntax == syntax) {
					SearchBox.Focus ();
					InsertSearchSuggestion (suggestion, value);
				}
			});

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

			return SearchPopup.HandleKey (e);
		}
	}
}
