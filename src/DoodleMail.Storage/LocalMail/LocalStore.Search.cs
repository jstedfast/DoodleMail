// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using MailKit;
using MailKit.Search;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Utils;

namespace DoodleMail.Storage {
	public sealed partial class LocalStore
	{
		static readonly Dictionary<string, HeaderId> indexedHeaders = new Dictionary<string, HeaderId> (StringComparer.OrdinalIgnoreCase) {
			{ "Subject", HeaderId.Subject },
			{ "From", HeaderId.From },
			{ "To", HeaderId.To },
			{ "Cc", HeaderId.Cc },
			{ "Bcc", HeaderId.Bcc },
			{ "List-Id", HeaderId.ListId },
			{ "Sender", HeaderId.Sender },
			{ "Reply-To", HeaderId.ReplyTo },
			{ "In-Reply-To", HeaderId.InReplyTo }
		};

		/// <summary>
		/// Reuses one reader across a search, retaining only occurrences of unindexed fields it needs.
		/// </summary>
		sealed class SearchHeaderReader : MimeReader
		{
			readonly HashSet<string> fields = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
			readonly List<Header> headers = new List<Header> ();

			/// <summary>
			/// Creates a reader before the first candidate file is opened.
			/// </summary>
			internal SearchHeaderReader () : base (Stream.Null, MimeFormat.Entity)
			{
			}

			/// <summary>
			/// Requests all occurrences of a field for both attachment branches.
			/// </summary>
			internal void Include (string field)
			{
				fields.Add (field);
			}

			/// <summary>
			/// Retains matching headers without decoding unrelated values or parsing the body.
			/// </summary>
			protected override void OnHeaderRead (Header header, int beginLineNumber, CancellationToken cancellationToken)
			{
				if (fields.Contains (header.Field))
					headers.Add (header);
			}

			/// <summary>
			/// Reads the outer headers from a caller-owned message stream.
			/// </summary>
			/// <returns>The selected headers, valid only until the next call.</returns>
			internal IList<Header> ReadSelected (Stream stream, CancellationToken cancellationToken)
			{
				headers.Clear ();
				SetStream (stream, MimeFormat.Entity);
				ReadHeaders (cancellationToken);

				return headers;
			}
		}

		/// <summary>
		/// Describes the immutable search fields shared by every copy of one archived message.
		/// </summary>
		/// <remarks>
		/// Missing address headers are empty and a null Sent means no valid Date. A null HasAttachments means
		/// the MIME structure is unknown. A nameless attachment still counts.
		/// </remarks>
		readonly record struct SearchMetadata (string ListIds, string To, string Cc, string Bcc, string Sender, string ReplyTo,
			string InReplyTo, string Protection, DateTimeOffset? Sent, bool? HasAttachments, string? AttachmentNames, string? MimeTypes);

		static MimeMessage? LoadForIndexing (Stream file, CancellationToken cancellationToken)
		{
			try {
				return MimeMessage.Load (file, MimeContentStorage.Source, cancellationToken);
			} catch (FormatException) {
				// A malformed MIME body must not prevent archiving an otherwise readable message.
				Trace.TraceWarning ("Cannot index MIME structure during import; indexing headers only.");
				file.Position = 0;
				return null;
			}
		}

		static SearchMetadata ReadSearchMetadata (HeaderList headers, MimeMessage? message, CancellationToken cancellationToken)
		{
			DateTimeOffset? sent = DateUtils.TryParse (headers[HeaderId.Date], out var date) ? date : null;
			var type = message?.Body?.ContentType;

			if (type == null && headers[HeaderId.ContentType] is { } contentType)
				ContentType.TryParse (contentType, out type);

			var firstChild = message?.Body is Multipart { Count: > 0 } multipart ? multipart[0].ContentType : null;
			var metadata = new SearchMetadata (SearchHeaders (headers, HeaderId.ListId), SearchHeaders (headers, HeaderId.To),
				SearchHeaders (headers, HeaderId.Cc), SearchHeaders (headers, HeaderId.Bcc), SearchHeaders (headers, HeaderId.Sender),
				SearchHeaders (headers, HeaderId.ReplyTo), SearchHeaders (headers, HeaderId.InReplyTo), MimeSearchQuery.DeclaredProtection (type, firstChild),
				sent, null, null, null);

			if (message == null)
				return metadata;

			var names = new List<string> ();
			var types = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
			bool attached = false;

			foreach (var part in message.BodyParts) {
				cancellationToken.ThrowIfCancellationRequested ();

				types.Add (part.ContentType.MimeType);
				if (!part.IsAttachment)
					continue;

				attached = true;
				var name = part.ContentDisposition?.FileName ?? part.ContentType.Name;

				if (!string.IsNullOrEmpty (name))
					names.Add (name.Normalize ());
			}

			return metadata with {
				HasAttachments = attached,
				AttachmentNames = JsonSerializer.Serialize (names.ToArray (), StorageJson.Default.StringArray),
				MimeTypes = JsonSerializer.Serialize (types.ToArray (), StorageJson.Default.StringArray)
			};
		}

