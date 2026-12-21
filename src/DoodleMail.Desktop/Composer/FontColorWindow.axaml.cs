// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Previews a custom RGB color for text in the HTML composer.
	/// </summary>
	/// <remarks>
	/// Show it with <c>ShowDialog&lt;bool?&gt;</c>; it closes with <see langword="true"/> when accepted, and
	/// <see cref="SelectedColor"/> then holds the chosen color.
	/// </remarks>
	internal partial class FontColorWindow : Window
	{
		/// <summary>
		/// Creates the chooser for the XAML previewer, starting from black.
		/// </summary>
		/// <remarks>
		/// This overload does not consult the current selection in the editor.
		/// </remarks>
		public FontColorWindow () : this (Colors.Black)
		{
		}

		/// <summary>
		/// Initializes the chooser with the current text color selected for replacement.
		/// </summary>
		/// <remarks>
		/// The chooser ignores the alpha channel and selects the six hexadecimal RGB digits and their prefix on opening.
		/// </remarks>
		/// <param name="current">The text color to preview before any edits.</param>
		internal FontColorWindow (Color current)
		{
			InitializeComponent ();
			Hex.Text = $"#{current.R:X2}{current.G:X2}{current.B:X2}";
			Opened += (_, _) => { Hex.Focus (); Hex.SelectAll (); };
		}

		/// <summary>
		/// Gets the opaque RGB color selected when the dialog is accepted.
		/// </summary>
		/// <value>The last valid RGB value entered in the preview field.</value>
		internal Color SelectedColor { get; private set; }

		void OnColorChanged (object? sender, TextChangedEventArgs e)
		{
			var digits = (Hex.Text ?? "").AsSpan ();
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

		void OnAccept (object? sender, RoutedEventArgs e)
		{
			Close (true);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}
	}
}
