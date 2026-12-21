// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Provides installed font-family names for the mail font pickers.
	/// </summary>
	/// <remarks>
	/// The selectors share a distinct, culture-sorted list of family names; a preview fallback does not remove the original family from that list.
	/// </remarks>
	internal static class MailFontChoices
	{
		/// <summary>
		/// The installed family names captured when the picker list is first initialized, in display order.
		/// </summary>
		internal static readonly string[] Families = FontManager.Current.SystemFonts.Select (font => font.Name)
			.Distinct ().Order (StringComparer.CurrentCultureIgnoreCase).ToArray ();
	}
}
