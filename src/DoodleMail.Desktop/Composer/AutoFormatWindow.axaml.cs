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
		/// <remarks>
		/// The preview starts with all replacements and suggestions disabled, independent of saved preferences.
		/// </remarks>
		public AutoFormatWindow () : this (false, false, false, false, false, false, false)
		{
		}

		/// <summary>
		/// Initializes the dialog with the composer's current replacement settings.
		/// </summary>
		/// <remarks>
		/// The check boxes edit a snapshot. The caller applies the choices to the editor only after acceptance.
		/// </remarks>
		/// <param name="superscriptOrdinals">Whether to raise ordinal suffixes as the user types.</param>
		/// <param name="replaceHyphens">Whether to replace typed hyphens with dashes.</param>
		/// <param name="replaceFractions">Whether to substitute fraction characters for typed fractions.</param>
		/// <param name="automaticBullets">Whether bullet markers start bulleted lists.</param>
		/// <param name="automaticNumbering">Whether number markers start numbered lists.</param>
		/// <param name="automaticLines">Whether repeated punctuation creates a horizontal rule.</param>
		/// <param name="suggestEmoji">Whether to offer emoji completions while typing.</param>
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
