// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	public sealed partial class OfflineMailStore
	{
		// Only a never-dispatched producer can take its provisional dependents with it.
		// A COPY that still needs cleanup already has an independent remote effect.
		static void DropObsoleteEdit (SqliteTransaction tx, Guid id, bool sourceGone)
		{
			using var cmd = Command (tx, $"""
				UPDATE imap_filings SET discarded=1,removed=CASE WHEN $gone THEN 1 ELSE removed END
				WHERE edit=$id AND acknowledged IS NULL AND uid IS NULL;
				DELETE FROM imap_edits WHERE state={(int) ImapEditState.Queued}
					AND (stable=$id OR (filing=$id AND member IS NULL));
				""");

			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$gone", sourceGone);

			if (cmd.ExecuteNonQuery () == 0)
				throw new InvalidOperationException ("The obsolete edit no longer matches the journal.");
		}

		static void ReconcileMemberships (SqliteTransaction tx, MessageIdentityModel model, CancellationToken cancellationToken)
		{
			using var find = Command (tx, $"""
				SELECT e.stable,b.id FROM imap_edits e JOIN imap_members p ON p.id=e.member JOIN imap_folders f ON f.id=p.folder
				LEFT JOIN gmail_filings b ON b.edit=e.stable
				WHERE e.state={(int) ImapEditState.Queued} AND p.retired=1 AND p.validity=f.validity
					AND (e.shared IS NULL OR (b.action={(int) GmailFilingAction.Move} AND b.remove_label IS NOT NULL AND b.added IS NULL))
					AND (e.filing IS NULL OR e.removal=0)
				""");
			var obsolete = new List<(Guid Id, bool Gmail)> ();

			using (var reader = find.ExecuteReader ()) {
				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();
					obsolete.Add ((reader.GetGuid (0), !reader.IsDBNull (1)));
				}
			}

			foreach (var (id, gmail) in obsolete) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (gmail)
					DiscardGmailFiling (tx, id);

				DropObsoleteEdit (tx, id, true);
			}

			if (model != MessageIdentityModel.GmailMessage)
				return;

			// Losing one placement is not proof of account-wide deletion. Leave the edit
			// queued if no complete inventory supplies another UID. Preflight checks X-GM-MSGID
			// on the wire before the replacement UID can be claimed.
			using var rebind = Command (tx, $"""
				WITH candidates AS MATERIALIZED (
					SELECT e.id,(SELECT p.id FROM imap_members p JOIN imap_folders f ON f.id=p.folder
						WHERE p.message=e.shared AND p.retired=0 AND p.validity=f.validity AND f.complete=1
							AND (b.action IS NOT {(int) GmailFilingAction.Move} OR b.remove_label IS NULL OR b.added IS NOT NULL OR p.folder=old.folder)
						ORDER BY p.id LIMIT 1) AS replacement
					FROM imap_edits e JOIN imap_members old ON old.id=e.member JOIN imap_folders folder ON folder.id=old.folder
					LEFT JOIN gmail_filings b ON b.edit=e.stable
					WHERE e.shared IS NOT NULL AND e.state={(int) ImapEditState.Queued}
						AND (old.retired OR old.validity<>folder.validity))
				UPDATE imap_edits SET member=p.id,expected=p.modseq,problem=NULL,last_attempt=0
				FROM candidates c JOIN imap_members p ON p.id=c.replacement WHERE imap_edits.id=c.id
				""");

			rebind.ExecuteNonQuery ();
		}

		// A sparse FETCH alone is not an inventory. Confirm missing UIDs with SEARCH
		// in the same live selection before retiring anything or dropping local intent.
		async Task<bool> ReconcileMissingAsync (SqliteConnection db, List<EditTarget> batch, IMailFolder folder,
			FolderVersion version, Selection selection, Dictionary<uint, IMessageSummary> rows, CancellationToken cancellationToken)
		{
			if (rows.Count == batch.Count)
				return false;

			var missing = batch.Where (item => !rows.ContainsKey (item.Edit.UniqueId.Id)).ToList ();
			var found = await FindSourceUidsAsync (folder, FilingUids (missing), cancellationToken).ConfigureAwait (false);

			selection.Check (version.Validity, version.Count);

			if (found.Count == missing.Count)
				return false;

			var first = batch[0];
			using var tx = db.BeginTransaction ();
			using var retire = Command (tx, "UPDATE imap_members SET retired=1 WHERE id=$member AND retired=0");
			var member = retire.Parameters.Add ("$member", SqliteType.Integer);

			StampJournal (tx, first.Revision);

			foreach (var item in missing) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (found.Contains (item.Edit.UniqueId.Id))
					continue;

				member.Value = item.Member;

				if (retire.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("The missing UID no longer matches its occurrence.");
			}

			UpdateFilingCoverage (tx, first.Mailbox, version.Validity, version.Count, found.Count - missing.Count);
			ReconcileMemberships (tx, first.IdentityModel, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();
			tx.Commit ();

			return true;
		}
	}
}
