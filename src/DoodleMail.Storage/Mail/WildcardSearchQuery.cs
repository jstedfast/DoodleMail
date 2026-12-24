// SPDX-License-Identifier: GPL-3.0-only

using MailKit.Search;

namespace DoodleMail.Storage {
	/// <summary>
	/// Matches an unquoted word with an asterisk at either or both ends, or an exact mailbox domain.
	/// </summary>
	sealed class WildcardSearchQuery : FieldSearchQuery
	{
		readonly bool leading, trailing;
		readonly string literal;

		WildcardSearchQuery (string name, string pattern, bool domain) : base (name)
		{
			AddressOnly = domain;
			leading = pattern[0] == '*';
			trailing = pattern[^1] == '*';
			literal = pattern.Trim ('*');
		}

		/// <summary>
		/// Gets the substring that every matching word or mailbox must contain.
		/// </summary>
		internal override IEnumerable<string> RequiredLiterals => [literal];

		/// <summary>
		/// Recognizes a single word with one or two edge stars, leaving punctuation and standalone stars literal.
		/// </summary>
		internal static bool IsWordPattern (string value)
		{
			int start = value.StartsWith ('*') ? 1 : 0;
			int end = value.EndsWith ('*') ? value.Length - 1 : value.Length;

			return end > start && (start != 0 || end != value.Length) && Tokenize (value).FirstOrDefault () == (start, end - start);
		}

		/// <summary>
		/// Creates a portable field predicate or returns null to preserve the field's existing syntax.
		/// </summary>
		internal static SearchQuery? Create (MailSearchOperator? field, string value)
		{
			bool address = field is { ValueKind: SearchValueKind.Address, Requirement: SearchRequirement.None };

			if (!address && field != null && field.Name is not ("subject" or "body"))
				return null;

			bool domain = address && value.StartsWith ("*@", StringComparison.Ordinal) && Uri.CheckHostName (value[2..]) == UriHostNameType.Dns;

			if (!domain && !IsWordPattern (value))
				return null;

			return Expand (field?.Name, name => new WildcardSearchQuery (name, value, domain));
		}

		bool MatchesWord (ReadOnlySpan<char> word)
		{
			if (!leading)
				return word.StartsWith (literal, StringComparison.OrdinalIgnoreCase);

			return trailing ? word.Contains (literal, StringComparison.OrdinalIgnoreCase) : word.EndsWith (literal, StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>
		/// Tests a single decoded field, stopping at the first matching word or mailbox.
		/// </summary>
		public override bool IsMatch (string text) => Match (text).Matched;

		/// <summary>
		/// Finds the first match and optionally records complete matching words or the mailbox domain.
		/// </summary>
		internal override (bool Matched, int Offset) Match (string text, List<(int Start, int Length)>? ranges = null)
		{
			if (AddressOnly) {
				int offset = text.Length - literal.Length;

				if (offset <= 0 || !text.EndsWith (literal, StringComparison.OrdinalIgnoreCase))
					return (false, -1);

				ranges?.Add ((offset, literal.Length));
				return (true, offset);
			}

			int first = -1;

			foreach (var (start, length) in Tokenize (text)) {
				if (!MatchesWord (text.AsSpan (start, length)))
					continue;

				if (ranges == null)
					return (true, start);

				if (first < 0)
					first = start;

				ranges.Add ((start, length));
			}

			return (first >= 0, first);
		}
	}
}
