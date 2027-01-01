// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using DoodleMail.Desktop;
using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		enum Layout { Rewrite, Selective, Split }

		const string SubjectIndex = "CREATE INDEX subjects ON ordering(folder,subject,uid)";
		const string MessageIndexes = """
			CREATE INDEX by_message ON members(message);
			CREATE INDEX arrival ON messages(ticks,id);
			""";
		const string IndexNewMessages = """
			CREATE TRIGGER terms_add AFTER INSERT ON messages BEGIN
				INSERT INTO terms(rowid,subject,author,recipient) VALUES(new.id,upper(new.subject),upper(new.author),upper(new.recipient));
			END;
			""";
		const string TrackNewMembers = "CREATE TRIGGER new_order AFTER INSERT ON members BEGIN INSERT OR IGNORE INTO dirty VALUES(new.member); END;";

		// All three layouts are disposable, DoodleMail-owned databases. None opens a MailKit database.
		readonly record struct BaseRow (Guid Key, Guid LogicalId, int Folder, uint Uid, MessageFlags Flags, string Subject, string Author,
			string Recipient, long Sent, long Ticks, string MessageId, string[] References, string? Parent, string? Thread,
			long Size, string Structure, bool Attached);

		readonly record struct Input (BaseRow Row, string Headers, string? ListId, string Preview);

		static SqliteConnection OpenCandidate (string directory)
		{
			var db = new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = Path.Combine (directory, "account.db"),
				Pooling = false
			}.ToString ());

			try {
				db.Open ();
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;";
				cmd.ExecuteNonQuery ();
				return db;
			} catch {
				db.Dispose ();
				throw;
			}
		}

		static void CreateCandidate (SqliteConnection db, Layout layout, Guid[] folders, bool sharedState = false, bool deferIndexes = false)
		{
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();
			bool split = layout == Layout.Split;
			string placements = sharedState ? "targets" : "members";
			string memberKey = split ? "id INTEGER PRIMARY KEY, member TEXT NOT NULL UNIQUE" : "member TEXT PRIMARY KEY";
			string tail = split ? string.Empty : "WITHOUT ROWID";
			string extra = split ? ",sent INTEGER NOT NULL, size INTEGER NOT NULL, structure TEXT NOT NULL" : string.Empty;

			cmd.Transaction = tx;
			cmd.CommandText = $"""
				CREATE TABLE folders (id INTEGER PRIMARY KEY, stable TEXT NOT NULL UNIQUE, validity INTEGER NOT NULL);
				CREATE TABLE messages (id INTEGER PRIMARY KEY, source TEXT NOT NULL UNIQUE,
					subject TEXT NOT NULL, author TEXT NOT NULL, recipient TEXT NOT NULL,
					ticks INTEGER NOT NULL, message_id TEXT NOT NULL, refs TEXT, parent TEXT, thread TEXT, attached INTEGER NOT NULL{extra});
				CREATE TABLE members ({memberKey}, folder INTEGER NOT NULL REFERENCES folders, uid INTEGER NOT NULL,
					flags INTEGER NOT NULL, message INTEGER NOT NULL REFERENCES messages, UNIQUE(folder,uid)) {tail};
				{(deferIndexes ? string.Empty : MessageIndexes)}
				CREATE VIRTUAL TABLE terms USING fts5(subject,author,recipient,tokenize='trigram case_sensitive 1',content='',contentless_delete=1);
				{(deferIndexes ? string.Empty : IndexNewMessages)}
				CREATE TRIGGER terms_remove AFTER DELETE ON messages BEGIN DELETE FROM terms WHERE rowid=old.id; END;
				CREATE TRIGGER terms_change AFTER UPDATE OF subject,author,recipient ON messages
				WHEN old.subject IS NOT new.subject OR old.author IS NOT new.author OR old.recipient IS NOT new.recipient BEGIN
					DELETE FROM terms WHERE rowid=old.id;
					INSERT INTO terms(rowid,subject,author,recipient) VALUES(new.id,upper(new.subject),upper(new.author),upper(new.recipient));
				END;
				CREATE TABLE dirty (member TEXT PRIMARY KEY) WITHOUT ROWID;
				CREATE TABLE ordering (member TEXT PRIMARY KEY, folder INTEGER NOT NULL, subject TEXT NOT NULL COLLATE NOCASE,
					uid INTEGER NOT NULL) WITHOUT ROWID;
				{SubjectIndex};
				{(deferIndexes ? string.Empty : TrackNewMembers)}
				CREATE TRIGGER lost_order AFTER DELETE ON members BEGIN INSERT OR IGNORE INTO dirty VALUES(old.member); END;
				CREATE TRIGGER visibility AFTER UPDATE OF flags ON members
				WHEN (old.flags & {(int) MessageFlags.Deleted}) != (new.flags & {(int) MessageFlags.Deleted}) BEGIN
					INSERT OR IGNORE INTO dirty VALUES(new.member);
				END;
				CREATE TRIGGER subject_change AFTER UPDATE OF subject ON messages WHEN old.subject IS NOT new.subject BEGIN
					INSERT OR IGNORE INTO dirty SELECT member FROM members WHERE message=new.id;
				END;
				CREATE VIEW inputs AS SELECT f.stable AS folder, f.validity, p.uid, p.member AS membership,
					((p.flags & {(int) MessageFlags.Seen})=0)*{(int) ConversationStatus.Unread} |
					((p.flags & {(int) MessageFlags.Flagged})!=0)*{(int) ConversationStatus.Flagged} |
					((p.flags & {(int) MessageFlags.Answered})!=0)*{(int) ConversationStatus.Answered} |
					m.attached*{(int) ConversationStatus.Attached} AS status, m.message_id,m.subject,m.refs,m.parent,m.ticks,m.thread
					FROM folders f JOIN {placements} p ON p.folder=f.id JOIN messages m ON m.id=p.message;
				""";
			cmd.ExecuteNonQuery ();

			cmd.CommandText = split ? $"""
				CREATE TABLE extras (message INTEGER PRIMARY KEY REFERENCES messages ON DELETE CASCADE,
					headers TEXT, list_id TEXT, preview TEXT);
				CREATE INDEX by_list ON extras(list_id,message) WHERE list_id IS NOT NULL;
				CREATE VIEW lists AS SELECT p.folder,p.uid,p.member,e.list_id FROM extras e JOIN members p ON p.message=e.message
					WHERE e.headers IS NOT NULL;
				CREATE VIEW display AS SELECT p.folder,p.uid,p.member,p.flags,m.message_id,m.subject,m.author,m.ticks,e.preview
					FROM {placements} p JOIN messages m ON m.id=p.message LEFT JOIN extras e ON e.message=m.id;
				""" : JsonLayout (layout, placements);
			cmd.ExecuteNonQuery ();

			cmd.CommandText = "INSERT INTO folders VALUES ($id,$stable,$validity)";
			cmd.Parameters.AddWithValue ("$validity", Validity);
			var id = cmd.Parameters.Add ("$id", SqliteType.Integer);
			var stable = cmd.Parameters.Add ("$stable", SqliteType.Text);

			for (int i = 0; i < folders.Length; i++) {
				id.Value = i;
				stable.Value = folders[i];
				cmd.ExecuteNonQuery ();
			}
			tx.Commit ();
		}

		static string JsonLayout (Layout layout, string placements)
		{
			const string insert = """
				INSERT INTO messages (source,subject,author,recipient,ticks,message_id,refs,parent,thread,attached)
				VALUES (new.member,new.payload->>'Subject',new.payload->>'Author',new.payload->>'Recipient',
					new.payload->>'Ticks',new.payload->>'MessageId',new.payload->>'References',new.payload->>'Parent',
					new.payload->>'Thread',new.payload->>'Attached');
				INSERT INTO members (member,folder,uid,flags,message)
				VALUES (new.member,new.payload->>'Folder',new.payload->>'Uid',new.payload->>'Flags',last_insert_rowid());
				""";
			const string remove = """
				DELETE FROM members WHERE member=old.member;
				DELETE FROM messages WHERE source=old.member;
				""";
			// The candidate only accepts the field patches below. A different membership is a delete + insert.
			string update = layout == Layout.Rewrite ? remove + "\n" + insert : """
				UPDATE members SET flags=new.payload->>'Flags' WHERE member=new.member AND flags IS NOT (new.payload->>'Flags');
				UPDATE messages SET subject=new.payload->>'Subject' WHERE source=new.member AND subject IS NOT (new.payload->>'Subject');
				""";

			return $"""
				CREATE TABLE entries (member TEXT PRIMARY KEY, payload TEXT NOT NULL) WITHOUT ROWID;
				CREATE TRIGGER add_entry AFTER INSERT ON entries BEGIN {insert} END;
				CREATE TRIGGER change_entry AFTER UPDATE ON entries BEGIN {update} END;
				CREATE TRIGGER remove_entry AFTER DELETE ON entries BEGIN {remove} END;
				CREATE TABLE checked (member TEXT PRIMARY KEY REFERENCES entries ON DELETE CASCADE, list_id TEXT) WITHOUT ROWID;
				CREATE INDEX by_list ON checked(list_id) WHERE list_id IS NOT NULL;
				CREATE VIEW lists AS SELECT p.folder,p.uid,p.member,c.list_id FROM checked c JOIN members p ON p.member=c.member;
				CREATE VIEW display AS SELECT p.folder,p.uid,p.member,p.flags,m.message_id,m.subject,m.author,m.ticks,
					e.payload->>'Preview' AS preview FROM {placements} p JOIN messages m ON m.id=p.message JOIN entries e ON e.member=p.member;
				""";
		}

		static void InsertInputs (SqliteConnection db, Layout layout, ArraySegment<Input> batch)
		{
			using var tx = db.BeginTransaction ();

			InsertInputs (tx, layout, batch);
			tx.Commit ();
		}

		static void InsertInputs (SqliteTransaction tx, Layout layout, ArraySegment<Input> batch)
		{
			using var cmd = tx.Connection!.CreateCommand ();

			cmd.Transaction = tx;
			// Only a proven copy is assigned an existing logical ID. Never match on MIME Message-Id.
			cmd.CommandText = layout == Layout.Split ? """
				INSERT INTO messages (source,subject,author,recipient,ticks,message_id,refs,parent,thread,attached,sent,size,structure)
				VALUES ($source,$subject,$author,$recipient,$ticks,$mid,$refs,$parent,$thread,$attached,$sent,$size,$structure)
				ON CONFLICT(source) DO NOTHING;
				INSERT INTO members (member,folder,uid,flags,message)
				SELECT $key,$folder,$uid,$flags,id FROM messages WHERE source=$source;
				""" : "INSERT INTO entries VALUES ($key,$payload)";
			var key = cmd.Parameters.Add ("$key", SqliteType.Text);

			if (layout == Layout.Split) {
				foreach (var name in new[] { "$source", "$subject", "$author", "$recipient", "$mid", "$refs", "$parent", "$thread", "$structure" })
					cmd.Parameters.Add (name, SqliteType.Text);
				foreach (var name in new[] { "$ticks", "$attached", "$sent", "$size", "$folder", "$uid", "$flags" })
					cmd.Parameters.Add (name, SqliteType.Integer);
			} else {
				cmd.Parameters.Add ("$payload", SqliteType.Text);
			}

			foreach (var item in batch) {
				var row = item.Row;
				var parameters = cmd.Parameters;

				key.Value = row.Key;
				if (layout == Layout.Split) {
					parameters["$source"].Value = row.LogicalId;
					parameters["$subject"].Value = row.Subject;
					parameters["$author"].Value = row.Author;
					parameters["$recipient"].Value = row.Recipient;
					parameters["$ticks"].Value = row.Ticks;
					parameters["$mid"].Value = row.MessageId;
					parameters["$refs"].Value = JsonSerializer.Serialize (row.References);
					parameters["$parent"].Value = (object?) row.Parent ?? DBNull.Value;
					parameters["$thread"].Value = (object?) row.Thread ?? DBNull.Value;
					parameters["$attached"].Value = row.Attached;
					parameters["$sent"].Value = row.Sent;
					parameters["$size"].Value = row.Size;
					parameters["$structure"].Value = row.Structure;
					parameters["$folder"].Value = row.Folder;
					parameters["$uid"].Value = row.Uid;
					parameters["$flags"].Value = (int) row.Flags;
				} else {
					parameters["$payload"].Value = JsonSerializer.Serialize (row);
				}
				cmd.ExecuteNonQuery ();
			}
		}

		enum Patch { Headers, Preview, Flags, Subject, Expunge }

		static string PatchSql (Layout layout, Patch patch)
		{
			if (layout == Layout.Split) {
				return patch switch {
					Patch.Headers => """
						INSERT INTO extras (message,headers,list_id) VALUES ((SELECT message FROM members WHERE member=$key),$value,$list)
						ON CONFLICT(message) DO UPDATE SET headers=$value,list_id=$list WHERE headers IS NOT $value OR list_id IS NOT $list
						""",
					Patch.Preview => """
						INSERT INTO extras (message,preview) VALUES ((SELECT message FROM members WHERE member=$key),$value)
						ON CONFLICT(message) DO UPDATE SET preview=$value WHERE preview IS NOT $value
						""",
					Patch.Flags => "UPDATE members SET flags=$value WHERE member=$key AND flags IS NOT $value",
					Patch.Subject => "UPDATE messages SET subject=$value WHERE id=(SELECT message FROM members WHERE member=$key) AND subject IS NOT $value",
					Patch.Expunge => """
						DELETE FROM members WHERE member=$key;
						DELETE FROM messages WHERE source=$source AND NOT EXISTS (SELECT 1 FROM members WHERE message=messages.id)
						""",
					_ => throw new ArgumentOutOfRangeException (nameof (patch))
				};
			}

			if (patch == Patch.Expunge)
				return "DELETE FROM entries WHERE member=$key";

			string value = patch == Patch.Headers ? "json($value)" : "$value";
			string guard = layout == Layout.Selective ? $" AND (payload->>'{patch}') IS NOT {value}" : string.Empty;
			string sql = $"UPDATE entries SET payload=json_set(payload,'$.{patch}',{value}) WHERE member=$key{guard}";

			if (patch == Patch.Headers)
				sql += "; INSERT INTO checked VALUES ($key,$list) ON CONFLICT(member) DO UPDATE SET list_id=$list WHERE list_id IS NOT $list";

			return sql;
		}

		static void ApplyPatch (SqliteConnection db, Layout layout, ArraySegment<Input> batch, Patch patch, object? change = null)
		{
			using var tx = db.BeginTransaction ();

			ApplyPatch (tx, layout, batch, patch, change);
			tx.Commit ();
		}

		static void ApplyPatch (SqliteTransaction tx, Layout layout, ArraySegment<Input> batch, Patch patch, object? change = null)
		{
			using var cmd = tx.Connection!.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = PatchSql (layout, patch);
			var key = cmd.Parameters.Add ("$key", SqliteType.Text);
			var value = patch == Patch.Expunge && layout != Layout.Split ? null :
				cmd.Parameters.AddWithValue (patch == Patch.Expunge ? "$source" : "$value", DBNull.Value);
			var list = patch == Patch.Headers ? cmd.Parameters.Add ("$list", SqliteType.Text) : null;

			foreach (var item in batch) {
				key.Value = item.Row.Key;
				if (value != null) {
					value.Value = patch switch {
						Patch.Headers => item.Headers,
						Patch.Preview => item.Preview,
						Patch.Expunge => item.Row.LogicalId,
						_ => change ?? throw new ArgumentNullException (nameof (change))
					};
				}
				if (list != null)
					list.Value = (object?) item.ListId ?? DBNull.Value;
				cmd.ExecuteNonQuery ();
			}
		}
	}
}
