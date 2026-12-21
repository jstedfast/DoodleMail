// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage {
	public sealed partial class LocalStore
	{
		static void CreateReplySchema (SqliteCommand cmd)
		{
			// A filed draft and pending remote flag can both outlive the local MIME file.
			cmd.CommandText = $"""
				CREATE TABLE reply_links (
					email TEXT PRIMARY KEY NOT NULL, kind TEXT NOT NULL, draft_uid INTEGER, sender TEXT,
					local_mailbox INTEGER, account TEXT, folder TEXT, validity INTEGER, uid INTEGER);
				CREATE INDEX pending_answered ON reply_links(email) WHERE kind='pending';
				CREATE TRIGGER discard_draft_link AFTER DELETE ON memberships WHEN OLD.mailbox={LocalMailbox.Drafts}
				BEGIN DELETE FROM reply_links WHERE email=OLD.email AND draft_uid=OLD.uid AND kind='draft'; END;
				CREATE TRIGGER discard_submission_link AFTER DELETE ON submissions
				BEGIN DELETE FROM reply_links WHERE email=OLD.email AND kind='submission'; END;
				""";
			cmd.ExecuteNonQuery ();
		}

		static void ValidateReplyTarget (ReplyTarget? target)
		{
			if (target == null)
				return;

			bool local = target.LocalMailboxId > 0 && target.AccountId == null && target.Folder == null;
			bool remote = target.LocalMailboxId == null && target.AccountId is Guid account && account != Guid.Empty && !string.IsNullOrEmpty (target.Folder);

			if ((!local && !remote) || target.UidValidity == 0 || target.Uid == 0)
				throw new ArgumentException ("Specify one local or remote mailbox, a UIDVALIDITY and a nonzero UID.", nameof (target));
		}

		static void SaveReplyLink (SqliteTransaction tx, ArchiveRow row, string kind, Guid? sender, ReplyTarget? target)
		{
			using var cmd = tx.Connection!.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = """
				INSERT INTO reply_links(email,kind,draft_uid,sender,local_mailbox,account,folder,validity,uid)
				VALUES ($email,$kind,$draft,$sender,$local,$account,$folder,$validity,$uid)
				""";
			cmd.Parameters.AddWithValue ("$email", row.EmailId.ToString ("N"));
			cmd.Parameters.AddWithValue ("$kind", kind);
			cmd.Parameters.AddWithValue ("$draft", kind == "draft" ? row.Uid : DBNull.Value);
			cmd.Parameters.AddWithValue ("$sender", (object?) sender ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$local", (object?) target?.LocalMailboxId ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$account", (object?) target?.AccountId ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$folder", (object?) target?.Folder ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$validity", (object?) target?.UidValidity ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$uid", (object?) target?.Uid ?? DBNull.Value);
			cmd.ExecuteNonQuery ();
		}

		const string TargetColumns = "local_mailbox,account,folder,validity,uid";
		const string LiveDraft = """
			kind='draft' AND EXISTS (SELECT 1 FROM memberships m WHERE m.email=reply_links.email
			AND m.mailbox=$drafts AND m.uid=draft_uid AND m.deleted=0)
			""";

		static ReplyTarget ReadTarget (SqliteDataReader reader)
		{
			return new ReplyTarget (reader.IsDBNull (0) ? null : reader.GetInt64 (0),
				reader.IsDBNull (1) ? null : reader.GetGuid (1), reader.IsDBNull (2) ? null : reader.GetString (2),
				checked ((uint) reader.GetInt64 (3)), checked ((uint) reader.GetInt64 (4)));
		}

		static ReplyTarget? SelectTarget (SqliteCommand cmd)
		{
			using var reader = cmd.ExecuteReader ();

			return reader.Read () ? ReadTarget (reader) : null;
		}

		/// <summary>
		/// Recovers the account selected for a draft that is still in local Drafts.
		/// </summary>
		/// <remarks>
		/// This checks that the recorded membership is live, not that a particular displayed row is
		/// that membership. Use <see cref="GetDraftAccount(Guid, long)"/> to check the row's UID too.
		/// </remarks>
		/// <param name="emailId">The archive-wide draft identifier.</param>
		/// <returns>The recorded account, or null for a missing, deleted, accountless or untracked draft.</returns>
		public Guid? GetDraftAccount (Guid emailId)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"SELECT sender FROM reply_links WHERE email=$email AND {LiveDraft}";
			cmd.Parameters.AddWithValue ("$email", emailId.ToString ("N"));
			cmd.Parameters.AddWithValue ("$drafts", LocalMailbox.Drafts);

			return cmd.ExecuteScalar () is string sender ? Guid.Parse (sender) : null;
		}

		/// <summary>
		/// Recovers the original message membership associated with a saved reply draft.
		/// </summary>
		/// <remarks>
		/// Local lookup requires the live original Drafts membership. A remote lookup is scoped to the filing
		/// account and remains valid after successful upload removes the local membership.
		/// </remarks>
		/// <param name="emailId">The archive-wide draft identifier, never its MIME Message-Id.</param>
		/// <param name="account">The remote filing account, or <see cref="Guid.Empty"/> for a local Drafts lookup.</param>
		/// <returns>The recorded target, or null if no matching draft has an association.</returns>
		public ReplyTarget? GetDraftReplyTarget (Guid emailId, Guid account)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"SELECT {TargetColumns} FROM reply_links WHERE email=$email AND uid IS NOT NULL AND " +
				(account == Guid.Empty ? LiveDraft : "sender=$sender AND (kind='filed' OR (" + LiveDraft +
				" AND EXISTS (SELECT 1 FROM remote_drafts WHERE email=$email)))");
			cmd.Parameters.AddWithValue ("$email", emailId.ToString ("N"));
			cmd.Parameters.AddWithValue ("$drafts", LocalMailbox.Drafts);
			cmd.Parameters.AddWithValue ("$sender", account);

			return SelectTarget (cmd);
		}

		/// <summary>
		/// Records SMTP acceptance and either marks the original local membership Answered or schedules the remote flag.
		/// </summary>
		/// <remarks>
		/// Both changes commit together before Sent filing. Repeating acceptance cannot recreate completed remote work.
		/// </remarks>
		/// <param name="emailId">The archive-wide identifier of the claimed submission.</param>
		/// <returns>The applied local target or pending remote target; null if no target needs attention.</returns>
		/// <exception cref="InvalidOperationException">
		/// The submission is missing or unclaimed.
		/// </exception>
		public ReplyTarget? AcceptSubmission (Guid emailId)
		{
			using var db = OpenDatabase ();
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));
			cmd.CommandText = "UPDATE submissions SET claimed=2 WHERE email=$id AND claimed IN (1,2)";
			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The submission is not claimed.");

			cmd.CommandText = $"SELECT {TargetColumns} FROM reply_links WHERE email=$id AND kind IN ('submission','pending')";
			var target = SelectTarget (cmd);

			if (target?.LocalMailboxId is long mailbox) {
				cmd.CommandText = """
					UPDATE memberships SET answered=1 WHERE mailbox=$mailbox AND uid=$uid AND EXISTS
					(SELECT 1 FROM mailboxes WHERE id=$mailbox AND uid_validity=$validity)
					""";
				cmd.Parameters.AddWithValue ("$mailbox", mailbox);
				cmd.Parameters.AddWithValue ("$uid", target.Uid);
				cmd.Parameters.AddWithValue ("$validity", target.UidValidity);
				if (cmd.ExecuteNonQuery () == 0)
					target = null;

				cmd.CommandText = "DELETE FROM reply_links WHERE email=$id";
				cmd.ExecuteNonQuery ();
			} else if (target != null) {
				cmd.CommandText = "UPDATE reply_links SET kind='pending' WHERE email=$id AND kind='submission'";
				cmd.ExecuteNonQuery ();
			}

			tx.Commit ();
			return target;
		}

		/// <summary>
		/// Lists original IMAP memberships awaiting the Answered flag after SMTP acceptance.
		/// </summary>
		/// <remarks>
		/// Work survives restart and removal of the local Outbox entry. Check UIDVALIDITY before using the UID.
		/// </remarks>
		/// <returns>The originating submission IDs and their remote targets, ordered by archive ID.</returns>
		public List<(Guid EmailId, ReplyTarget Target)> GetPendingAnswered ()
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();
			var result = new List<(Guid, ReplyTarget)> ();

			cmd.CommandText = $"SELECT {TargetColumns},email FROM reply_links WHERE kind='pending' ORDER BY email";
			using var reader = cmd.ExecuteReader ();
			while (reader.Read ())
				result.Add ((Guid.ParseExact (reader.GetString (5), "N"), ReadTarget (reader)));

			return result;
		}

		/// <summary>
		/// Removes a processed remote Answered request, without affecting SMTP or Sent filing.
		/// </summary>
		/// <remarks>
		/// This only acknowledges local work and does not contact the IMAP server. Leave the request
		/// pending after a transient failure so it can be retried without resubmitting the message.
		/// </remarks>
		/// <param name="emailId">The archive-wide submission ID returned with the pending work.</param>
		public void CompleteAnswered (Guid emailId)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "DELETE FROM reply_links WHERE email=$id AND kind='pending'";
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));
			cmd.ExecuteNonQuery ();
		}
	}
}
