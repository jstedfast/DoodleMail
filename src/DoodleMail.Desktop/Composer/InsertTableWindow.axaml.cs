// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Chooses dimensions for a table in a rich-text message.
	/// </summary>
	/// <remarks>
	/// Show it with <c>ShowDialog&lt;bool?&gt;</c>; it closes with <see langword="true"/> when accepted, and
	/// <see cref="Columns"/> and <see cref="Rows"/> then hold valid dimensions.
	/// </remarks>
	internal partial class InsertTableWindow : Window
	{
		const int MaxColumns = 63, MaxRows = 500;

		/// <summary>
		/// Gets the accepted number of columns.
		/// </summary>
		/// <value>From 1 to 63 columns, or zero before acceptance.</value>
		internal int Columns { get; private set; }

		/// <summary>
		/// Gets the accepted number of rows.
		/// </summary>
		/// <value>From 1 to 500 rows, or zero before acceptance.</value>
		internal int Rows { get; private set; }

		/// <summary>
		/// Opens with three rows and three columns, ready to edit the column count.
		/// </summary>
		/// <remarks>
		/// The Up and Down keys step the focused dimension, as the arrow buttons beside it do.
		/// </remarks>
		public InsertTableWindow ()
		{
			InitializeComponent ();
			ColumnCount.AddHandler (KeyDownEvent, OnDimensionKeyDown, RoutingStrategies.Tunnel);
			RowCount.AddHandler (KeyDownEvent, OnDimensionKeyDown, RoutingStrategies.Tunnel);
			Opened += (_, _) => { ColumnCount.Focus (); ColumnCount.SelectAll (); };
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

		void OnStepUp (object? sender, RoutedEventArgs e) => Step ((TextBox) ((Control) sender!).Tag!, 1);
		void OnStepDown (object? sender, RoutedEventArgs e) => Step ((TextBox) ((Control) sender!).Tag!, -1);

		void OnDimensionKeyDown (object? sender, KeyEventArgs e)
		{
			if (e.Key is Key.Up or Key.Down) {
				Step ((TextBox) sender!, e.Key == Key.Up ? 1 : -1);
				e.Handled = true;
			}
		}

		void OnAccept (object? sender, RoutedEventArgs e)
		{
			if (ReadDimension (ColumnCount, out int columns) && ReadDimension (RowCount, out int rows)) {
				Columns = columns;
				Rows = rows;
				Close (true);
			}
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}
	}
}
