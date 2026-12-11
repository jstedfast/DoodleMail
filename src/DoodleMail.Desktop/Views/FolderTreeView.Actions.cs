// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using DoodleMail.Storage;
using MailKit;
using ShapePath = System.Windows.Shapes.Path;

namespace DoodleMail.Desktop {
	public partial class FolderTreeView
	{
		const string FavoritesSetting = "folderTreeFavorites";
		const string OrderSetting = "folderTreeSiblingOrder";

		static readonly DependencyProperty InsertionOrderProperty = DependencyProperty.RegisterAttached (
			"InsertionOrder", typeof (long), typeof (FolderTreeView), new PropertyMetadata (0L));
		readonly Dictionary<Location, TreeViewItem> aliases = new Dictionary<Location, TreeViewItem> ();
		readonly Preferences preferences;

		TreeViewItem favoritesRoot = null!, localRoot = null!;
		Dictionary<string, string[]> siblingOrder;
		List<string> favoriteKeys;
		bool alphabeticalOrder;
		long insertionOrder;

		/// <summary>
		/// Captures the role, icon, and path separator reported for a mailbox row.
		/// </summary>
		/// <param name="Icon">Resource key for the canonical and favorite rows.</param>
		/// <param name="Attributes">Mailbox attributes from the local hierarchy or IMAP snapshot.</param>
		/// <param name="Separator">Hierarchy delimiter, or NUL for a flat namespace.</param>
		sealed record MailboxDetails (string Icon, FolderAttributes Attributes, char Separator);

		/// <summary>
		/// Requests a mailbox operation on the row that opened the menu.
		/// </summary>
		/// <remarks>
		/// The arguments identify the canonical destination and one of create, rename, move,
		/// delete, empty, or read. Favorites and display order do not change the mailbox.
		/// </remarks>
		internal event Action<Location, string>? FolderAction;

		/// <summary>
		/// Requests formatted total and unread counts when a mailbox menu opens.
		/// </summary>
		/// <remarks>
		/// The host supplies the counts asynchronously. A late reply updates only its originating menu.
		/// No message data is read while constructing or measuring tree rows.
		/// </remarks>
		internal event Func<Location, Task<string>>? FolderCountsRequested;

		static MailboxDetails Details (TreeViewItem row)
		{
			return (MailboxDetails) ((DockPanel) row.Header).Tag;
		}

		void ConfigureMailbox (TreeViewItem row, Location target, string key, MailboxDetails details, int unread)
		{
			var header = (DockPanel) row.Header;
			var actions = new ContentPresenter { Content = header.Children[header.Children.Count - 1], ContentTemplate = (DataTemplate) Resources["FolderRowActions"] };

			row.Uid = key;
			row.Tag = target;
			header.Tag = details;
			DockPanel.SetDock (actions, Dock.Right);
			header.Children.Insert (1, actions);

			ShowUnread (row, TextSearch.GetText (row), unread);
		}

		void OnFolderActions (object sender, RoutedEventArgs e)
		{
			var button = (Button) sender;

			e.Handled = true;

			if (ItemsControl.ContainerFromElement (null, button) is TreeViewItem row && IsCurrentRow (row))
				OpenMenu (row, button);
		}

		bool IsCurrentRow (TreeViewItem row)
		{
			var target = (Location) row.Tag;

			return nodes.GetValueOrDefault (target) == row || aliases.GetValueOrDefault (target) == row;
		}

		static bool IsOrdinary (TreeViewItem node)
		{
			if (node.Tag is not Location target || target.Kind is Destination.Inbox or Destination.Outbox)
				return false;

			return target.Account?.Provider != MailHost.Pop3 &&
				(target.Account == null || (target.Folder != target.Account.Sent && target.Folder != target.Account.Drafts && target.Folder != target.Account.Archive)) &&
				FolderActions.CanChangeHierarchy (Details (node).Attributes);
		}

