// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Chooses a readable typeface for a font picker label.
	/// </summary>
	/// <remarks>
	/// The picker previews a family in its own face only if it can render its name;
	/// symbol fonts and missing glyphs fall back to the system message font.
	/// </remarks>
	public sealed class FontPreviewConverter : IValueConverter
	{
		readonly Dictionary<string, FontFamily> previews = new Dictionary<string, FontFamily> ();

		static FontFamily Preview (string name)
		{
			var family = new FontFamily (name);

			// Symbol fonts and families that cannot draw their own name fall back to the interface font.
			if (!FontManager.Current.TryGetGlyphTypeface (new Typeface (family), out var glyphs) ||
				!string.Equals (glyphs.FamilyName, family.Name, StringComparison.OrdinalIgnoreCase))
				return SystemTheme.MessageFontFamily;

			foreach (var rune in name.EnumerateRunes ()) {
				if (!Rune.IsWhiteSpace (rune) && (!glyphs.CharacterToGlyphMap.TryGetGlyph (rune.Value, out var glyph) || glyph == 0))
					return SystemTheme.MessageFontFamily;
			}
			return family;
		}

		/// <summary>
		/// Chooses a readable typeface for a font family label.
		/// </summary>
		/// <remarks>
		/// The selected family name stays unchanged even if the preview uses the system font. Glyph checks are cached by family name.
		/// </remarks>
		/// <param name="value">The font family name from the picker.</param>
		/// <param name="targetType">Binding target type; unused.</param>
		/// <param name="parameter">Optional binding parameter; unused.</param>
		/// <param name="culture">Binding culture; unused.</param>
		/// <returns>The family to preview, or the system message font when the name cannot be rendered.</returns>
		public object? Convert (object? value, Type targetType, object? parameter, CultureInfo culture)
		{
			if (value is not string name || name.Length == 0)
				return SystemTheme.MessageFontFamily;
			if (!previews.TryGetValue (name, out var family))
				previews[name] = family = Preview (name);
			return family;
		}

		/// <summary>
		/// Rejects conversion from the display value back to the source.
		/// </summary>
		/// <remarks>
		/// Different unreadable font names can produce the same fallback typeface, so the preview cannot identify the selected family.
		/// </remarks>
		/// <param name="value">The displayed value; ignored.</param>
		/// <param name="targetType">Binding target type; unused.</param>
		/// <param name="parameter">Optional binding parameter; unused.</param>
		/// <param name="culture">Binding culture; unused.</param>
		/// <returns>This one-way converter does not return a source value.</returns>
		/// <exception cref="NotSupportedException">
		/// A preview typeface cannot be converted back to a selection.
		/// </exception>
		public object? ConvertBack (object? value, Type targetType, object? parameter, CultureInfo culture)
		{
			throw new NotSupportedException ();
		}
	}
}
