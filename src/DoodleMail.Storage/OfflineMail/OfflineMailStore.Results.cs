// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MailKit;
using MailKit.Search;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Supplies display fields for one ordered result without loading its MIME structure or content.
	/// </summary>
	/// <param name="Thread">The representative membership, effective flags and threading fields.</param>
	/// <param name="FolderKey">Mailbox owning the representative UID.</param>
	/// <param name="MessageKey">Logical message key shared by all matching Gmail occurrences.</param>
	/// <param name="Envelope">Detached display addresses, subject and sent date.</param>
	/// <param name="Size">Original size in octets.</param>
	/// <param name="Importance">Priority used by the result order.</param>
	/// <param name="PreviewText">Server preview, if available.</param>
	/// <param name="ListIdHeader">First List-Id value, or an empty string if absent.</param>
	/// <param name="AttachmentNames">Known names of visible attachments, excluding unnamed parts.</param>
	public sealed record ImapListRow (ImapThreadRow Thread, Guid FolderKey, Guid MessageKey, Envelope Envelope, long Size,
		int Importance, string? PreviewText, string ListIdHeader, IReadOnlyList<string> AttachmentNames)
	{
		/// <summary>
		/// Gets the declared outer MIME protection without opening the message body.
		/// </summary>
		public string Protection { get; init; } = string.Empty;
	}

	public sealed partial class OfflineMailStore
	{
		/// <summary>
		/// Captures an ordered, randomly pageable result from the account's local IMAP inventory.
		/// </summary>
		/// <remarks>
		/// Resolve account, identity and folder operators before capture. Filtering precedes grouping.
		/// Gmail results keep only confirmed placements and use their newest arrival. Mailbox order
		/// uses the first matching UID in one folder and arrival across folders, where UIDs cannot
		/// be compared. Reverse sorts still break ties by ascending UID within a mailbox.
		/// From and To use the first address's display name, falling back to the full address.
		/// The snapshot keeps no connection or read transaction open between pages.
		/// </remarks>
		/// <param name="folders">Stable mailbox keys from this account.</param>
		/// <param name="field">Primary order, independent of server SORT capabilities.</param>
		/// <param name="descending">Reverse the primary key, not its tie-breaker.</param>
		/// <param name="plan">A portable offline predicate, or null for the full inventory.</param>
		/// <param name="cancellationToken">Cancels capture without publishing a partial result.</param>
		/// <returns>A fixed order with the search counts and coverage at capture time.</returns>
		public ImapResultSnapshot CaptureImapResults (IReadOnlyCollection<Guid> folders, MailSortField field, bool descending,
			MailSearchPlan? plan = null, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (folders);

			cancellationToken.ThrowIfCancellationRequested ();

			return new ImapResultSnapshot (this, folders, field, descending, plan, cancellationToken);
		}

		/// <summary>
		/// Captures one account search after resolving folder predicates separately for each mailbox.
		/// </summary>
		/// <remarks>
		/// Derive all plans from the same submitted query so relative dates have one reference time.
		/// Only confirmed occurrences contribute to a logical message's order and action targets.
		/// </remarks>
		/// <param name="plans">Remaining portable conditions by stable mailbox key, including view filters.</param>
		/// <param name="field">Primary sort field.</param>
		/// <param name="descending">Whether to reverse the primary order.</param>
		/// <param name="cancellationToken">Cancels capture without returning a partial order.</param>
		/// <returns>The confirmed result slots and coverage at a single replica revision.</returns>
		public ImapResultSnapshot CaptureImapSearch (IReadOnlyDictionary<Guid, MailSearchPlan> plans, MailSortField field,
			bool descending, CancellationToken cancellationToken = default)
		{
			return CaptureImapSearch (plans, field, descending, false, cancellationToken);
		}

		/// <summary>
		/// Captures the confirmed account results for a caller that may rank them using cached bodies.
		/// </summary>
		/// <remarks>
		/// Body predicates always track content. When ranking also depends on cached text, check
		/// the page's currency after scoring and before publishing or acting on the shortlist.
		/// No database transaction survives capture.
		/// </remarks>
		/// <param name="plans">Portable predicates resolved separately for each mailbox.</param>
		/// <param name="field">Primary order before ranking.</param>
		/// <param name="descending">Whether to reverse the primary order.</param>
		/// <param name="trackContent">Invalidate the snapshot on content changes even for metadata-only predicates.</param>
		/// <param name="cancellationToken">Cancels capture without returning a partial order.</param>
		/// <returns>The ordered logical results and their exact matching placements.</returns>
		public ImapResultSnapshot CaptureImapSearch (IReadOnlyDictionary<Guid, MailSearchPlan> plans, MailSortField field,
			bool descending, bool trackContent, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (plans);

			cancellationToken.ThrowIfCancellationRequested ();

			if (plans.Count == 0 || plans.Values.Any (plan => plan == null))
				throw new ArgumentException ("Specify a search plan for each mailbox.", nameof (plans));

			var first = plans.Values.First ();

			if (plans.Values.Any (plan => plan.ReferenceTime != first.ReferenceTime))
				throw new ArgumentException ("Resolve all mailbox conditions from the same query.", nameof (plans));

			return new ImapResultSnapshot (this, plans.Keys.ToArray (), field, descending, first, cancellationToken,
				plans.Values.All (plan => plan == first) ? null : plans, trackContent: trackContent);
		}

		/// <summary>
		/// Retains result slots and their exact matching occurrences, not full messages or live mailbox positions.
		/// </summary>
		public sealed class ImapResultSnapshot
		{
			readonly OfflineMailStore store;
			readonly Guid[] folders;
			readonly long[] members;
			readonly int[]? starts;
			readonly long? contentRevision;

			/// <summary>
			/// Captures non-reusable membership row IDs under a single read revision.
			/// Grouped results also store the start of each range and a final end offset.
			/// </summary>
			internal ImapResultSnapshot (OfflineMailStore store, IReadOnlyCollection<Guid> folders, MailSortField field,
				bool descending, MailSearchPlan? plan, CancellationToken cancellationToken, IReadOnlyDictionary<Guid, MailSearchPlan>? resolved = null,
				ConversationMatches? conversation = null, bool trackContent = false)
			{
				this.store = store;
				this.folders = folders.ToArray ();
				Field = field;
				Descending = descending;

				string column = field switch {
					MailSortField.Index => "uid",
					MailSortField.Date => "received",
					MailSortField.From => "sender",
					MailSortField.To => "recipient",
					MailSortField.Subject => "sort_subject",
					MailSortField.Size => "size",
					MailSortField.Importance => "importance",
					_ => throw new ArgumentOutOfRangeException (nameof (field))
				};
				string direction = descending ? "DESC" : "ASC";
				using var db = store.Open ();
				using var tx = db.BeginTransaction (deferred: true);
				var scope = store.ReadScope (tx, this.folders);
				using var cmd = Command (tx, string.Empty);
				using var interrupt = cancellationToken.Register (() => SQLitePCL.raw.sqlite3_interrupt (db.Handle));
				var ids = new List<long> ();

				Revision = scope.Revision;
				IsComplete = scope.Complete;

				try {
					cancellationToken.ThrowIfCancellationRequested ();

					var mailbox = scope.Repeated ? null : scope.SingleFolder;
					bool unfiltered = plan == null || plan.WithAttachments == SearchQuery.All && plan.WithoutAttachments == SearchQuery.All;

					if (mailbox != null && conversation == null && unfiltered) {
						ReadMailboxOrder (cmd, mailbox, null, column, direction, ids, cancellationToken);
					} else {
						string candidates;

						if (conversation != null) {
							candidates = ConversationCandidates (cmd, scope, conversation);
							Coverage = conversation.Coverage;
						} else {
							var search = new ImapSearch (cmd, plan?.ReferenceTime ?? default, store.incarnation, scope);

							candidates = search.Candidates (plan, scope.Keys, resolved);

							if (search.Tests.Count != 0)
								Coverage = store.ReadBodyCoverage (tx, scope, search.Tests, search.Exhaustive, cancellationToken);
						}

						if (mailbox != null)
							Unconfirmed = ReadMailboxOrder (cmd, mailbox, candidates, column, direction, ids, cancellationToken);
						else
							(starts, Unconfirmed) = ReadGroupedOrder (cmd, candidates, scope.SingleFolder != null, column, direction, ids, cancellationToken);
					}
				} catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) {
					throw new OperationCanceledException (null, ex, cancellationToken);
				}

				cancellationToken.ThrowIfCancellationRequested ();
				contentRevision = trackContent ? scope.ContentRevision : Coverage?.ContentRevision;
				members = ids.ToArray ();
			}

			ImapResultSnapshot (ImapResultSnapshot original, long[] members, int[]? starts)
			{
				store = original.store;
				folders = original.folders;
				Revision = original.Revision;
				IsComplete = original.IsComplete;
				Field = original.Field;
				Descending = original.Descending;
				Unconfirmed = original.Unconfirmed;
				Coverage = original.Coverage;
				contentRevision = original.contentRevision;
				this.members = members;
				this.starts = starts;
			}

			static string ConversationCandidates (SqliteCommand cmd, ImapScope scope, ConversationMatches matches)
			{
				if (matches.Revision != scope.Revision || matches.Coverage != null && matches.Coverage.ContentRevision != scope.ContentRevision)
					throw new InvalidOperationException ("The mailbox changed during conversation search.");

				cmd.Parameters.AddWithValue ("$hits", JsonSerializer.Serialize (matches.Hits, StorageJson.Default.Int64Array));
				cmd.Parameters.AddWithValue ("$unknown", JsonSerializer.Serialize (matches.Unknown, StorageJson.Default.Int64Array));

				return """
					SELECT p.id,p.message,p.received,p.uid,c.matched FROM (
						SELECT value AS id,1 AS matched FROM json_each($hits)
						UNION ALL SELECT value,NULL FROM json_each($unknown)
					) c CROSS JOIN imap_members p WHERE p.id=c.id
					""";
			}

			static int ReadMailboxOrder (SqliteCommand cmd, string folder, string? candidates, string column, string direction,
				List<long> ids, CancellationToken cancellationToken)
			{
				bool placement = column is "uid" or "received";
				string member = placement ? "p.id" : "p.member";
				int unconfirmed = 0;

				cmd.CommandText = $"""
					{(candidates == null ? string.Empty : $"WITH candidates AS MATERIALIZED ({candidates})")}
					SELECT {member},{(candidates == null ? "1" : "c.matched")} FROM imap_folders f
					JOIN {(placement ? "imap_members" : "imap_order")} p ON p.folder=f.id AND p.validity=f.validity
					{(candidates == null ? string.Empty : $"JOIN candidates c ON c.id={member} AND c.matched IS NOT FALSE")}
					WHERE f.stable=$folder{(placement ? " AND p.retired=0" : string.Empty)}
					ORDER BY p.{column} {direction}{(column == "uid" ? string.Empty : ",p.uid")}
					""";
				cmd.Parameters.AddWithValue ("$folder", folder);
				using var reader = cmd.ExecuteReader ();

				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (reader.IsDBNull (1))
						unconfirmed++;
					else
						ids.Add (reader.GetInt64 (0));
				}

				return unconfirmed;
			}

			static (int[] Starts, int Unconfirmed) ReadGroupedOrder (SqliteCommand cmd, string candidates, bool single,
				string column, string direction, List<long> ids, CancellationToken cancellationToken)
			{
				var offsets = new List<int> ();
				int unconfirmed = 0;
				long previous = 0;
				string primary = column switch {
					"uid" when single => "r.first_uid",
					"uid" or "received" => "r.newest",
					_ => "m." + column
				};

				cmd.CommandText = $"""
					WITH candidates AS MATERIALIZED ({candidates}), results AS (
						SELECT message,max(received) FILTER (WHERE matched) AS newest,min(uid) FILTER (WHERE matched) AS first_uid
						FROM candidates WHERE matched IS NOT FALSE GROUP BY message
					)
					SELECT r.message,c.id FROM results r JOIN messages m ON m.id=r.message
					LEFT JOIN candidates c ON c.message=r.message AND c.matched
					ORDER BY {primary} {direction},{(single ? "r.first_uid," : string.Empty)}r.message,c.received DESC,c.uid,c.id
					""";
				using var reader = cmd.ExecuteReader ();

				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (reader.IsDBNull (1)) {
						unconfirmed++;
						continue;
					}

					long message = reader.GetInt64 (0);

					if (message != previous) {
						offsets.Add (ids.Count);
						previous = message;
					}

					ids.Add (reader.GetInt64 (1));
				}

				offsets.Add (ids.Count);

				return (offsets.ToArray (), unconfirmed);
			}

			/// <summary>
			/// Gets the identity of the replica that owns the captured memberships.
			/// </summary>
			public Guid Incarnation => store.incarnation;

			/// <summary>
			/// Gets the local inventory and edit revision at capture, not a server watermark.
			/// </summary>
			public long Revision { get; }

			/// <summary>
			/// Gets whether all selected mailboxes had complete inventories at capture.
			/// </summary>
			public bool IsComplete { get; }

			/// <summary>
			/// Gets the primary field used to order the result.
			/// </summary>
			public MailSortField Field { get; }

			/// <summary>
			/// Gets whether the primary comparison is reversed.
			/// </summary>
			public bool Descending { get; }

			/// <summary>
			/// Gets the original confirmed logical result count, including any later gaps.
			/// </summary>
			public int Count => starts == null ? members.Length : starts.Length - 1;

			/// <summary>
			/// Gets the number of logical messages with undecided evidence and no confirmed hit.
			/// </summary>
			public int Unconfirmed { get; }

			/// <summary>
			/// Gets the original scope-wide body coverage, or null for a metadata-only result.
			/// </summary>
			public ImapBodyCoverage? Coverage { get; }

			/// <summary>
			/// Narrows this result to confirmed slots in their original order without querying the mailbox again.
			/// </summary>
			/// <remarks>
			/// Positions in the new result start at zero. Each slot keeps all its matching occurrences,
			/// including the original Gmail representative. Inventory and body coverage, unconfirmed
			/// counts and revision checks still refer to the original search.
			/// </remarks>
			/// <param name="positions">Strictly increasing zero-based positions in this snapshot.</param>
			/// <param name="cancellationToken">Cancels the projection without changing this snapshot.</param>
			/// <returns>A snapshot over the selected memberships, possibly empty.</returns>
			/// <exception cref="ArgumentException">
			/// A position is out of range, repeated or out of order.
			/// </exception>
			public ImapResultSnapshot SelectPositions (IReadOnlyList<int> positions, CancellationToken cancellationToken = default)
			{
				ArgumentNullException.ThrowIfNull (positions);
				cancellationToken.ThrowIfCancellationRequested ();

				if (positions.Count > Count)
					throw new ArgumentException ("The selection exceeds the result count.", nameof (positions));

				var offsets = starts == null ? null : new int[positions.Count + 1];
				int previous = -1;

				for (int i = 0; i < positions.Count; i++) {
					cancellationToken.ThrowIfCancellationRequested ();

					int position = positions[i];

					if (position <= previous || position >= Count)
						throw new ArgumentException ("Select distinct result positions in ascending order.", nameof (positions));

					if (starts != null && offsets != null)
						offsets[i + 1] = offsets[i] + (starts[position + 1] - starts[position]);

					previous = position;
				}

				if (positions.Count == Count)
					return this;

				var ids = new long[offsets?[^1] ?? positions.Count];

				for (int i = 0; i < positions.Count; i++) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (starts != null && offsets != null)
						Array.Copy (members, starts[positions[i]], ids, offsets[i], offsets[i + 1] - offsets[i]);
					else
						ids[i] = members[positions[i]];
				}

				return new ImapResultSnapshot (this, ids, offsets);
			}

			/// <summary>
			/// Locates the original representative of a previous result slot in this snapshot without I/O.
			/// </summary>
			/// <remarks>
			/// Matches only an exact, non-reusable membership ID from the same replica. Another occurrence
			/// of the same Gmail message or a reused UID in a different generation is not a substitute.
			/// </remarks>
			/// <param name="previous">The snapshot preceding a list refresh.</param>
			/// <param name="position">The previous zero-based backing position, before conversation folding.</param>
			/// <returns>The new backing position, or -1 if the original occurrence is not in the result.</returns>
			public int FindPosition (ImapResultSnapshot previous, int position)
			{
				ArgumentNullException.ThrowIfNull (previous);

				if (Incarnation != previous.Incarnation || (uint) position >= (uint) previous.Count)
					return -1;

				long member = previous.members[previous.starts?[position] ?? position];
				int index = Array.IndexOf (members, member);

				if (index < 0 || starts == null)
					return index;

				int slot = Array.BinarySearch (starts, index);

				return slot >= 0 ? slot : ~slot - 1;
			}

			/// <summary>
			/// Reads only the qualified UIDs and sort values needed to merge one mailbox with other Inboxes.
			/// </summary>
			/// <remarks>
			/// The returned index is the original result slot. Repeated messages use the displayed
			/// occurrence. Dates are UTC ticks, and address sorts use the first mailbox's local part.
			/// </remarks>
			/// <exception cref="InvalidOperationException">
			/// The result spans mailboxes or the inventory changed before the merge.
			/// </exception>
			public IReadOnlyList<(UniqueId Uid, long Number, string? Text)> ReadMergeKeys (CancellationToken cancellationToken = default)
			{
				cancellationToken.ThrowIfCancellationRequested ();

				if (folders.Length != 1)
					throw new InvalidOperationException ("Merge keys require a single mailbox.");

				var ids = starts == null ? members : new long[Count];
				var keys = new List<(UniqueId, long, string?)> (Count);
				using var db = store.Open ();
				using var tx = db.BeginTransaction (deferred: true);
				var scope = store.ReadScope (tx, folders);
				string column = Field switch {
					MailSortField.Index => "p.uid",
					MailSortField.Date => "p.received",
					MailSortField.Size => "m.size",
					MailSortField.Importance => "m.importance",
					MailSortField.Subject => "m.sort_subject",
					MailSortField.From or MailSortField.To => "s.envelope",
					_ => throw new InvalidOperationException ("Unsupported mailbox sort field.")
				};

				if (scope.Revision != Revision || contentRevision.HasValue && scope.ContentRevision != contentRevision)
					throw new InvalidOperationException ("The mailbox changed before the merge.");

				if (starts != null) {
					for (int i = 0; i < Count; i++)
						ids[i] = members[starts[i]];
				}

				using var cmd = Command (tx, $"""
					SELECT p.validity,p.uid,{column} FROM json_each($ids) slot CROSS JOIN imap_members p
					{(column.StartsWith ("m.", StringComparison.Ordinal) ? "JOIN messages m ON m.id=p.message" : string.Empty)}
					{(column == "s.envelope" ? "JOIN message_summaries s ON s.message=p.message" : string.Empty)}
					WHERE p.id=slot.value AND p.retired=0 ORDER BY slot.key
					""");

				cmd.Parameters.AddWithValue ("$ids", JsonSerializer.Serialize (ids, StorageJson.Default.Int64Array));
				using var reader = cmd.ExecuteReader ();

				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					var uid = new UniqueId ((uint) reader.GetInt64 (0), (uint) reader.GetInt64 (1));

					if (Field is MailSortField.From or MailSortField.To) {
						var envelope = ParseEnvelope (reader.GetString (2));
						var addresses = Field == MailSortField.From ? envelope.From : envelope.To;

						keys.Add ((uid, 0, addresses.Mailboxes.FirstOrDefault ()?.LocalPart ?? string.Empty));
					} else if (Field == MailSortField.Subject) {
						keys.Add ((uid, 0, reader.GetString (2)));
					} else {
						keys.Add ((uid, reader.GetInt64 (2), null));
					}
				}

				if (keys.Count != Count)
					throw new InvalidOperationException ("The mailbox changed before the merge.");

				return keys;
			}

			(long[] Ids, int[] Positions) Range (int start, int count, CancellationToken cancellationToken)
			{
				ArgumentOutOfRangeException.ThrowIfNegative (start);
				ArgumentOutOfRangeException.ThrowIfNegativeOrZero (count);

				cancellationToken.ThrowIfCancellationRequested ();

				start = Math.Min (start, Count);
				int end = start + Math.Min (count, Count - start);
				int first = starts?[start] ?? start;
				int last = starts?[end] ?? end;
				var positions = new int[last - first];

				for (int i = start; i < end; i++) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (starts == null)
						positions[i - start] = i;
					else
						Array.Fill (positions, i, starts[i] - first, starts[i + 1] - starts[i]);
				}

				return (members[first..last], positions);
			}

			/// <summary>
			/// Resolves the surviving occurrences in a range of captured slots, with current flags and labels.
			/// </summary>
			/// <remarks>
			/// New arrivals and replacement UIDs never fill holes. Use each message's Position, not its
			/// index within the returned list. A changed inventory, edit revision or relevant body
			/// coverage marks the page stale for actions without changing the original ordering.
			/// </remarks>
			/// <param name="start">Zero-based first position.</param>
			/// <param name="count">Maximum number of positions to resolve, clipped to the snapshot.</param>
			/// <param name="cancellationToken">Cancels this read without invalidating other pages.</param>
			/// <returns>A page at the current read revision, possibly empty or sparse.</returns>
			public ImapReplicaPage Read (int start, int count, CancellationToken cancellationToken = default)
			{
				var (ids, positions) = Range (start, count, cancellationToken);
				using var db = store.Open ();
				using var tx = db.BeginTransaction (deferred: true);
				var scope = store.ReadScope (tx, folders);
				var messages = ids.Length == 0 ? [] : ReadSearchHits (tx, ids, positions);

				cancellationToken.ThrowIfCancellationRequested ();

				return new ImapReplicaPage (Incarnation, scope.Revision, scope.Complete, messages) {
					ContentRevision = contentRevision,
					IsCurrent = Revision == scope.Revision && (!contentRevision.HasValue || contentRevision == scope.ContentRevision)
				};
			}

			/// <summary>
			/// Reads only the threading and collapsed-row fields at the original result positions.
			/// </summary>
			/// <remarks>
			/// Each page uses a short read transaction. Missing slots stay empty. A grouped result
			/// uses the same newest surviving captured occurrence as <see cref="ReadRows"/>.
			/// </remarks>
			/// <param name="start">Zero-based first slot, not a sequence number.</param>
			/// <param name="count">Maximum number of slots to read.</param>
			/// <param name="cancellationToken">Cancels this page without releasing the result.</param>
			public IReadOnlyList<ImapThreadRow> ReadThreads (int start, int count, CancellationToken cancellationToken = default)
			{
				return ReadProjection (start, count, false, static (thread, _) => thread, cancellationToken);
			}

			/// <summary>
			/// Reads display rows by absolute result position without fetching bodies or parsing BODYSTRUCTURE.
			/// </summary>
			/// <remarks>
			/// A row represents the newest surviving matching occurrence, breaking ties by UID and
			/// membership ID. Use <see cref="Read"/> for all action targets and revision checks.
			/// </remarks>
			/// <param name="start">Zero-based first slot.</param>
			/// <param name="count">Maximum number of slots, including any gaps.</param>
			/// <param name="cancellationToken">Cancels projection without publishing a partial page.</param>
			public IReadOnlyList<ImapListRow> ReadRows (int start, int count, CancellationToken cancellationToken = default)
			{
				return ReadProjection (start, count, true, ListRow, cancellationToken);
			}

			/// <summary>
			/// Reads only representative rows whose byte-exact original is locally complete.
			/// </summary>
			/// <remarks>
			/// Missing originals leave gaps. No payload is opened or promoted. A derived text cache
			/// must key entries by replica incarnation, logical message and original generation,
			/// and recheck the occurrence and original before presenting evidence.
			/// </remarks>
			/// <param name="start">Zero-based first slot in the unabridged result.</param>
			/// <param name="count">Maximum slots to examine, including gaps.</param>
			/// <param name="cancellationToken">Cancels the page without returning partial results.</param>
			/// <returns>Display rows at their original positions and generation counters that change on eviction.</returns>
			public IReadOnlyList<(ImapListRow Row, long Generation)> ReadCachedOriginals (int start, int count, CancellationToken cancellationToken = default)
			{
				return ReadProjection (start, count, true, static (thread, reader) => (ListRow (thread, reader), reader.GetInt64 (22)),
					cancellationToken, originalsOnly: true);
			}

			static ImapListRow ListRow (ImapThreadRow thread, SqliteDataReader reader)
			{
				var envelope = ParseEnvelope (reader.GetString (15));
				var headers = ParseHeaders ((byte[]) reader[19]);
				var names = reader.IsDBNull (20) ? [] : JsonSerializer.Deserialize (reader.GetString (20), StorageJson.Default.StringArray)!;

				return new ImapListRow (thread, thread.FolderKey, reader.GetGuid (14), envelope, reader.GetInt64 (16),
					reader.GetInt32 (17), reader.IsDBNull (18) ? null : reader.GetString (18), headers[HeaderId.ListId] ?? string.Empty, names) {
					Protection = reader.GetString (21)
				};
			}

			List<T> ReadProjection<T> (int start, int count, bool display, Func<ImapThreadRow, SqliteDataReader, T> project,
				CancellationToken cancellationToken, bool originalsOnly = false)
			{
				var (ids, positions) = Range (start, count, cancellationToken);
				using var db = store.Open ();
				using var tx = db.BeginTransaction (deferred: true);
				var rows = new List<T> ();
				int previous = -1;

				store.ReadScope (tx, folders);

				using var cmd = Command (tx, $"""
					SELECT slot.key,{ThreadFields},p.validity,p.uid,f.stable
						{(display ? ",m.stable,s.envelope,m.size,m.importance,s.preview,s.headers,m.filenames,m.protection" : string.Empty)}
						{(originalsOnly ? ",o.generation" : string.Empty)}
					FROM json_each($ids) slot CROSS JOIN imap_members p
					JOIN imap_folders f ON f.id=p.folder AND f.validity=p.validity
					JOIN messages m ON m.id=p.message LEFT JOIN gmail g ON g.message=m.id
					{(display ? "JOIN message_summaries s ON s.message=m.id" : string.Empty)}
					{(originalsOnly ? "JOIN mime_sections o ON o.message=m.id AND o.section='' AND o.complete" : string.Empty)}
					WHERE p.id=slot.value AND p.retired=0 ORDER BY slot.key
					""");

				cmd.Parameters.AddWithValue ("$ids", JsonSerializer.Serialize (ids, StorageJson.Default.Int64Array));
				using var reader = cmd.ExecuteReader ();

				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					int position = positions[reader.GetInt32 (0)];

					// Grouped slots were captured newest first, including any now-retired members.
					if (position == previous)
						continue;

					var uid = new UniqueId ((uint) reader.GetInt64 (11), (uint) reader.GetInt64 (12));

					rows.Add (project (ReadThreadRow (reader, position, uid, folders.Length == 1 ? folders[0] : reader.GetGuid (13)), reader));
					previous = position;
				}

				cancellationToken.ThrowIfCancellationRequested ();
				return rows;
			}
		}
	}
}
