// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Describes a listed mailbox independently of the completeness of its message inventory.
	/// </summary>
	/// <param name="Key">Stable local mailbox identity, not a UID or server path.</param>
	/// <param name="FullName">Exact server name.</param>
	/// <param name="DirectorySeparator">Hierarchy delimiter, or NUL for a flat namespace.</param>
	/// <param name="Attributes">Mailbox roles and selectability from LIST.</param>
	/// <param name="HasInventory">Whether an inventory has ever started, including interrupted work.</param>
	/// <param name="Count">Unfiltered occurrence count, or null without a complete inventory.</param>
	/// <param name="Unread">Unseen occurrences including pending edits, or a more recent STATUS count when no read edits are pending.</param>
	public sealed record ImapFolderInfo (Guid Key, string FullName, char DirectorySeparator, FolderAttributes Attributes,
		bool HasInventory, int? Count, int? Unread)
	{
		/// <summary>
		/// Gets whether the saved tree includes a complete account LIST, not just selected mailboxes.
		/// </summary>
		public bool HasListing { get; init; }

		/// <summary>
		/// Gets whether the effective account or mailbox policy requests background content.
		/// This can be true before the first inventory and says nothing about cached coverage.
		/// </summary>
		public bool DownloadsEnabled { get; init; }

		/// <summary>
		/// Gets whether the last inventory observed UIDPLUS, or null before its first observation.
		/// Replay must check the active connection again before selected expunge.
		/// </summary>
		public bool? SupportsUidPlus { get; init; }

		/// <summary>
		/// Gets the mailbox generation and identity captured with this tree entry, or null
		/// until a complete inventory establishes a safe cross-account filing endpoint.
		/// </summary>
		public ImapTransferFolder? Transfer { get; init; }
	}

	public sealed partial class OfflineMailStore
	{
		/// <summary>
		/// Reads the saved hierarchy and mailbox-wide counts in one snapshot, without contacting the server.
		/// </summary>
		/// <remarks>
		/// Count live UIDs, not grouped search hits. A shared Gmail Seen change affects every live
		/// placement. Only consult the journal for affected messages, not once per cached UID.
		/// </remarks>
		/// <param name="cancellationToken">Interrupts the count query when the folder queue must yield.</param>
		/// <returns>Visible mailboxes and nonselectable parents in ordinal path order.</returns>
		public IReadOnlyList<ImapFolderInfo> ReadImapHierarchy (CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			using var tx = db.BeginTransaction (deferred: true);
			using var interrupt = cancellationToken.Register (() => SQLitePCL.raw.sqlite3_interrupt (db.Handle));

			try {
				return ReadImapHierarchy (tx, cancellationToken);
			} catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) {
				throw new OperationCanceledException (null, ex, cancellationToken);
			}
		}

		IReadOnlyList<ImapFolderInfo> ReadImapHierarchy (SqliteTransaction tx, CancellationToken cancellationToken)
		{
			using var cmd = Command (tx, $"""
				SELECT f.stable,f.name,h.separator,coalesce(h.attributes,s.attributes,0),f.validity,f.complete,
					f.synchronized_count,CASE WHEN f.complete AND (h.observed_revision IS NOT r.revision OR EXISTS
						(SELECT 1 FROM imap_edits WHERE flag={(int) MessageFlags.Seen} AND state<>{(int) ImapEditState.Conflict})) THEN (
						SELECT count(*) FROM imap_members p LEFT JOIN gmail g ON g.message=p.message
						WHERE p.folder=f.id AND p.validity=f.validity AND p.retired=0
							AND ((p.flags | coalesce(g.flags,0)) & {(int) MessageFlags.Seen})=0
					) ELSE h.unread END,EXISTS (SELECT 1 FROM imap_listing WHERE incarnation=$incarnation),
					coalesce(f.download_days,r.download_days)<>{(int) ImapDownloadWindow.OnDemand},s.uidplus,
					f.mailbox_id,r.identity_model,f.gmail_label
				FROM replica r LEFT JOIN imap_folders f ON true
				LEFT JOIN imap_hierarchy h ON h.folder=f.id LEFT JOIN imap_filing_support s ON s.folder=f.id
				WHERE r.incarnation=$incarnation ORDER BY f.name
				""");
			var folders = new List<ImapFolderInfo> ();
			var adjustments = new Dictionary<Guid, int> ();

			cmd.Parameters.AddWithValue ("$incarnation", incarnation);

			using (var changes = Command (tx, $"""
				WITH latest AS (
					SELECT max(id) AS id FROM imap_edits WHERE flag={(int) MessageFlags.Seen}
						AND state<>{(int) ImapEditState.Conflict} AND member IS NOT NULL
					GROUP BY shared,CASE WHEN shared IS NULL THEN member END
				)
				SELECT f.stable,sum((((p.flags | coalesce(g.flags,0)) & {(int) MessageFlags.Seen})<>0)-e.present)
				FROM latest l JOIN imap_edits e ON e.id=l.id
				JOIN imap_members p ON (e.shared IS NULL AND p.id=e.member) OR p.message=e.shared
				JOIN imap_folders f ON f.id=p.folder AND f.validity=p.validity AND f.complete
				LEFT JOIN gmail g ON g.message=p.message WHERE p.retired=0 GROUP BY f.id
				""")) {
				using var reader = changes.ExecuteReader ();

				while (reader.Read ())
					adjustments.Add (reader.GetGuid (0), reader.GetInt32 (1));
			}

			using var rows = cmd.ExecuteReader ();

			if (!rows.Read ())
				throw new InvalidOperationException ("The mail replica was replaced.");

			do {
				cancellationToken.ThrowIfCancellationRequested ();

				if (rows.IsDBNull (0))
					break;

				var attributes = (FolderAttributes) rows.GetInt32 (3);
				var key = rows.GetGuid (0);

				if ((attributes & FolderAttributes.NonExistent) != 0)
					continue;

				folders.Add (new ImapFolderInfo (key, rows.GetString (1), rows.IsDBNull (2) ? '\0' : (char) rows.GetInt32 (2),
					attributes, rows.GetInt64 (4) != 0, rows.GetBoolean (5) ? rows.GetInt32 (6) : null,
					rows.IsDBNull (7) ? null : rows.GetInt32 (7) + adjustments.GetValueOrDefault (key)) {
					HasListing = rows.GetBoolean (8),
					DownloadsEnabled = rows.GetBoolean (9),
					SupportsUidPlus = rows.IsDBNull (10) ? null : rows.GetBoolean (10),
					Transfer = !rows.GetBoolean (5) || rows.IsDBNull (10) ? null :
						new ImapTransferFolder (AccountId, incarnation, key, rows.GetString (1), (uint) rows.GetInt64 (4),
							rows.IsDBNull (11) ? null : rows.GetString (11), rows.GetBoolean (10),
							(MessageIdentityModel) rows.GetInt32 (12) == MessageIdentityModel.GmailMessage,
							rows.IsDBNull (13) ? null : rows.GetString (13))
				});
			} while (rows.Read ());
			return folders;
		}

		/// <summary>
		/// Publishes one complete LIST across the authenticated account's namespaces.
		/// </summary>
		/// <remarks>
		/// Never pass a partial listing. Missing or unselectable paths lose inventory coverage,
		/// not their contents or pending operations. LIST alone cannot establish UIDVALIDITY or
		/// make a folder a filing destination. Missing STATUS results preserve the last observation.
		/// </remarks>
		/// <param name="folders">All discovered paths with their reserved local keys, including INBOX.</param>
		/// <param name="cancellationToken">Cancels without publishing a partial hierarchy.</param>
		public void SaveImapHierarchy (IReadOnlyCollection<(Guid Key, string Name, char Separator, FolderAttributes Attributes, int? Unread)> folders,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (folders);

			if (!folders.Any (folder => folder.Name == "INBOX"))
				throw new ArgumentException ("An IMAP hierarchy must include INBOX.", nameof (folders));

			using var db = Open ();
			using var tx = db.BeginTransaction ();
			using var stage = Command (tx, """
				CREATE TEMP TABLE listed (stable TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE,
					separator INTEGER NOT NULL, attributes INTEGER NOT NULL, unread INTEGER)
				""");
			using var insert = Command (tx, "INSERT INTO listed VALUES ($key,$name,$separator,$attributes,$unread)");

			stage.ExecuteNonQuery ();

			foreach (var folder in folders) {
				cancellationToken.ThrowIfCancellationRequested ();

				ArgumentOutOfRangeException.ThrowIfEqual (folder.Key, Guid.Empty);
				ArgumentException.ThrowIfNullOrEmpty (folder.Name);

				insert.Parameters.Clear ();
				insert.Parameters.AddWithValue ("$key", folder.Key);
				insert.Parameters.AddWithValue ("$name", folder.Name);
				insert.Parameters.AddWithValue ("$separator", (int) folder.Separator);
				insert.Parameters.AddWithValue ("$attributes", (int) folder.Attributes);
				insert.Parameters.AddWithValue ("$unread", (object?) folder.Unread ?? DBNull.Value);
				insert.ExecuteNonQuery ();
			}

			// A later inventory or journal commit supersedes the passive STATUS observation.
			// A status poll never changes the checkpoint or invalidates a selection by itself.
			using var publish = Command (tx, $"""
				INSERT INTO imap_folders(stable,name,validity,complete)
					SELECT stable,name,0,0 FROM listed l WHERE NOT EXISTS (
						SELECT 1 FROM imap_folders f WHERE f.name=l.name AND f.stable=l.stable);
				INSERT INTO imap_hierarchy(folder,separator,attributes,unread,observed_revision)
					SELECT f.id,coalesce(l.separator,0),coalesce(l.attributes,{(int) FolderAttributes.NonExistent}),l.unread,
						CASE WHEN l.unread IS NOT NULL THEN (SELECT revision FROM replica) END
					FROM imap_folders f LEFT JOIN listed l ON l.stable=f.stable WHERE true
					ON CONFLICT(folder) DO UPDATE SET separator=excluded.separator,attributes=excluded.attributes,
						unread=coalesce(excluded.unread,unread),observed_revision=coalesce(excluded.observed_revision,observed_revision)
					WHERE separator<>excluded.separator OR attributes<>excluded.attributes
						OR (excluded.unread IS NOT NULL AND (unread IS NOT excluded.unread OR observed_revision IS NOT excluded.observed_revision));
				INSERT OR IGNORE INTO imap_listing SELECT incarnation FROM replica;
				""");
			using var invalidate = Command (tx, $"""
				UPDATE imap_folders SET complete=0 WHERE complete AND id IN (
					SELECT h.folder FROM imap_hierarchy h LEFT JOIN imap_filing_support s ON s.folder=h.folder
					WHERE (h.attributes & {(int) (FolderAttributes.NonExistent | FolderAttributes.NoSelect)})<>0
						OR (h.attributes & {(int) FilingRoles})<>s.attributes)
				""");

			publish.ExecuteNonQuery ();

			bool invalidated = invalidate.ExecuteNonQuery () != 0;

			using var check = Command (tx, "SELECT revision FROM replica WHERE incarnation=$incarnation");

			check.Parameters.AddWithValue ("$incarnation", incarnation);

			if (check.ExecuteScalar () is not long revision)
				throw new InvalidOperationException ("The mail replica was replaced.");

			if (invalidated)
				AdvanceRevision (tx, revision, inventory: true);

			cancellationToken.ThrowIfCancellationRequested ();
			tx.Commit ();
		}

		/// <summary>
		/// Records a successful IMAP RENAME, preserving keys for the mailbox and its descendants.
		/// </summary>
		/// <remarks>
		/// Only a confirmed rename supplies this mapping. Never infer it from similar LIST results.
		/// Require another selection before trusting the new path for replay or filing.
		/// </remarks>
		/// <param name="oldName">Exact previous path.</param>
		/// <param name="newName">Full path confirmed by the server.</param>
		/// <param name="separator">Delimiter of the original hierarchy.</param>
		public void RenameImapFolder (string oldName, string newName, char separator)
		{
			ArgumentException.ThrowIfNullOrEmpty (oldName);
			ArgumentException.ThrowIfNullOrEmpty (newName);

			using var db = Open ();
			using var tx = db.BeginTransaction ();
			using var rename = Command (tx, """
				UPDATE imap_folders SET name=$new || substr(name,length($old)+1),complete=0
				WHERE name=$old OR substr(name,1,length($prefix))=$prefix
				""");
			using var stamp = Command (tx, "UPDATE replica SET revision=revision+1,last_inventory=revision+1 WHERE incarnation=$incarnation");

			rename.Parameters.AddWithValue ("$old", oldName);
			rename.Parameters.AddWithValue ("$new", newName);
			rename.Parameters.AddWithValue ("$prefix", separator == '\0' ? DBNull.Value : oldName + separator);
			stamp.Parameters.AddWithValue ("$incarnation", incarnation);

			if (rename.ExecuteNonQuery () == 0 || stamp.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The renamed mailbox no longer matches the replica.");

			tx.Commit ();
		}
	}
}
