// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Counts logical messages in the selected mailboxes before filtering or paging.
	/// </summary>
	/// <remarks>
	/// The six text counts are disjoint. A Gmail message is counted once across placements.
	/// Neither a preview nor an attachment is body text. Text availability does not imply
	/// that the message can be rendered or exported as an original.
	/// </remarks>
	/// <param name="Incarnation">Identity of the account database.</param>
	/// <param name="Revision">Membership and edit snapshot revision.</param>
	/// <param name="ContentRevision">Payload snapshot revision, independent of index progress.</param>
	/// <param name="IsInventoryComplete">Whether every selected folder has a complete inventory.</param>
	/// <param name="Complete">All eligible text alternatives are available.</param>
	/// <param name="Partial">Some text sections or prefixes are present, but coverage is incomplete.</param>
	/// <param name="Missing">Eligible text is known but none has been downloaded.</param>
	/// <param name="Unknown">Known messages without an inventory of eligible text.</param>
	/// <param name="NoText">The known MIME structure contains no eligible text.</param>
	/// <param name="Unavailable">Protected or undecodable bodies without usable text.</param>
	public sealed record ImapBodyCoverage (Guid Incarnation, long Revision, long ContentRevision, bool IsInventoryComplete,
		int Complete, int Partial, int Missing, int Unknown, int NoText, int Unavailable);

	/// <summary>
	/// Separates confirmed offline matches and undecided predicates from scope-wide body coverage.
	/// </summary>
	/// <param name="Page">Confirmed hits with only their selected mailbox occurrences.</param>
	/// <param name="Coverage">Text availability at the same snapshot as the page.</param>
	/// <param name="TotalMatches">Confirmed logical matches before paging.</param>
	/// <param name="Unconfirmed">Known logical messages whose predicate cannot yet be decided.</param>
	public sealed record ImapBodySearchResult (ImapReplicaPage Page, ImapBodyCoverage Coverage, int TotalMatches, int Unconfirmed);

	public sealed partial class OfflineMailStore
	{
		enum BodyState { Complete, Partial, Missing, Unknown, NoText, Unavailable }

		sealed class BodyEvidence
		{
			internal readonly List<string> Parts = [];
			internal readonly List<string> Prefixes = [];
			internal BodyState State;
		}

		sealed record BodyTest (Func<string, bool> Matches, bool AllowPrefix, string? Phrase, HashSet<long> Hits);

		/// <summary>
		/// Reads the account-local change stamp for derived indexes of summaries and cached text.
		/// </summary>
		/// <remarks>
		/// Compare the incarnation as well as the counters. Flag and label edits alone do not
		/// change the inventory stamp. Remember the pre-scan stamp only after a successful pass.
		/// </remarks>
		/// <returns>The database identity, last inventory revision and payload revision.</returns>
		public (Guid Incarnation, long Inventory, long Content) ReadImapIndexStamp ()
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT last_inventory,content_revision FROM replica WHERE incarnation=$incarnation";
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);

			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The mail replica was replaced.");

			return (incarnation, reader.GetInt64 (0), reader.GetInt64 (1));
		}

		/// <summary>
		/// Decodes the complete, locally available body text parts of a page of IMAP occurrences.
		/// </summary>
		/// <remarks>
		/// Validates every membership in one read transaction, even for shared Gmail content.
		/// No download, retention change or indexing pass is required. A missing alternative
		/// does not hide other parts. Prefixes, attachments and related resources are excluded.
		/// The returned strings are detached from SQLite.
		/// </remarks>
		/// <param name="items">Logical message, folder, membership and generation-qualified UID for each row.</param>
		/// <param name="cancellationToken">Cancels the page without returning partial results.</param>
		/// <returns>Visible parts and text coverage in input order, including rows with no cached text.</returns>
		/// <exception cref="InvalidOperationException">
		/// An occurrence no longer belongs to the specified message, mailbox or replica.
		/// </exception>
		public IReadOnlyList<(IReadOnlyList<string> Parts, bool Complete)> ReadImapText (
			IReadOnlyList<(Guid Message, Guid Folder, Guid Membership, UniqueId Uid)> items, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (items);
			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			using var tx = db.BeginTransaction (deferred: true);
			using var cmd = Command (tx, string.Empty);
			var results = new List<(IReadOnlyList<string>, bool)> (items.Count);

			foreach (var (message, folder, membership, uid) in items) {
				cancellationToken.ThrowIfCancellationRequested ();

				cmd.Parameters.Clear ();
				var target = BindContentTarget (cmd, message, ContentMembership (folder, membership, uid));

				if (results.Count == 0) {
					cmd.CommandText = $"""
						SELECT m.id,m.body_parts,m.opaque,s.id,s.kind,s.complete
						FROM messages m LEFT JOIN mime_sections s ON s.message=m.id AND s.complete
							AND s.kind IN ({(int) ImapSectionKind.BodyText},{(int) ImapSectionKind.Original})
						WHERE {target} ORDER BY s.kind DESC,s.id
						""";
				}

				using var reader = cmd.ExecuteReader ();
				var body = new BodyEvidence ();

				if (!reader.Read ())
					throw new InvalidOperationException ("The IMAP occurrence no longer matches the cached message.");

				ReadBodyEvidence (tx, reader, body, true, cancellationToken, collectParts: true);
				results.Add ((body.Parts, body.State is BodyState.Complete or BodyState.NoText));
			}

			return results;
		}

		/// <summary>
		/// Reads local body coverage independently of any query, without promoting or fetching content.
		/// </summary>
		/// <param name="folders">Stable mailbox keys in this account.</param>
		/// <param name="cancellationToken">Cancels scanning the inventory or decoding pending sections.</param>
		/// <returns>Counts and snapshot identity for the selected scope.</returns>
		public ImapBodyCoverage ReadImapBodyCoverage (IReadOnlyCollection<Guid> folders, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			using var tx = db.BeginTransaction (deferred: true);

			return ReadBodyCoverage (tx, ReadScope (tx, folders), [], [], cancellationToken);
		}

		/// <summary>
		/// Searches cached IMAP bodies with a portable Gmail or Outlook search plan.
		/// </summary>
		/// <remarks>
		/// Supports the same predicates as <see cref="SearchImapMessages"/> but always reports body
		/// coverage. Only stable literal hits can use a plain text prefix. A missing alternative
		/// leaves a miss undecided even under NOT. The trigram index only eliminates impossible
		/// candidates; pending work and candidate hits are checked against the committed MIME bytes.
		/// Do not combine pages across changes to either coverage revision or the database identity.
		/// </remarks>
		/// <param name="folders">Stable mailbox keys in this account.</param>
		/// <param name="plan">The parsed expression, not a server search or a request to widen the scope.</param>
		/// <param name="offset">Number of confirmed logical matches to skip.</param>
		/// <param name="count">Maximum number of confirmed logical matches to return.</param>
		/// <param name="cancellationToken">Cancels between messages, MIME parts and chunks.</param>
		/// <returns>A page ordered by newest scoped arrival, query counts and independent coverage.</returns>
		/// <exception cref="NotSupportedException">
		/// The expression requires a predicate outside the supported offline subset.
		/// </exception>
		public ImapBodySearchResult SearchImapBodies (IReadOnlyCollection<Guid> folders, MailSearchPlan plan, int offset, int count,
			CancellationToken cancellationToken = default)
		{
			var result = SearchMessages (folders, plan, offset, count, true, cancellationToken);

			return new ImapBodySearchResult (result.Page, result.Coverage!, result.TotalMatches, result.Unconfirmed);
		}

		ImapBodyCoverage ReadBodyCoverage (SqliteTransaction tx, ImapScope scope, List<BodyTest> tests, HashSet<long> exhaustive, CancellationToken cancellationToken)
		{
			var phrases = tests.Select (test => test.Phrase).Distinct ().ToArray ();
			var body = new BodyEvidence ();
			int complete = 0, partial = 0, missing = 0, unknown = 0, noText = 0, unavailable = 0;

			// Union every possible leaf hit, including negated terms. AND can match across
			// alternatives; neither a join between alternatives nor a negated FTS test is exact.
			bool prune = phrases.Length is > 0 and <= 32 && !phrases.Contains (null);
			string candidate = prune ? "s.id IN (SELECT rowid FROM imap_body_search WHERE imap_body_search MATCH $match)" : "1";
			using var cmd = Command (tx, $"""
				WITH scope AS (
					SELECT DISTINCT p.message FROM imap_folders f JOIN imap_members p
						ON p.folder=f.id AND p.validity=f.validity AND p.retired=0
					WHERE f.stable IN (SELECT value FROM json_each($keys))
				)
				SELECT m.id,m.body_parts,m.opaque,s.id,s.kind,s.complete,s.text_version,s.decoded,{candidate}
				FROM scope JOIN messages m ON m.id=scope.message
				LEFT JOIN mime_sections s ON s.message=m.id AND s.available IS NOT NULL
					AND (s.kind={(int) ImapSectionKind.BodyText} OR (s.kind={(int) ImapSectionKind.Original} AND s.complete))
				ORDER BY m.id,s.kind DESC,s.id
				""");

			cmd.Parameters.AddWithValue ("$keys", scope.Keys);

			if (prune)
				cmd.Parameters.AddWithValue ("$match", string.Join (" OR ", phrases));

			using (var reader = cmd.ExecuteReader ()) {
				bool more = reader.Read ();

				while (more) {
					cancellationToken.ThrowIfCancellationRequested ();

					long id = reader.GetInt64 (0);

					more = ReadBodyEvidence (tx, reader, body, tests.Count != 0, cancellationToken);
					switch (body.State) {
					case BodyState.Complete:
						complete++;
						break;
					case BodyState.Partial:
						partial++;
						break;
					case BodyState.Missing:
						missing++;
						break;
					case BodyState.Unknown:
						unknown++;
						break;
					case BodyState.NoText:
						noText++;
						break;
					case BodyState.Unavailable:
						unavailable++;
						break;
					}

					if (tests.Count != 0 && body.State is BodyState.Complete or BodyState.NoText)
						exhaustive.Add (id);

					foreach (var test in tests) {
						if (body.Parts.Any (test.Matches) || (test.AllowPrefix && body.Prefixes.Any (test.Matches)))
							test.Hits.Add (id);
					}
				}
			}

			return new ImapBodyCoverage (incarnation, scope.Revision, scope.ContentRevision, scope.Complete,
				complete, partial, missing, unknown, noText, unavailable);
		}

		static bool ReadBodyEvidence (SqliteTransaction tx, SqliteDataReader reader, BodyEvidence body, bool search, CancellationToken cancellationToken,
			bool collectParts = false)
		{
			long message = reader.GetInt64 (0);
			int expected = reader.IsDBNull (1) ? -1 : reader.GetInt32 (1);
			bool opaque = reader.GetBoolean (2), started = false, failed = false, more;
			int ready = 0;

			body.Parts.Clear ();
			body.Prefixes.Clear ();

			do {
				if (expected <= 0 || ready == expected || reader.IsDBNull (3))
					continue;

				long id = reader.GetInt64 (3);
				bool original = (ImapSectionKind) reader.GetInt32 (4) == ImapSectionKind.Original;

				if (!reader.GetBoolean (5)) {
					started = true;

					if (search)
						body.Prefixes.AddRange (ReadBodyText (tx, id, expected, false, cancellationToken));

					continue;
				}

				int decoded;

				if (!collectParts && reader.GetInt32 (6) == BodyTextVersion && (!search || !reader.GetBoolean (8))) {
					decoded = reader.GetInt32 (7);
				} else {
					var parts = ReadBodyText (tx, id, expected, true, cancellationToken);

					decoded = parts.Count;

					if (search) {
						// A fully decoded original already includes any separately cached alternatives.
						if (collectParts && original && decoded == expected)
							body.Parts.Clear ();

						body.Parts.AddRange (parts);
					}
				}

				// The original overlaps separately downloaded parts; never add the two counts.
				ready = original ? Math.Max (ready, decoded) : ready + decoded;
				failed |= decoded == 0;
			} while ((more = reader.Read ()) && reader.GetInt64 (0) == message);

			body.State = expected < 0 ? BodyState.Unknown :
				expected == 0 && !opaque ? BodyState.NoText :
				ready == expected && !opaque ? BodyState.Complete :
				ready > 0 || started ? BodyState.Partial :
				opaque || failed ? BodyState.Unavailable : BodyState.Missing;

			return more;
		}
	}
}
