// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits automatic formatting options for message composition.
	/// </summary>
	/// <remarks>
	/// Show it with <c>ShowDialog&lt;bool?&gt;</c>; it closes with <see langword="true"/> when accepted, and the caller
	/// then reads the check boxes (<c>Ordinals</c>, <c>Dashes</c>, <c>Fractions</c>, <c>BulletedLists</c>,
	/// <c>NumberedLists</c>, <c>HorizontalLines</c>, <c>EmojiSuggestions</c>).
	/// </remarks>
	internal partial class AutoFormatWindow : Window
	{
		/// <summary>
		/// Creates the dialog for the XAML previewer; the composer uses the overload that takes its settings.
		/// </summary>
		public AutoFormatWindow () : this (false, false, false, false, false, false, false)
		{
		}

		/// <summary>
		/// Opens the dialog with the composer's current replacement settings.
		/// </summary>
		internal AutoFormatWindow (bool superscriptOrdinals, bool replaceHyphens, bool replaceFractions, bool automaticBullets, bool automaticNumbering, bool automaticLines, bool suggestEmoji)
		{
			InitializeComponent ();
			Ordinals.IsChecked = superscriptOrdinals;
			Dashes.IsChecked = replaceHyphens;
			Fractions.IsChecked = replaceFractions;
			BulletedLists.IsChecked = automaticBullets;
			NumberedLists.IsChecked = automaticNumbering;
			HorizontalLines.IsChecked = automaticLines;
			EmojiSuggestions.IsChecked = suggestEmoji;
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
