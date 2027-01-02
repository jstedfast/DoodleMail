// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;
using Path = Avalonia.Controls.Shapes.Path;

namespace DoodleMail.Desktop {
	public partial class FolderTreeView
	{
		const string FavoritesSetting = "folderTreeFavorites";
		const string OrderSetting = "folderTreeSiblingOrder";

		static readonly AttachedProperty<long> InsertionOrderProperty =
			AvaloniaProperty.RegisterAttached<FolderTreeView, TreeViewItem, long> ("InsertionOrder");
		static readonly AttachedProperty<string> RowKeyProperty =
			AvaloniaProperty.RegisterAttached<FolderTreeView, TreeViewItem, string> ("RowKey", "");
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
		/// <param name="FullName">The native mailbox path, including escaped local path segments.</param>
		sealed record MailboxDetails (string Icon, FolderAttributes Attributes, char Separator, string FullName);

		/// <summary>
		/// Requests a mailbox operation on the row that opened the menu.
		/// </summary>
		/// <remarks>
		/// The arguments identify the canonical destination, command, and accepted leaf name for a rename.
		/// Favorites and display order do not change the mailbox.
		/// </remarks>
		internal event Action<Location, string, string>? FolderAction;

		/// <summary>
		/// Gets or sets the host's cache-only check for a selectable replica mailbox.
		/// </summary>
		internal Func<Location, bool>? CanConfigureDownloads { get; set; }

		/// <summary>
		/// Gets or sets the host's eligibility check for emptying an account mailbox.
		/// </summary>
		internal Func<Location, bool>? CanEmptyAccountFolder { get; set; }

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
			return (MailboxDetails) ((DockPanel) row.Header!).Tag!;
		}

		void ConfigureMailbox (TreeViewItem row, Location target, string key, MailboxDetails details, int unread)
		{
			SetRowKey (row, key);
			row.Tag = target;
			((DockPanel) row.Header!).Tag = details;
			AddRowActions (row, unread).Click += OnFolderActions;
		}

		Button AddRowActions (TreeViewItem row, int unread)
		{
			var header = (DockPanel) row.Header!;
			var actions = new Grid ();
			var count = new TextBlock {
				TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness (4, 0),
				FontWeight = FontWeight.Bold
			};
			var button = new Button { Width = 24, HorizontalAlignment = HorizontalAlignment.Right, Theme = (ControlTheme?) Resource ("FolderActionsButton") };

			count.Classes.Add ("FolderCount");
			count.Bind (TextBlock.FontSizeProperty, count.GetResourceObservable ("ListSecondarySize"));
			count.Bind (TextBlock.ForegroundProperty, count.GetResourceObservable (SystemTheme.HighContrast ? "TextFillColorPrimaryBrush" : "UnreadForeground"));
			button.Classes.Add ("FolderActions");
			ToolTip.SetTip (button, Localization.Folders.FolderActions);
			actions.Children.Add (count);
			actions.Children.Add (button);

			DockPanel.SetDock (actions, Dock.Right);
			header.Children.Insert (1, actions);

			ShowUnread (row, TextSearch.GetText (row) ?? "", unread);
			return button;
		}

		void OnFolderActions (object? sender, RoutedEventArgs e)
		{
			var button = (Button) sender!;

			e.Handled = true;

			if (button.FindLogicalAncestorOfType<TreeViewItem> () is { } row && IsCurrentRow (row))
				OpenMenu (row, button);
		}

		bool IsCurrentRow (TreeViewItem row)
		{
			var target = (Location) row.Tag!;

			return target.Kind != Destination.UnifiedInbox && (nodes.GetValueOrDefault (target) == row || aliases.GetValueOrDefault (target) == row);
		}

