// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using MailKit;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Utils;

namespace DoodleMail.Storage {
	/// <summary>
	/// Stores immutable MIME files and indexes their folder memberships in SQLite.
	/// </summary>
	/// <remarks>
	/// Connecting establishes a local, already-authenticated session. Credentials are not encryption keys: the database and message files are not encrypted by Doodle Mail.
	/// </remarks>
	public sealed partial class LocalStore : MailStore
	{
		const int ArchiveApplicationId = 0x444D4C41; // "DMLA": Doodle Mail Local Archive.
		readonly Dictionary<long, LocalFolder> folderCache = new Dictionary<long, LocalFolder> ();
		readonly LocalFolder namespaceRoot;
		readonly string connectionString;
		readonly string root;

		bool disposed, connected;
		string sessionHost = "";
		int sessionPort;

		/// <summary>
		/// Opens a recognized archive or creates a new archive with its built-in folders.
		/// </summary>
		/// <remarks>
		/// Opening the archive initializes local storage; it does not open a MailKit session. Connect the store before using MailKit folder operations.
		/// </remarks>
		/// <param name="path">The archive directory to open or create.</param>
		/// <exception cref="NotSupportedException">
		/// The archive schema version is not supported.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The directory contains an unrecognized archive.
		/// </exception>
		public LocalStore (string path) : base (new NullProtocolLogger ())
		{
			namespaceRoot = new LocalFolder (this, 0, string.Empty, null, null, 0);
			root = Directory.CreateDirectory (path).FullName;
			connectionString = new SqliteConnectionStringBuilder {
				DataSource = Path.Combine (root, "archive.db"), ForeignKeys = true, Pooling = false
			}.ToString ();

			using var db = OpenDatabase ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "PRAGMA user_version";

			var version = (long) cmd.ExecuteScalar ()!;

			if (version == 0) {
				CreateArchive (cmd);
			} else if (version is < 1 or > 10) {
				throw new NotSupportedException ($"Unsupported Doodle Mail archive version {version}. Preserve the archive and use a new directory.");
			} else {
				cmd.CommandText = "PRAGMA application_id";

				if ((long) cmd.ExecuteScalar ()! != ArchiveApplicationId)
					throw new InvalidDataException ($"Unrecognized version {version} archive; preserve the directory for recovery.");

				// Pre-release archives also used version 1 but did not track draft revisions.
				cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='draft_revisions'";

				if (cmd.ExecuteScalar () == null)
					throw new InvalidDataException ("Unrecognized archive schema; preserve the directory for recovery.");

				if (version == 1) {
					// NULL marks headers not yet indexed. Never open every MIME file at startup.
					cmd.CommandText = "ALTER TABLE emails ADD COLUMN list_id_headers TEXT; PRAGMA user_version=2";
					cmd.ExecuteNonQuery ();
				}

				if (version < 3) {
					cmd.CommandText = """
						ALTER TABLE memberships ADD COLUMN recipients TEXT COLLATE BIRCH_NOCASE;
						CREATE INDEX memberships_recipient ON memberships(mailbox,recipients,uid);
						PRAGMA user_version=3;
						""";
					cmd.ExecuteNonQuery ();
				}

				if (version < 4) {
					// NULL distinguishes unexamined headers and MIME structure from known empty values.
					cmd.CommandText = """
						ALTER TABLE emails ADD COLUMN to_headers TEXT;
						ALTER TABLE emails ADD COLUMN cc_headers TEXT;
						ALTER TABLE emails ADD COLUMN bcc_headers TEXT;
						ALTER TABLE emails ADD COLUMN sent_date TEXT;
						ALTER TABLE emails ADD COLUMN has_attachments INTEGER;
						ALTER TABLE emails ADD COLUMN attachment_names TEXT;
						PRAGMA user_version=4;
						""";
					cmd.ExecuteNonQuery ();
				}

				if (version < 5) {
					cmd.CommandText = "ALTER TABLE emails ADD COLUMN mime_types TEXT; PRAGMA user_version=5";
					cmd.ExecuteNonQuery ();
				}

				if (version < 6) {
					// The existing sender column holds From, not the optional Sender header.
					cmd.CommandText = """
						ALTER TABLE emails ADD COLUMN sender_headers TEXT;
						ALTER TABLE emails ADD COLUMN reply_to_headers TEXT;
						PRAGMA user_version=6;
						""";
					cmd.ExecuteNonQuery ();
				}

				if (version < 7) {
					// Threading only retained In-Reply-To when References was missing.
					cmd.CommandText = "ALTER TABLE emails ADD COLUMN in_reply_to_headers TEXT; PRAGMA user_version=7";
					cmd.ExecuteNonQuery ();
				}

				if (version < 8) {
					// Leaf media types cannot identify the enclosing signed or encrypted wrapper.
					cmd.CommandText = "ALTER TABLE emails ADD COLUMN mime_protection TEXT; PRAGMA user_version=8";
					cmd.ExecuteNonQuery ();
				}
			}

			if (version < 9)
				CreateSearchIndex (cmd);
			else if (version == 9) {
				// Existing trigrams omit visible HTML and individual decoded mailboxes.
				ResetSearchIndex (cmd);
				cmd.CommandText = "PRAGMA user_version=10";
				cmd.ExecuteNonQuery ();
			}

			cmd.CommandText = "CREATE TABLE IF NOT EXISTS read_receipts (account TEXT NOT NULL, original TEXT NOT NULL, PRIMARY KEY(account,original)) WITHOUT ROWID";
			cmd.ExecuteNonQuery ();
			transaction.Commit ();

			RetryPendingDeletes (db);
		}

		void CreateArchive (SqliteCommand cmd)
		{
			cmd.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%'";

			if ((long) cmd.ExecuteScalar ()! != 0 || Directory.Exists (Path.Combine (root, "messages")))
				throw new InvalidDataException ("Unrecognized archive; preserve the directory for recovery.");

			cmd.CommandText = $"""
				CREATE TABLE emails (id TEXT PRIMARY KEY NOT NULL, subject TEXT NOT NULL, sender TEXT NOT NULL,
					message_id TEXT, thread_refs TEXT, size INTEGER NOT NULL DEFAULT 0, importance INTEGER NOT NULL DEFAULT 0,
					internal_ticks INTEGER NOT NULL DEFAULT 0, list_id_headers TEXT, to_headers TEXT, cc_headers TEXT,
					bcc_headers TEXT, sent_date TEXT, has_attachments INTEGER, attachment_names TEXT, mime_types TEXT,
					sender_headers TEXT, reply_to_headers TEXT, in_reply_to_headers TEXT, mime_protection TEXT);
				CREATE TABLE mailboxes (id INTEGER PRIMARY KEY, name TEXT NOT NULL, next_uid INTEGER NOT NULL,
					parent_id INTEGER REFERENCES mailboxes(id), uid_validity INTEGER NOT NULL DEFAULT 0);
				CREATE TABLE memberships (mailbox INTEGER NOT NULL REFERENCES mailboxes, uid INTEGER NOT NULL,
					email TEXT NOT NULL REFERENCES emails, unread INTEGER NOT NULL DEFAULT 0,
					deleted INTEGER NOT NULL DEFAULT 0, flagged INTEGER NOT NULL DEFAULT 0, answered INTEGER NOT NULL DEFAULT 0,
					recipients TEXT COLLATE BIRCH_NOCASE, PRIMARY KEY(mailbox,uid));
				CREATE TABLE submissions (email TEXT PRIMARY KEY NOT NULL REFERENCES emails, account TEXT NOT NULL,
					send_at INTEGER NOT NULL DEFAULT 0, error TEXT, claimed INTEGER NOT NULL DEFAULT 0);
				CREATE INDEX submissions_due ON submissions(send_at,email) WHERE claimed=0 AND error IS NULL;
				CREATE TABLE remote_drafts (
					email TEXT PRIMARY KEY NOT NULL REFERENCES emails, account TEXT NOT NULL,
					mailbox INTEGER NOT NULL, uid INTEGER NOT NULL, UNIQUE(mailbox,uid),
					FOREIGN KEY(mailbox,uid) REFERENCES memberships(mailbox,uid) ON DELETE CASCADE);
				CREATE TABLE pop_receipts (account TEXT NOT NULL, uidl TEXT NOT NULL, PRIMARY KEY(account,uidl)) WITHOUT ROWID;
				CREATE TABLE pending_deletes (email TEXT PRIMARY KEY NOT NULL);
				CREATE TABLE folder_sequence (last_id INTEGER NOT NULL);
				CREATE INDEX unread_members ON memberships(mailbox) WHERE unread=1;
				CREATE INDEX memberships_email ON memberships(email);
				CREATE INDEX memberships_recipient ON memberships(mailbox,recipients,uid);
				CREATE INDEX folders_by_parent ON mailboxes(parent_id);
				CREATE TRIGGER limit_local_uids BEFORE UPDATE OF next_uid ON mailboxes
					WHEN NEW.next_uid > 4294967296 BEGIN SELECT RAISE(ABORT,'Local folder UID space exhausted'); END;
				INSERT INTO mailboxes(id,name,next_uid,uid_validity) VALUES
					(1,'Local Inbox',1,1+(random() & 2147483647)),
					(2,'Outbox',1,1+(random() & 2147483647)),
					(3,'Drafts',1,1+(random() & 2147483647)),
					(4,'Sent',1,1+(random() & 2147483647)),
					(5,'{LocalMailbox.JunkName}',1,1+(random() & 2147483647)),
					(6,'{LocalMailbox.TrashName}',1,1+(random() & 2147483647)),
					(7,'{LocalMailbox.ArchiveName}',1,1+(random() & 2147483647));
				INSERT INTO folder_sequence SELECT max(id) FROM mailboxes;
				PRAGMA application_id={ArchiveApplicationId};
				""";
			cmd.ExecuteNonQuery ();
			CreateReplySchema (cmd);
			CreateDraftRevisionSchema (cmd);
		}

