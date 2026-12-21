// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace DoodleMail.Desktop {
	public partial class FolderTreeView
	{
		/// <summary>
		/// Identifies which part of the target header is under the drag pointer.
		/// </summary>
		/// <remarks>
		/// Only folders can be dropped between rows. Dragged messages always target the mailbox itself.
		/// </remarks>
		enum DropZone
		{
			/// <summary>
			/// Insert the dragged folder immediately above the target sibling.
			/// </summary>
			Before,

			/// <summary>
			/// Use the target as the new parent folder or the mailbox receiving the messages.
			/// </summary>
			Inside,

			/// <summary>
			/// Insert the dragged folder immediately below the target sibling.
			/// </summary>
			After
		}

		static readonly DataFormat<string> folderDragFormat = DataFormat.CreateStringApplicationFormat ("doodlemail-folder-row");
		static readonly DataFormat<string> messageDragFormat = DataFormat.CreateStringApplicationFormat ("doodlemail-message-selection");
		Func<Location, bool, bool>? acceptsMessages;
		(Location Target, bool Move)? messageDrop;
		int messageCount;
		TreeViewItem? pressedRow, draggedRow, cueRow;
		IDisposable? expandDelay;
		Point pressPosition;
		PointerPressedEventArgs? pressEvent;
		DropZone cueZone;

		/// <summary>
		/// Requests a mailbox move to a new parent (null for the store root). An optional
		/// neighbor specifies display order to apply only after the move succeeds.
		/// </summary>
		internal event Action<Location, Location?, Location?, bool>? FolderDropped;

		/// <summary>
		/// Tracks an internal message drag and returns the mailbox and operation accepted at drop time.
		/// </summary>
		/// <remarks>
		/// Message identities stay with the caller; no message data is exposed to the system dragboard.
		/// The caller performs the transfer after a successful drop.
		/// </remarks>
		/// <param name="e">Pointer press that began the drag gesture.</param>
		/// <param name="count">Number of selected messages to show in the drop cue.</param>
		/// <param name="accepts">Tests a target and a move flag, which is false when Control requests a copy.</param>
		/// <returns>The accepted target and whether to move rather than copy, or null if no drop was accepted.</returns>
		internal async Task<(Location Target, bool Move)?> DragMessagesAsync (PointerPressedEventArgs e, int count, Func<Location, bool, bool> accepts)
		{
			using var data = new DataTransfer ();

			data.Add (DataTransferItem.Create (messageDragFormat, "messages"));
			acceptsMessages = accepts;
			messageCount = count;
			messageDrop = null;

			try {
				await DragDrop.DoDragDropAsync (e, data, DragDropEffects.Copy | DragDropEffects.Move);
				return messageDrop;
			} finally {
				acceptsMessages = null;
				messageDrop = null;
				SetDropCue (null, default);
			}
		}

		bool HandleMessageDrag (DragEventArgs e, bool drop)
		{
			if (acceptsMessages == null || !e.DataTransfer.Contains (messageDragFormat))
				return false;

			var header = RowHeader (Folders.InputHitTest (e.GetPosition (Folders)) as Visual, false);
			var row = header?.TemplatedParent as TreeViewItem;
			bool move = !e.KeyModifiers.HasFlag (KeyModifiers.Control);

			e.Handled = true;
			e.DragEffects = DragDropEffects.None;

			if (row?.Tag is Location target && IsCurrentRow (row) && acceptsMessages (target, move)) {
				e.DragEffects = move ? DragDropEffects.Move : DragDropEffects.Copy;

				if (drop) {
					messageDrop = (target, move);
				} else {
					SetDropCue (row, DropZone.Inside);
					FolderHeading.Text = $"{(move ? "Move" : "Copy")} {messageCount:N0} {(messageCount == 1 ? "message" : "messages")} to {TextSearch.GetText (row)}";
					return true;
				}
			}

			SetDropCue (null, default);
			return true;
		}

		void EnableFolderDragging ()
		{
			Folders.AddHandler (PointerPressedEvent, OnFolderPress, RoutingStrategies.Tunnel);
			Folders.AddHandler (PointerMovedEvent, OnFolderMotion, RoutingStrategies.Tunnel);
			Folders.AddHandler (PointerReleasedEvent, OnFolderRelease, RoutingStrategies.Tunnel);
			DragDrop.SetAllowDrop (Folders, true);
			DragDrop.AddDragOverHandler (Folders, OnFolderDragOver);
			DragDrop.AddDragLeaveHandler (Folders, (_, _) => SetDropCue (null, default));
			DragDrop.AddDropHandler (Folders, OnFolderDrop);
		}

		static Border? RowHeader (Visual? visual, bool ignoreButtons)
		{
			for (; visual != null; visual = visual.GetVisualParent ()) {
				if (ignoreButtons && visual is Button or TextBox)
					return null;

				if (visual is Border { Name: "PART_Header", TemplatedParent: TreeViewItem } header)
					return header;
			}

			return null;
		}

		void OnFolderPress (object? sender, PointerPressedEventArgs e)
		{
			CancelClickRename ();
			pressedRow = null;

			if (e.ClickCount != 1 || e.Pointer.Type == PointerType.Touch || !e.GetCurrentPoint (Folders).Properties.IsLeftButtonPressed)
				return;

			if (RowHeader (e.Source as Visual, true)?.TemplatedParent is TreeViewItem { Tag: Location } row && IsCurrentRow (row)) {
				pressedRow = row;
				pressPosition = e.GetPosition (Folders);
				pressEvent = e;
				renameOnRelease = e.Pointer.Type == PointerType.Mouse && e.KeyModifiers == KeyModifiers.None &&
					Folders.SelectedItem == row && OverFolderLabel (row, e);
			}
		}

		async void OnFolderMotion (object? sender, PointerEventArgs e)
		{
			if (pressedRow is not { } row || draggedRow != null || !e.GetCurrentPoint (Folders).Properties.IsLeftButtonPressed)
				return;

			var delta = e.GetPosition (Folders) - pressPosition;
			var threshold = this.GetPlatformSettings ()!.GetTapSize (e.Pointer.Type);

			if (Math.Abs (delta.X) < threshold.Width && Math.Abs (delta.Y) < threshold.Height)
				return;

			pressedRow = null;
			CancelClickRename ();

			if (!IsCurrentRow (row))
				return;

			// Only this tree owns the source row. Never export mailbox paths or act on external drag data.
			var data = new DataTransfer ();
			data.Add (DataTransferItem.Create (folderDragFormat, "folder"));
			draggedRow = row;

			try {
				// Avalonia 12 starts a drag from the press that began the gesture.
				await DragDrop.DoDragDropAsync (pressEvent!, data, DragDropEffects.Move);
			} finally {
				draggedRow = null;
				SetDropCue (null, default);
			}
		}

		static int ReorderStep (TreeViewItem row, TreeViewItem neighbor, bool after)
		{
			var siblings = ((TreeViewItem) row.Parent!).Items;
			int index = siblings.IndexOf (row), anchor = siblings.IndexOf (neighbor);

			return anchor - index + (after ? 1 : 0) - (index < anchor ? 1 : 0);
		}

		bool CanDropFolder (TreeViewItem row, TreeViewItem target, DropZone zone)
		{
			if (row == target || row.Tag is not Location source || !IsCurrentRow (row))
				return false;

			var parent = zone == DropZone.Inside ? target : target.Parent as TreeViewItem;

			if (parent == null)
				return false;

			if (zone != DropZone.Inside) {
				if (target.Tag is not Location || !IsCurrentRow (target) || RowKey (target).Length == 0 ||
					RowKey (row).Length == 0 || (alphabeticalOrder && parent != favoritesRoot))
					return false;

				if (row.Parent == parent)
					return ReorderStep (row, target, zone == DropZone.After) != 0;
			}

			var root = source.Account == null ? localRoot : roots.GetValueOrDefault (source.Account.Id);

			if (parent == row.Parent || row.Parent == favoritesRoot || (parent != root && !CanHostChildren (parent)))
				return false;

			for (var ancestor = parent; ancestor != null; ancestor = ancestor.Parent as TreeViewItem) {
				if (ancestor == row)
					return false;

				if (ancestor == root)
					return CanRelocate (row);
			}

			return false;
		}

		TreeViewItem? DropTarget (DragEventArgs e, out DropZone zone)
		{
			zone = default;

			if (draggedRow == null || !e.DataTransfer.Contains (folderDragFormat) ||
				RowHeader (Folders.InputHitTest (e.GetPosition (Folders)) as Visual, false) is not { } header)
				return null;

			var row = (TreeViewItem) header.TemplatedParent!;
			double y = e.GetPosition (header).Y / header.Bounds.Height;

			zone = y < 0.25 ? DropZone.Before : y >= 0.75 ? DropZone.After : DropZone.Inside;

			return CanDropFolder (draggedRow, row, zone) ? row : null;
		}

		static string CueClass (DropZone zone)
		{
			return zone switch { DropZone.Before => "drop-before", DropZone.After => "drop-after", _ => "drop-inside" };
		}

		void SetDropCue (TreeViewItem? row, DropZone zone)
		{
			if (row == cueRow && (row == null || zone == cueZone))
				return;

			expandDelay?.Dispose ();
			expandDelay = null;
			cueRow?.Classes.Remove (CueClass (cueZone));
			cueRow = row;
			cueZone = zone;

			if (row == null) {
				FolderHeading.Text = "Folders";
				return;
			}

			row.Classes.Add (CueClass (zone));

			var verb = zone switch { DropZone.Before => "Place before", DropZone.After => "Place after", _ => "Move into" };

			FolderHeading.Text = $"{verb} {TextSearch.GetText (row)}";

			if (zone == DropZone.Inside && !row.IsExpanded && row.ItemCount > 0)
				expandDelay = DispatcherTimer.RunOnce (() => row.IsExpanded = true, TimeSpan.FromMilliseconds (650));
		}

		void OnFolderDragOver (object? sender, DragEventArgs e)
		{
			if (HandleMessageDrag (e, false))
				return;

			var target = DropTarget (e, out var zone);

			SetDropCue (target, zone);
			e.DragEffects = target == null ? DragDropEffects.None : DragDropEffects.Move;
			e.Handled = true;
		}

		void OnFolderDrop (object? sender, DragEventArgs e)
		{
			if (HandleMessageDrag (e, true))
				return;

			var target = DropTarget (e, out var zone);

			SetDropCue (null, default);
			e.Handled = true;
			e.DragEffects = target == null ? DragDropEffects.None : DragDropEffects.Move;

			if (target == null || draggedRow is not { } row)
				return;

			bool after = zone == DropZone.After;

			if (zone != DropZone.Inside && row.Parent == target.Parent) {
				Reorder (row, ReorderStep (row, target, after));
			} else {
				var parent = zone == DropZone.Inside ? target : (TreeViewItem) target.Parent!;

				FolderDropped?.Invoke ((Location) row.Tag!, parent.Tag as Location, zone == DropZone.Inside ? null : target.Tag as Location, after);
			}
		}

		/// <summary>
		/// Places a successfully moved mailbox beside its drop anchor if both are still siblings after refreshing the tree.
		/// </summary>
		/// <param name="moved">The mailbox's location after the move.</param>
		/// <param name="neighbor">The sibling used as the drop anchor.</param>
		/// <param name="after">True to place the mailbox below the anchor, false to place it above. Alphabetical order takes precedence.</param>
		/// <exception cref="InvalidOperationException">
		/// Either row is absent or they no longer share a parent. The mailbox move has already succeeded.
		/// </exception>
		internal void PlaceMovedFolder (Location moved, Location neighbor, bool after)
		{
			if (!nodes.TryGetValue (moved, out var row) || !nodes.TryGetValue (neighbor, out var anchor) || row.Parent != anchor.Parent)
				throw new InvalidOperationException ("The folder moved, but its drop position is no longer available.");

			int step = ReorderStep (row, anchor, after);

			if (step != 0 && !alphabeticalOrder)
				Reorder (row, step);
		}
	}
}