		static bool IsOrdinary (TreeViewItem node)
		{
			if (node.Tag is not Location target || target.Kind is Destination.Inbox or Destination.Outbox or Destination.UnifiedInbox)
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

			var target = (Location) node.Tag!;
			var details = Details (node);

			if (target.Account != null && details.Separator != '\0') {
				var prefix = target.Folder + details.Separator;

				if (target.Account.Sent?.StartsWith (prefix, StringComparison.Ordinal) == true ||
					target.Account.Drafts?.StartsWith (prefix, StringComparison.Ordinal) == true ||
					target.Account.Archive?.StartsWith (prefix, StringComparison.Ordinal) == true)
					return false;
			}

			return (node.ItemCount > 0 || !details.Attributes.HasFlag (FolderAttributes.HasChildren)) &&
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
		/// <exception cref="KeyNotFoundException">
		/// The location or its account root is no longer in the tree.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder or a descendant is protected, or the tree lacks the children needed to check the move.
		/// </exception>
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
			var copy = FolderNode (TextSearch.GetText (row) ?? "", icon);

			copy.ClearValue (ThemeProperty);
			copy.IsExpanded = root || row.IsExpanded;
			if (root || CanHostChildren (row))
				copy.Tag = new MoveFolderChoice (location, row == branch.Parent);

			foreach (TreeViewItem child in row.Items.Cast<TreeViewItem> ()) {
				if (child != branch)
					copy.Items.Add (CopyMoveRow (child, branch, false));
			}

			return copy;
		}

		/// <summary>
		/// Lists accounts that could contribute matches but have no folder listing yet.
		/// </summary>
		internal IEnumerable<MailAccount> UnlistedAccounts (IReadOnlyList<MailAccount> accounts, FolderQuery query)
		{
			return accounts.Where (account => roots.TryGetValue (account.Id, out var root) && root.ItemCount == 0 && query.ForAccount (account).CanMatch);
		}

		/// <summary>
		/// Gets the leaf and account-relative path from the canonical tree, including nonselectable parents.
		/// </summary>
		internal (string Name, string Path) SearchFolderName (Location target)
		{
			if (target.Account?.Provider == MailHost.Pop3 || target.Kind == Destination.Inbox)
				return ("Inbox", "Inbox");

			if (!nodes.TryGetValue (target, out var row))
				return (target.Folder, target.Folder);

			var parts = new Stack<string> ();

			for (var node = row; node?.Parent is TreeViewItem; node = node.Parent as TreeViewItem)
				parts.Push (TextSearch.GetText (node) ?? string.Empty);

			return (FolderLabel (target), string.Join ("/", parts));
		}

		(string Name, string Path, string FullName) SearchFolderScope (Location target)
		{
			var (name, path) = SearchFolderName (target);
			var fullName = target.Account?.Provider != MailHost.Pop3 && nodes.TryGetValue (target, out var row) ? Details (row).FullName : target.Folder;

			return (name, path, fullName);
		}

		/// <summary>
		/// Resolves account and folder conditions before starting any cache or IMAP work.
		/// </summary>
		internal FolderQuery QueryForFolder (Location target, FolderQuery query)
		{
			query = query.ForAccount (target.Account);

			if (query.Plan is not { RequiresScope: true })
				return query;

			var (name, path, fullName) = SearchFolderScope (target);

			return query.WithPlan (query.Plan.ForFolder (name, path, fullName));
		}

		/// <summary>
		/// Lists each searchable mailbox once, including collapsed branches but not favorites or POP aliases.
		/// </summary>
		/// <remarks>
		/// Walk the actual parents, not display-name prefixes. A local folder can contain a hierarchy
		/// delimiter used by a different account. The submission queue is not an ordinary mailbox.
		/// </remarks>
		/// <returns>Captured mailbox locations and display paths.</returns>
		internal IEnumerable<(Location Target, string Path)> SearchFolders (Location selected, SearchArea area)
		{
			if (selected.Kind == Destination.UnifiedInbox && area.Scope != SearchScope.AllAccounts) {
				foreach (var inbox in nodes.Keys.Where (target => target.IsInboxSource))
					yield return (inbox, AccountName (inbox.Account) + DisplaySeparator + "Inbox");

				yield break;
			}

			if (area.Scope == SearchScope.CurrentFolder) {
				yield return (selected, SearchFolderName (selected).Path);
				yield break;
			}

			if (selected.Account?.Provider == MailHost.Pop3)
				selected = new Location (Destination.Inbox);

			nodes.TryGetValue (selected, out var root);

			foreach (var (target, _, _, path) in FilingDestinations ()) {
				var row = nodes[target];
				var attributes = Details (row).Attributes;
				bool descendant = false;

				for (var parent = row.Parent as TreeViewItem; parent != null; parent = parent.Parent as TreeViewItem) {
					descendant |= parent == root;

					if (parent.Tag is Location)
						attributes |= Details (parent).Attributes;
				}

				if (area.Includes (target == selected, descendant, target.Account?.Id == selected.Account?.Id, attributes))
					yield return (target, path);
			}
		}

