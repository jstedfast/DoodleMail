// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Chooses dimensions for a table in a rich-text message.
	/// </summary>
	internal partial class InsertTableWindow : Window
	{
		const int MaxColumns = 63, MaxRows = 500;

		/// <summary>
		/// Gets the accepted number of columns.
		/// </summary>
		internal int Columns { get; private set; }

		/// <summary>
		/// Gets the accepted number of rows.
		/// </summary>
		internal int Rows { get; private set; }

		/// <summary>
		/// Opens with three rows and three columns, ready to edit the column count.
		/// </summary>
		internal InsertTableWindow ()
		{
			InitializeComponent ();
			Loaded += (_, _) => { ColumnCount.Focus (); ColumnCount.SelectAll (); };
		}

		int Maximum (TextBox field) => field == ColumnCount ? MaxColumns : MaxRows;

		bool ReadDimension (TextBox field, out int value)
		{
			if (int.TryParse (field.Text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 1 && value <= Maximum (field))
				return true;

			Feedback.Text = $"Enter a whole number from 1 to {Maximum (field)} for {(field == ColumnCount ? "columns" : "rows")}.";
			field.Focus ();
			field.SelectAll ();
			return false;
		}

		void Step (TextBox field, int delta)
		{
			if (ReadDimension (field, out int value)) {
				field.Text = Math.Clamp (value + delta, 1, Maximum (field)).ToString (CultureInfo.InvariantCulture);
				Feedback.Text = "";
				field.Focus ();
				field.SelectAll ();
			}
		}

		void OnStepUp (object sender, RoutedEventArgs e) => Step ((TextBox) ((FrameworkElement) sender).TemplatedParent, 1);
		void OnStepDown (object sender, RoutedEventArgs e) => Step ((TextBox) ((FrameworkElement) sender).TemplatedParent, -1);

		void OnDimensionKeyDown (object sender, KeyEventArgs e)
		{
			if (e.Key is Key.Up or Key.Down) {
				Step ((TextBox) sender, e.Key == Key.Up ? 1 : -1);
				e.Handled = true;
			}
		}

		void OnAccept (object sender, RoutedEventArgs e)
		{
			if (ReadDimension (ColumnCount, out int columns) && ReadDimension (RowCount, out int rows)) {
				Columns = columns;
				Rows = rows;
				DialogResult = true;
			}
		}
	}
}
