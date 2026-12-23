// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace DoodleMail.Desktop {
	public partial class FolderTreeView
	{
		readonly Dictionary<SavedSearch, TreeViewItem> smartRows = new Dictionary<SavedSearch, TreeViewItem> ();
		TreeViewItem smartRoot = null!;
		Location? smartTarget;

		/// <summary>
		/// Requests a search rather than a mailbox load when the user selects a smart folder.
		/// </summary>
		internal event Action<SavedSearch>? SmartFolderSelected;

		/// <summary>
		/// Requests a shortcut change, or removal from the tree when the digit is null.
		/// </summary>
		internal event Action<SavedSearch, int?>? SmartFolderChanged;

		/// <summary>
		/// Notifies the host that a mailbox's unread count changed and search badges may be stale.
		/// </summary>
		internal event Action? MailboxUnreadChanged;

		/// <summary>
		/// Gets the pinned definitions, excluding ordinary mailboxes and favorite aliases.
		/// </summary>
		internal IReadOnlyCollection<SavedSearch> SmartFolders {
			get { return smartRows.Keys; }
		}

		/// <summary>
		/// Gets the selected smart folder, or null for a mailbox or heading.
		/// </summary>
		internal SavedSearch? SelectedSmartFolder {
			get { return (Folders.SelectedItem as TreeViewItem)?.Tag as SavedSearch; }
		}

		/// <summary>
		/// Leaves a smart folder whose underlying mailbox has disappeared.
		/// </summary>
		internal void SelectSmartFolderHeading ()
		{
			SelectRow (smartRoot);
		}

		/// <summary>
		/// Replaces just the smart folder rows, preserving the active search or selecting its underlying mailbox.
		/// </summary>
		/// <remarks>
		/// Rows carry definitions instead of locations so they cannot receive drops or mailbox commands.
		/// A shortcut change must not run the search again.
		/// </remarks>
		internal void SetSmartFolders (SavedSearch[] searches, bool reveal)
		{
			var selected = SelectedSmartFolder;
			bool previous = rebuilding;

			rebuilding = true;

			try {
				ClearRows (smartRoot);
				smartRows.Clear ();

				foreach (var saved in searches.Where (item => item.Pinned).OrderBy (item => item.Name, StringComparer.CurrentCultureIgnoreCase)) {
					var row = FolderNode (saved.Name, "Search");
					var button = AddRowActions (row, 0);
					var header = (DockPanel) row.Header!;
					var menu = SmartFolderMenu (saved);

					row.Tag = saved;
					header.ContextMenu = menu;
					menu.Opened += (_, _) => header.Classes.Add ("menu");
					menu.Closed += (_, _) => header.Classes.Remove ("menu");
					ToolTip.SetTip (header, SmartFolderTip (saved));
					button.Click += (_, e) => {
						e.Handled = true;
						menu.Open (header);
					};

					smartRows.Add (saved, row);
					smartRoot.Items.Add (row);
				}

				smartRoot.IsVisible = smartRows.Count > 0;

				if (reveal)
					smartRoot.IsExpanded = true;

				if (selected != null && smartTarget != null) {
					var replacement = SmartFolders.FirstOrDefault (item => item.Name == selected.Name);

					if (replacement != null && replacement == (selected with { Shortcut = replacement.Shortcut }))
						SelectCanonicalRow (smartRows[replacement]);
					else if (nodes.TryGetValue (smartTarget, out var folder))
						SelectCanonicalRow (folder);
				} else if (!smartRoot.IsVisible && Folders.SelectedItem == smartRoot) {
					Folders.SelectedItem = null;
				}
			} finally {
				rebuilding = previous;
			}
		}

		static string SmartFolderTip (SavedSearch saved)
		{
			return saved.Shortcut == 0 ? saved.Text : $"{saved.Text}\nCtrl+Shift+{saved.Shortcut}";
		}

		ContextMenu SmartFolderMenu (SavedSearch saved)
		{
			var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
			var shortcut = new MenuItem { Header = "Keyboard shortcut" };
			var unpin = new MenuItem { Header = "Unpin from Smart Folders", Icon = FilledIcon ("UnpinGlyph") };

			menu.Opened += (_, _) => PopulateShortcuts (shortcut, saved);
			unpin.Click += (_, _) => SmartFolderChanged?.Invoke (saved, null);
			menu.Items.Add (shortcut);
			menu.Items.Add (unpin);

			return menu;
		}

		void PopulateShortcuts (MenuItem shortcut, SavedSearch saved)
		{
			shortcut.Items.Clear ();

			for (int i = 0; i <= 9; i++) {
				int digit = i;
				var owner = digit == 0 ? null : SmartFolders.FirstOrDefault (item => item.Shortcut == digit && item != saved);
				var label = digit == 0 ? "None" : $"Ctrl+Shift+{digit}";
				var item = new MenuItem {
					Header = owner == null ? label : $"{label} ({owner.Name})", IsEnabled = owner == null,
					ToggleType = MenuItemToggleType.Radio, IsChecked = saved.Shortcut == digit
				};

				item.Click += (_, _) => SmartFolderChanged?.Invoke (saved, digit);
				shortcut.Items.Add (item);
			}
		}

		/// <summary>
		/// Displays known unread matches, distinguishing incomplete cache coverage from an exact count.
		/// </summary>
		internal void SetSmartFolderUnread (SavedSearch saved, int count, bool complete)
		{
			if (!smartRows.TryGetValue (saved, out var row))
				return;

			ShowUnread (row, saved.Name, count, !complete);

			var coverage = complete ? $"{count:N0} unread" : "Incomplete unread count. Open the search to check for more matches.";

			ToolTip.SetTip ((DockPanel) row.Header!, $"{SmartFolderTip (saved)}\n{coverage}");
		}
	}
}
