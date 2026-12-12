// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Identifies a destination in the source store without using its display path.
	/// </summary>
	/// <param name="Parent">Existing parent mailbox, or null for the namespace root.</param>
	/// <param name="CurrentParent">Whether moving here without creating a child would do nothing.</param>
	/// <param name="NewFolder">Child to create on confirmation, or an empty string to use the existing parent.</param>
	internal sealed record MoveFolderChoice (Location? Parent, bool CurrentParent, string NewFolder = "");

	/// <summary>
	/// Lets the user choose a destination from one mailbox hierarchy or stage a new destination folder.
	/// </summary>
	internal partial class MoveFolderWindow : Window
	{
		readonly HashSet<TreeViewItem> expanded = new HashSet<TreeViewItem> ();
		readonly TreeViewItem root;
		bool filtering;

		/// <summary>
		/// Opens the picker on a detached tree of folders belonging to the source store.
		/// </summary>
		/// <param name="root">Namespace row containing destination choices and navigation-only ancestors.</param>
		internal MoveFolderWindow (TreeViewItem root)
		{
			this.root = root;
			InitializeComponent ();
			Destinations.Items.Add (root);
			Opened += (_, _) => Filter.Focus ();
		}

		/// <summary>
		/// Opens the same picker for filing messages in an existing local or account mailbox.
		/// </summary>
		internal MoveFolderWindow (TreeViewItem root, bool moveMessages) : this (root)
		{
			Title = moveMessages ? "Move messages" : "Copy messages";
			Move.Content = moveMessages ? "_Move" : "_Copy";
			NewFolder.IsVisible = false;
		}

		/// <summary>
		/// Gets the destination selected when the user confirmed the move.
		/// </summary>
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

			dialog.ConfigureAction ("create", TextSearch.GetText (parent) ?? "", "");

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
