// SPDX-License-Identifier: GPL-3.0-only

namespace VCardKit {
	/// <summary>
	/// Identifies the wire format of a contact card.
	/// </summary>
	public enum VCardVersion
	{
		/// <summary>
		/// Versit vCard 2.1 (read only).
		/// </summary>
		V2_1,

		/// <summary>
		/// vCard 3.0 (RFC 2425 and RFC 2426).
		/// </summary>
		V3_0,

		/// <summary>
		/// vCard 4.0 (RFC 6350).
		/// </summary>
		V4_0
	}

	/// <summary>
	/// An ordered collection of content lines belonging to one contact.
	/// </summary>
	public sealed class VCard
	{
		/// <summary>
		/// Creates an empty card for the specified wire format.
		/// </summary>
		public VCard (VCardVersion version)
		{
			Version = version;
		}

		/// <summary>
		/// Gets the original or explicitly chosen format.
		/// </summary>
		public VCardVersion Version { get; }

		/// <summary>
		/// Gets the ordered properties, excluding BEGIN, VERSION and END.
		/// </summary>
		public List<VCardProperty> Properties { get; } = [];

		/// <summary>
		/// Adds a property with one value per component. Pass decoded text, not escaped wire syntax.
		/// </summary>
		public VCardProperty Add (string name, params string[] components)
		{
			var property = new VCardProperty (name);

			foreach (var component in components)
				property.Components.Add ([component]);

			Properties.Add (property);

			return property;
		}
	}

	/// <summary>
	/// A property with its group, parameters and decoded value.
	/// </summary>
	public sealed class VCardProperty
	{
		/// <summary>
		/// Creates a property, normalizing its case-insensitive name to upper case.
		/// </summary>
		public VCardProperty (string name)
		{
			VCardSyntax.ValidateToken (name);
			Name = name.ToUpperInvariant ();
		}

		/// <summary>
		/// Gets the property name without any group prefix.
		/// </summary>
		public string Name { get; }

		/// <summary>
		/// Gets or sets the optional group prefix, such as item1.
		/// </summary>
		public string? Group { get; set; }

		/// <summary>
		/// Gets the decoded parameter values indexed by case-insensitive parameter name.
		/// </summary>
		public Dictionary<string, List<string>> Parameters { get; } = new Dictionary<string, List<string>> (StringComparer.OrdinalIgnoreCase);

		/// <summary>
		/// Gets the semicolon-delimited components, each containing its comma-delimited values where allowed.
		/// </summary>
		/// <remarks>
		/// For N:Doe;Jane,Jo;;; the family name is Components[0][0], and both given names
		/// belong to Components[1]. The three trailing empty components retain their positions.
		/// </remarks>
		public List<List<string>> Components { get; } = [];

		/// <summary>
		/// Gets the first value of the first component, or an empty string if absent.
		/// </summary>
		public string Value => Components.FirstOrDefault ()?.FirstOrDefault () ?? "";

		/// <summary>
		/// Gets or sets the decoded bytes of an inline binary property.
		/// </summary>
		public byte[]? Binary { get; set; }

		/// <summary>
		/// Gets or sets an embedded AGENT card, distinct from top-level contacts.
		/// </summary>
		public VCard? Agent { get; set; }
	}

	internal static class VCardSyntax
	{
		/// <summary>
		/// Rejects invalid property, group, and parameter identifiers.
		/// </summary>
		internal static void ValidateToken (string token)
		{
			if (string.IsNullOrEmpty (token) || token.Any (c => !char.IsAsciiLetterOrDigit (c) && c != '-'))
				throw new FormatException ("Invalid vCard identifier.");
		}

		/// <summary>
		/// Identifies structured text properties.
		/// </summary>
		internal static bool IsStructured (string name) => name is "ADR" or "N" or "ORG" or "GENDER";

		/// <summary>
		/// Identifies lists of text values.
		/// </summary>
		internal static bool IsList (string name) => name is "CATEGORIES" or "NICKNAME";

		/// <summary>
		/// Identifies structured properties whose components can themselves contain lists.
		/// </summary>
		internal static bool IsComponentList (string name) => name is "N" or "ADR";

		/// <summary>
		/// Selects text escaping from the explicit VALUE parameter or the property's version-specific default.
		/// </summary>
		internal static bool IsText (VCardProperty property, VCardVersion version)
		{
			if (property.Parameters.TryGetValue ("VALUE", out var types) && types.Count != 0)
				return types[0].Equals ("text", StringComparison.OrdinalIgnoreCase);

			return property.Name switch {
				"URL" or "SOURCE" or "IMPP" or "GEO" or "BDAY" or "ANNIVERSARY" or "REV" or "LANG" or "CLIENTPIDMAP" or
				"PHOTO" or "LOGO" or "SOUND" or "FBURL" or "CALADRURI" or "CALURI" or "MEMBER" or "RELATED" => false,
				"UID" or "KEY" => version != VCardVersion.V4_0,
				"TZ" => version == VCardVersion.V4_0,
				_ => true
			};
		}
	}
}
