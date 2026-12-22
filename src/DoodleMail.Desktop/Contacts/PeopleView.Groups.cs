// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// A category and its action in the toolbar picker.
	/// </summary>
	/// <remarks>
	/// A mixed selection offers to add missing memberships. With no selection the same choice opens the
	/// category editor.
	/// </remarks>
	/// <param name="Group">The category snapshot to act on.</param>
	/// <param name="Label">The text and brushes for the category.</param>
	/// <param name="Assigned">True if every contact in a nonempty selection has this category.</param>
	/// <param name="Action">The action label for the current selection.</param>
	internal sealed record CategoryChoice (ContactGroup Group, CategoryChip Label, bool Assigned, string Action);

	/// <summary>
	/// A category label and its display colors.
	/// </summary>
	/// <remarks>
	/// The foreground of the label text comes from the row theme. The category color is reserved for the
	/// outline and tinted fill.
	/// </remarks>
	/// <param name="Name">The category name.</param>
	/// <param name="Color">The full-strength outline brush.</param>
	/// <param name="Background">The lighter fill brush.</param>
	internal sealed record CategoryChip (string Name, IBrush Color, IBrush Background);

	public partial class PeopleView
	{
		/// <summary>
		/// Associates a group row with its address book.
		/// </summary>
		/// <remarks>
		/// A sidebar action can target a different book from the one currently displayed in the grid.
		/// </remarks>
		/// <param name="Source">The address book that owns the group.</param>
		/// <param name="Group">The group snapshot represented by the row.</param>
		sealed record GroupFolder (ContactSource Source, ContactGroup Group);

		/// <summary>
		/// Describes one group edit and how to display its result.
		/// </summary>
		/// <remarks>
		/// A row is supplied only for a membership update that can be applied in place. Other edits require a
		/// folder reload.
		/// </remarks>
		/// <param name="Original">The reviewed snapshot, or <see langword="null"/> for creation.</param>
		/// <param name="Replacement">The proposed snapshot, or <see langword="null"/> for deletion.</param>
		/// <param name="MembershipRow">The tree row to update in place, or <see langword="null"/> to reload the folder.</param>
		sealed record GroupChange (ContactGroup? Original, ContactGroup? Replacement, TreeViewItem? MembershipRow);

		readonly Dictionary<string, ObservableCollection<CategoryChip>> rowCategories = [];
		CategoryChoice[] categoryChoices = [];
		List<ContactGroup> groups = [];
		string? activeGroupKey;
		bool listsDescending;

		/// <summary>
		/// Gets the list or category selected in the folder tree.
		/// </summary>
		/// <remarks>
		/// This is <see langword="null"/> for address book folders and the list overview, which has a separate
		/// list selection.
		/// </remarks>
		ContactGroup? CurrentGroup {
			get { return ((Folders.SelectedItem as TreeViewItem)?.Tag as GroupFolder)?.Group; }
		}

		/// <summary>
		/// Gets whether the contact list overview is selected.
		/// </summary>
		/// <remarks>
		/// Selecting an individual list in the tree shows contact rows instead of the overview.
		/// </remarks>
		bool ShowingLists {
			get { return Folders.SelectedItem is TreeViewItem row && row.Classes.Contains ("lists"); }
		}

		/// <summary>
		/// Gets the selected list in the overview, if any.
		/// </summary>
		/// <remarks>
		/// The overview selection is independent of the group selected in the sidebar.
		/// </remarks>
		ContactGroup? SelectedList {
			get { return ListOverview.SelectedItem as ContactGroup; }
		}

		/// <summary>
		/// Reads the cached contents of one address book.
		/// </summary>
		/// <remarks>
		/// Local Contacts needs no grant. For a mailbox, the grant indicates whether the view should request
		/// an initial synchronization.
		/// </remarks>
		/// <param name="store">The account book that owns the contact data.</param>
		/// <param name="selected">The address book to read.</param>
		/// <returns>The access state, saved cards and group snapshots.</returns>
		static (bool HasGrant, IReadOnlyList<CachedContact> Contacts, IReadOnlyList<ContactGroup> Groups) ReadFolder (AccountBook store, ContactSource selected)
		{
			var enabled = selected.Account == null || store.ReadContactGrant (selected.Id) != null;
			var contacts = selected.Account == null ? store.ListLocalContacts () : store.ListContacts (selected.Id);

			return (enabled, contacts, store.ListContactGroups (selected.Id));
		}

		/// <summary>
		/// Creates the icon for a list or category.
		/// </summary>
		/// <remarks>
		/// Lists use the people glyph. Category tags use the same outline and fill as the contact grid.
		/// </remarks>
		/// <param name="group">The list or category to display.</param>
		/// <returns>A new icon for the group.</returns>
		PathIcon GroupIcon (ContactGroup group)
		{
			if (!group.IsCategory)
				return new PathIcon { Width = 16, Height = 16, Data = (Geometry?) App.Current.Resource ("PeopleWorkspaceGlyph") };

			var label = CategoryLabel (group);

			return new PathIcon {
				Theme = (ControlTheme) Resources["ColoredCategoryTag"]!,
				Foreground = label.Color, Background = label.Background
			};
		}

		/// <summary>
		/// Finds the sidebar root for an address book.
		/// </summary>
		/// <remarks>
		/// The lookup uses the address book ID so it also works after the source objects have been rebuilt.
		/// </remarks>
		/// <param name="selected">The address book to locate.</param>
		/// <returns>The unique root row for the address book.</returns>
		TreeViewItem AccountRoot (ContactSource selected)
		{
			return Folders.Items.OfType<TreeViewItem> ().Single (row => row.Tag is ContactSource item && item.Id == selected.Id);
		}

		/// <summary>
		/// Replaces the child rows for one address book's lists and categories.
		/// </summary>
		/// <remarks>
		/// The Categories heading is hidden when empty. Restoring a list from the overview keeps the overview
		/// selected rather than opening the list's contact grid.
		/// </remarks>
		/// <param name="root">The address book root in the tree.</param>
		/// <param name="owner">The source shared by the new rows.</param>
		/// <param name="snapshot">The groups currently available in the address book.</param>
		/// <param name="key">The membership key to restore, or <see langword="null"/> for no group selection.</param>
		/// <returns>The row to select, or <see langword="null"/> if no group matched.</returns>
		TreeViewItem? PopulateGroupFolders (TreeViewItem root, ContactSource owner, IReadOnlyList<ContactGroup> snapshot, string? key)
		{
			var lists = (TreeViewItem) root.Items[2]!;
			var categories = (TreeViewItem) root.Items[3]!;
			bool overview = ShowingLists;
			TreeViewItem? chosen = null;

			lists.Items.Clear ();
			categories.Items.Clear ();

			foreach (var group in snapshot) {
				var parent = group.IsCategory ? categories : lists;
				var row = FolderNode (group.Name, group.IsCategory ? "categoryGlyph" : "listsGlyph", new GroupFolder (owner, group));

				ToolTip.SetTip (row, (group.IsCategory ? "Category: " : group.IsReadOnly ? "Read-only list: " : "List: ") + group.Name);
				parent.Items.Add (row);

				if (key == group.Key) {
					chosen = !group.IsCategory && overview ? lists : row;

					if (chosen == row)
						parent.IsExpanded = true;
				}
			}

			categories.IsVisible = categories.ItemCount > 0;
			owner.GroupsLoaded = true;

			return chosen;
		}

		/// <summary>
		/// Rebuilds the active address book's group rows and category labels.
		/// </summary>
		/// <remarks>
		/// Tree selection notifications are suppressed while the saved folder or a fallback is selected,
		/// avoiding a second load.
		/// </remarks>
		/// <param name="selected">The active address book.</param>
		/// <param name="snapshot">The groups to display.</param>
		/// <param name="key">The group key to restore, or <see langword="null"/> for the default folder.</param>
		void ShowGroups (ContactSource selected, IReadOnlyList<ContactGroup> snapshot, string? key)
		{
			var root = AccountRoot (selected);
			var fallback = root.Items[ShowingLists || CurrentGroup is { IsCategory: false } ? 2 : FavoritesOnly && key == null ? 1 : 0];

			groups = snapshot.ToList ();
			rowCategories.Clear ();

			foreach (var category in groups.Where (group => group.IsCategory)) {
				var chip = CategoryLabel (category);

				foreach (var member in category.Members)
					ContactCategories (member.ContactId).Add (chip);
			}

			rebuilding = true;

			try {
				Folders.SelectedItem = PopulateGroupFolders (root, selected, snapshot, key) ?? fallback;
			} finally {
				rebuilding = false;
			}

			activeGroupKey = ShowingLists ? key : CurrentGroup?.Key;
			ShowFolderHeader ();
		}

		/// <summary>
		/// Creates the brushes and text for a category.
		/// </summary>
		/// <remarks>
		/// Unknown or missing presets use gray. The fill uses the outline color at sixteen percent opacity.
		/// </remarks>
		/// <param name="group">The category to display.</param>
		/// <returns>The label shared by contact rows and category pickers.</returns>
		static CategoryChip CategoryLabel (ContactGroup group)
		{
			var brush = ContactGroupWindow.CategoryBrush (group.Color) as ISolidColorBrush ?? Brushes.Gray;

			return new CategoryChip (group.Name, brush, new SolidColorBrush (brush.Color, 0.16));
		}

		/// <summary>
		/// Gets the observable category labels for a contact.
		/// </summary>
		/// <remarks>
		/// Rows keep the same collection during membership edits so their labels update without replacing the
		/// grid.
		/// </remarks>
		/// <param name="id">The card ID within the current address book.</param>
		/// <returns>The existing label collection, or a new empty collection for this card.</returns>
		ObservableCollection<CategoryChip> ContactCategories (string id)
		{
			if (!rowCategories.TryGetValue (id, out var chips)) {
				chips = new ObservableCollection<CategoryChip> ();
				rowCategories.Add (id, chips);
			}

			return chips;
		}

		/// <summary>
		/// Binds the category labels when a contact row changes its data context.
		/// </summary>
		/// <remarks>
		/// Recycled rows representing standalone mailboxes must not retain the previous card's labels.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnRowCategoriesChanged (object? sender, EventArgs e)
		{
			if (sender is ItemsControl labels)
				labels.ItemsSource = labels.DataContext is CachedContact { Id.Length: > 0 } person ? ContactCategories (person.Id) : null;
		}

		/// <summary>
		/// Applies a saved membership change to the tree and affected contact rows.
		/// </summary>
		/// <remarks>
		/// Only changed category assignments modify the sorted label collections. Keeping the grid intact
		/// preserves its scroll position and selection.
		/// </remarks>
		/// <param name="row">The existing tree row to update.</param>
		/// <param name="folder">The row's previous group snapshot and owner.</param>
		/// <param name="saved">The saved group with its new membership.</param>
		void UpdateGroupMembership (TreeViewItem row, GroupFolder folder, ContactGroup saved)
		{
			groups[groups.IndexOf (folder.Group)] = saved;
			row.Tag = folder with { Group = saved };

			if (saved.IsCategory) {
				var chip = CategoryLabel (saved);

				foreach (var member in folder.Group.Members.Except (saved.Members)) {
					var chips = ContactCategories (member.ContactId);

					chips.Remove (chips.First (label => label.Name == saved.Name));
				}

				foreach (var member in saved.Members.Except (folder.Group.Members)) {
					var chips = ContactCategories (member.ContactId);
					int index = 0;

					while (index < chips.Count && StringComparer.OrdinalIgnoreCase.Compare (chips[index].Name, chip.Name) < 0)
						index++;

					chips.Insert (index, chip);
				}
			}
		}

		/// <summary>
		/// Updates the heading, search hint and column labels for the selected folder.
		/// </summary>
		/// <remarks>
		/// The list overview shows descriptions and list actions; individual groups use the contact layout.
		/// </remarks>
		void ShowFolderHeader ()
		{
			var current = CurrentGroup;

			ListOverview.IsVisible = ShowingLists;
			UpdateCategoryColumn ();
			SortButton.ContextMenu = null;
			UpdateSortLabel ();
			UpdateLayoutMode ();
			FolderTitle.Text = current?.Name ?? (ShowingLists ? "Your contact lists" : FavoritesOnly ? "Favorites" : "Your contacts");
			NameHeader.Text = ShowingLists ? "List name" : "Name";
			InfoHeader.Text = ShowingLists ? "Description" : "Contact Info";
			Back.Content = ShowingLists ? "Back to contact lists" : "Back to contacts";
			DetailHint.Text = ShowingLists ? "Select a list to see its members." : "Select a contact to see their details.";
			Search.PlaceholderText = ShowingLists ? "Search contact lists" : "Search by name or email";
		}

		/// <summary>
		/// Filters and sorts the list overview by the current search text.
		/// </summary>
		/// <remarks>
		/// List names and descriptions are searched without regard to case. The previous selection is restored
		/// if it still matches.
		/// </remarks>
		/// <param name="query">The search text, or an empty string to show all lists.</param>
		void FilterLists (string query)
		{
			var key = activeGroupKey;
			var comparer = StringComparer.CurrentCultureIgnoreCase;
			var matches = groups.Where (group => !group.IsCategory && (group.Name.Contains (query, StringComparison.CurrentCultureIgnoreCase) ||
				group.Description.Contains (query, StringComparison.CurrentCultureIgnoreCase)));
			var lists = (listsDescending ? matches.OrderByDescending (group => group.Name, comparer) :
				matches.OrderBy (group => group.Name, comparer)).ToArray ();

			FolderTitle.Text = $"Your contact lists ({lists.Length})";
			ListOverview.ItemsSource = lists;
			ListOverview.SelectedItem = lists.FirstOrDefault (list => list.Key == key);

			ShowNotice (lists.Length > 0 ? string.Empty : query.Length > 0 ? "No matching contact lists." : "No contact lists in this address book.");
			UpdateContactActions ();
		}

		/// <summary>
		/// Displays the selected list's details and members.
		/// </summary>
		/// <remarks>
		/// Saved cards supply current display information while independent recipients keep their stored
		/// routing details. Clearing the selection hides the details.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnListSelected (object? sender, SelectionChangedEventArgs e)
		{
			var list = SelectedList;

			activeGroupKey = list?.Key;
			ListDetails.DataContext = list;
			ListDetails.IsVisible = list != null;
			DetailHint.IsVisible = list == null;
			ListMembers.ItemsSource = null;
			DetailScroll.ScrollToHome ();

			if (list != null) {
				var byId = people.ToDictionary (contact => contact.Id);

				ListMembers.ItemsSource = list.Members.Select (member => ContactListRecipient.FromMember (member, byId.GetValueOrDefault (member.ContactId)))
					.OrderBy (recipient => recipient.Label, StringComparer.CurrentCultureIgnoreCase).ToArray ();
			}

			compactCard &= list != null;
			UpdateLayoutMode ();
			UpdateContactActions ();
		}

		/// <summary>
		/// Starts creating a list in the active address book.
		/// </summary>
		/// <remarks>
		/// The current contact selection supplies the initial candidates for membership.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		async void OnNewContactList (object? sender, RoutedEventArgs e)
		{
			if (NewContactList.IsEnabled)
				await EditGroupAsync (null, false, SelectedContacts);
		}

		/// <summary>
		/// Resolves a group command against the current address book.
		/// </summary>
		/// <remarks>
		/// A menu retains the snapshot it was opened for. Other controls use their bound list or the current
		/// folder selection.
		/// </remarks>
		/// <param name="sender">The invoking control, or <see langword="null"/> to use the current selection.</param>
		/// <returns>The target group, or <see langword="null"/> if the target is unavailable or stale.</returns>
		ContactGroup? ActionGroup (object? sender)
		{
			if (sender is MenuItem { Tag: ContactGroup target })
				return groups.FirstOrDefault (target.Matches);

			if (!ShowingLists)
				return CurrentGroup;

			var list = (sender as Control)?.DataContext as ContactGroup ?? SelectedList;

			return list != null && list.AccountId == source?.Id && groups.Contains (list) ? list : null;
		}

		/// <summary>
		/// Displays the selected card's lists and categories.
		/// </summary>
		/// <remarks>
		/// A standalone recipient has no saved card ID and shows only the list currently being viewed.
		/// </remarks>
		/// <param name="person">The card to display, or <see langword="null"/> to clear the membership area.</param>
		void ShowMemberships (CachedContact? person)
		{
			Card.Memberships.Children.Clear ();

			if (person != null) {
				foreach (var group in groups.Where (candidate => person.Id.Length == 0 ? candidate == CurrentGroup :
					candidate.Members.Any (member => member.ContactId == person.Id))) {
					var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness (0, 0, 12, 4) };

					panel.Children.Add (GroupIcon (group));
					panel.Children.Add (new TextBlock { Text = group.Name, TextTrimming = TextTrimming.CharacterEllipsis });
					Card.Memberships.Children.Add (panel);
				}
			}

			Card.Memberships.IsVisible = Card.Memberships.Children.Count > 0;
		}

		/// <summary>
		/// Adds selectable preset colors to a category picker.
		/// </summary>
		/// <remarks>
		/// Each tile retains the provider preset ID and exposes the color name to assistive technology.
		/// </remarks>
		/// <param name="panel">The panel that receives the color tiles.</param>
		void AddCategoryColors (Panel panel)
		{
			var theme = (ControlTheme) this.FindResource ("CategoryTile")!;

			foreach (var (id, name) in ContactGroupWindow.CategoryColors) {
				var tile = new RadioButton { Tag = id, Theme = theme, Background = ContactGroupWindow.CategoryBrush (id) };

				ToolTip.SetTip (tile, name);
				AutomationProperties.SetName (tile, name);
				panel.Children.Add (tile);
			}
		}

		/// <summary>
		/// Prepares the toolbar category picker for the current selection.
		/// </summary>
		/// <remarks>
		/// Only categories shared by all selected cards are checked. The Outlook synchronization command is
		/// offered only for Microsoft 365.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnCategoryOpening (object? sender, EventArgs e)
		{
			var selected = SelectedContacts;
			var choices = new List<CategoryChoice> ();

			if (CategoryColors.Children.Count == 0)
				AddCategoryColors (CategoryColors);

			foreach (var group in groups.Where (candidate => candidate.IsCategory)) {
				var ids = group.Members.Select (member => member.ContactId).ToHashSet ();
				bool assigned = selected.Length > 0 && selected.All (contact => ids.Contains (contact.Id));
				var action = selected.Length == 0 ? "Edit " : assigned ? "Remove from " : "Add to ";

				choices.Add (new CategoryChoice (group, CategoryLabel (group), assigned, action + group.Name));
			}

			categoryChoices = choices.ToArray ();
			((RadioButton) CategoryColors.Children[0]).IsChecked = true;
			CategorySearch.Text = string.Empty;
			CategoryChoices.ItemsSource = categoryChoices;
			NewCategory.IsVisible = false;
			SyncCategories.IsVisible = source?.Account?.Provider == MailHost.Microsoft365;
		}

		/// <summary>
		/// Focuses the category search field when the picker opens.
		/// </summary>
		/// <remarks>
		/// The field receives focus after the flyout is visible so typing immediately filters the choices.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnCategoryOpened (object? sender, EventArgs e)
		{
			CategorySearch.Focus ();
		}

		/// <summary>
		/// Filters the category picker and updates the creation command.
		/// </summary>
		/// <remarks>
		/// An exact match suppresses creation regardless of case. Names containing control characters cannot
		/// be submitted.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnCategorySearch (object? sender, TextChangedEventArgs e)
		{
			var name = CategorySearch.Text?.Trim () ?? string.Empty;
			var matches = categoryChoices.Where (choice => choice.Group.Name.Contains (name, StringComparison.OrdinalIgnoreCase)).ToArray ();

			CategoryChoices.ItemsSource = matches;
			NewCategory.IsVisible = name.Length > 0 && !matches.Any (choice => choice.Group.Name.Equals (name, StringComparison.OrdinalIgnoreCase));
			NoCategories.IsVisible = matches.Length == 0;
			CreateCategoryLabel.Text = $"Create '{name}'";
			CreateCategory.IsEnabled = !name.Any (char.IsControl);
		}

		/// <summary>
		/// Applies the entered category name when Enter is pressed.
		/// </summary>
		/// <remarks>
		/// An exact name match selects an existing category. Other nonblank names are submitted for creation.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		async void OnCategoryKeyDown (object? sender, KeyEventArgs e)
		{
			if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace (CategorySearch.Text)) {
				e.Handled = true;
				var name = CategorySearch.Text.Trim ();
				var match = categoryChoices.FirstOrDefault (choice => choice.Group.Name.Equals (name, StringComparison.OrdinalIgnoreCase));

				await ChooseCategoryAsync (match?.Group);
			}
		}

		/// <summary>
		/// Handles a click on a category or the creation command.
		/// </summary>
		/// <remarks>
		/// An existing category is identified by the button's snapshot rather than by its position in the
		/// filtered choices.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		async void OnChooseCategory (object? sender, RoutedEventArgs e)
		{
			if (sender == CreateCategory)
				await ChooseCategoryAsync (null);
			else if (sender is Button { Tag: ContactGroup group })
				await ChooseCategoryAsync (group);
		}

		/// <summary>
		/// Applies an existing category or creates one from the toolbar picker.
		/// </summary>
		/// <remarks>
		/// New categories use the selected color and include the selected cards by ID. An existing category
		/// opens for editing when no contacts are selected.
		/// </remarks>
		/// <param name="group">The chosen category, or <see langword="null"/> to create one from the search text.</param>
		/// <returns>A task that completes after the selection is handled.</returns>
		async Task ChooseCategoryAsync (ContactGroup? group)
		{
			var selected = SelectedContacts;
			var name = CategorySearch.Text?.Trim () ?? string.Empty;

			if (group != null) {
				ToolbarCategories.Flyout?.Hide ();
				await ApplyGroupAsync (group, selected);
				return;
			}

			if (source == null || name.Length == 0 || name.Any (char.IsControl))
				return;

			var color = CategoryColors.Children.OfType<RadioButton> ().Single (tile => tile.IsChecked == true);
			var category = new ContactGroup (source.Id, "local:" + Guid.NewGuid ().ToString ("N"), name, true, (string) color.Tag!) {
				Members = selected.Select (contact => new ContactGroupMember (contact.Id)).ToArray ()
			};

			ToolbarCategories.Flyout?.Hide ();
			await SaveGroupAsync (null, category, false);
		}

		/// <summary>
		/// Requests an Outlook category refresh from the picker.
		/// </summary>
		/// <remarks>
		/// This explicit action allows the account to prompt for mailbox settings access.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnSyncCategories (object? sender, RoutedEventArgs e)
		{
			ToolbarCategories.Flyout?.Hide ();
			LoadFolder (refresh: true, requestCategoryAccess: true);
		}

		/// <summary>
		/// Builds the list or category submenu for the selected contacts.
		/// </summary>
		/// <remarks>
		/// Existing list additions require email for every selected card. Clearing categories removes
		/// assignments without deleting category definitions.
		/// </remarks>
		/// <param name="category">True for category actions; false for list actions.</param>
		/// <param name="selected">The selected contact cards.</param>
		/// <param name="current">A callback that checks whether the captured selection is still current.</param>
		/// <returns>The submenu with commands for the reviewed selection.</returns>
		MenuItem GroupMenu (bool category, CachedContact[] selected, Func<bool> current)
		{
			var glyph = (Geometry?) this.FindResource (category ? "CategoryTag" : "PeopleWorkspaceGlyph");
			var menu = new MenuItem {
				Header = category ? "Add category" : "Add to list", IsEnabled = ToolbarCategories.IsEnabled,
				Icon = new PathIcon { Width = 16, Height = 16, Data = glyph }
			};
			var create = new MenuItem { Header = category ? "New category..." : "New contact list..." };
			bool canRoute = category || selected.All (contact => contact.HasEmailAddress);
			var assigned = new List<ContactGroup> ();

			create.Click += async (_, _) => {
				if (current ())
					await EditGroupAsync (null, category, selected);
			};
			menu.Items.Add (create);

			if (category && source?.Account?.Provider == MailHost.Microsoft365) {
				var sync = new MenuItem { Header = "Sync Outlook categories..." };

				sync.Click += (_, _) => {
					if (current ())
						LoadFolder (refresh: true, requestCategoryAccess: true);
				};

				menu.Items.Add (sync);
			}

			foreach (var group in groups.Where (candidate => candidate.IsCategory == category && !candidate.IsReadOnly)) {
				var ids = group.Members.Select (member => member.ContactId).ToHashSet ();
				bool allAssigned = selected.Length > 0 && selected.All (contact => ids.Contains (contact.Id));
				var item = new MenuItem { Icon = GroupIcon (group) };

				if (category) {
					item.Header = group.Name;
					item.ToggleType = MenuItemToggleType.CheckBox;
					item.IsChecked = allAssigned;

					if (selected.Any (contact => ids.Contains (contact.Id)))
						assigned.Add (group);
				} else {
					item.Header = (allAssigned ? "Remove from " : "Add to ") + group.Name;
					item.IsEnabled = allAssigned || canRoute;
				}

				item.Click += async (_, _) => {
					if (current ())
						await ApplyGroupAsync (group, selected);
				};

				menu.Items.Add (item);
			}

			if (category) {
				var clear = new MenuItem {
					Header = assigned.Count == 1 ? "Clear category" : "Clear categories",
					Icon = new PathIcon { Width = 16, Height = 16, Data = (Geometry?) Resources["SweepGlyph"] },
					IsEnabled = assigned.Count > 0
				};

				clear.Click += async (_, _) => {
					if (current () && assigned.Count > 0)
						await SetCategoriesAsync (assigned, selected, false);
				};
				menu.Items.Add (new Separator ());
				menu.Items.Add (clear);
			}

			return menu;
		}

		/// <summary>
		/// Applies one membership choice to several categories.
		/// </summary>
		/// <remarks>
		/// Each change retains its tree row so clearing several categories can update the grid in place.
		/// </remarks>
		/// <param name="categories">The categories whose assignments should change.</param>
		/// <param name="selected">The selected contact cards.</param>
		/// <param name="add">True to add the selected cards; false to remove them.</param>
		/// <returns>A task that completes after the requested assignments are processed.</returns>
		Task SetCategoriesAsync (IReadOnlyList<ContactGroup> categories, CachedContact[] selected, bool add)
		{
			if (source == null)
				return Task.CompletedTask;

			var parent = (TreeViewItem) AccountRoot (source).Items[3]!;
			var rows = parent.Items.Cast<TreeViewItem> ().ToDictionary (row => ((GroupFolder) row.Tag!).Group);
			var changes = new List<GroupChange> (categories.Count);

			foreach (var category in categories) {
				var replacement = ContactListRecipient.SetMembership (category, selected, source.Account?.Provider, add);

				changes.Add (new GroupChange (category, replacement, rows[category]));
			}

			return SaveGroupsAsync (changes, false);
		}

		/// <summary>
		/// Toggles group membership for a selection or opens the group editor.
		/// </summary>
		/// <remarks>
		/// A mixed selection adds only the missing members. A fully assigned selection removes them, while an
		/// empty selection opens the editor.
		/// </remarks>
		/// <param name="group">The list or category to update.</param>
		/// <param name="selected">The selected contact cards.</param>
		/// <returns>A task that completes when the edit or membership operation finishes.</returns>
		Task ApplyGroupAsync (ContactGroup group, CachedContact[] selected)
		{
			if (selected.Length == 0)
				return EditGroupAsync (group, group.IsCategory, []);

			var ids = group.Members.Select (member => member.ContactId).ToHashSet ();
			bool add = selected.Any (contact => !ids.Contains (contact.Id));

			if (group.IsCategory)
				return SetCategoriesAsync ([group], selected, add);

			var replacement = ContactListRecipient.SetMembership (group, selected, source?.Account?.Provider, add);

			return SaveGroupAsync (group, replacement, false);
		}

		/// <summary>
		/// Opens the editor for the target list or category.
		/// </summary>
		/// <remarks>
		/// A stale or read-only group cannot be edited.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		async void OnEditGroup (object? sender, RoutedEventArgs e)
		{
			if (ActionGroup (sender) is { IsReadOnly: false } group)
				await EditGroupAsync (group, group.IsCategory, []);
		}

		/// <summary>
		/// Opens the group editor and saves an accepted result.
		/// </summary>
		/// <remarks>
		/// Navigating to another folder while the dialog is open invalidates its result.
		/// </remarks>
		/// <param name="original">The reviewed group, or <see langword="null"/> when creating one.</param>
		/// <param name="category">True to create a category rather than a list when no original is supplied.</param>
		/// <param name="selected">The contacts initially selected for membership.</param>
		/// <returns>A task that completes after the dialog and any accepted save.</returns>
		async Task EditGroupAsync (ContactGroup? original, bool category, CachedContact[] selected)
		{
			if (source == null || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			var request = version;
			var group = original ?? new ContactGroup (source.Id, "local:" + Guid.NewGuid ().ToString ("N"), string.Empty, category, category ? "preset7" : "none");
			var editor = new ContactGroupWindow (group, source.Account?.Provider, BookLabel (source), people, selected, original == null);
			var result = await editor.ShowDialog<ContactGroup?> (owner);

			if (request == version && result != null)
				await SaveGroupAsync (original, result, true);
		}

		/// <summary>
		/// Confirms deletion of a writable list or category.
		/// </summary>
		/// <remarks>
		/// Outlook categories are shared with mail and calendar. Deletion requires an explicit confirmation
		/// while the original view is still current.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		async void OnDeleteGroup (object? sender, RoutedEventArgs e)
		{
			if (source == null || ActionGroup (sender) is not { IsReadOnly: false } group || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			var request = version;
			var warning = group.IsCategory && source.Account?.Provider == MailHost.Microsoft365 ?
				"This deletes the mailbox-wide Outlook category, also used by mail and calendar." : "Contacts will not be deleted.";
			var answer = await MessageBox.ShowAsync (owner, $"Delete \"{group.Name}\" from {BookLabel (source)}?\n\n{warning}",
				group.IsCategory ? "Delete category" : "Delete list", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

			if (request == version && answer == MessageBoxResult.Yes)
				await SaveGroupAsync (group, null, false);
		}

		/// <summary>
		/// Submits one group change from the People view.
		/// </summary>
		/// <remarks>
		/// An existing drop target allows a membership-only edit to update the sidebar without rebuilding the
		/// folder.
		/// </remarks>
		/// <param name="original">The reviewed group, or <see langword="null"/> when creating one.</param>
		/// <param name="replacement">The proposed group, or <see langword="null"/> to delete the original.</param>
		/// <param name="open">True to select the saved group on reload.</param>
		/// <param name="dropTarget">The row that accepted a drop, or <see langword="null"/> for an edit requiring a reload.</param>
		/// <returns>A task that completes when the change has been handled.</returns>
		Task SaveGroupAsync (ContactGroup? original, ContactGroup? replacement, bool open, TreeViewItem? dropTarget = null)
		{
			return SaveGroupsAsync ([new GroupChange (original, replacement, dropTarget)], open);
		}

		/// <summary>
		/// Saves a group edit or a sequence of membership changes in order.
		/// </summary>
		/// <remarks>
		/// Each save commits separately. Closing the owner requests cancellation but does not roll back
		/// completed writes. After a provider failure the view requests a refresh before another edit.
		/// </remarks>
		/// <param name="changes">The group edit or membership changes to apply.</param>
		/// <param name="open">True to select the saved group when reloading the folder.</param>
		/// <returns>A task that completes after the changes are processed or a failure is handled.</returns>
		async Task SaveGroupsAsync (IReadOnlyList<GroupChange> changes, bool open)
		{
			if (!IsEnabled || changes.Count == 0 || book is not { } store || source is not { } selected || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			int request = version;
			using var stop = new CancellationTokenSource ();
			EventHandler closed = (_, _) => stop.Cancel ();
			bool membershipOnly = changes[0].MembershipRow != null;
			var status = membershipOnly ? FolderTitle : CheckedStatus;
			var previous = status.Text;
			int committed = 0;

			IsEnabled = false;
			owner.Closed += closed;
			status.Text = "Saving changes...";

			try {
				foreach (var change in changes) {
					var saved = await Task.Run (() => AddressSuggestions.SaveGroupAsync (store, selected.Account, change.Original, change.Replacement, stop.Token));

					if (request != version || !owner.IsVisible)
						return;

					committed++;

					if (change.MembershipRow is { Tag: GroupFolder folder } row && saved != null) {
						UpdateGroupMembership (row, folder, saved);
						continue;
					}

					if (open && saved is { IsCategory: false })
						Search.Text = string.Empty;

					LoadFolder (groupKey: open ? saved?.Key : null);
					return;
				}

				if (changes.Any (change => change.MembershipRow == Folders.SelectedItem))
					Filter ();
				else if (Contacts.Selection.Count == 1 && Contacts.SelectedItem is CachedContact person)
					ShowMemberships (person);
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				if (request != version || !owner.IsVisible)
					return;

				var group = changes[0].Original ?? changes[0].Replacement!;
				bool remote = selected.Account != null && !(selected.Account.Provider == MailHost.Gmail && group.IsCategory);
				var warning = remote ? "\n\nSome changes may already be saved. Refreshing from the provider before you retry." :
					committed > 0 ? $"\n\nCleared {committed} of {changes.Count} categories." : string.Empty;

				await MessageBox.ShowAsync (owner, ex.Message + warning, "Cannot save changes", MessageBoxButton.OK, MessageBoxImage.Error);

				if (request == version && owner.IsVisible)
					LoadFolder (refresh: remote);
			} finally {
				owner.Closed -= closed;

				if (!membershipOnly || request == version)
					status.Text = previous;

				IsEnabled = true;
			}
		}

		/// <summary>
		/// Requests a new message addressed to the named contact list.
		/// </summary>
		/// <remarks>
		/// Recipients are resolved from the owning address book at invocation time. An empty result or a
		/// subsequent folder change prevents composition.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		async void OnEmailList (object? sender, RoutedEventArgs e)
		{
			if (book is not { } store || source is not { } selected || ActionGroup (sender) is not { IsCategory: false } group)
				return;

			int request = version;

			try {
				var recipients = await Task.Run (() => store.GetContactListRecipients (selected.Id, group.Key));

				if (request != version)
					return;

				if (recipients.Length == 0)
					ShowNotice ("This list has no email addresses.");
				else
					ComposeRequested?.Invoke (selected.Account, recipients, group.Name);
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				if (request == version)
					ShowNotice (ex.Message);
			}
		}
	}
}
