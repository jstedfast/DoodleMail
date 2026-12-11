// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Inserts editable tables into the rich-text editor supplied by the toolbar button's data context.
	/// </summary>
	public partial class TablePickerMenu : ContextMenu
	{
		const int TablePickerSize = 10;

		RichTextBox Editor => (RichTextBox) ((FrameworkElement) PlacementTarget).DataContext;

		/// <summary>
		/// Creates the table size picker and its custom dimensions command.
		/// </summary>
		public TablePickerMenu ()
		{
			InitializeComponent ();
		}

		void OnTablePickerOpened (object sender, RoutedEventArgs e)
		{
			var menu = (ContextMenu) sender;

			if (menu.Items.Count == 0) {
				for (int row = 1; row <= TablePickerSize; row++) {
					for (int column = 1; column <= TablePickerSize; column++) {
						var item = new MenuItem { Header = $"{column} x {row} table" };

						item.MouseEnter += OnPreviewTableSize;
						item.GotKeyboardFocus += OnPreviewTableSize;
						menu.Items.Add (item);
					}
				}
			}

			((MenuItem) menu.Items[0]).Focus ();
		}

		void OnPreviewTableSize (object sender, RoutedEventArgs e)
		{
			var item = (MenuItem) sender;
			var menu = (ContextMenu) ItemsControl.ItemsControlFromItemContainer (item);
			int index = menu.Items.IndexOf (item);

			menu.Tag = item.Header;

			for (int i = 0; i < menu.Items.Count; i++)
				((MenuItem) menu.Items[i]).IsChecked = i / TablePickerSize <= index / TablePickerSize && i % TablePickerSize <= index % TablePickerSize;
		}

		void OnTablePickerKeyDown (object sender, KeyEventArgs e)
		{
			var menu = (ContextMenu) sender;
			int index = menu.Items.IndexOf (Keyboard.FocusedElement);

			if (index < 0)
				return;

			if ((e.Key == Key.Down && index >= menu.Items.Count - TablePickerSize) || e.Key == Key.Tab) {
				((Button) menu.Template.FindName ("CustomTable", menu)).Focus ();
				e.Handled = true;
				return;
			}

			int offset = e.Key switch {
				Key.Up => index >= TablePickerSize ? -TablePickerSize : 0,
				Key.Down => index < menu.Items.Count - TablePickerSize ? TablePickerSize : 0,
				Key.Left => index % TablePickerSize > 0 ? -1 : 0,
				Key.Right => index % TablePickerSize < TablePickerSize - 1 ? 1 : 0,
				_ => 0
			};

			if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right) {
				((MenuItem) menu.Items[index + offset]).Focus ();
				e.Handled = true;
			}
		}

		void OnInsertTable (object sender, RoutedEventArgs e)
		{
			if (e.OriginalSource is not MenuItem item)
				return;

			int index = ((ContextMenu) sender).Items.IndexOf (item);

			InsertTable (Editor, index % TablePickerSize + 1, index / TablePickerSize + 1);
		}

		void OnCustomTable (object sender, RoutedEventArgs e)
		{
			var editor = Editor;
			IsOpen = false;

			var dialog = new InsertTableWindow { Owner = Window.GetWindow (editor) };

			if (dialog.ShowDialog () == true)
				InsertTable (editor, dialog.Columns, dialog.Rows);
		}

		static void InsertTable (RichTextBox editor, int columns, int rows)
		{
			var group = new TableRowGroup ();
			var table = new Table { CellSpacing = 0 };

			table.RowGroups.Add (group);

			for (int i = 0; i < rows; i++) {
				var row = new TableRow ();

				group.Rows.Add (row);

				for (int j = 0; j < columns; j++) {
					var cell = new TableCell (new Paragraph ()) { Padding = new Thickness (4), BorderThickness = new Thickness (1) };
					cell.SetResourceReference (TableCell.BorderBrushProperty, "MessageTableBorder");
					row.Cells.Add (cell);
				}
			}

			using (editor.DeclareChangeBlock ()) {
				var caret = editor.CaretPosition.GetInsertionPosition (LogicalDirection.Forward);
				var after = caret.Paragraph;

				if (after == null || caret.CompareTo (after.ContentStart.GetInsertionPosition (LogicalDirection.Forward)) != 0)
					after = caret.InsertParagraphBreak ().Paragraph!;

				after.SiblingBlocks.InsertBefore (after, table);
				editor.CaretPosition = group.Rows[0].Cells[0].Blocks.FirstBlock.ContentStart.GetInsertionPosition (LogicalDirection.Forward);
			}

			editor.Focus ();
		}
	}
}
