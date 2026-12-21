// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage {
	/// <summary>
	/// Describes the persisted delivery state of one Outbox message.
	/// </summary>
	/// <remarks>
	/// A claim alone does not establish delivery. Check <see cref="Accepted"/> before deciding whether SMTP still needs to run.
	/// </remarks>
	/// <param name="EmailId">The archive-wide message identifier, independent of folder UID.</param>
	/// <param name="AccountId">The account selected for SMTP submission.</param>
	/// <param name="SendAt">The earliest instant at which the dispatcher may claim the message.</param>
	/// <param name="Error">The reason delivery is held until explicit retry, or null if not held.</param>
	/// <param name="Claimed">True while sending or awaiting filing after acceptance.</param>
	public sealed record OutboxSubmission (Guid EmailId, Guid AccountId, DateTimeOffset SendAt, string? Error, bool Claimed)
	{
		/// <summary>
		/// Gets whether SMTP acceptance has been recorded.
		/// </summary>
		/// <remarks>
		/// An accepted entry needs filing, not another send attempt.
		/// </remarks>
		/// <value>True if the archive has recorded acceptance; false if delivery has not been confirmed.</value>
		public bool Accepted { get; internal init; }
	}

	public sealed partial class LocalStore
	{
		// Persistent values in submissions.claimed: 0 = unclaimed, 1 = sending, 2 = accepted pending filing.
		// Existing archives use 0 and 1; an old in-flight claim is never evidence of acceptance.

		/// <summary>
		/// Raised after this store commits a remote draft, queues a submission or moves its delivery time forward.
		/// </summary>
		/// <remarks>
		/// Use the notification to wake a dispatcher. A scheduled message need not be due yet.
		/// </remarks>
		public event EventHandler? SubmissionQueued;

		/// <summary>
		/// Queues the original MIME bytes for submission on or after the specified instant.
		/// </summary>
		/// <remarks>
		/// The Outbox entry and its schedule are committed together before <see cref="SubmissionQueued"/> is raised. This call does not contact the SMTP server.
		/// </remarks>
		/// <param name="account">The sending account identifier.</param>
		/// <param name="source">The readable MIME stream, positioned at the message. The caller retains ownership.</param>
		/// <param name="sendAt">The earliest delivery attempt, compared as a UTC instant.</param>
		/// <returns>The new Outbox entry, including its folder-local UID and archive-wide message ID.</returns>
		/// <exception cref="ArgumentException">
		/// <paramref name="account"/> is empty.
		/// </exception>
		public ArchiveRow Queue (Guid account, Stream source, DateTimeOffset sendAt)
		{
			return Queue (account, source, sendAt, null);
		}

		/// <summary>
		/// Queues a scheduled submission together with the original membership to mark Answered on acceptance.
		/// </summary>
		/// <remarks>
		/// The MIME bytes, reply association and schedule commit before the dispatcher is notified.
		/// </remarks>
		/// <param name="account">The sending account, which may differ from the target's account.</param>
		/// <param name="source">The readable MIME stream positioned at the message; the caller retains ownership.</param>
		/// <param name="sendAt">The earliest delivery attempt as a UTC instant.</param>
		/// <param name="target">The original local or remote membership, or null for an unassociated submission.</param>
		/// <returns>The new Outbox membership.</returns>
		/// <exception cref="ArgumentException">
		/// The account is empty or the supplied target does not identify a single mailbox and UID.
		/// </exception>
		public ArchiveRow Queue (Guid account, Stream source, DateTimeOffset sendAt, ReplyTarget? target)
		{
			return Queue (account, source, sendAt, target, null);
		}

		/// <summary>
		/// Commits a scheduled submission and retires the exact edited draft before waking the dispatcher.
		/// </summary>
		/// <remarks>
		/// The caller retains the MIME stream. Consuming a stale local revision rolls back the entire enqueue.
		/// The remote draft may be cleaned up independently of eventual SMTP acceptance.
		/// </remarks>
		/// <param name="account">The account selected for SMTP submission.</param>
		/// <param name="source">A readable stream positioned at the outgoing MIME message.</param>
		/// <param name="sendAt">The earliest instant at which the dispatcher may claim the message.</param>
		/// <param name="target">The membership to mark answered upon acceptance, or <see langword="null"/> for a non-reply.</param>
		/// <param name="previous">The edited draft to retire, or <see langword="null"/> if no draft is being consumed.</param>
		/// <returns>The committed Outbox membership, not an acknowledgment of SMTP delivery.</returns>
		/// <exception cref="ArgumentException">
		/// The account is empty or the reply target or previous draft has an invalid membership identity.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The captured draft was removed, replaced or no longer matches the staged membership.
		/// </exception>
		/// <exception cref="IOException">
		/// The outgoing MIME message could not be read or written to the archive.
		/// </exception>
		public ArchiveRow Queue (Guid account, Stream source, DateTimeOffset sendAt, ReplyTarget? target, DraftRevision? previous)
		{
			return QueueCore (account, source, sendAt, TimeSpan.Zero, target, previous).Row;
		}

		/// <summary>
		/// Queues a message with a cancellation period that starts after copying its MIME bytes into the archive.
		/// </summary>
		/// <remarks>
		/// The resulting UTC deadline survives restart. Use the returned ID and deadline together to
		/// cancel or release this particular submission without acting on a later retry.
		/// </remarks>
		/// <param name="account">The sending account.</param>
		/// <param name="source">The caller-owned stream positioned at the outgoing MIME message.</param>
		/// <param name="delay">The time to wait before the dispatcher may claim the message.</param>
		/// <param name="target">The original membership to mark answered on acceptance, or null.</param>
		/// <param name="previous">The draft to retire in the queue transaction, or null.</param>
		/// <returns>The committed Outbox membership and its earliest delivery time.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The delay is negative or the resulting deadline is out of range.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The account, reply target or previous draft identity is invalid.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The previous draft no longer matches the captured revision.
		/// </exception>
		/// <exception cref="IOException">
		/// The outgoing message could not be copied into the archive.
		/// </exception>
		public (ArchiveRow Row, DateTimeOffset SendAt) QueueAfter (Guid account, Stream source, TimeSpan delay, ReplyTarget? target, DraftRevision? previous)
		{
			ArgumentOutOfRangeException.ThrowIfLessThan (delay, TimeSpan.Zero);

			return QueueCore (account, source, null, delay, target, previous);
		}

		(ArchiveRow Row, DateTimeOffset SendAt) QueueCore (Guid account, Stream source, DateTimeOffset? sendAt, TimeSpan delay, ReplyTarget? target, DraftRevision? previous)
		{
			if (account == Guid.Empty)
				throw new ArgumentException ("Select a sending account.", nameof (account));

			ValidateReplyTarget (target);

			var queued = WriteMessages ((tx, paths) => {
				var submission = AppendSubmission (tx, paths, account, source, sendAt, delay);

				if (target != null)
					SaveReplyLink (tx, submission.Row, "submission", null, target);

				RetireDraft (tx, previous, null);

				return submission;
			}, default);

			CleanReplacedDraft (previous);
			SubmissionQueued?.Invoke (this, EventArgs.Empty);

			return queued;
		}

		(ArchiveRow Row, DateTimeOffset SendAt) AppendSubmission (SqliteTransaction tx, List<string> paths, Guid account, Stream source,
			DateTimeOffset? sendAt, TimeSpan delay)
		{
			var row = Append (tx, paths, source.CopyTo, LocalMailbox.Outbox, null, null, false, false, null, default)!;
			var due = sendAt ?? DateTimeOffset.UtcNow + delay;
			using var cmd = tx.Connection!.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = "INSERT INTO submissions(email,account,send_at) VALUES ($id,$account,$due)";
			cmd.Parameters.AddWithValue ("$id", row.EmailId.ToString ("N"));
			cmd.Parameters.AddWithValue ("$account", account);
			cmd.Parameters.AddWithValue ("$due", due.UtcTicks);
			cmd.ExecuteNonQuery ();

			return (row, due);
		}

		/// <summary>
		/// Checks whether this account previously declined or queued a receipt for the original message key.
		/// </summary>
		/// <remarks>
		/// A negative result does not reserve the decision. <see cref="DecideReadReceipt"/> checks
		/// for an existing decision again when recording the response.
		/// </remarks>
		/// <param name="account">The account that would send the receipt.</param>
		/// <param name="original">The same stable message key used by <see cref="DecideReadReceipt"/>.</param>
		/// <returns>True if a decision exists, regardless of whether a queued response was delivered.</returns>
		public bool HasReadReceiptDecision (Guid account, string original)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT 1 FROM read_receipts WHERE account=$account AND original=$original";
			cmd.Parameters.AddWithValue ("$account", account);
			cmd.Parameters.AddWithValue ("$original", original);

			return cmd.ExecuteScalar () != null;
		}

		/// <summary>
		/// Records a receipt decision once and queues its MIME response, or records a decline when response is null.
		/// </summary>
		/// <remarks>
		/// The caller owns the stream. The first decision and any Outbox membership commit together.
		/// The decision survives filing and restart. A repeat call leaves the response stream unread.
		/// </remarks>
		/// <param name="account">The account that would send the receipt.</param>
		/// <param name="original">The stable key identifying the original message within this account.</param>
		/// <param name="response">The readable MIME receipt to queue immediately, or <see langword="null"/> to decline.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="original"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The account identifier or original message key is empty.
		/// </exception>
		/// <exception cref="IOException">
		/// The receipt could not be read or written to the archive.
		/// </exception>
		public void DecideReadReceipt (Guid account, string original, Stream? response)
		{
			if (account == Guid.Empty)
				throw new ArgumentException ("Select a sending account.", nameof (account));
			ArgumentException.ThrowIfNullOrEmpty (original);

			var queued = WriteMessages ((tx, paths) => {
				using var cmd = tx.Connection!.CreateCommand ();

				cmd.Transaction = tx;
				cmd.CommandText = "INSERT INTO read_receipts VALUES ($account,$original) ON CONFLICT DO NOTHING";
				cmd.Parameters.AddWithValue ("$account", account);
				cmd.Parameters.AddWithValue ("$original", original);

				if (cmd.ExecuteNonQuery () == 0 || response == null)
					return false;

				AppendSubmission (tx, paths, account, response, DateTimeOffset.UtcNow, TimeSpan.Zero);
				return true;
			}, default);

			if (queued)
				SubmissionQueued?.Invoke (this, EventArgs.Empty);
		}

		static OutboxSubmission? ReadSubmission (SqliteCommand cmd)
		{
			using var reader = cmd.ExecuteReader ();

			return reader.Read () ? new OutboxSubmission (Guid.ParseExact (reader.GetString (0), "N"), reader.GetGuid (1),
				new DateTimeOffset (reader.GetInt64 (2), TimeSpan.Zero), reader.IsDBNull (3) ? null : reader.GetString (3),
				reader.GetInt32 (4) != 0) { Accepted = reader.GetInt32 (4) == 2 } : null;
		}

		/// <summary>
		/// Atomically claims the oldest eligible submission due by <paramref name="now"/>.
		/// </summary>
		/// <remarks>
		/// Held and already claimed entries are skipped, including accepted entries awaiting filing.
		/// </remarks>
		/// <param name="now">The inclusive cutoff for the scheduled send time.</param>
		/// <returns>The claimed submission, or null when no eligible message is due.</returns>
		public OutboxSubmission? ClaimDueSubmission (DateTimeOffset now)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				UPDATE submissions SET claimed=1 WHERE email=(
					SELECT email FROM submissions WHERE claimed=0 AND error IS NULL AND send_at <= $now
					ORDER BY send_at,email LIMIT 1)
				RETURNING email,account,send_at,error,claimed
				""";
			cmd.Parameters.AddWithValue ("$now", now.UtcTicks);

			return ReadSubmission (cmd);
		}

		/// <summary>
		/// Looks up an Outbox entry, including claimed and held messages.
		/// </summary>
		/// <remarks>
		/// Reading queue state does not reserve the message for sending.
		/// </remarks>
		/// <param name="emailId">The archive-wide message identifier.</param>
		/// <returns>A snapshot of the submission, or null if it is no longer queued or was never queued.</returns>
		public OutboxSubmission? GetSubmission (Guid emailId)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT email,account,send_at,error,claimed FROM submissions WHERE email=$id";
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));

			return ReadSubmission (cmd);
		}

		/// <summary>
		/// Gets the earliest scheduled time among submissions that are neither held nor claimed.
		/// </summary>
		/// <remarks>
		/// A result in the past indicates that work is already due.
		/// </remarks>
		/// <returns>The next eligible send time in UTC, or null if no submission is eligible.</returns>
		public DateTimeOffset? NextSubmissionTime ()
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT min(send_at) FROM submissions WHERE claimed=0 AND error IS NULL";

			return cmd.ExecuteScalar () is long ticks ? new DateTimeOffset (ticks, TimeSpan.Zero) : null;
		}

		/// <summary>
		/// Cancels a pending send before the dispatcher claims it.
		/// </summary>
		/// <remarks>
		/// The deadline check and removal share a write transaction with respect to competing
		/// dispatchers. Cancellation discards the Outbox copy and reply link, not a saved draft.
		/// The caller must retain the editable composition.
		/// </remarks>
		/// <param name="emailId">The archive ID of the queued message.</param>
		/// <param name="sendAt">The original deadline returned when the message was queued.</param>
		/// <returns>True if canceled; false if missing, rescheduled, held or already claimed.</returns>
		public bool TryCancelSubmission (Guid emailId, DateTimeOffset sendAt)
		{
			using var db = OpenDatabase ();
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = """
				SELECT m.uid FROM memberships m JOIN submissions s ON s.email=m.email
				WHERE m.mailbox=$outbox AND s.email=$id AND s.send_at=$due AND s.claimed=0 AND s.error IS NULL
				""";
			cmd.Parameters.AddWithValue ("$outbox", LocalMailbox.Outbox);
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));
			cmd.Parameters.AddWithValue ("$due", sendAt.UtcTicks);

			if (cmd.ExecuteScalar () is not long uid)
				return false;

			RemoveMembership (tx, LocalMailbox.Outbox, uid, false);
			tx.Commit ();
			TryCleanDeletedMessages ();

			return true;
		}

		/// <summary>
		/// Releases a delayed submission for immediate delivery without retrying held mail.
		/// </summary>
		/// <remarks>
		/// Success wakes the dispatcher; it does not imply SMTP acceptance.
		/// </remarks>
		/// <param name="emailId">The archive ID of the queued message.</param>
		/// <param name="sendAt">The original deadline returned when the message was queued.</param>
		/// <returns>True if released; false if missing, rescheduled, held or already claimed.</returns>
		public bool TrySendNow (Guid emailId, DateTimeOffset sendAt)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "UPDATE submissions SET send_at=$now WHERE email=$id AND send_at=$due AND claimed=0 AND error IS NULL";
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));
			cmd.Parameters.AddWithValue ("$due", sendAt.UtcTicks);
			cmd.Parameters.AddWithValue ("$now", DateTimeOffset.UtcNow.UtcTicks);

			if (cmd.ExecuteNonQuery () != 1)
				return false;

			SubmissionQueued?.Invoke (this, EventArgs.Empty);
			return true;
		}

		/// <summary>
		/// Durably records SMTP acceptance independently of the local Sent folder.
		/// </summary>
		/// <remarks>
		/// Record acceptance before attempting filing, so a filing failure cannot cause another delivery attempt.
		/// For replies, this also sets the local Answered flag or queues the remote flag in the same transaction.
		/// </remarks>
		/// <param name="emailId">The archive-wide ID of the claimed submission.</param>
		/// <exception cref="InvalidOperationException">
		/// The submission is missing or unclaimed.
		/// </exception>
		public void MarkSubmissionAccepted (Guid emailId)
		{
			AcceptSubmission (emailId);
		}

		/// <summary>
		/// Lists messages that need filing in Sent, never another SMTP submission.
		/// </summary>
		/// <remarks>
		/// Includes previously accepted entries even after a dispatcher restart.
		/// </remarks>
		/// <returns>Archive-wide message IDs ordered by scheduled time, then by ID.</returns>
		public List<Guid> GetAcceptedSubmissions ()
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT email FROM submissions WHERE claimed=2 ORDER BY send_at,email";

			using var reader = cmd.ExecuteReader ();
			var result = new List<Guid> ();

			while (reader.Read ())
				result.Add (Guid.ParseExact (reader.GetString (0), "N"));

			return result;
		}

		/// <summary>
		/// Moves the claimed submission to Sent and removes its queue state in one transaction.
		/// </summary>
		/// <remarks>
		/// Local filing assigns a new Sent UID, keeps the original MIME bytes, and clears the unread and deleted flags.
		/// </remarks>
		/// <param name="emailId">The archive-wide ID of the message to file locally.</param>
		/// <exception cref="InvalidOperationException">
		/// The submission is not claimed, the Sent folder is missing, or there is not exactly one matching Outbox membership.
		/// </exception>
		public void CompleteSubmission (Guid emailId)
		{
			using var db = OpenDatabase ();
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));
			cmd.CommandText = "DELETE FROM submissions WHERE email=$id AND claimed IN (1,2)";

			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The submission is not claimed.");

			cmd.Parameters.AddWithValue ("$sent", LocalMailbox.Sent);
			cmd.Parameters.AddWithValue ("$outbox", LocalMailbox.Outbox);
			cmd.CommandText = "UPDATE mailboxes SET next_uid=next_uid+1 WHERE id=$sent RETURNING next_uid-1";

			var uid = (long) (cmd.ExecuteScalar () ?? throw new InvalidOperationException ("Missing Sent folder."));

			cmd.Parameters.AddWithValue ("$uid", uid);
			cmd.CommandText = "UPDATE memberships SET mailbox=$sent,uid=$uid,unread=0,deleted=0 WHERE mailbox=$outbox AND email=$id";

			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("Missing or duplicate Outbox membership.");

			tx.Commit ();
		}

		/// <summary>
		/// Releases a claimed submission and holds it for explicit retry.
		/// </summary>
		/// <remarks>
		/// The dispatcher will skip the message until <see cref="RetrySubmission"/> clears the error.
		/// </remarks>
		/// <param name="emailId">The archive-wide ID of the submission being sent.</param>
		/// <param name="error">The reason the attempt failed, stored with the Outbox entry.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="error"/> is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <paramref name="error"/> is empty or whitespace.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The submission is missing, is not claimed for sending, or was already accepted.
		/// </exception>
		public void FailSubmission (Guid emailId, string error)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace (error);

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "UPDATE submissions SET claimed=0,error=$error WHERE email=$id AND claimed=1";
			cmd.Parameters.AddWithValue ("$error", error);
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));

			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The submission is not claimed.");
		}

		/// <summary>
		/// Makes an unclaimed submission immediately eligible, clearing any previous error.
		/// </summary>
		/// <remarks>
		/// Replaces the scheduled send time with the current time and raises <see cref="SubmissionQueued"/>.
		/// </remarks>
		/// <param name="emailId">The archive-wide ID of the submission to retry.</param>
		/// <exception cref="InvalidOperationException">
		/// The submission is missing or claimed, including accepted entries awaiting filing.
		/// </exception>
		public void RetrySubmission (Guid emailId)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "UPDATE submissions SET error=NULL,send_at=$now WHERE email=$id AND claimed=0";
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));
			cmd.Parameters.AddWithValue ("$now", DateTimeOffset.UtcNow.UtcTicks);

			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("Cannot retry a missing or in-flight submission.");

			SubmissionQueued?.Invoke (this, EventArgs.Empty);
		}

		/// <summary>
		/// Holds interrupted submissions whose delivery outcome cannot be determined.
		/// </summary>
		/// <remarks>
		/// Call only on taking exclusive dispatcher ownership, before starting any sends.
		/// Any superseded draft upload left without a server receipt can no longer supply an authorized deletion UID.
		/// </remarks>
		public void RecoverSubmissions ()
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				UPDATE submissions SET claimed=0,error='Delivery status is unknown. Check whether the message arrived before retrying.'
				WHERE claimed=1;
				DELETE FROM draft_revisions WHERE retired=1 AND uploading=1 AND remote_uid=0;
				""";
			cmd.ExecuteNonQuery ();
		}
	}
}