		static bool CanHostChildren (TreeViewItem node)
		{
			return IsOrdinary (node) && Details (node).Separator != '\0' &&
				!Details (node).Attributes.HasFlag (FolderAttributes.NoInferiors);
		}

		static bool CanRelocate (TreeViewItem node)
		{
			if (!IsOrdinary (node))
				return false;

			var target = (Location) node.Tag;
			var details = Details (node);

			if (target.Account != null && details.Separator != '\0') {
				var prefix = target.Folder + details.Separator;

				if (target.Account.Sent?.StartsWith (prefix, StringComparison.Ordinal) == true ||
					target.Account.Drafts?.StartsWith (prefix, StringComparison.Ordinal) == true ||
					target.Account.Archive?.StartsWith (prefix, StringComparison.Ordinal) == true)
					return false;
			}

			return (node.HasItems || !details.Attributes.HasFlag (FolderAttributes.HasChildren)) &&
				node.Items.Cast<TreeViewItem> ().All (CanRelocate);
		}

		/// <summary>
		/// Builds a detached destination tree rooted at the moving folder's account or local archive.
		/// </summary>
		/// <remarks>
		/// Copies the canonical hierarchy, omitting the moving subtree. Structural rows can be expanded
		/// without becoming destinations. The namespace root is represented by a choice with no mailbox.
		/// </remarks>
		/// <param name="target">Canonical location of the folder being moved.</param>
		/// <returns>The picker root, independent of the navigation tree's selection and expansion state.</returns>
		internal TreeViewItem MoveTree (Location target)
		{
			var branch = nodes[target];
			var root = target.Account == null ? localRoot : roots[target.Account.Id];

			if (!CanRelocate (branch))
				throw new InvalidOperationException ("This folder cannot be moved.");

			return CopyMoveRow (root, branch, true);
		}

		TreeViewItem CopyMoveRow (TreeViewItem row, TreeViewItem branch, bool root)
		{
			var location = row.Tag as Location;
			var icon = location != null ? Details (row).Icon : root && branch.Tag is Location { Account: not null } ? "Person" : "Folder";
			var copy = FolderNode (TextSearch.GetText (row), icon);

			copy.IsExpanded = root || row.IsExpanded;
			if (root || CanHostChildren (row))
				copy.Tag = new MoveFolderChoice (location, row == branch.Parent);

			foreach (TreeViewItem child in row.Items) {
				if (child != branch)
					copy.Items.Add (CopyMoveRow (child, branch, false));
			}

			return copy;
		}

