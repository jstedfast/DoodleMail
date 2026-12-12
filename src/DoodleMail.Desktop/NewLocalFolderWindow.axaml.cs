// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Collects a folder name or destination for a mailbox hierarchy change.
	/// </summary>
	/// <remarks>
	/// Accepting the dialog returns the trimmed name and selected parent to the caller;
	/// the dialog does not create the folder in the store.
	/// </remarks>
	public partial class NewLocalFolderWindow : Window
	{
		/// <summary>
		/// Creates the name and parent selectors before the caller supplies available folders.
		/// </summary>
		/// <remarks>
		/// The dialog gathers input; the caller creates the folder after acceptance.
		/// </remarks>
		public NewLocalFolderWindow ()
		{
			InitializeComponent ();
			Opened += (_, _) => NameBox.Focus ();
		}

		/// <summary>
		/// Configures the name prompt for a mailbox rename or subfolder creation.
		/// </summary>
		/// <remarks>
		/// The caller supplies the parent, so the parent selector is hidden.
		/// </remarks>
		/// <param name="action">Create or rename command identifier.</param>
		/// <param name="label">Readable path and account of the affected mailbox.</param>
		/// <param name="name">Existing leaf name for a rename.</param>
		internal void ConfigureAction (string action, string label, string name)
		{
			var verb = action == "rename" ? "Rename" : "Create subfolder";

			Title = $"{verb}: {label}";
			AcceptButton.Content = verb;

			ParentFolder.IsVisible = ParentLabel.IsVisible = false;
			NameBox.Text = action == "rename" ? name : "";
			NameBox.SelectAll ();
		}

		/// <summary>
		/// Gets the proposed name for the new folder.
		/// </summary>
		/// <remarks>
		/// Whitespace at either end is discarded before checking whether the name is empty.
		/// </remarks>
		/// <value>The trimmed name from the editor.</value>
		internal string FolderName { get { return (NameBox.Text ?? "").Trim (); } }

		/// <summary>
		/// Gets the store identifier of the selected parent.
		/// </summary>
		/// <remarks>
		/// The displayed path is for navigation only; creation uses the item's identifier.
		/// </remarks>
		/// <value>The selected folder ID, or null for the top level.</value>
		internal long? ParentId { get { return (long?) ((ComboBoxItem) ParentFolder.SelectedItem!).Tag; } }

		/// <summary>
		/// Appends the possible parent folders to the selector.
		/// </summary>
		/// <remarks>
		/// Each choice displays its path but retains its local store identifier.
		/// </remarks>
		/// <param name="folders">Folders and display paths in the desired order.</param>
		/// <param name="selected">Parent to select if present, or null to keep the default.</param>
		internal void SetParents (IEnumerable<(LocalFolder Folder, string Path)> folders, long? selected)
		{
			foreach (var (folder, path) in folders) {
				var item = new ComboBoxItem { Content = path, Tag = folder.Id };

				ParentFolder.Items.Add (item);

				if (selected == folder.Id)
					ParentFolder.SelectedItem = item;
			}
		}

		void OnCreate (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("NewLocalFolderWindow.Create");

			if (NameBox.IsVisible && FolderName.Length == 0) {
				NameBox.Focus ();

				return;
			}

			Close (true);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}
	}
}
