// SPDX-License-Identifier: GPL-3.0-only

using System.Windows.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Provides installed font-family names for the mail font pickers.
	/// </summary>
	/// <remarks>
	/// The selectors share a distinct, culture-sorted list of family names; a preview fallback does not remove the original family from that list.
	/// </remarks>
	internal static class MailFontChoices
	{
		internal static readonly string[] Families = Fonts.SystemFontFamilies.Select (font => font.Source)
			.Distinct ().Order (StringComparer.CurrentCultureIgnoreCase).ToArray ();
	}
}
