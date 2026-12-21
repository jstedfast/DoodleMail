// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage {
	/// <summary>
	/// Identifies one edited Drafts membership, not a MIME Message-Id or a filing header.
	/// </summary>
	/// <remarks>
	/// A local revision pairs an archive ID with its Drafts UID and may also pin an upload destination.
	/// A server-only revision instead requires an account, folder, UIDVALIDITY and UID. Never reuse
	/// the remote UID after the folder's UIDVALIDITY changes.
	/// </remarks>
	/// <param name="EmailId">The immutable archive ID, or empty for a server-only draft.</param>
	/// <param name="Uid">The local Drafts UID, or zero for a server-only draft.</param>
	/// <param name="RemoteAccount">The captured IMAP account, when known.</param>
	/// <param name="RemoteFolder">The exact remote mailbox on that account.</param>
	/// <param name="Validity">The captured IMAP UIDVALIDITY for a server-only membership.</param>
	/// <param name="RemoteUid">The captured IMAP UID for a server-only membership.</param>
	public sealed record DraftRevision (Guid EmailId, long Uid, Guid? RemoteAccount = null, string? RemoteFolder = null, uint Validity = 0, uint RemoteUid = 0);

	public sealed partial class LocalStore
	{
		static void CreateDraftRevisionSchema (SqliteCommand cmd)
		{
			// Receipts and cleanup must survive removal of the last local membership and its bytes.
			cmd.CommandText = $"""
				CREATE TABLE draft_revisions (email TEXT PRIMARY KEY NOT NULL, uid INTEGER NOT NULL, account TEXT NOT NULL,
					folder TEXT, uploading INTEGER NOT NULL DEFAULT 0, filed INTEGER NOT NULL DEFAULT 0,
					validity INTEGER NOT NULL DEFAULT 0, remote_uid INTEGER NOT NULL DEFAULT 0,
					retired INTEGER NOT NULL DEFAULT 0, wait_for TEXT);
				CREATE UNIQUE INDEX draft_remote_identity ON draft_revisions(account,folder,validity,remote_uid) WHERE remote_uid<>0;
				CREATE INDEX draft_dependencies ON draft_revisions(wait_for) WHERE retired=1;
				CREATE TRIGGER discard_unfiled_revision AFTER DELETE ON memberships WHEN OLD.mailbox={LocalMailbox.Drafts}
				BEGIN
					DELETE FROM draft_revisions WHERE wait_for=OLD.email AND EXISTS
						(SELECT 1 FROM draft_revisions r WHERE r.email=OLD.email AND r.uid=OLD.uid AND r.retired=0 AND r.filed=0);
					UPDATE draft_revisions SET retired=1 WHERE email=OLD.email AND uid=OLD.uid AND filed=0 AND uploading=1;
					DELETE FROM draft_revisions WHERE email=OLD.email AND uid=OLD.uid AND retired=0 AND filed=0;
				END;
				""";
			cmd.ExecuteNonQuery ();
		}

		void CleanReplacedDraft (DraftRevision? revision)
		{
			if (revision != null && revision.EmailId != Guid.Empty)
				TryCleanDeletedMessages ();
		}

		void TryCleanDeletedMessages ()
		{
			// The membership transaction already committed. A deferred file deletion cannot make that save fail.
			try {
				CleanDeletedMessages ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException) {
				System.Diagnostics.Trace.TraceWarning ("Message file cleanup deferred: {0}", ex.GetType ().Name);
			}
		}

		static void ValidateRevision (DraftRevision revision)
		{
			bool local = revision.EmailId != Guid.Empty && revision.Uid > 0;
			bool server = revision.EmailId == Guid.Empty && revision.Uid == 0;
			bool mailbox = revision.RemoteAccount is Guid account && account != Guid.Empty && !string.IsNullOrWhiteSpace (revision.RemoteFolder);

			if (!(local && revision.Validity == 0 && revision.RemoteUid == 0 &&
				(mailbox || (revision.RemoteAccount == null && revision.RemoteFolder == null))) &&
				!(server && mailbox && revision.Validity != 0 && revision.RemoteUid != 0))
				throw new ArgumentException ("Specify the exact local draft or a qualified server UID.", nameof (revision));
		}

		static void BindRevision (SqliteCommand cmd, DraftRevision revision)
		{
			cmd.Parameters.AddWithValue ("$email", revision.EmailId.ToString ("N"));
			cmd.Parameters.AddWithValue ("$uid", revision.Uid);
			cmd.Parameters.AddWithValue ("$account", (object?) revision.RemoteAccount ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$folder", (object?) revision.RemoteFolder ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$validity", revision.Validity);
			cmd.Parameters.AddWithValue ("$remote", revision.RemoteUid);
			cmd.Parameters.AddWithValue ("$drafts", LocalMailbox.Drafts);
		}

		const string RemoteIdentity = "account=$account AND folder=$folder AND validity=$validity AND remote_uid=$remote";

		static void MergeCapturedReceipt (SqliteCommand cmd)
		{
			// The server row can be opened and replaced before the single dispatcher records its APPENDUID.
			cmd.CommandText = """
				SELECT email,wait_for FROM draft_revisions WHERE uid=0 AND retired=1 AND validity=$validity AND remote_uid=$remote
				AND (account,folder)=(SELECT account,folder FROM draft_revisions WHERE email=$email AND uploading=1)
				""";
			using var reader = cmd.ExecuteReader ();
			if (!reader.Read ())
				return;

			cmd.Parameters.AddWithValue ("$captured", reader.GetString (0));
			cmd.Parameters.AddWithValue ("$wait", reader.GetValue (1));
			reader.Close ();
			cmd.CommandText = """
				UPDATE draft_revisions SET wait_for=$wait WHERE retired=1 AND wait_for=$email;
				UPDATE draft_revisions SET retired=1,wait_for=$wait WHERE email=$email;
				DELETE FROM draft_revisions WHERE email=$captured;
				""";
			cmd.ExecuteNonQuery ();
		}

		static void RetireDraft (SqliteTransaction tx, DraftRevision? previous, Guid? waitFor)
		{
			if (previous == null)
				return;

			ValidateRevision (previous);

			using var cmd = tx.Connection!.CreateCommand ();
			string? origin;

			cmd.Transaction = tx;

			BindRevision (cmd, previous);

			if (previous.EmailId != Guid.Empty) {
				cmd.CommandText = "SELECT email FROM draft_revisions WHERE email=$email AND uid=$uid AND retired=0 " +
					"AND ($account IS NULL OR (account=$account AND folder=$folder))";
				origin = cmd.ExecuteScalar () as string;

				cmd.CommandText = "SELECT 1 FROM memberships WHERE email=$email AND mailbox=$drafts AND uid=$uid AND deleted=0";

				if (cmd.ExecuteScalar () == null) {
					cmd.CommandText = "SELECT 1 FROM draft_revisions WHERE email=$email AND filed=1";

					if (origin == null || cmd.ExecuteScalar () == null)
						throw new InvalidOperationException ("This draft has already changed or was removed.");
				} else if (previous.RemoteAccount != null && origin == null) {
					throw new InvalidOperationException ("The selected membership is not the captured staged draft.");
				}
			} else {
				cmd.CommandText = $"SELECT email FROM draft_revisions WHERE {RemoteIdentity}";

				origin = cmd.ExecuteScalar () as string;

				if (origin == null) {
					origin = Guid.NewGuid ().ToString ("N");

					cmd.CommandText = "INSERT INTO draft_revisions(email,uid,account,folder,validity,remote_uid,filed) " +
						"VALUES ($origin,0,$account,$folder,$validity,$remote,1)";
					cmd.Parameters.AddWithValue ("$origin", origin);
					cmd.ExecuteNonQuery ();
				}
			}

			if (origin != null) {
				if (!cmd.Parameters.Contains ("$origin"))
					cmd.Parameters.AddWithValue ("$origin", origin);

				cmd.Parameters.AddWithValue ("$wait", (object?) waitFor?.ToString ("N") ?? DBNull.Value);
				cmd.CommandText = "UPDATE draft_revisions SET retired=1,wait_for=$wait WHERE email=$origin AND retired=0";

				if (cmd.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("This draft has already been replaced.");

				// A superseded upload cannot release its ancestors. Transfer them to the newest revision.
				cmd.CommandText = """
					UPDATE draft_revisions SET wait_for=$wait WHERE retired=1 AND wait_for=$origin;
					DELETE FROM draft_revisions WHERE email=$origin AND remote_uid=0 AND uploading=0;
					DELETE FROM reply_links WHERE email=$origin AND kind='filed';
					""";
				cmd.ExecuteNonQuery ();
			}

			if (previous.EmailId != Guid.Empty) {
				cmd.CommandText = "DELETE FROM memberships WHERE email=$email AND mailbox=$drafts AND uid=$uid AND deleted=0";

				if (cmd.ExecuteNonQuery () == 1)
					RemoveOrphan (cmd);
			}
		}

		/// <summary>
		/// Gets the saved sending account only for the exact live local Drafts membership.
		/// </summary>
		/// <remarks>
		/// A second membership can share the archived bytes without inheriting the sender selected
		/// when the original draft was saved.
		/// </remarks>
		/// <param name="emailId">The archive-wide ID of the draft bytes.</param>
		/// <param name="uid">The UID of the original membership in local Drafts.</param>
		/// <returns>The selected account, or <see langword="null"/> if no sender was saved or the membership is no longer live.</returns>
		public Guid? GetDraftAccount (Guid emailId, long uid)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"SELECT sender FROM reply_links WHERE email=$email AND draft_uid=$uid AND {LiveDraft}";
			BindRevision (cmd, new DraftRevision (emailId, uid));

			return cmd.ExecuteScalar () is string sender ? Guid.Parse (sender) : null;
		}

		/// <summary>
		/// Looks up a reply target by live local membership or a server-confirmed APPENDUID receipt.
		/// </summary>
		/// <remarks>
		/// A copied or forged MIME filing header is not evidence of identity.
		/// </remarks>
		/// <param name="revision">The captured local Drafts identity or the fully qualified IMAP identity.</param>
		/// <returns>The original membership to mark answered, or <see langword="null"/> if no matching reply link remains.</returns>
		/// <exception cref="ArgumentException">
		/// The revision is incomplete or mixes local and server UIDs.
		/// </exception>
		public ReplyTarget? GetDraftReplyTarget (DraftRevision revision)
		{
			ValidateRevision (revision);

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			string match = revision.EmailId != Guid.Empty ? $"email=$email AND draft_uid=$uid AND {LiveDraft}" :
				$"kind='filed' AND email IN (SELECT email FROM draft_revisions WHERE {RemoteIdentity} AND retired=0 AND filed=1)";
			cmd.CommandText = $"SELECT {TargetColumns} FROM reply_links WHERE uid IS NOT NULL AND {match}";

			BindRevision (cmd, revision);

			return SelectTarget (cmd);
		}

		/// <summary>
		/// Pins the destination and records that APPEND may have begun. Call only under dispatcher ownership.
		/// </summary>
		/// <remarks>
		/// Only legacy requests without a saved folder use the fallback. A null result means the work was removed.
		/// Retry is true if a previous APPEND to this same mailbox might have succeeded.
		/// </remarks>
		/// <param name="emailId">The archive ID of the staged message, not its Drafts UID.</param>
		/// <param name="fallbackFolder">The mapped IMAP Drafts name to pin when no destination was saved.</param>
		/// <returns>The pinned folder and retry indication, or <see langword="null"/> if no live upload remains.</returns>
		/// <exception cref="InvalidOperationException">
		/// A pending upload has neither a saved destination nor a usable fallback folder.
		/// </exception>
		public (string Folder, bool Retry)? BeginDraftUpload (Guid emailId, string? fallbackFolder)
		{
			using var db = OpenDatabase ();
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.Parameters.AddWithValue ("$email", emailId.ToString ("N"));
			cmd.CommandText = """
				SELECT folder,uploading FROM draft_revisions WHERE email=$email AND retired=0 AND filed=0 AND EXISTS (
					SELECT 1 FROM remote_drafts JOIN memberships USING (mailbox,uid,email) WHERE email=$email AND deleted=0)
				""";

			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				return null;

			string? folder = reader.IsDBNull (0) ? fallbackFolder : reader.GetString (0);
			bool retry = reader.GetBoolean (1);

			reader.Close ();

			if (string.IsNullOrWhiteSpace (folder))
				throw new InvalidOperationException ("Choose a remote Drafts folder before uploading.");

			cmd.Parameters.AddWithValue ("$folder", folder);
			cmd.CommandText = "UPDATE draft_revisions SET folder=$folder,uploading=1 WHERE email=$email";
			cmd.ExecuteNonQuery ();
			tx.Commit ();

			return (folder, retry);
		}

		/// <summary>
		/// Lists qualified IMAP memberships whose successors are durable and no longer awaiting APPEND.
		/// </summary>
		/// <remarks>
		/// Reading the queue neither claims nor removes work. Check UIDVALIDITY before deleting
		/// on the server, then acknowledge the result with <see cref="CompleteDraftCleanup"/>.
		/// </remarks>
		/// <returns>Retired server-only revisions with a known remote UID and no outstanding replacement dependency.</returns>
		public List<DraftRevision> GetDraftCleanup ()
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();
			var result = new List<DraftRevision> ();

			cmd.CommandText = "SELECT account,folder,validity,remote_uid FROM draft_revisions WHERE retired=1 AND wait_for IS NULL AND remote_uid<>0";

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				result.Add (new DraftRevision (Guid.Empty, 0, reader.GetGuid (0), reader.GetString (1),
					checked ((uint) reader.GetInt64 (2)), checked ((uint) reader.GetInt64 (3))));
			}

			return result;
		}

		/// <summary>
		/// Acknowledges one safely deleted or no-longer-addressable remote membership.
		/// </summary>
		/// <remarks>
		/// This only removes the local cleanup record. Repeating the acknowledgment or passing
		/// a revision still waiting for its replacement has no effect.
		/// </remarks>
		/// <param name="revision">The server identity returned by <see cref="GetDraftCleanup"/>.</param>
		/// <exception cref="ArgumentException">
		/// The revision does not identify a valid local or server-only draft.
		/// </exception>
		public void CompleteDraftCleanup (DraftRevision revision)
		{
			ValidateRevision (revision);
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"DELETE FROM draft_revisions WHERE retired=1 AND wait_for IS NULL AND {RemoteIdentity}";
			BindRevision (cmd, revision);
			cmd.ExecuteNonQuery ();
		}
	}
}
