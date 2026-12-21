// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;

namespace DoodleMail.Desktop {
	public partial class FolderTreeView
	{
		TextBox? renameEditor;
		IDisposable? clickRenameDelay;
		bool renameOnRelease;

		static bool OverFolderLabel (TreeViewItem row, PointerEventArgs e)
		{
			var label = Label (row);

			return label.IsVisible && new Rect (label.Bounds.Size).Contains (e.GetPosition (label));
		}

		void CancelClickRename ()
		{
			clickRenameDelay?.Dispose ();
			clickRenameDelay = null;
			renameOnRelease = false;
		}

		void OnFolderRelease (object? sender, PointerReleasedEventArgs e)
		{
			var row = pressedRow;
			pressedRow = null;

			if (!renameOnRelease || row == null || e.InitialPressMouseButton != MouseButton.Left ||
				!OverFolderLabel (row, e))
				return;

			// Give a second press time to turn this into a normal double-click.
			var delay = this.GetPlatformSettings ()!.GetDoubleTapTime (PointerType.Mouse);
			clickRenameDelay = DispatcherTimer.RunOnce (() => {
				clickRenameDelay = null;
				if (Folders.SelectedItem == row && row.IsKeyboardFocusWithin)
					BeginRename (row);
			}, delay);
			renameOnRelease = false;
		}

		void OnRenameShortcut (object? sender, KeyEventArgs e)
		{
			if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None && Folders.SelectedItem is TreeViewItem row)
				e.Handled = BeginRename (row);
		}

		bool BeginRename (TreeViewItem row)
		{
			CancelClickRename ();
			if (renameEditor != null || draggedRow != null || row.Tag is not Location target || !IsCurrentRow (row) || !CanRelocate (nodes[target]))
				return false;

			var header = (DockPanel) row.Header!;
			var label = Label (row);
			var editor = new TextBox {
				Text = FolderLabel (target), Tag = row, FontSize = label.FontSize,
				MinHeight = 0, MinWidth = 0, Padding = new Thickness (2, 0), VerticalContentAlignment = VerticalAlignment.Center
			};

			AutomationProperties.SetName (editor, "Folder name");
			renameEditor = editor;

			label.IsVisible = false;
			header.Children.Add (editor);
			editor.AddHandler (KeyDownEvent, OnRenameKeyDown, RoutingStrategies.Tunnel);
			editor.LostFocus += OnRenameLostFocus;
			editor.DetachedFromVisualTree += OnRenameDetached;

			if (!editor.Focus ()) {
				EndRename (editor);
				return false;
			}

			editor.SelectAll ();
			return true;
		}

		/// <summary>
		/// Gets the canonical row's position before renaming in manual order, or null when sorted by name.
		/// </summary>
		/// <param name="target">The mailbox location before the rename.</param>
		/// <returns>The zero-based sibling index, or null if there is no manual position to preserve.</returns>
		internal int? RenamePosition (Location target)
		{
			return !alphabeticalOrder && nodes.TryGetValue (target, out var row) && row.Parent is TreeViewItem parent ?
				parent.Items.IndexOf (row) : null;
		}

		/// <summary>
		/// Restores manual order after hierarchy discovery, which can return a renamed IMAP folder
		/// under a new cache key or in a different position in the default path ordering.
		/// </summary>
		/// <param name="target">The mailbox location after the rename.</param>
		/// <param name="index">Previous zero-based sibling index, limited to the last position if siblings disappeared.</param>
		internal void RestoreRenamePosition (Location target, int index)
		{
			if (!alphabeticalOrder && nodes.TryGetValue (target, out var row) && row.Parent is TreeViewItem parent) {
				int step = Math.Min (index, parent.ItemCount - 1) - parent.Items.IndexOf (row);

				if (step != 0)
					Reorder (row, step);
			}
		}

		void OnRenameKeyDown (object? sender, KeyEventArgs e)
		{
			if (sender is not TextBox { Tag: TreeViewItem row } editor || e.Key is not (Key.Enter or Key.Escape))
				return;

			e.Handled = true;
			var name = editor.Text?.Trim () ?? "";

			if (e.Key == Key.Enter && name.Length == 0) {
				DataValidationErrors.SetErrors (editor, ["Enter a folder name."]);
				return;
			}

			EndRename (editor);

			if (!IsCurrentRow (row))
				return;

			row.Focus ();
			var target = (Location) row.Tag!;

			if (e.Key == Key.Enter && name != FolderLabel (target) && CanRelocate (nodes[target]))
				FolderAction?.Invoke (target, "rename", name);
		}

		void OnRenameLostFocus (object? sender, RoutedEventArgs e)
		{
			EndRename ((TextBox) sender!);
		}

		void OnRenameDetached (object? sender, VisualTreeAttachmentEventArgs e)
		{
			EndRename ((TextBox) sender!);
		}

		void EndRename (TextBox editor)
		{
			if (renameEditor != editor)
				return;

			var row = (TreeViewItem) editor.Tag!;
			var header = (DockPanel) row.Header!;

			renameEditor = null;
			editor.LostFocus -= OnRenameLostFocus;
			editor.DetachedFromVisualTree -= OnRenameDetached;
			editor.RemoveHandler (KeyDownEvent, OnRenameKeyDown);
			header.Children.Remove (editor);

			Label (row).IsVisible = true;
		}
	}
}