		/// <summary>
		/// Groups a batch of result positions by indexed sender and attachment names without opening message files.
		/// </summary>
		/// <remarks>
		/// Positions refer to the supplied folder UIDs, not the order of the SQLite rows. Missing memberships
		/// are omitted. Null names mean unknown structure, an empty array means no attachments, and an
		/// empty name represents an attachment with no indexed filename.
		/// </remarks>
		public IEnumerable<(int[] Positions, string Sender, string[]? Names)> ReadSearchDetails (long mailbox, long[] uids, CancellationToken cancellationToken)
		{
			return ReadDatedSearchDetails (mailbox, uids, cancellationToken).Select (group => (group.Positions, group.Sender, group.Names));
		}

		/// <summary>
		/// Reads indexed senders, attachment names and receipt times for a batch of folder UIDs.
		/// </summary>
		/// <remarks>
		/// Each UTC tick value corresponds to the same index in the group's positions array.
		/// Positions index the supplied UIDs, not the mailbox. Missing memberships are omitted.
		/// A null names array means the attachment structure is unknown.
		/// </remarks>
		public IEnumerable<(int[] Positions, string Sender, string[]? Names, long[] ReceivedTicks)> ReadDatedSearchDetails (
			long mailbox, long[] uids, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT json_group_array(h.key),sender,has_attachments,attachment_names,json_group_array(internal_ticks)
				FROM json_each($uids) AS h
				CROSS JOIN memberships AS m ON m.mailbox=$mailbox AND m.uid=h.value
				JOIN emails AS e ON e.id=m.email
				GROUP BY sender,has_attachments,attachment_names
				""";
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);
			cmd.Parameters.AddWithValue ("$uids", JsonSerializer.Serialize (uids, StorageJson.Default.Int64Array));

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var positions = JsonSerializer.Deserialize (reader.GetString (0), StorageJson.Default.Int32Array)!;
				var received = JsonSerializer.Deserialize (reader.GetString (4), StorageJson.Default.Int64Array)!;

				yield return (positions, reader.GetString (1), ReadAttachmentNames (reader), received);
			}
		}

		static string[]? ReadAttachmentNames (SqliteDataReader reader)
		{
			if (reader.IsDBNull (2))
				return null;
			if (!reader.GetBoolean (2))
				return [];
			if (reader.IsDBNull (3))
				return null;

			var names = JsonSerializer.Deserialize (reader.GetString (3), StorageJson.Default.StringArray)!;

			return names.Length == 0 ? [string.Empty] : names;
		}

		/// <summary>
		/// Indexed search details for one folder membership. Position indexes the requested UID
		/// list, not the mailbox. Flags belong to this copy; the other fields describe the archived message.
		/// </summary>
		/// <remarks>
		/// Null fields are not indexed. Empty fields were checked and absent. Repeated header
		/// values are separated by newlines. Protection describes MIME wrappers, not verification.
		/// </remarks>
		public readonly record struct SearchDetails (int Position, string Sender, string[]? Names, DateTimeOffset Received,
			MessageFlags Flags, long Size, int Importance, string? To, string? Cc, string? Bcc, string? ListIds, string? Protection);

		/// <summary>
		/// Reads the indexed details of matching folder UIDs without opening the original messages.
		/// </summary>
		/// <remarks>
		/// Missing memberships are omitted. Enumeration owns the database reader until disposed.
		/// </remarks>
		public IEnumerable<SearchDetails> ReadRefinementDetails (long mailbox, long[] uids, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT h.key,sender,has_attachments,attachment_names,internal_ticks,unread,flagged,answered,
					size,importance,to_headers,cc_headers,bcc_headers,list_id_headers,mime_protection
				FROM json_each($uids) AS h
				CROSS JOIN memberships AS m ON m.mailbox=$mailbox AND m.uid=h.value
				JOIN emails AS e ON e.id=m.email
				""";
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);
			cmd.Parameters.AddWithValue ("$uids", JsonSerializer.Serialize (uids, StorageJson.Default.Int64Array));

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var flags = reader.GetBoolean (5) ? MessageFlags.None : MessageFlags.Seen;

				if (reader.GetBoolean (6))
					flags |= MessageFlags.Flagged;
				if (reader.GetBoolean (7))
					flags |= MessageFlags.Answered;