		/// <summary>
		/// Lists canonical filing destinations, including collapsed folders but not favorites,
		/// the submission queue, or POP aliases of the local Inbox.
		/// </summary>
		internal IEnumerable<(Location Target, string Key, string Name, string Path)> FilingDestinations ()
		{
			foreach (var (target, row) in nodes) {
				if (target.Kind == Destination.Outbox || target.Account?.Provider == MailHost.Pop3 ||
					(Details (row).Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0)
					continue;

				var path = new Stack<string> ();
				for (TreeViewItem? ancestor = row; ancestor != null; ancestor = ancestor.Parent as TreeViewItem)
					path.Push (TextSearch.GetText (ancestor));

				yield return (target, row.Uid, TextSearch.GetText (row), string.Join (" › ", path));
			}
		}

		/// <summary>
		/// Builds the all-account picker using the same eligible mailbox set as the filing submenu.
		/// </summary>
		internal TreeViewItem FilingTree (HashSet<Location> eligible)
		{
			var root = FolderNode ("All folders");
			root.IsExpanded = true;
			foreach (var branch in roots.Values.Prepend (localRoot)) {
				if (FilingBranch (branch, eligible) is { } copy)
					root.Items.Add (copy);
			}
			return root;
		}

		TreeViewItem? FilingBranch (TreeViewItem row, HashSet<Location> eligible)
		{
			var copy = FolderNode (TextSearch.GetText (row), row.Tag is Location ? Details (row).Icon : "Folder");
			copy.IsExpanded = row.IsExpanded;
			if (row.Tag is Location target && eligible.Contains (target))
				copy.Tag = new MoveFolderChoice (target, false);

			foreach (TreeViewItem child in row.Items) {
				if (FilingBranch (child, eligible) is { } branch)
					copy.Items.Add (branch);
			}
			return copy.Tag != null || copy.HasItems ? copy : null;
		}

		void OpenMenu (TreeViewItem row, Button button)
		{
			var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom, FontWeight = FontWeights.Normal };
			var counts = new MenuItem { Header = "Loading counts…", IsEnabled = false };
			var target = (Location) row.Tag;
			bool favorite = aliases.ContainsKey (target);
			var node = nodes[target];
			bool relocate = CanRelocate (node);

			menu.Items.Add (counts);
			menu.Items.Add (new Separator ());
			AddCommand (menu, row, "Create new subfolder", "create", OutlineIcon ("MenuCreateSubfolder"), CanHostChildren (node));
			menu.Items.Add (new Separator ());
			AddCommand (menu, row, "Rename", "rename", "\uE8AC", relocate);
			menu.Items.Add (new Separator ());
			AddCommand (menu, row, "Move", "move", OutlineIcon ("MenuMoveMail"), relocate);
			AddCommand (menu, row, "Delete", "delete", "\uE74D", relocate && !node.HasItems);
			AddCommand (menu, row, "Empty", "empty", (ShapePath) Resources["MenuEmptyFolder"], FolderEmptying.CanEmpty (Details (node).Attributes) &&
				target.Folder != target.Account?.Sent && target.Folder != target.Account?.Drafts && target.Folder != target.Account?.Archive);
			menu.Items.Add (new Separator ());
			AddCommand (menu, row, "Mark all as read", "read", OutlineIcon ("MenuMarkAllRead"), true);
			menu.Items.Add (new Separator ());
			AddCommand (menu, row, favorite ? "Remove from Favorites" : "Add to Favorites", "favorite", favorite ? "\uE735" : "\uE734", node.Uid.Length != 0);
			AddCommand (menu, row, "Move up", "up", "\uE74A", CanReorder (row, -1));
			AddCommand (menu, row, "Move down", "down", "\uE74B", CanReorder (row, 1));

			button.ContextMenu = menu;

			menu.Closed += (_, _) => {
				if (button.ContextMenu == menu)
					button.ContextMenu = null;
			};

			menu.IsOpen = true;

			_ = ShowCountsAsync (counts, target);
		}

		async Task ShowCountsAsync (MenuItem header, Location target)
		{
			var request = FolderCountsRequested;

			try {
				header.Header = request == null ? "Counts unavailable" : await request (target);
			} catch (Exception ex) {
				Trace.TraceWarning ("Folder counts unavailable ({0}).", ex.GetType ().Name);
				header.Header = "Counts unavailable";
			}
		}

		ShapePath OutlineIcon (string key)
		{
			return new ShapePath {
				Data = (Geometry) Resources[key], Style = (Style) Resources["FolderMenuOutline"]
			};
		}

		void AddCommand (ContextMenu menu, TreeViewItem row, string label, string command, string glyph, bool enabled)
		{
			var icon = new TextBlock { FontFamily = new FontFamily ("Segoe MDL2 Assets"), FontSize = 16, Text = glyph };

			AddCommand (menu, row, label, command, icon, enabled);
		}

		void AddCommand (ContextMenu menu, TreeViewItem row, string label, string command, FrameworkElement icon, bool enabled)
		{
			var item = new MenuItem { Header = label, IsEnabled = enabled, Icon = icon };

			item.Click += (_, _) => {
				if (!IsCurrentRow (row))
					return;

				var target = (Location) row.Tag;
				switch (command) {
				case "favorite": ToggleFavorite (target); break;
				case "up": Reorder (row, -1); break;
				case "down": Reorder (row, 1); break;
				default: FolderAction?.Invoke (target, command); break;
				}
			};

			menu.Items.Add (item);
		}

