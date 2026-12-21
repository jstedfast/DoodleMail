// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Inserts editable tables into the HTML editor set as <see cref="Editor"/>.
	/// </summary>
	/// <remarks>
	/// The grid previews sizes up to ten rows by ten columns. The custom size command opens
	/// a dimensions dialog owned by the editor's window.
	/// </remarks>
	public partial class TablePickerMenu : ContextMenu
	{
		const int TablePickerSize = 10;

		Button? customTable;
		int current;

		/// <summary>
		/// Creates the table size picker and its custom dimensions command.
		/// </summary>
		/// <remarks>
		/// The grid is populated on first opening. Each opening starts the keyboard selection at one row and one column.
		/// </remarks>
		public TablePickerMenu ()
		{
			InitializeComponent ();
			AddHandler (KeyDownEvent, OnTablePickerKeyDown, RoutingStrategies.Tunnel);
		}

		/// <summary>
		/// Gets the context menu style key, so that the menu keeps the theme's context menu behavior.
		/// </summary>
		/// <value>The <see cref="ContextMenu"/> type.</value>
		protected override Type StyleKeyOverride => typeof (ContextMenu);

		/// <summary>
		/// Gets or sets the editor that receives the inserted table.
		/// </summary>
		/// <value>The target editor, or null to leave table selections without an insertion target.</value>
		internal HtmlEditor? Editor { get; set; }

		/// <summary>
		/// Connects the custom table button in the menu template.
		/// </summary>
		/// <param name="e">The applied template's name scope.</param>
		protected override void OnApplyTemplate (TemplateAppliedEventArgs e)
		{
			base.OnApplyTemplate (e);

			if (customTable != null)
				customTable.Click -= OnCustomTable;

			customTable = e.NameScope.Find<Button> ("CustomTable");

			if (customTable != null)
				customTable.Click += OnCustomTable;
		}

		void OnTablePickerOpened (object? sender, RoutedEventArgs e)
		{
			if (Items.Count == 0) {
				var theme = (ControlTheme) Resources["TableCell"]!;

				for (int row = 1; row <= TablePickerSize; row++) {
					for (int column = 1; column <= TablePickerSize; column++) {
						var item = new MenuItem { Header = $"{column} x {row} table", Theme = theme };

						item.PointerEntered += (_, _) => Preview (Items.IndexOf (item));
						item.GotFocus += (_, _) => Preview (Items.IndexOf (item));
						item.Click += OnInsertTable;
						Items.Add (item);
					}
				}
			}

			Preview (0);
			((MenuItem) Items[0]!).Focus ();
		}

		void Preview (int index)
		{
			if (index < 0)
				return;

			current = index;
			Tag = ((MenuItem) Items[index]!).Header;

			for (int i = 0; i < Items.Count; i++)
				((MenuItem) Items[i]!).Classes.Set ("on", i / TablePickerSize <= index / TablePickerSize && i % TablePickerSize <= index % TablePickerSize);
		}

		void OnTablePickerKeyDown (object? sender, KeyEventArgs e)
		{
			if (customTable?.IsFocused == true)
				return;

			if ((e.Key == Key.Down && current >= Items.Count - TablePickerSize) || e.Key == Key.Tab) {
				customTable?.Focus ();
				e.Handled = true;
				return;
			}

			int offset = e.Key switch {
				Key.Up => current >= TablePickerSize ? -TablePickerSize : 0,
				Key.Down => current < Items.Count - TablePickerSize ? TablePickerSize : 0,
				Key.Left => current % TablePickerSize > 0 ? -1 : 0,
				Key.Right => current % TablePickerSize < TablePickerSize - 1 ? 1 : 0,
				_ => 0
			};

			if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right) {
				Preview (current + offset);
				((MenuItem) Items[current]!).Focus ();
				e.Handled = true;
			} else if (e.Key is Key.Enter or Key.Space) {
				e.Handled = true;
				Insert (current);
			}
		}

		void OnInsertTable (object? sender, RoutedEventArgs e)
		{
			if (sender is MenuItem item)
				Insert (Items.IndexOf (item));
		}

		void Insert (int index)
		{
			Close ();

			if (index >= 0)
				Editor?.InsertTable (index / TablePickerSize + 1, index % TablePickerSize + 1);

			Editor?.FocusEditor ();
		}

		async void OnCustomTable (object? sender, RoutedEventArgs e)
		{
			var editor = Editor;
			Close ();

			if (editor == null || TopLevel.GetTopLevel (editor) is not Window owner)
				return;

			var dialog = new InsertTableWindow ();

			if (await dialog.ShowDialog<bool?> (owner) == true)
				editor.InsertTable (dialog.Rows, dialog.Columns);

			editor.FocusEditor ();
		}
	}
}
