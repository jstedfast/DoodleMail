// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Stores one account's confirmed remote mail and pending edits separately from the local archive and the legacy IMAP cache.
	/// </summary>
	/// <remarks>
	/// Logical messages and their individual mailbox occurrences have different stable keys.
	/// SQLite row numbers are private to this replica. A new database gets a new identity even
	/// if it is populated from the same account and reaches the same revision. Do not replace
	/// this database while it contains pending edits: the server cannot reconstruct local intent.
	/// </remarks>
	public sealed partial class OfflineMailStore
	{
		/// <summary>
		/// Determines which mailbox occurrences represent the same logical message in this replica.
		/// </summary>
		/// <remarks>
		/// This describes identity and shared state, not the service provider or transport protocol.
		/// The first inventory binds the replica to a model. Its numeric value is stored in
		/// <c>replica.identity_model</c>; do not renumber it. SQL NULL means the replica is not yet bound.
		/// </remarks>
		enum MessageIdentityModel
		{
			/// <summary>
			/// Each IMAP message is identified by its mailbox, UIDVALIDITY and UID. Copies have
			/// independent flags even when their MIME Message-Id or IMAP EMAILID matches.
			/// </summary>
			ImapMessage = 0,

			/// <summary>
			/// Occurrences with the same account-wide X-GM-MSGID share one message, its labels,
			/// read state and star. Each occurrence retains its own mailbox-qualified UID and MODSEQ.
			/// </summary>
			GmailMessage = 1
		}

		const int ApplicationId = 0x444D5250; // DMRP
		const int SchemaVersion = 1;
		readonly string connectionString;
		readonly Guid accountId;
		readonly Guid incarnation;

		/// <summary>
		/// Gets the stable local account identity verified when this replica was opened.
		/// </summary>
		public Guid AccountId => accountId;

		/// <summary>
		/// Opens or creates the account's replica.db without opening or converting any existing account.db.
		/// </summary>
		/// <param name="directory">The private storage directory for one account.</param>
		/// <param name="accountId">The stable local account identity, not a login or address.</param>
		/// <exception cref="InvalidDataException">
		/// The database is unrecognized or belongs to a different account.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The database uses an unsupported replica schema.
		/// </exception>
		public OfflineMailStore (string directory, Guid accountId)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (accountId, Guid.Empty);

			this.accountId = accountId;

			string path = Path.Combine (Directory.CreateDirectory (directory).FullName, "replica.db");
			var builder = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = true };
			using var db = new SqliteConnection (builder.ToString ());

			db.Open ();
			db.CreateCollation ("IMAP_TEXT", StringComparer.OrdinalIgnoreCase.Compare);

			using (var tx = db.BeginTransaction ()) {
				using var cmd = Command (tx, "PRAGMA application_id");
				long application = (long) cmd.ExecuteScalar ()!;

				cmd.CommandText = "PRAGMA user_version";
				long version = (long) cmd.ExecuteScalar ()!;

				if (application == 0 && version == 0) {
					cmd.CommandText = "SELECT 1 FROM sqlite_schema LIMIT 1";

					if (cmd.ExecuteScalar () != null)
						throw new InvalidDataException ("Cannot initialize a nonempty database as a mail replica.");

					CreateReplica (cmd, accountId);
				} else if (application != ApplicationId) {
					throw new InvalidDataException ("Unrecognized mail replica database.");
				} else if (version != SchemaVersion) {
					throw new NotSupportedException ($"Unsupported mail replica version {version}.");
				} else {
					// Earlier prototypes also used version 1 but lacked the search and ordering projections.
					cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('imap_envelope_search','imap_references','imap_order')";

					if ((long) cmd.ExecuteScalar ()! != 3)
						throw new InvalidDataException ("Unrecognized mail replica schema; preserve the directory for recovery.");
				}

				cmd.CommandText = "SELECT incarnation FROM replica WHERE account=$account";
				cmd.Parameters.Clear ();
				cmd.Parameters.AddWithValue ("$account", accountId);

				if (cmd.ExecuteScalar () is not string value)
					throw new InvalidDataException ("The mail replica does not belong to this account.");

				incarnation = Guid.Parse (value);

				// Older replicas have no filing metadata. Populate it on the next inventory,
				// without guessing capabilities or changing any previously queued operations.
				cmd.CommandText = """
					CREATE TABLE IF NOT EXISTS imap_filing_support (
						folder INTEGER PRIMARY KEY REFERENCES imap_folders ON DELETE CASCADE,
						attributes INTEGER NOT NULL,uidplus INTEGER NOT NULL,move INTEGER NOT NULL);
					CREATE TABLE IF NOT EXISTS imap_hierarchy (
						folder INTEGER PRIMARY KEY REFERENCES imap_folders ON DELETE CASCADE,
						separator INTEGER NOT NULL,attributes INTEGER NOT NULL,unread INTEGER,observed_revision INTEGER);
					CREATE TABLE IF NOT EXISTS imap_listing (
						incarnation TEXT PRIMARY KEY NOT NULL);
					""";
				cmd.ExecuteNonQuery ();
				tx.Commit ();
			}

			using var wal = db.CreateCommand ();

			wal.CommandText = "PRAGMA journal_mode=WAL";

			if (wal.ExecuteScalar () is not "wal")
				throw new InvalidOperationException ("The mail replica requires SQLite WAL mode.");

			builder.Mode = SqliteOpenMode.ReadWrite;
			connectionString = builder.ToString ();
		}

		static void CreateReplica (SqliteCommand cmd, Guid accountId)
		{
			cmd.CommandText = $"""
				PRAGMA application_id={ApplicationId};
				PRAGMA user_version={SchemaVersion};
				CREATE TABLE replica (
					account TEXT PRIMARY KEY NOT NULL, incarnation TEXT NOT NULL, revision INTEGER NOT NULL,
					content_revision INTEGER NOT NULL DEFAULT 0,
					identity_model INTEGER, last_inventory INTEGER NOT NULL DEFAULT 0,
					download_days INTEGER NOT NULL DEFAULT 0, download_level INTEGER NOT NULL DEFAULT 0,
					download_attachments INTEGER NOT NULL DEFAULT 0);
				INSERT INTO replica(account,incarnation,revision) VALUES ($account,$incarnation,0);
				CREATE TABLE messages (
					id INTEGER PRIMARY KEY, stable TEXT NOT NULL UNIQUE, subject TEXT, mime_id TEXT,
					parent TEXT, refs TEXT, email_id TEXT, thread_id TEXT, attached INTEGER NOT NULL,
					size INTEGER NOT NULL CHECK(size>=0), body_parts INTEGER, opaque INTEGER NOT NULL DEFAULT 0,
					sent_day INTEGER, list_id TEXT COLLATE NOCASE, filenames TEXT, protection TEXT NOT NULL,
					sender TEXT COLLATE IMAP_TEXT NOT NULL, recipient TEXT COLLATE IMAP_TEXT NOT NULL,
					sort_subject TEXT COLLATE IMAP_TEXT NOT NULL, importance INTEGER NOT NULL);
				CREATE INDEX by_list ON messages(list_id) WHERE list_id IS NOT NULL;
				CREATE INDEX by_mime_id ON messages(mime_id COLLATE NOCASE) WHERE mime_id IS NOT NULL;
				CREATE INDEX by_parent ON messages(parent COLLATE NOCASE) WHERE parent IS NOT NULL;
				CREATE INDEX by_sent_day ON messages(sent_day) WHERE sent_day IS NOT NULL;
				CREATE TABLE imap_references (
					identifier TEXT COLLATE NOCASE NOT NULL, message INTEGER NOT NULL REFERENCES messages ON DELETE CASCADE,
					ordinal INTEGER NOT NULL, PRIMARY KEY(identifier,message,ordinal)) WITHOUT ROWID;
				CREATE VIRTUAL TABLE imap_envelope_search USING fts5(subject,author,recipients,filenames,
					tokenize='trigram case_sensitive 1',content='',contentless_delete=1);
				CREATE TRIGGER delete_envelope_search AFTER DELETE ON messages BEGIN
					DELETE FROM imap_envelope_search WHERE rowid=OLD.id;
				END;
				CREATE TABLE header_sets (id INTEGER PRIMARY KEY, names TEXT NOT NULL UNIQUE);
				CREATE TABLE message_summaries (
					message INTEGER PRIMARY KEY REFERENCES messages, envelope TEXT NOT NULL, structure TEXT NOT NULL,
					header_set INTEGER NOT NULL REFERENCES header_sets, headers BLOB NOT NULL, preview TEXT);

				-- The empty section is the byte-exact original. Other sections contain
				-- transfer-encoded BODY octets, never decoded BINARY or preview bytes.
				CREATE TABLE mime_sections (
					id INTEGER PRIMARY KEY, message INTEGER NOT NULL REFERENCES messages, section TEXT NOT NULL,
					kind INTEGER NOT NULL, media_type TEXT, expected INTEGER NOT NULL CHECK(expected>=0),
					available INTEGER CHECK(available BETWEEN 0 AND expected),
					complete INTEGER AS (available IS NOT NULL AND available=expected),
					retained INTEGER NOT NULL DEFAULT 0, last_used INTEGER, generation INTEGER NOT NULL DEFAULT 0,
					text_version INTEGER NOT NULL DEFAULT 0, decoded INTEGER,
					UNIQUE(message,section), CHECK((section='')=(kind={(int) ImapSectionKind.Original})));
				CREATE INDEX downloaded_sections ON mime_sections(message) WHERE available IS NOT NULL;
				CREATE TABLE mime_chunks (
					section INTEGER NOT NULL REFERENCES mime_sections, position INTEGER NOT NULL, data BLOB NOT NULL,
					UNIQUE(section,position));
				CREATE INDEX pending_body_text ON mime_sections(text_version,id)
					WHERE complete AND kind IN ({(int) ImapSectionKind.Original},{(int) ImapSectionKind.BodyText});
				CREATE VIRTUAL TABLE imap_body_search USING fts5(body,tokenize='trigram case_sensitive 1',content='',contentless_delete=1);
				CREATE TRIGGER content_changed AFTER UPDATE OF available ON mime_sections BEGIN
					UPDATE replica SET content_revision=content_revision+1;
				END;
				CREATE TRIGGER invalidate_body_text AFTER UPDATE OF generation ON mime_sections WHEN OLD.text_version<>0 BEGIN
					DELETE FROM imap_body_search WHERE rowid=OLD.id;
					UPDATE mime_sections SET text_version=0,decoded=NULL WHERE id=OLD.id;
				END;
				CREATE TABLE imap_content_pins (message INTEGER PRIMARY KEY REFERENCES messages);
				CREATE TABLE imap_folders (
					id INTEGER PRIMARY KEY, stable TEXT NOT NULL UNIQUE, name TEXT NOT NULL UNIQUE,
					mailbox_id TEXT, validity INTEGER NOT NULL, complete INTEGER NOT NULL, gmail_label TEXT,
					drafts INTEGER NOT NULL DEFAULT 0, download_days INTEGER, download_level INTEGER, download_attachments INTEGER,
					highest_modseq TEXT, uidnext INTEGER, synchronized_count INTEGER, repeated INTEGER NOT NULL DEFAULT 0);
				CREATE VIEW imap_download_folders AS
					SELECT f.*,coalesce(f.download_days,r.download_days) AS days,
						coalesce(f.download_level,r.download_level) AS level,
						coalesce(f.download_attachments,r.download_attachments) AS attachments
					FROM imap_folders f CROSS JOIN replica r;
				CREATE TABLE imap_members (
					id INTEGER PRIMARY KEY AUTOINCREMENT, stable TEXT NOT NULL UNIQUE, folder INTEGER NOT NULL REFERENCES imap_folders,
					validity INTEGER NOT NULL, uid INTEGER NOT NULL, message INTEGER NOT NULL REFERENCES messages,
					received INTEGER NOT NULL, flags INTEGER NOT NULL, modseq TEXT, retired INTEGER NOT NULL DEFAULT 0,
					UNIQUE(folder,validity,uid));
				CREATE INDEX by_message ON imap_members(message);
				CREATE INDEX by_arrival ON imap_members(folder,validity,received DESC,uid,message) WHERE retired=0;

				-- Cover a mailbox order without widening the mutable flags rows. A new Gmail
				-- placement can reuse the immutable keys even when it fetched no envelope.
				CREATE TABLE imap_order (
					member INTEGER PRIMARY KEY REFERENCES imap_members ON DELETE CASCADE,
					folder INTEGER NOT NULL, validity INTEGER NOT NULL, uid INTEGER NOT NULL,
					sender TEXT COLLATE IMAP_TEXT NOT NULL, recipient TEXT COLLATE IMAP_TEXT NOT NULL,
					sort_subject TEXT COLLATE IMAP_TEXT NOT NULL, size INTEGER NOT NULL, importance INTEGER NOT NULL);
				CREATE INDEX by_sender ON imap_order(folder,validity,sender,uid);
				CREATE INDEX by_recipient ON imap_order(folder,validity,recipient,uid);
				CREATE INDEX by_subject ON imap_order(folder,validity,sort_subject,uid);
				CREATE INDEX by_size ON imap_order(folder,validity,size,uid);
				CREATE INDEX by_importance ON imap_order(folder,validity,importance,uid);
				CREATE TRIGGER order_member AFTER INSERT ON imap_members WHEN NEW.retired=0 BEGIN
					INSERT INTO imap_order(member,folder,validity,uid,sender,recipient,sort_subject,size,importance)
					SELECT NEW.id,NEW.folder,NEW.validity,NEW.uid,sender,recipient,sort_subject,size,importance
					FROM messages WHERE id=NEW.message;
				END;
				CREATE TRIGGER retire_order AFTER UPDATE OF retired ON imap_members WHEN NEW.retired=1 BEGIN
					DELETE FROM imap_order WHERE member=NEW.id;
				END;
				-- Most Gmail mailboxes also have one UID per message. Once a duplicate is
				-- observed, keep grouping that generation even if a duplicate is later retired.
				CREATE TRIGGER repeated_member AFTER INSERT ON imap_members WHEN EXISTS (
					SELECT 1 FROM imap_members p INDEXED BY by_message WHERE p.message=NEW.message AND p.id<>NEW.id
						AND p.folder=NEW.folder AND p.validity=NEW.validity AND p.retired=0) BEGIN
					UPDATE imap_folders SET repeated=1 WHERE id=NEW.folder AND repeated=0;
				END;
				CREATE TRIGGER reset_order AFTER UPDATE OF validity ON imap_folders WHEN NEW.validity<>OLD.validity BEGIN
					DELETE FROM imap_order WHERE folder=OLD.id AND validity=OLD.validity;
					UPDATE imap_folders SET repeated=0 WHERE id=NEW.id;
				END;
				CREATE TABLE imap_keywords (
					member INTEGER NOT NULL REFERENCES imap_members, name TEXT COLLATE NOCASE NOT NULL,
					PRIMARY KEY(member,name)) WITHOUT ROWID;
				CREATE INDEX by_keyword ON imap_keywords(name,member);
				CREATE TABLE gmail (
					message INTEGER PRIMARY KEY REFERENCES messages, remote TEXT NOT NULL UNIQUE,
					thread TEXT NOT NULL, flags INTEGER NOT NULL);
				CREATE TABLE gmail_labels (
					message INTEGER NOT NULL REFERENCES gmail, name TEXT NOT NULL,
					PRIMARY KEY(message,name)) WITHOUT ROWID;
				CREATE INDEX by_label ON gmail_labels(name,message);

				-- Gmail filing is a patch on one logical message. Neither the destination
				-- label nor a successful STORE identifies a destination mailbox UID.
				CREATE TABLE gmail_filings (
					id INTEGER PRIMARY KEY, operation TEXT NOT NULL, edit TEXT NOT NULL UNIQUE,
					message INTEGER NOT NULL REFERENCES gmail, source INTEGER NOT NULL REFERENCES imap_members,
					action INTEGER NOT NULL, destination INTEGER REFERENCES imap_folders, validity INTEGER,
					add_label TEXT, remove_label TEXT, added INTEGER, removed INTEGER,
					result INTEGER REFERENCES imap_members, discarded INTEGER NOT NULL DEFAULT 0,
					UNIQUE(operation,message));

				-- Keep the per-source receipt after dequeue. A COPYUID reserves the result key;
				-- it does not by itself prove that the destination is usable or the source gone.
				CREATE TABLE imap_filings (
					id INTEGER PRIMARY KEY, operation TEXT NOT NULL, edit TEXT NOT NULL UNIQUE,
					source INTEGER NOT NULL REFERENCES imap_members, destination INTEGER NOT NULL REFERENCES imap_folders,
					validity INTEGER NOT NULL, move INTEGER NOT NULL, result TEXT NOT NULL UNIQUE,
					acknowledged INTEGER, uid INTEGER, removed INTEGER, delivered INTEGER NOT NULL DEFAULT 0,
					discarded INTEGER NOT NULL DEFAULT 0, UNIQUE(operation,source), UNIQUE(destination,validity,uid));

				-- The original membership survives expunge and UIDVALIDITY resets. A dependent
				-- flag has no member until its producer binds the destination in the same commit.
				CREATE TABLE imap_edits (
					id INTEGER PRIMARY KEY, stable TEXT NOT NULL UNIQUE, member INTEGER REFERENCES imap_members,
					filing TEXT REFERENCES imap_filings(edit),
					shared INTEGER REFERENCES gmail, expected TEXT, flag INTEGER NOT NULL, label TEXT,
					present INTEGER NOT NULL, original INTEGER, state INTEGER NOT NULL, problem TEXT,
					removal INTEGER NOT NULL DEFAULT 0, last_attempt INTEGER NOT NULL DEFAULT 0,
					CHECK ((filing IS NULL AND member IS NOT NULL AND
						((label IS NULL AND (flag<>0 OR removal={(int) ImapRemovalStep.Expunge}))
						OR (shared IS NOT NULL AND label IS NOT NULL AND flag=0)))
						OR (filing IS NOT NULL AND shared IS NULL AND label IS NULL AND
							((stable=filing AND member IS NOT NULL AND (flag=0 OR removal={(int) ImapRemovalStep.MarkDeleted}))
							OR (stable<>filing AND member IS NULL AND flag<>0)))));
				CREATE INDEX edits_by_member ON imap_edits(member);
				CREATE INDEX edits_by_owner ON imap_edits(shared,label);
				CREATE INDEX edits_by_filing ON imap_edits(filing) WHERE filing IS NOT NULL;
				CREATE INDEX edits_by_attempt ON imap_edits(last_attempt,id);

				-- Journal state, not the projected folder list, pins both sides of pending filings.
				CREATE VIEW imap_pinned_messages AS
					SELECT message FROM imap_content_pins
					UNION SELECT p.message FROM imap_edits e JOIN imap_members p ON p.id=e.member
					UNION SELECT shared FROM imap_edits WHERE shared IS NOT NULL
					UNION SELECT p.message FROM imap_edits e JOIN imap_filings i ON i.edit=e.filing
						JOIN imap_members p ON p.id=i.source
					UNION SELECT p.message FROM imap_edits e JOIN imap_filings i ON i.edit=e.filing
						JOIN imap_members p ON p.stable=i.result;

				-- An earlier edit owns its occurrence and, for shared Gmail edits, the logical
				-- message. An inventoried COPYUID is not actionable until its producer completes.
				CREATE VIEW ready_imap_edits AS
					SELECT e.*,f.stable AS folder_key,b.id IS NOT NULL AS gmail_filing
					FROM imap_edits e
					JOIN imap_members p ON p.id=e.member JOIN imap_folders f ON f.id=p.folder
					LEFT JOIN gmail_filings b ON b.edit=e.stable
					WHERE e.state<>{(int) ImapEditState.Conflict}
						AND (f.complete OR (e.state={(int) ImapEditState.Uncertain} AND e.removal<>{(int) ImapRemovalStep.MarkDeleted}
							AND (e.filing IS NOT NULL OR b.id IS NOT NULL OR e.removal<>0)))
						AND (b.destination IS NULL OR e.state={(int) ImapEditState.Uncertain}
							OR (SELECT complete FROM imap_folders WHERE id=b.destination))
						AND NOT (e.shared IS NOT NULL AND e.state={(int) ImapEditState.Queued} AND (p.retired OR p.validity<>f.validity))
						AND NOT EXISTS (SELECT 1 FROM imap_edits earlier WHERE earlier.member=e.member AND earlier.id<e.id)
						AND NOT EXISTS (SELECT 1 FROM imap_edits earlier WHERE earlier.shared=e.shared AND earlier.id<e.id)
						AND NOT EXISTS (SELECT 1 FROM imap_filings i JOIN imap_edits producer ON producer.stable=i.edit
							WHERE i.result=p.stable)
						AND NOT EXISTS (SELECT 1 FROM imap_filings i JOIN imap_folders d ON d.id=i.destination
							WHERE i.edit=e.stable AND e.state={(int) ImapEditState.Queued} AND e.removal=0 AND NOT d.complete);

				-- A move projects only its active delta. The destination becomes confirmed
				-- in the same commit that starts projecting removal of the source label.
				CREATE VIEW effective_gmail_labels AS
					SELECT message,name FROM gmail_labels l WHERE NOT EXISTS (
						SELECT 1 FROM imap_edits WHERE shared=l.message AND label=l.name AND state<>{(int) ImapEditState.Conflict})
					UNION ALL
					SELECT shared,label FROM imap_edits e WHERE label IS NOT NULL AND present=1 AND state<>{(int) ImapEditState.Conflict}
						AND NOT EXISTS (SELECT 1 FROM imap_edits n WHERE n.shared=e.shared AND n.label=e.label AND n.id>e.id
							AND n.state<>{(int) ImapEditState.Conflict});
				""";
			cmd.Parameters.AddWithValue ("$account", accountId);
			cmd.Parameters.AddWithValue ("$incarnation", Guid.NewGuid ());
			cmd.ExecuteNonQuery ();
		}

		SqliteConnection Open ()
		{
			var db = new SqliteConnection (connectionString);

			try {
				db.Open ();
				db.CreateCollation ("IMAP_TEXT", StringComparer.OrdinalIgnoreCase.Compare);

				using var cmd = db.CreateCommand ();

				// Let SQLite retry short lock conflicts before Microsoft.Data.Sqlite sleeps for
				// 150 ms. Even setting synchronous can race the last connection's WAL checkpoint.
				cmd.CommandText = "PRAGMA busy_timeout=100; PRAGMA synchronous=FULL";
				cmd.ExecuteNonQuery ();
				return db;
			} catch {
				db.Dispose ();
				throw;
			}
		}

		void AdvanceRevision (SqliteTransaction tx, long revision, bool inventory = false, long? contentRevision = null)
		{
			using var advance = Command (tx, """
				UPDATE replica SET revision=revision+1,last_inventory=CASE WHEN $inventory THEN revision+1 ELSE last_inventory END
				WHERE incarnation=$incarnation AND revision=$revision AND ($content IS NULL OR content_revision=$content)
				""");

			advance.Parameters.AddWithValue ("$inventory", inventory);
			advance.Parameters.AddWithValue ("$incarnation", incarnation);
			advance.Parameters.AddWithValue ("$revision", revision);
			advance.Parameters.AddWithValue ("$content", (object?) contentRevision ?? DBNull.Value);

			if (advance.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The mail replica changed since the requested snapshot.");
		}

		static SqliteCommand Command (SqliteTransaction tx, string sql)
		{
			var cmd = tx.Connection!.CreateCommand ();
			cmd.Transaction = tx;
			cmd.CommandText = sql;
			return cmd;
		}
	}
}