		/// <summary>
		/// Lists folders in the selected scope that can supply results or conversation evidence.
		/// </summary>
		/// <remarks>
		/// For multi-folder conversation searches, defer folder restrictions until each condition
		/// is evaluated. An Inbox-only result can still depend on a reply in Sent.
		/// </remarks>
		internal IEnumerable<(Location Target, string Path, FolderQuery Query)> SearchFolders (Location selected, SearchArea area, FolderQuery query)
		{
			foreach (var group in SearchFolders (selected, area).GroupBy (item => item.Target.Account?.Id)) {
				var account = query.ForAccount (group.First ().Target.Account);

				if (!account.CanMatch)
					continue;

				bool combined = area.Scope != SearchScope.CurrentFolder && account.SearchesThreads;

				foreach (var (target, path) in group) {
					var remaining = combined ? account : QueryForFolder (target, account);

					if (combined && account.Plan?.RequiresScope == true)
						remaining = account with { ThreadFolder = SearchFolderScope (target) };

					if (remaining.CanMatch)
						yield return (target, path, remaining);
				}
			}
		}

		/// <summary>
		/// Separates the account heading and folder names in a display path.
		/// </summary>
		internal const string DisplaySeparator = " › ";

		/// <summary>
		/// Lists canonical filing destinations, including collapsed folders but not favorites,
		/// the submission queue, or POP aliases of the local Inbox.
		/// </summary>
		/// <returns>Each selectable mailbox's location, row key, display name and full display path.</returns>
		internal IEnumerable<(Location Target, string Key, string Name, string Path)> FilingDestinations ()
		{
			foreach (var (target, row) in nodes) {
				if (target.Kind is Destination.Outbox or Destination.UnifiedInbox || target.Account?.Provider == MailHost.Pop3 ||
					(Details (row).Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0)
					continue;

				var path = new Stack<string> ();
				for (TreeViewItem? ancestor = row; ancestor != null; ancestor = ancestor.Parent as TreeViewItem)
					path.Push (TextSearch.GetText (ancestor) ?? "");

				yield return (target, RowKey (row), TextSearch.GetText (row) ?? "", string.Join (DisplaySeparator, path));
			}
		}

		/// <summary>
		/// Builds the all-account picker using the same eligible mailbox set as the filing submenu.
		/// </summary>
		/// <param name="eligible">Locations that can accept the selected messages.</param>
		/// <returns>A detached tree containing eligible mailboxes and their ancestors. Only eligible rows carry a destination choice.</returns>
		internal TreeViewItem FilingTree (HashSet<Location> eligible)
		{
			var root = FolderNode ("All folders");
			root.ClearValue (ThemeProperty);
			root.IsExpanded = true;

			foreach (var branch in Folders.Items.Cast<TreeViewItem> ().SkipWhile (row => row != localRoot)) {
				if (FilingBranch (branch, eligible) is { } copy)
					root.Items.Add (copy);
			}

			return root;
		}

		TreeViewItem? FilingBranch (TreeViewItem row, HashSet<Location> eligible)
		{
			var copy = FolderNode (TextSearch.GetText (row) ?? "", row.Tag is Location ? Details (row).Icon : "Folder");
			copy.ClearValue (ThemeProperty);
			copy.IsExpanded = row.IsExpanded;

			if (row.Tag is Location target && eligible.Contains (target))
				copy.Tag = new MoveFolderChoice (target, false);

			foreach (TreeViewItem child in row.Items.Cast<TreeViewItem> ()) {
				if (FilingBranch (child, eligible) is { } branch)
					copy.Items.Add (branch);
			}

			return copy.Tag != null || copy.ItemCount > 0 ? copy : null;
		}

		void OpenMenu (TreeViewItem row, Button button)
		{
			var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft, FontWeight = FontWeight.Normal };
			var counts = new MenuItem { Header = Localization.Folders.LoadingCounts, IsEnabled = false };
			var target = (Location) row.Tag!;
			bool favorite = aliases.ContainsKey (target);
			var node = nodes[target];
			bool relocate = CanRelocate (node);
			var header = (DockPanel) row.Header!;

			menu.Items.Add (counts);
			menu.Items.Add (new Separator ());
			AddCommand (menu, row, "Create new subfolder", "create", OutlineIcon ("MenuCreateSubfolder"), CanHostChildren (node));
			menu.Items.Add (new Separator ());
			AddCommand (menu, row, "Rename", "rename", OutlineIcon ("MenuRename"), relocate);
			menu.Items.Add (new Separator ());
			AddCommand (menu, row, "Move", "move", OutlineIcon ("MenuMoveMail"), relocate);
			AddCommand (menu, row, "Delete", "delete", FilledIcon ("Delete"), relocate && node.ItemCount == 0);
			AddCommand (menu, row, "Empty", "empty", FilledIcon ("EmptyFolderIcon"), target.Account == null ?
				FolderEmptying.CanEmpty (Details (node).Attributes) : CanEmptyAccountFolder?.Invoke (target) == true);
			menu.Items.Add (new Separator ());
			AddCommand (menu, row, "Mark all as read", "read", OutlineIcon ("MenuMarkAllRead"), true);
			if (CanConfigureDownloads?.Invoke (target) == true)
				AddCommand (menu, row, Localization.Folders.OfflineDownloads, "downloads", FilledIcon ("ArrowSync"), true);
			menu.Items.Add (new Separator ());
			AddCommand (menu, row, favorite ? "Remove from Favorites" : "Add to Favorites", "favorite", FilledIcon (favorite ? "StarFilled" : "Star"), RowKey (node).Length != 0);
			AddCommand (menu, row, "Move up", "up", OutlineIcon ("MenuMoveUp"), CanReorder (row, -1));
			AddCommand (menu, row, "Move down", "down", OutlineIcon ("MenuMoveDown"), CanReorder (row, 1));

			button.ContextMenu = menu;
			header.Classes.Add ("menu");

			menu.Closed += (_, _) => {
				header.Classes.Remove ("menu");

				if (button.ContextMenu == menu)
					button.ContextMenu = null;
			};

			menu.Open (button);

			_ = ShowCountsAsync (counts, target);
		}

