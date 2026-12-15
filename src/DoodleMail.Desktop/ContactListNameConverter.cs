// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia.Data.Converters;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Formats a contact list row without changing the provider's display name or the list's sort key.
	/// </summary>
	internal sealed class ContactListNameConverter : IMultiValueConverter
	{
		/// <summary>
		/// Orders the available name parts, falling back to the cached display name for unstructured contacts.
		/// </summary>
		public object Convert (IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
		{
			if (values.Count != 2 || values[0] is not CachedContact person)
				return string.Empty;

			var first = person.GivenName.Trim ();
			var last = person.FamilyName.Trim ();

			if (first.Length == 0)
				return last.Length == 0 ? person.Name : last;

			if (last.Length == 0)
				return first;

			return values[1] is true ? $"{last}, {first}" : $"{first} {last}";
		}
	}
}
