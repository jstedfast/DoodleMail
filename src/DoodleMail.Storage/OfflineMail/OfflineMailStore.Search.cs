// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using MailKit;
using MailKit.Search;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Reports confirmed and undecided logical messages in a single offline search snapshot.
	/// </summary>
	/// <param name="Page">Confirmed hits and only their matching mailbox occurrences.</param>
	/// <param name="TotalMatches">Confirmed logical messages before paging.</param>
	/// <param name="Unconfirmed">Logical messages with no confirmed hit and at least one undecided occurrence.</param>
	/// <param name="Coverage">Scope-wide body coverage, or null for a metadata-only search.</param>
	public sealed record ImapSearchResult (ImapReplicaPage Page, int TotalMatches, int Unconfirmed, ImapBodyCoverage? Coverage);

	public sealed partial class OfflineMailStore
	{
		/// <summary>
		/// Evaluates a portable Gmail or Outlook search plan against the account's local IMAP inventory.
		/// </summary>
		/// <remarks>
		/// Resolve account, identity and folder operators before calling. Envelope and named header
		/// predicates, dates, size, flags, keywords, MIME filters and body tests can be combined.
		/// A missing named-header fetch or incomplete body cannot establish a negative under NOT.
		/// Flags include pending edits. Filtering precedes Gmail grouping and paging; arrival order
		/// uses only matching placements. Metadata-only plans never open a MIME payload.
		/// </remarks>
		/// <param name="folders">Stable mailbox keys belonging to this account.</param>
		/// <param name="plan">A parsed search expression, not a native server query.</param>
		/// <param name="offset">Confirmed logical messages to skip.</param>
		/// <param name="count">Maximum confirmed logical messages to return.</param>
		/// <param name="cancellationToken">Cancels the local scan without changing stored mail.</param>
		/// <returns>A page, pre-paging counts and, for body predicates, query-independent coverage.</returns>
		/// <exception cref="NotSupportedException">
		/// The plan requires unresolved scope, conversation or server-only predicates.
		/// </exception>
		public ImapSearchResult SearchImapMessages (IReadOnlyCollection<Guid> folders, MailSearchPlan plan, int offset, int count,
			CancellationToken cancellationToken = default)
		{
			return SearchMessages (folders, plan, offset, count, false, cancellationToken);
		}

		ImapSearchResult SearchMessages (IReadOnlyCollection<Guid> folders, MailSearchPlan plan, int offset, int count,
			bool requireCoverage, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (plan);
			ArgumentOutOfRangeException.ThrowIfNegative (offset);
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero (count);

			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			using var tx = db.BeginTransaction (deferred: true);

			// Grouping can scan the entire scope before SQLite returns the first row.
			using var interrupt = cancellationToken.Register (() => SQLitePCL.raw.sqlite3_interrupt (db.Handle));

			try {
				return ExecuteSearch (tx, folders, plan, offset, count, requireCoverage, cancellationToken);
			} catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) {
				throw new OperationCanceledException (null, ex, cancellationToken);
			}
		}

		ImapSearchResult ExecuteSearch (SqliteTransaction tx, IReadOnlyCollection<Guid> folders, MailSearchPlan plan, int offset, int count,
			bool requireCoverage, CancellationToken cancellationToken)
		{
			var scope = ReadScope (tx, folders);
			using var cmd = Command (tx, string.Empty);
			var search = new ImapSearch (cmd, plan.ReferenceTime, incarnation, scope);
			var members = new List<long> ();
			int matches, unconfirmed;

			search.Prepare (plan, scope.Keys, offset, count);
			var coverage = requireCoverage || search.Tests.Count != 0 ?
				ReadBodyCoverage (tx, scope, search.Tests, search.Exhaustive, cancellationToken) : null;

			cancellationToken.ThrowIfCancellationRequested ();

			using (var reader = cmd.ExecuteReader ()) {
				if (!reader.Read ())
					throw new InvalidDataException ("Missing IMAP search counts.");

				matches = reader.GetInt32 (0);
				unconfirmed = reader.GetInt32 (1);

				do {
					cancellationToken.ThrowIfCancellationRequested ();

					if (!reader.IsDBNull (2))
						members.Add (reader.GetInt64 (2));
				} while (reader.Read ());
			}

			var messages = members.Count == 0 ? [] : ReadSearchHits (tx, members.ToArray ());
			var page = new ImapReplicaPage (incarnation, scope.Revision, scope.Complete, messages) {
				ContentRevision = search.Tests.Count == 0 ? null : scope.ContentRevision
			};

			cancellationToken.ThrowIfCancellationRequested ();

			return new ImapSearchResult (page, matches, unconfirmed, coverage);
		}

		static List<ImapReplicaMessage> ReadSearchHits (SqliteTransaction tx, long[] members, int[]? positions = null)
		{
			using var cmd = PageCommand (tx, """
				WITH matches AS MATERIALIZED (
					SELECT p.id,p.message,p.received,slot.key AS position FROM json_each($members) slot
					CROSS JOIN imap_members p JOIN imap_folders f ON f.id=p.folder AND f.validity=p.validity
					WHERE p.id=slot.value AND p.retired=0
				), page AS (
					SELECT message,max(received) AS newest,min(position) AS position FROM matches GROUP BY message
				)
				""", positions != null);

			cmd.Parameters.AddWithValue ("$members", JsonSerializer.Serialize (members, StorageJson.Default.Int64Array));
			return ReadMessages (cmd, positions);
		}

		sealed class ImapSearch
		{
			readonly SqliteCommand command;
			readonly DateTimeOffset reference;
			readonly Guid incarnation;
			readonly long revision;
			string? folder;
			bool summaries, flags, nullable;
			int functions;

			internal readonly List<BodyTest> Tests = [];
			internal readonly HashSet<long> Exhaustive = [];

			/// <summary>
			/// Binds a plan to a private read connection and the plan's fixed clock.
			/// </summary>
			internal ImapSearch (SqliteCommand command, DateTimeOffset reference, Guid incarnation, ImapScope scope)
			{
				this.command = command;
				this.reference = reference;
				this.incarnation = incarnation;
				revision = scope.Revision;
				folder = scope.SingleFolder;
			}

			string Predicate (MailSearchPlan? plan)
			{
				var predicate = plan == null ? "1" : Compile (plan.WithAttachments);

				if (plan != null && plan.WithAttachments != plan.WithoutAttachments)
					predicate = $"CASE WHEN m.attached THEN {predicate} ELSE {Compile (plan.WithoutAttachments)} END";

				return predicate;
			}

			string ScopedPredicate (IReadOnlyDictionary<Guid, MailSearchPlan> resolved)
			{
				var first = resolved.Values.First ();

				if (resolved.Values.All (plan => plan == first)) {
					folder = resolved.Count == 1 ? resolved.Keys.First ().ToString ("D").ToUpperInvariant () : null;
					return Predicate (first);
				}

				// Resolving a folder term can produce many plans with the same remaining operands.
				var branches = new StringBuilder ("CASE");

				foreach (var group in resolved.GroupBy (pair => (pair.Value.WithAttachments, pair.Value.WithoutAttachments))) {
					var names = group.Select (pair => pair.Key.ToString ("D").ToUpperInvariant ()).ToArray ();
					var scope = Parameter (JsonSerializer.Serialize (names, StorageJson.Default.StringArray));

					folder = names.Length == 1 ? names[0] : null;
					branches.Append ($" WHEN f.stable IN (SELECT value FROM json_each({scope})) THEN {Predicate (group.First ().Value)}");
				}

				return branches.Append (" ELSE 0 END").ToString ();
			}

			/// <summary>
			/// Projects one nullable value per condition on every occurrence, including nonmatches
			/// that can connect replies. Register all body tests before the single coverage scan.
			/// </summary>
			internal void PrepareConversation (string keys, IReadOnlyDictionary<Guid, (MailSearchPlan[] Conditions, bool HideDeleted)> folders)
			{
				var columns = new StringBuilder ();

				int count = folders.Values.First ().Conditions.Length;

				for (int i = 0; i < count; i++) {
					var plans = folders.ToDictionary (item => item.Key, item => item.Value.Conditions[i]);

					columns.Append (',').Append (ScopedPredicate (plans));
				}

				command.Parameters.AddWithValue ("$keys", keys);
				command.CommandText = $"""
					SELECT p.id,{ThreadFields},p.validity,p.uid,f.stable{columns}
					FROM imap_folders f JOIN imap_members p ON p.folder=f.id AND p.validity=f.validity AND p.retired=0
					JOIN messages m ON m.id=p.message LEFT JOIN gmail g ON g.message=m.id
					{(summaries ? "JOIN message_summaries s ON s.message=m.id" : string.Empty)}
					WHERE f.stable IN (SELECT value FROM json_each($keys)) ORDER BY f.id,p.uid
					""";
			}

			/// <summary>
			/// Compiles the scoped occurrences and registers the body evidence needed before execution.
			/// A null plan selects every active occurrence. Unknown matches retain a null predicate.
			/// </summary>
			internal string Candidates (MailSearchPlan? plan, string keys, IReadOnlyDictionary<Guid, MailSearchPlan>? resolved = null)
			{
				string predicate = resolved == null ? Predicate (plan) : ScopedPredicate (resolved);

				command.Parameters.AddWithValue ("$keys", keys);

				return $"""
					SELECT p.id,p.message,p.received,p.uid,{(nullable ? predicate : "1")} AS matched
					FROM imap_folders f JOIN imap_members p ON p.folder=f.id AND p.validity=f.validity AND p.retired=0
					JOIN messages m ON m.id=p.message
					{(summaries ? "JOIN message_summaries s ON s.message=m.id" : string.Empty)}
					{(flags ? "LEFT JOIN gmail g ON g.message=m.id" : string.Empty)}
					WHERE f.stable IN (SELECT value FROM json_each($keys)) AND {(nullable ? "1" : predicate)}
					""";
			}

			/// <summary>
			/// Selects one arrival-ordered page and counts logical hits before paging.
			/// </summary>
			internal void Prepare (MailSearchPlan plan, string keys, int offset, int count)
			{
				// SQLite AND, OR and NOT retain unknown evidence. A confirmed placement wins
				// over an undecided one, but only the confirmed placements are action targets.
				command.CommandText = $"""
					WITH candidates AS MATERIALIZED ({Candidates (plan, keys)}), results AS MATERIALIZED (
						SELECT message,max(received) FILTER (WHERE matched) AS newest
						FROM candidates WHERE matched IS NOT FALSE GROUP BY message
					), page AS (
						SELECT message FROM results WHERE newest IS NOT NULL ORDER BY newest DESC,message LIMIT $count OFFSET $offset
					), totals AS (
						SELECT count(newest) AS hits,count(*)-count(newest) AS undecided FROM results
					)
					SELECT hits,undecided,c.id FROM totals LEFT JOIN candidates c ON c.matched AND c.message IN (SELECT message FROM page)
					""";
				command.Parameters.AddWithValue ("$offset", offset);
				command.Parameters.AddWithValue ("$count", count);
			}

			string Parameter (object value)
			{
				string name = "$v" + command.Parameters.Count;

				command.Parameters.AddWithValue (name, value);
				return name;
			}

			string Test<T> (string column, Func<T, bool?> matches)
			{
				string name = "test" + functions++;

				command.Connection!.CreateFunction (name, matches, isDeterministic: true);
				return $"{name}({column})";
			}

			string Body (Func<string, bool> matches, bool prefix, string? literal)
			{
				var test = new BodyTest (matches, prefix, FieldSearchQuery.IndexPhrase ("body", literal), []);

				nullable = true;
				Tests.Add (test);
				return Test<long> ("m.id", id => test.Hits.Contains (id) ? true : Exhaustive.Contains (id) ? false : null);
			}

			string Flag (MessageFlags flag, bool present)
			{
				flags = true;
				return $"(({EffectiveFlags} & {(int) flag}){(present ? "<>" : "=")}0)";
			}

			string Date (DateSearchQuery date)
			{
				string op = date.Term switch {
					SearchTerm.SentOn or SearchTerm.DeliveredOn => "=",
					SearchTerm.SentBefore or SearchTerm.DeliveredBefore => "<",
					SearchTerm.SentSince or SearchTerm.DeliveredAfter => ">=",
					_ => throw new NotSupportedException ($"Unsupported IMAP date predicate: {date.Term}.")
				};

				if (date.Term is SearchTerm.SentOn or SearchTerm.SentBefore or SearchTerm.SentSince)
					return $"(m.sent_day IS NOT NULL AND m.sent_day{op}{Parameter (DateOnly.FromDateTime (date.Date).DayNumber)})";

				var day = date.Date.Date;

				return Test<long> ("p.received", ticks => {
					var received = new DateTimeOffset (ticks, TimeSpan.Zero).ToLocalTime ().Date;

					return date.Term switch {
						SearchTerm.DeliveredOn => received == day,
						SearchTerm.DeliveredBefore => received < day,
						_ => received >= day
					};
				});
			}

			string EnvelopeText (TextSearchQuery query)
			{
				string value = query.Text.Normalize ();
				string column, verify;

				if (query.Term == SearchTerm.SubjectContains) {
					column = "subject";
					verify = Test<string?> ("m.subject", subject => subject?.Normalize ().Contains (value, StringComparison.OrdinalIgnoreCase) == true);
				} else {
					summaries = true;
					column = query.Term == SearchTerm.FromContains ? "author" : "recipients";
					verify = Test<string> ("s.envelope", raw => {
						var envelope = ParseEnvelope (raw);
						var addresses = query.Term switch {
							SearchTerm.FromContains => envelope.From,
							SearchTerm.ToContains => envelope.To,
							SearchTerm.CcContains => envelope.Cc,
							_ => envelope.Bcc
						};

						return addresses.ToString ().Normalize ().Contains (value, StringComparison.OrdinalIgnoreCase);
					});
				}

				return IndexedText (column, value, verify);
			}

			string IndexedText (string column, string? literal, string verify)
			{
				var phrase = FieldSearchQuery.IndexPhrase (column, literal);

				if (phrase == null)
					return verify;

				// CASE avoids parsing non-candidates even in a SELECT expression. A trigram
				// match in another recipient field cannot establish this operand under NOT.
				return $"CASE WHEN m.id IN (SELECT rowid FROM imap_envelope_search WHERE imap_envelope_search MATCH {Parameter (phrase)}) THEN {verify} ELSE 0 END";
			}

			string CheckedHeader (string name, string verify)
			{
				summaries = nullable = true;
				string checkedSets = $"SELECT h.id FROM header_sets h,json_each(h.names) n WHERE n.value={Parameter (name)} COLLATE NOCASE";

				return $"CASE WHEN s.header_set IN ({checkedSets}) THEN {verify} END";
			}

			string Header (string name, Func<HeaderList, bool> matches)
			{
				string verify = Test<byte[]> ("s.headers", bytes => matches (ParseHeaders (bytes)));

				return CheckedHeader (name, verify);
			}

			string Identifier (MailSearchPlan.IdentifierSearchQuery query)
			{
				string id = query.Value[1..^1];
				string value = Parameter (id);

				if (query.Field == "List-Id")
					return CheckedHeader (query.Field, $"m.id IN (SELECT id FROM messages WHERE list_id={value})");

				// SQLite's built-in NOCASE indexes only fold ASCII.
				if (!Ascii.IsValid (id)) {
					command.Connection!.CreateCollation ("IMAP_ID", StringComparer.OrdinalIgnoreCase.Compare);
					value += " COLLATE IMAP_ID";
				} else {
					value += " COLLATE NOCASE";
				}

				if (query.Field == "References") {
					nullable = true;
					return $"CASE WHEN m.refs IS NOT NULL THEN m.id IN (SELECT message FROM imap_references WHERE identifier={value}) END";
				}

				string column = query.Field == "Message-Id" ? "mime_id" : "parent";

				return $"(m.id IN (SELECT id FROM messages WHERE {column}={value}))";
			}

			string Mime (MimeSearchQuery query)
			{
				if (query.IsProtection)
					return Test<string> ("m.protection", value => query.Matches (value));

				if (query.IsMimeType) {
					string matches = Test<string> ("part.media_type", type => query.Matches (type));

					return $"EXISTS (SELECT 1 FROM mime_sections part WHERE part.message=m.id AND part.media_type IS NOT NULL AND {matches})";
				}

				string name = Test<string> ("file.value", value => query.Matches (value));

				return IndexedText ("filenames", query.FilenameLiteral, $"EXISTS (SELECT 1 FROM json_each(m.filenames) file WHERE {name})");
			}

			string ServerPredicate (ServerMatches matches)
			{
				if (matches.Incarnation != incarnation || matches.Revision != revision ||
					!Guid.TryParse (folder, out var key) || key != matches.Folder)
					throw new InvalidOperationException ("The IMAP search belongs to a different mailbox snapshot.");

				var predicate = $"p.uid IN (SELECT value FROM json_each({Parameter (matches.Matches)}))";

				return matches.Local == null ? $"({predicate})" : $"coalesce({Compile (matches.Local)},{predicate})";
			}

			string Compile (SearchQuery? query)
			{
				switch (query) {
				case null:
					return "0";
				case ServerMatches matches:
					return ServerPredicate (matches);
				case { Term: SearchTerm.All }:
					return "1";
				case BinarySearchQuery { Term: SearchTerm.And or SearchTerm.Or } binary:
					return $"({Compile (binary.Left)} {(binary.Term == SearchTerm.And ? "AND" : "OR")} {Compile (binary.Right)})";
				case UnarySearchQuery { Term: SearchTerm.Not } not:
					return $"(NOT ({Compile (not.Operand)}))";
				case { Term: SearchTerm.Seen or SearchTerm.NotSeen }:
					return Flag (MessageFlags.Seen, query.Term == SearchTerm.Seen);
				case { Term: SearchTerm.Flagged or SearchTerm.NotFlagged }:
					return Flag (MessageFlags.Flagged, query.Term == SearchTerm.Flagged);
				case { Term: SearchTerm.Answered or SearchTerm.NotAnswered }:
					return Flag (MessageFlags.Answered, query.Term == SearchTerm.Answered);
				case { Term: SearchTerm.Draft or SearchTerm.NotDraft }:
					return Flag (MessageFlags.Draft, query.Term == SearchTerm.Draft);
				case { Term: SearchTerm.Deleted or SearchTerm.NotDeleted }:
					return Flag (MessageFlags.Deleted, query.Term == SearchTerm.Deleted);
				case MailSearchPlan.GmailLabelQuery label:
					return $"(m.id IN (SELECT message FROM effective_gmail_labels WHERE name={Parameter (label.Name)}))";
				case TextSearchQuery { Term: SearchTerm.Keyword or SearchTerm.NotKeyword } keyword:
					return $"(p.id {(query.Term == SearchTerm.Keyword ? "IN" : "NOT IN")} (SELECT member FROM imap_keywords WHERE name={Parameter (keyword.Text)}))";
				case NumericSearchQuery { Term: SearchTerm.LargerThan or SearchTerm.SmallerThan } size:
					if (size.Value > long.MaxValue)
						return size.Term == SearchTerm.SmallerThan ? "1" : "0";
					return $"(m.size{(size.Term == SearchTerm.LargerThan ? ">" : "<")}{Parameter ((long) size.Value)})";
				case NumericSearchQuery { Term: SearchTerm.Older or SearchTerm.Younger } age:
					return Test<long> ("p.received", ticks => MailSearchPlan.MatchesAge (age, reference, new DateTimeOffset (ticks, TimeSpan.Zero)));
				case DateSearchQuery date:
					return Date (date);
				case TextSearchQuery { Term: SearchTerm.BodyContains } body:
					return Body (text => text.Contains (body.Text, StringComparison.OrdinalIgnoreCase), true, body.Text);
				case TextSearchQuery {
					Term: SearchTerm.SubjectContains or SearchTerm.FromContains or SearchTerm.ToContains or
					SearchTerm.CcContains or SearchTerm.BccContains
				} text:
					return EnvelopeText (text);
				case MailSearchPlan.IdentifierSearchQuery identifier:
					return Identifier (identifier);
				case HeaderSearchQuery header:
					string value = header.Value.Normalize ();

					return Header (header.Field, headers => headers.Any (item => item.Field.Equals (header.Field, StringComparison.OrdinalIgnoreCase) &&
						item.Value.Normalize ().Contains (value, StringComparison.OrdinalIgnoreCase)));
				case FieldSearchQuery { Name: "body" } field:
					return Body (field.IsMatch, false, field.RequiredLiterals.FirstOrDefault ());
				case FieldSearchQuery { Name: "subject" } field:
					return IndexedText ("subject", field.RequiredLiterals.FirstOrDefault (),
						Test<string?> ("m.subject", subject => field.IsMatch (subject?.Normalize () ?? string.Empty)));
				case FieldSearchQuery { Name: "messageid" or "inreplyto" } field:
					return Test<string?> (field.Name == "messageid" ? "m.mime_id" : "m.parent", id => id != null && field.IsMatch (id));
				case FieldSearchQuery { UsesEnvelope: true } field:
					summaries = true;
					return Test<string> ("s.envelope", raw => field.MatchesEnvelope (ParseEnvelope (raw)));
				case FieldSearchQuery { HeaderName: { } name } field:
					return Header (name, field.MatchesHeaders);
				case MimeSearchQuery mime:
					return Mime (mime);
				default:
					throw new NotSupportedException ($"Unsupported offline IMAP search predicate: {query.Term}.");
				}
			}
		}
	}
}