		SqliteConnection OpenDatabase ()
		{
			ObjectDisposedException.ThrowIf (disposed, this);

			var db = new SqliteConnection (connectionString);

			try {
				db.Open ();
				db.CreateCollation ("BIRCH_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
				db.CreateFunction<string, string> ("archive_to", ReadArchivedRecipients);

				using var cmd = db.CreateCommand ();
				cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;";
				cmd.ExecuteNonQuery ();

				return db;
			} catch {
				db.Dispose ();

				throw;
			}
		}

		string MessagePath (Guid id)
		{
			var name = id.ToString ("N");

			return Path.Combine (root, "messages", name[^2..], name + ".eml");
		}

		/// <summary>
		/// Opens the original MIME bytes by archive-wide message ID.
		/// </summary>
		/// <remarks>
		/// The same ID addresses the bytes behind every folder copy. Opening the file does not change any membership's read state.
		/// </remarks>
		/// <param name="id">The archive-wide message identifier.</param>
		/// <returns>A read-only stream that the caller must dispose.</returns>
		/// <exception cref="IOException">
		/// The MIME file cannot be opened, for example because it no longer exists.
		/// </exception>
		public FileStream OpenMessage (Guid id)
		{
			return new FileStream (MessagePath (id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
		}

		static (string? MessageId, string[] References) ReadThreadHeaders (HeaderList headers)
		{
			var rawId = GetRawHeader (headers, HeaderId.MessageId);
			var id = rawId == null ? null : MimeUtils.ParseMessageId (rawId, 0, rawId.Length);
			var refs = GetRawHeader (headers, HeaderId.References);
			string[] chain = refs == null ? [] : MimeUtils.EnumerateReferences (refs, 0, refs.Length).ToArray ();

			if (chain.Length == 0 && GetRawHeader (headers, HeaderId.InReplyTo) is { } reply &&
				MimeUtils.EnumerateReferences (reply, 0, reply.Length).FirstOrDefault () is { } parent)
				chain = [parent];

			return (id, chain);
		}

		static byte[]? GetRawHeader (HeaderList headers, HeaderId id)
		{
			return headers.FirstOrDefault (h => h.Id == id)?.RawValue;
		}

		static string SearchHeaders (HeaderList headers, HeaderId id)
		{
			// Keep repeated fields separate so a phrase cannot span adjacent headers.
			return string.Join ("\n", headers.Where (header => header.Id == id).Select (header => header.Value)).Normalize ();
		}

		string ReadArchivedRecipients (string id)
		{
			using var file = OpenMessage (Guid.ParseExact (id, "N"));
			return HeaderList.Load (file)[HeaderId.To] ?? "";
		}

		static object EncodeReferences (string[] chain)
		{
			return chain.Length == 0 ? DBNull.Value : JsonSerializer.Serialize (chain, StorageJson.Default.StringArray);
		}

		/// <summary>
		/// Gets the built-in Inbox for the current archive session.
		/// </summary>
		/// <remarks>
		/// Requires a connected session and resolves the built-in Inbox by its persistent folder ID.
		/// </remarks>
		/// <value>The local Inbox folder handle.</value>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		public override LocalFolder Inbox {
			get {
				RequireSession (default);

				return GetFolder (LocalMailbox.Inbox);
			}
		}

		/// <summary>
		/// Gets the folder containing messages queued for submission.
		/// </summary>
		/// <remarks>
		/// To add messages use <see cref="Queue(Guid, Stream)"/> so the store also records a sending account.
		/// </remarks>
		/// <value>The local archive's Outbox folder handle.</value>
		public LocalFolder Outbox {
			get {
				return GetFolder (LocalMailbox.Outbox);
			}
		}

		/// <summary>
		/// Lists all stored folders, including descendants, but not the synthetic namespace root.
		/// </summary>
		/// <remarks>
		/// Refreshes cached folder handles to reflect renames, moves, and deletions in the database.
		/// </remarks>
		/// <returns>Folder handles in ascending folder-ID order.</returns>
		public IReadOnlyList<LocalFolder> GetFolders ()
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				WITH RECURSIVE tree(id,name,parent_id,uid_validity,depth) AS (
					SELECT id,name,parent_id,uid_validity,0 FROM mailboxes WHERE parent_id IS NULL
					UNION ALL SELECT m.id,m.name,m.parent_id,m.uid_validity,t.depth+1
					FROM mailboxes m JOIN tree t ON t.id=m.parent_id
				) SELECT id,name,parent_id,uid_validity FROM tree ORDER BY depth,id
				""";
			var folders = new List<LocalFolder> ();

			lock (folderCache) {
				using var reader = cmd.ExecuteReader ();
				var missing = folderCache.Keys.ToHashSet ();

				while (reader.Read ()) {
					long id = reader.GetInt64 (0);

					missing.Remove (id);

					long? parent = reader.IsDBNull (2) ? null : reader.GetInt64 (2);
					var handle = parent.HasValue ? folderCache[parent.Value] : namespaceRoot;

					if (!folderCache.TryGetValue (id, out var folder)) {
						folder = new LocalFolder (this, id, reader.GetString (1), parent, handle, checked((uint) reader.GetInt64 (3)));
						folderCache.Add (id, folder);
					} else {
						folder.UpdateLocation (handle, reader.GetString (1));
					}

					folders.Add (folder);
				}

				foreach (long id in missing) {
					if (folderCache.Remove (id, out var deleted))
						deleted.MarkDeleted ();
				}
			}

			folders.Sort ((a, b) => a.Id.CompareTo (b.Id));

			return folders;
		}

		/// <summary>
		/// Looks up a stored folder by its persistent numeric ID.
		/// </summary>
		/// <remarks>
		/// Use the folder ID rather than its full name to retain a reference across a rename.
		/// </remarks>
		/// <param name="id">The persistent numeric folder ID.</param>
		/// <returns>The folder handle for this store.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The store has been disposed, even if the folder handle was previously cached.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// No stored folder has this ID.
		/// </exception>
		public LocalFolder GetFolder (long id)
		{
			ObjectDisposedException.ThrowIf (disposed, this);

			lock (folderCache) {
				if (folderCache.TryGetValue (id, out var folder))
					return folder;
			}

			return GetFolders ().FirstOrDefault (folder => folder.Id == id) ?? throw new KeyNotFoundException ("Unknown local folder.");
		}

		/// <summary>
		/// Creates a message folder under the specified parent.
		/// </summary>
		/// <remarks>
		/// Leading and trailing whitespace is trimmed. The top-level name Inbox is reserved.
		/// </remarks>
		/// <param name="name">The folder name, unique among its siblings without regard to case.</param>
		/// <param name="parentId">The parent folder ID, or null to create a top-level folder.</param>
		/// <returns>The newly created folder.</returns>
		/// <exception cref="ArgumentException">
		/// The name is null, empty, or whitespace.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The name is already in use under this parent or is reserved for the Inbox.
		/// </exception>
		public LocalFolder CreateFolder (string name, long? parentId = null)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace (name);

			name = name.Trim ();

			if (parentId == null && name.Equals ("Inbox", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException ("A local folder already has that name.");

			using var db = OpenDatabase ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "UPDATE folder_sequence SET last_id=last_id+1 RETURNING last_id";
			cmd.Parameters.AddWithValue ("$id", (long) cmd.ExecuteScalar ()!);

			cmd.CommandText = """
				INSERT INTO mailboxes(id,name,next_uid,parent_id,uid_validity) SELECT $id,$name,1,$parent,1+(random() & 2147483647) WHERE NOT EXISTS
				(SELECT 1 FROM mailboxes WHERE parent_id IS $parent AND name=$name COLLATE BIRCH_NOCASE) RETURNING id
				""";
			cmd.Parameters.AddWithValue ("$name", name);
			cmd.Parameters.AddWithValue ("$parent", (object?) parentId ?? DBNull.Value);

			if (cmd.ExecuteScalar () is not long id)
				throw new InvalidOperationException ("A folder with that name already exists under the selected parent.");

			transaction.Commit ();

			var folder = GetFolder (id);
			OnFolderCreated (folder);

			return folder;
		}

		/// <summary>
		/// Persists a folder rename or change of parent.
		/// </summary>
		/// <remarks>
		/// The transaction rejects parent cycles and case-insensitive sibling name collisions; the cached handle is updated by the caller.
		/// </remarks>
		/// <param name="id">The persistent mailbox ID.</param>
		/// <param name="parent">The new parent mailbox ID, or null for the top level.</param>
		/// <param name="name">The unescaped folder name.</param>
		/// <param name="cancellationToken">Checks for cancellation before the operation commits.</param>
		/// <exception cref="InvalidOperationException">
		/// The new location creates a cycle or conflicts with a sibling or the top-level Inbox name.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The folder being changed no longer exists.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal void RenameFolder (long id, long? parent, string name, CancellationToken cancellationToken)
		{
			using var db = OpenDatabase ();
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$parent", (object?) parent ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$name", name);

			cmd.CommandText = """
				WITH RECURSIVE ancestors(id,parent_id) AS (
					SELECT id,parent_id FROM mailboxes WHERE id=$parent UNION ALL
					SELECT m.id,m.parent_id FROM mailboxes m JOIN ancestors a ON m.id=a.parent_id
				) SELECT 1 FROM ancestors WHERE id=$id
				""";

			if (cmd.ExecuteScalar () != null)
				throw new InvalidOperationException ("A folder cannot contain itself.");

			cmd.CommandText = "SELECT 1 FROM mailboxes WHERE parent_id IS $parent AND id<>$id AND name=$name COLLATE BIRCH_NOCASE";

			if (cmd.ExecuteScalar () != null || parent == null && name.Equals ("Inbox", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException ("A folder with that name already exists under the selected parent.");

			cmd.CommandText = "UPDATE mailboxes SET parent_id=$parent,name=$name WHERE id=$id";

			if (cmd.ExecuteNonQuery () != 1)
				throw new FolderNotFoundException (name);

			cancellationToken.ThrowIfCancellationRequested ();

			tx.Commit ();
		}

		/// <summary>
		/// Removes a leaf mailbox and its memberships.
		/// </summary>
		/// <remarks>
		/// The transaction queues orphaned files for cleanup and leaves messages referenced by other folders intact.
		/// </remarks>
		/// <param name="id">The persistent mailbox ID.</param>
		/// <param name="cancellationToken">Checks for cancellation before the operation commits.</param>
		/// <exception cref="InvalidOperationException">
		/// The mailbox still has child folders.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The folder being changed no longer exists.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal void DeleteFolder (long id, CancellationToken cancellationToken)
		{
			using var db = OpenDatabase ();
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.Parameters.AddWithValue ("$id", id);

			cmd.CommandText = "SELECT 1 FROM mailboxes WHERE parent_id=$id LIMIT 1";

			if (cmd.ExecuteScalar () != null)
				throw new InvalidOperationException ("Move or delete child folders first.");

			cmd.CommandText = """
				INSERT INTO pending_deletes(email)
				SELECT DISTINCT email FROM memberships m WHERE mailbox=$id AND NOT EXISTS
					(SELECT 1 FROM memberships other WHERE other.email=m.email AND other.mailbox<>$id);
				DELETE FROM memberships WHERE mailbox=$id;
				DELETE FROM emails WHERE id IN (SELECT email FROM pending_deletes);
				""";
			cmd.ExecuteNonQuery ();

			cmd.CommandText = "DELETE FROM mailboxes WHERE id=$id";

			if (cmd.ExecuteNonQuery () != 1)
				throw new FolderNotFoundException (id.ToString ());

			cancellationToken.ThrowIfCancellationRequested ();

			tx.Commit ();

			lock (folderCache)
				folderCache.Remove (id);
		}

		/// <summary>
		/// Adds a membership referencing the original MIME file.
		/// </summary>
		/// <remarks>
		/// The destination gets a new UID with the original read and deletion flags. Moving removes the source in the same transaction.
		/// </remarks>
		/// <param name="source">The source mailbox ID.</param>
		/// <param name="uid">The folder-local message UID.</param>
		/// <param name="destination">The destination mailbox ID.</param>
		/// <param name="move">True to remove the original membership; false to retain it.</param>
		/// <returns>The new destination UID.</returns>
		/// <exception cref="InvalidOperationException">
		/// The destination is the Outbox, or a move starts in the Outbox or targets its own source folder.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The source membership or destination folder does not exist.
		/// </exception>
		internal long FileMessage (long source, long uid, long destination, bool move)
		{
			if (destination == LocalMailbox.Outbox || move && source == LocalMailbox.Outbox)
				throw new InvalidOperationException ("Use the submission queue for Outbox operations.");

			if (move && destination == source)
				throw new InvalidOperationException ("The message already belongs to that folder.");

			using var db = OpenDatabase ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.Parameters.AddWithValue ("$dest", destination);
			cmd.Parameters.AddWithValue ("$src", source);
			cmd.Parameters.AddWithValue ("$uid", uid);

			cmd.CommandText = "UPDATE mailboxes SET next_uid=next_uid+1 WHERE id=$dest RETURNING next_uid-1";

			var assigned = (long) (cmd.ExecuteScalar () ?? throw new KeyNotFoundException ("Unknown destination folder."));

			cmd.Parameters.AddWithValue ("$new", assigned);

			cmd.CommandText = """
				INSERT INTO memberships(mailbox,uid,email,unread,deleted,flagged,answered,recipients)
				SELECT $dest,$new,email,unread,deleted,flagged,answered,recipients FROM memberships WHERE mailbox=$src AND uid=$uid
				""";

			if (cmd.ExecuteNonQuery () != 1)
				throw new KeyNotFoundException ("Unknown local message.");

			if (move) {
				cmd.CommandText = "DELETE FROM memberships WHERE mailbox=$src AND uid=$uid";
				cmd.ExecuteNonQuery ();
			}

			transaction.Commit ();

			return assigned;
		}

		/// <summary>
		/// Opens the MIME file for a folder-local UID.
		/// </summary>
		/// <remarks>
		/// The archive resolves the membership to a shared file without changing read state.
		/// </remarks>
		/// <param name="mailbox">The persistent mailbox ID.</param>
		/// <param name="uid">The folder-local message UID.</param>
		/// <returns>A read-only stream owned by the caller.</returns>
		/// <exception cref="KeyNotFoundException">
		/// This mailbox does not contain the specified UID.
		/// </exception>
		internal FileStream OpenMembership (long mailbox, long uid)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT email FROM memberships WHERE mailbox=$mailbox AND uid=$uid";
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);
			cmd.Parameters.AddWithValue ("$uid", uid);

			if (cmd.ExecuteScalar () is not string email)
				throw new KeyNotFoundException ("Unknown local message.");

			return OpenMessage (Guid.ParseExact (email, "N"));
		}

		/// <summary>
		/// Removes a membership and retries pending file deletions after commit.
		/// </summary>
		/// <remarks>
		/// Conditional removal can be used during expunge without deleting a message whose Deleted flag has since been cleared.
		/// </remarks>
		/// <param name="mailbox">The persistent mailbox ID.</param>
		/// <param name="uid">The folder-local message UID.</param>
		/// <param name="onlyDeleted">True to remove only a membership still marked Deleted.</param>
		/// <returns>True if the membership was removed; false if the conditional delete did not match.</returns>
		/// <exception cref="KeyNotFoundException">
		/// Unconditional removal was requested for a missing membership.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The Outbox membership has no unclaimed submission to remove.
		/// </exception>
		internal bool DeleteMembership (long mailbox, long uid, bool onlyDeleted = false)
		{
			using var db = OpenDatabase ();

			using (var transaction = db.BeginTransaction ()) {
				if (!RemoveMembership (transaction, mailbox, uid, onlyDeleted))
					return false;

				transaction.Commit ();
			}

			RetryPendingDeletes (db);

			return true;
		}

		/// <summary>
		/// Removes one membership within the caller's transaction.
		/// </summary>
		/// <remarks>
		/// Removing the last reference queues its MIME file for later cleanup. An Outbox removal must also remove an unclaimed submission.
		/// </remarks>
		/// <param name="transaction">The active archive transaction.</param>
		/// <param name="mailbox">The persistent mailbox ID.</param>
		/// <param name="uid">The folder-local message UID.</param>
		/// <param name="onlyDeleted">True to remove only a membership still marked Deleted.</param>
		/// <returns>True if the membership was removed; false if the conditional delete did not match.</returns>
		/// <exception cref="KeyNotFoundException">
		/// Unconditional removal was requested for a missing membership.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The Outbox membership has no unclaimed submission to remove.
		/// </exception>
		internal static bool RemoveMembership (SqliteTransaction transaction, long mailbox, long uid, bool onlyDeleted)
		{
			using var cmd = transaction.Connection!.CreateCommand ();
			cmd.Transaction = transaction;
			cmd.CommandText = "DELETE FROM memberships WHERE mailbox=$mailbox AND uid=$uid AND ($onlyDeleted=0 OR deleted=1) RETURNING email";
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);
			cmd.Parameters.AddWithValue ("$uid", uid);
			cmd.Parameters.AddWithValue ("$onlyDeleted", onlyDeleted);

			if (cmd.ExecuteScalar () is not string email) {
				if (onlyDeleted)
					return false;

				throw new KeyNotFoundException ("Unknown local message.");
			}

			cmd.Parameters.AddWithValue ("$email", email);

			if (mailbox == LocalMailbox.Outbox) {
				cmd.CommandText = "DELETE FROM submissions WHERE email=$email AND claimed=0";

				if (cmd.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("Cannot delete an Outbox message while it is being sent.");
			}

			RemoveOrphan (cmd);

			return true;
		}

		static void RemoveOrphan (SqliteCommand cmd)
		{
			cmd.CommandText = """
				DELETE FROM emails WHERE id=$email AND NOT EXISTS (SELECT 1 FROM memberships WHERE email=$email) RETURNING id
				""";

			if (cmd.ExecuteScalar () != null) {
				cmd.CommandText = "INSERT INTO pending_deletes VALUES ($email)";
				cmd.ExecuteNonQuery ();
			}
		}

		/// <summary>
		/// Retries queued deletions of orphaned MIME files.
		/// </summary>
		/// <remarks>
		/// On Windows a sharing or lock violation leaves the file queued for a later attempt.
		/// </remarks>
		internal void CleanDeletedMessages ()
		{
			using var db = OpenDatabase ();
			RetryPendingDeletes (db);
		}

		void RetryPendingDeletes (SqliteConnection db)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT email FROM pending_deletes";
			var pending = new List<string> ();

			using (var reader = cmd.ExecuteReader ()) {
				while (reader.Read ())
					pending.Add (reader.GetString (0));
			}

			cmd.CommandText = "DELETE FROM pending_deletes WHERE email=$email";

			var key = cmd.Parameters.Add ("$email", SqliteType.Text);

			foreach (var email in pending) {
				try {
					File.Delete (MessagePath (Guid.ParseExact (email, "N")));
				} catch (IOException ex) when (OperatingSystem.IsWindows () && (ex.HResult & 0xffff) is 32 or 33) {
					Trace.TraceWarning ("Local message deletion deferred: {0}", ex.Message);
					continue;
				}

				key.Value = email;
				cmd.ExecuteNonQuery ();
			}
		}

		/// <summary>
		/// Copies the original MIME bytes into the local Inbox as an unread message.
		/// </summary>
		/// <remarks>
		/// Only the headers are parsed for indexing. Attachments and MIME formatting are preserved in the stored file.
		/// </remarks>
		/// <param name="source">A readable MIME stream positioned at the message. The caller retains ownership.</param>
		/// <returns>The new Inbox entry.</returns>
		public ArchiveRow Import (Stream source)
		{
			return Append (source, LocalMailbox.Inbox, null, null)!;
		}

		/// <summary>
		/// Stores a message in the Outbox for the specified sending account. This does not send it.
		/// </summary>
		/// <remarks>
		/// The message is immediately eligible for the dispatcher. Use the overload taking a send time to schedule it for later.
		/// </remarks>
		/// <param name="account">The account identifier.</param>
		/// <param name="source">A readable MIME stream positioned at the message. The caller retains ownership.</param>
		/// <returns>The queued Outbox entry.</returns>
		/// <exception cref="ArgumentException">
		/// The sending account identifier is empty.
		/// </exception>
		public ArchiveRow Queue (Guid account, Stream source)
		{
			return Queue (account, source, DateTimeOffset.UtcNow);
		}

		/// <summary>
		/// Imports a POP3 message into the Inbox unless its account and UIDL have already been recorded.
		/// </summary>
		/// <remarks>
		/// UIDLs identify downloads within one POP3 account; they are neither archive IDs nor MailKit folder UIDs. The receipt and new Inbox membership are committed together.
		/// </remarks>
		/// <param name="account">The account identifier.</param>
		/// <param name="uidl">The POP3 unique identifier supplied by this account's server.</param>
		/// <param name="source">A readable MIME stream positioned at the message. The caller retains ownership.</param>
		/// <returns>The new entry, or null for a previously recorded UIDL.</returns>
		/// <exception cref="ArgumentException">
		/// The account identifier is empty or the UIDL is missing.
		/// </exception>
		public ArchiveRow? ImportPop (Guid account, string uidl, Stream source)
		{
			if (account == Guid.Empty)
				throw new ArgumentException ("Select a receiving account.", nameof (account));

			ArgumentException.ThrowIfNullOrEmpty (uidl);

			return Append (source, LocalMailbox.Inbox, account, uidl);
		}

		/// <summary>
		/// Reads the POP3 identifiers already recorded for one account.
		/// </summary>
		/// <remarks>
		/// The snapshot uses ordinal, case-sensitive UIDL comparison and does not track subsequent imports.
		/// </remarks>
		/// <param name="account">The account identifier.</param>
		/// <returns>A snapshot of the account's downloaded UIDLs.</returns>
		public HashSet<string> GetPopReceipts (Guid account)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT uidl FROM pop_receipts WHERE account=$account";
			cmd.Parameters.AddWithValue ("$account", account);

			using var reader = cmd.ExecuteReader ();
			var known = new HashSet<string> (StringComparer.Ordinal);

			while (reader.Read ())
				known.Add (reader.GetString (0));

			return known;
		}

		/// <summary>
		/// Looks up the account selected when an Outbox message was queued.
		/// </summary>
		/// <remarks>
		/// The lookup uses the queue record, not the From or Sender header in the MIME message.
		/// </remarks>
		/// <param name="emailId">The archive-wide message identifier.</param>
		/// <returns>The sending account identifier.</returns>
		/// <exception cref="KeyNotFoundException">
		/// The message is not queued in the Outbox.
		/// </exception>
		public Guid GetSendingAccount (Guid emailId)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT account FROM submissions WHERE email=$id";
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));

			using var reader = cmd.ExecuteReader ();

			return reader.Read () ? reader.GetGuid (0) : throw new KeyNotFoundException ("Not an Outbox message.");
		}

		/// <summary>
		/// Appends the remaining MIME bytes from a stream to a folder.
		/// </summary>
		/// <remarks>
		/// New entries are unread except in the Outbox. When a POP receipt is supplied, duplicate detection and insertion share a transaction.
		/// </remarks>
		/// <param name="source">The readable MIME stream, positioned at the message; ownership stays with the caller.</param>
		/// <param name="mailbox">The persistent mailbox ID.</param>
		/// <param name="account">The POP account that owns the receipt, if a UIDL is supplied.</param>
		/// <param name="uidl">The POP receipt identifier, or null to skip duplicate detection.</param>
		/// <returns>The new entry, or null if the account already has this POP receipt.</returns>
		/// <exception cref="FolderNotFoundException">
		/// The destination mailbox no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder cannot allocate another valid MailKit UID.
		/// </exception>
		internal ArchiveRow? Append (Stream source, long mailbox, Guid? account, string? uidl)
		{
			return WriteMessages ((tx, paths) => Append (tx, paths, source.CopyTo, mailbox, account, uidl,
				mailbox != LocalMailbox.Outbox, false, null, default), default);
		}

		/// <summary>
		/// Commits a group of message writes as one archive transaction.
		/// </summary>
		/// <remarks>
		/// On a callback or cancellation failure it rolls back and removes files listed by the callback. A commit failure leaves published files in place because the outcome may be ambiguous.
		/// </remarks>
		/// <typeparam name="T">The result type returned by the write callback.</typeparam>
		/// <param name="write">Performs database writes and records newly published paths in the supplied list.</param>
		/// <param name="cancellationToken">Checks for cancellation before the operation commits.</param>
		/// <returns>The callback result after commit.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal T WriteMessages<T> (Func<SqliteTransaction, List<string>, T> write, CancellationToken cancellationToken)
		{
			using var db = OpenDatabase ();
			using var tx = db.BeginTransaction ();
			var paths = new List<string> ();
			T result;

			try {
				result = write (tx, paths);

				cancellationToken.ThrowIfCancellationRequested ();
			} catch {
				tx.Rollback ();

				foreach (var path in paths)
					File.Delete (path);

				throw;
			}

			// A failed commit can have an ambiguous outcome; never unlink published files at that point.
			tx.Commit ();

			if (paths.Count != 0)
				indexRequests.Writer.TryWrite (true);

			return result;
		}

		/// <summary>
		/// Stages a MIME file and inserts its indexed metadata and folder membership.
		/// </summary>
		/// <remarks>
		/// Writes and flushes a temporary file, then publishes it and records the final path for rollback. The caller controls the transaction.
		/// </remarks>
		/// <param name="transaction">The active archive transaction.</param>
		/// <param name="paths">The rollback list for newly published MIME file paths.</param>
		/// <param name="write">Writes the original MIME content to the supplied stream.</param>
		/// <param name="mailbox">The persistent mailbox ID.</param>
		/// <param name="account">The POP account that owns the receipt, if a UIDL is supplied.</param>
		/// <param name="uidl">The POP receipt identifier, or null to skip duplicate detection.</param>
		/// <param name="unread">True for unread; false for Seen.</param>
		/// <param name="deleted">True to mark the new membership for expunge.</param>
		/// <param name="flagged">True to flag this membership for follow-up.</param>
		/// <param name="answered">True to mark this membership as answered.</param>
		/// <param name="date">The internal date, or null to use the archive ID creation time.</param>
		/// <param name="cancellationToken">Checks for cancellation before the operation commits.</param>
		/// <returns>The staged entry, or null if the account already has this POP receipt.</returns>
		/// <exception cref="FolderNotFoundException">
		/// The destination mailbox no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder cannot allocate another valid MailKit UID.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal ArchiveRow? Append (SqliteTransaction transaction, List<string> paths, Action<Stream> write,
			long mailbox, Guid? account, string? uidl, bool unread, bool deleted, DateTimeOffset? date, CancellationToken cancellationToken, bool flagged = false, bool answered = false)
		{
			var id = Guid.CreateVersion7 ();
			var path = MessagePath (id);

			Directory.CreateDirectory (Path.GetDirectoryName (path)!);

			var temp = path + ".tmp";

			using (var file = new FileStream (temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) {
				try {
					write (file);

					cancellationToken.ThrowIfCancellationRequested ();

					file.Flush (flushToDisk: true);
				} catch {
					file.Dispose ();
					File.Delete (temp);

					throw;
				}
			}

			try {
				(string? MessageId, string[] References) thread;
				string subject, sender, recipients;
				SearchMetadata metadata;
				int importance;
				long size;

				using (var file = File.OpenRead (temp)) {
					using var message = LoadForIndexing (file, cancellationToken);
					var headers = message?.Headers ?? HeaderList.Load (file, cancellationToken);

					subject = (headers[HeaderId.Subject] ?? string.Empty).Normalize ();
					sender = (headers[HeaderId.From] ?? string.Empty).Normalize ();
					recipients = headers[HeaderId.To] ?? string.Empty;
					metadata = ReadSearchMetadata (headers, message, cancellationToken);
					size = file.Length;
					importance = MailImportance.Parse (headers);
					thread = ReadThreadHeaders (headers);
				}

				using var cmd = transaction.Connection!.CreateCommand ();
				cmd.Transaction = transaction;

				if (account.HasValue)
					cmd.Parameters.AddWithValue ("$account", account.Value);

				if (uidl != null) {
					cmd.CommandText = "INSERT INTO pop_receipts VALUES ($account,$uidl) ON CONFLICT DO NOTHING";
					cmd.Parameters.AddWithValue ("$uidl", uidl);

					if (cmd.ExecuteNonQuery () == 0)
						return null;
				}

				cmd.CommandText = "UPDATE mailboxes SET next_uid=next_uid+1 WHERE id=$mailbox RETURNING next_uid-1";
				cmd.Parameters.AddWithValue ("$mailbox", mailbox);

				var uid = (long) (cmd.ExecuteScalar () ?? throw new FolderNotFoundException (mailbox.ToString ()));

				if (uid is <= 0 or > uint.MaxValue)
					throw new InvalidOperationException ("The local folder has exhausted its UID space.");

				var received = date ?? DateTimeOffset.FromUnixTimeMilliseconds (Convert.ToInt64 (id.ToString ("N")[..12], 16));

				cmd.CommandText = """
					INSERT INTO emails (id,subject,sender,message_id,thread_refs,size,importance,internal_ticks,list_id_headers,
						to_headers,cc_headers,bcc_headers,sent_date,has_attachments,attachment_names,mime_types,
						sender_headers,reply_to_headers,in_reply_to_headers,mime_protection)
					VALUES ($id,$subject,$sender,$mid,$refs,$size,$importance,$ticks,$lists,$to,$cc,$bcc,$sent,$attached,$names,$types,
						$senderHeaders,$replyTo,$inReplyTo,$protection);
					INSERT INTO memberships(mailbox,uid,email,unread,deleted,flagged,answered,recipients) VALUES ($mailbox,$uid,$id,$unread,$deleted,$flagged,$answered,$recipients);
					""";
				cmd.Parameters.AddWithValue ("$id", id.ToString ("N"));
				cmd.Parameters.AddWithValue ("$subject", subject);
				cmd.Parameters.AddWithValue ("$sender", sender);
				cmd.Parameters.AddWithValue ("$recipients", recipients);
				BindSearchMetadata (cmd, metadata);
				cmd.Parameters.AddWithValue ("$size", size);
				cmd.Parameters.AddWithValue ("$importance", importance);
				cmd.Parameters.AddWithValue ("$ticks", received.UtcTicks);
				cmd.Parameters.AddWithValue ("$mid", (object?) thread.MessageId ?? DBNull.Value);
				cmd.Parameters.AddWithValue ("$refs", EncodeReferences (thread.References));
				cmd.Parameters.AddWithValue ("$uid", uid);
				cmd.Parameters.AddWithValue ("$unread", unread);
				cmd.Parameters.AddWithValue ("$deleted", deleted);
				cmd.Parameters.AddWithValue ("$flagged", flagged);
				cmd.Parameters.AddWithValue ("$answered", answered);

				cmd.ExecuteNonQuery ();

				cancellationToken.ThrowIfCancellationRequested ();

				File.Move (temp, path);
				paths.Add (path);

				return new ArchiveRow (uid, id, subject, sender) {
					To = recipients,
					Cc = metadata.Cc,
					ListIdHeaders = metadata.ListIds,
					Size = size,
					Importance = importance,
					Received = received.ToLocalTime (),
					Unread = unread,
					Flagged = flagged,
					Answered = answered,
					MessageId = thread.MessageId,
					ThreadReferences = thread.References
				};
			} finally {
				File.Delete (temp);
			}
		}

		static readonly string SelectRows = RowQuery (false);
		static readonly string SelectRowsWithNames = RowQuery (true);

		static string RowQuery (bool filenames) => $"""
			SELECT uid,id,subject,sender,unread,message_id,thread_refs,internal_ticks,
				CASE WHEN mailbox={LocalMailbox.Outbox} THEN (SELECT error FROM submissions WHERE submissions.email=emails.id) END, flagged,answered,
				COALESCE(recipients, CASE WHEN mailbox IN ({LocalMailbox.Sent},{LocalMailbox.Outbox},{LocalMailbox.Drafts}) THEN archive_to(id) ELSE '' END),
				size,importance,cc_headers,list_id_headers{(filenames ? ",attachment_names" : "")}
			FROM memberships JOIN emails ON email=id
			WHERE mailbox=$mailbox
			""";

		static ArchiveRow ReadRow (SqliteDataReader reader, MailSearchHighlights? highlights = null)
		{
			string? attachment = null;

			if (highlights is { HasFilenameTerms: true } && !reader.IsDBNull (16)) {
				var json = reader.GetString (16);

				if (json != "[]")
					attachment = highlights.MatchingAttachment (JsonSerializer.Deserialize (json, StorageJson.Default.StringArray)!);
			}

			return new ArchiveRow (reader.GetInt64 (0), Guid.ParseExact (reader.GetString (1), "N"), reader.GetString (2), reader.GetString (3)) {
				MatchingAttachment = attachment,
				To = reader.GetString (11),
				Cc = reader.IsDBNull (14) ? string.Empty : reader.GetString (14),
				ListIdHeaders = reader.IsDBNull (15) ? string.Empty : reader.GetString (15),
				Size = reader.GetInt64 (12),
				Importance = reader.GetInt32 (13),
				Received = new DateTimeOffset (reader.GetInt64 (7), TimeSpan.Zero).ToLocalTime (),
				DeliveryError = reader.IsDBNull (8) ? null : reader.GetString (8),
				Unread = reader.GetBoolean (4),
				Flagged = reader.GetBoolean (9),
				Answered = reader.GetBoolean (10),
				MessageId = reader.IsDBNull (5) ? null : reader.GetString (5),
				ThreadReferences = reader.IsDBNull (6) ? [] : JsonSerializer.Deserialize (reader.GetString (6), StorageJson.Default.StringArray)!
			};
		}

		/// <summary>
		/// Finds the newest received message before a cutoff within a captured folder result.
		/// </summary>
		/// <remarks>
		/// The result is an index into <paramref name="uids"/>, not a folder UID or a position in a
		/// refreshed result. Equal receipt times favor the higher UID.
		/// </remarks>
		/// <param name="mailbox">Local folder that owns the membership UIDs.</param>
		/// <param name="uids">Folder membership UIDs in current display order.</param>
		/// <param name="before">Exclusive receipt-time cutoff.</param>
		/// <param name="cancellationToken">Cancels the metadata lookup without opening any message bodies.</param>
		/// <returns>The zero-based result position, or -1 if no message qualifies.</returns>
		/// <exception cref="ArgumentException">
		/// The captured result contains a duplicate membership UID.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was observed while indexing the supplied UIDs or scanning receipt dates.
		/// </exception>
		public int FindReceivedPosition (long mailbox, IReadOnlyList<long> uids, DateTimeOffset before, CancellationToken cancellationToken)
		{
			var positions = new Dictionary<long, int> (uids.Count);
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			for (int i = 0; i < uids.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();
				positions.Add (uids[i], i);
			}

			cmd.CommandText = "SELECT uid FROM memberships JOIN emails ON email=id WHERE mailbox=$mailbox AND internal_ticks<$end ORDER BY internal_ticks DESC, uid DESC";
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);
			cmd.Parameters.AddWithValue ("$end", before.UtcTicks);

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (positions.TryGetValue (reader.GetInt64 (0), out int index))
					return index;
			}

			return -1;
		}

		/// <summary>
		/// Reads folder membership UIDs and a single sort column for merging mailboxes.
		/// </summary>
		/// <remarks>
		/// The caller orders these keys across sources and reads only visible summaries.
		/// Dates are UTC ticks. The returned UIDs are valid only in this local folder.
		/// </remarks>
		public List<(long Uid, long Number, string? Text)> GetFolderSortKeys (long mailbox, MailSortField field, FolderFilter filter, CancellationToken cancellationToken)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();
			var keys = new List<(long, long, string?)> ();
			var column = field switch {
				MailSortField.Date => "internal_ticks",
				MailSortField.Size => "size",
				MailSortField.Importance => "importance",
				MailSortField.From => "sender",
				MailSortField.To => "COALESCE(recipients,archive_to(email))",
				MailSortField.Subject => "subject",
				MailSortField.Index => "uid",
				_ => throw new ArgumentOutOfRangeException (nameof (field))
			};
			bool text = field is MailSortField.From or MailSortField.To or MailSortField.Subject;

			cmd.CommandText = $"SELECT uid,{column} FROM memberships JOIN emails ON email=id WHERE mailbox=$mailbox" + MembershipPredicate (filter);
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);

			cancellationToken.ThrowIfCancellationRequested ();

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();
				keys.Add ((reader.GetInt64 (0), text ? 0 : reader.GetInt64 (1), text ? reader.GetString (1) : null));
			}

			return keys;
		}

		static string OrderBy (SqliteConnection db, long mailbox, MailSortField field, bool descending)
		{
			if (field == MailSortField.Index)
				return descending ? " ORDER BY uid DESC" : " ORDER BY uid ASC";

			string key;

			switch (field) {
			case MailSortField.Date:
				key = "internal_ticks";
				break;
			case MailSortField.From:
				key = "sender COLLATE BIRCH_NOCASE";
				break;
			case MailSortField.To:
				using (var fill = db.CreateCommand ()) {
					fill.CommandText = "SELECT 1 FROM memberships WHERE mailbox=$mailbox AND recipients IS NULL LIMIT 1";
					fill.Parameters.AddWithValue ("$mailbox", mailbox);

					if (fill.ExecuteScalar () != null) {
						fill.CommandText = "UPDATE memberships SET recipients=archive_to(email) WHERE mailbox=$mailbox AND recipients IS NULL";
						fill.ExecuteNonQuery ();
					}
				}
				key = "recipients";
				break;
			case MailSortField.Size:
				key = "size";
				break;
			case MailSortField.Importance:
				key = "importance";
				break;
			case MailSortField.Subject:
				key = "subject COLLATE BIRCH_NOCASE";
				break;
			default:
				throw new ArgumentOutOfRangeException (nameof (field));
			}

			var direction = descending ? "DESC" : "ASC";

			return $" ORDER BY {key} {direction}, uid {direction}";
		}

		static void ValidateLimit (int limit)
		{
			ArgumentOutOfRangeException.ThrowIfLessThan (limit, 1);
			ArgumentOutOfRangeException.ThrowIfGreaterThan (limit, 200);
		}

		/// <summary>
		/// Reads a page in descending folder UID order.
		/// </summary>
		/// <remarks>
		/// Pass the last returned UID as the exclusive bound to continue with the next page.
		/// </remarks>
		/// <param name="beforeUid">An exclusive upper bound on the UID.</param>
		/// <param name="limit">The maximum number of rows to return, from 1 through 200.</param>
		/// <param name="mailbox">The numeric local folder identifier.</param>
		/// <returns>At most the requested number of entries below the exclusive UID bound.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested window is outside the documented bounds.
		/// </exception>
		public List<ArchiveRow> ReadPage (long beforeUid = long.MaxValue, int limit = 50, long mailbox = LocalMailbox.Inbox)
		{
			ValidateLimit (limit);

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = SelectRows + " AND uid<$before ORDER BY uid DESC LIMIT $limit";
			cmd.Parameters.AddWithValue ("$before", beforeUid);

			return ExecutePage (cmd, mailbox, limit);
		}

		/// <summary>
		/// Reads a window of entries ordered by the selected key, using the folder UID to break ties.
		/// </summary>
		/// <remarks>
		/// The offset applies to the current sort order; changes between calls can shift later pages.
		/// </remarks>
		/// <param name="mailbox">The numeric local folder identifier.</param>
		/// <param name="field">The primary sort key.</param>
		/// <param name="descending">True to return larger keys first.</param>
		/// <param name="offset">The nonnegative number of sorted rows to skip.</param>
		/// <param name="limit">The maximum number of rows to return, from 1 through 200.</param>
		/// <returns>The entries in the requested window.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The offset is negative, the limit is outside 1 through 200, or the sort field is unsupported.
		/// </exception>
		public List<ArchiveRow> ReadSortedPage (long mailbox, MailSortField field, bool descending, int offset, int limit)
		{
			ArgumentOutOfRangeException.ThrowIfNegative (offset);
			ValidateLimit (limit);

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = SelectRows + OrderBy (db, mailbox, field, descending) + " LIMIT $limit OFFSET $offset";
			cmd.Parameters.AddWithValue ("$offset", offset);

			return ExecutePage (cmd, mailbox, limit);
		}

		static List<ArchiveRow> ExecutePage (SqliteCommand cmd, long mailbox, int limit)
		{
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);
			cmd.Parameters.AddWithValue ("$limit", limit);

			using var reader = cmd.ExecuteReader ();
			var rows = new List<ArchiveRow> ();

			while (reader.Read ())
				rows.Add (ReadRow (reader));

			return rows;
		}

		/// <summary>
		/// Searches subjects, senders, and non-attachment text parts for a nonblank string, ignoring case.
		/// </summary>
		/// <remarks>
		/// When indexed headers do not match, MimeKit walks the MIME tree, skipping attachments and embedded messages.
		/// </remarks>
		/// <param name="mailbox">The numeric local folder identifier.</param>
		/// <param name="text">The case-insensitive text to match.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>All matching entries, newest archive receipt time first.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="text"/> is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <paramref name="text"/> is empty or whitespace.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		public List<ArchiveRow> Search (long mailbox, string text, CancellationToken cancellationToken)
		{
			return Search (mailbox, text, cancellationToken, MailSortField.Date, true);
		}

		/// <summary>
		/// Searches subjects, senders, and non-attachment text parts for a nonblank string, ignoring case.
		/// </summary>
		/// <remarks>
		/// Subject and sender matches do not require opening the file. Body matches examine decoded text parts rather than searching transfer-encoded bytes.
		/// </remarks>
		/// <param name="mailbox">The numeric local folder identifier.</param>
		/// <param name="text">The case-insensitive text to match.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="field">The primary sort key.</param>
		/// <param name="descending">True to return larger keys first.</param>
		/// <returns>All matching entries in the specified order.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="text"/> is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <paramref name="text"/> is empty or whitespace.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The sort field is unsupported.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		public List<ArchiveRow> Search (long mailbox, string text, CancellationToken cancellationToken, MailSortField field, bool descending)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace (text);

			return EnumerateMatches (mailbox, text, cancellationToken, field, descending, FolderFilter.All).ToList ();
		}

		/// <summary>
		/// Collects ordered folder UIDs without retaining the matching messages. Empty text selects the whole folder.
		/// </summary>
		/// <remarks>
		/// Use <see cref="ReadResultRows(long, ReadOnlySpan{long})"/> to fetch a bounded window of this snapshot without rerunning the search.
		/// </remarks>
		/// <param name="mailbox">The numeric local folder identifier.</param>
		/// <param name="text">The case-insensitive text to match.</param>
		/// <param name="field">The primary sort key.</param>
		/// <param name="descending">True to return larger keys first.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The matching UIDs at query time; entries can subsequently disappear.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The sort field is unsupported.
		/// </exception>
		public long[] GetResultUids (long mailbox, string text, MailSortField field, bool descending, CancellationToken cancellationToken)
		{
			return GetResultUids (mailbox, text, field, descending, FolderFilter.All, cancellationToken);
		}

		/// <summary>
		/// Collects ordered UIDs matching the selected folder flags and search text.
		/// </summary>
		/// <remarks>
		/// Empty text needs no MIME data. Otherwise only matching memberships are candidates for body search.
		/// </remarks>
		/// <param name="mailbox">The numeric local folder identifier.</param>
		/// <param name="text">The case-insensitive text to match, or an empty string.</param>
		/// <param name="field">The primary sort key.</param>
		/// <param name="descending">True to return larger keys first.</param>
		/// <param name="filter">The required membership state.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The matching folder-local UIDs at query time.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The sort field or filter is unsupported.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal long[] GetResultUids (long mailbox, string text, MailSortField field, bool descending, FolderFilter filter, CancellationToken cancellationToken)
		{
			if (text.Length != 0)
				return EnumerateMatches (mailbox, text, cancellationToken, field, descending, filter).Select (row => row.Uid).ToArray ();

			cancellationToken.ThrowIfCancellationRequested ();

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT uid FROM memberships JOIN emails ON email=id WHERE mailbox=$mailbox" +
				MembershipPredicate (filter) + OrderBy (db, mailbox, field, descending);
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);

			using var reader = cmd.ExecuteReader ();
			var uids = new List<long> ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				uids.Add (reader.GetInt64 (0));
			}

			return uids.ToArray ();
		}

		/// <summary>
		/// Reads the requested folder memberships, omitting missing UIDs and collapsing duplicates.
		/// </summary>
		/// <remarks>
		/// Use each row's UID to restore a saved query order. An empty window returns an empty list.
		/// </remarks>
		/// <param name="mailbox">The numeric local folder identifier.</param>
		/// <param name="uids">Up to 200 folder-local UIDs.</param>
		/// <returns>The existing rows, not necessarily in request order.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested window is outside the documented bounds.
		/// </exception>
		public List<ArchiveRow> ReadResultRows (long mailbox, ReadOnlySpan<long> uids)
		{
			return ReadResultRows (mailbox, uids, null);
		}

		/// <summary>
		/// Reads one UID batch, selecting indexed attachment names only for positive filename searches.
		/// </summary>
		/// <returns>Available folder memberships with query-specific filenames, without opening MIME bodies.</returns>
		internal List<ArchiveRow> ReadResultRows (long mailbox, ReadOnlySpan<long> uids, MailSearchHighlights? highlights)
		{
			if (uids.IsEmpty)
				return [];

			ValidateLimit (uids.Length);

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();
			var names = new string[uids.Length];

			for (int i = 0; i < uids.Length; i++)
				cmd.Parameters.AddWithValue (names[i] = "$u" + i, uids[i]);

			var select = highlights?.HasFilenameTerms == true ? SelectRowsWithNames : SelectRows;

			cmd.CommandText = select + " AND uid IN (" + string.Join (",", names) + ")";
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);

			using var reader = cmd.ExecuteReader ();
			var rows = new List<ArchiveRow> ();

			while (reader.Read ())
				rows.Add (ReadRow (reader, highlights));

			return rows;
		}

		static string MembershipPredicate (FolderFilter filter)
		{
			return filter switch {
				FolderFilter.All => string.Empty,
				FolderFilter.Unread => " AND memberships.unread=1",
				FolderFilter.Flagged => " AND memberships.flagged=1",
				_ => throw new ArgumentOutOfRangeException (nameof (filter))
			};
		}

		IEnumerable<ArchiveRow> EnumerateMatches (long mailbox, string text, CancellationToken cancellationToken, MailSortField field, bool descending, FolderFilter filter)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var normalized = text.Normalize ();
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = SelectRows + MembershipPredicate (filter) +
				SearchIndexPredicate (cmd, IndexPhrase ("{subject author body}", text)) + OrderBy (db, mailbox, field, descending);
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var row = ReadRow (reader);

				if (row.Subject.Normalize ().Contains (normalized, StringComparison.OrdinalIgnoreCase) ||
					row.Sender.Normalize ().Contains (normalized, StringComparison.OrdinalIgnoreCase) ||
					BodyContains (row.EmailId, text, cancellationToken))
					yield return row;
			}

			cancellationToken.ThrowIfCancellationRequested ();
		}

		bool BodyContains (Guid email, string text, CancellationToken cancellationToken)
		{
			using var file = OpenMessage (email);
			using var message = MimeMessage.Load (file, MimeContentStorage.Source, cancellationToken);

			return BodyContains (message, text, cancellationToken);
		}

		static bool BodyContains (MimeMessage message, string text, CancellationToken cancellationToken, BodyMatch? match = null)
		{
			foreach (var part in SearchableBodyParts (message, cancellationToken)) {
				var content = part.Text;
				int index = content.IndexOf (text, StringComparison.OrdinalIgnoreCase);

				if (index < 0)
					continue;

				if (match is { Snippet: null }) {
					// The search also matches HTML source. Never show markup for a hit in an attribute.
					if (part.IsHtml) {
						content = FieldSearchQuery.VisibleHtml (content);

						cancellationToken.ThrowIfCancellationRequested ();

						index = content.IndexOf (text, StringComparison.OrdinalIgnoreCase);
					}

					if (index >= 0)
						match.Snippet = MailSearchHighlights.Excerpt (content, index);
				}

				return true;
			}

			return false;
		}

		static IEnumerable<TextPart> SearchableBodyParts (MimeMessage message, CancellationToken cancellationToken)
		{
			using var iter = new MimeIterator (message);

			while (iter.MoveNext ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (iter.Current.IsAttachment || iter.Current is MessagePart)
					iter.SkipChildren ();
				else if (iter.Current is TextPart part)
					yield return part;
			}
		}

		/// <summary>
		/// Counts unread memberships in the local Inbox.
		/// </summary>
		/// <remarks>
		/// Other folders may have copies of the same message with different read states; those copies do not contribute.
		/// </remarks>
		/// <returns>The current unread count.</returns>
		public int InboxUnreadCount ()
		{
			return UnreadCount (LocalMailbox.Inbox);
		}

		/// <summary>
		/// Counts unread memberships in one mailbox.
		/// </summary>
		/// <remarks>
		/// Reads current database flags without opening the folder or consulting its cached counts.
		/// </remarks>
		/// <param name="mailbox">The persistent mailbox ID.</param>
		/// <returns>The number of unread memberships, or zero if none match.</returns>
		internal int UnreadCount (long mailbox)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT COUNT(*) FROM memberships WHERE mailbox=$mailbox AND unread=1";
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);

			return Convert.ToInt32 (cmd.ExecuteScalar ());
		}

		/// <summary>
		/// Marks one Inbox membership as read without changing copies in other folders.
		/// </summary>
		/// <remarks>
		/// This changes the stored equivalent of MailKit's Seen flag, without modifying the MIME file.
		/// </remarks>
		/// <param name="uid">The folder-local UID of the message.</param>
		/// <exception cref="KeyNotFoundException">
		/// The folder does not contain this UID.
		/// </exception>
		public void MarkInboxRead (long uid)
		{
			SetUnread (LocalMailbox.Inbox, uid, false);
		}

		/// <summary>
		/// Sets the read state of one membership.
		/// </summary>
		/// <remarks>
		/// Other folders referencing the same MIME file retain their own read state.
		/// </remarks>
		/// <param name="mailbox">The persistent mailbox ID.</param>
		/// <param name="uid">The folder-local message UID.</param>
		/// <param name="unread">True for unread; false for Seen.</param>
		/// <exception cref="KeyNotFoundException">
		/// This mailbox does not contain the specified UID.
		/// </exception>
		internal void SetUnread (long mailbox, long uid, bool unread)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "UPDATE memberships SET unread=$unread WHERE mailbox=$mailbox AND uid=$uid";
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);
			cmd.Parameters.AddWithValue ("$unread", unread);
			cmd.Parameters.AddWithValue ("$uid", uid);

			if (cmd.ExecuteNonQuery () != 1)
				throw new KeyNotFoundException ("Unknown local message.");
		}

		/// <summary>
		/// Sets the read state of up to 200 selected folder memberships in one SQLite statement.
		/// </summary>
		/// <remarks>
		/// UIDs identify memberships within <paramref name="mailbox"/>, not archived MIME messages.
		/// An empty selection changes nothing; duplicate UIDs count only once.
		/// </remarks>
		/// <param name="mailbox">Local folder ID; copies in other folders are unaffected.</param>
		/// <param name="uids">Folder-local UIDs. Missing or already matching entries are skipped.</param>
		/// <param name="unread">Whether the selected memberships should be unread.</param>
		/// <returns>The number of memberships whose state changed.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="uids"/> contains more than 200 entries.
		/// </exception>
		public int SetSelectionUnread (long mailbox, UniqueId[] uids, bool unread)
		{
			if (uids.Length == 0)
				return 0;

			ValidateLimit (uids.Length);
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();
			var names = new string[uids.Length];

			for (int i = 0; i < uids.Length; i++)
				cmd.Parameters.AddWithValue (names[i] = "$u" + i, (long) uids[i].Id);

			cmd.CommandText = "UPDATE memberships SET unread=$unread WHERE mailbox=$folder AND unread<>$unread AND uid IN (" + string.Join (",", names) + ")";
			cmd.Parameters.AddWithValue ("$folder", mailbox);
			cmd.Parameters.AddWithValue ("$unread", unread);
			return cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Gets the synchronization object shared by this archive's folder handles.
		/// </summary>
		/// <remarks>
		/// All folder handles from this store share the lock protecting its folder cache.
		/// </remarks>
		/// <value>The store's folder-cache lock.</value>
		public override object SyncRoot { get { return folderCache; } }

		/// <summary>
		/// Gets the protocol name used for archive sessions.
		/// </summary>
		/// <remarks>
		/// The local session identifies itself as local rather than IMAP or POP3.
		/// </remarks>
		/// <value>The string <c>local</c>.</value>
		protected override string Protocol { get { return "local"; } }

		/// <summary>
		/// Gets whether a local session has been started and not disconnected.
		/// </summary>
		/// <remarks>
		/// Tracks the lifetime of the local MailKit session, not a database or network connection.
		/// </remarks>
		/// <value>True while the local session is active.</value>
		public override bool IsConnected { get { return connected; } }

		/// <summary>
		/// Gets whether the archive session is authenticated.
		/// </summary>
		/// <remarks>
		/// A connected local session needs no separate authentication step.
		/// </remarks>
		/// <value>True while connected; false after disconnection.</value>
		public override bool IsAuthenticated { get { return connected; } }

		/// <summary>
		/// Gets whether the store uses a secure transport.
		/// </summary>
		/// <remarks>
		/// The local session does not negotiate a secure transport.
		/// </remarks>
		/// <value>Always false for this local store.</value>
		public override bool IsSecure { get { return false; } }

		/// <summary>
		/// Gets whether the session transport is encrypted.
		/// </summary>
		/// <remarks>
		/// There is no transport encryption to report for a local archive session.
		/// </remarks>
		/// <value>Always false; no network transport is used.</value>
		public override bool IsEncrypted { get { return false; } }

		/// <summary>
		/// Gets whether the session transport is signed.
		/// </summary>
		/// <remarks>
		/// No signed transport is established for local archive access.
		/// </remarks>
		/// <value>Always false; no network transport is used.</value>
		public override bool IsSigned { get { return false; } }

		/// <summary>
		/// Gets the TLS cipher suite negotiated by the session.
		/// </summary>
		/// <remarks>
		/// No TLS handshake occurs, so there is no negotiated cipher suite.
		/// </remarks>
		/// <value>Always null for local archive access.</value>
		public override TlsCipherSuite? SslCipherSuite { get { return null; } }

		/// <summary>
		/// Gets the TLS protocol used by the session.
		/// </summary>
		/// <remarks>
		/// Returns None because local archive access does not use TLS.
		/// </remarks>
		/// <value>Always <see cref="SslProtocols.None"/>.</value>
		public override SslProtocols SslProtocol { get { return SslProtocols.None; } }

		/// <summary>
		/// Gets or sets the MailKit timeout setting in milliseconds.
		/// </summary>
		/// <remarks>
		/// Retained for MailKit compatibility; this value does not set an archive I/O deadline.
		/// </remarks>
		/// <value>The stored timeout setting.</value>
		public override int Timeout { get; set; }

		/// <summary>
		/// Gets the mechanism names advertised for authentication.
		/// </summary>
		/// <remarks>
		/// Initially empty because connecting to the archive requires no SASL mechanism.
		/// </remarks>
		/// <value>The store's initially empty set of SASL mechanism names.</value>
		public override HashSet<string> AuthenticationMechanisms { get; } = new HashSet<string> ();

		/// <summary>
		/// Gets the threading algorithms advertised by the local store.
		/// </summary>
		/// <remarks>
		/// Initially empty; local MailKit folders do not implement server-side threading.
		/// </remarks>
		/// <value>The store's initially empty set of threading algorithms.</value>
		public override HashSet<ThreadingAlgorithm> ThreadingAlgorithms { get; } = new HashSet<ThreadingAlgorithm> ();

		/// <summary>
		/// Gets whether archive folders support MailKit quota operations.
		/// </summary>
		/// <remarks>
		/// The archive does not track or enforce MailKit folder quotas.
		/// </remarks>
		/// <value>Always false.</value>
		public override bool SupportsQuotas { get { return false; } }

		/// <summary>
		/// Gets the archive's personal folder namespaces.
		/// </summary>
		/// <remarks>
		/// The archive exposes its top-level folders beneath the empty path with a slash separator.
		/// </remarks>
		/// <value>The collection initially containing the empty root namespace.</value>
		public override FolderNamespaceCollection PersonalNamespaces { get; } = new FolderNamespaceCollection () { new FolderNamespace ('/', "") };

		/// <summary>
		/// Gets the archive's other-user namespace collection.
		/// </summary>
		/// <remarks>
		/// The archive does not provide namespaces belonging to other users.
		/// </remarks>
		/// <value>An initially empty namespace collection.</value>
		public override FolderNamespaceCollection OtherNamespaces { get; } = new FolderNamespaceCollection ();

		/// <summary>
		/// Gets the archive's shared namespace collection.
		/// </summary>
		/// <remarks>
		/// The archive does not provide shared namespaces.
		/// </remarks>
		/// <value>An initially empty namespace collection.</value>
		public override FolderNamespaceCollection SharedNamespaces { get; } = new FolderNamespaceCollection ();

		/// <summary>
		/// Checks whether a MailKit operation may use this local session.
		/// </summary>
		/// <remarks>
		/// Tests disposal and cancellation before checking the connection flag. No network or database I/O is performed.
		/// </remarks>
		/// <param name="cancellationToken">A token checked before inspecting connection state.</param>
		/// <exception cref="ObjectDisposedException">
		/// The archive store has been disposed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		internal void RequireSession (CancellationToken cancellationToken)
		{
			ObjectDisposedException.ThrowIf (disposed, this);
			cancellationToken.ThrowIfCancellationRequested ();

			if (!connected)
				throw new ServiceNotConnectedException ("Connect the local store first.");
		}

		/// <summary>
		/// Starts a MailKit session for this local archive.
		/// </summary>
		/// <remarks>
		/// Starts a local session that is already authenticated. No network connection or TLS negotiation takes place; a supplied transport remains owned by the caller.
		/// </remarks>
		/// <param name="host">The nonempty host label used in session notifications; it is not contacted.</param>
		/// <param name="port">A port label from 0 through 65535, used in session notifications.</param>
		/// <param name="options">The requested transport security; ignored for the local session.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="host"/> is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The host label is empty.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The port is outside the range 0 through 65535.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The archive session is already connected.
		/// </exception>
		public override void Connect (string host, int port = 0, SecureSocketOptions options = SecureSocketOptions.Auto,
			CancellationToken cancellationToken = default)
		{
			ObjectDisposedException.ThrowIf (disposed, this);
			ArgumentException.ThrowIfNullOrEmpty (host);

			cancellationToken.ThrowIfCancellationRequested ();

			if ((uint) port > 65535)
				throw new ArgumentOutOfRangeException (nameof (port));

			if (connected)
				throw new InvalidOperationException ("The local store is already connected.");

			sessionHost = host;
			sessionPort = port;
			connected = true;
			OnConnected (host, port, SecureSocketOptions.None);
			OnAuthenticated ("Local archive; no credentials required.");
		}

		/// <summary>
		/// Starts a MailKit session for this local archive.
		/// </summary>
		/// <remarks>
		/// Starts a local session that is already authenticated. No network connection or TLS negotiation takes place; a supplied transport remains owned by the caller.
		/// </remarks>
		/// <param name="socket">A non-null caller-owned socket; no archive traffic passes through it.</param>
		/// <param name="host">The nonempty host label used in session notifications; it is not contacted.</param>
		/// <param name="port">A port label from 0 through 65535, used in session notifications.</param>
		/// <param name="options">The requested transport security; ignored for the local session.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="host"/> or <paramref name="socket"/> is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The host label is empty.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The port is outside the range 0 through 65535.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The archive session is already connected.
		/// </exception>
		public override void Connect (Socket socket, string host, int port = 0, SecureSocketOptions options = SecureSocketOptions.Auto,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (socket);

			Connect (host, port, options, cancellationToken);
		}

		/// <summary>
		/// Starts a MailKit session for this local archive.
		/// </summary>
		/// <remarks>
		/// Starts a local session that is already authenticated. No network connection or TLS negotiation takes place; a supplied transport remains owned by the caller.
		/// </remarks>
		/// <param name="stream">A non-null caller-owned stream; it is not read or written.</param>
		/// <param name="host">The nonempty host label used in session notifications; it is not contacted.</param>
		/// <param name="port">A port label from 0 through 65535, used in session notifications.</param>
		/// <param name="options">The requested transport security; ignored for the local session.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="host"/> or <paramref name="stream"/> is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The host label is empty.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The port is outside the range 0 through 65535.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The archive session is already connected.
		/// </exception>
		public override void Connect (Stream stream, string host, int port = 0, SecureSocketOptions options = SecureSocketOptions.Auto,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (stream);

			Connect (host, port, options, cancellationToken);
		}

		/// <summary>
		/// Verifies that the archive session is active without performing a credential exchange.
		/// </summary>
		/// <remarks>
		/// Requires a connected store but does not inspect credentials, unlock the archive, or raise a second authentication event.
		/// </remarks>
		/// <param name="encoding">The supplied credentials encoding; required but not used locally.</param>
		/// <param name="credentials">The supplied credentials; required but not used to authenticate.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="encoding"/> or <paramref name="credentials"/> is null.
		/// </exception>
		public override void Authenticate (Encoding encoding, ICredentials credentials, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (encoding);
			ArgumentNullException.ThrowIfNull (credentials);

			RequireSession (cancellationToken);
		}

		/// <summary>
		/// Verifies that the archive session is active without performing a credential exchange.
		/// </summary>
		/// <remarks>
		/// Requires a connected store but does not inspect credentials, unlock the archive, or raise a second authentication event.
		/// </remarks>
		/// <param name="mechanism">The supplied SASL mechanism; required but not run locally.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="mechanism"/> is null.
		/// </exception>
		public override void Authenticate (SaslMechanism mechanism, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (mechanism);

			RequireSession (cancellationToken);
		}

		/// <summary>
		/// Checks that the local archive session is usable.
		/// </summary>
		/// <remarks>
		/// Checks cancellation and local session state without querying SQLite or sending a command.
		/// </remarks>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		public override void NoOp (CancellationToken cancellationToken = default)
		{
			RequireSession (cancellationToken);
		}

		/// <summary>
		/// Ends the current archive session and closes its open folders.
		/// </summary>
		/// <remarks>
		/// Closes open local folders. It does not delete the archive.
		/// </remarks>
		/// <param name="quit">Ignored; there is no remote session to notify.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		public override void Disconnect (bool quit, CancellationToken cancellationToken = default)
		{
			ObjectDisposedException.ThrowIf (disposed, this);

			cancellationToken.ThrowIfCancellationRequested ();

			if (!connected)
				return;

			connected = false;
			LocalFolder[] folders;

			lock (folderCache)
				folders = folderCache.Values.ToArray ();

			foreach (var folder in folders)
				folder.EndSession ();

			OnDisconnected (sessionHost, sessionPort, SecureSocketOptions.None, true);
		}

		/// <summary>
		/// Releases the store and prevents further use of its session.
		/// </summary>
		/// <remarks>
		/// Disposing a connected store ends the local session without deleting archived messages.
		/// </remarks>
		/// <param name="disposing">True to disconnect an active session and release managed resources.</param>
		protected override void Dispose (bool disposing)
		{
			try {
				if (disposing && !disposed && connected)
					Disconnect (false);
			} finally {
				disposed = true;
				base.Dispose (disposing);
			}
		}

		/// <summary>
		/// Resolves the personal namespace to its local root folder.
		/// </summary>
		/// <remarks>
		/// Only the empty, slash-delimited personal namespace maps to the synthetic archive root.
		/// </remarks>
		/// <param name="namespace">The empty-path personal namespace with a slash separator.</param>
		/// <returns>The synthetic archive namespace root.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The namespace is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The requested path or namespace does not exist in this archive.
		/// </exception>
		public override IMailFolder GetFolder (FolderNamespace @namespace)
		{
			ArgumentNullException.ThrowIfNull (@namespace);

			RequireSession (default);

			if (@namespace.Path != "" || @namespace.DirectorySeparator != '/')
				throw new FolderNotFoundException (@namespace.Path);

			return namespaceRoot;
		}

		/// <summary>
		/// Looks up a folder by its special-use role.
		/// </summary>
		/// <remarks>
		/// Resolves Archive, Junk, Trash, Drafts and Sent; other special uses have no local mapping.
		/// </remarks>
		/// <param name="folder">The special-use role to look up.</param>
		/// <returns>The mapped local folder, or null for a role without a mapping.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The local folder mapped by name does not exist.
		/// </exception>
		public override IMailFolder? GetFolder (SpecialFolder folder)
		{
			RequireSession (default);

			switch (folder) {
			case SpecialFolder.Archive:
				return GetFolder (LocalMailbox.ArchiveName);
			case SpecialFolder.Junk:
				return GetFolder (LocalMailbox.JunkName);
			case SpecialFolder.Trash:
				return GetFolder (LocalMailbox.TrashName);
			case SpecialFolder.Drafts:
				return GetFolder (LocalMailbox.Drafts);
			case SpecialFolder.Sent:
				return GetFolder (LocalMailbox.Sent);
			default:
				return null;
			}
		}

		/// <summary>
		/// Resolves a full archive path to a folder handle.
		/// </summary>
		/// <remarks>
		/// An empty path selects the namespace root. Other paths match escaped full names without regard to case.
		/// </remarks>
		/// <param name="path">The escaped full folder name, or an empty string for the namespace root.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The matching folder, or the namespace root for an empty path.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The path is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The requested path or namespace does not exist in this archive.
		/// </exception>
		public override IMailFolder GetFolder (string path, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (path);

			RequireSession (cancellationToken);

			if (path.Length == 0)
				return namespaceRoot;

			return GetFolders ().FirstOrDefault (f => f.FullName.Equals (path, StringComparison.OrdinalIgnoreCase))
				?? throw new FolderNotFoundException (path);
		}

		/// <summary>
		/// Enumerates the stored folders in the personal namespace.
		/// </summary>
		/// <remarks>
		/// Lists folders throughout the personal namespace, refreshing their status when requested. All local message folders are subscribed.
		/// </remarks>
		/// <param name="namespace">The empty-path personal namespace with a slash separator.</param>
		/// <param name="items">The status fields to refresh.</param>
		/// <param name="subscribedOnly">Whether to limit the list to subscribed folders; all local message folders are subscribed.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The folder handles in the archive, excluding the namespace root.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The namespace is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The requested path or namespace does not exist in this archive.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The requested folder status is not supported.
		/// </exception>
		public override IList<IMailFolder> GetFolders (FolderNamespace @namespace, StatusItems items = StatusItems.None,
			bool subscribedOnly = false, CancellationToken cancellationToken = default)
		{
			RequireSession (cancellationToken);

			GetFolder (@namespace);

			var result = new List<IMailFolder> ();

			foreach (var folder in GetFolders ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (items != StatusItems.None)
					folder.Status (items, cancellationToken);

				result.Add (folder);
			}

			return result;
		}
	}
}
