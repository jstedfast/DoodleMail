// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Accounts for committed IMAP payload bytes once per section, not once per mailbox.
	/// </summary>
	/// <remarks>
	/// Pinned, policy-only and reclaimable bytes partition the total. Automatic and partial
	/// bytes are independent subsets. SQLite pages, metadata and the WAL are not payload bytes.
	/// </remarks>
	/// <param name="StoredBytes">Total committed bytes including resumable prefixes.</param>
	/// <param name="AutomaticBytes">Bytes fetched in the background and not subsequently retained by the reader.</param>
	/// <param name="PartialBytes">Bytes in incomplete sections.</param>
	/// <param name="PinnedBytes">Bytes protected by pins, journal work, drafts or lack of a recoverable placement.</param>
	/// <param name="PolicyBytes">Otherwise evictable bytes requested by at least one current placement.</param>
	public sealed record ImapCacheUsage (long StoredBytes, long AutomaticBytes, long PartialBytes, long PinnedBytes, long PolicyBytes)
	{
		/// <summary>
		/// Gets the total bytes retained by explicit requests or reader access, including pins.
		/// </summary>
		public long ReaderBytes => StoredBytes - AutomaticBytes;

		/// <summary>
		/// Gets the payload bytes eligible for explicit trimming at this instant.
		/// </summary>
		public long ReclaimableBytes => StoredBytes - PinnedBytes - PolicyBytes;
	}

	/// <summary>
	/// Reports the outcome of an explicit account-local trim, without implying file shrinkage.
	/// </summary>
	/// <param name="RemovedSections">Complete sections and partial prefixes discarded.</param>
	/// <param name="RemovedBytes">Payload bytes released for SQLite reuse.</param>
	/// <param name="RemainingBytes">Stored payload bytes after the transaction.</param>
	/// <param name="UnmetBytes">Amount still over budget because of pins or active download policies.</param>
	public sealed record ImapTrimResult (int RemovedSections, long RemovedBytes, long RemainingBytes, long UnmetBytes);

	public sealed partial class OfflineMailStore
	{
		// A retired UID, incomplete inventory or Deleted occurrence is not a safe recovery source.
		// A single current placement can retain a shared section even when its siblings opt out.
		static readonly string Retention = $"""
			WITH content AS (
				SELECT s.id,s.available,s.complete,s.retained,s.last_used,
					CASE WHEN s.message IN (SELECT message FROM imap_pinned_messages)
						OR NOT EXISTS (SELECT 1 FROM imap_members p JOIN imap_folders f ON f.id=p.folder
							WHERE p.message=s.message AND NOT p.retired AND f.validity=p.validity AND f.complete
								AND (p.flags & {(int) MessageFlags.Deleted})=0)
						OR EXISTS (SELECT 1 FROM imap_members p JOIN imap_folders f ON f.id=p.folder
							WHERE p.message=s.message AND NOT p.retired AND f.validity=p.validity
								AND (f.drafts OR (p.flags & {(int) MessageFlags.Draft})<>0))
						OR EXISTS (SELECT 1 FROM gmail_labels WHERE message=s.message AND name='\Draft')
					THEN 2 WHEN EXISTS (SELECT 1 FROM imap_members p JOIN imap_download_folders f ON f.id=p.folder
						WHERE p.message=s.message AND NOT p.retired AND f.validity=p.validity AND {WantsSection})
					THEN 1 ELSE 0 END AS protection
				FROM mime_sections s WHERE s.available IS NOT NULL)
			""";

		bool RetainSection (SqliteConnection db, long id, long generation)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				UPDATE mime_sections SET retained=1,last_used=$time WHERE id=$id AND generation=$generation AND complete
					AND EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation)
				""";
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$generation", generation);
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);

			lock (contentWriter) {
				cmd.Parameters.AddWithValue ("$time", DateTimeOffset.UtcNow.UtcTicks);
				return cmd.ExecuteNonQuery () == 1;
			}
		}

		/// <summary>
		/// Reads the user's retention pin through a currently live IMAP occurrence.
		/// </summary>
		/// <remarks>
		/// Only an explicit pin counts. Drafts, pending changes and download policies can
		/// independently protect the content even when this returns false.
		/// </remarks>
		/// <param name="messageKey">The logical message shared by its Gmail placements.</param>
		/// <param name="folderKey">The stable mailbox key.</param>
		/// <param name="membershipKey">The selected occurrence key.</param>
		/// <param name="uid">The UID including its mailbox's UIDVALIDITY.</param>
		/// <returns>Whether the user has pinned the logical message, even before any content is cached.</returns>
		/// <exception cref="InvalidOperationException">
		/// The selected occurrence no longer identifies the logical message in this replica.
		/// </exception>
		public bool IsImapContentPinned (Guid messageKey, Guid folderKey, Guid membershipKey, UniqueId uid)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (messageKey, Guid.Empty);

			var membership = ContentMembership (folderKey, membershipKey, uid);
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"""
				SELECT EXISTS (SELECT 1 FROM imap_content_pins WHERE message=m.id)
				FROM messages m WHERE {BindContentTarget (cmd, messageKey, membership)}
				""";

			if (cmd.ExecuteScalar () is not long pinned)
				throw new InvalidOperationException ("The selected IMAP occurrence no longer identifies this message.");

			return pinned != 0;
		}

		/// <summary>
		/// Sets or clears a logical message's local retention pin through the selected IMAP occurrence.
		/// </summary>
		/// <remarks>
		/// Checks the occurrence under the same writer lock as the pin change. The pin protects
		/// existing and future downloads across Gmail labels without downloading or removing bytes.
		/// </remarks>
		/// <param name="messageKey">The logical message key, not a MIME Message-Id.</param>
		/// <param name="folderKey">The stable mailbox key.</param>
		/// <param name="membershipKey">The selected occurrence key.</param>
		/// <param name="uid">The UID including its mailbox's UIDVALIDITY.</param>
		/// <param name="pinned">Whether to preserve downloaded content across trims.</param>
		/// <exception cref="InvalidOperationException">
		/// The selected occurrence no longer identifies the logical message in this replica.
		/// </exception>
		public void SetImapContentPinned (Guid messageKey, Guid folderKey, Guid membershipKey, UniqueId uid, bool pinned)
		{
			SetContentPinned (messageKey, ContentMembership (folderKey, membershipKey, uid), pinned);
		}

		/// <summary>
		/// Sets or clears the user's durable retention pin for a logical IMAP message.
		/// </summary>
		/// <remarks>
		/// Protects all existing and future sections across placements. This does not download content.
		/// Clearing the pin never clears a journal, draft or policy requirement.
		/// </remarks>
		/// <param name="messageKey">Stable logical key, not an occurrence or a MIME identifier.</param>
		/// <param name="pinned">Whether to preserve this message across trims.</param>
		public void SetImapContentPinned (Guid messageKey, bool pinned)
		{
			SetContentPinned (messageKey, null, pinned);
		}

		void SetContentPinned (Guid messageKey, (Guid Folder, Guid Key, UniqueId Uid)? membership, bool pinned)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (messageKey, Guid.Empty);

			using var db = Open ();
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = $"SELECT m.id FROM messages m WHERE {BindContentTarget (cmd, messageKey, membership)}";

			if (cmd.ExecuteScalar () is not long message)
				throw new InvalidOperationException (membership.HasValue ? "The selected IMAP occurrence no longer identifies this message." :
					"The logical message does not belong to this replica.");

			cmd.CommandText = pinned ? "INSERT INTO imap_content_pins VALUES($message) ON CONFLICT DO NOTHING" :
				"DELETE FROM imap_content_pins WHERE message=$message";
			cmd.Parameters.Clear ();
			cmd.Parameters.AddWithValue ("$message", message);
			cmd.ExecuteNonQuery ();
			tx.Commit ();
		}

		/// <summary>
		/// Reads the account's MIME payload usage and retention requirements from one SQLite snapshot.
		/// </summary>
		/// <param name="asOf">Instant at which to evaluate rolling arrival windows.</param>
		/// <returns>Committed usage including partial ranges, independent of search filters.</returns>
		public ImapCacheUsage ReadImapCacheUsage (DateTimeOffset asOf)
		{
			using var db = Open ();
			using var tx = db.BeginTransaction (deferred: true);
			using var cmd = Command (tx, $"""
				{Retention}
				SELECT coalesce(sum(available),0),coalesce(sum(available) FILTER (WHERE NOT retained),0),
					coalesce(sum(available) FILTER (WHERE NOT complete),0),
					coalesce(sum(available) FILTER (WHERE protection=2),0),coalesce(sum(available) FILTER (WHERE protection=1),0)
				FROM content HAVING EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation)
				""");

			cmd.Parameters.AddWithValue ("$incarnation", incarnation);
			BindWindow (cmd, asOf);
			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The mail replica was replaced.");

			return new ImapCacheUsage (reader.GetInt64 (0), reader.GetInt64 (1), reader.GetInt64 (2), reader.GetInt64 (3), reader.GetInt64 (4));
		}

		/// <summary>
		/// Removes eligible IMAP payloads down to a byte budget, automatic content first, then least recently used.
		/// </summary>
		/// <remarks>
		/// This is local only. No mailbox, UID, summary, pending edit or archive original is deleted.
		/// Pins and placement needs are checked under the SQLite writer lock. Chunks and coverage
		/// are removed in the same transaction; existing WAL readers keep their snapshot. Freed pages
		/// can be reused but the database file need not shrink. A zero budget releases all eligible bytes.
		/// </remarks>
		/// <param name="byteBudget">Nonnegative target for this account's total MIME payload bytes.</param>
		/// <param name="asOf">Instant at which to evaluate rolling arrival windows.</param>
		/// <param name="cancellationToken">Rolls back the entire trim if observed before commit.</param>
		/// <returns>Released and remaining bytes, including any unmet budget.</returns>
		public ImapTrimResult TrimImapContent (long byteBudget, DateTimeOffset asOf, CancellationToken cancellationToken = default)
		{
			ArgumentOutOfRangeException.ThrowIfNegative (byteBudget);

			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			using var tx = db.BeginTransaction ();
			using var cmd = Command (tx, """
				SELECT coalesce(sum(available),0) FROM mime_sections WHERE available IS NOT NULL
				HAVING EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation)
				""");
			var sections = new List<long> ();
			long removed = 0;

			cmd.Parameters.AddWithValue ("$incarnation", incarnation);

			if (cmd.ExecuteScalar () is not long stored)
				throw new InvalidOperationException ("The mail replica was replaced.");

			if (stored <= byteBudget)
				return new ImapTrimResult (0, 0, stored, 0);

			cmd.CommandText = $"""
				{Retention}
				SELECT id,available FROM content WHERE protection=0 AND available>0 ORDER BY retained,last_used,id
				""";
			cmd.Parameters.Clear ();
			BindWindow (cmd, asOf);

			using (var reader = cmd.ExecuteReader ()) {
				while (stored - removed > byteBudget && reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();
					sections.Add (reader.GetInt64 (0));
					removed += reader.GetInt64 (1);
				}
			}

			// Changing the generation also rejects an in-flight range if a fresh download
			// happens to reach exactly the old offset after the trim.
			cmd.CommandText = """
				DELETE FROM mime_chunks WHERE section IN (SELECT value FROM json_each($ids));
				UPDATE mime_sections SET available=NULL,retained=0,last_used=NULL,generation=generation+1
				WHERE id IN (SELECT value FROM json_each($ids));
				""";
			cmd.Parameters.Clear ();
			var ids = cmd.Parameters.Add ("$ids", SqliteType.Text);

			foreach (var batch in sections.Chunk (BatchSize)) {
				cancellationToken.ThrowIfCancellationRequested ();
				ids.Value = JsonSerializer.Serialize (batch, StorageJson.Default.Int64Array);
				cmd.ExecuteNonQuery ();
			}

			cancellationToken.ThrowIfCancellationRequested ();
			tx.Commit ();

			long remaining = stored - removed;

			return new ImapTrimResult (sections.Count, removed, remaining, Math.Max (0, remaining - byteBudget));
		}
	}
}
