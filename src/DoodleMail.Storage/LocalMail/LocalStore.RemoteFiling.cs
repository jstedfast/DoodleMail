// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	public sealed partial class LocalStore
	{
		/// <summary>
		/// Stages immutable MIME bytes in local Drafts until filed remotely for the given account.
		/// </summary>
		/// <remarks>
		/// The Drafts membership and the remote filing request are committed together before <see cref="SubmissionQueued"/> is raised.
		/// </remarks>
		/// <param name="account">The account whose remote Drafts folder should receive the message.</param>
		/// <param name="source">A readable MIME stream positioned at the message; ownership remains with the caller.</param>
		/// <returns>The local Drafts entry created for the message.</returns>
		/// <exception cref="ArgumentException">
		/// <paramref name="account"/> is empty.
		/// </exception>
		public ArchiveRow QueueRemoteDraft (Guid account, Stream source)
		{
			return SaveReplyDraft (account, source, true, null);
		}

		/// <summary>
		/// Saves a draft, its selected sender and optional reply target together.
		/// </summary>
		/// <remarks>
		/// Remote drafts are staged locally until uploaded; the upload notification is raised only after commit.
		/// This operation neither sends the draft nor marks its source as answered.
		/// </remarks>
		/// <param name="account">The selected account, or an empty identifier for an accountless local draft.</param>
		/// <param name="source">The readable MIME stream positioned at the message; the caller retains ownership.</param>
		/// <param name="remote">Whether to queue the draft for upload to the account's Drafts folder.</param>
		/// <param name="target">The original membership for a reply, or null for a message without a reply target.</param>
		/// <returns>The new local Drafts membership.</returns>
		/// <exception cref="ArgumentException">
		/// A remote draft has no account, or the supplied target does not identify a single mailbox and UID.
		/// </exception>
		public ArchiveRow SaveReplyDraft (Guid account, Stream source, bool remote, ReplyTarget? target)
		{
			return SaveReplyDraft (account, source, remote, target, null, null);
		}

		/// <summary>
		/// Commits new draft bytes and consumes the exact previous revision, if any, in one transaction.
		/// </summary>
		/// <remarks>
		/// The caller retains the source stream. A remote destination is pinned at save time when supplied.
		/// Obsolete IMAP memberships are not removed until the replacement is filed.
		/// Cleanup of obsolete local files can be deferred without rolling back the committed draft.
		/// </remarks>
		/// <param name="account">The sending account, or <see cref="Guid.Empty"/> for an accountless local draft.</param>
		/// <param name="source">The readable stream positioned at the new MIME message.</param>
		/// <param name="remote">True to stage an IMAP upload; false to keep the new draft local.</param>
		/// <param name="target">The membership being replied to, or <see langword="null"/> for a standalone message.</param>
		/// <param name="previous">The revision opened for editing, or <see langword="null"/> for a new draft.</param>
		/// <param name="destinationFolder">The exact IMAP folder name, or <see langword="null"/> for local or unpinned drafts.</param>
		/// <returns>The new local Drafts membership, with its own archive ID and folder UID.</returns>
		/// <exception cref="ArgumentException">
		/// A remote draft has no account, the destination is blank or supplied for a local draft,
		/// or the reply target or previous revision has an invalid membership identity.
		/// </exception>
		/// <exception cref="IOException">
		/// The new MIME message could not be read or written to the archive.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The captured draft was removed or has already been replaced.
		/// </exception>
		public ArchiveRow SaveReplyDraft (Guid account, Stream source, bool remote, ReplyTarget? target, DraftRevision? previous, string? destinationFolder)
		{
			if (remote && account == Guid.Empty)
				throw new ArgumentException ("Select a draft account.", nameof (account));

			if (destinationFolder != null && (!remote || string.IsNullOrWhiteSpace (destinationFolder)))
				throw new ArgumentException ("Select a valid remote Drafts folder.", nameof (destinationFolder));

			ValidateReplyTarget (target);

			var staged = WriteMessages ((tx, paths) => {
				var row = Append (tx, paths, source.CopyTo, LocalMailbox.Drafts, null, null, false, false, null, default)!;

				// The link also identifies an accountless draft independently of copies of its MIME bytes.
				SaveReplyLink (tx, row, "draft", account == Guid.Empty ? null : account, target);

				RetireDraft (tx, previous, remote ? row.EmailId : null);

				if (!remote)
					return row;

				using var cmd = tx.Connection!.CreateCommand ();
				cmd.Transaction = tx;
				cmd.CommandText = "INSERT INTO remote_drafts(email,account,mailbox,uid) VALUES ($email,$account,$drafts,$uid)";
				cmd.Parameters.AddWithValue ("$email", row.EmailId.ToString ("N"));
				cmd.Parameters.AddWithValue ("$account", account);
				cmd.Parameters.AddWithValue ("$drafts", LocalMailbox.Drafts);
				cmd.Parameters.AddWithValue ("$uid", row.Uid);
				cmd.ExecuteNonQuery ();
				cmd.CommandText = "INSERT INTO draft_revisions(email,uid,account,folder) VALUES ($email,$uid,$account,$folder)";
				cmd.Parameters.AddWithValue ("$folder", (object?) destinationFolder ?? DBNull.Value);
				cmd.ExecuteNonQuery ();

				return row;
			}, default);

			CleanReplacedDraft (previous);

			if (remote || previous != null)
				SubmissionQueued?.Invoke (this, EventArgs.Empty);

			return staged;
		}

		/// <summary>
		/// Lists staged drafts whose original membership still exists and is not marked deleted.
		/// </summary>
		/// <remarks>
		/// Copying a staged draft does not queue its copy for remote filing.
		/// </remarks>
		/// <returns>Pairs of archive-wide message ID and destination account ID, ordered by local Drafts UID.</returns>
		public List<(Guid EmailId, Guid AccountId)> GetRemoteDrafts ()
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT email,account FROM remote_drafts JOIN memberships USING (mailbox,uid,email)
				WHERE mailbox=$drafts AND deleted=0 ORDER BY uid
				""";
			cmd.Parameters.AddWithValue ("$drafts", LocalMailbox.Drafts);

			using var reader = cmd.ExecuteReader ();
			var drafts = new List<(Guid, Guid)> ();

			while (reader.Read ())
				drafts.Add ((Guid.ParseExact (reader.GetString (0), "N"), reader.GetGuid (1)));

			return drafts;
		}

		/// <summary>
		/// Removes the staged Drafts or SMTP-accepted Outbox entry after remote filing succeeds.
		/// </summary>
		/// <remarks>
		/// A draft removed or moved since staging is left alone. Other memberships retain their original MIME bytes.
		/// </remarks>
		/// <param name="emailId">The archive-wide ID of the remotely filed message.</param>
		/// <param name="draft">True for a staged draft; false for an accepted submission filed in remote Sent.</param>
		/// <exception cref="InvalidOperationException">
		/// For a sent message, acceptance was not recorded or there is not exactly one matching Outbox membership.
		/// </exception>
		public void CompleteRemoteFiling (Guid emailId, bool draft)
		{
			CompleteFiling (emailId, draft, 0, 0);
		}

		/// <summary>
		/// Records a completed draft APPEND, captures its server-issued UID when available, and releases eligible cleanup.
		/// </summary>
		/// <remarks>
		/// Both UID fields must be zero when a server did not return APPENDUID. Header matches on retry never authorize deleting a UID.
		/// A superseded in-flight upload leaves its receipt attached to the newer revision's cleanup dependency.
		/// </remarks>
		/// <param name="emailId">The archive ID used to begin the upload.</param>
		/// <param name="validity">The destination UIDVALIDITY reported by APPENDUID, or zero if absent.</param>
		/// <param name="remoteUid">The server-assigned UID in that mailbox, or zero if absent.</param>
		/// <exception cref="ArgumentException">
		/// Only one of <paramref name="validity"/> and <paramref name="remoteUid"/> is zero.
		/// </exception>
		/// <exception cref="IOException">
		/// A pending file deletion failed after filing was committed. Windows sharing and lock
		/// violations are deferred for a later attempt.
		/// </exception>
		public void CompleteDraftUpload (Guid emailId, uint validity, uint remoteUid)
		{
			if ((validity == 0) != (remoteUid == 0))
				throw new ArgumentException ("Specify both UIDVALIDITY and UID, or neither.");

			CompleteFiling (emailId, true, validity, remoteUid);
		}

		void CompleteFiling (Guid emailId, bool draft, uint validity, uint remoteUid)
		{
			using var db = OpenDatabase ();
			using (var tx = db.BeginTransaction ()) {
				using var cmd = db.CreateCommand ();

				cmd.Transaction = tx;
				cmd.Parameters.AddWithValue ("$email", emailId.ToString ("N"));
				cmd.Parameters.AddWithValue ("$mailbox", draft ? LocalMailbox.Drafts : LocalMailbox.Outbox);

				if (draft) {
					cmd.Parameters.AddWithValue ("$validity", validity);
					cmd.Parameters.AddWithValue ("$remote", remoteUid);
					if (remoteUid != 0)
						MergeCapturedReceipt (cmd);

					cmd.CommandText = """
						UPDATE draft_revisions SET filed=1,uploading=0,validity=$validity,remote_uid=$remote
						WHERE email=$email AND filed=0 AND ($remote=0 OR (uploading=1 AND folder IS NOT NULL))
						""";

					if (cmd.ExecuteNonQuery () == 0)
						return;

					cmd.CommandText = """
						UPDATE draft_revisions SET wait_for=NULL WHERE retired=1 AND wait_for=$email;
						DELETE FROM draft_revisions WHERE email=$email AND retired=1 AND remote_uid=0;
						""";
					cmd.ExecuteNonQuery ();

					cmd.CommandText = """
						UPDATE reply_links SET kind='filed',draft_uid=NULL WHERE kind='draft' AND email=$email AND uid IS NOT NULL
						AND draft_uid=(SELECT uid FROM remote_drafts WHERE email=$email AND mailbox=$mailbox)
						AND EXISTS (SELECT 1 FROM draft_revisions WHERE email=$email AND retired=0)
						""";
					cmd.ExecuteNonQuery ();

					cmd.CommandText = """
						DELETE FROM memberships WHERE mailbox=$mailbox AND email=$email AND uid=(
							SELECT uid FROM remote_drafts WHERE mailbox=$mailbox AND email=$email)
						""";

					// Removing this exact membership cascades to its work row, including on user moves/deletes.
					cmd.ExecuteNonQuery ();
				} else {
					cmd.CommandText = "DELETE FROM submissions WHERE email=$email AND claimed=2";
					if (cmd.ExecuteNonQuery () != 1)
						throw new InvalidOperationException ("The submission is not accepted.");

					cmd.CommandText = "DELETE FROM memberships WHERE mailbox=$mailbox AND email=$email";
					if (cmd.ExecuteNonQuery () != 1)
						throw new InvalidOperationException ("Missing or duplicate Outbox membership.");
				}

				RemoveOrphan (cmd);
				tx.Commit ();
			}

			RetryPendingDeletes (db);
		}
	}
}
