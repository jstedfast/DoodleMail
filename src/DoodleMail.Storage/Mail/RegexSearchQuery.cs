// SPDX-License-Identifier: GPL-3.0-only

using System.Text.RegularExpressions;
using MailKit.Search;

namespace DoodleMail.Storage {
	/// <summary>
	/// Matches one decoded message field locally. Never send this filter to an IMAP server.
	/// </summary>
	public sealed class RegexSearchQuery : FieldSearchQuery
	{
		/// <summary>
		/// Gets the pattern shared by the alternatives of one search operand.
		/// </summary>
		public Regex Pattern { get; }

		/// <summary>
		/// Creates a filter for a single field, validating custom header names before any fetch.
		/// </summary>
		internal RegexSearchQuery (string name, Regex pattern, string? header = null) : base (name, header)
		{
			Pattern = pattern;
		}

		/// <summary>
		/// Tests one field value, including patterns that match an empty range.
		/// </summary>
		public override bool IsMatch (string text) => Pattern.IsMatch (text);

		/// <summary>
		/// Finds the first visible match and optionally collects all nonempty ranges.
		/// </summary>
		internal override (bool Matched, int Offset) Match (string text, List<(int Start, int Length)>? ranges = null)
		{
			bool matched = false;
			int first = -1;

			foreach (var hit in Pattern.EnumerateMatches (text)) {
				matched = true;
				if (hit.Length == 0)
					continue;

				if (ranges == null)
					return (true, hit.Index);

				if (first < 0)
					first = hit.Index;

				ranges.Add ((hit.Index, hit.Length));
			}

			return (matched, first);
		}

		/// <summary>
		/// Parses a non-backtracking pattern once and reports unsupported constructs as search syntax errors.
		/// </summary>
		internal static Regex Compile (string pattern)
		{
			try {
				return new Regex (pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds (2));
			} catch (Exception ex) when (ex is ArgumentException or NotSupportedException) {
				throw new FormatException ("Invalid regular expression: " + ex.Message, ex);
			}
		}

		/// <summary>
		/// Expands multi-field conditions without joining unrelated values into a single regex input.
		/// </summary>
		internal static SearchQuery Create (string? field, Regex pattern)
		{
			return Expand (field, name => new RegexSearchQuery (name, pattern));
		}
	}
}
