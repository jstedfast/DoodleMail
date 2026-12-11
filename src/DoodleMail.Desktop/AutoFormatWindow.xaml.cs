// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits automatic formatting options for message composition.
	/// </summary>
	internal partial class AutoFormatWindow : Window
	{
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

		void OnAccept (object sender, RoutedEventArgs e)
		{
			DialogResult = true;
		}
	}
}
