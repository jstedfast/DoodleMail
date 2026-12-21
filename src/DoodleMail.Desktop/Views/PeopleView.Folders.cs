// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class PeopleView
	{
		/// <summary>
		/// Creates a sidebar row with a label, icon and actions button.
		/// </summary>
		/// <remarks>
		/// Account and category headings toggle expansion when clicked. A category row uses its own color
		/// rather than a generic folder icon.
		/// </remarks>
		/// <param name="name">The visible and accessible row name.</param>
		/// <param name="glyph">The style class for the folder icon.</param>
		/// <param name="tag">The address book or group represented by the row, or <see langword="null"/> for the Categories heading.</param>
		/// <returns>The configured folder tree item.</returns>
		TreeViewItem FolderNode (string name, string glyph, object? tag)
		{
			var header = new Grid { ColumnDefinitions = new ColumnDefinitions ("16,*"), ColumnSpacing = 6, Background = Brushes.Transparent, Classes = { "treeHeader" } };
			var row = new TreeViewItem { Header = header, Tag = tag };
			var icon = tag is GroupFolder { Group.IsCategory: true } folder ? GroupIcon (folder.Group) :
				new PathIcon { Width = 16, Height = 16, Classes = { glyph } };
			var label = new TextBlock {
				Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
			};
			var more = new Button {
				Theme = (ControlTheme) this.FindResource ("RowGlyphButton")!, Classes = { "moreActions" },
				HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness (4, 0),
				Content = new PathIcon { Width = 16, Height = 16, Data = (Geometry?) App.Current.Resource ("More") }
			};

			if (glyph == "accountGlyph")
				label.FontWeight = FontWeight.Bold;

			if (glyph == "accountGlyph" || tag == null) {
				header.PointerPressed += (_, args) => {
					if (args.GetCurrentPoint (header).Properties.IsLeftButtonPressed) {
						row.IsExpanded = !row.IsExpanded;
						args.Handled = true;
					}
				};
			}

			AutomationProperties.SetName (row, name);
			AutomationProperties.SetName (more, "More actions for " + name);
			ToolTip.SetTip (more, "More actions");
			more.Click += (_, _) => OpenFolderMenu (row, more, PlacementMode.BottomEdgeAlignedRight);
			Grid.SetColumn (label, 1);
			Grid.SetColumn (more, 1);
			header.Children.Add (icon);
			header.Children.Add (label);
			header.Children.Add (more);

			return row;
		}

		/// <summary>
		/// Keeps a right-click from selecting a folder before its menu opens.
		/// </summary>
		/// <remarks>
		/// Selecting a row can reload the tree and replace the target of the pending context request.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnFolderPress (object? sender, PointerPressedEventArgs e)
		{
			// Selecting a row reloads the tree and would replace the target before the context request.
			if (e.GetCurrentPoint (Folders).Properties.IsRightButtonPressed && (e.Source as Visual)?.FindAncestorOfType<TreeViewItem> (true) != null)
				e.Handled = true;
		}

		/// <summary>
		/// Opens the context menu for the folder that received the request.
		/// </summary>
		/// <remarks>
		/// Pointer requests use the pointer position. Keyboard requests anchor the menu to the row header.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnFolderContextRequested (object? sender, ContextRequestedEventArgs e)
		{
			if ((e.Source as Visual)?.FindAncestorOfType<TreeViewItem> (true) is not { Header: Grid header } row)
				return;

			e.Handled = true;
			OpenFolderMenu (row, header, e.TryGetPosition (header, out _) ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft);
		}

		/// <summary>
		/// Builds and opens the actions available for a sidebar row.
		/// </summary>
		/// <remarks>
		/// The target need not be the selected folder. Read-only lists offer composition but no editing or
		/// deletion, and the menu is detached when it closes.
		/// </remarks>
		/// <param name="row">The tree row whose commands to show.</param>
		/// <param name="anchor">The control that owns the menu while open.</param>
		/// <param name="placement">The menu position relative to the anchor or pointer.</param>
		void OpenFolderMenu (TreeViewItem row, Control anchor, PlacementMode placement)
		{
			var header = (Grid) row.Header!;
			var folder = row.Tag as GroupFolder;
			var owner = folder?.Source ?? row.Tag as ContactSource ?? (ContactSource) row.FindAncestorOfType<TreeViewItem> ()!.Tag!;
			var menu = new ContextMenu { Placement = placement };
			bool account = Folders.Items.Contains (row);
			bool categories = row.Tag == null;
			bool lists = row.Classes.Contains ("lists");

			if (folder != null) {
				if (!folder.Group.IsCategory)
					AddFolderCommand (menu, owner, folder.Group, "Email list", "Mail", OnEmailList);

				if (!folder.Group.IsReadOnly) {
					if (folder.Group.IsCategory) {
						AddCategoryEditor (menu, folder);
						AddFolderCommand (menu, owner, folder.Group, "Edit members...", "PeopleWorkspaceGlyph", OnEditGroup);
					} else {
						AddFolderCommand (menu, owner, folder.Group, "Edit", "Compose", OnEditGroup);
					}

					AddFolderCommand (menu, owner, folder.Group, "Delete", "Delete", OnDeleteGroup);
				}
			} else {
				if (!account && !categories && !lists) {
					var open = new MenuItem { Header = "Open" };

					open.Click += (_, _) => Folders.SelectedItem = row;
					menu.Items.Add (open);
				}

				if (account || (!categories && !lists && !row.Classes.Contains ("favorites"))) {
					AddFolderCommand (menu, owner, null, "New contact", "Person", OnNewContact);
					AddFolderCommand (menu, owner, null, "Import contacts...", "ImportGlyph", OnImport);
				}

				if (account || lists)
					AddFolderCommand (menu, owner, null, "New contact list...", "PeopleWorkspaceGlyph", async (_, _) => await EditGroupAsync (null, false, []));

				if (account || categories)
					AddFolderCommand (menu, owner, null, "New category...", "CategoryTag", async (_, _) => await EditGroupAsync (null, true, []));

				if (categories && owner.Account?.Provider == MailHost.Microsoft365)
					AddFolderCommand (menu, owner, null, "Sync Outlook categories...", "ArrowSync", OnSyncCategories);
				else if (!categories)
					AddFolderCommand (menu, owner, null, owner.Account == null ? "Refresh" : "Sync", "ArrowSync", OnRefresh);

				if (!categories && !lists && row.ItemCount > 0) {
					var toggle = new MenuItem { Header = row.IsExpanded ? "Collapse" : "Expand" };

					toggle.Click += (_, _) => row.IsExpanded = !row.IsExpanded;
					menu.Items.Add (toggle);
				}
			}

			anchor.ContextMenu = menu;
			header.Classes.Add ("menu");
			menu.Closed += (_, _) => {
				header.Classes.Remove ("menu");

				if (anchor.ContextMenu == menu)
					anchor.ContextMenu = null;
			};

			menu.Open (anchor);
		}

		/// <summary>
		/// Creates an icon and label for a folder command.
		/// </summary>
		/// <remarks>
		/// Commands for the active address book are disabled while its contacts are loading.
		/// </remarks>
		/// <param name="title">The command label.</param>
		/// <param name="glyph">The resource key of the command icon.</param>
		/// <param name="owner">The address book on which the command acts.</param>
		/// <returns>The menu item with its initial enabled state.</returns>
		MenuItem FolderCommand (string title, string glyph, ContactSource owner)
		{
			var icon = new PathIcon { Width = 16, Height = 16, Data = (Geometry?) this.FindResource (glyph) };

			return new MenuItem { Header = title, Icon = icon, IsEnabled = owner != source || loading == null };
		}

		/// <summary>
		/// Adds a command bound to the folder that opened the menu.
		/// </summary>
		/// <remarks>
		/// The command runs only if the view is still current and the target address book and group can be
		/// verified.
		/// </remarks>
		/// <param name="menu">The menu receiving the command.</param>
		/// <param name="owner">The address book that owns the target.</param>
		/// <param name="group">The reviewed group, or <see langword="null"/> for an address book command.</param>
		/// <param name="title">The command label.</param>
		/// <param name="glyph">The resource key of the command icon.</param>
		/// <param name="action">The handler to invoke with the menu item and click event.</param>
		void AddFolderCommand (ContextMenu menu, ContactSource owner, ContactGroup? group, string title, string glyph, EventHandler<RoutedEventArgs> action)
		{
			var command = FolderCommand (title, glyph, owner);
			var request = version;

			command.Tag = group;
			command.Click += async (_, args) => {
				if (request == version && await PrepareFolderAsync (owner, group))
					action (command, args);
			};

			menu.Items.Add (command);
		}

		/// <summary>
		/// Makes the target address book current before running a folder command.
		/// </summary>
		/// <remarks>
		/// A menu may have opened on an unselected account. After switching accounts, the reviewed group must
		/// still match the loaded snapshot.
		/// </remarks>
		/// <param name="owner">The address book required by the command.</param>
		/// <param name="group">The reviewed group to verify, or <see langword="null"/> for an address book command.</param>
		/// <returns>True if the target is current and ready for the command; otherwise, false.</returns>
		async Task<bool> PrepareFolderAsync (ContactSource owner, ContactGroup? group)
		{
			if (!IsEnabled || !IsEffectivelyVisible)
				return false;

			// A menu can belong to a different address book than the one in the contact grid.
			if (owner != source) {
				var root = AccountRoot (owner);

				rebuilding = true;

				try {
					root.IsExpanded = true;
					Folders.SelectedItem = root.Items[0];
				} finally {
					rebuilding = false;
				}

				if (!await LoadFolderAsync () || !IsEffectivelyVisible)
					return false;
			}

			if (group != null && !groups.Any (group.Matches)) {
				ShowNotice ("The address book changed. Reopen the group before trying again.");
				return false;
			}

			return owner == source && loading == null;
		}

		/// <summary>
		/// Adds an inline name and color editor to a category menu.
		/// </summary>
		/// <remarks>
		/// Outlook category names cannot be changed. A save rechecks the original snapshot before applying the
		/// new settings.
		/// </remarks>
		/// <param name="menu">The category's context menu.</param>
		/// <param name="folder">The category row's address book and reviewed group.</param>
		void AddCategoryEditor (ContextMenu menu, GroupFolder folder)
		{
			var group = folder.Group;
			var edit = FolderCommand ("Edit", "Compose", folder.Source);
			var editor = new StackPanel { Width = 310, Spacing = 6 };
			var name = new TextBox { Text = group.Name, IsReadOnly = folder.Source.Account?.Provider == MailHost.Microsoft365 };
			var colors = new UniformGrid { Columns = 10 };
			var save = new Button { Content = "Save", HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
			var request = version;
			var color = group.Color;

			AutomationProperties.SetName (name, "Category name");
			AutomationProperties.SetName (colors, "Category color");
			AddCategoryColors (colors);

			foreach (var tile in colors.Children.OfType<RadioButton> ()) {
				tile.IsChecked = Equals (tile.Tag, color);
				tile.IsCheckedChanged += (_, _) => {
					if (tile.IsChecked == true) {
						color = (string) tile.Tag!;
						save.IsEnabled = CanSaveCategory (group, name, color);
					}
				};
			}

			name.Loaded += (_, _) => name.Focus ();
			name.TextChanged += (_, _) => save.IsEnabled = CanSaveCategory (group, name, color);
			save.Click += async (_, _) => {
				if (request != version || !CanSaveCategory (group, name, color))
					return;

				var replacement = group with { Name = CategoryName (name, group), Color = color };

				menu.Close ();

				if (await PrepareFolderAsync (folder.Source, group))
					await SaveGroupAsync (group, replacement, false);
			};

			editor.Children.Add (new TextBlock { Text = "Edit category", FontWeight = FontWeight.SemiBold });
			editor.Children.Add (name);
			editor.Children.Add (colors);
			editor.Children.Add (save);
			edit.Items.Add (new MenuItem { Header = editor, StaysOpenOnClick = true, Theme = (ControlTheme) Resources["CategoryEditorRow"]! });
			menu.Items.Add (edit);
		}

		/// <summary>
		/// Gets the proposed name from the inline category editor.
		/// </summary>
		/// <remarks>
		/// A read-only field always uses the original provider name, including its spacing.
		/// </remarks>
		/// <param name="name">The name field in the editor.</param>
		/// <param name="group">The original category.</param>
		/// <returns>The original name or the trimmed editable text.</returns>
		static string CategoryName (TextBox name, ContactGroup group)
		{
			return name.IsReadOnly ? group.Name : name.Text?.Trim () ?? string.Empty;
		}

		/// <summary>
		/// Checks whether the inline category edit can be submitted.
		/// </summary>
		/// <remarks>
		/// The name must be nonempty and free of control characters. Changing only the color is sufficient.
		/// </remarks>
		/// <param name="group">The original category.</param>
		/// <param name="name">The name field in the editor.</param>
		/// <param name="color">The proposed color identifier.</param>
		/// <returns>True if the name is valid and at least one setting changed.</returns>
		static bool CanSaveCategory (ContactGroup group, TextBox name, string color)
		{
			var text = CategoryName (name, group);

			return text.Length > 0 && !text.Any (char.IsControl) && (text != group.Name || color != group.Color);
		}
	}
}