		async Task ShowCountsAsync (MenuItem header, Location target)
		{
			var request = FolderCountsRequested;

			try {
				header.Header = request == null ? Localization.Folders.CountsUnavailable : await request (target);
			} catch (Exception ex) {
				Trace.TraceWarning ("Folder counts unavailable ({0}).", ex.GetType ().Name);
				header.Header = Localization.Folders.CountsUnavailable;
			}
		}

		Path OutlineIcon (string key)
		{
			var icon = new Path {
				Data = (Geometry?) Resource (key), Width = 16, Height = 16, StrokeThickness = 1.2,
				StrokeJoin = PenLineJoin.Round, StrokeLineCap = PenLineCap.Round
			};

			icon.Bind (Shape.StrokeProperty, CompiledBinding.Create ((MenuItem item) => item.Foreground,
				source: new RelativeSource (RelativeSourceMode.FindAncestor) { AncestorType = typeof (MenuItem) }));

			return icon;
		}

		PathIcon FilledIcon (string key)
		{
			return new PathIcon { Data = (Geometry?) Resource (key), Width = 16, Height = 16 };
		}

		void AddCommand (ContextMenu menu, TreeViewItem row, string label, string command, Control icon, bool enabled)
		{
			var item = new MenuItem { Header = label, IsEnabled = enabled, Icon = icon };

			item.Click += (_, _) => {
				if (!IsCurrentRow (row))
					return;

				var target = (Location) row.Tag!;
				switch (command) {
				case "favorite": ToggleFavorite (target); break;
				case "up": Reorder (row, -1); break;
				case "down": Reorder (row, 1); break;
				case "rename":
					// Let the menu restore focus before the inline editor takes it.
					Dispatcher.UIThread.Post (() => BeginRename (row));
					break;
				default: FolderAction?.Invoke (target, command, ""); break;
				}
			};

			menu.Items.Add (item);
		}

