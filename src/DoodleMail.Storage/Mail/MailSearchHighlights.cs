// SPDX-License-Identifier: GPL-3.0-only

using MailKit.Search;

namespace DoodleMail.Storage {
	/// <summary>
	/// Locates positive literal search terms in the fields shown in a message list.
	/// </summary>
	/// <remarks>
	/// Use the parsed plan for the result folder, not the text currently being edited.
	/// Highlights explain occurrences in a result; they do not decide whether a message matches.
	/// </remarks>
	public sealed class MailSearchHighlights
	{
		readonly Dictionary<SearchTerm, HashSet<string>> terms = new Dictionary<SearchTerm, HashSet<string>> ();

		/// <summary>
		/// Collects displayable terms from both attachment branches of a resolved search.
		/// </summary>
		public MailSearchHighlights (MailSearchPlan plan)
		{
			ArgumentNullException.ThrowIfNull (plan);

			Collect (plan.WithAttachments, false);

			if (plan.WithoutAttachments != plan.WithAttachments)
				Collect (plan.WithoutAttachments, false);
		}

		void Collect (SearchQuery? query, bool negated)
		{
			if (query is BinarySearchQuery binary) {
				Collect (binary.Left, negated);
				Collect (binary.Right, negated);
			} else if (query is UnarySearchQuery { Term: SearchTerm.Not } not) {
				Collect (not.Operand, !negated);
			} else if (!negated && query is HeaderSearchQuery header) {
				switch (header.Field.ToUpperInvariant ()) {
				case "SUBJECT": Add (SearchTerm.SubjectContains, header.Value); break;
				case "FROM": Add (SearchTerm.FromContains, header.Value); break;
				case "TO": Add (SearchTerm.ToContains, header.Value); break;
				}
			} else if (!negated && query is TextSearchQuery text &&
				text.Term is SearchTerm.SubjectContains or SearchTerm.FromContains or SearchTerm.ToContains or SearchTerm.BodyContains) {
				Add (text.Term, text.Text);
			}
		}

		void Add (SearchTerm field, string value)
		{
			if (value.Length == 0)
				return;

			if (!terms.TryGetValue (field, out var values))
				terms.Add (field, values = new HashSet<string> (StringComparer.OrdinalIgnoreCase));

			values.Add (field == SearchTerm.BodyContains ? value : value.Normalize ());
		}

		/// <summary>
		/// Extracts a bounded window around a body hit without splitting a UTF-16 surrogate pair.
		/// </summary>
		internal static string Excerpt (string text, int index)
		{
			int start = Math.Max (0, index - 24);
			int end = Math.Min (text.Length, index + 160);

			if (start > 0 && char.IsLowSurrogate (text[start]))
				start--;

			if (end < text.Length && char.IsLowSurrogate (text[end]))
				end++;

			return (start > 0 ? "\u2026" : "") + text[start..end].Trim () + (end < text.Length ? "\u2026" : "");
		}

		static int FirstMatch (HashSet<string> values, string text)
		{
			int first = text.Length;

			foreach (var value in values) {
				int index = text.IndexOf (value, StringComparison.OrdinalIgnoreCase);

				if (index >= 0)
					first = Math.Min (first, index);
			}

			return first;
		}

		/// <summary>
		/// Checks whether a cached body excerpt could explain a result better than its preview.
		/// </summary>
		/// <param name="preview">The displayed preview, or null if it is not available.</param>
		/// <returns>True only when there are body terms and none appear in the preview.</returns>
		public bool NeedsBodyExcerpt (string? preview)
		{
			return terms.TryGetValue (SearchTerm.BodyContains, out var values) &&
				(string.IsNullOrEmpty (preview) || FirstMatch (values, preview) == preview.Length);
		}

		/// <summary>
		/// Extracts context around the first positive body term without collecting every occurrence.
		/// </summary>
		/// <param name="text">Decoded, visible text from one body part.</param>
		/// <returns>A bounded excerpt or null if the text contains no displayable match.</returns>
		public string? BodyExcerpt (string text)
		{
			if (!terms.TryGetValue (SearchTerm.BodyContains, out var values))
				return null;

			int first = FirstMatch (values, text);

			return first == text.Length ? null : Excerpt (text, first);
		}

		/// <summary>
		/// Finds nonoverlapping display ranges, combining intersecting occurrences of any positive term.
		/// </summary>
		/// <param name="field">Subject, From, To or body search term corresponding to the displayed field.</param>
		/// <param name="text">The decoded field or available preview, never raw HTML.</param>
		/// <returns>Display text and UTF-16 ranges within it. Body previews start near the first hit.</returns>
		public (string Text, IReadOnlyList<(int Start, int Length)> Matches) Find (SearchTerm field, string text)
		{
			if (!terms.TryGetValue (field, out var values))
				return (text, []);

			if (field == SearchTerm.BodyContains) {
				int first = FirstMatch (values, text);

				if (first == text.Length)
					return (text, []);

				if (first > 25)
					text = Excerpt (text, first);
			} else {
				text = text.Normalize ();
			}

			var ranges = new List<(int Start, int Length)> ();

			foreach (var value in values) {
				int next = 0;

				while ((next = text.IndexOf (value, next, StringComparison.OrdinalIgnoreCase)) >= 0) {
					ranges.Add ((next, value.Length));
					next++;
				}
			}

			ranges.Sort ();
			int count = 0;

			for (int i = 0; i < ranges.Count; i++) {
				var (start, length) = ranges[i];

				if (count == 0 || start > ranges[count - 1].Start + ranges[count - 1].Length) {
					ranges[count++] = (start, length);
				} else {
					var previous = ranges[count - 1];

					ranges[count - 1] = (previous.Start, Math.Max (previous.Length, start + length - previous.Start));
				}
			}

			ranges.RemoveRange (count, ranges.Count - count);
			return (text, ranges);
		}
	}
}
