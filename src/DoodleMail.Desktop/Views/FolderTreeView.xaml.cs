// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Shapes;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Distinguishes local archive destinations from account mailboxes in the folder tree.
	/// </summary>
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
		Local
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
	internal sealed record Location (Destination Kind, MailAccount? Account = null, string Folder = "INBOX", long LocalId = LocalMailbox.Inbox);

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

			// Mouse clicks also give rows keyboard focus. Reveal keyboard affordances only after keyboard input.
			Folders.PreviewMouseDown += (_, _) => Folders.Tag = false;
			Folders.PreviewKeyDown += (_, _) => Folders.Tag = true;
			Folders.GotKeyboardFocus += (_, _) => Folders.Tag = InputManager.Current.MostRecentInputDevice is KeyboardDevice;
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

		static void SelectRow (TreeViewItem node)
		{
			for (var parent = node.Parent as TreeViewItem; parent != null; parent = parent.Parent as TreeViewItem)
				parent.IsExpanded = true;

			node.IsSelected = true;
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
			return TextSearch.GetText (nodes[target]);
		}

		/// <summary>
		/// Gets the destination represented by the selected node.
		/// </summary>
		/// <remarks>
		/// Account groups and other structural nodes are not selectable mailbox destinations.
		/// </remarks>
		/// <value>The selected location, or null if the selection has no destination.</value>
		internal Location? SelectedLocation {
			get {
				return (Folders.SelectedItem as TreeViewItem)?.Tag as Location;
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

		void OnFolderSelected (object sender, RoutedPropertyChangedEventArgs<object> e)
		{
			if (!rebuilding && e.NewValue is TreeViewItem node)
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
			if (nodes.TryGetValue (target, out var node))
				ShowUnread (node, TextSearch.GetText (node), count);

			if (aliases.TryGetValue (target, out var alias))
				ShowUnread (alias, TextSearch.GetText (alias), count);
		}

		static IEnumerable<Location> VisibleImapFolders (TreeViewItem parent)
		{
			if (!parent.IsExpanded)
				yield break;

			foreach (TreeViewItem child in parent.Items) {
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
		bool rebuilding;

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

		TreeViewItem FolderNode (string name, string iconKey = "Folder", bool boldLabel = false)
		{
			var header = new DockPanel ();
			var icon = new Path {
				DataContext = Resources[iconKey], Tag = Resources[iconKey + "Filled"], Style = (Style) Resources["FolderGlyph"],
				Width = 16, Height = 16, Margin = new Thickness (3,2,7,2), VerticalAlignment = VerticalAlignment.Center
			};

			DockPanel.SetDock (icon, Dock.Left);
			header.Children.Add (icon);

			var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center,
				TextTrimming = TextTrimming.CharacterEllipsis, Style = (Style) Resources["FolderLabel"] };

			if (boldLabel)
				label.FontWeight = FontWeights.Bold;

			header.Children.Add (label);

			var node = new TreeViewItem { Header = header };

			AutomationProperties.SetName (node, name);
			TextSearch.SetText (node, name);

			return node;
		}

		static void ShowUnread (TreeViewItem node, string name, int count)
		{
			var header = (DockPanel) node.Header;
			var text = (TextBlock) header.Children[header.Children.Count - 1];

			TextElement.SetFontWeight (header, count > 0 ? FontWeights.Bold : FontWeights.Normal);
			text.Tag = Math.Max (count, 0);
			AutomationProperties.SetName (node, count > 0 ? $"{name}, {count:N0} unread" : name);
		}

		TreeViewItem AddNode (TreeViewItem parent, string name, Location value, string key, string iconKey,
			FolderAttributes attributes, int unread = 0, char separator = '/')
		{
			var node = FolderNode (name, iconKey);

			ConfigureMailbox (node, value, key, new MailboxDetails (iconKey, attributes, separator), unread);
			InsertOrdered (parent, node);
			nodes.Add (value, node);

			if (key.Length != 0 && favoriteKeys.Contains (key))
				AddAlias (value);

			return node;
		}

		/// <summary>
		/// Rebuilds the local folder and account roots.
		/// </summary>
		/// <remarks>
		/// Supply parents before children; IMAP branches are filled separately from server snapshots.
		/// </remarks>
		/// <param name="accounts">Accounts to display in order.</param>
		/// <param name="localFolders">Stored local folders in parent-first order.</param>
		/// <param name="saved">Expansion settings keyed by node identity.</param>
		/// <param name="unreadCounts">Local unread totals keyed by archive ID. Missing totals start at zero.</param>
		internal void Populate (List<MailAccount> accounts, IReadOnlyList<LocalFolder> localFolders, Dictionary<string, bool> saved,
			IReadOnlyDictionary<long, int>? unreadCounts = null)
		{
			expansion = saved;
			Folders.Items.Clear ();
			nodes.Clear ();
			aliases.Clear ();
			localNodes.Clear ();
			roots.Clear ();
			snapshots.Clear ();
			favoritesRoot = FolderNode ("Favorites", "Star", boldLabel: true);
			favoritesRoot.Visibility = preferences.ShowFavorites ? Visibility.Visible : Visibility.Collapsed;
			RememberExpansion (favoritesRoot, "favorites", true);
			Folders.Items.Add (favoritesRoot);
			localRoot = FolderNode ("Local Folders");
			RememberExpansion (localRoot, "local", true);
			Folders.Items.Add (localRoot);

			foreach (var folder in localFolders)
				AddLocalFolder (folder, unreadCounts?.GetValueOrDefault (folder.Id) ?? 0);

			foreach (var account in accounts) {
				var label = string.IsNullOrWhiteSpace (account.Description) ? account.EmailAddress ?? account.Login : account.Description.Trim ();
				var group = FolderNode (label, "Person", boldLabel: true);

				group.ToolTip = account.Label;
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
				folder.Id == LocalMailbox.Outbox ? "Outbox" : FolderIcon (folder.Attributes), folder.Attributes, unread);

			localNodes.Add (folder.Id, node);
			RememberExpansion (node, key);
		}

		void RememberExpansion (TreeViewItem node, string key, bool initial = false)
		{
			node.Uid = key;
			node.IsExpanded = expansion.GetValueOrDefault (key, initial);

			RoutedEventHandler changed = (_, e) => {
				if (e.OriginalSource != node)
					return;

				expansion[key] = node.IsExpanded;
				ExpansionChanged?.Invoke (key, node.IsExpanded);
			};

			node.Expanded += changed;
			node.Collapsed += changed;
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

				if (nodes.TryGetValue (target, out var row)) {
					var header = (DockPanel) row.Header;
					counts[entries[i].Name] = (int) ((TextBlock) header.Children[header.Children.Count - 1]).Tag;
				}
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
				root.Items.Clear ();

				foreach (var key in nodes.Keys.Where (k => k.Account?.Id == account.Id).ToArray ()) {
					if (aliases.Remove (key, out var alias))
						favoritesRoot.Items.Remove (alias);
					nodes.Remove (key);
				}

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
								node.Uid = key;
								InsertOrdered (parent, node);
							}

							RememberExpansion (node, key);
							paths.Add (path, node);
						}

						parent = node;
					}
				}

				if (stamp.Length == 0)
					AddNode (root, "Inbox", new Location (Destination.Account, account), "", "Inbox", FolderAttributes.Inbox,
						counts.GetValueOrDefault ("INBOX"), '\0');

				if (location?.Account?.Id == account.Id) {
					var rows = wasAlias ? aliases : nodes;
					var selected = previous!.Uid.Length == 0 ? null :
						rows.Values.FirstOrDefault (n => n.Uid == previous.Uid);

					if (selected != null || rows.TryGetValue (location, out selected))
						SelectRow (selected);
				}
			} finally {
				rebuilding = false;
			}

			if (notify && location?.Account?.Id == account.Id && SelectedLocation != location)
				FolderSelected?.Invoke (SelectedLocation);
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
