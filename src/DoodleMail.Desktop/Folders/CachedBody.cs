// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Text;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Collects visible text for a page of cached messages without a server connection.
	/// Positions belong to the caller's page, never to an IMAP sequence.
	/// </summary>
	internal sealed partial class CachedBody
	{
		/// <summary>
		/// Gets the decoded, non-attachment text parts available for each position.
		/// </summary>
		internal List<(int Position, string Text)> Parts { get; } = [];

		/// <summary>
		/// Gets whether an IMAP original and some or all of its text sections were missing.
		/// A complete message with no readable text is not a cache miss.
		/// </summary>
		internal bool MissingImapText { get; private set; }

		/// <summary>
		/// Splits each part independently, leaving quoted reply lines out of semantic
		/// matching. For similar messages, also omit recognizable trailing footers
		/// before they can overlap a passage containing the topic.
		/// </summary>
		/// <remarks>
		/// Typed searches and background indexing retain the footer. The passage cache
		/// keys each variant by its actual text, not by message or passage position.
		/// </remarks>
		internal IEnumerable<(int Position, string Text)> Passages (Func<string, CancellationToken, IEnumerable<string>> split,
			CancellationToken cancellationToken, bool forSimilarity = false)
		{
			foreach (var (position, text) in Parts) {
				var body = WithoutQuotes (text, cancellationToken);

				if (forSimilarity)
					body = WithoutFooter (body);

				foreach (var passage in split (body, cancellationToken))
					yield return (position, passage);
			}
		}

		/// <summary>
		/// Supplies passages for messages being compared with a selected example.
		/// A long part can contribute one additional passage for its closing paragraph.
		/// </summary>
		/// <remarks>
		/// Candidates keep their best score, so the extra passage cannot count twice.
		/// Do not include it in the selected message's average or in typed searches.
		/// </remarks>
		internal IEnumerable<(int Position, string Text)> SimilarityCandidates (Func<string, CancellationToken, IEnumerable<string>> split,
			CancellationToken cancellationToken)
		{
			return Passages ((text, _) => WithClosingParagraph (text, split, cancellationToken), cancellationToken, forSimilarity: true);
		}

		static IEnumerable<string> WithClosingParagraph (string text, Func<string, CancellationToken, IEnumerable<string>> split,
			CancellationToken cancellationToken)
		{
			string? last = null;
			int count = 0;

			foreach (var passage in split (text, cancellationToken)) {
				count++;
				last = passage;
				yield return passage;
			}

			if (count > 1 && last != null) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (ClosingParagraph (last) is { } paragraph)
					yield return paragraph;
			}
		}

		static string? ClosingParagraph (string passage)
		{
			var text = passage.AsSpan ().Trim ();
			var prefix = text;
			int end;

			// Only split at a blank line inside the final encoder window. Keep
			// hard-wrapped lines together and don't score a short sign-off alone.
			while ((end = prefix.LastIndexOfAny ('\r', '\n')) >= 0) {
				prefix = text[..end];

				if (text[end] == '\n' && prefix.EndsWith ("\r"))
					prefix = prefix[..^1];

				prefix = prefix.TrimEnd (" \t");

				if (prefix.EndsWith ("\n") || prefix.EndsWith ("\r")) {
					var paragraph = text[(end + 1)..].TrimStart ();

					if (paragraph.Length >= 16)
						return paragraph.ToString ();

					text = prefix = prefix.TrimEnd ();
				}
			}

			return null;
		}

		static bool IsDisclaimer (ReadOnlySpan<char> line, ReadOnlySpan<char> tail)
		{
			const StringComparison comparison = StringComparison.OrdinalIgnoreCase;

			if (!line.StartsWith ("Confidentiality notice:", comparison) && !line.StartsWith ("This message ", comparison) &&
				!line.StartsWith ("This email ", comparison) && !line.StartsWith ("This e-mail ", comparison))
				return false;

			if (!tail.Contains ("intended only", comparison) && !tail.Contains ("intended solely", comparison) &&
				!tail.Contains ("intended recipient", comparison) && !tail.Contains ("intended for the addressee", comparison))
				return false;

			return tail.Contains ("confidential", comparison) || (tail.Contains ("in error", comparison) && tail.Contains ("delete", comparison));
		}

		static bool IsFooterLine (ReadOnlySpan<char> line, bool hasFooter)
		{
			const StringComparison comparison = StringComparison.OrdinalIgnoreCase;

			return line.Equals ("Sent from my iPhone", comparison) || line.Equals ("Sent from my iPad", comparison) ||
				line.Equals ("Get Outlook for iOS", comparison) || line.Equals ("Get Outlook for Android", comparison) ||
				line.Equals ("Please consider the environment before printing this email.", comparison) ||
				(hasFooter && line.Equals ("Confidentiality notice:", comparison));
		}

		static string WithoutFooter (string text)
		{
			const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
			int limit = Math.Max (0, text.Length - 2048);
			int footer = text.Length;
			bool last = true;

			// Work backwards within the last message only. A signature above a
			// forwarded message must not hide the forwarded text.
			for (int end = text.Length; end > limit;) {
				int start = limit + text.AsSpan (limit, end - limit).LastIndexOfAny ('\r', '\n') + 1;

				if (start == limit && limit > 0)
					break;

				var line = text.AsSpan (start, end - start);
				var trimmed = line.Trim ();

				end = start - 1;
				if (trimmed.IsEmpty)
					continue;

				if (trimmed.StartsWith ("From:", comparison) || trimmed.EndsWith (" wrote:", comparison) || IsMessageSeparator (trimmed))
					break;

				// The space in the standard signature delimiter distinguishes it
				// from an ordinary double dash in the message.
				if (line.SequenceEqual ("-- ") || IsDisclaimer (trimmed, text.AsSpan (start, footer - start)) ||
					(last && IsFooterLine (trimmed, footer < text.Length))) {
					footer = start;
					last = true;
				} else {
					last = false;
				}
			}

			return footer == text.Length ? text : text.AsSpan (0, footer).TrimEnd ().ToString ();
		}

		static bool IsMessageSeparator (ReadOnlySpan<char> line)
		{
			return line.Equals ("-----Original Message-----", StringComparison.OrdinalIgnoreCase) ||
				line.Equals ("---------- Forwarded message ---------", StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>
		/// Separates a selected message's reply from earlier correspondence before
		/// splitting either into passages. Leaves the original cached parts untouched.
		/// </summary>
		/// <remarks>
		/// MimeKit renders HTML blockquotes as greater-than-prefixed lines. Treat those
		/// lines individually so inline responses remain part of the new message.
		/// Recognize English reply attributions, separators and mail header blocks
		/// when earlier messages have no quote prefix.
		/// </remarks>
		internal (CachedBody Reply, CachedBody History) SplitReply (CancellationToken cancellationToken)
		{
			return SplitReply (cancellationToken, keepInlineQuotes: false);
		}

		/// <summary>
		/// Separates reply text from history, optionally keeping first-level quotes
		/// in the reply alongside the responses that follow them.
		/// </summary>
		/// <remarks>
		/// History still includes all quoted text. Retained lines keep their quote
		/// markers so the reader can distinguish them from the author's own words.
		/// </remarks>
		internal (CachedBody Reply, CachedBody History) SplitReply (CancellationToken cancellationToken, bool keepInlineQuotes)
		{
			var reply = new CachedBody ();
			var history = new CachedBody ();

			foreach (var (position, text) in Parts) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!text.Contains ('>') && !text.Contains ("From:", StringComparison.OrdinalIgnoreCase) &&
					!text.Contains (" wrote:", StringComparison.OrdinalIgnoreCase) && !text.Contains ("-----", StringComparison.Ordinal)) {
					reply.Parts.Add ((position, text));
					continue;
				}

				var current = new StringBuilder ();
				var quoted = new StringBuilder ();
				StringBuilder? pending = null;
				bool inHistory = false, dated = false;
				int from = -1, attribution = -1;

				foreach (var line in text.AsSpan ().EnumerateLines ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					var trimmed = line.Trim ();

					bool marked = trimmed.StartsWith (">");

					if (attribution >= 0 && !trimmed.IsEmpty) {
						if (marked || dated) {
							current.Length = attribution;
							inHistory = !marked;
						}

						attribution = -1;
					}

					if (marked) {
						trimmed = line.TrimStart ()[1..].TrimStart ();

						if (keepInlineQuotes && !inHistory && !trimmed.IsEmpty && !trimmed.StartsWith (">")) {
							pending ??= new StringBuilder ();
							pending.Append ("> ").Append (trimmed).Append ('\n');
						}

						while (trimmed.StartsWith (">"))
							trimmed = trimmed[1..].TrimStart ();

						quoted.Append (trimmed).Append ('\n');
						from = -1;
						continue;
					}

					bool separator = IsMessageSeparator (trimmed);

					if (!inHistory && !trimmed.IsEmpty) {
						if (trimmed.EndsWith (" wrote:", StringComparison.OrdinalIgnoreCase)) {
							attribution = current.Length;
							dated = trimmed.StartsWith ("On ", StringComparison.OrdinalIgnoreCase);
						} else if (trimmed.StartsWith ("From:", StringComparison.OrdinalIgnoreCase)) {
							from = current.Length;
						} else if (!separator && pending != null) {
							current.Append (pending);
						}

						// Only a response commits the quote, never another history boundary.
						pending = null;

						// A lone "From:" is not enough. Confirm it with another mail
						// header or a separator introducing the next older message.
						if (from >= 0 && (separator || trimmed.StartsWith ("Sent:", StringComparison.OrdinalIgnoreCase) ||
							trimmed.StartsWith ("Date:", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith ("Subject:", StringComparison.OrdinalIgnoreCase))) {
							quoted.Append (current, from, current.Length - from);
							current.Length = from;
							inHistory = true;
						}

						inHistory |= separator;
					}

					if (!separator && pending == null)
						(inHistory ? quoted : current).Append (line).Append ('\n');
				}

				reply.Collect (position, current.ToString ());
				history.Collect (position, quoted.ToString ());
			}

			return (reply, history);
		}

		/// <summary>
		/// Omits lines whose first non-whitespace character is a reply quote marker.
		/// </summary>
		internal static string WithoutQuotes (string text, CancellationToken cancellationToken)
		{
			if (!text.Contains ('>'))
				return text;

			var body = new StringBuilder ();

			foreach (var line in text.AsSpan ().EnumerateLines ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!line.TrimStart ().StartsWith (">"))
					body.Append (line).Append ('\n');
			}

			return body.ToString ();
		}

		/// <summary>
		/// Tests inline text in a borrowed original MIME stream. Excludes attachments and
		/// embedded messages, and never decrypts or resolves external resources.
		/// </summary>
		internal static bool Match (Stream stream, Func<string, bool> matches, CancellationToken cancellationToken)
		{
			using var message = MimeMessage.Load (stream, MimeContentStorage.Source, cancellationToken);

			foreach (var text in VisibleAttachments.BodyText (message, cancellationToken)) {
				if (matches (FieldSearchQuery.BodyText (text)))
					return true;
			}

			return false;
		}

		/// <summary>
		/// Records a nonblank text part and returns false so the MIME walk continues to later parts.
		/// </summary>
		bool Collect (int position, string text)
		{
			if (!string.IsNullOrWhiteSpace (text))
				Parts.Add ((position, text));

			return false;
		}

		/// <summary>
		/// Identifies missing, unreadable or malformed cached content that can be skipped
		/// without excluding the message summary from the search.
		/// </summary>
		static bool Unavailable (Exception ex)
		{
			return ex is IOException or InvalidDataException or FormatException or MessageNotFoundException or UnauthorizedAccessException;
		}

		/// <summary>
		/// Reads the immutable archive file, not the folder UID. A missing file leaves
		/// its subject and preview eligible for ranking.
		/// </summary>
		internal void AddLocal (LocalStore store, int position, Guid emailId, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			try {
				using var stream = store.OpenMessage (emailId);

				Match (stream, text => Collect (position, text), cancellationToken);
			} catch (Exception ex) when (Unavailable (ex)) {
				Trace.TraceWarning ("Cannot read archived search body ({0}).", ex.GetType ().Name);
			}
		}

		/// <summary>
		/// Reads verified replica occurrences, preserving the caller's sparse page positions.
		/// Missing sections leave the summary eligible for ranking. The returned text needs
		/// neither a live IMAP connection nor a database lease during inference.
		/// </summary>
		internal static CachedBody ReadReplica (OfflineMailStore store,
			IReadOnlyList<(int Position, Guid Message, Guid Folder, Guid Membership, UniqueId Uid)> rows, CancellationToken cancellationToken)
		{
			var bodies = new CachedBody ();
			var items = rows.Select (row => (row.Message, row.Folder, row.Membership, row.Uid)).ToArray ();
			var page = store.ReadImapText (items, cancellationToken);

			for (int i = 0; i < page.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();
				bodies.AddReplica (rows[i].Position, page[i]);
			}

			return bodies;
		}

		/// <summary>
		/// Collects a detached replica text result at the caller's page position.
		/// </summary>
		internal void AddReplica (int position, (IReadOnlyList<string> Parts, bool Complete) item)
		{
			MissingImapText |= !item.Complete;
			foreach (var text in item.Parts)
				Collect (position, text);
		}

		/// <summary>
		/// Reads an offline membership's original or available text sections. The caller
		/// keeps the cache lease alive for the read, not for subsequent inference.
		/// </summary>
		internal async Task AddImapAsync (OfflineImapAccount cache, int position, Guid key, CancellationToken cancellationToken)
		{
			try {
				var match = await ImapInbox.MatchCachedBodyAsync (cache, key, null, text => Collect (position, text), cancellationToken).ConfigureAwait (false);

				MissingImapText |= match == null;
			} catch (Exception ex) when (Unavailable (ex)) {
				Trace.TraceWarning ("Cannot read cached search body ({0}).", ex.GetType ().Name);
			}
		}
	}
}
