// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes an operator completion for one snapshot of the search box.
	/// </summary>
	/// <param name="Start">The first character of the operator, after any negation.</param>
	/// <param name="End">The exclusive end of the replacement, including an existing colon.</param>
	/// <param name="Text">The spelling to insert, including the colon.</param>
	/// <param name="Description">What the operator matches and any server requirement.</param>
	/// <param name="Example">A complete search using this spelling.</param>
	internal sealed record SearchSuggestion (int Start, int End, string Text, string Description, string Example)
	{
		static bool IsNameCharacter (char c)
		{
			return char.IsAsciiLetterOrDigit (c) || c == '_';
		}

		static MailSearchOperator? FieldBefore (ReadOnlySpan<char> text)
		{
			text = text.TrimEnd ();

			if (text.IsEmpty || text[^1] != ':')
				return null;

			int start = text.Length - 1;

			while (start > 0 && IsNameCharacter (text[start - 1]))
				start--;

			return MailSearchOperator.Find (text[start..^1].ToString ());
		}

		// The parser requires a complete expression. Only track scopes that restrict
		// operator names in the unfinished expression to the left of the caret.
		static bool CanSuggest (ReadOnlySpan<char> before, out bool fuzzy)
		{
			int depth = 0, valueDepth = 0, fuzzyDepth = 0;
			bool quoted = false;

			for (int i = 0; i < before.Length; i++) {
				char c = before[i];

				if (quoted && c == '\\' && i + 1 < before.Length && before[i + 1] is '\\' or '"') {
					i++;
				} else if (c == '"') {
					quoted = !quoted;
				} else if (!quoted && c == '(') {
					var field = FieldBefore (before[..i]);

					depth++;

					if (valueDepth == 0 && field?.SupportsValueGroup == true)
						valueDepth = depth;

					if (fuzzyDepth == 0 && field?.ValueKind == SearchValueKind.FuzzyText)
						fuzzyDepth = depth;
				} else if (!quoted && c == ')' && depth > 0) {
					if (depth == valueDepth)
						valueDepth = 0;

					if (depth == fuzzyDepth)
						fuzzyDepth = 0;

					depth--;
				}
			}

			fuzzy = fuzzyDepth > 0;

			return !quoted && valueDepth == 0 && FieldBefore (before) == null;
		}

		/// <summary>
		/// Finds matching operator names and aliases without evaluating the search.
		/// </summary>
		/// <param name="text">The entire editable query.</param>
		/// <param name="caret">The insertion point at the end of a possible operator name.</param>
		/// <param name="syntax">The selected query dialect.</param>
		/// <param name="remote">Whether the search scope can include IMAP folders.</param>
		/// <returns>One suggestion per matching field, or an empty list in a value or phrase.</returns>
		internal static List<SearchSuggestion> Find (string text, int caret, SearchSyntax syntax, bool remote)
		{
			var matches = new List<SearchSuggestion> ();
			int start = caret;

			if (caret <= 0 || caret > text.Length ||
				(caret < text.Length && !char.IsWhiteSpace (text[caret]) && text[caret] is not (':' or ')' or '}')))
				return matches;

			while (start > 0 && IsNameCharacter (text[start - 1]))
				start--;

			int boundary = start > 0 && text[start - 1] == '-' ? start - 1 : start;

			if (start == caret || (boundary > 0 && !char.IsWhiteSpace (text[boundary - 1]) && text[boundary - 1] is not ('(' or '{')) ||
				!CanSuggest (text.AsSpan (0, boundary), out bool fuzzy))
				return matches;

			string prefix = text[start..caret];
			int end = caret < text.Length && text[caret] == ':' ? caret + 1 : caret;

			foreach (var field in MailSearchOperator.ForSyntax (syntax)) {
				if ((!remote && field.Requirement != SearchRequirement.None) || (fuzzy && !field.SupportsFuzzy))
					continue;

				var name = field.Name.StartsWith (prefix, StringComparison.OrdinalIgnoreCase) ? field.Name :
					field.Aliases.FirstOrDefault (alias => alias.StartsWith (prefix, StringComparison.OrdinalIgnoreCase));

				if (name == null)
					continue;

				var description = field.Requirement switch {
					SearchRequirement.Gmail => field.Description + " (Gmail only)",
					SearchRequirement.Fuzzy => field.Description + " (requires IMAP FUZZY)",
					_ => field.Description
				};
				var example = name + field.Example[field.Name.Length..];

				matches.Add (new SearchSuggestion (start, end, name + ":", description, example));
			}

			return matches;
		}
	}
}
