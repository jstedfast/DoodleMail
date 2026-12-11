// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Previews a custom RGB color for text in the HTML composer.
	/// </summary>
	internal partial class FontColorWindow : Window
	{
		/// <summary>
		/// Opens the chooser with the current text color selected for replacement.
		/// </summary>
		internal FontColorWindow (Color current)
		{
			InitializeComponent ();
			Hex.Text = $"#{current.R:X2}{current.G:X2}{current.B:X2}";
			Loaded += (_, _) => { Hex.Focus (); Hex.SelectAll (); };
		}

		/// <summary>
		/// Gets the opaque RGB color selected when the dialog is accepted.
		/// </summary>
		internal Color SelectedColor { get; private set; }

		void OnColorChanged (object sender, TextChangedEventArgs e)
		{
			var digits = Hex.Text.AsSpan ();
			if (digits.StartsWith ("#"))
				digits = digits[1..];

			if (digits.Length == 6 && int.TryParse (digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb)) {
				SelectedColor = Color.FromRgb ((byte) (rgb >> 16), (byte) (rgb >> 8), (byte) rgb);
				Preview.Background = new SolidColorBrush (SelectedColor);
				Accept.IsEnabled = true;
			} else {
				Preview.Background = null;
				Accept.IsEnabled = false;
			}
		}

		void OnAccept (object sender, RoutedEventArgs e)
		{
			DialogResult = true;
		}
	}
}
