// SPDX-License-Identifier: GPL-3.0-only

using System.Text.RegularExpressions;
using MailKit.Search;

namespace DoodleMail.Storage {
	/// <summary>
	/// Locates positive literal and regular expression matches in message list fields.
	/// </summary>
	/// <remarks>
	/// Use the parsed plan for the result folder, not the text currently being edited.
	/// Highlights explain occurrences in a result; they do not decide whether a message matches.
	/// </remarks>
	public sealed class MailSearchHighlights
	{
		readonly Dictionary<SearchTerm, HashSet<string>> terms = new Dictionary<SearchTerm, HashSet<string>> ();
		readonly Dictionary<SearchTerm, HashSet<Regex>> patterns = [];
		readonly List<MimeSearchQuery> filenames = [];

		/// <summary>
		/// Collects displayable terms from both attachment branches of a resolved search.
		/// </summary>
		public MailSearchHighlights (MailSearchPlan plan)
		{
			ArgumentNullException.ThrowIfNull (plan);

			Collect (plan.WithAttachments, false, true);

			if (plan.WithoutAttachments != plan.WithAttachments)
				Collect (plan.WithoutAttachments, false, false);
		}

		void Collect (SearchQuery? query, bool negated, bool attached)
		{
			if (query is BinarySearchQuery binary) {
				Collect (binary.Left, negated, attached);
				Collect (binary.Right, negated, attached);
			} else if (query is UnarySearchQuery { Term: SearchTerm.Not } not) {
				Collect (not.Operand, !negated, attached);
			} else if (!negated && query is MailSearchPlan.ThreadQuery thread) {
				Collect (thread.Operand.WithAttachments, false, true);
				if (thread.Operand.WithoutAttachments != thread.Operand.WithAttachments)
					Collect (thread.Operand.WithoutAttachments, false, false);
			} else if (attached && !negated && query is MimeSearchQuery { Name: "filename" or "ext" } mime) {
				filenames.Add (mime);
			} else if (!negated && query is RegexSearchQuery regex) {
				var field = regex.HeaderName?.ToUpperInvariant () switch {
					null => SearchTerm.BodyContains,
					"SUBJECT" => SearchTerm.SubjectContains,
					"FROM" => SearchTerm.FromContains,
					"TO" => SearchTerm.ToContains,
					_ => SearchTerm.All
				};

				if (field != SearchTerm.All) {
					if (!patterns.TryGetValue (field, out var values))
						patterns.Add (field, values = []);

					values.Add (regex.Pattern);
				}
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

		/// <summary>
		/// Gets whether a positive filename or extension filter can explain an attachment match.
		/// </summary>
		public bool HasFilenameTerms {
			get { return filenames.Count != 0; }
		}

		/// <summary>
		/// Selects the first decoded attachment name matching a positive filename or extension filter.
		/// </summary>
		/// <returns>The normalized name, or null when no attachment explains the result.</returns>
		public string? MatchingAttachment (IEnumerable<string?> names)
		{
			foreach (var name in names) {
				foreach (var filter in filenames) {
					if (name != null && filter.Matches (name))
						return name.Trim ().Normalize ();
				}
			}

			return null;
		}

		/// <summary>
		/// Locates the literal portions of matching filename patterns, excluding wildcard spans.
		/// </summary>
		/// <param name="name">A normalized name returned by <see cref="MatchingAttachment"/>.</param>
		/// <returns>Nonoverlapping ranges, empty for a wildcard alone, or null for a different query.</returns>
		public IReadOnlyList<(int Start, int Length)>? FindAttachment (string name)
		{
			var ranges = new List<(int Start, int Length)> ();
			bool matched = false;

			foreach (var filter in filenames)
				matched |= filter.Matches (name, ranges);

			return matched ? Merge (ranges) : null;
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

		int FirstBodyMatch (string text)
		{
			int first = text.Length;

			if (terms.TryGetValue (SearchTerm.BodyContains, out var values)) {
				foreach (var value in values) {
					int index = text.IndexOf (value, StringComparison.OrdinalIgnoreCase);

					if (index >= 0)
						first = Math.Min (first, index);
				}
			}

			if (first == 0 || !patterns.TryGetValue (SearchTerm.BodyContains, out var expressions))
				return first;

			foreach (var pattern in expressions) {
				foreach (var hit in pattern.EnumerateMatches (text)) {
					if (hit.Length == 0)
						continue;

					first = Math.Min (first, hit.Index);
					break;
				}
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
			return (terms.ContainsKey (SearchTerm.BodyContains) || patterns.ContainsKey (SearchTerm.BodyContains)) &&
				(string.IsNullOrEmpty (preview) || FirstBodyMatch (preview) == preview.Length);
		}

		/// <summary>
		/// Extracts context around the first positive body term without collecting every occurrence.
		/// </summary>
		/// <param name="text">Decoded, visible text from one body part.</param>
		/// <returns>A bounded excerpt or null if the text contains no displayable match.</returns>
		public string? BodyExcerpt (string text)
		{
			int first = FirstBodyMatch (text);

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
			terms.TryGetValue (field, out var values);
			patterns.TryGetValue (field, out var expressions);

			if (values == null && expressions == null)
				return (text, []);

			if (field == SearchTerm.BodyContains) {
				int first = FirstBodyMatch (text);

				if (first == text.Length)
					return (text, []);

				if (first > 25)
					text = Excerpt (text, first);
			} else {
				text = text.Normalize ();
			}

			var ranges = new List<(int Start, int Length)> ();

			if (expressions != null) {
				foreach (var pattern in expressions) {
					foreach (var hit in pattern.EnumerateMatches (text)) {
						if (hit.Length > 0)
							ranges.Add ((hit.Index, hit.Length));
					}
				}
			}

			if (values != null) {
				foreach (var value in values) {
					int next = 0;

					while ((next = text.IndexOf (value, next, StringComparison.OrdinalIgnoreCase)) >= 0) {
						ranges.Add ((next, value.Length));
						next++;
					}
				}
			}

			return (text, Merge (ranges));
		}

		static List<(int Start, int Length)> Merge (List<(int Start, int Length)> ranges)
		{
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
			return ranges;
		}
	}
}
