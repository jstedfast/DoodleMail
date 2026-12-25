// SPDX-License-Identifier: GPL-3.0-only

using System.Text.RegularExpressions;
using MailKit;
using MailKit.Search;
using MimeKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Tests an attachment name or extension, a leaf media type, or the message's outer MIME protection.
	/// </summary>
	/// <remarks>
	/// This is a client-side filter, not an IMAP FILTER command. Resolve it from indexed values
	/// or BODYSTRUCTURE before submitting the remaining search terms to a server.
	/// </remarks>
	public sealed class MimeSearchQuery : FilterSearchQuery
	{
		readonly string value;
		readonly string[]? segments;
		readonly Regex? regex;

		/// <summary>
		/// Matches a regular expression against one filename, final extension or media type.
		/// </summary>
		internal MimeSearchQuery (string field, Regex pattern) : base (field)
		{
			regex = pattern;
			value = string.Empty;
		}

		/// <summary>
		/// Validates and normalizes a MIME filter operand once per search.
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
		/// Gets whether the filter tests the outer Content-Type rather than individual parts.
		/// </summary>
		internal bool IsProtection {
			get { return Name == "protection"; }
		}

		/// <summary>
		/// Gets a literal every matching filename must contain, or null for other MIME tests.
		/// </summary>
		internal string? FilenameLiteral {
			get {
				if (IsMimeType || IsProtection || regex != null)
					return null;

				if (Name == "ext")
					return "." + value;

				return segments?.MaxBy (segment => segment.Length) ?? value;
			}
		}

		/// <summary>
		/// Classifies the declared outer MIME wrapper without verifying signatures or decrypting content.
		/// </summary>
		/// <returns>Signed or encrypted in search syntax, or an empty string if neither is declared.</returns>
		internal static string GetProtection (ContentType? type)
		{
			if (type == null)
				return string.Empty;

			if (type.IsMimeType ("multipart", "signed"))
				return "signed";

			if (type.IsMimeType ("multipart", "encrypted"))
				return "encrypted";

			if (!type.IsMimeType ("application", "pkcs7-mime") && !type.IsMimeType ("application", "x-pkcs7-mime"))
				return string.Empty;

			return type.Parameters["smime-type"]?.Trim ().ToLowerInvariant () switch {
				"signed-data" => "signed",
				"enveloped-data" or "authenveloped-data" => "encrypted",
				_ => string.Empty
			};
		}

		/// <summary>
		/// Gets the declared protection of a message and, for a detached signature, its signed content.
		/// </summary>
		/// <remarks>
		/// Only inspect the first child of multipart/signed. Protected attachments do not protect
		/// the message. This neither verifies signatures nor examines encrypted content.
		/// </remarks>
		/// <returns>Empty, "signed", "encrypted" or "signed+encrypted".</returns>
		public static string DeclaredProtection (ContentType? outer, ContentType? firstChild)
		{
			if (outer?.IsMimeType ("multipart", "signed") == true && GetProtection (firstChild) == "encrypted")
				return "signed+encrypted";

			return GetProtection (outer);
		}

		/// <summary>
		/// Checks a single indexed value, never joining values from different parts.
		/// </summary>
		/// <param name="candidate">A decoded filename, media type without parameters or outer protection label.</param>
		/// <returns>Whether the value matches, ignoring case and Unicode composition differences.</returns>
		public bool Matches (string? candidate)
		{
			return Matches (candidate, null);
		}

		/// <summary>
		/// Tests one value and optionally records the literal spans of a matching filename.
		/// </summary>
		/// <remarks>
		/// Offsets refer to the trimmed, normalized name. A failed wildcard match leaves no spans.
		/// </remarks>
		internal bool Matches (string? candidate, List<(int Start, int Length)>? ranges)
		{
			const StringComparison comparison = StringComparison.OrdinalIgnoreCase;

			if (string.IsNullOrWhiteSpace (candidate))
				return false;

			if (IsProtection)
				return candidate.Equals (value, comparison);

			if (regex != null) {
				var input = candidate.Trim ().Normalize ();
				int offset = Name == "ext" ? input.LastIndexOf ('.') + 1 : 0;

				if (Name == "ext" && (offset == 0 || offset == input.Length))
					return false;

				bool matched = false;

				foreach (var hit in regex.EnumerateMatches (input.AsSpan (offset))) {
					if (ranges == null)
						return true;

					matched = true;

					if (hit.Length > 0)
						ranges.Add ((offset + hit.Index, hit.Length));
				}

				return matched;
			}

			if (IsMimeType) {
				return value.EndsWith ('*') ? candidate.AsSpan ().StartsWith (value.AsSpan (0, value.Length - 1), comparison) :
					candidate.Equals (value, comparison);
			}

			var name = candidate.Trim ().Normalize ();

			if (Name == "ext") {
				int dot = name.LastIndexOf ('.');

				if (dot < 0 || !name.AsSpan (dot + 1).Equals (value, comparison))
					return false;

				ranges?.Add ((dot + 1, value.Length));
				return true;
			}

			if (segments == null) {
				int first = name.IndexOf (value, comparison);

				if (first < 0)
					return false;

				if (ranges != null) {
					for (int index = first; index >= 0; index = name.IndexOf (value, index + 1, comparison))
						ranges.Add ((index, value.Length));
				}

				return true;
			}

			// Anchor both ends and consume each literal once, without regex backtracking.
			if (!name.StartsWith (segments[0], comparison) || !name.AsSpan (segments[0].Length).EndsWith (segments[^1], comparison))
				return false;

			int start = segments[0].Length;
			int end = name.Length - segments[^1].Length;
			int previous = ranges?.Count ?? 0;

			if (start != 0)
				ranges?.Add ((0, start));

			for (int i = 1; i < segments.Length - 1; i++) {
				if (segments[i].Length == 0)
					continue;

				int offset = name.IndexOf (segments[i], start, end - start, comparison);

				if (offset < 0) {
					ranges?.RemoveRange (previous, ranges.Count - previous);
					return false;
				}

				ranges?.Add ((offset, segments[i].Length));
				start = offset + segments[i].Length;
			}

			if (segments[^1].Length != 0)
				ranges?.Add ((end, segments[^1].Length));

			return true;
		}

		/// <summary>
		/// Tests an IMAP summary without downloading message content.
		/// </summary>
		/// <returns>Null if the body structure is unavailable, even for a negated search.</returns>
		public bool? MatchesStructure (IMessageSummary? summary)
		{
			if (summary?.Body == null)
				return null;

			if (IsProtection)
				return Matches (GetProtection (summary.Body.ContentType));

			return IsMimeType ? summary.BodyParts.Any (part => Matches (part.ContentType.MimeType)) :
				summary.Attachments.Any (part => Matches (part.FileName));
		}

		/// <summary>
		/// Determines whether a predicate contains a client-side MIME filter.
		/// </summary>
		/// <param name="query">An attachment branch, or null for an impossible branch.</param>
		/// <param name="typesOnly">Only consider tests requiring outer or leaf content types, not filenames.</param>
		/// <returns>True if the predicate needs the requested metadata.</returns>
		public static bool ContainsFilter (SearchQuery? query, bool typesOnly = false)
		{
			return query switch {
				MimeSearchQuery mime => !typesOnly || mime.IsMimeType || mime.IsProtection,
				BinarySearchQuery binary => ContainsFilter (binary.Left, typesOnly) || ContainsFilter (binary.Right, typesOnly),
				UnarySearchQuery unary => ContainsFilter (unary.Operand, typesOnly),
				_ => false
			};
		}
	}
}
