// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DoodleMail.Storage;
using SortField = DoodleMail.Desktop.ContactSortField;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Browses and manages this device's address book and the selected mailbox's provider contacts.
	/// </summary>
	/// <remarks>
	/// The view can show cached contacts while a provider refresh is in progress. A folder
	/// selection determines the address book for contact actions, including the account supplied
	/// to the host for composition and sharing.
	/// </remarks>
	public partial class PeopleView : UserControl
	{
		/// <summary>
		/// Identifies an address book in the People folder tree.
		/// </summary>
		/// <remarks>
		/// The root and its child folders share the same source so an asynchronous load can tell whether the
		/// tree already has group rows.
		/// </remarks>
		/// <param name="Account">The mailbox that owns the contacts, or <see langword="null"/> for Local Contacts.</param>
		sealed record ContactSource (MailAccount? Account)
		{
			/// <summary>
			/// Gets the contact owner, or the empty identifier for the device's address book.
			/// </summary>
			/// <value>The mailbox ID, or <see cref="Guid.Empty"/> for Local Contacts.</value>
			internal Guid Id {
				get { return Account?.Id ?? Guid.Empty; }
			}

			/// <summary>
			/// Gets or sets whether the current tree has received a group snapshot, including an empty one.
			/// </summary>
			/// <remarks>
			/// An initial background read must not replace folders already populated by a newer selection.
			/// </remarks>
			/// <value><see langword="true"/> once the source's group folders have been populated or confirmed empty.</value>
			internal bool GroupsLoaded { get; set; }
		}

		ContactSort sort = new ContactSort (SortField.FirstName, false);
		List<CachedContact> people = [];
		CancellationTokenSource? loading;
		ContactSource? source;
		AccountBook? book;
		bool showCategoryColumn;
		bool compactCard;
		bool rebuilding;
		int version;

		/// <summary>
		/// Initializes the People view.
		/// </summary>
		/// <remarks>
		/// The view restores the saved sort order, category column preference and folder pane width.
		/// Contacts are loaded when the workspace supplies the account book to <see cref="ShowAccounts"/>.
		/// </remarks>
		public PeopleView ()
		{
			InitializeComponent ();

			EnableContactDragging ();
			Folders.AddHandler (PointerPressedEvent, OnFolderPress, RoutingStrategies.Tunnel);
			Card.EditContact.Click += OnEdit;
			Card.AddressRequested += ComposeContactAddress;
			Card.Notice += ShowNotice;

			if (Preferences.User.Get<ContactSort> ("contactSort") is { } saved && Enum.IsDefined (saved.Field))
				sort = saved;

			showCategoryColumn = Preferences.User.Get<bool> ("contactCategoryColumn");

			var folders = FolderLayout.ColumnDefinitions[0];

			if (Preferences.User.Get<int?> ("contactFolderWidth") is int width && width >= folders.MinWidth)
				folders.Width = new GridLength (width);

			UpdateSortLabel ();
			UpdateContactActions ();
		}

		/// <summary>
		/// Limits the folder pane width when the workspace changes size.
		/// </summary>
		/// <remarks>
		/// The limit reserves space for the splitter and the minimum width of the contact area.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnFolderLayoutChanged (object? sender, SizeChangedEventArgs e)
		{
			var columns = FolderLayout.ColumnDefinitions;

			columns[0].MaxWidth = Math.Max (columns[0].MinWidth, e.NewSize.Width - columns[1].Width.Value - columns[2].MinWidth);
		}

		/// <summary>
		/// Saves the folder width after a keyboard resize.
		/// </summary>
		/// <remarks>
		/// Only horizontal arrow keys finish a keyboard adjustment of this splitter.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnFolderResizeKeyUp (object? sender, KeyEventArgs e)
		{
			if (e.Key is Key.Left or Key.Right)
				OnFolderResized (sender, e);
		}

		/// <summary>
		/// Stores the chosen folder pane width for the next session.
		/// </summary>
		/// <remarks>
		/// A preferences write failure is logged without undoing the current layout.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnFolderResized (object? sender, RoutedEventArgs e)
		{
			try {
				Preferences.User.Set ("contactFolderWidth", (int) Math.Round (FolderLayout.ColumnDefinitions[0].Width.Value));
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Cannot save contact folder width: {0}", ex.Message);
			}
		}

		bool FavoritesOnly {
			get { return Folders.SelectedItem is TreeViewItem folder && folder.Classes.Contains ("favorites"); }
		}

		/// <summary>
		/// Requests one message addressed to the recipients, using their owning account or the usual From account for local contacts.
		/// </summary>
		/// <remarks>
		/// The list name is null for individually selected contacts, even when several are selected.
		/// </remarks>
		internal event Action<MailAccount?, IReadOnlyList<ContactAddress>, string?>? ComposeRequested;

		/// <summary>
		/// Requests a message with the contacts attached in one vCard file. Local contacts have no owning mailbox.
		/// </summary>
		internal event Action<MailAccount?, IReadOnlyList<CachedContact>>? ShareRequested;

		/// <summary>
		/// Gets the selected cards in display order. An empty ID denotes a display-only list recipient.
		/// </summary>
		/// <value>A snapshot of the selected rows, or an empty array if nothing is selected.</value>
		internal CachedContact[] SelectedContacts {
			get {
				return Contacts.Selection.SelectedIndexes.Order ()
					.Select (index => (CachedContact) Contacts.Items[index]!).ToArray ();
			}
		}

		/// <summary>
		/// Gets the account owning the current selection, or null for Local Contacts.
		/// </summary>
		/// <value>The selected source's mailbox, or <see langword="null"/> for a local or unselected source.</value>
		internal MailAccount? SelectedAccount {
			get { return source?.Account; }
		}

		/// <summary>
		/// Requests the People view settings page.
		/// </summary>
		internal event Action? SettingsRequested;

		/// <summary>
		/// Rebuilds the cached group folders for every address book and loads contacts for the selected
		/// folder.
		/// </summary>
		/// <remarks>
		/// The current address book takes precedence over the preferred account. The selected folder loads
		/// first; cached groups for other books are populated without switching the contact grid.
		/// </remarks>
		/// <param name="accounts">The account book used to read mailbox profiles and cached contacts.</param>
		/// <param name="preferred">The initial address book ID, or <see langword="null"/> to default to Local Contacts.</param>
		internal async void ShowAccounts (AccountBook accounts, Guid? preferred)
		{
			TreeViewItem? first = null, chosen = null;
			var selected = source?.Id ?? preferred;
			bool favorites = FavoritesOnly;
			bool showingLists = ShowingLists;
			var groupKey = showingLists ? SelectedList?.Key : CurrentGroup?.Key;

			book = accounts;
			rebuilding = true;

			try {
				Folders.Items.Clear ();

				var sources = book.List ().Where (account => account.Provider is MailHost.Gmail or MailHost.Microsoft365)
					.Select (account => new ContactSource (account)).Prepend (new ContactSource (null));

				foreach (var item in sources) {
					var profile = item.Account;
					var name = profile == null ? "Local Contacts" : string.IsNullOrEmpty (profile.Description) ? profile.Login : profile.Description;
					var root = FolderNode (name, "accountGlyph", item);
					var folder = FolderNode ("Your contacts", "folderGlyph", item);
					var starred = FolderNode ("Favorites", "starGlyph", item);
					var lists = FolderNode ("Your contact lists", "listsGlyph", item);
					var categories = FolderNode ("Categories", "categoryGlyph", null);

					root.IsExpanded = categories.IsExpanded = true;
					categories.IsVisible = categories.Focusable = false;
					starred.Classes.Add ("favorites");
					lists.Classes.Add ("lists");
					ToolTip.SetTip (root, profile?.Login ?? "Stored only on this device");
					root.Items.Add (folder);
					root.Items.Add (starred);
					root.Items.Add (lists);
					root.Items.Add (categories);
					Folders.Items.Add (root);
					first ??= folder;

					if (item.Id == selected)
						chosen = showingLists ? lists : favorites ? starred : folder;
				}

				Folders.SelectedItem = chosen ?? first;
			} catch (Exception ex) when (MainWindow.IsConnectionError (ex)) {
				ClearFolder ();
				ShowNotice ("Cannot read contact accounts: " + ex.Message);
				return;
			} finally {
				rebuilding = false;
			}

			LoadFolder (groupKey: chosen != null ? groupKey : null);

			foreach (var root in Folders.Items.Cast<TreeViewItem> ().ToArray ()) {
				if (root.Tag is not ContactSource owner || owner.GroupsLoaded || owner == source)
					continue;

				try {
					var snapshot = await Task.Run (() => accounts.ListContactGroups (owner.Id));

					if (!Folders.Items.Contains (root))
						return;

					if (!owner.GroupsLoaded && owner != source)
						PopulateGroupFolders (root, owner, snapshot, null);
				} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
					Trace.TraceWarning ("Cannot read cached contact folders ({0}).", ex.GetType ().Name);
				}
			}
		}

		void ClearFolder ()
		{
			ToolbarCategories.Flyout?.Hide ();
			version++;
			loading?.Cancel ();
			source = null;
			people = [];
			groups = [];
			rowCategories.Clear ();
			ListOverview.ItemsSource = null;
			Card.Memberships.IsVisible = false;
			Contacts.ItemsSource = null;
			compactCard = false;
			UpdateLayoutMode ();
			ToolbarImport.IsEnabled = Search.IsEnabled = false;
			UpdateContactActions ();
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

		/// <summary>
		/// Starts loading the selected folder in response to a view command.
		/// </summary>
		/// <remarks>
		/// Commands that depend on a successful load should await <see cref="LoadFolderAsync"/> instead.
		/// </remarks>
		/// <param name="selectId">The saved contact ID to select, or <see langword="null"/> to use the current selection when possible.</param>
		/// <param name="refresh">True to request a provider refresh even when the address book is cached.</param>
		/// <param name="groupKey">The group key to restore, or <see langword="null"/> to follow the current folder.</param>
		/// <param name="requestCategoryAccess">True to allow an Outlook category consent prompt.</param>
		async void LoadFolder (string? selectId = null, bool refresh = false, string? groupKey = null, bool requestCategoryAccess = false)
		{
			await LoadFolderAsync (selectId, refresh, groupKey, requestCategoryAccess);
		}

		/// <summary>
		/// Loads cached contacts and groups for the selected address book and refreshes them when needed.
		/// </summary>
		/// <remarks>
		/// The cache is shown first. A new selection cancels the previous refresh and prevents its results
		/// from replacing the current grid. A provider folder without a grant also triggers synchronization.
		/// </remarks>
		/// <param name="selectId">The saved contact ID to select, or <see langword="null"/> to use the current selection when possible.</param>
		/// <param name="refresh">True to request a provider refresh even when the address book is cached.</param>
		/// <param name="groupKey">The group key to restore, or <see langword="null"/> to follow the current folder.</param>
		/// <param name="requestCategoryAccess">True to allow an Outlook category consent prompt.</param>
		/// <returns>True if this request finished for the current folder; false if unavailable, superseded, canceled or unsuccessful.</returns>
		async Task<bool> LoadFolderAsync (string? selectId = null, bool refresh = false, string? groupKey = null, bool requestCategoryAccess = false)
		{
			var tag = (Folders.SelectedItem as TreeViewItem)?.Tag;
			var selected = tag is GroupFolder folder ? folder.Source : tag as ContactSource;
			bool keepCard = compactCard && selectId != null && CurrentGroup is { IsCategory: false };

			groupKey ??= CurrentGroup?.Key ?? (ShowingLists && selected?.Id == source?.Id ? SelectedList?.Key : null);

			HashSet<(string Id, string? Address)> previous = selectId != null ? [(selectId, null)] :
				selected?.Id == source?.Id && groupKey == activeGroupKey ? SelectedContactIds () : [];

			if (selected?.Id != source?.Id || groupKey != activeGroupKey || ShowingLists != ListOverview.IsVisible)
				Search.Text = string.Empty;

			ClearFolder ();
			source = selected;
			ShowFolderHeader ();

			if (book is not { } store || selected == null) {
				ShowNotice ("Select a contact folder.");
				return false;
			}

			int request = version;
			using var stop = new CancellationTokenSource ();

			loading = stop;

			ShowNotice ("Loading contacts...");

			try {
				var snapshot = await Task.Run (() => ReadFolder (store, selected));

				if (request != version) {
					// Navigation supersedes the contact grid, not the initial folders for this book.
					if (!selected.GroupsLoaded && selected != source &&
						Folders.Items.OfType<TreeViewItem> ().FirstOrDefault (root => ReferenceEquals (root.Tag, selected)) is { } root)
						PopulateGroupFolders (root, selected, snapshot.Groups, null);
					return false;
				}

				people = snapshot.Contacts.ToList ();
				ShowGroups (selected, snapshot.Groups, groupKey);
				Search.IsEnabled = snapshot.HasGrant || people.Count != 0;
				ToolbarImport.IsEnabled = snapshot.HasGrant;
				Filter (previous);

				if (selectId != null && Contacts.SelectedItem is CachedContact person) {
					Contacts.ScrollIntoView (person);
					compactCard = keepCard;
					UpdateLayoutMode ();
				}

				if (selected.Account != null && (refresh || !snapshot.HasGrant)) {
					ShowNotice ("Syncing contacts...");

					var warning = await AddressSuggestions.RefreshAsync (selected.Account, stop.Token, requestCategoryAccess);

					stop.Token.ThrowIfCancellationRequested ();

					snapshot = await Task.Run (() => ReadFolder (store, selected));

					if (request != version)
						return false;

					people = snapshot.Contacts.ToList ();
					ShowGroups (selected, snapshot.Groups, ShowingLists ? SelectedList?.Key : groupKey);
					ToolbarImport.IsEnabled = Search.IsEnabled = true;
					Filter ();

					if (warning != null)
						ShowNotice (warning);
				}

				return true;
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// A different folder now owns the view.
				return false;
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				if (request == version)
					ShowNotice ("Cannot load contacts: " + ex.Message + (selected.Account == null ? string.Empty : " If contact permissions are missing, reconnect this account in Mail."));
				return false;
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

		/// <summary>
		/// Identifies a contact row across filtering and reloads.
		/// </summary>
		/// <remarks>
		/// Saved cards follow their IDs even after an address edit. Display-only list members have no ID and
		/// use the mailbox instead.
		/// </remarks>
		/// <param name="person">The row whose selection should be preserved.</param>
		/// <returns>The card ID and, for a display-only row, its primary address.</returns>
		static (string Id, string? Address) SelectionKey (CachedContact person)
		{
			return (person.Id, person.Id.Length == 0 ? person.PrimaryAddress : null);
		}

		/// <summary>
		/// Captures the selection before the contacts grid is rebuilt.
		/// </summary>
		/// <remarks>
		/// Keys refer to cards or standalone mailboxes, not positions in the sorted grid.
		/// </remarks>
		/// <returns>The distinct selection keys in the current address book.</returns>
		HashSet<(string Id, string? Address)> SelectedContactIds ()
		{
			return Contacts.Selection.SelectedItems.OfType<CachedContact> ().Select (SelectionKey).ToHashSet ();
		}

		/// <summary>
		/// Applies the current search and sort order to the selected folder.
		/// </summary>
		/// <remarks>
		/// Contact selections are restored only for rows still visible. The list overview uses its own name
		/// and description filter.
		/// </remarks>
		/// <param name="selected">The row keys to restore, or <see langword="null"/> to preserve the current selection.</param>
		void Filter (HashSet<(string Id, string? Address)>? selected = null)
		{
			var query = Search.Text?.Trim () ?? string.Empty;

			if (ShowingLists) {
				FilterLists (query);
				return;
			}

			bool favorites = FavoritesOnly;
			var group = CurrentGroup;
			var cards = group == null ? people : ContactListRecipient.MemberCards (group, people);
			var filtered = cards.Where (contact => (!favorites || contact.IsFavorite) &&
				(query.Length == 0 || contact.Name.Contains (query, StringComparison.CurrentCultureIgnoreCase) ||
				contact.Addresses.Any (address => address.Contains (query, StringComparison.OrdinalIgnoreCase))));
			var comparer = StringComparer.CurrentCultureIgnoreCase;
			var byField = sort.Field == SortField.RecentlyAdded
				? (sort.Descending ? filtered.OrderByDescending (contact => contact.AddedAt) : filtered.OrderBy (contact => contact.AddedAt))
				: (sort.Descending ? filtered.OrderByDescending (SortKey, comparer) : filtered.OrderBy (SortKey, comparer));
			var matches = new ObservableCollection<CachedContact> (byField.ThenBy (contact => contact.Name, comparer)
				.ThenBy (contact => contact.Id, StringComparer.Ordinal));
			bool wasInCard = compactCard;

			selected ??= SelectedContactIds ();
			Contacts.ItemsSource = matches;
			Contacts.Selection.BeginBatchUpdate ();

			try {
				Contacts.Selection.Clear ();

				for (int i = 0; i < matches.Count && selected.Count > 0; i++) {
					if (selected.Contains (SelectionKey (matches[i])))
						Contacts.Selection.Select (i);
				}
			} finally {
				Contacts.Selection.EndBatchUpdate ();
			}

			compactCard = wasInCard && Contacts.Selection.Count == 1;
			UpdateLayoutMode ();

			ShowNotice (matches.Count > 0 ? string.Empty : query.Length > 0 ? "No matching contacts." :
				group is { IsCategory: false } ? "No members in this list." :
				group != null ? "No contacts in this category." :
				favorites ? "No favorite contacts." : "No contacts in this address book.");
			UpdateContactActions ();
		}

		/// <summary>
		/// Finds the editable standalone recipient represented by a contact row.
		/// </summary>
		/// <remarks>
		/// Only an unlinked one-off mailbox in the current writable list can be converted to a saved card.
		/// </remarks>
		/// <param name="person">The selected row, or <see langword="null"/> if no single row is selected.</param>
		/// <returns>The matching membership, or <see langword="null"/> when the row cannot be linked.</returns>
		ContactGroupMember? StandaloneMember (CachedContact? person)
		{
			if (person is not { Id.Length: 0 } || CurrentGroup is not { IsCategory: false, IsReadOnly: false } list || person.AccountId != list.AccountId)
				return null;

			return list.Members.FirstOrDefault (member => member.Type == "oneOff" && member.ContactId.Length == 0 && member.Address == person.PrimaryAddress);
		}

		void UpdateContactActions ()
		{
			var selection = Contacts.Selection;
			var target = selection.Count == 1 ? Contacts.SelectedItem as CachedContact : null;
			bool add = StandaloneMember (target) != null;
			bool saved = selection.SelectedItems.All (contact => contact is CachedContact { Id.Length: > 0 });
			bool ready = Search.IsEnabled && loading == null;
			bool listSelected = ShowingLists && SelectedList != null && ready;
			bool canEditList = listSelected && SelectedList is { IsReadOnly: false };
			bool multiple = selection.Count > 1;
			bool allFavorites = selection.Count > 0 && selection.SelectedItems.All (contact => contact is CachedContact { IsFavorite: true });

			SelectAllContacts.IsEnabled = Contacts.ItemCount > 0;
			SelectAllContacts.IsChecked = Contacts.ItemCount > 0 && selection.Count == Contacts.ItemCount;
			ContactActions.DataContext = target;
			ToolbarNew.IsEnabled = Search.IsEnabled;
			Card.EditContact.IsVisible = add || target is { Id.Length: > 0 };
			Card.EditContact.IsEnabled = !add || ready;
			Card.EditContact.Content = add ? "Add to contacts" : "Edit";
			Card.EditContact.Tag = App.Current.Resource (add ? "Person" : "Compose");
			AutomationProperties.SetName (Card.EditContact, add ? "Add to contacts" : "Edit contact");
			ToolbarEdit.IsEnabled = ShowingLists ? canEditList : target != null && saved;
			ToolbarShare.IsEnabled = ToolbarFavorite.IsEnabled = saved && selection.Count > 0;
			ToolbarEmail.IsEnabled = listSelected || (multiple
				? selection.SelectedItems.All (contact => contact is CachedContact { HasEmailAddress: true })
				: target?.HasEmailAddress == true);
			PeopleSync.IsEnabled = source != null && loading == null;
			ListActions.IsEnabled = ListOverview.IsEnabled = ready;
			NewContactList.IsEnabled = ready && saved;
			ToolbarCategories.IsEnabled = !ShowingLists && ready && saved;
			ToolbarDelete.IsEnabled = ShowingLists ? canEditList : saved && selection.Count > 0;
			ToolbarFavorite.Content = allFavorites ? "Remove from Favorites" : "Add to Favorites";
			ToolbarFavorite.Tag = App.Current.Resource (allFavorites ? "FilledStar" : "Star");
		}

		async void OnFavorite (object? sender, RoutedEventArgs e)
		{
			if (book == null || source == null)
				return;

			CachedContact[] targets = sender == ToolbarFavorite ? Contacts.Selection.SelectedItems.OfType<CachedContact> ().ToArray () :
				sender is Control { DataContext: CachedContact person } ? [person] : [];

			if (targets.Length == 0 || targets.Any (contact => contact.Id.Length == 0 || contact.AccountId != source.Id))
				return;

			try {
				bool favorite = targets.Any (contact => !contact.IsFavorite);
				book.SetContactFavorites (source.Id, targets.Select (contact => contact.Id).ToArray (), favorite);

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
			if (sender == ToolbarEmail && ShowingLists) {
				OnEmailList (sender, e);
				return;
			}

			if (sender == ToolbarEmail && Contacts.Selection.Count > 1 && source != null) {
				var recipients = Contacts.Selection.SelectedIndexes.Order ().Select (index => (CachedContact) Contacts.Items[index]!)
					.Where (contact => contact.AccountId == source.Id && contact.HasEmailAddress)
					.Select (contact => new ContactAddress (contact.Name, contact.Addresses[0])).ToArray ();

				if (recipients.Length == Contacts.Selection.Count)
					ComposeRequested?.Invoke (source.Account, recipients, null);
				return;
			}

			if (sender is Control { DataContext: CachedContact person } && source?.Id == person.AccountId &&
				person.Addresses.FirstOrDefault () is { } address)
				ComposeRequested?.Invoke (source.Account, [new ContactAddress (person.Name, address)], null);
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
				ComposeContactAddress (person, address);
			}
		}

		void ComposeContactAddress (CachedContact person, string address)
		{
			if (source?.Id == person.AccountId)
				ComposeRequested?.Invoke (source.Account, [new ContactAddress (person.Name, address)], null);
		}

		void OnActionTapped (object? sender, TappedEventArgs e)
		{
			e.Handled = true;
		}

		void OnContactMenu (object? sender, RoutedEventArgs e)
		{
			if (sender is Button { DataContext: CachedContact person } button)
				OpenContactMenu (button, person, PlacementMode.BottomEdgeAlignedLeft, button.Parent as Grid);
		}

		void OnContactContextRequested (object? sender, ContextRequestedEventArgs e)
		{
			if (ContactRow (e.Source) is not { Content: CachedContact person } row)
				return;

			e.Handled = true;
			OpenContactMenu (row, person, e.TryGetPosition (row, out _) ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft);
		}

		void OpenContactMenu (Control anchor, CachedContact person, PlacementMode placement, Grid? slot = null)
		{
			int index = Contacts.Items.IndexOf (person);

			if (source?.Id != person.AccountId || index < 0)
				return;

			if (!Contacts.Selection.IsSelected (index))
				Contacts.SelectedIndex = index;

			var menu = new ContextMenu { Placement = placement, Classes = { "contactActions" } };
			var selected = SelectedContacts;
			int request = version;
			Func<bool> current = () => version == request && selected.SequenceEqual (SelectedContacts);

			if (selected.Any (contact => contact.Id.Length == 0)) {
				AddContactCommand (menu, ToolbarEmail, current);
			} else {
				AddContactCommand (menu, ToolbarEdit, current);
				AddContactCommand (menu, ToolbarFavorite, current);
				menu.Items.Add (GroupMenu (false, selected, current));
				menu.Items.Add (GroupMenu (true, selected, current));
				menu.Items.Add (new Separator ());
				menu.Items.Add (CopyMenu (selected, current));
				AddContactCommand (menu, ToolbarShare, current);
				menu.Items.Add (new Separator ());
				AddContactCommand (menu, ToolbarEmail, current);
				menu.Items.Add (new Separator ());
				AddContactCommand (menu, ToolbarDelete, current);
			}

			anchor.ContextMenu = menu;
			slot?.Classes.Add ("menu");

			menu.Closed += (_, _) => {
				slot?.Classes.Remove ("menu");

				if (anchor.ContextMenu == menu)
					anchor.ContextMenu = null;
			};

			menu.Open (anchor);
		}

		static void AddContactCommand (ContextMenu menu, Button button, Func<bool> current)
		{
			var icon = new PathIcon { Width = 16, Height = 16, Data = button.Tag as Geometry };
			var item = new MenuItem { Header = button.Content, Icon = icon, IsEnabled = button.IsEnabled };

			item.Click += (_, _) => {
				if (button.IsEffectivelyEnabled && current ())
					button.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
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
			bool descending = ShowingLists ? listsDescending : sort.Descending;
			var label = ShowingLists ? "Name" : FieldLabel (sort.Field);
			var description = $"Sort {(ShowingLists ? "contact lists" : "contacts")} by {label}, {(descending ? "descending" : "ascending")}";

			SortLabel.Text = label;
			DateGlyph.IsVisible = !ShowingLists && sort.Field == SortField.RecentlyAdded;
			AlphabeticGlyph.IsVisible = !DateGlyph.IsVisible && !descending;
			ReverseAlphabeticGlyph.IsVisible = !DateGlyph.IsVisible && descending;
			SortGlyph.RenderTransform = DateGlyph.IsVisible && descending ? new ScaleTransform (1, -1) : null;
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
			if (ShowingLists) {
				listsDescending = !listsDescending;
				UpdateSortLabel ();
				if (Search.IsEnabled)
					Filter ();
				return;
			}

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

		void OnSelectAllContacts (object? sender, RoutedEventArgs e)
		{
			if (SelectAllContacts.IsChecked == true)
				Contacts.SelectAll ();
			else
				Contacts.UnselectAll ();
		}

		void OnContactSelected (object? sender, SelectionChangedEventArgs e)
		{
			var person = Contacts.Selection.Count == 1 ? Contacts.SelectedItem as CachedContact : null;

			ToolbarCategories.Flyout?.Hide ();
			UpdateContactActions ();

			Card.ShowContact (person);
			ShowMemberships (person);
			Card.IsVisible = person != null;
			DetailHint.IsVisible = person == null;
			compactCard &= person != null;

			UpdateLayoutMode ();
		}

		void OnContactTapped (object? sender, TappedEventArgs e)
		{
			if (sender is ListBox { Selection.Count: 1 } && e.KeyModifiers == KeyModifiers.None) {
				compactCard = true;
				UpdateLayoutMode ();
			}
		}

		void OnContactKey (object? sender, KeyEventArgs e)
		{
			if (e.Key == Key.Enter && sender is ListBox { Selection.Count: 1 } && Panes.Bounds.Width < 600) {
				compactCard = true;
				UpdateLayoutMode ();
				Back.Focus ();
				e.Handled = true;
			}
		}

		void OnBack (object? sender, RoutedEventArgs e)
		{
			var rows = ShowingLists ? ListOverview : Contacts;

			compactCard = false;
			UpdateLayoutMode ();
			rows.ContainerFromIndex (rows.SelectedIndex)?.Focus ();
		}

		void OnPaneSizeChanged (object? sender, SizeChangedEventArgs e)
		{
			UpdateLayoutMode ();
		}

		/// <summary>
		/// Opens the column chooser from the header button.
		/// </summary>
		/// <remarks>
		/// The menu is anchored to the invoking button rather than the pointer.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnColumnsMenu (object? sender, RoutedEventArgs e)
		{
			if (sender is Button button)
				button.ContextMenu?.Open (button);
		}

		/// <summary>
		/// Opens the column chooser from the contacts header.
		/// </summary>
		/// <remarks>
		/// The list overview uses a different header and does not offer contact columns.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnHeaderContextRequested (object? sender, ContextRequestedEventArgs e)
		{
			if (ShowingLists)
				return;

			e.Handled = true;
			HeaderColumns.ContextMenu?.Open (HeaderColumns);
		}

		/// <summary>
		/// Synchronizes the Categories check mark with the user's column preference.
		/// </summary>
		/// <remarks>
		/// The menu reflects the saved choice even when the pane is too narrow to show the column.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="menu">The column menu or its submenu in More.</param>
		void OnPrepareColumnsMenu (object? sender, ItemsControl menu)
		{
			if (menu.Items[0] is MenuItem item)
				item.IsChecked = showCategoryColumn;
		}

		/// <summary>
		/// Toggles the Categories column preference and updates the current layout.
		/// </summary>
		/// <remarks>
		/// A failed preferences write is reported without reverting the visible choice.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnToggleCategoryColumn (object? sender, RoutedEventArgs e)
		{
			showCategoryColumn = !showCategoryColumn;
			UpdateCategoryColumn ();

			try {
				Preferences.User.Set ("contactCategoryColumn", showCategoryColumn);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				ShowNotice ($"Cannot save contact columns: {ex.Message}");
			}
		}

		/// <summary>
		/// Reconsiders the Categories column after the list pane changes size.
		/// </summary>
		/// <remarks>
		/// Resizing can hide the column temporarily without changing the user's preference.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnListPaneSizeChanged (object? sender, SizeChangedEventArgs e)
		{
			UpdateCategoryColumn ();
		}

		/// <summary>
		/// Applies the Categories column layout when the pane has enough space.
		/// </summary>
		/// <remarks>
		/// Only contact rows use this layout. A narrow pane reserves room for the name, address and quick
		/// actions.
		/// </remarks>
		void UpdateCategoryColumn ()
		{
			// Keep room for the avatar, name, quick actions and address before moving the chips out of line.
			ListPane.Classes.Set ("categoryColumn", showCategoryColumn && !ShowingLists && ListPane.Bounds.Width >= 560);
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
			return new ContactEditorWindow (book!, selected.Account, person, delete);
		}

		async void OnEdit (object? sender, RoutedEventArgs e)
		{
			if (sender == ToolbarEdit && ShowingLists) {
				OnEditGroup (sender, e);
				return;
			}

			var person = (sender as Control)?.DataContext as CachedContact;

			if (source is not { } selected || person?.AccountId != selected.Id || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			if (person.Id.Length == 0) {
				if (sender == Card.EditContact && CurrentGroup is { } list && StandaloneMember (person) is { } member)
					await AddListMemberAsync (owner, selected, list, member);
				return;
			}

			var editor = OpenEditor (selected, person);

			if (await editor.ShowDialog<bool> (owner) && source?.Id == selected.Id)
				LoadFolder ();
		}

		/// <summary>
		/// Creates a contact from a standalone list recipient.
		/// </summary>
		/// <remarks>
		/// If linking succeeds, the list reopens with the new card selected. If only the card was saved, the
		/// view shows it in the address book instead.
		/// </remarks>
		/// <param name="owner">The window that owns the contact editor.</param>
		/// <param name="selected">The address book containing the list.</param>
		/// <param name="list">The reviewed list snapshot.</param>
		/// <param name="member">The standalone recipient to replace.</param>
		/// <returns>A task that completes after the editor closes and any necessary reload is requested.</returns>
		async Task AddListMemberAsync (Window owner, ContactSource selected, ContactGroup list, ContactGroupMember member)
		{
			var request = version;
			var editor = new ContactEditorWindow (book!, selected.Account, null) { InitialListMember = (list, member) };

			if (!await editor.ShowDialog<bool> (owner) || request != version)
				return;

			if (!editor.LinkedToList) {
				ShowCreatedContact (editor.SavedContactId);
				return;
			}

			Search.Text = string.Empty;
			LoadFolder (editor.SavedContactId);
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
			if ((FavoritesOnly || ShowingLists || CurrentGroup != null) && source != null) {
				rebuilding = true;

				try {
					Folders.SelectedItem = AccountRoot (source).Items[0];
				} finally {
					rebuilding = false;
				}
			}

			Search.Text = string.Empty;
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
			bool uploadingPhoto = false, photosChanged = false;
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
				var photoNotice = selected.Account != null && cards.Any (card => card.Photo != null)
					? " Embedded photos will also be uploaded to this account." : string.Empty;

				if (photoNotice.Length > 0 && selected.Account?.Provider == MailHost.Microsoft365)
					photoNotice += " Microsoft only supports contact photos for work or school accounts.";

				if (request != version || !IsEffectivelyVisible || await MessageBox.ShowAsync (owner,
					$"Import {count} into {destination}?\r\n\r\nExisting contacts will not be merged or replaced.{photoNotice}",
					"Import contacts", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;

				var token = selected.Account == null ? null : await AddressSuggestions.GetContactTokenAsync (selected.Account, stop.Token);

				foreach (var card in cards) {
					stop.Token.ThrowIfCancellationRequested ();

					if (request != version || !IsEffectivelyVisible)
						throw new InvalidOperationException ("The contact folder changed. Import stopped.");

					CheckedStatus.Text = $"Importing contact {saved + 1} of {cards.Count}...";
					attempted = true;

					lastId = (await AddressSuggestions.SaveNewContactAsync (store, selected.Account, token, card)).Id;
					saved++;

					if (card.Photo != null) {
						if (selected.Account != null) {
							uploadingPhoto = true;
							await AddressSuggestions.UploadContactPhotoAsync (selected.Account, token!, lastId, card.Photo, CancellationToken.None);
							uploadingPhoto = false;
						}

						photosChanged = true;
					}
				}
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// The owner closed. Do not start another contact.
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex) || ex is InvalidDataException or OperationCanceledException) {
				if (owner.IsVisible) {
					var result = $"{saved} contacts confirmed.";

					if (uploadingPhoto)
						result += " The last contact was created, but its photo upload was not confirmed. Do not re-import that contact.";
					else if (selected.Account != null && attempted)
						result += " Sync this address book before retrying to avoid duplicates.";

					await MessageBox.ShowAsync (owner, result + "\n\n" + ex.Message, "Cannot complete import", MessageBoxButton.OK, MessageBoxImage.Error);
				}
			} finally {
				owner.Closed -= closed;
				CheckedStatus.Text = string.Empty;
				IsEnabled = true;

				if (photosChanged)
					App.Current.RestartPhotos ();

				if (lastId != null && request == version && owner.IsVisible)
					ShowCreatedContact (lastId);
			}
		}

		async void OnDelete (object? sender, RoutedEventArgs e)
		{
			if (sender == ToolbarDelete && ShowingLists) {
				OnDeleteGroup (sender, e);
				return;
			}

			if (source is not { } selected || TopLevel.GetTopLevel (this) is not Window owner || !ToolbarDelete.IsEnabled)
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
					App.Current.RestartPhotos ();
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

					await MessageBox.ShowAsync (owner, result + "\n\n" + ex.Message + (selected.Account == null ? string.Empty : " If contact permissions are missing, reconnect this account in Mail."),
						"Cannot complete bulk delete", MessageBoxButton.OK, MessageBoxImage.Error);
				}
			} finally {
				owner.Closed -= closed;
				CheckedStatus.Text = string.Empty;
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
