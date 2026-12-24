// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text;
using MailKit.Search;

namespace DoodleMail.Storage {
	/// <summary>
	/// Matches two nonoverlapping word sequences in one decoded field or visible body part.
	/// </summary>
	sealed class ProximitySearchQuery : FieldSearchQuery
	{
		readonly Phrase left, right;
		readonly int distance;
		readonly bool ordered;

		ProximitySearchQuery (string name, Phrase left, Phrase right, int distance, bool ordered) : base (name)
		{
			this.left = left;
			this.right = right;
			this.distance = distance;
			this.ordered = ordered;
		}

		/// <summary>
		/// Shares the parsed phrases across all searchable fields of one operand.
		/// </summary>
		internal static SearchQuery Create (string? field, string first, string second, int distance, bool ordered)
		{
			var left = new Phrase (first);
			var right = new Phrase (second);

			return Expand (field, name => new ProximitySearchQuery (name, left, right, distance, ordered));
		}

		/// <summary>
		/// Gets the required words for conservative substring index lookups.
		/// </summary>
		internal IEnumerable<string> Words {
			get { return left.Words.Concat (right.Words); }
		}

		static IEnumerable<(int Start, int Length)> Tokenize (string text)
		{
			int start = -1, offset = 0;

			foreach (var rune in text.EnumerateRunes ()) {
				if (Rune.IsLetterOrDigit (rune)) {
					if (start < 0)
						start = offset;
				} else if (start >= 0 && Rune.GetUnicodeCategory (rune) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)) {
					yield return (start, offset - start);
					start = -1;
				}

				offset += rune.Utf16SequenceLength;
			}

			if (start >= 0)
				yield return (start, offset - start);
		}

		readonly record struct Hit (int EndWord, int Start, int Length);

		sealed class Phrase
		{
			readonly int[] prefix;

			/// <summary>
			/// Gets the consecutive words required for one occurrence.
			/// </summary>
			internal string[] Words { get; }

			/// <summary>
			/// Precomputes matching prefixes so overlapping occurrences need no rescanning.
			/// </summary>
			internal Phrase (string text)
			{
				Words = Tokenize (text).Select (word => text.Substring (word.Start, word.Length)).ToArray ();
				if (Words.Length == 0)
					throw new FormatException ("Each proximity operand must contain a word.");

				prefix = new int[Words.Length];
				for (int i = 1; i < Words.Length; i++)
					prefix[i] = Advance (prefix[i - 1], Words[i]);
			}

			int Advance (int count, ReadOnlySpan<char> word)
			{
				while (!word.Equals (Words[count], StringComparison.OrdinalIgnoreCase)) {
					if (count == 0)
						return 0;

					count = prefix[count - 1];
				}

				return count + 1;
			}

			/// <summary>
			/// Yields exclusive word ends and UTF-16 display ranges, retaining only one phrase of offsets.
			/// </summary>
			internal IEnumerable<Hit> Hits (string text)
			{
				var starts = new int[Words.Length];
				int end = 0, count = 0;

				foreach (var (start, length) in Tokenize (text)) {
					starts[end++ % starts.Length] = start;
					count = Advance (count, text.AsSpan (start, length));
					if (count != Words.Length)
						continue;

					int first = starts[end % starts.Length];

					yield return new Hit (end, first, start + length - first);
					count = prefix[count - 1];
				}
			}
		}

		int FindOrdered (string text, Phrase before, Phrase after, List<(int Start, int Length)>? ranges)
		{
			using var earlier = before.Hits (text).GetEnumerator ();
			bool more = earlier.MoveNext ();
			int first = -1, lastEnd = -1;

			if (!more)
				return -1;

			foreach (var later in after.Hits (text)) {
				int start = later.EndWord - after.Words.Length;
				int minimum = start - distance;

				// Consume each earlier hit only once. Its end can still qualify later occurrences.
				while (more && earlier.Current.EndWord <= start) {
					var hit = earlier.Current;

					lastEnd = hit.EndWord;
					if (lastEnd >= minimum) {
						if (ranges == null)
							return hit.Start;

						if (first < 0)
							first = hit.Start;

						ranges.Add ((hit.Start, hit.Length));
					}

					more = earlier.MoveNext ();
				}

				if (lastEnd >= 0 && lastEnd >= minimum)
					ranges?.Add ((later.Start, later.Length));
				else if (!more)
					break;
			}

			return first;
		}

		/// <summary>
		/// Tests whether either permitted order has a pair within the requested word gap.
		/// </summary>
		public override bool IsMatch (string text)
		{
			return FindOrdered (text, left, right, null) >= 0 || (!ordered && FindOrdered (text, right, left, null) >= 0);
		}

		/// <summary>
		/// Finds the earliest participating phrase, optionally collecting both ends of every matching pair.
		/// </summary>
		internal override (bool Matched, int Offset) Match (string text, List<(int Start, int Length)>? ranges = null)
		{
			int first = FindOrdered (text, left, right, ranges);

			if (!ordered && (first != 0 || ranges != null)) {
				int reverse = FindOrdered (text, right, left, ranges);

				if (first < 0 || (reverse >= 0 && reverse < first))
					first = reverse;
			}

			return (first >= 0, first);
		}
	}
}
