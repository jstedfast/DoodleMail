// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Identifies a destination for moving a folder or filing messages without using its display path.
	/// </summary>
	/// <remarks>
	/// A new folder name stages a request, not an existing mailbox. The caller creates that child
	/// under the selected parent only after the user confirms a folder move.
	/// </remarks>
	/// <param name="Parent">Existing parent mailbox, or null for the namespace root.</param>
	/// <param name="CurrentParent">Whether moving here without creating a child would do nothing.</param>
	/// <param name="NewFolder">Child to create on confirmation, or an empty string to use the existing parent.</param>
	internal sealed record MoveFolderChoice (Location? Parent, bool CurrentParent, string NewFolder = "");

	/// <summary>
	/// Lets the user choose a parent for a folder or a filing destination for messages.
	/// </summary>
	/// <remarks>
	/// The dialog filters a detached tree and returns true on confirmation. It does not change
	/// the navigation tree or perform the requested mailbox operation.
	/// </remarks>
	internal partial class MoveFolderWindow : Window
	{
		readonly HashSet<TreeViewItem> expanded = new HashSet<TreeViewItem> ();
		readonly TreeViewItem root;
		bool filtering;

		/// <summary>
		/// Initializes the picker for a folder move within the source store.
		/// </summary>
		/// <remarks>
		/// The picker attaches the supplied tree and can insert a proposed child into it.
		/// The current parent is not a valid destination unless a new child is chosen.
		/// </remarks>
		/// <param name="root">Namespace row containing destination choices and navigation-only ancestors.</param>
		internal MoveFolderWindow (TreeViewItem root)
		{
			this.root = root;
			InitializeComponent ();
			Destinations.Items.Add (root);
			Opened += (_, _) => Filter.Focus ();
		}

		/// <summary>
		/// Initializes the picker for filing messages in an existing local or account mailbox.
		/// </summary>
		/// <remarks>
		/// Only rows tagged with a destination choice can accept messages. Folder creation is hidden.
		/// </remarks>
		/// <param name="root">Detached tree of eligible mailboxes and their navigation ancestors.</param>
		/// <param name="moveMessages">True to offer a move, false to offer a copy.</param>
		internal MoveFolderWindow (TreeViewItem root, bool moveMessages) : this (root)
		{
			Title = moveMessages ? "Move messages" : "Copy messages";
			Move.Content = moveMessages ? "_Move" : "_Copy";
			NewFolder.IsVisible = false;
		}

		/// <summary>
		/// Gets the destination selected when the user confirmed the operation.
		/// </summary>
		/// <value>The selected row's destination choice. Read only after the dialog returns true.</value>
		internal MoveFolderChoice Choice { get { return (MoveFolderChoice) ((TreeViewItem) Destinations.SelectedItem!).Tag!; } }

		bool FilterRow (TreeViewItem row, string query, bool wasFiltering)
		{
			bool match = (TextSearch.GetText (row) ?? "").Contains (query, StringComparison.CurrentCultureIgnoreCase);
			bool children = false;

			if (filtering && !wasFiltering && row.IsExpanded)
				expanded.Add (row);

			foreach (TreeViewItem child in row.Items.Cast<TreeViewItem> ())
				children |= FilterRow (child, query, wasFiltering);

			row.IsVisible = match || children;

			if (filtering)
				row.IsExpanded = children;
			else if (wasFiltering)
				row.IsExpanded = expanded.Contains (row);

			if (!row.IsVisible && Destinations.SelectedItem == row) {
				Destinations.SelectedItem = null;
				row.IsSelected = false;
			}

			return match || children;
		}

		void OnFilterChanged (object? sender, TextChangedEventArgs e)
		{
			string query = (Filter.Text ?? "").Trim ();
			bool wasFiltering = filtering;

			filtering = query.Length != 0;
			FilterRow (root, query, wasFiltering);

			if (!filtering)
				expanded.Clear ();

			UpdateButtons ();
		}

		void OnSelectionChanged (object? sender, SelectionChangedEventArgs e)
		{
			UpdateButtons ();
		}

		void UpdateButtons ()
		{
			var row = Destinations.SelectedItem as TreeViewItem;
			var choice = row?.Tag as MoveFolderChoice;

			Move.IsEnabled = row?.IsVisible == true && choice is { CurrentParent: false };
			NewFolder.IsEnabled = (row ?? root).IsVisible && (row ?? root).Tag is MoveFolderChoice { NewFolder.Length: 0 };
		}

		async void OnNewFolder (object? sender, RoutedEventArgs e)
		{
			var parent = (TreeViewItem?) Destinations.SelectedItem ?? root;
			var choice = (MoveFolderChoice) parent.Tag!;
			var dialog = new NewLocalFolderWindow ();

			dialog.ConfigureSubfolder (TextSearch.GetText (parent) ?? "");

			if (await dialog.ShowDialog<bool?> (this) != true)
				return;

			var name = dialog.FolderName;

			if (parent.Items.Cast<TreeViewItem> ().Any (child => TextSearch.GetText (child) == name)) {
				await MessageBox.ShowAsync (this, "A folder with that name is already listed here.", "New folder",
					MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}

			var row = new TreeViewItem { Header = name, Tag = new MoveFolderChoice (choice.Parent, false, name) };

			Filter.Clear ();
			TextSearch.SetText (row, name);
			parent.Items.Add (row);

			for (TreeViewItem? ancestor = parent; ancestor != null; ancestor = ancestor.Parent as TreeViewItem)
				ancestor.IsExpanded = true;

			Destinations.SelectedItem = row;
			row.IsSelected = true;
			row.BringIntoView ();
		}

		void OnMove (object? sender, RoutedEventArgs e)
		{
			if (Move.IsEnabled)
				Close (true);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}
	}
}
