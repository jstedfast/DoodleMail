// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Distinguishes local archive destinations from account mailboxes in the folder tree.
	/// </summary>
	/// <remarks>
	/// The kind describes the navigation target, not the storage mechanism. A POP account row
	/// can lead to locally stored mail, and a favorite keeps the kind of its canonical row.
	/// </remarks>
	internal enum Destination
	{
		/// <summary>
		/// The local inbox.
		/// </summary>
		Inbox,

		/// <summary>
		/// The queue of messages awaiting submission.
		/// </summary>
		Outbox,

		/// <summary>
		/// An account's mailbox, including locally downloaded POP mail.
		/// </summary>
		Account,

		/// <summary>
		/// A local folder addressed by its store identifier.
		/// </summary>
		Local,

		/// <summary>
		/// A view over the local Inbox and each IMAP Inbox, never a filing destination.
		/// </summary>
		UnifiedInbox
	}

	/// <summary>
	/// Identifies a selectable folder independently of its tree node or display label.
	/// </summary>
	/// <remarks>
	/// The destination kind determines which identifier matters: a local folder ID for archive entries or an account and server folder name for a remote mailbox.
	/// </remarks>
	/// <param name="Kind">The destination category.</param>
	/// <param name="Account">Owning account for an account mailbox; otherwise null.</param>
	/// <param name="Folder">Account mailbox path (default INBOX) or the local folder name.</param>
	/// <param name="LocalId">Store identifier for a local folder.</param>
	internal sealed record Location (Destination Kind, MailAccount? Account = null, string Folder = "INBOX", long LocalId = LocalMailbox.Inbox)
	{
		/// <summary>
		/// Gets whether this row contributes a distinct Inbox. POP downloads share the local Inbox.
		/// </summary>
		internal bool IsInboxSource => Kind == Destination.Inbox ||
			Kind == Destination.Account && Account is { Provider: not MailHost.Pop3 } && Folder == "INBOX";
	}

	/// <summary>
	/// Displays accounts and folders and tracks the selected destination.
	/// </summary>
	/// <remarks>
	/// Account nodes carry mailbox paths and local nodes carry store identifiers, so navigation
	/// does not depend on the label shown in the tree.
	/// </remarks>
	public partial class FolderTreeView : UserControl
	{
		/// <summary>
		/// Raised when the user requests a new folder from the Local Folders heading.
		/// </summary>
		internal event Action? NewLocalFolderRequested;

		/// <summary>
		/// Creates the folder tree before account and folder nodes are populated.
		/// </summary>
		/// <remarks>
		/// Call Populate before querying the local root or selecting a folder.
		/// </remarks>
		public FolderTreeView () : this (Preferences.User)
		{
		}

		/// <summary>
		/// Creates the tree with an explicit settings store for favorites and sibling order.
		/// </summary>
		/// <remarks>
		/// Reads only display preferences; mailbox hierarchy and counts must be supplied separately.
		/// </remarks>
		/// <param name="preferences">The preferences instance to use throughout this tree's lifetime.</param>
		internal FolderTreeView (Preferences preferences)
		{
			this.preferences = preferences;
			favoriteKeys = preferences.Get<List<string>> (FavoritesSetting) ?? [];
			siblingOrder = preferences.Get<Dictionary<string, string[]>> (OrderSetting) ?? [];
			alphabeticalOrder = preferences.SortFoldersAlphabetically;

			InitializeComponent ();
			EnableFolderDragging ();
			Folders.AddHandler (KeyDownEvent, OnRenameShortcut, RoutingStrategies.Tunnel);

			// Pointer presses also give rows keyboard focus. Reveal keyboard affordances only after keyboard input.
			Folders.AddHandler (InputElement.PointerPressedEvent, (_, _) => Folders.Classes.Set ("keyboard", false), RoutingStrategies.Tunnel);
			Folders.AddHandler (InputElement.KeyDownEvent, (_, _) => Folders.Classes.Set ("keyboard", true), RoutingStrategies.Tunnel);
			Folders.AddHandler (InputElement.GotFocusEvent, OnFoldersGotFocus, RoutingStrategies.Bubble);
			Folders.AddHandler (ScrollViewer.ScrollChangedEvent, (_, e) => UpdateScrollGutter (e.Source as ScrollViewer));
		}

		/// <summary>
		/// Reserves room for the overlay scrollbar in every row while the tree is taller than its viewport.
		/// </summary>
		/// <remarks>
		/// Avalonia's Fluent scrollbar floats over the content, so without the gutter it covers unread counts and
		/// the folder actions button. Extent and viewport changes both raise <c>ScrollChanged</c>.
		/// </remarks>
		void UpdateScrollGutter (ScrollViewer? scroll)
		{
			if (scroll != null)
				Folders.Classes.Set ("scrollable", scroll.Extent.Height > scroll.Viewport.Height + 0.5);
		}

		/// <summary>
		/// Notifies the host when the selected tree item changes.
		/// </summary>
		/// <remarks>
		/// Grouping nodes carry no destination, and rebuilding account branches suppresses selection notifications.
		/// </remarks>
		internal event Action<Location?>? FolderSelected;

		/// <summary>
		/// Notifies the host when a tracked branch opens or closes.
		/// </summary>
		/// <remarks>
		/// The arguments identify the saved expansion key and the new expanded state.
		/// </remarks>
		internal event Action<string, bool>? ExpansionChanged;

		/// <summary>
		/// Gets the expansion state of the local folder group.
		/// </summary>
		/// <remarks>
		/// Read this after the local root has been populated.
		/// </remarks>
		/// <value>True when the local group is open.</value>
		internal bool LocalExpanded {
			get {
				return localRoot.IsExpanded;
			}
		}

		/// <summary>
		/// Checks whether the account's root is open.
		/// </summary>
		/// <remarks>
		/// The account must be present in the populated tree.
		/// </remarks>
		/// <param name="id">Identifier of the account root.</param>
		/// <returns>True if the root is expanded.</returns>
		/// <exception cref="KeyNotFoundException">
		/// No root exists for the supplied account.
		/// </exception>
		internal bool AccountExpanded (Guid id)
		{
			return roots[id].IsExpanded;
		}

		/// <summary>
		/// Selects a destination in the folder tree.
		/// </summary>
		/// <remarks>
		/// Its ancestor branches are expanded so the selection is visible.
		/// </remarks>
		/// <param name="target">Destination already present in the tree.</param>
		/// <exception cref="KeyNotFoundException">
		/// The destination has no registered node.
		/// </exception>
		internal void Select (Location target)
		{
			SelectRow (nodes[target]);
		}

		void OnFoldersGotFocus (object? sender, FocusChangedEventArgs e)
		{
			Folders.Classes.Set ("keyboard", e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional);
		}

		void SelectRow (TreeViewItem node)
		{
			for (var parent = node.Parent as TreeViewItem; parent != null; parent = parent.Parent as TreeViewItem)
				parent.IsExpanded = true;

			// Realizing a newly populated branch can clear a selection made before layout.
			if (!node.IsLoaded)
				Folders.UpdateLayout ();

			Folders.SelectedItem = node;
			node.IsSelected = true;
		}

		/// <summary>
		/// Gets the stable expansion, favorite, and ordering key of a tree row.
		/// </summary>
		/// <remarks>
		/// The key lives in an attached property. Structural rows without a persistent identity use an empty key.
		/// </remarks>
		/// <param name="row">A row created by this tree.</param>
		/// <returns>The row key, or an empty string.</returns>
		static string RowKey (TreeViewItem row)
		{
			return row.GetValue (RowKeyProperty);
		}

		static void SetRowKey (TreeViewItem row, string key)
		{
			row.SetValue (RowKeyProperty, key);
		}

		/// <summary>
		/// Checks whether the current hierarchy has a selectable row for a destination.
		/// </summary>
		/// <remarks>
		/// Favorites resolve to the same location as their canonical mailbox.
		/// </remarks>
		/// <param name="target">Destination to look up after refreshing the tree.</param>
		/// <returns>True if the destination can be selected.</returns>
		internal bool ContainsLocation (Location target)
		{
			return nodes.ContainsKey (target);
		}

		/// <summary>
		/// Gets the stable folder or account identity for a saved search.
		/// </summary>
		internal string SearchAnchor (Location target, SearchArea area)
		{
			if (target.Kind == Destination.UnifiedInbox && area.Scope != SearchScope.AllAccounts)
				return "unifiedInbox";

			return area.Anchor (target.Account, target.Folder, RowKey (nodes[target]));
		}

		/// <summary>
		/// Finds a live destination for a saved search, or null if its original mailbox or account is unavailable.
		/// </summary>
		/// <remarks>
		/// Prefer the current row when it represents the same scope. Never substitute a similarly named mailbox.
		/// </remarks>
		internal Location? SearchTarget (SavedSearch search, Location? current)
		{
			if (current != null && nodes.ContainsKey (current) && SearchAnchor (current, search.Area) == search.Anchor)
				return current;

			return nodes.Keys.FirstOrDefault (target => SearchAnchor (target, search.Area) == search.Anchor);
		}

		/// <summary>
		/// Selects a pinned search or its real mailbox without starting an unfiltered folder load.
		/// </summary>
		internal void SelectSearchTarget (Location target, SavedSearch? saved = null)
		{
			if (saved != null && smartRows.TryGetValue (saved, out var row)) {
				// A shortcut may arrive before a rebuilt branch has realized its selected mailbox.
				if (Folders.SelectedItem is TreeViewItem { IsLoaded: false })
					Folders.UpdateLayout ();

				smartTarget = target;
				SelectCanonicalRow (row);
			} else if (SelectedSmartFolder != null || SelectedLocation != target) {
				SelectCanonicalRow (nodes[target]);
			}
		}

		/// <summary>
		/// Gets the displayed leaf name of a mailbox without its unread badge.
		/// </summary>
		/// <remarks>
		/// Reads the in-memory canonical row, including when its favorite alias is selected.
		/// </remarks>
		/// <param name="target">A destination present in the tree.</param>
		/// <returns>The leaf label without parent path components.</returns>
		/// <exception cref="KeyNotFoundException">
		/// The mailbox has no registered row.
		/// </exception>
		internal string FolderLabel (Location target)
		{
			return TextSearch.GetText (nodes[target]) ?? "";
		}

		/// <summary>
		/// Gets the destination represented by the selected node.
		/// </summary>
		/// <remarks>
		/// A smart folder keeps its resolved mailbox for message operations. Account groups
		/// and other structural nodes are not selectable mailbox destinations.
		/// </remarks>
		/// <value>The selected location, or null if the selection has no destination.</value>
		internal Location? SelectedLocation {
			get {
				return SelectedSmartFolder != null ? smartTarget : (Folders.SelectedItem as TreeViewItem)?.Tag as Location;
			}
		}

		/// <summary>
		/// Enumerates IMAP destinations shown under expanded branches.
		/// </summary>
		/// <remarks>
		/// Collapsed descendants and POP download folders are excluded.
		/// </remarks>
		/// <value>The visible account mailbox locations.</value>
		internal IEnumerable<Location> VisibleFolders {
			get {
				return Folders.Items.Cast<TreeViewItem> ().SelectMany (VisibleImapFolders).Distinct ();
			}
		}

		void OnFolderSelected (object? sender, SelectionChangedEventArgs e)
		{
			if (rebuilding || Folders.SelectedItem is not TreeViewItem node)
				return;

			if (node.Tag is SavedSearch saved)
				SmartFolderSelected?.Invoke (saved);
			else
				FolderSelected?.Invoke (node.Tag as Location);
		}

		/// <summary>
		/// Updates the unread badge for one destination.
		/// </summary>
		/// <remarks>
		/// Unknown destinations are ignored; a zero count removes the badge.
		/// </remarks>
		/// <param name="target">Destination whose badge should change.</param>
		/// <param name="count">Unread messages at the destination.</param>
		internal void SetUnread (Location target, int count)
		{
			if (nodes.TryGetValue (target, out var node) && Unread (node) != count) {
				ShowUnread (node, TextSearch.GetText (node) ?? string.Empty, count);

				if (target.IsInboxSource)
					UpdateUnifiedUnread ();

				MailboxUnreadChanged?.Invoke ();
			}

			if (aliases.TryGetValue (target, out var alias))
				ShowUnread (alias, TextSearch.GetText (alias) ?? string.Empty, count);
		}

		static IEnumerable<Location> VisibleImapFolders (TreeViewItem parent)
		{
			if (!parent.IsExpanded)
				yield break;

			foreach (TreeViewItem child in parent.Items.Cast<TreeViewItem> ()) {
				if (child.Tag is Location { Account.Provider: not MailHost.Pop3 } location)
					yield return location;

				foreach (var descendant in VisibleImapFolders (child))
					yield return descendant;
			}
		}

		readonly Dictionary<Guid, (string Name, Guid Key, char Separator, FolderAttributes Attributes)[]> snapshots = new Dictionary<Guid, (string, Guid, char, FolderAttributes)[]> ();
		readonly Dictionary<Guid, TreeViewItem> roots = new Dictionary<Guid, TreeViewItem> ();
		Dictionary<string, bool> expansion = new Dictionary<string, bool> ();

		/// <summary>
		/// Looks up the attributes reported for an account mailbox in the tree.
		/// </summary>
		/// <remarks>
		/// Uses only cached row metadata, including the reserved IMAP Inbox and POP download roles.
		/// </remarks>
		/// <param name="target">The mailbox to look up.</param>
		/// <returns>The discovered attributes, or no attributes if the mailbox is unknown.</returns>
		internal FolderAttributes AccountFolderAttributes (Location target)
		{
			return target.Account != null && nodes.TryGetValue (target, out var node) ?
				Details (node).Attributes : FolderAttributes.None;
		}

		readonly Dictionary<Location, TreeViewItem> nodes = new Dictionary<Location, TreeViewItem> ();
		readonly Dictionary<long, TreeViewItem> localNodes = new Dictionary<long, TreeViewItem> ();
		TreeViewItem unifiedInbox = null!;
		bool rebuilding;

		void UpdateUnifiedUnread ()
		{
			var inboxes = nodes.Where (pair => pair.Key.IsInboxSource);

			ShowUnread (unifiedInbox, "Unified Inbox", inboxes.Sum (pair => Unread (pair.Value)));
		}

		static string FolderIcon (FolderAttributes attributes)
		{
			return attributes switch {
				_ when attributes.HasFlag (FolderAttributes.Inbox) => "Inbox",
				_ when attributes.HasFlag (FolderAttributes.Drafts) => "Drafts",
				_ when attributes.HasFlag (FolderAttributes.Sent) => "Sent",
				_ when attributes.HasFlag (FolderAttributes.Archive) => "Archive",
				_ when attributes.HasFlag (FolderAttributes.Junk) => "Junk",
				_ when attributes.HasFlag (FolderAttributes.Trash) => "Trash",
				_ when attributes.HasFlag (FolderAttributes.Flagged) => "Star",
				_ when attributes.HasFlag (FolderAttributes.Important) => "Flag",
				_ when attributes.HasFlag (FolderAttributes.All) => "All",
				_ => "Folder"
			};
		}

		object? Resource (string key)
		{
			return Resources.TryGetResource (key, ActualThemeVariant, out var value) ? value : App.Current.Resource (key);
		}

		TreeViewItem FolderNode (string name, string iconKey = "Folder", bool boldLabel = false)
		{
			var header = new DockPanel { Background = Brushes.Transparent };
			var outline = (Geometry?) Resource (iconKey);
			var filled = (Geometry?) Resource (iconKey + "Filled") ?? outline;
			var icon = new Avalonia.Controls.Shapes.Path {
				Data = outline,
				Width = 16,
				Height = 16,
				Margin = new Thickness (3, 2, 7, 2),
				VerticalAlignment = VerticalAlignment.Center
			};

			header.Classes.Add ("FolderHeader");
			icon.Bind (Shape.FillProperty, icon.GetResourceObservable ("TextFillColorPrimaryBrush"));
			DockPanel.SetDock (icon, Dock.Left);
			header.Children.Add (icon);

			var label = new TextBlock {
				Text = name,
				VerticalAlignment = VerticalAlignment.Center,
				TextTrimming = TextTrimming.CharacterEllipsis
			};

			if (boldLabel)
				label.Classes.Add ("Heading");

			header.Children.Add (label);

			var node = new TreeViewItem { Header = header, Theme = (ControlTheme?) Resource ("FolderTreeItem") };

			// The selected row shows the filled glyph and a bold label, also in the detached picker copies.
			node.PropertyChanged += (_, e) => {
				if (e.Property != TreeViewItem.IsSelectedProperty)
					return;

				icon.Data = node.IsSelected ? filled : outline;
				UpdateLabelWeight (node);
			};

			AutomationProperties.SetName (node, name);
			TextSearch.SetText (node, name);
			UpdateLabelWeight (node);

			return node;
		}

		static TextBlock Label (TreeViewItem node)
		{
			var header = (DockPanel) node.Header!;

			return header.Children.OfType<TextBlock> ().Single ();
		}

		static int Unread (TreeViewItem node)
		{
			return Label (node).Tag as int? ?? 0;
		}

		static void UpdateLabelWeight (TreeViewItem node)
		{
			var label = Label (node);

			label.FontWeight = label.Classes.Contains ("Heading") || node.IsSelected || Unread (node) > 0 ? FontWeight.Bold : FontWeight.Normal;
		}

		static void ShowUnread (TreeViewItem node, string name, int count, bool partial = false)
		{
			var header = (DockPanel) node.Header!;
			var text = Label (node);

			text.Tag = Math.Max (count, 0);
			UpdateLabelWeight (node);

			if (header.Children.OfType<Grid> ().FirstOrDefault () is { } actions) {
				var badge = (TextBlock) actions.Children[0];
				var button = (Button) actions.Children[1];

				badge.Text = partial ? (count > 0 ? $"{count:N0}+" : "?") : count > 0 ? count.ToString ("N0") : "";
				badge.IsVisible = count > 0 || partial;
				AutomationProperties.SetName (button, string.Format (Localization.Folders.ActionsFor, name));
			}

			var description = count > 0 ? $"{name}, {count:N0} unread" : name;

			AutomationProperties.SetName (node, partial ? string.Format (Localization.Folders.IncompleteCount, description) : description);
		}

		TreeViewItem AddNode (TreeViewItem parent, string name, Location value, string key, string iconKey,
			FolderAttributes attributes, int unread = 0, char separator = '/', string? fullName = null)
		{
			var node = FolderNode (name, iconKey);

			ConfigureMailbox (node, value, key, new MailboxDetails (iconKey, attributes, separator, fullName ?? value.Folder), unread);
			InsertOrdered (parent, node);
			nodes.Add (value, node);

			if (key.Length != 0 && favoriteKeys.Contains (key))
				AddAlias (value);

			return node;
		}

		/// <summary>
		/// Gets the account heading shared by the folder tree and search filters.
		/// </summary>
		/// <param name="account">The account, or null for the local archive.</param>
		internal static string AccountName (MailAccount? account)
		{
			if (account == null)
				return "Local Folders";

			return string.IsNullOrWhiteSpace (account.Description) ? account.EmailAddress ?? account.Login : account.Description.Trim ();
		}

		/// <summary>
		/// Rebuilds the local folder and account roots.
		/// </summary>
		/// <remarks>
		/// Parents are inserted before their children; IMAP branches are filled separately from server snapshots.
		/// </remarks>
		/// <param name="accounts">Accounts to display in order.</param>
		/// <param name="localFolders">The complete snapshot of stored local folders.</param>
		/// <param name="saved">Expansion settings keyed by node identity.</param>
		/// <param name="unreadCounts">Local unread totals keyed by archive ID. Missing totals start at zero.</param>
		internal void Populate (List<MailAccount> accounts, IReadOnlyList<LocalFolder> localFolders, Dictionary<string, bool> saved,
			IReadOnlyDictionary<long, int>? unreadCounts = null)
		{
			expansion = saved;
			ClearRows (Folders);
			Folders.SelectedItem = null;
			nodes.Clear ();
			aliases.Clear ();
			localNodes.Clear ();
			roots.Clear ();
			snapshots.Clear ();
			var unified = new Location (Destination.UnifiedInbox);

			unifiedInbox = FolderNode ("Unified Inbox", "Inbox", boldLabel: true);
			unifiedInbox.Tag = unified;
			AddRowActions (unifiedInbox, 0).IsVisible = false;
			nodes.Add (unified, unifiedInbox);
			Folders.Items.Add (unifiedInbox);
			favoritesRoot = FolderNode ("Favorites", "Star", boldLabel: true);
			favoritesRoot.IsVisible = preferences.ShowFavorites;
			RememberExpansion (favoritesRoot, "favorites", true);
			Folders.Items.Add (favoritesRoot);
			smartRows.Clear ();
			smartTarget = null;
			smartRoot = FolderNode ("Smart Folders", "Folder", boldLabel: true);
			smartRoot.IsVisible = false;
			RememberExpansion (smartRoot, "smartFolders", true);
			Folders.Items.Add (smartRoot);
			localRoot = FolderNode (AccountName (null));

			if (NewLocalFolderRequested != null && localRoot.Header is Control header) {
				var create = new MenuItem { Header = Localization.Folders.NewLocalFolderLabel };
				create.Click += (_, _) => NewLocalFolderRequested?.Invoke ();
				header.ContextMenu = new ContextMenu { Items = { create } };
			}

			RememberExpansion (localRoot, "local", true);
			Folders.Items.Add (localRoot);

			foreach (var folder in FolderActions.ParentsFirst (localFolders))
				AddLocalFolder (folder, unreadCounts?.GetValueOrDefault (folder.Id) ?? 0);

			UpdateUnifiedUnread ();

			foreach (var account in accounts) {
				var group = FolderNode (AccountName (account), "Person", boldLabel: true);

				ToolTip.SetTip (group, account.Label);
				RememberExpansion (group, account.Id.ToString ("N"), true);
				Folders.Items.Add (group);
				roots.Add (account.Id, group);

				if (account.Provider == MailHost.Pop3) {
					AddNode (group, "Inbox (local downloads)", new Location (Destination.Account, account),
						$"{account.Id:N}/pop", "Inbox", FolderAttributes.Inbox);
				}
			}
		}

		/// <summary>
		/// Adds a local folder below its registered parent.
		/// </summary>
		/// <remarks>
		/// Inbox and Outbox use dedicated destinations rather than ordinary local-folder navigation.
		/// </remarks>
		/// <param name="folder">Stored folder with its ID, parent, and attributes.</param>
		/// <param name="unread">Snapshot of the unread total, or zero for a newly created folder.</param>
		/// <exception cref="KeyNotFoundException">
		/// The specified parent has not been added.
		/// </exception>
		internal void AddLocalFolder (LocalFolder folder, int unread = 0)
		{
			var parent = folder.ParentId is long id ? localNodes[id] : localRoot;
			Location target;

			switch (folder.Id) {
			case LocalMailbox.Inbox:
				target = new Location (Destination.Inbox);
				break;
			case LocalMailbox.Outbox:
				target = new Location (Destination.Outbox);
				break;
			default:
				target = new Location (Destination.Local, Folder: folder.Name, LocalId: folder.Id);
				break;
			}

			var key = FormattableString.Invariant ($"local/{folder.Id}");
			var node = AddNode (parent, folder.Id == LocalMailbox.Inbox ? "Inbox" : folder.Name, target, key,
				folder.Id == LocalMailbox.Outbox ? "Outbox" : FolderIcon (folder.Attributes), folder.Attributes, unread, fullName: folder.FullName);

			localNodes.Add (folder.Id, node);
			RememberExpansion (node, key);
		}

		void RememberExpansion (TreeViewItem node, string key, bool initial = false)
		{
			SetRowKey (node, key);
			node.IsExpanded = expansion.GetValueOrDefault (key, initial);

			node.PropertyChanged += (_, e) => {
				if (e.Property != TreeViewItem.IsExpandedProperty)
					return;

				expansion[key] = node.IsExpanded;
				ExpansionChanged?.Invoke (key, node.IsExpanded);
			};
		}

		/// <summary>
		/// Refreshes an account's IMAP hierarchy and unread badges.
		/// </summary>
		/// <remarks>
		/// An unchanged hierarchy only needs new counts. When rebuilding, the previous selection is restored if its mailbox still exists.
		/// </remarks>
		/// <param name="account">Account whose root has already been populated.</param>
		/// <param name="entries">Mailbox snapshot with paths, separators, and attributes.</param>
		/// <param name="counts">Unread totals keyed by mailbox path.</param>
		/// <exception cref="KeyNotFoundException">
		/// The account root is missing when a branch rebuild is required.
		/// </exception>
		internal void UpdateBranches (MailAccount account, OfflineImapFolder[] entries, Dictionary<string, int> counts)
		{
			var stamp = entries.Select (f => (f.FullName, f.Key, f.DirectorySeparator, f.Attributes)).ToArray ();

			UpdateBranches (account, stamp, counts, true);
		}

		/// <summary>
		/// Displays a replica hierarchy using its stable folder keys for expansion and selection.
		/// Unread badges describe whole mailboxes, not the current list filter.
		/// </summary>
		internal void UpdateBranches (MailAccount account, IReadOnlyList<ImapFolderInfo> entries)
		{
			var stamp = entries.Select (f => (f.FullName, f.Key, f.DirectorySeparator, f.Attributes)).ToArray ();
			var counts = entries.Where (f => f.Unread.HasValue).ToDictionary (f => f.FullName, f => f.Unread.GetValueOrDefault (), StringComparer.Ordinal);

			UpdateBranches (account, stamp, counts, true);
		}

		/// <summary>
		/// Shows a server-confirmed IMAP move without waiting for offline folder discovery.
		/// </summary>
		/// <remarks>
		/// Keeps the displayed keys and unread counts for the moved subtree. The host resumes navigation
		/// against the new path after refreshing the cache; an unrelated selection is left alone.
		/// </remarks>
		/// <param name="source">Original account mailbox.</param>
		/// <param name="destination">Full mailbox name returned by the successful rename.</param>
		internal void ShowMovedBranch (Location source, string destination)
		{
			var account = source.Account!;
			var entries = snapshots[account.Id].ToArray ();
			var counts = new Dictionary<string, int> (StringComparer.Ordinal);
			char separator = Details (nodes[source]).Separator;
			string prefix = source.Folder + separator;

			for (int i = 0; i < entries.Length; i++) {
				string name = entries[i].Name;
				var target = source with { Folder = name };

				if (name == source.Folder || (separator != '\0' && name.StartsWith (prefix, StringComparison.Ordinal)))
					entries[i].Name = destination + name.Substring (source.Folder.Length);

				if (nodes.TryGetValue (target, out var row))
					counts[entries[i].Name] = Unread (row);
			}

			UpdateBranches (account, entries, counts, false);

			var moved = nodes[source with { Folder = destination }];

			for (var ancestor = moved.Parent as TreeViewItem; ancestor != null; ancestor = ancestor.Parent as TreeViewItem)
				ancestor.IsExpanded = true;
		}

		void UpdateBranches (MailAccount account, (string Name, Guid Key, char Separator, FolderAttributes Attributes)[] stamp,
			Dictionary<string, int> counts, bool notify)
		{
			var previous = Folders.SelectedItem as TreeViewItem;
			var location = previous?.Tag as Location;
			bool wasAlias = previous?.Parent == favoritesRoot;

			if (snapshots.TryGetValue (account.Id, out var old) && old.SequenceEqual (stamp)) {
				foreach (var pair in nodes.Where (p => p.Key.Account?.Id == account.Id))
					SetUnread (pair.Key, counts.GetValueOrDefault (pair.Key.Folder));

				return;
			}

			snapshots[account.Id] = stamp;
			var root = roots[account.Id];
			rebuilding = true;

			try {
				ClearRows (root);

				foreach (var key in nodes.Keys.Where (k => k.Account?.Id == account.Id).ToArray ()) {
					if (aliases.Remove (key, out var alias))
						favoritesRoot.Items.Remove (alias);
					nodes.Remove (key);
				}

				// Removing a nested row doesn't clear the tree's selection, so drop a selection that left the tree.
				if (previous != null && previous.FindLogicalAncestorOfType<TreeView> () == null)
					Folders.SelectedItem = null;

				var paths = new Dictionary<string, TreeViewItem> (StringComparer.Ordinal);

				foreach (var folder in stamp.Where (f => f.Name.Length > 0 && !f.Attributes.HasFlag (FolderAttributes.NonExistent)).OrderBy (f => f.Name, StringComparer.Ordinal)) {
					var parts = folder.Separator == '\0' ? [folder.Name] : folder.Name.Split (folder.Separator);
					var parent = root;
					string path = "";

					for (int i = 0; i < parts.Length; i++) {
						path = i == 0 ? parts[i] : path + folder.Separator + parts[i];

						if (!paths.TryGetValue (path, out var node)) {
							bool leaf = i == parts.Length - 1;
							bool inbox = path.Equals ("INBOX", StringComparison.OrdinalIgnoreCase);
							var label = inbox ? "Inbox" : parts[i];
							var key = $"{account.Id:N}/{(leaf ? folder.Key.ToString ("N") : "path:" + path)}";

							if (leaf && (folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0) {
								var target = new Location (Destination.Account, account, inbox ? "INBOX" : path);
								var attributes = inbox ? folder.Attributes | FolderAttributes.Inbox : folder.Attributes;

								node = AddNode (parent, label, target, key, FolderIcon (attributes), attributes,
									counts.GetValueOrDefault (target.Folder), folder.Separator);
							} else {
								node = FolderNode (label);
								SetRowKey (node, key);
								InsertOrdered (parent, node);
							}

							RememberExpansion (node, key);
							paths.Add (path, node);
						}

						parent = node;
					}
				}

				if (stamp.Length == 0) {
					AddNode (root, "Inbox", new Location (Destination.Account, account), string.Empty, "Inbox", FolderAttributes.Inbox,
						counts.GetValueOrDefault ("INBOX"), '\0');
				}

				UpdateUnifiedUnread ();

				if (location?.Account?.Id == account.Id) {
					var rows = wasAlias ? aliases : nodes;
					var selected = RowKey (previous!).Length == 0 ? null :
						rows.Values.FirstOrDefault (n => RowKey (n) == RowKey (previous!));

					if (selected != null || rows.TryGetValue (location, out selected))
						SelectRow (selected);
				}
			} finally {
				rebuilding = false;
			}

			if (notify && location?.Account?.Id == account.Id && SelectedLocation != location)
				FolderSelected?.Invoke (SelectedLocation);

			if (notify && SelectedSmartFolder is { } saved && smartTarget?.Account?.Id == account.Id && SearchTarget (saved, smartTarget) != smartTarget)
				SmartFolderSelected?.Invoke (saved);
		}

		/// <summary>
		/// Updates the unread total for the local inbox and POP download nodes.
		/// </summary>
		/// <remarks>
		/// These nodes represent the locally stored inbox and share its count.
		/// </remarks>
		/// <param name="unread">Number of unread messages in the local inbox.</param>
		internal void SetLocalUnread (int unread)
		{
			foreach (var pair in nodes) {
				if (pair.Key.Kind == Destination.Inbox || pair.Key.Account?.Provider == MailHost.Pop3)
					SetUnread (pair.Key, unread);
			}
		}
	}
}
