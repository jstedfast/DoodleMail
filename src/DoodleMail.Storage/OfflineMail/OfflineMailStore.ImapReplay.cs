// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using MailKit;
using MailKit.Net.Imap;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	public sealed partial class OfflineMailStore
	{
		const int ReplayBatchSize = 64;

		/// <summary>
		/// Lists the mailboxes with eligible flag or label work for one account replay pass.
		/// </summary>
		/// <remarks>
		/// Each mailbox appears once, even when several edits are ready. Recheck eligibility
		/// through <see cref="ReplayImapEditsAsync(Guid, Guid, IMailFolder, ImapCapabilities, CancellationToken)"/>
		/// on the authenticated selection. Held edits and filing steps do not request write access.
		/// </remarks>
		/// <returns>Stable keys and current full mailbox names in first eligible edit order.</returns>
		public IReadOnlyList<(Guid Key, string Name)> ReadImapFlagReplayFolders ()
		{
			using var db = Open ();

			return ReadImapFlagReplayFolders (db, long.MaxValue);
		}

		IReadOnlyList<(Guid Key, string Name)> ReadImapFlagReplayFolders (SqliteConnection db, long through)
		{
			using var cmd = db.CreateCommand ();
			var folders = new List<(Guid, string)> ();

			cmd.CommandText = """
				SELECT f.stable,f.name FROM replica r LEFT JOIN (
					SELECT folder_key,min(id) AS first FROM ready_imap_edits
					WHERE filing IS NULL AND NOT gmail_filing AND removal=0 AND last_attempt<=$through GROUP BY folder_key
				) e ON true LEFT JOIN imap_folders f ON f.stable=e.folder_key
				WHERE r.incarnation=$incarnation ORDER BY e.first
				""";
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);
			cmd.Parameters.AddWithValue ("$through", through);
			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The mail replica was replaced.");

			if (!reader.IsDBNull (0)) {
				do {
					folders.Add ((reader.GetGuid (0), reader.GetString (1)));
				} while (reader.Read ());
			}

			return folders;
		}

		/// <summary>
		/// Replays an account's eligible flags, labels, filing and selected removal steps in dependency order.
		/// </summary>
		/// <remarks>
		/// The caller owns and serializes the authenticated client. Either mailbox may be selected on return.
		/// A verified step can unlock another batch in this pass, including in a different mailbox.
		/// Leave unavailable flag targets pending and check an unresolved attempt at most once per pass.
		/// Interrupted mutations remain verification-only. Cancellation does not undo committed batches.
		/// </remarks>
		/// <param name="authenticatedAccount">The caller-verified local account identity of the client.</param>
		/// <param name="client">The borrowed authenticated connection.</param>
		/// <param name="cancellationToken">Cancels network work or an uncommitted local transition.</param>
		/// <returns>The oldest remaining edit, including held work, or null if drained.</returns>
		public async Task<PendingImapEdit?> ReplayImapAccountAsync (Guid authenticatedAccount, IImapClient client,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (client);

			if (authenticatedAccount != accountId)
				throw new InvalidOperationException ("The authenticated account does not own this replica.");

			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			using var lease = AcquireReplay (db);
			var unavailable = new HashSet<Guid> ();
			var first = ReadJournal (db, 1, JournalScope.Ready).FirstOrDefault ();

			if (first != null) {
				long through = first.Revision;
				bool progress;

				do {
					progress = false;

					foreach (var (key, name) in ReadImapFlagReplayFolders (db, through)) {
						if (unavailable.Contains (key))
							continue;

						var folder = await SelectFilingFolderAsync (client, name, null, null, FolderAccess.ReadWrite, cancellationToken).ConfigureAwait (false);

						if (folder == null) {
							unavailable.Add (key);
							continue;
						}

						await ReplayFolderAsync (db, key, folder, client.Capabilities, null, through, cancellationToken).ConfigureAwait (false);
						progress = true;
					}

					while (ReadReplayBatch (db, JournalScope.Filing, through: through) is { Count: > 0 } batch) {
						cancellationToken.ThrowIfCancellationRequested ();

						await ReplayFilingBatchAsync (db, batch, client, cancellationToken).ConfigureAwait (false);
						progress = true;
					}
				} while (progress);
			}

			return ReadJournal (db, 1).FirstOrDefault ()?.Edit;
		}

		/// <summary>
		/// Replays eligible flag and label batches for the selected mailbox, skipping unrelated blocked work.
		/// </summary>
		/// <remarks>
		/// The caller verifies the authenticated account, owns the connection and serializes folder access.
		/// Replay never switches folders. An unsent shared Gmail edit can be rebound by synchronization,
		/// but must still match X-GM-MSGID on this selection. Filing and selected expunge use
		/// <see cref="ReplayImapFilingBatchAsync"/>. Each STORE is durably marked
		/// uncertain before dispatch. Cancellation, disconnect or a crash after that commit leaves verification
		/// work, not permission to resend. No SQLite transaction spans network I/O. Only verified effects
		/// or confirmed obsolescence retire edits. A verified unmet delta rejected temporarily can be
		/// retried on a later call, never in a tight loop within this pass.
		/// </remarks>
		/// <param name="authenticatedAccount">The local identity of the authenticated account.</param>
		/// <param name="folderKey">The stable mailbox key of the selection.</param>
		/// <param name="folder">The caller's read-write selection.</param>
		/// <param name="capabilities">The authenticated connection's current capabilities.</param>
		/// <param name="cancellationToken">Cancels network work or an uncommitted local transition.</param>
		/// <returns>The next eligible edit, the oldest held edit if none are eligible, or null when drained.</returns>
		public Task<PendingImapEdit?> ReplayImapEditsAsync (Guid authenticatedAccount, Guid folderKey, IMailFolder folder,
			ImapCapabilities capabilities, CancellationToken cancellationToken = default)
		{
			return ReplayAsync (authenticatedAccount, folderKey, folder, capabilities, null, cancellationToken);
		}

		/// <summary>
		/// Offers the borrowed IMAP connection to foreground work between bounded batches of compatible edits.
		/// </summary>
		/// <remarks>
		/// The caller owns and serializes the authenticated connection. Each callback runs after a successful
		/// batch commits, with no active IMAP command or SQLite transaction. Replay ownership stays exclusive:
		/// the callback may read or queue edits but must not replay or discard them. Return false if switching
		/// connections or folders. Stopping or cancelling never rolls back a previously verified batch.
		/// </remarks>
		/// <param name="authenticatedAccount">The local identity of the authenticated account.</param>
		/// <param name="folderKey">The stable mailbox key of the selection.</param>
		/// <param name="folder">The caller's read-write selection.</param>
		/// <param name="capabilities">The authenticated connection's current capabilities.</param>
		/// <param name="continueReplay">Services pending foreground work, then returns whether to process another batch.</param>
		/// <param name="cancellationToken">Cancels network work or an uncommitted local transition.</param>
		/// <returns>The next eligible edit, the oldest held edit if none are eligible, or null when drained.</returns>
		public Task<PendingImapEdit?> ReplayImapEditsAsync (Guid authenticatedAccount, Guid folderKey, IMailFolder folder,
			ImapCapabilities capabilities, Func<CancellationToken, Task<bool>> continueReplay, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (continueReplay);

			return ReplayAsync (authenticatedAccount, folderKey, folder, capabilities, continueReplay, cancellationToken);
		}

		async Task<PendingImapEdit?> ReplayAsync (Guid authenticatedAccount, Guid folderKey, IMailFolder folder,
			ImapCapabilities capabilities, Func<CancellationToken, Task<bool>>? continueReplay, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (folder);
			ArgumentNullException.ThrowIfNull (capabilities);
			ArgumentOutOfRangeException.ThrowIfEqual (folderKey, Guid.Empty);

			if (authenticatedAccount != accountId)
				throw new InvalidOperationException ("The authenticated account does not own this replica.");

			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			using var lease = AcquireReplay (db);

			await ReplayFolderAsync (db, folderKey, folder, capabilities, continueReplay, null, cancellationToken).ConfigureAwait (false);
			return NextEdit (db);
		}

		async Task ReplayFolderAsync (SqliteConnection db, Guid folderKey, IMailFolder folder, ImapCapabilities capabilities,
			Func<CancellationToken, Task<bool>>? continueReplay, long? through, CancellationToken cancellationToken)
		{
			do {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!folder.IsOpen || folder.Access != FolderAccess.ReadWrite)
					throw new InvalidOperationException ("Select the IMAP folder read-write before replaying edits.");

				var batch = ReadReplayBatch (db, JournalScope.Flags, folderKey, through ?? long.MaxValue);

				if (batch.Count == 0)
					break;

				var first = batch[0];

				if (first.Name != folder.FullName)
					throw new InvalidOperationException ("The selected mailbox does not match the supplied folder key.");

				// Check each unresolved outcome at most once per pass. Independent work and
				// newly unblocked successors still get a turn on this connection.
				through ??= first.Revision;
				await ReplayBatchAsync (db, batch, folder, capabilities, cancellationToken).ConfigureAwait (false);
			} while (continueReplay == null || await continueReplay (cancellationToken).ConfigureAwait (false));
		}

		List<EditTarget> ReadReplayBatch (SqliteConnection db, JournalScope scope, Guid? folderKey = null, long through = long.MaxValue)
		{
			var batch = new List<EditTarget> ();
			var seen = new HashSet<uint> ();
			int limit = ReplayBatchSize;

			foreach (var target in ReadJournal (db, ReplayBatchSize, scope, folderKey, through)) {
				var edit = target.Edit;

				if (batch.Count == 0) {
					// One durable claim must fit one MailKit command, even for sparse 10-digit UIDs.
					// Reserve 200 of 1000 bytes for syntax and five per UTF-16 unit for a quoted
					// modified UTF-7 name. MailKit always allows at least a 24-byte UID set.
					long nameBytes = 5L * (target.Destination?.Name.Length ?? edit.GmailLabel?.Length ?? 0);

					limit = (int) Math.Clamp ((800 - nameBytes) / 11, 2, ReplayBatchSize);
				} else {
					var first = batch[0].Edit;

					if (edit.GmailFiling != null || edit.FolderKey != first.FolderKey || edit.UniqueId.Validity != first.UniqueId.Validity ||
						edit.State != first.State || edit.Filing?.OperationId != first.Filing?.OperationId ||
						edit.RemovalStep != first.RemovalStep)
						break;

					if (first.Filing == null && (edit.Flag != first.Flag || edit.GmailLabel != first.GmailLabel ||
						edit.Present != first.Present || edit.UnchangedSince != first.UnchangedSince ||
						target.Stale != batch[0].Stale || target.GmailId.HasValue != batch[0].GmailId.HasValue))
						break;
				}

				if (!seen.Add (edit.UniqueId.Id))
					break;

				batch.Add (target);

				if (batch.Count == limit || edit.GmailFiling != null)
					break;
			}

			return batch;
		}

		static async Task<Dictionary<uint, IMessageSummary>> ObserveEditsAsync (IMailFolder folder, UniqueId[] uids,
			FolderVersion version, Selection selection, MessageIdentityModel identityModel, CancellationToken cancellationToken)
		{
			var request = new FetchRequest (MutableFields (identityModel, version));
			var rows = await folder.FetchAsync (uids, request, cancellationToken).ConfigureAwait (false);
			var page = rows.OrderBy (row => row.UniqueId.Id).ToArray ();

			selection.Check (version.Validity, version.Count);
			ValidatePage (version, uids, request, page, identityModel, null, allowMissing: true);

			return page.ToDictionary (row => row.UniqueId.Id);
		}

		static bool Satisfied (PendingImapEdit edit, IMessageSummary row)
		{
			bool present = edit.GmailLabel != null ? row.GMailLabels!.Contains (edit.GmailLabel, StringComparer.Ordinal) :
				(row.Flags!.Value & edit.Flag) != 0;

			return present == edit.Present;
		}

		static Task<IList<UniqueId>> StoreEditsAsync (IMailFolder folder, PendingImapEdit edit, UniqueId[] uids,
			ulong? modseq, CancellationToken cancellationToken)
		{
			var action = edit.Present ? StoreAction.Add : StoreAction.Remove;

			if (edit.GmailLabel != null) {
				var labels = new StoreLabelsRequest (action, [edit.GmailLabel]) { Silent = true, UnchangedSince = modseq };

				return folder.StoreAsync (uids, labels, cancellationToken);
			}

			var flags = new StoreFlagsRequest (action, edit.Flag) { Silent = true, UnchangedSince = modseq };

			return folder.StoreAsync (uids, flags, cancellationToken);
		}

		static bool IsTransientStoreFailure (ImapCommandException exception)
		{
			return exception.ResponseCodes.Any (code => code.Type is ImapResponseCodeType.Unavailable or ImapResponseCodeType.InUse);
		}

		sealed record EditResult (EditTarget Target, IMessageSummary? Row, ImapEditState? State = null,
			string? Problem = null, bool ConfirmedStore = false, ImapRemovalStep? Step = null);

		static bool CanRebase (EditTarget target, IMessageSummary row, FolderVersion version)
		{
			var edit = target.Edit;

			// A MODSEQ covers the whole message. Only patch a bit whose captured
			// value still matches, never a destructive step or a regressing version.
			return edit.RemovalStep == ImapRemovalStep.None && edit.Flag != MessageFlags.Deleted &&
				target.Original.HasValue && target.Original != edit.Present && !Satisfied (edit, row) &&
				version.HighestModSeq != 0 && row.ModSeq > edit.UnchangedSince;
		}

		static EditResult CheckEdit (EditTarget target, IMessageSummary? row, MessageFlags permanent, FolderVersion version)
		{
			var edit = target.Edit;
			bool uncertain = edit.State == ImapEditState.Uncertain;

			if (row == null || row.GMailMessageId != target.GmailId) {
				return new EditResult (target, null, uncertain ? ImapEditState.Uncertain : ImapEditState.Conflict,
					"The original message could not be verified.");
			}

			bool changed = edit.UnchangedSince.HasValue && (version.HighestModSeq == 0 || edit.UnchangedSince != row.ModSeq);

			if (Satisfied (edit, row) && (uncertain || edit.RemovalStep == ImapRemovalStep.None || !changed))
				return new EditResult (target, row);

			if (uncertain)
				return new EditResult (target, row, ImapEditState.Uncertain, "The previous STORE outcome could not be confirmed.");

			if ((edit.Flag & ~permanent) != 0)
				return new EditResult (target, row, ImapEditState.Conflict, "The flag is not permanently writable.");

			if (changed && !CanRebase (target, row, version))
				return new EditResult (target, row, ImapEditState.Conflict, "The message version changed before replay.");

			return new EditResult (target, row, ImapEditState.Uncertain, "Awaiting verification of STORE.");
		}

		async Task ReplayBatchAsync (SqliteConnection db, List<EditTarget> batch, IMailFolder folder,
			ImapCapabilities capabilities, CancellationToken cancellationToken)
		{
			var first = batch[0];
			var edit = first.Edit;
			var version = new FolderVersion (folder.UidValidity, folder.Supports (FolderFeature.ModSequences) ? folder.HighestModSeq : 0,
				folder.UidNext?.Id, folder.Count);
			bool verifyOnly = edit.State == ImapEditState.Uncertain;
			string? problem = null;

			if (first.Stale || (first.MailboxId != null && first.MailboxId != folder.Id)) {
				problem = "The original mailbox, generation or UID is no longer current.";
			} else if (first.IdentityModel != GetImapIdentityModel (capabilities) ||
				first.GmailId.HasValue != (first.IdentityModel == MessageIdentityModel.GmailMessage)) {
				problem = "The server's Gmail identity support changed.";
			} else if (edit.UniqueId.Validity != version.Validity) {
				if (!verifyOnly && edit.RemovalStep == ImapRemovalStep.None) {
					// A fresh selection can reveal a reset before the next inventory. Do not
					// turn a rebindable Gmail edit into a permanent conflict in that window.
					PublishEdits (db, version, batch.Select (item => new EditResult (item, null, ImapEditState.Queued,
						"Synchronize the changed mailbox generation before replay.")).ToList (), cancellationToken);
					return;
				}

				problem = "The original IMAP generation is no longer current.";
			}

			if (problem != null) {
				var blocked = verifyOnly ? ImapEditState.Uncertain : ImapEditState.Conflict;

				PublishEdits (db, version, batch.Select (item => new EditResult (item, null, blocked, problem)).ToList (), cancellationToken);
				return;
			}

			if (!first.Complete)
				throw new InvalidOperationException ("Finish synchronizing this mailbox before replaying its edits.");

			using var selection = new Selection (folder);
			var uids = batch.Select (item => item.Edit.UniqueId).OrderBy (uid => uid.Id).ToArray ();
			var before = await ObserveEditsAsync (folder, uids, version, selection, first.IdentityModel, cancellationToken).ConfigureAwait (false);
			var results = new List<EditResult> ();
			var send = new List<EditTarget> ();
			ulong? modseq = null;

			if (!verifyOnly && edit.RemovalStep == ImapRemovalStep.None &&
				await ReconcileMissingAsync (db, batch, folder, version, selection, before, cancellationToken).ConfigureAwait (false))
				return;

			foreach (var target in batch) {
				var row = before.GetValueOrDefault (target.Edit.UniqueId.Id);
				var result = CheckEdit (target, row, folder.PermanentFlags, version);

				if (!verifyOnly && result.State == ImapEditState.Uncertain) {
					// CONDSTORE can become available after an edit was queued without a version.
					ulong? current = version.HighestModSeq == 0 ? null : row?.ModSeq;

					if (send.Count != 0 && modseq != current)
						break;

					modseq = current;
					send.Add (target);
				}

				results.Add (result);
			}

			PublishEdits (db, version, results, cancellationToken);

			if (send.Count == 0)
				return;

			uids = send.Select (item => item.Edit.UniqueId).OrderBy (uid => uid.Id).ToArray ();
			HashSet<uint>? modified;
			bool transient = false;

			try {
				var rejected = await StoreEditsAsync (folder, edit, uids, modseq, cancellationToken).ConfigureAwait (false);

				modified = rejected.Select (uid => uid.Id).ToHashSet ();

				if (modified.Count != rejected.Count || !modified.IsSubsetOf (uids.Select (uid => uid.Id)))
					throw new InvalidDataException ("MODIFIED did not identify a subset of the dispatched UIDs.");
			} catch (ImapCommandException ex) {
				// A tagged rejection is not evidence about each individual message.
				transient = IsTransientStoreFailure (ex);
				modified = null;
			}

			selection.Check (version.Validity, version.Count);
			var after = await ObserveEditsAsync (folder, uids, version, selection, first.IdentityModel, cancellationToken).ConfigureAwait (false);

			results.Clear ();

			foreach (var target in send) {
				uint uid = target.Edit.UniqueId.Id;
				var row = after.GetValueOrDefault (uid);
				bool applied = modified != null && !modified.Contains (uid);

				if (row?.GMailMessageId != target.GmailId)
					row = null;

				if (row != null && Satisfied (target.Edit, row) && (applied || edit.RemovalStep == ImapRemovalStep.None)) {
					results.Add (new EditResult (target, row, ConfirmedStore: applied && modseq == target.Edit.UnchangedSince));
				} else if (!applied && row != null && edit.RemovalStep == ImapRemovalStep.None &&
					(transient || (modified != null && row.ModSeq > modseq && CanRebase (target, row, version)))) {
					results.Add (new EditResult (target, row, ImapEditState.Queued, "Revalidate the rejected STORE on the next pass."));
				} else if (!applied) {
					results.Add (new EditResult (target, row, ImapEditState.Conflict,
						modified == null ? "The server rejected STORE." : "The server rejected UNCHANGEDSINCE."));
				} else {
					results.Add (new EditResult (target, row, ImapEditState.Uncertain, "STORE succeeded but its effect could not be verified."));
				}
			}

			PublishEdits (db, version, results, cancellationToken);
		}

		void StampJournal (SqliteTransaction tx, long? observationRevision = null)
		{
			using var stamp = Command (tx, """
				UPDATE replica SET revision=revision+1 WHERE incarnation=$incarnation AND ($revision IS NULL OR last_inventory<=$revision)
				""");

			// Inventory changes invalidate network observations but not appends or durable command receipts.
			stamp.Parameters.AddWithValue ("$incarnation", incarnation);
			stamp.Parameters.AddWithValue ("$revision", (object?) observationRevision ?? DBNull.Value);

			if (stamp.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The mail replica changed during the journal update.");
		}

		void PublishEdits (SqliteConnection db, FolderVersion version, List<EditResult> results, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var first = results[0].Target;
			var rows = results.Select (item => item.Row).OfType<IMessageSummary> ().ToArray ();
			using var tx = db.BeginTransaction ();
			using var update = Command (tx, $"""
				UPDATE imap_edits SET state=$state,problem=$problem,removal=$step,
					last_attempt=CASE WHEN state={(int) ImapEditState.Uncertain} OR $state={(int) ImapEditState.Queued}
						THEN (SELECT revision FROM replica) ELSE 0 END
				WHERE stable=$id
				""");
			using var remove = Command (tx, "DELETE FROM imap_edits WHERE stable=$id");
			using var expunge = Command (tx, $"""
				UPDATE imap_edits SET state={(int) ImapEditState.Queued},problem=NULL,removal={(int) ImapRemovalStep.Expunge},
					flag=CASE WHEN filing IS NULL THEN flag ELSE 0 END,present=filing IS NULL,
					last_attempt=0,expected=(SELECT modseq FROM imap_members WHERE id=imap_edits.member)
				WHERE stable=$id AND removal={(int) ImapRemovalStep.MarkDeleted}
				""");
			using var advance = Command (tx, """
				UPDATE imap_edits SET expected=$next,
					original=CASE WHEN flag=$flag AND label IS $label THEN $present ELSE original END
				WHERE member=$member AND expected=$previous AND state=$queued
				""");

			StampJournal (tx, first.Revision);

			if (rows.Length != 0)
				WriteSummaries (tx, first.Mailbox, version, rows, first.IdentityModel, cancellationToken);

			foreach (var result in results) {
				cancellationToken.ThrowIfCancellationRequested ();

				var edit = result.Target.Edit;
				var cmd = result.State.HasValue ? update : edit.RemovalStep == ImapRemovalStep.MarkDeleted ? expunge : remove;

				cmd.Parameters.Clear ();
				cmd.Parameters.AddWithValue ("$id", edit.Id);

				if (result.State.HasValue) {
					cmd.Parameters.AddWithValue ("$state", (int) result.State.Value);
					cmd.Parameters.AddWithValue ("$problem", result.Problem);
					cmd.Parameters.AddWithValue ("$step", (int) (result.Step ?? edit.RemovalStep));
				}

				if (cmd.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("The pending edit no longer exists.");

				// Only our own verified STORE can advance later edits against this occurrence.
				if (result.ConfirmedStore && result.Row?.ModSeq is ulong next && edit.UnchangedSince is ulong previous && next > previous) {
					advance.Parameters.Clear ();
					advance.Parameters.AddWithValue ("$next", next.ToString ("X16", CultureInfo.InvariantCulture));
					advance.Parameters.AddWithValue ("$previous", previous.ToString ("X16", CultureInfo.InvariantCulture));
					advance.Parameters.AddWithValue ("$member", result.Target.Member);
					advance.Parameters.AddWithValue ("$queued", (int) ImapEditState.Queued);
					advance.Parameters.AddWithValue ("$flag", (int) edit.Flag);
					advance.Parameters.AddWithValue ("$label", (object?) edit.GmailLabel ?? DBNull.Value);
					advance.Parameters.AddWithValue ("$present", edit.Present);
					advance.ExecuteNonQuery ();
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();
			tx.Commit ();
		}
	}
}
