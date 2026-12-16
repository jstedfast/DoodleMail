// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using DoodleMail.Storage;
using SortField = DoodleMail.Desktop.ContactSortField;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Browses and manages this device's address book and the selected mailbox's provider contacts.
	/// </summary>
	public partial class PeopleView : UserControl
	{
		sealed record ContactSource (MailAccount? Account)
		{
			/// <summary>
			/// Gets the contact owner, or the empty identifier for the device's address book.
			/// </summary>
			internal Guid Id => Account?.Id ?? Guid.Empty;
		}

		ContactSort sort = new ContactSort (SortField.FirstName, false);
		List<CachedContact> people = [];
		CancellationTokenSource? loading;
		ContactSource? source;
		AccountBook? book;
		bool compactCard;
		bool rebuilding;
		int version;

		/// <summary>
		/// Initializes an empty address book; contacts are loaded when the workspace opens.
		/// </summary>
		public PeopleView ()
		{
			InitializeComponent ();

			if (Preferences.User.Get<ContactSort> ("contactSort") is { } saved && Enum.IsDefined (saved.Field))
				sort = saved;

			UpdateSortLabel ();
			UpdateContactActions ();
		}

		bool FavoritesOnly {
			get { return Folders.SelectedItem is TreeViewItem folder && folder.Classes.Contains ("favorites"); }
		}

		/// <summary>
		/// Requests one message addressed to the recipients, using their owning account or the usual From account for local contacts.
		/// </summary>
		internal event Action<MailAccount?, IReadOnlyList<ContactAddress>>? ComposeRequested;

		/// <summary>
		/// Requests a message with the contacts attached in one vCard file. Local contacts have no owning mailbox.
		/// </summary>
		internal event Action<MailAccount?, IReadOnlyList<CachedContact>>? ShareRequested;

		/// <summary>
		/// Gets a snapshot of the selected contacts in display order.
		/// </summary>
		internal CachedContact[] SelectedContacts => Contacts.Selection.SelectedIndexes.Order ().Select (i => (CachedContact) Contacts.Items[i]!).ToArray ();

		/// <summary>
		/// Requests the People view settings page.
		/// </summary>
		internal event Action? SettingsRequested;

		/// <summary>
		/// Rebuilds the supported account folders and reloads the selected folder's local snapshot.
		/// </summary>
		internal void ShowAccounts (AccountBook accounts, Guid? preferred)
		{
			TreeViewItem? first = null, chosen = null;
			var selected = source?.Id ?? preferred;
			bool favorites = FavoritesOnly;

			book = accounts;
			rebuilding = true;

			try {
				Folders.Items.Clear ();

				var sources = book.List ().Where (a => a.Provider is MailHost.Gmail or MailHost.Microsoft365)
					.Select (a => new ContactSource (a)).Prepend (new ContactSource (null));

				foreach (var item in sources) {
					var profile = item.Account;
					var root = new TreeViewItem {
						Header = profile == null ? "Local Contacts" : string.IsNullOrEmpty (profile.Description) ? profile.Login : profile.Description,
						HeaderTemplate = (IDataTemplate) Resources["AccountHeader"]!,
						Tag = item, IsExpanded = true
					};
					var folder = new TreeViewItem { Header = "Your contacts", HeaderTemplate = (IDataTemplate) Resources["FolderHeader"]!, Tag = item };
					var starred = new TreeViewItem { Header = "Favorites", HeaderTemplate = (IDataTemplate) Resources["FavoritesHeader"]!, Tag = item };

					starred.Classes.Add ("favorites");
					ToolTip.SetTip (root, profile?.Login ?? "Stored only on this device");
					root.Items.Add (folder);
					root.Items.Add (starred);
					Folders.Items.Add (root);
					first ??= folder;

					if (item.Id == selected)
						chosen = favorites ? starred : folder;
				}

				Folders.SelectedItem = chosen ?? first;
			} catch (Exception ex) when (MainWindow.IsConnectionError (ex)) {
				ClearFolder ();
				ShowNotice ("Cannot read contact accounts: " + ex.Message);
				return;
			} finally {
				rebuilding = false;
			}

			LoadFolder ();
		}

		void ClearFolder ()
		{
			version++;
			loading?.Cancel ();
			source = null;
			people = [];
			Contacts.ItemsSource = null;
			compactCard = false;
			UpdateLayoutMode ();
			ToolbarImport.IsEnabled = Search.IsEnabled = false;
			UpdateContactActions ();
		}

		void OnAccountHeaderPressed (object? sender, PointerPressedEventArgs e)
		{
			if (sender is Grid header && e.GetCurrentPoint (header).Properties.IsLeftButtonPressed &&
				header.FindAncestorOfType<TreeViewItem> () is { } root) {
				root.IsExpanded = !root.IsExpanded;
				e.Handled = true;
			}
		}

		void OnFolderSelected (object? sender, SelectionChangedEventArgs e)
		{
			if (!rebuilding)
				LoadFolder ();
		}

		void OnRefresh (object? sender, RoutedEventArgs e)
		{
			LoadFolder (refresh: true);
		}

		async void LoadFolder (string? selectId = null, bool refresh = false)
		{
			var selected = (Folders.SelectedItem as TreeViewItem)?.Tag as ContactSource;
			HashSet<string> previous = selectId != null ? [selectId] : selected?.Id == source?.Id ? SelectedContactIds () : [];

			if (selected?.Id != source?.Id)
				Search.Text = "";

			ClearFolder ();
			source = selected;
			FolderTitle.Text = FavoritesOnly ? "Favorites" : "Your contacts";

			if (book is not { } store || selected == null) {
				ShowNotice ("Select a contact folder.");
				return;
			}

			int request = version;
			using var stop = new CancellationTokenSource ();

			loading = stop;

			ShowNotice ("Loading contacts...");

			try {
				if (selected.Account == null) {
					var local = await Task.Run (store.ListLocalContacts);

					if (request == version) {
						people = local.ToList ();
						ToolbarImport.IsEnabled = Search.IsEnabled = true;
						Filter (previous);
					}

					return;
				}

				var snapshot = await Task.Run (() => (HasGrant: store.ReadContactGrant (selected.Id) != null, Contacts: store.ListContacts (selected.Id)));

				if (request != version)
					return;

				people = snapshot.Contacts.ToList ();
				Search.IsEnabled = snapshot.HasGrant || people.Count != 0;
				ToolbarImport.IsEnabled = snapshot.HasGrant;
				Filter (previous);

				if (refresh || !snapshot.HasGrant) {
					ShowNotice ("Syncing contacts...");

					await AddressSuggestions.RefreshAsync (selected.Account, stop.Token);

					stop.Token.ThrowIfCancellationRequested ();

					var contacts = await Task.Run (() => store.ListContacts (selected.Id));

					if (request != version)
						return;

					people = contacts.ToList ();
					ToolbarImport.IsEnabled = Search.IsEnabled = true;
					Filter ();
				}
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// A different folder now owns the view.
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				if (request == version)
					ShowNotice ("Cannot load contacts: " + ex.Message + (selected.Account == null ? "" : " If contact permissions are missing, reconnect this account in Mail."));
			} finally {
				if (loading == stop) {
					loading = null;
					UpdateContactActions ();
				}
			}
		}

		void ShowNotice (string text)
		{
			Status.Text = text;
			Status.IsVisible = text.Length > 0;
		}

		void OnSearch (object? sender, TextChangedEventArgs e)
		{
			if (Search.IsEnabled && source != null)
				Filter ();
		}

		HashSet<string> SelectedContactIds ()
		{
			return Contacts.Selection.SelectedItems.OfType<CachedContact> ().Select (p => p.Id).ToHashSet (StringComparer.Ordinal);
		}

		void Filter (HashSet<string>? selected = null)
		{
			var query = Search.Text?.Trim () ?? "";
			bool favorites = FavoritesOnly;
			var filtered = people.Where (p => (!favorites || p.IsFavorite) && (query.Length == 0 || p.Name.Contains (query, StringComparison.CurrentCultureIgnoreCase) ||
				p.Addresses.Any (address => address.Contains (query, StringComparison.OrdinalIgnoreCase))));
			var comparer = StringComparer.CurrentCultureIgnoreCase;
			var byField = sort.Field == SortField.RecentlyAdded
				? (sort.Descending ? filtered.OrderByDescending (p => p.AddedAt) : filtered.OrderBy (p => p.AddedAt))
				: (sort.Descending ? filtered.OrderByDescending (SortKey, comparer) : filtered.OrderBy (SortKey, comparer));
			var matches = new ObservableCollection<CachedContact> (byField.ThenBy (p => p.Name, comparer).ThenBy (p => p.Id, StringComparer.Ordinal));
			bool wasInCard = compactCard;

			selected ??= SelectedContactIds ();
			Contacts.ItemsSource = matches;
			Contacts.Selection.BeginBatchUpdate ();

			try {
				Contacts.Selection.Clear ();

				for (int i = 0; i < matches.Count && selected.Count > 0; i++) {
					if (selected.Contains (matches[i].Id))
						Contacts.Selection.Select (i);
				}
			} finally {
				Contacts.Selection.EndBatchUpdate ();
			}

			compactCard = wasInCard && Contacts.Selection.Count == 1;
			UpdateLayoutMode ();

			ShowNotice (matches.Count > 0 ? "" : query.Length > 0 ? "No matching contacts." : favorites ? "No favorite contacts." : "No contacts in this address book.");
			UpdateContactActions ();
		}

		void UpdateContactActions ()
		{
			var selection = Contacts.Selection;
			var target = selection.Count == 1 ? Contacts.SelectedItem as CachedContact : null;
			bool multiple = selection.Count > 1;
			bool allFavorites = selection.Count > 0 && selection.SelectedItems.All (p => p is CachedContact { IsFavorite: true });

			ContactActions.DataContext = target;
			ToolbarNew.IsEnabled = Search.IsEnabled;
			ToolbarEdit.IsEnabled = target != null;
			ToolbarShare.IsEnabled = ToolbarFavorite.IsEnabled = selection.Count > 0;
			ToolbarEmail.IsEnabled = multiple ? selection.SelectedItems.All (p => p is CachedContact { HasEmailAddress: true }) : target?.HasEmailAddress == true;
			PeopleSync.IsEnabled = source != null && loading == null;
			ToolbarDelete.IsEnabled = multiple || target != null;
			ToolbarFavorite.Content = allFavorites ? "Remove from Favorites" : "Add to Favorites";
			ToolbarFavorite.Tag = App.Current.Resource (allFavorites ? "FilledStar" : "Star");
		}

		async void OnFavorite (object? sender, RoutedEventArgs e)
		{
			if (book == null || source == null)
				return;

			CachedContact[] targets = sender == ToolbarFavorite ? Contacts.Selection.SelectedItems.OfType<CachedContact> ().ToArray () :
				sender is Control { DataContext: CachedContact person } ? [person] : [];

			if (targets.Length == 0 || targets.Any (p => p.AccountId != source.Id))
				return;

			try {
				bool favorite = targets.Any (p => !p.IsFavorite);
				book.SetContactFavorites (source.Id, targets.Select (p => p.Id).ToArray (), favorite);

				people = (source.Account == null ? book.ListLocalContacts () : book.ListContacts (source.Id)).ToList ();
				Filter ();
			} catch (Exception ex) when (MainWindow.IsConnectionError (ex)) {
				if (TopLevel.GetTopLevel (this) is Window window)
					await MessageBox.ShowAsync (window, ex.Message, "Cannot change favorite", MessageBoxButton.OK, MessageBoxImage.Error);
				else
					ShowNotice ("Cannot change favorite: " + ex.Message);
			}
		}

		void OnEmail (object? sender, RoutedEventArgs e)
		{
			if (sender == ToolbarEmail && Contacts.Selection.Count > 1 && source != null) {
				var recipients = Contacts.Selection.SelectedIndexes.Order ().Select (i => (CachedContact) Contacts.Items[i]!)
					.Where (p => p.AccountId == source.Id && p.HasEmailAddress)
					.Select (p => new ContactAddress (p.Name, p.Addresses[0])).ToArray ();

				if (recipients.Length == Contacts.Selection.Count)
					ComposeRequested?.Invoke (source.Account, recipients);
				return;
			}

			if (sender is Control { DataContext: CachedContact person } && source?.Id == person.AccountId &&
				person.Addresses.FirstOrDefault () is { } address)
				ComposeRequested?.Invoke (source.Account, [new ContactAddress (person.Name, address)]);
		}

		void OnEmailSlotPressed (object? sender, PointerPressedEventArgs e)
		{
			if (sender is Grid { DataContext: CachedContact { Addresses.Count: 0 } })
				e.Handled = true;
		}

		void OnContactAddress (object? sender, RoutedEventArgs e)
		{
			if (sender is HyperlinkButton { DataContext: ContactField { Value: var address }, Tag: CachedContact person } &&
				source?.Id == person.AccountId && person.Addresses.Contains (address)) {
				e.Handled = true;
				ComposeRequested?.Invoke (source.Account, [new ContactAddress (person.Name, address)]);
			}
		}

		void OnActionTapped (object? sender, TappedEventArgs e)
		{
			e.Handled = true;
		}

		void OnContactMenu (object? sender, RoutedEventArgs e)
		{
			if (sender is not Button { Parent: Grid slot, DataContext: CachedContact person } button || source?.Id != person.AccountId)
				return;

			var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };

			AddContactCommand (menu, person, "Edit", "Compose", OnEdit);
			AddContactCommand (menu, person, person.IsFavorite ? "Remove from Favorites" : "Add to Favorites", person.IsFavorite ? "FilledStar" : "Star", OnFavorite);
			menu.Items.Add (new Separator ());
			AddContactCommand (menu, person, "Share as vCard", "Forward", OnShare);
			menu.Items.Add (new Separator ());
			AddContactCommand (menu, person, "Email", "Mail", OnEmail, person.HasEmailAddress);
			menu.Items.Add (new Separator ());
			AddContactCommand (menu, person, "Delete", "Delete", OnDelete);

			button.ContextMenu = menu;
			slot.Classes.Add ("menu");

			menu.Closed += (_, _) => {
				slot.Classes.Remove ("menu");
				if (button.ContextMenu == menu)
					button.ContextMenu = null;
			};

			menu.Open (button);
		}

		void AddContactCommand (ContextMenu menu, CachedContact person, string label, string glyph, EventHandler<RoutedEventArgs> action, bool enabled = true)
		{
			var icon = new PathIcon { Width = 16, Height = 16, Data = (Geometry?) App.Current.Resource (glyph) };
			var item = new MenuItem { Header = label, Icon = icon, DataContext = person, IsEnabled = enabled };

			item.Click += (sender, e) => {
				if (source?.Id == person.AccountId && Contacts.Items.Contains (person))
					action (sender, e);
			};

			menu.Items.Add (item);
		}

		void OnShare (object? sender, RoutedEventArgs e)
		{
			CachedContact[] contacts = sender == ToolbarShare
				? SelectedContacts
				: sender is Control { DataContext: CachedContact person } ? [person] : [];

			if (source != null && contacts.Length > 0 && contacts.All (p => p.AccountId == source.Id))
				ShareRequested?.Invoke (source.Account, contacts);
		}

		string SortKey (CachedContact person)
		{
			return sort.Field switch {
				SortField.FirstName when !string.IsNullOrEmpty (person.GivenName) => person.GivenName,
				SortField.LastName when !string.IsNullOrEmpty (person.FamilyName) => person.FamilyName,
				SortField.Company => person.Company,
				_ => person.Name
			};
		}

		static string FieldLabel (SortField field)
		{
			return field switch {
				SortField.FirstName => "First Name",
				SortField.LastName => "Last Name",
				SortField.Company => "Company",
				SortField.RecentlyAdded => "Recently Added",
				_ => throw new ArgumentOutOfRangeException (nameof (field))
			};
		}

		void UpdateSortLabel ()
		{
			var label = FieldLabel (sort.Field);
			var description = $"Sort contacts by {label}, {(sort.Descending ? "descending" : "ascending")}";

			SortLabel.Text = label;
			DateGlyph.IsVisible = sort.Field == SortField.RecentlyAdded;
			AlphabeticGlyph.IsVisible = !DateGlyph.IsVisible && !sort.Descending;
			ReverseAlphabeticGlyph.IsVisible = !DateGlyph.IsVisible && sort.Descending;
			SortGlyph.RenderTransform = DateGlyph.IsVisible && sort.Descending ? new ScaleTransform (1, -1) : null;
			AutomationProperties.SetName (SortButton, description);
			ToolTip.SetTip (SortButton, description);
		}

		void SetSort (ContactSort choice)
		{
			if (sort == choice)
				return;

			sort = choice;
			UpdateSortLabel ();

			if (Search.IsEnabled && source != null)
				Filter ();

			try {
				Preferences.User.Set ("contactSort", choice);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Cannot save contact sort preference: {0}", ex.Message);
			}
		}

		void OnSortMenu (object? sender, RoutedEventArgs e)
		{
			var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
			bool byDate = sort.Field == SortField.RecentlyAdded;

			menu.Items.Add (new MenuItem { Header = "Sort by", IsEnabled = false });

			foreach (var field in Enum.GetValues<SortField> ()) {
				var item = new MenuItem { Header = FieldLabel (field), ToggleType = MenuItemToggleType.CheckBox, IsChecked = sort.Field == field };

				item.Click += (_, _) => {
					if (sort.Field != field)
						SetSort (new ContactSort (field, field == SortField.RecentlyAdded));
				};

				menu.Items.Add (item);
			}

			menu.Items.Add (new Separator ());
			menu.Items.Add (new MenuItem { Header = "Sort order", IsEnabled = false });

			foreach (bool descending in new[] { byDate, !byDate }) {
				var label = byDate ? (descending ? "Newest on top" : "Oldest on top") : (descending ? "Z-A" : "A-Z");
				var item = new MenuItem { Header = label, ToggleType = MenuItemToggleType.CheckBox, IsChecked = sort.Descending == descending };

				item.Click += (_, _) => SetSort (new ContactSort (sort.Field, descending));
				menu.Items.Add (item);
			}

			SortButton.ContextMenu = menu;
			menu.Open (SortButton);
		}

		void OnContactWebsite (object? sender, RoutedEventArgs e)
		{
			if (sender is not HyperlinkButton { DataContext: ContactField field })
				return;

			e.Handled = true;

			var value = field.Value.Trim ();

			if (!Uri.TryCreate (value, UriKind.Absolute, out _) && value.Length > 0 && char.IsLetterOrDigit (value[0]))
				value = "https://" + value;

			if (ReaderLink.Destination (value) is not { } target || target.StartsWith ("mailto:", StringComparison.OrdinalIgnoreCase))
				ShowNotice ("This contact's website is not a valid web address.");
			else if (!DesktopLauncher.Open (target))
				ShowNotice ("Cannot open this website in the default browser.");
		}

		static string FormatBirthday (string birthday)
		{
			bool timed = DateTimeOffset.TryParseExact (birthday, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp);
			var culture = CultureInfo.CurrentCulture;
			var calendar = culture.DateTimeFormat.Calendar;
			DateTime date = default;

			if (timed || DateTime.TryParseExact (birthday, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) {
				if (timed)
					date = timestamp.DateTime;

				if (date < calendar.MinSupportedDateTime || date > calendar.MaxSupportedDateTime)
					return birthday;

				var formatted = date.ToString ("D", culture);
				var weekday = date.ToString ("dddd", culture);

				if (!formatted.Contains (weekday, StringComparison.CurrentCultureIgnoreCase))
					formatted = weekday + ", " + formatted;

				return timed ? formatted + " " + date.ToString ("t", culture) : formatted;
			}

			// A leap year lets February 29 be displayed without inventing a birth year.
			if (calendar is GregorianCalendar && birthday.StartsWith ("--", StringComparison.Ordinal) && DateOnly.TryParseExact ("2000" + birthday[1..],
				"yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
				return dateOnly.ToString ("M", culture);

			return birthday;
		}

		void OnContactSelected (object? sender, SelectionChangedEventArgs e)
		{
			var person = Contacts.Selection.Count == 1 ? Contacts.SelectedItem as CachedContact : null;

			UpdateContactActions ();

			Card.DataContext = person;
			BirthdayText.Text = FormatBirthday (person?.Birthday ?? "");
			AnniversaryText.Text = FormatBirthday (person?.Anniversary ?? "");
			WorkSection.IsVisible = person is { Company.Length: > 0 } or { JobTitle.Length: > 0 } or { Department.Length: > 0 } or
				{ WorkLocation.Length: > 0 } or { CompanyNamePronunciation.Length: > 0 };
			Card.IsVisible = person != null;
			DetailHint.IsVisible = person == null;
			compactCard &= person != null;

			UpdateLayoutMode ();
		}

		void OnContactTapped (object? sender, TappedEventArgs e)
		{
			if (Contacts.Selection.Count == 1 && e.KeyModifiers == KeyModifiers.None) {
				compactCard = true;
				UpdateLayoutMode ();
			}
		}

		void OnContactKey (object? sender, KeyEventArgs e)
		{
			if (e.Key == Key.Enter && Contacts.Selection.Count == 1 && Panes.Bounds.Width < 600) {
				compactCard = true;
				UpdateLayoutMode ();
				Back.Focus ();
				e.Handled = true;
			}
		}

		void OnBack (object? sender, RoutedEventArgs e)
		{
			compactCard = false;
			UpdateLayoutMode ();
			Contacts.ContainerFromIndex (Contacts.SelectedIndex)?.Focus ();
		}

		void OnPaneSizeChanged (object? sender, SizeChangedEventArgs e)
		{
			UpdateLayoutMode ();
		}

		void UpdateLayoutMode ()
		{
			bool compact = Panes.Bounds.Width < 600;

			ListPane.IsVisible = !compact || !compactCard;
			DetailPane.IsVisible = !compact || compactCard;
			Grid.SetColumnSpan (ListPane, compact ? 2 : 1);
			Grid.SetColumn (DetailPane, compact ? 0 : 1);
			Grid.SetColumnSpan (DetailPane, compact ? 2 : 1);
			Back.IsVisible = compact;
		}

		ContactEditorWindow OpenEditor (ContactSource selected, CachedContact? person = null, bool delete = false)
		{
			return selected.Account != null ? new ContactEditorWindow (selected.Account, person, delete) :
				new ContactEditorWindow (book!, person, delete);
		}

		async void OnEdit (object? sender, RoutedEventArgs e)
		{
			var person = (sender as Control)?.DataContext as CachedContact;

			if (source is not { } selected || person?.AccountId != selected.Id || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			var editor = OpenEditor (selected, person);

			if (await editor.ShowDialog<bool> (owner) && source?.Id == selected.Id)
				LoadFolder ();
		}

		async void OnNewContact (object? sender, RoutedEventArgs e)
		{
			if (source is not { } selected || !Search.IsEnabled || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			var editor = OpenEditor (selected);
			if (!await editor.ShowDialog<bool> (owner) || selected.Id != source?.Id)
				return;

			ShowCreatedContact (editor.SavedContactId);
		}

		void ShowCreatedContact (string? id)
		{
			// A new contact is not automatically a favorite or a match for the current search.
			if (FavoritesOnly && Folders.SelectedItem is TreeViewItem { Parent: TreeViewItem root }) {
				rebuilding = true;

				try {
					Folders.SelectedItem = root.Items[0];
				} finally {
					rebuilding = false;
				}
			}

			Search.Text = "";
			LoadFolder (id);
		}

		async void OnImport (object? sender, RoutedEventArgs e)
		{
			if (!IsEnabled || !ToolbarImport.IsEnabled || source is not { } selected || book is not { } store ||
				TopLevel.GetTopLevel (this) is not Window owner)
				return;

			var destination = selected.Account?.Login ?? "Local Contacts";
			var request = version;
			string? lastId = null;
			int saved = 0;
			bool attempted = false;
			using var stop = new CancellationTokenSource ();
			EventHandler closed = (_, _) => stop.Cancel ();

			IsEnabled = false;
			owner.Closed += closed;

			try {
				var files = await owner.StorageProvider.OpenFilePickerAsync (new FilePickerOpenOptions {
					Title = $"Import contacts into {destination}",
					FileTypeFilter = [
						new FilePickerFileType ("Contact files") { Patterns = ["*.vcf", "*.csv"], MimeTypes = ["text/vcard", "text/x-vcard", "text/csv"] }
					]
				});
				using var file = files.FirstOrDefault ();

				if (file == null || request != version || !IsEffectivelyVisible)
					return;

				using var stream = await file.OpenReadAsync ();
				IReadOnlyList<ContactChange> cards;

				if (file.Name.EndsWith (".csv", StringComparison.OrdinalIgnoreCase)) {
					var csv = await Task.Run (() => OutlookCsvImport.Open (stream, stop.Token), stop.Token);

					if (stop.IsCancellationRequested || request != version || !IsEffectivelyVisible)
						return;

					var dialog = new CsvMappingWindow (csv);

					if (await dialog.ShowDialog<bool?> (owner) != true)
						return;

					var mapping = dialog.Mapping;
					cards = await Task.Run (() => csv.ReadContacts (mapping, stop.Token), stop.Token);
				} else {
					cards = await Task.Run (() => ContactCardImport.Read (stream, stop.Token), stop.Token);
				}

				var count = cards.Count == 1 ? "1 new contact" : $"{cards.Count} new contacts";

				if (request != version || !IsEffectivelyVisible || await MessageBox.ShowAsync (owner,
					$"Import {count} into {destination}?\r\n\r\nExisting contacts will not be merged or replaced.",
					"Import contacts", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;

				var token = selected.Account == null ? null : await AddressSuggestions.GetContactTokenAsync (selected.Account, stop.Token);

				foreach (var card in cards) {
					stop.Token.ThrowIfCancellationRequested ();

					if (request != version || !IsEffectivelyVisible)
						throw new InvalidOperationException ("The contact folder changed. Import stopped.");

					CheckedStatus.Text = $"Importing contact {saved + 1} of {cards.Count}...";
					attempted = true;

					if (selected.Account == null) {
						lastId = await Task.Run (() => store.SaveLocalContact (card, null));
					} else {
						var given = card.GivenName.Length == 0 && card.FamilyName.Length == 0 ? card.DisplayName : card.GivenName;
						var created = await AddressSuggestions.CreateContactAsync (selected.Account, token!, given, card.FamilyName,
							card.Addresses.Select (a => a.Address).ToArray (), card, CancellationToken.None);

						lastId = created.Id;
					}

					saved++;
				}
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// The owner closed. Do not start another contact.
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex) || ex is InvalidDataException or OperationCanceledException) {
				if (owner.IsVisible) {
					var result = $"{saved} contacts confirmed.";

					if (selected.Account != null && attempted)
						result += " Sync this address book before retrying to avoid duplicates.";

					await MessageBox.ShowAsync (owner, result + "\n\n" + ex.Message, "Cannot complete import", MessageBoxButton.OK, MessageBoxImage.Error);
				}
			} finally {
				owner.Closed -= closed;
				CheckedStatus.Text = "";
				IsEnabled = true;

				if (lastId != null && request == version && owner.IsVisible)
					ShowCreatedContact (lastId);
			}
		}

		async void OnDelete (object? sender, RoutedEventArgs e)
		{
			if (source is not { } selected || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			if (sender == ToolbarDelete && Contacts.Selection.Count > 1) {
				await DeleteCheckedAsync (owner, selected, Contacts.Selection.SelectedItems.OfType<CachedContact> ().ToArray ());
				return;
			}

			if ((sender as Control)?.DataContext is not CachedContact person || person.AccountId != selected.Id)
				return;

			var editor = OpenEditor (selected, person, delete: true);

			if (await editor.ShowDialog<bool> (owner) && source?.Id == selected.Id)
				LoadFolder ();
		}

		async Task DeleteCheckedAsync (Window owner, ContactSource selected, CachedContact[] targets)
		{
			if (!IsEnabled || targets.Length < 2)
				return;

			var snapshots = new List<ContactEditSnapshot> (targets.Length);
			int request = version, deleted = 0;
			bool attempted = false;
			using var stop = new CancellationTokenSource ();
			EventHandler closed = (_, _) => stop.Cancel ();

			IsEnabled = false;
			owner.Closed += closed;

			try {
				CheckedStatus.Text = $"Preparing to delete {targets.Length} contacts…";
				string? token = null;

				if (selected.Account != null) {
					token = await AddressSuggestions.GetContactTokenAsync (selected.Account, stop.Token);

					foreach (var target in targets) {
						if (version != request || !IsEffectivelyVisible)
							return;

						snapshots.Add (await AddressSuggestions.OpenContactAsync (selected.Account, token, target, stop.Token));
					}
				}

				var names = string.Join (Environment.NewLine, targets.Take (8).Select (p => p.Name));

				if (targets.Length > 8)
					names += $"{Environment.NewLine}… and {targets.Length - 8} more";

				string destination = selected.Account == null ? "this device" : selected.Account.Login + " and all devices that sync it";

				if (version != request || !IsEffectivelyVisible || await MessageBox.ShowAsync (owner,
					$"Delete {targets.Length} checked contacts from {destination}?\n\n{names}",
					"Delete contacts", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;

				if (selected.Account == null) {
					if (version != request || !IsEffectivelyVisible || stop.IsCancellationRequested)
						return;

					attempted = true;
					await Task.Run (() => book!.DeleteLocalContacts (targets));
					return;
				}

				foreach (var snapshot in snapshots) {
					stop.Token.ThrowIfCancellationRequested ();

					if (version != request || !IsEffectivelyVisible)
						throw new InvalidOperationException ("The contact folder changed. Deletion stopped.");

					attempted = true;
					CheckedStatus.Text = $"Deleting contact {deleted + 1} of {targets.Length}…";
					await AddressSuggestions.DeleteContactAsync (selected.Account, token!, snapshot, CancellationToken.None);
					deleted++;
				}
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				if (owner.IsVisible) {
					string result = attempted && selected.Account != null ? $"{deleted} of {targets.Length} deletions confirmed. Refresh contacts before trying again." : "No contacts were deleted.";

					await MessageBox.ShowAsync (owner, result + "\n\n" + ex.Message + (selected.Account == null ? "" : " If contact permissions are missing, reconnect this account in Mail."),
						"Cannot complete bulk delete", MessageBoxButton.OK, MessageBoxImage.Error);
				}
			} finally {
				owner.Closed -= closed;
				CheckedStatus.Text = "";
				IsEnabled = true;

				if (attempted && version == request && owner.IsVisible)
					LoadFolder ();
				else
					UpdateContactActions ();
			}
		}

		void OnSettings (object? sender, RoutedEventArgs e)
		{
			SettingsRequested?.Invoke ();
		}
	}
}