		void AddAlias (Location target)
		{
			var node = nodes[target];
			var details = Details (node);
			var header = (DockPanel) node.Header;
			var text = (TextBlock) header.Children[header.Children.Count - 1];
			var path = new Stack<string> ();

			for (TreeViewItem? current = node; current != null; current = current.Parent as TreeViewItem)
				path.Push (TextSearch.GetText (current));

			var alias = FolderNode (TextSearch.GetText (node), details.Icon);

			alias.ToolTip = string.Join (" › ", path);

			ConfigureMailbox (alias, target, node.Uid, details, (int) text.Tag);
			aliases.Add (target, alias);
			InsertOrdered (favoritesRoot, alias);
		}

		/// <summary>
		/// Notifies the host that a folder's favorite state has been saved and its alias updated.
		/// </summary>
		internal event Action? FavoritesChanged;

		/// <summary>
		/// Shows or hides the Favorites section without changing its shortcuts or reopening the current mailbox.
		/// </summary>
		internal void SetFavoritesVisible (bool visible)
		{
			if (favoritesRoot == null)
				return;

			if (!visible && Folders.SelectedItem is TreeViewItem { Tag: Location target } selected && selected.Parent == favoritesRoot)
				SelectCanonicalRow (nodes[target]);

			favoritesRoot.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
		}

		void SelectCanonicalRow (TreeViewItem node)
		{
			bool previous = rebuilding;
			rebuilding = true;

			try {
				SelectRow (node);
			} finally {
				rebuilding = previous;
			}
		}

		/// <summary>
		/// Gets whether a folder has a favorite alias, or null if it lacks a stable mailbox key.
		/// </summary>
		/// <param name="target">The canonical mailbox location, also used by its favorite alias.</param>
		/// <returns>True if favorited, false if eligible but not favorited, or null for an unknown or unkeyed mailbox.</returns>
		internal bool? FavoriteState (Location target)
		{
			return nodes.TryGetValue (target, out var node) && node.Uid.Length != 0 ? aliases.ContainsKey (target) : null;
		}

		/// <summary>
		/// Adds or removes the folder's saved favorite alias without changing the underlying mailbox.
		/// </summary>
		/// <remarks>
		/// Updates the tree only after saving the preference. Removing the selected alias selects its canonical row without reopening the mailbox.
		/// </remarks>
		/// <param name="target">Mailbox to toggle. Unknown locations and folders without a stable key are ignored.</param>
		internal void ToggleFavorite (Location target)
		{
			if (!nodes.TryGetValue (target, out var node) || node.Uid.Length == 0)
				return;

			var keys = new List<string> (favoriteKeys);
			bool remove = aliases.TryGetValue (target, out var alias);

			if (remove)
				keys.RemoveAll (key => key == node.Uid);
			else
				keys.Add (node.Uid);

			if (!SavePreference (FavoritesSetting, keys))
				return;

			favoriteKeys = keys;

			if (remove) {
				if (alias!.IsSelected)
					SelectCanonicalRow (node);

				favoritesRoot.Items.Remove (alias);
				aliases.Remove (target);
			} else {
				AddAlias (target);
				favoritesRoot.IsExpanded = true;
			}

			FavoritesChanged?.Invoke ();
		}

		bool SavePreference<T> (string key, T value)
		{
			try {
				preferences.Set (key, value);
				return true;
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				MessageBox.Show (Window.GetWindow (this), ex.Message, "Cannot save folder preferences",
					MessageBoxButton.OK, MessageBoxImage.Error);
				return false;
			}
		}

		static int Rank (IList<string> keys, string key)
		{
			int index = keys.IndexOf (key);

			return index >= 0 ? index : int.MaxValue;
		}

		/// <summary>
		/// Reorders siblings in place, keeping account groups, favorite shortcuts, and the active mailbox unchanged.
		/// </summary>
		internal void SetAlphabeticalOrder (bool alphabetical)
		{
			if (alphabeticalOrder == alphabetical)
				return;

			alphabeticalOrder = alphabetical;

			var selected = Folders.SelectedItem as TreeViewItem;
			bool previous = rebuilding;
			rebuilding = true;

			try {
				foreach (TreeViewItem root in Folders.Items) {
					if (root != favoritesRoot)
						SortBranch (root);
				}

				if (selected != null && !selected.IsSelected)
					selected.IsSelected = true;
			} finally {
				rebuilding = previous;
			}
		}