		void AddAlias (Location target)
		{
			var node = nodes[target];
			var details = Details (node);
			var path = new Stack<string> ();

			for (TreeViewItem? current = node; current != null; current = current.Parent as TreeViewItem)
				path.Push (TextSearch.GetText (current) ?? "");

			var alias = FolderNode (TextSearch.GetText (node) ?? "", details.Icon);

			ToolTip.SetTip (alias, string.Join (" › ", path));

			ConfigureMailbox (alias, target, RowKey (node), details, Unread (node));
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
		/// <param name="visible">True to show Favorites; false to hide it and transfer any selected shortcut to its canonical row.</param>
		internal void SetFavoritesVisible (bool visible)
		{
			if (favoritesRoot == null)
				return;

			if (!visible && Folders.SelectedItem is TreeViewItem { Tag: Location target } selected && selected.Parent == favoritesRoot)
				SelectCanonicalRow (nodes[target]);

			favoritesRoot.IsVisible = visible;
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
			return nodes.TryGetValue (target, out var node) && RowKey (node).Length != 0 ? aliases.ContainsKey (target) : null;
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
			if (!nodes.TryGetValue (target, out var node) || RowKey (node).Length == 0)
				return;

			var keys = new List<string> (favoriteKeys);
			bool remove = aliases.TryGetValue (target, out var alias);

			if (remove)
				keys.RemoveAll (key => key == RowKey (node));
			else
				keys.Add (RowKey (node));

			if (!SavePreference (FavoritesSetting, keys))
				return;

			favoriteKeys = keys;

			if (remove) {
				if (Folders.SelectedItem == alias)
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
				// The caller rolls back synchronously; the error is reported without waiting for it to be dismissed.
				_ = MessageBox.ShowAsync (TopLevel.GetTopLevel (this) as Window, ex.Message, Localization.Folders.CannotSaveFolderPreferences,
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
		/// Orders existing account branches without rebuilding their mailboxes or navigating away from the selection.
		/// </summary>
		/// <param name="accounts">Displayed accounts in their saved order, following the fixed Local Folders group.</param>
		internal void SetAccountOrder (IReadOnlyList<MailAccount> accounts)
		{
			var selected = Folders.SelectedItem as TreeViewItem;
			int start = Folders.Items.IndexOf (localRoot) + 1;
			bool previous = rebuilding;

			rebuilding = true;

			try {
				for (int i = 0; i < accounts.Count; i++) {
					var root = roots[accounts[i].Id];

					if (Folders.Items[start + i] != root) {
						Folders.Items.Remove (root);
						Folders.Items.Insert (start + i, root);
					}
				}

				if (selected != null)
					Reselect (selected);
			} finally {
				rebuilding = previous;
			}
		}

		/// <summary>
		/// Reorders siblings in place, keeping account groups, favorite shortcuts, and the active mailbox unchanged.
		/// </summary>
		/// <param name="alphabetical">True to sort by name; false to use the saved sibling order where available.</param>
		internal void SetAlphabeticalOrder (bool alphabetical)
		{
			if (alphabeticalOrder == alphabetical)
				return;

			alphabeticalOrder = alphabetical;

			var selected = Folders.SelectedItem as TreeViewItem;
			bool previous = rebuilding;
			rebuilding = true;

			try {
				foreach (TreeViewItem root in Folders.Items.Cast<TreeViewItem> ()) {
					if (root != favoritesRoot && root != smartRoot)
						SortBranch (root);
				}

				if (selected != null)
					Reselect (selected);
			} finally {
				rebuilding = previous;
			}
		}

		void SortBranch (TreeViewItem parent)
		{
			var children = parent.Items.Cast<TreeViewItem> ().ToArray ();
			var custom = siblingOrder.GetValueOrDefault (RowKey (parent));
			var ordered = alphabeticalOrder ? children.OrderBy (row => TextSearch.GetText (row) ?? "", StringComparer.CurrentCultureIgnoreCase) :
				children.OrderBy (row => custom == null ? int.MaxValue : Rank (custom, RowKey (row)));
			var sorted = ordered.ThenBy (row => row.GetValue (InsertionOrderProperty)).ToArray ();

			if (!children.SequenceEqual (sorted)) {
				ClearRows (parent);

				foreach (var row in sorted)
					parent.Items.Add (row);
			}

			foreach (var child in children) {
				if (child.ItemCount > 0)
					SortBranch (child);
			}
		}

		void InsertOrdered (TreeViewItem parent, TreeViewItem node)
		{
			node.SetValue (InsertionOrderProperty, insertionOrder++);
			IList<string>? order = parent == favoritesRoot ? favoriteKeys : siblingOrder.GetValueOrDefault (RowKey (parent));
			int rank = order == null ? int.MaxValue : Rank (order, RowKey (node));
			bool alphabetical = alphabeticalOrder && parent != favoritesRoot;

			if (alphabetical || (order != null && rank != int.MaxValue)) {
				int low = 0, high = parent.Items.Count;

				while (low < high) {
					int mid = low + (high - low) / 2;

					var sibling = (TreeViewItem) parent.Items[mid]!;
					int comparison = alphabetical ? StringComparer.CurrentCultureIgnoreCase.Compare (TextSearch.GetText (sibling), TextSearch.GetText (node)) :
						Rank (order!, RowKey (sibling)).CompareTo (rank);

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
			if (RowKey (row).Length == 0 || row.Parent is not TreeViewItem parent || (alphabeticalOrder && parent != favoritesRoot))
				return false;

			int next = parent.Items.IndexOf (row) + step;

			return next >= 0 && next < parent.Items.Count;
		}

		void Reorder (TreeViewItem row, int step)
		{
			if (!CanReorder (row, step))
				return;

			var parent = (TreeViewItem) row.Parent!;
			int index = parent.Items.IndexOf (row), next = index + step;
			string neighbor = RowKey ((TreeViewItem) parent.Items[next]!);

			if (parent == favoritesRoot) {
				var keys = new List<string> (favoriteKeys);

				keys.Remove (RowKey (row));
				keys.Insert (keys.IndexOf (neighbor) + (step > 0 ? 1 : 0), RowKey (row));

				if (!SavePreference (FavoritesSetting, keys))
					return;

				favoriteKeys = keys;
			} else {
				var order = new Dictionary<string, string[]> (siblingOrder);
				var keys = parent.Items.Cast<TreeViewItem> ().Select (RowKey).ToList ();

				keys.RemoveAt (index);
				keys.Insert (next, RowKey (row));
				order[RowKey (parent)] = keys.ToArray ();

				if (!SavePreference (OrderSetting, order))
					return;

				siblingOrder = order;
			}

			var selected = Folders.SelectedItem as TreeViewItem;
			rebuilding = true;

			try {
				parent.Items.RemoveAt (index);
				parent.Items.Insert (next, row);

				if (selected != null)
					Reselect (selected);
			} finally {
				rebuilding = false;
			}
		}

		/// <summary>
		/// Restores a selection after its row was detached and reinserted.
		/// </summary>
		/// <remarks>
		/// Reinserting a row can leave its selected state out of step with the tree, so both are set again.
		/// </remarks>
		void Reselect (TreeViewItem selected)
		{
			if (Folders.SelectedItem != selected)
				SelectRow (selected);
			else
				selected.IsSelected = true;
		}

		/// <summary>
		/// Removes rows one at a time so each one leaves the logical tree.
		/// </summary>
		/// <remarks>
		/// Individual removals detach each row from its parent, which the ancestor walks in this type rely on.
		/// </remarks>
		static void ClearRows (ItemsControl parent)
		{
			for (int i = parent.Items.Count - 1; i >= 0; i--)
				parent.Items.RemoveAt (i);
		}
	}
}
