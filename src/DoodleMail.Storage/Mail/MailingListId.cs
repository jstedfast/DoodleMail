// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Reads the stable RFC 2919 identifier of a mailing list, independently of its display name.
	/// </summary>
	/// <remarks>
	/// Use <see cref="FromHeader"/> for a message's List-Id field and <see cref="Normalize"/> for
	/// a search operand. Both preserve the identifier's case and omit its angle brackets.
	/// </remarks>
	public static class MailingListId
	{
		/// <summary>
		/// Validates a bare identifier or an identifier enclosed in angle brackets.
		/// </summary>
		/// <remarks>
		/// Surrounding spaces and tabs are ignored. The identifier must contain a list label and a
		/// namespace separated by a dot, with no empty components and at most 255 characters overall.
		/// </remarks>
		/// <param name="value">The identifier entered by the user, not a complete header with a display name.</param>
		/// <returns>The bare identifier in its original case, or null for invalid input.</returns>
		public static string? Normalize (string? value)
		{
			var id = value.AsSpan ().Trim (" \t");

			if (id.Length > 1 && id[0] == '<' && id[^1] == '>')
				id = id[1..^1];

			int lastDot = id.LastIndexOf ('.');
			if (id.Length > 255 || lastDot <= 0 || lastDot == id.Length - 1 ||
				id[0] == '.' || id.Contains ("..", StringComparison.Ordinal))
				return null;

			// The list label is dot-atom text; the final namespace component is a DNS label.
			for (int i = 0; i < id.Length; i++) {
				if (char.IsAsciiLetterOrDigit (id[i]) || id[i] == '-' ||
					(i <= lastDot && ".!#$%&'*+/=?^_`{|}~".Contains (id[i])))
					continue;

				return null;
			}

			return id[lastDot + 1] == '-' || id[^1] == '-' ? null : id.ToString ();
		}

		/// <summary>
		/// Extracts the bracketed identifier from a List-Id field value, ignoring the display name.
		/// </summary>
		/// <remarks>
		/// The identifier must end the field apart from trailing whitespace. Unbalanced quotes or
		/// comments and extra unquoted angle brackets in the preceding text invalidate the field.
		/// </remarks>
		/// <param name="header">The header value, optionally folded; do not include the field name.</param>
		/// <returns>The bare identifier in its original case, or null if no bracketed identifier can be read.</returns>
		public static string? FromHeader (string? header)
		{
			var value = header.AsSpan ().TrimEnd (" \t\r\n");
			int start = value.LastIndexOf ('<');

			if (start < 0 || value[^1] != '>')
				return null;

			bool quoted = false;
			int comments = 0;
			for (int i = 0; i < start; i++) {
				char c = value[i];

				if (c == '\r' && i + 1 < start && value[i + 1] == '\n')
					c = value[++i];
				if (c == '\n' && i + 1 < start && value[i + 1] is ' ' or '\t')
					continue;
				if (char.IsControl (c) && c != '\t')
					return null;

				if (c == '\\' && (quoted || comments != 0) && i + 1 < start && !char.IsControl (value[i + 1]))
					i++;
				else if (c == '"' && comments == 0)
					quoted = !quoted;
				else if (c == '(' && !quoted)
					comments++;
				else if (c == ')' && !quoted && comments > 0)
					comments--;
				else if (!quoted && comments == 0 && c is '<' or '>')
					return null;
			}

			if (quoted || comments != 0)
				return null;

			return Normalize (value[start..].ToString ());
		}
	}
}
