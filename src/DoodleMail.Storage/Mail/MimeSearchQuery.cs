// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Search;

namespace DoodleMail.Storage {
	/// <summary>
	/// Tests a decoded attachment filename, its final extension, or a MIME body part's media type.
	/// </summary>
	/// <remarks>
	/// This is a client-side filter, not an IMAP FILTER command. Resolve it from indexed values
	/// or BODYSTRUCTURE before submitting the remaining search terms to a server.
	/// </remarks>
	public sealed class MimeSearchQuery : FilterSearchQuery
	{
		readonly string value;
		readonly string[]? segments;

		/// <summary>
		/// Validates and normalizes a filename, extension or media-type operand once per search.
		/// </summary>
		internal MimeSearchQuery (string field, string pattern) : base (field)
		{
			value = pattern.Normalize ();

			if (string.IsNullOrWhiteSpace (value))
				throw new FormatException ($"Expected a value for {field}:.");

			if (field == "ext") {
				if (value.StartsWith ('.'))
					value = value[1..];

				if (value.Length == 0 || value.Any (c => char.IsWhiteSpace (c) || c is '.' or '*' or '?' or '/' or '\\'))
					throw new FormatException ("Expected a single extension for ext:, such as pdf.");
			} else if (IsMimeType) {
				int star = value.IndexOf ('*');

				if (!MimeKit.ContentType.TryParse (value, out var type) || !value.Equals (type.MimeType, StringComparison.OrdinalIgnoreCase) ||
					(star >= 0 && (star != value.Length - 1 || type.MediaSubtype != "*")))
					throw new FormatException ("Expected a type/subtype for mimetype:, such as application/pdf or image/*.");
			} else if (value.Contains ('*')) {
				segments = value.Split ('*');
			}
		}

		/// <summary>
		/// Gets whether the filter applies to all leaf MIME types rather than attachment filenames.
		/// </summary>
		public bool IsMimeType {
			get { return Name == "mimetype"; }
		}

		/// <summary>
		/// Checks a single filename or media type, never joining values from different parts.
		/// </summary>
		/// <param name="candidate">A decoded filename or a media type without parameters.</param>
		/// <returns>Whether the value matches, ignoring case and Unicode composition differences.</returns>
		public bool Matches (string? candidate)
		{
			const StringComparison comparison = StringComparison.OrdinalIgnoreCase;

			if (string.IsNullOrWhiteSpace (candidate))
				return false;

			if (IsMimeType)
				return value.EndsWith ('*') ? candidate.AsSpan ().StartsWith (value.AsSpan (0, value.Length - 1), comparison) :
					candidate.Equals (value, comparison);

			var name = candidate.Trim ().Normalize ().AsSpan ();

			if (Name == "ext") {
				int dot = name.LastIndexOf ('.');

				return dot >= 0 && name[(dot + 1)..].Equals (value, comparison);
			}

			if (segments == null)
				return name.Contains (value, comparison);

			// Anchor both ends and consume each literal once, without regex backtracking.
			if (!name.StartsWith (segments[0], comparison))
				return false;

			name = name[segments[0].Length..];
			for (int i = 1; i < segments.Length - 1; i++) {
				int offset = name.IndexOf (segments[i], comparison);

				if (offset < 0)
					return false;

				name = name[(offset + segments[i].Length)..];
			}

			return name.EndsWith (segments[^1], comparison);
		}

		/// <summary>
		/// Tests an IMAP summary without downloading message content.
		/// </summary>
		/// <returns>Null if the body structure is unavailable, even for a negated search.</returns>
		public bool? MatchesStructure (IMessageSummary? summary)
		{
			if (summary?.Body == null)
				return null;

			return IsMimeType ? summary.BodyParts.Any (part => Matches (part.ContentType.MimeType)) :
				summary.Attachments.Any (part => Matches (part.FileName));
		}

		/// <summary>
		/// Determines whether a predicate contains a client-side MIME filter.
		/// </summary>
		/// <param name="query">An attachment branch, or null for an impossible branch.</param>
		/// <param name="typesOnly">Only consider tests requiring media types, not filenames.</param>
		/// <returns>True if the predicate needs the requested metadata.</returns>
		public static bool ContainsFilter (SearchQuery? query, bool typesOnly = false)
		{
			return query switch {
				MimeSearchQuery mime => !typesOnly || mime.IsMimeType,
				BinarySearchQuery binary => ContainsFilter (binary.Left, typesOnly) || ContainsFilter (binary.Right, typesOnly),
				UnarySearchQuery unary => ContainsFilter (unary.Operand, typesOnly),
				_ => false
			};
		}
	}
}
