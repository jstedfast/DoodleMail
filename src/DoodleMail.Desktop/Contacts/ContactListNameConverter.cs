// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia.Data.Converters;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Formats a contact list row without changing the provider's display name or the list's sort key.
	/// </summary>
	/// <remarks>
	/// The name order affects only contacts with both a given name and a family name.
	/// A single available name is displayed without punctuation.
	/// </remarks>
	internal sealed class ContactListNameConverter : IMultiValueConverter
	{
		/// <summary>
		/// Orders the available name parts, falling back to the cached display name for unstructured contacts.
		/// </summary>
		/// <param name="values">The cached contact followed by a flag that selects family-name-first formatting.</param>
		/// <param name="targetType">The requested binding type. The converter always produces text.</param>
		/// <param name="parameter">An optional binding parameter, not used for name formatting.</param>
		/// <param name="culture">The binding culture. The supplied flag, not the culture, controls name order.</param>
		/// <returns>The formatted name, or an empty string if the binding lacks a contact or does not supply two values.</returns>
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
