// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Supplies grouping and collapsed-row metadata for one mailbox occurrence without loading its full summary.
	/// </summary>
	/// <param name="Position">Zero-based position in the original result, including gaps.</param>
	/// <param name="MembershipKey">Stable action target, not a MIME identifier.</param>
	/// <param name="UniqueId">UID in the captured mailbox generation.</param>
	/// <param name="Flags">Effective flags including shared Gmail state and outstanding edits.</param>
	/// <param name="HasAttachments">Whether the MIME structure declares any visible attachments.</param>
	/// <param name="MessageId">MIME Message-Id, if present.</param>
	/// <param name="Subject">Envelope subject, if present.</param>
	/// <param name="References">Ordered References, null if not checked and empty if checked without a usable chain.</param>
	/// <param name="InReplyTo">Envelope parent identifier, if present.</param>
	/// <param name="Received">Occurrence's INTERNALDATE in UTC.</param>
	/// <param name="ThreadId">Opaque OBJECTID thread identifier, when supplied.</param>
	/// <param name="GmailThreadId">Unsigned X-GM-THRID, when supplied.</param>
	public sealed record ImapThreadRow (int Position, Guid MembershipKey, UniqueId UniqueId, MessageFlags Flags,
		bool HasAttachments, string? MessageId, string? Subject, IReadOnlyList<string>? References, string? InReplyTo,
		DateTimeOffset Received, string? ThreadId, ulong? GmailThreadId)
	{
		/// <summary>
		/// Gets the owning mailbox, so subject-based grouping stays within one folder.
		/// </summary>
		public Guid FolderKey { get; init; }

		/// <summary>
		/// Gets the chain for grouping, falling back to In-Reply-To without changing References coverage.
		/// </summary>
		public IReadOnlyList<string> ParentChain => References is { Count: > 0 } ? References : InReplyTo != null ? [InReplyTo] : [];
	}

	public sealed partial class OfflineMailStore
	{
		static string ThreadFields => $"p.stable,{EffectiveFlags},m.attached,m.mime_id,m.subject,m.refs,m.parent,p.received,m.thread_id,g.thread";

		static ImapThreadRow ReadThreadRow (SqliteDataReader reader, int position, UniqueId uid, Guid folderKey)
		{
			var refs = reader.IsDBNull (6) ? null : JsonSerializer.Deserialize (reader.GetString (6), StorageJson.Default.StringArray);

			return new ImapThreadRow (position, reader.GetGuid (1), uid, (MessageFlags) reader.GetInt32 (2),
				reader.GetBoolean (3), reader.IsDBNull (4) ? null : reader.GetString (4), reader.IsDBNull (5) ? null : reader.GetString (5),
				refs, reader.IsDBNull (7) ? null : reader.GetString (7), new DateTimeOffset (reader.GetInt64 (8), TimeSpan.Zero),
				reader.IsDBNull (9) ? null : reader.GetString (9), ReadUnsigned (reader, 10)) { FolderKey = folderKey };
		}

		/// <summary>
		/// Keeps the exact confirmed and undecided membership IDs until ordering and Gmail grouping.
		/// </summary>
		internal sealed record ConversationMatches (long Revision, ImapBodyCoverage? Coverage, long[] Hits, long[] Unknown);

		/// <summary>
		/// Evaluates a conversation filter over the visible occurrences of one account.
		/// </summary>
		/// <remarks>
		/// Resolve each condition per folder, not the outer expression. Every visible occurrence
		/// can supply evidence independently of the view filter. An incomplete inventory returns
		/// an incomplete empty snapshot because a missing reply could change any conversation.
		/// The threading callback runs without a database lease. Ordering rechecks the inventory
		/// and relevant body revision before grouping confirmed Gmail placements.
		/// </remarks>
		/// <param name="filter">The submitted expression including the result view filter.</param>
		/// <param name="folders">Resolved conditions in filter order and deletion visibility per mailbox key.</param>
		/// <param name="buildIndex">Groups the detached thread rows by their zero-based occurrence positions.</param>
		/// <param name="field">Primary sort key of the confirmed matches.</param>
		/// <param name="descending">Whether to reverse the primary order.</param>
		/// <param name="cancellationToken">Cancels the scan, expansion or ordering without publishing a partial result.</param>
		/// <returns>A pageable result retaining the exact matching occurrences and evidence revision.</returns>
		/// <exception cref="InvalidOperationException">
		/// The inventory or relevant content changed during conversation expansion.
		/// </exception>
		public ImapResultSnapshot CaptureImapConversation (MailSearchPlan.ConversationFilter filter,
			IReadOnlyDictionary<Guid, (MailSearchPlan[] Conditions, bool HideDeleted)> folders,
			Func<IReadOnlyList<ImapThreadRow>, CancellationToken, MailThreadIndex<int>> buildIndex,
			MailSortField field, bool descending, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (filter);
			ArgumentNullException.ThrowIfNull (folders);
			ArgumentNullException.ThrowIfNull (buildIndex);

			cancellationToken.ThrowIfCancellationRequested ();

			var reference = filter.Conditions.FirstOrDefault ()?.ReferenceTime ?? default;

			if (folders.Count == 0 || folders.Values.Any (folder => folder.Conditions == null ||
				folder.Conditions.Length != filter.Conditions.Count || folder.Conditions.Any (plan => plan == null || plan.ReferenceTime != reference)))
				throw new ArgumentException ("Resolve every mailbox condition from the same conversation query.", nameof (folders));

			var keys = folders.Keys.ToArray ();
			var ids = new List<long> ();
			var rows = new List<ImapThreadRow> ();
			var hits = filter.Conditions.Select (_ => new HashSet<int> ()).ToArray ();
			var unknown = filter.Conditions.Select (_ => new HashSet<int> ()).ToArray ();
			ImapBodyCoverage? coverage = null;
			ImapScope scope;

			using (var db = Open ())
			using (var tx = db.BeginTransaction (deferred: true))
			using (var cmd = Command (tx, string.Empty))
			using (cancellationToken.Register (() => SQLitePCL.raw.sqlite3_interrupt (db.Handle))) {
				try {
					scope = ReadScope (tx, keys);

					if (scope.Complete) {
						var search = new ImapSearch (cmd, reference, incarnation, scope);

						search.PrepareConversation (scope.Keys, folders);

						if (search.Tests.Count != 0)
							coverage = ReadBodyCoverage (tx, scope, search.Tests, search.Exhaustive, cancellationToken);

						using var reader = cmd.ExecuteReader ();

						while (reader.Read ()) {
							cancellationToken.ThrowIfCancellationRequested ();

							var folder = reader.GetGuid (13);
							if (folders[folder].HideDeleted && ((MessageFlags) reader.GetInt32 (2) & MessageFlags.Deleted) != 0)
								continue;

							var uid = new UniqueId ((uint) reader.GetInt64 (11), (uint) reader.GetInt64 (12));
							int position = ids.Count;

							ids.Add (reader.GetInt64 (0));
							rows.Add (ReadThreadRow (reader, position, uid, folder));

							for (int i = 0; i < hits.Length; i++) {
								if (reader.IsDBNull (14 + i))
									unknown[i].Add (position);
								else if (reader.GetBoolean (14 + i))
									hits[i].Add (position);
							}
						}
					}
				} catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) {
					throw new OperationCanceledException (null, ex, cancellationToken);
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();

			ConversationMatches matches;

			if (rows.Count != 0) {
				var index = buildIndex (rows, cancellationToken);
				var pending = new List<long> ();
				var selected = filter.SelectConfirmed (index, Enumerable.Range (0, rows.Count), hits, unknown,
					position => pending.Add (ids[position]), cancellationToken);

				matches = new ConversationMatches (scope.Revision, coverage, selected.Matches.Select (position => ids[position]).ToArray (), pending.ToArray ());
			} else {
				matches = new ConversationMatches (scope.Revision, coverage, [], []);
			}

			return new ImapResultSnapshot (this, keys, field, descending, null, cancellationToken, conversation: matches);
		}

		/// <summary>
		/// Opens a short-lived, consistent read of one folder's conversation inputs.
		/// </summary>
		/// <remarks>
		/// The caller owns the snapshot. Dispose it after projecting the rows, before grouping or
		/// waiting for network work, so the WAL can be checkpointed. A supplied order is copied.
		/// </remarks>
		/// <param name="folderKey">Stable mailbox key.</param>
		/// <param name="order">Captured result UIDs from this generation, or null for all current UIDs in ascending order.</param>
		/// <param name="cancellationToken">Cancels capture of the result order.</param>
		/// <returns>A snapshot with a fixed order, revision and mailbox generation.</returns>
		public ImapThreadSnapshot OpenImapThreadSnapshot (Guid folderKey, IReadOnlyList<UniqueId>? order = null,
			CancellationToken cancellationToken = default)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (folderKey, Guid.Empty);

			cancellationToken.ThrowIfCancellationRequested ();

			return new ImapThreadSnapshot (this, folderKey, order, cancellationToken);
		}

		/// <summary>
		/// Holds the mailbox order and one SQLite read transaction across thread pages.
		/// </summary>
		public sealed class ImapThreadSnapshot : IDisposable
		{
			readonly SqliteConnection db;
			readonly SqliteTransaction transaction;
			readonly long mailbox;
			readonly long[] uids;

			/// <summary>
			/// Pins a read revision and captures the supplied UID order or the folder's active UID inventory.
			/// </summary>
			internal ImapThreadSnapshot (OfflineMailStore store, Guid folderKey, IReadOnlyList<UniqueId>? order, CancellationToken cancellationToken)
			{
				FolderKey = folderKey;
				Incarnation = store.incarnation;
				db = store.Open ();

				try {
					transaction = db.BeginTransaction (deferred: true);

					using var cmd = Command (transaction, """
						SELECT f.id,f.validity,f.complete,r.revision FROM imap_folders f CROSS JOIN replica r
						WHERE f.stable=$folder AND r.incarnation=$incarnation
						""");

					cmd.Parameters.AddWithValue ("$folder", folderKey);
					cmd.Parameters.AddWithValue ("$incarnation", Incarnation);

					using (var reader = cmd.ExecuteReader ()) {
						if (!reader.Read ())
							throw new InvalidOperationException ("The mailbox does not belong to this replica.");

						mailbox = reader.GetInt64 (0);
						UidValidity = (uint) reader.GetInt64 (1);
						IsComplete = reader.GetBoolean (2);
						Revision = reader.GetInt64 (3);
					}

					if (order == null) {
						var ids = new List<long> ();

						cmd.CommandText = "SELECT uid FROM imap_members WHERE folder=$folder AND validity=$validity AND retired=0 ORDER BY uid";
						cmd.Parameters.Clear ();
						cmd.Parameters.AddWithValue ("$folder", mailbox);
						cmd.Parameters.AddWithValue ("$validity", UidValidity);
						using var reader = cmd.ExecuteReader ();

						while (reader.Read ()) {
							cancellationToken.ThrowIfCancellationRequested ();
							ids.Add (reader.GetInt64 (0));
						}

						uids = ids.ToArray ();
					} else {
						uids = new long[order.Count];

						for (int i = 0; i < uids.Length; i++) {
							cancellationToken.ThrowIfCancellationRequested ();

							var uid = order[i];

							if (!uid.IsValid || uid.Validity != UidValidity)
								throw new ArgumentException ("Each UID must belong to the captured mailbox generation.", nameof (order));

							uids[i] = uid.Id;
						}
					}
				} catch {
					db.Dispose ();
					throw;
				}
			}

			/// <summary>
			/// Gets the mailbox to which every returned UID belongs.
			/// </summary>
			public Guid FolderKey { get; }

			/// <summary>
			/// Gets the captured UIDVALIDITY, not a synchronization checkpoint.
			/// </summary>
			public uint UidValidity { get; }

			/// <summary>
			/// Gets the database identity, which changes when an account's replica is replaced.
			/// </summary>
			public Guid Incarnation { get; }

			/// <summary>
			/// Gets the local revision. Only combine folders from the same replica and revision.
			/// </summary>
			public long Revision { get; }

			/// <summary>
			/// Gets whether the mailbox inventory finished, independently of gaps in a supplied result.
			/// </summary>
			public bool IsComplete { get; }

			/// <summary>
			/// Gets the original result length, including missing occurrences.
			/// </summary>
			public int Count => uids.Length;

			/// <summary>
			/// Resolves only the requested positions, skipping missing UIDs without renumbering subsequent rows.
			/// </summary>
			/// <param name="start">Zero-based position in this snapshot.</param>
			/// <param name="count">Number of positions to resolve within the snapshot.</param>
			/// <param name="cancellationToken">Cancels projection without closing the snapshot.</param>
			/// <returns>Detached conversation inputs in the captured order.</returns>
			public IReadOnlyList<ImapThreadRow> Read (int start, int count, CancellationToken cancellationToken = default)
			{
				cancellationToken.ThrowIfCancellationRequested ();

				var page = uids.AsSpan (start, count);
				var rows = new List<ImapThreadRow> (count);
				using var cmd = Command (transaction, $"""
					SELECT page.key,{ThreadFields}
					FROM json_each($uids) page CROSS JOIN imap_members p
					JOIN messages m ON m.id=p.message LEFT JOIN gmail g ON g.message=m.id
					WHERE p.folder=$mailbox AND p.validity=$validity AND p.uid=page.value AND p.retired=0 ORDER BY page.key
					""");

				cmd.Parameters.AddWithValue ("$mailbox", mailbox);
				cmd.Parameters.AddWithValue ("$validity", UidValidity);
				cmd.Parameters.AddWithValue ("$uids", JsonSerializer.Serialize (page.ToArray (), StorageJson.Default.Int64Array));
				using var reader = cmd.ExecuteReader ();

				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					int index = reader.GetInt32 (0);
					var uid = new UniqueId (UidValidity, (uint) page[index]);

					rows.Add (ReadThreadRow (reader, start + index, uid, FolderKey));
				}

				return rows;
			}

			/// <summary>
			/// Releases the pinned read revision and closes its private connection.
			/// </summary>
			public void Dispose ()
			{
				transaction.Dispose ();
				db.Dispose ();
			}
		}
	}
}