				yield return new SearchDetails (reader.GetInt32 (0), reader.GetString (1), ReadAttachmentNames (reader),
					new DateTimeOffset (reader.GetInt64 (4), TimeSpan.Zero), flags, reader.GetInt64 (8), reader.GetInt32 (9),
					reader[10] as string, reader[11] as string, reader[12] as string, reader[13] as string, reader[14] as string);
			}
		}

		static void BindSearchMetadata (SqliteCommand cmd, SearchMetadata metadata)
		{
			cmd.Parameters.AddWithValue ("$lists", metadata.ListIds);
			cmd.Parameters.AddWithValue ("$to", metadata.To);
			cmd.Parameters.AddWithValue ("$cc", metadata.Cc);
			cmd.Parameters.AddWithValue ("$bcc", metadata.Bcc);
			cmd.Parameters.AddWithValue ("$senderHeaders", metadata.Sender);
			cmd.Parameters.AddWithValue ("$replyTo", metadata.ReplyTo);
			cmd.Parameters.AddWithValue ("$inReplyTo", metadata.InReplyTo);
			cmd.Parameters.AddWithValue ("$protection", metadata.Protection);
			cmd.Parameters.AddWithValue ("$sent", (object?) metadata.Sent ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$attached", (object?) metadata.HasAttachments ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$names", (object?) metadata.AttachmentNames ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$types", (object?) metadata.MimeTypes ?? DBNull.Value);
		}

		/// <summary>
		/// Borrows the current membership row, decoding only the fields a predicate actually tests.
		/// </summary>
		/// <param name="Reader">The ordered scan, valid only until the next read.</param>
		/// <param name="Unread">Whether this membership is unread.</param>
		/// <param name="Flagged">Whether this membership is flagged.</param>
		/// <param name="Answered">Whether this membership is marked as answered.</param>
		/// <param name="Draft">Whether this is the saved draft membership when the query tests draft status.</param>
		/// <param name="Size">The archived MIME file length in bytes.</param>
		/// <param name="InternalTicks">The archive's receipt instant in UTC ticks.</param>
		/// <param name="ReferenceTime">The reference time shared by all rows in the query.</param>
		/// <param name="MimeColumn">First column of the filename, MIME type and protection fields, or -1 if not requested.</param>
		/// <param name="Threads">Expanded folder-local UIDs for each conversation predicate.</param>
		/// <param name="Metadata">Values obtained after the scan's SQLite snapshot was opened.</param>
		/// <param name="Headers">Outer headers read for this row only, never persisted as a complete set.</param>
		readonly record struct SearchRow (SqliteDataReader Reader, bool Unread, bool Flagged, bool Answered, bool Draft, long Size, long InternalTicks,
			DateTimeOffset ReferenceTime, int MimeColumn, Dictionary<MailSearchPlan.ThreadQuery, ThreadMatches>? Threads,
			SearchMetadata? Metadata = null, IList<Header>? Headers = null)
		{
			/// <summary>
			/// Gets whether the Date header was examined with the recipients, even if no date was valid.
			/// </summary>
			public bool SentIndexed {
				get { return Metadata.HasValue || !Reader.IsDBNull (10); }
			}

			/// <summary>
			/// Gets whether the message still lacks the latest set of indexed headers.
			/// </summary>
			public bool NeedsHeaderIndex {
				get { return !Metadata.HasValue && Reader.IsDBNull (16); }
			}

			/// <summary>
			/// Gets whether reading just the outer headers can supply missing MIME protection metadata.
			/// </summary>
			public bool NeedsProtectionIndex {
				get { return !Metadata.HasValue && MimeColumn >= 0 && Reader.IsDBNull (MimeColumn + 2); }
			}

			/// <summary>
			/// Gets the sent date with the sender's offset, or null for a missing or invalid Date.
			/// </summary>
			public DateTimeOffset? Sent {
				get { return Metadata is { } value ? value.Sent : Reader.IsDBNull (13) ? null : Reader.GetDateTimeOffset (13); }
			}

			/// <summary>
			/// Gets whether an attachment was found, or null if MIME structure is still unknown.
			/// </summary>
			public bool? HasAttachments {
				get { return Metadata?.HasAttachments ?? (Reader.IsDBNull (8) ? null : Reader.GetBoolean (8)); }
			}

			/// <summary>
			/// Gets whether parsing the message can fill missing MIME fields in this scan.
			/// </summary>
			public bool NeedsMimeIndex {
				get { return HasAttachments == null || (MimeColumn >= 0 && (Reader.IsDBNull (MimeColumn) || Reader.IsDBNull (MimeColumn + 1))); }
			}

			/// <summary>
			/// Tests indexed MIME metadata, returning null if the field still needs indexing.
			/// </summary>
			public bool? MatchesMime (MimeSearchQuery query)
			{
				if (query.IsProtection) {
					if (NeedsProtectionIndex)
						return null;

					// Search operators test only the outer wrapper, even when the index also knows the signed content.
					var protection = Metadata?.Protection ?? Reader.GetString (MimeColumn + 2);

					return query.Matches (protection == "signed+encrypted" ? "signed" : protection);
				}

				int column = query.IsMimeType ? MimeColumn + 1 : MimeColumn;
				var json = query.IsMimeType ? Metadata?.MimeTypes : Metadata?.AttachmentNames;

				json ??= Reader.IsDBNull (column) ? null : Reader.GetString (column);
				if (json == null)
					return null;

				return json != "[]" && JsonSerializer.Deserialize (json, StorageJson.Default.StringArray)!.Any (query.Matches);
			}

			/// <summary>
			/// Matches a complete bracketed identifier against a stored Message-ID or a member of the thread chain.
			/// </summary>
			/// <remarks>
			/// The chain can contain the first In-Reply-To ID as a fallback. The references: operator
			/// also checks In-Reply-To independently, including when a References chain exists.
			/// </remarks>
			public bool MatchesIdentifier (MailSearchPlan.IdentifierSearchQuery query)
			{
				var id = query.Value.AsSpan ()[1..^1];

				if (query.Field == "Message-Id")
					return !Reader.IsDBNull (17) && id.Equals (Reader.GetString (17), StringComparison.OrdinalIgnoreCase);

				if (Reader.IsDBNull (18))
					return false;

				var chain = JsonSerializer.Deserialize (Reader.GetString (18), StorageJson.Default.StringArray)!;

				foreach (var reference in chain) {
					if (id.Equals (reference, StringComparison.OrdinalIgnoreCase))
						return true;
				}

				return false;
			}

			/// <summary>
			/// Searches each occurrence separately, returning null until the requested headers are available.
			/// </summary>
			public bool? MatchesHeader (HeaderSearchQuery query)
			{
				if (indexedHeaders.TryGetValue (query.Field, out var field))
					return Header (field)?.Contains (query.Value, StringComparison.OrdinalIgnoreCase);

				if (Headers == null)
					return null;

				for (int i = 0; i < Headers.Count; i++) {
					var item = Headers[i];

					if (item.Field.Equals (query.Field, StringComparison.OrdinalIgnoreCase) &&
						item.Value.Normalize ().Contains (query.Value, StringComparison.OrdinalIgnoreCase))
						return true;
				}

				return false;
			}

			/// <summary>
			/// Gets a decoded header for matching, or null when the archive has not indexed it yet.
			/// </summary>
			public string? Header (HeaderId id)
			{
				// Earlier archives stored decoded subjects and senders without normalizing them.
				return id switch {
					HeaderId.Subject => Reader.GetString (2).Normalize (),
					HeaderId.From => Reader.GetString (3).Normalize (),
					HeaderId.ListId => Metadata?.ListIds ?? (Reader.IsDBNull (9) ? null : Reader.GetString (9)),
					HeaderId.To => Metadata?.To ?? (Reader.IsDBNull (10) ? null : Reader.GetString (10)),
					HeaderId.Cc => Metadata?.Cc ?? (Reader.IsDBNull (11) ? null : Reader.GetString (11)),
					HeaderId.Bcc => Metadata?.Bcc ?? (Reader.IsDBNull (12) ? null : Reader.GetString (12)),
					HeaderId.Sender => Metadata?.Sender ?? (Reader.IsDBNull (14) ? null : Reader.GetString (14)),
					HeaderId.ReplyTo => Metadata?.ReplyTo ?? (Reader.IsDBNull (15) ? null : Reader.GetString (15)),
					HeaderId.InReplyTo => Metadata?.InReplyTo ?? (Reader.IsDBNull (16) ? null : Reader.GetString (16)),
					_ => throw new ArgumentOutOfRangeException (nameof (id))
				};
			}
		}

		[return: NotNullIfNotNull (nameof (query))]
		static SearchQuery? NormalizeHeaderTerms (SearchQuery? query, ref SearchHeaderReader? reader)
		{
			if (query is BinarySearchQuery binary) {
				var left = NormalizeHeaderTerms (binary.Left, ref reader);
				var right = NormalizeHeaderTerms (binary.Right, ref reader);

				return left == binary.Left && right == binary.Right ? query : new BinarySearchQuery (binary.Term, left, right);
			}

			if (query is UnarySearchQuery unary) {
				var operand = NormalizeHeaderTerms (unary.Operand, ref reader);

				return operand == unary.Operand ? query : new UnarySearchQuery (unary.Term, operand);
			}

			if (query is FieldSearchQuery { HeaderName: { } name, Name: not "subject" }) {
				reader ??= new SearchHeaderReader ();
				reader.Include (name);
			}

			if (query is HeaderSearchQuery header) {
				var normalized = header.Value.Normalize ();

				if (header is not MailSearchPlan.IdentifierSearchQuery && !indexedHeaders.ContainsKey (header.Field)) {
					reader ??= new SearchHeaderReader ();
					reader.Include (header.Field);
				}

				if (normalized != header.Value)
					return header is MailSearchPlan.IdentifierSearchQuery ? new MailSearchPlan.IdentifierSearchQuery (header.Field, normalized) :
						SearchQuery.HeaderContains (header.Field, normalized);
			}

			if (query is TextSearchQuery text && text.Term != SearchTerm.BodyContains) {
				var normalized = text.Text.Normalize ();

				if (normalized != text.Text)
					return new TextSearchQuery (text.Term, normalized);
			}

			return query;
		}

		static bool UsesMessageHeaders (SearchQuery? query, Func<HeaderSearchQuery, bool>? predicate = null)
		{
			return query switch {
				BinarySearchQuery binary => UsesMessageHeaders (binary.Left, predicate) || UsesMessageHeaders (binary.Right, predicate),
				UnarySearchQuery unary => UsesMessageHeaders (unary.Operand, predicate),
				HeaderSearchQuery header => predicate == null || predicate (header),
				_ => predicate == null && query?.Term is SearchTerm.ToContains or SearchTerm.CcContains or SearchTerm.BccContains or
					SearchTerm.SentOn or SearchTerm.SentSince or SearchTerm.SentBefore
			};
		}

		static bool UsesReferences (HeaderSearchQuery header)
		{
			return header is MailSearchPlan.IdentifierSearchQuery { Field: "References" };
		}

		static bool MatchesDate (DateSearchQuery query, DateTime date)
		{
			return query.Term switch {
				SearchTerm.SentOn or SearchTerm.DeliveredOn => date == query.Date.Date,
				SearchTerm.SentBefore or SearchTerm.DeliveredBefore => date < query.Date.Date,
				SearchTerm.SentSince or SearchTerm.DeliveredAfter => date >= query.Date.Date,
				_ => throw new NotSupportedException ($"Unsupported local date term: {query.Term}.")
			};
		}

		readonly record struct ThreadMatches (HashSet<long> Members, Dictionary<long, string>? Snippets);

		sealed class BodyMatch
		{
			/// <summary>
			/// The first positive body match in the current membership, if available.
			/// </summary>
			internal string? Snippet;
		}

		// Null means the available metadata cannot decide this subtree yet.
		static bool? Matches (SearchQuery? query, in SearchRow row, MimeMessage? message, CancellationToken cancellationToken,
			BodyMatch? match = null, bool negated = false)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			switch (query?.Term) {
			case null: return false;
			case SearchTerm.All: return true;
			case SearchTerm.Seen: return !row.Unread;
			case SearchTerm.NotSeen: return row.Unread;
			case SearchTerm.Flagged: return row.Flagged;
			case SearchTerm.NotFlagged: return !row.Flagged;
			case SearchTerm.Answered: return row.Answered;
			case SearchTerm.NotAnswered: return !row.Answered;
			case SearchTerm.Draft: return row.Draft;
			case SearchTerm.NotDraft: return !row.Draft;
			// Local memberships have no IMAP keywords, including $Forwarded.
			case SearchTerm.Keyword: return false;
			case SearchTerm.NotKeyword: return true;
			case SearchTerm.Filter when query is MailSearchPlan.ThreadQuery thread:
				var hits = row.Threads![thread];
				var uid = row.Reader.GetInt64 (0);

				if (!negated && match != null)
					match.Snippet ??= hits.Snippets?.GetValueOrDefault (uid);

				return hits.Members.Contains (uid);
			case SearchTerm.Filter when query is MimeSearchQuery mime:
				return row.MatchesMime (mime);
			case SearchTerm.Filter when query is FieldSearchQuery field:
				if (field.Name == "subject")
					return field.IsMatch (row.Header (HeaderId.Subject)!);

				if (field.HeaderName != null)
					return row.Headers == null ? null : field.MatchesHeaders (row.Headers);

				if (message == null)
					return null;

				foreach (var part in SearchableBodyParts (message, cancellationToken)) {
					var content = FieldSearchQuery.BodyText (part);

					if (negated || match is not { Snippet: null }) {
						if (field.IsMatch (content))
							return true;

						continue;
					}

					var (matched, offset) = field.Match (content);

					if (!matched)
						continue;

					if (offset >= 0)
						match.Snippet = MailSearchHighlights.Excerpt (content, offset);

					return true;
				}

				return false;
			case SearchTerm.LargerThan when query is NumericSearchQuery larger:
				return (ulong) row.Size > larger.Value;
			case SearchTerm.SmallerThan when query is NumericSearchQuery smaller:
				return (ulong) row.Size < smaller.Value;
			case SearchTerm.Older or SearchTerm.Younger when query is NumericSearchQuery age:
				return MailSearchPlan.MatchesAge (age, row.ReferenceTime, new DateTimeOffset (row.InternalTicks, TimeSpan.Zero));
			case SearchTerm.DeliveredOn or SearchTerm.DeliveredAfter or SearchTerm.DeliveredBefore when query is DateSearchQuery delivered:
				return MatchesDate (delivered, new DateTimeOffset (row.InternalTicks, TimeSpan.Zero).ToLocalTime ().Date);
			case SearchTerm.SentOn or SearchTerm.SentSince or SearchTerm.SentBefore when query is DateSearchQuery sent:
				if (!row.SentIndexed)
					return null;

				return row.Sent is { } date && MatchesDate (sent, date.Date);
			case SearchTerm.And or SearchTerm.Or when query is BinarySearchQuery binary:
				var previous = match?.Snippet;
				var left = Matches (binary.Left, row, message, cancellationToken, match, negated);
				bool and = binary.Term == SearchTerm.And;
				bool? result = left;

				if (and ? left != false : left != true) {
					var right = Matches (binary.Right, row, message, cancellationToken, match, negated);

					result = and ? left & right : left | right;
				}

				// An unsuccessful alternative must not supply the excerpt for a later hit.
				if (match != null && result == negated)
					match.Snippet = previous;

				return result;
			case SearchTerm.Not when query is UnarySearchQuery unary:
				return !Matches (unary.Operand, row, message, cancellationToken, match, !negated);
			case SearchTerm.SubjectContains when query is TextSearchQuery subject:
				return row.Header (HeaderId.Subject)?.Contains (subject.Text, StringComparison.OrdinalIgnoreCase);
			case SearchTerm.FromContains when query is TextSearchQuery from:
				return row.Header (HeaderId.From)?.Contains (from.Text, StringComparison.OrdinalIgnoreCase);
			case SearchTerm.HeaderContains when query is MailSearchPlan.IdentifierSearchQuery identifier:
				return row.MatchesIdentifier (identifier);
			case SearchTerm.HeaderContains when query is HeaderSearchQuery header:
				return row.MatchesHeader (header);
			case SearchTerm.ToContains or SearchTerm.CcContains or SearchTerm.BccContains when query is TextSearchQuery recipient:
				var id = recipient.Term == SearchTerm.ToContains ? HeaderId.To :
					recipient.Term == SearchTerm.CcContains ? HeaderId.Cc : HeaderId.Bcc;

				return row.Header (id)?.Contains (recipient.Text, StringComparison.OrdinalIgnoreCase);
			case SearchTerm.BodyContains when query is TextSearchQuery body:
				return message == null ? null : BodyContains (message, body.Text, cancellationToken, negated ? null : match);
			default:
				throw new NotSupportedException ($"Unsupported local search term: {query.Term}.");
			}
		}

		static bool? MatchesWithoutBody (SearchQuery? with, SearchQuery? without, in SearchRow row, CancellationToken cancellationToken, BodyMatch? match)
		{
			if (match != null)
				match.Snippet = null;

			if (ReferenceEquals (with, without))
				return Matches (with, row, null, cancellationToken, match);

			if (row.HasAttachments is bool attached)
				return Matches (attached ? with : without, row, null, cancellationToken, match);

			var result = Matches (with, row, null, cancellationToken);

			if (!result.HasValue)
				return result;

			return result == Matches (without, row, null, cancellationToken) ? result : null;
		}

		bool MatchesPlan (SearchQuery? with, SearchQuery? without, SearchRow row, bool usesHeaders, SearchHeaderReader? headerReader,
			Dictionary<Guid, SearchMetadata> backfill, CancellationToken cancellationToken, BodyMatch? match)
		{
			if (MatchesWithoutBody (with, without, row, cancellationToken, match) is bool result)
				return result;

			var email = Guid.ParseExact (row.Reader.GetString (1), "N");

			if (backfill.TryGetValue (email, out var cached)) {
				row = row with { Metadata = cached };

				if (MatchesWithoutBody (with, without, row, cancellationToken, match) is bool cachedResult)
					return cachedResult;
			}

			using var file = OpenMessage (email);

			if ((usesHeaders && row.NeedsHeaderIndex) || row.NeedsProtectionIndex) {
				var headers = HeaderList.Load (file, cancellationToken);
				var metadata = ReadSearchMetadata (headers, null, cancellationToken);

				backfill[email] = metadata;
				row = row with { Headers = headers, Metadata = metadata };
			} else if (headerReader != null) {
				row = row with { Headers = headerReader.ReadSelected (file, cancellationToken) };
			}

			if (row.Headers != null) {
				if (MatchesWithoutBody (with, without, row, cancellationToken, match) is bool headerResult)
					return headerResult;

				file.Position = 0;
			}

			using var message = MimeMessage.Load (file, MimeContentStorage.Source, cancellationToken);

			if (row.NeedsMimeIndex) {
				var metadata = ReadSearchMetadata (message.Headers, message, cancellationToken);

				backfill[email] = metadata;
				row = row with { Metadata = metadata };
			}

			if (match != null)
				match.Snippet = null;

			return Matches (row.HasAttachments == true ? with : without, row, message, cancellationToken, match) == true;
		}

		void SaveSearchMetadata (Dictionary<Guid, SearchMetadata> backfill, CancellationToken cancellationToken)
		{
			// A separate WAL writer leaves the ordered membership scan on its original snapshot.
			using var db = OpenDatabase ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = """
				UPDATE emails SET list_id_headers=$lists,to_headers=$to,cc_headers=$cc,bcc_headers=$bcc,sent_date=$sent,
					sender_headers=$senderHeaders,reply_to_headers=$replyTo,in_reply_to_headers=$inReplyTo,mime_protection=$protection,
					has_attachments=COALESCE($attached,has_attachments),attachment_names=COALESCE($names,attachment_names),
					mime_types=COALESCE($types,mime_types)
				WHERE id=$id AND (in_reply_to_headers IS NULL OR mime_protection IS NULL OR ($attached IS NOT NULL AND
					(has_attachments IS NULL OR attachment_names IS NULL OR mime_types IS NULL)))
				""";

			foreach (var pair in backfill) {
				cancellationToken.ThrowIfCancellationRequested ();
				cmd.Parameters.Clear ();
				cmd.Parameters.AddWithValue ("$id", pair.Key.ToString ("N"));
				BindSearchMetadata (cmd, pair.Value);
				cmd.ExecuteNonQuery ();
			}

			transaction.Commit ();
			backfill.Clear ();
		}

		static MailThreadIndex<long> ReadThreads (SqliteTransaction transaction, long mailbox, CancellationToken token)
		{
			using var cmd = transaction.Connection!.CreateCommand ();
			var keys = new List<long> ();
			var summaries = new List<MessageSummary> ();

			cmd.Transaction = transaction;
			cmd.CommandText = """
				SELECT uid,subject,message_id,thread_refs FROM memberships JOIN emails ON email=id
				WHERE mailbox=$mailbox ORDER BY uid
				""";
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				token.ThrowIfCancellationRequested ();

				var subject = reader.GetString (1);
				var references = new MessageIdList ();

				if (!reader.IsDBNull (3))
					references.AddRange (JsonSerializer.Deserialize (reader.GetString (3), StorageJson.Default.StringArray)!);

				summaries.Add (new MessageSummary (keys.Count) {
					Envelope = new Envelope { MessageId = reader.IsDBNull (2) ? null : reader.GetString (2), Subject = subject == "(no subject)" ? null : subject },
					References = references
				});
				keys.Add (reader.GetInt64 (0));
			}

			var roots = summaries.Thread (ThreadingAlgorithm.References, [MailKit.Search.OrderBy.ReverseIndex]);

			return new MailThreadIndex<long> (keys, roots, token);
		}

		/// <summary>
		/// Evaluates a parsed search against memberships in archive sort order.
		/// </summary>
		/// <remarks>
		/// Indexed flags, decoded headers, attachment state, size and receipt time are checked before opening the MIME file.
		/// Unindexed header searches read the outer headers only, once per candidate membership.
		/// Legacy archives acquire missing indexed headers and attachment metadata on demand. Cancellation preserves committed batches.
		/// Received-date tests use the local day of receipt; sent-date tests use the day in the original
		/// Date header. A missing or invalid Date header cannot satisfy a sent-date test. Each MIME file
		/// stays open only during its evaluation. Neither flags nor MIME files are changed.
		/// </remarks>
		/// <param name="mailbox">The persistent mailbox ID.</param>
		/// <param name="plan">The attachment-dependent search predicates.</param>
		/// <param name="field">The primary sort key.</param>
		/// <param name="descending">True to return larger keys first.</param>
		/// <param name="filter">The required membership state.</param>
		/// <param name="cancellationToken">A token checked while scanning the folder and reading MIME data.</param>
		/// <param name="snippets">Optional destination for body excerpts keyed by matching membership UID.</param>
		/// <returns>Matching folder-local UIDs at query time.</returns>
		/// <exception cref="InvalidOperationException">
		/// A remaining predicate requires server-defined fuzzy matching or native Gmail evaluation.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested; no partial UID array is returned.
		/// </exception>
		internal long[] GetResultUids (long mailbox, MailSearchPlan plan, MailSortField field, bool descending, FolderFilter filter,
			CancellationToken cancellationToken, Dictionary<long, string>? snippets = null)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (plan.WithAttachments == null && plan.WithoutAttachments == null)
				return [];

			if (plan.RequiresFuzzy)
				throw new InvalidOperationException ("The local archive does not support fuzzy search. Choose an IMAP account that supports SEARCH=FUZZY.");

			if (plan.RequiresGmail)
				throw new InvalidOperationException ("This search requires an online Gmail folder.");

			using var db = OpenDatabase ();
			var order = OrderBy (db, mailbox, field, descending);
			var groups = plan.ThreadQueries;

			if (groups.Count == 0)
				return ScanResultUids (db, mailbox, plan, order, filter, cancellationToken, snippets, null, null);

			// Pin the membership snapshot across the threading scan, every operand and the result scan.
			using var transaction = db.BeginTransaction (deferred: true);
			var index = ReadThreads (transaction, mailbox, cancellationToken);
			var threads = new Dictionary<MailSearchPlan.ThreadQuery, ThreadMatches> ();

			foreach (var group in groups) {
				var excerpts = snippets == null ? null : new Dictionary<long, string> ();
				var hits = ScanResultUids (db, mailbox, group.Operand, string.Empty, FolderFilter.All, cancellationToken, excerpts, transaction, null);

				threads.Add (group, new ThreadMatches (index.Expand (hits, cancellationToken), excerpts));
			}

			return ScanResultUids (db, mailbox, plan, order, filter, cancellationToken, snippets, transaction, threads);
		}

		/// <summary>
		/// Captures independent message predicates against one read transaction, before cross-folder expansion.
		/// </summary>
		internal (List<ArchiveRow> Rows, HashSet<long>[] Matches) QueryConversation (
			long mailbox, MailSearchPlan[] conditions, MailSearchHighlights? highlights, CancellationToken token)
		{
			token.ThrowIfCancellationRequested ();

			using var db = OpenDatabase ();
			using var transaction = db.BeginTransaction (deferred: true);
			using var cmd = db.CreateCommand ();
			var matches = new HashSet<long>[conditions.Length];
			var snippets = new Dictionary<long, string> ();
			var rows = new List<ArchiveRow> ();

			for (int i = 0; i < conditions.Length; i++) {
				var plan = conditions[i];

				if (plan.RequiresFuzzy || plan.RequiresGmail || plan.ThreadQueries.Count != 0)
					throw new InvalidOperationException ("Expected a local message condition for conversation search.");

				if (plan.WithAttachments == null && plan.WithoutAttachments == null) {
					matches[i] = [];
					continue;
				}

				var excerpts = new Dictionary<long, string> ();

				matches[i] = ScanResultUids (db, mailbox, plan, string.Empty, FolderFilter.All, token, excerpts, transaction, null).ToHashSet ();

				foreach (var (uid, text) in excerpts)
					snippets.TryAdd (uid, text);
			}

			cmd.Transaction = transaction;
			cmd.CommandText = (highlights?.HasFilenameTerms == true ? SelectRowsWithNames : SelectRows) + " ORDER BY uid";
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				token.ThrowIfCancellationRequested ();

				var row = ReadRow (reader, highlights);

				rows.Add (snippets.TryGetValue (row.Uid, out var snippet) ? row with { Preview = snippet } : row);
			}

			return (rows, matches);
		}

		long[] ScanResultUids (SqliteConnection db, long mailbox, MailSearchPlan plan, string order, FolderFilter filter,
			CancellationToken cancellationToken, Dictionary<long, string>? snippets, SqliteTransaction? transaction,
			Dictionary<MailSearchPlan.ThreadQuery, ThreadMatches>? threads)
		{
			using var cmd = db.CreateCommand ();
			SearchHeaderReader? headerReader = null;
			var with = NormalizeHeaderTerms (plan.WithAttachments, ref headerReader);
			var without = plan.WithAttachments == plan.WithoutAttachments ? with : NormalizeHeaderTerms (plan.WithoutAttachments, ref headerReader);
			var usesHeaders = UsesMessageHeaders (with) || UsesMessageHeaders (without);
			var usesReferences = usesHeaders && (UsesMessageHeaders (with, UsesReferences) || UsesMessageHeaders (without, UsesReferences));
			var usesMime = MimeSearchQuery.ContainsFilter (with) || MimeSearchQuery.ContainsFilter (without);
			bool checkDraft = mailbox == LocalMailbox.Drafts && plan.TestsDraft;

			cmd.Transaction = transaction;
			cmd.CommandText = "SELECT uid,id,subject,sender,unread,flagged,size,internal_ticks,has_attachments" +
				(usesHeaders ? ",list_id_headers,to_headers,cc_headers,bcc_headers,sent_date,sender_headers,reply_to_headers,in_reply_to_headers,message_id" : string.Empty) +
				(usesReferences ? ",thread_refs" : string.Empty) +
				",answered" +
				(checkDraft ? ",EXISTS (SELECT 1 FROM reply_links r WHERE r.email=memberships.email AND r.kind='draft' AND r.draft_uid=memberships.uid AND memberships.deleted=0) AS draft" : string.Empty) +
				(usesMime ? ",attachment_names,mime_types,mime_protection" : string.Empty) +
				" FROM memberships JOIN emails ON email=id WHERE mailbox=$mailbox" +
				MembershipPredicate (filter) + SearchIndexPredicate (cmd, IndexExpression (with, without)) + order;
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);

			var uids = new List<long> ();
			var backfill = new Dictionary<Guid, SearchMetadata> ();
			var match = snippets == null ? null : new BodyMatch ();

			using (var reader = cmd.ExecuteReader ()) {
				int answeredColumn = reader.GetOrdinal ("answered");
				int mimeColumn = usesMime ? reader.GetOrdinal ("attachment_names") : -1;

				while (reader.Read ()) {
					var row = new SearchRow (reader, reader.GetBoolean (4), reader.GetBoolean (5), reader.GetBoolean (answeredColumn),
						checkDraft && reader.GetBoolean (answeredColumn + 1), reader.GetInt64 (6), reader.GetInt64 (7), plan.ReferenceTime, mimeColumn, threads);

					if (MatchesPlan (with, without, row, usesHeaders, headerReader, backfill, cancellationToken, match)) {
						var uid = reader.GetInt64 (0);

						uids.Add (uid);
						if (snippets != null && match?.Snippet != null)
							snippets.Add (uid, match.Snippet);
					}

					if (backfill.Count >= 256)
						SaveSearchMetadata (backfill, cancellationToken);
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();

			if (backfill.Count != 0)
				SaveSearchMetadata (backfill, cancellationToken);

			return uids.ToArray ();
		}
	}
}