		void SortBranch (TreeViewItem parent)
		{
			var children = parent.Items.Cast<TreeViewItem> ().ToArray ();
			var custom = siblingOrder.GetValueOrDefault (parent.Uid);
			var ordered = alphabeticalOrder ? children.OrderBy (TextSearch.GetText, StringComparer.CurrentCultureIgnoreCase) :
				children.OrderBy (row => custom == null ? int.MaxValue : Rank (custom, row.Uid));
			var sorted = ordered.ThenBy (row => (long) row.GetValue (InsertionOrderProperty)).ToArray ();

			if (!children.SequenceEqual (sorted)) {
				parent.Items.Clear ();

				foreach (var row in sorted)
					parent.Items.Add (row);
			}

			foreach (var child in children) {
				if (child.HasItems)
					SortBranch (child);
			}
		}

		void InsertOrdered (TreeViewItem parent, TreeViewItem node)
		{
			node.SetValue (InsertionOrderProperty, insertionOrder++);
			IList<string>? order = parent == favoritesRoot ? favoriteKeys : siblingOrder.GetValueOrDefault (parent.Uid);
			int rank = order == null ? int.MaxValue : Rank (order, node.Uid);
			bool alphabetical = alphabeticalOrder && parent != favoritesRoot;

			if (alphabetical || (order != null && rank != int.MaxValue)) {
				int low = 0, high = parent.Items.Count;

				while (low < high) {
					int mid = low + (high - low) / 2;

					var sibling = (TreeViewItem) parent.Items[mid];
					int comparison = alphabetical ? StringComparer.CurrentCultureIgnoreCase.Compare (TextSearch.GetText (sibling), TextSearch.GetText (node)) :
						Rank (order!, sibling.Uid).CompareTo (rank);

					if (comparison <= 0)
						low = mid + 1;
					else
						high = mid;
				}

				parent.Items.Insert (low, node);
			} else {
				parent.Items.Add (node);
			}
		}

		bool CanReorder (TreeViewItem row, int step)
		{
			if (row.Uid.Length == 0 || row.Parent is not TreeViewItem parent || (alphabeticalOrder && parent != favoritesRoot))
				return false;

			int next = parent.Items.IndexOf (row) + step;

			return next >= 0 && next < parent.Items.Count;
		}

		void Reorder (TreeViewItem row, int step)
		{
			if (!CanReorder (row, step))
				return;

			var parent = (TreeViewItem) row.Parent;
			int index = parent.Items.IndexOf (row), next = index + step;
			string neighbor = ((TreeViewItem) parent.Items[next]).Uid;

			if (parent == favoritesRoot) {
				var keys = new List<string> (favoriteKeys);
				int i = keys.IndexOf (row.Uid), j = keys.IndexOf (neighbor);

				(keys[i], keys[j]) = (keys[j], keys[i]);

				if (!SavePreference (FavoritesSetting, keys))
					return;

				favoriteKeys = keys;
			} else {
				var order = new Dictionary<string, string[]> (siblingOrder);
				var keys = parent.Items.Cast<TreeViewItem> ().Select (item => item.Uid).ToArray ();

				(keys[index], keys[next]) = (keys[next], keys[index]);

				order[parent.Uid] = keys;

				if (!SavePreference (OrderSetting, order))
					return;

				siblingOrder = order;
			}

			var selected = Folders.SelectedItem as TreeViewItem;
			rebuilding = true;

			try {
				parent.Items.RemoveAt (index);
				parent.Items.Insert (next, row);

				if (selected != null && !selected.IsSelected)
					SelectRow (selected);
			} finally {
				rebuilding = false;
			}
		}
	}
}
