// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	public sealed partial class OfflineMailStore
	{
		static void DiscardGmailFiling (SqliteTransaction tx, Guid id)
		{
			using var cmd = Command (tx, "UPDATE gmail_filings SET discarded=1 WHERE edit=$edit");

			cmd.Parameters.AddWithValue ("$edit", id);

			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The Gmail filing receipt no longer exists.");
		}

		void HoldGmailFiling (SqliteConnection db, EditTarget item, string problem, CancellationToken cancellationToken)
		{
			var state = item.Edit.State == ImapEditState.Uncertain ? ImapEditState.Uncertain : ImapEditState.Conflict;

			PublishEdits (db, default, [new EditResult (item, null, state, problem)], cancellationToken);
		}

		static FolderVersion GmailVersion (IMailFolder folder)
		{
			return new FolderVersion (folder.UidValidity, folder.Supports (FolderFeature.ModSequences) ? folder.HighestModSeq : 0,
				folder.UidNext?.Id, folder.Count);
		}

		// A label observation is not a mailbox locator. Resolve the account-wide ID
		// inside the captured generation and verify the returned UID's own identity.
		static async Task<IMessageSummary?> FindGmailDestinationAsync (IMailFolder folder, EditTarget item, CancellationToken cancellationToken)
		{
			var version = GmailVersion (folder);
			using var selection = new Selection (folder);
			var found = await folder.SearchAsync (SearchQuery.GMailMessageId (item.GmailId!.Value), cancellationToken).ConfigureAwait (false);

			selection.Check (version.Validity, version.Count);

			if (found.Count != 1 || !found[0].IsValid || found[0].Validity != version.Validity)
				return null;

			var fields = MutableFields (item.IdentityModel, version) | MessageSummaryItems.InternalDate;
			var request = new FetchRequest (fields);
			var rows = await folder.FetchAsync (found, request, cancellationToken).ConfigureAwait (false);

			selection.Check (version.Validity, version.Count);
			ValidatePage (version, [found[0]], request, rows.ToArray (), item.IdentityModel, null, allowMissing: true);

			if (rows.Count != 1 || rows[0].GMailMessageId != item.GmailId ||
				!rows[0].GMailLabels!.Contains (item.Edit.GmailFiling!.AddLabel!, StringComparer.Ordinal))
				return null;

			return rows[0];
		}

		static bool MatchesGmailResult (SqliteConnection db, Guid key, long mailbox, UniqueId uid)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT 1 FROM imap_members WHERE stable=$key AND folder=$folder AND validity=$validity AND uid=$uid AND retired=0
				""";
			cmd.Parameters.AddWithValue ("$key", key);
			cmd.Parameters.AddWithValue ("$folder", mailbox);
			cmd.Parameters.AddWithValue ("$validity", uid.Validity);
			cmd.Parameters.AddWithValue ("$uid", uid.Id);

			return cmd.ExecuteScalar () != null;
		}

		async Task ReplayGmailFilingAsync (SqliteConnection db, EditTarget item, IImapClient client, CancellationToken cancellationToken)
		{
			var edit = item.Edit;
			var filing = edit.GmailFiling!;

			if (item.IdentityModel != MessageIdentityModel.GmailMessage || !item.GmailId.HasValue ||
				GetImapIdentityModel (client.Capabilities) != item.IdentityModel) {
				HoldGmailFiling (db, item, "Gmail message identity is unavailable.", cancellationToken);
				return;
			}

			if (edit.State == ImapEditState.Uncertain) {
				await VerifyGmailFilingAsync (db, item, client, GmailLabelEffect.Reconciled, cancellationToken).ConfigureAwait (false);
				return;
			}

			if (item.Destination is { } target) {
				IMailFolder? destination;

				try {
					destination = target.Validity == filing.DestinationValidity ?
						await SelectFilingFolderAsync (client, target.Name, target.MailboxId, target.Validity,
							FolderAccess.ReadOnly, cancellationToken, reportMissing: edit.Present).ConfigureAwait (false) : null;
				} catch (Exception ex) when (ex is FolderNotFoundException ||
					ex is ImapCommandException failure && failure.ResponseCodes.Any (code => code.Type == ImapResponseCodeType.NonExistent)) {
					using var tx = db.BeginTransaction ();

					cancellationToken.ThrowIfCancellationRequested ();

					StampJournal (tx, item.Revision);
					DiscardGmailFiling (tx, edit.Id);
					RemoveEdit (tx, edit.Id);
					tx.Commit ();
					return;
				}

				if (destination == null || GmailFolderLabel (destination) != filing.AddLabel) {
					HoldGmailFiling (db, item, "The Gmail destination, role, generation or access changed.", cancellationToken);
					return;
				}

				if (!edit.Present) {
					var existing = await FindGmailDestinationAsync (destination, item, cancellationToken).ConfigureAwait (false);

					if (existing == null || filing.ResultKey is not Guid key || !MatchesGmailResult (db, key, target.Mailbox, existing.UniqueId)) {
						HoldGmailFiling (db, item, "The verified Gmail destination is no longer current.", cancellationToken);
						return;
					}
				}
			}

			var folder = await SelectFilingFolderAsync (client, item.Name, item.MailboxId, null, FolderAccess.ReadWrite, cancellationToken).ConfigureAwait (false);
			bool originalFolder = filing.SourceFolderKey == edit.FolderKey;

			if (folder == null || item.Stale || (filing.Action == GmailFilingAction.Move && originalFolder &&
				GmailFolderLabel (folder) != (filing.RemoveLabel ?? GmailAll))) {
				HoldGmailFiling (db, item, "The Gmail source, role or access changed.", cancellationToken);
				return;
			}

			if (folder.UidValidity != edit.UniqueId.Validity) {
				PublishEdits (db, default, [new EditResult (item, null, ImapEditState.Queued,
					"Synchronize the changed mailbox generation before replay.")], cancellationToken);
				return;
			}

			var version = GmailVersion (folder);
			using var selection = new Selection (folder);
			UniqueId[] uids = [edit.UniqueId];
			var rows = await ObserveEditsAsync (folder, uids, version, selection, item.IdentityModel, cancellationToken).ConfigureAwait (false);

			if (await ReconcileMissingAsync (db, [item], folder, version, selection, rows, cancellationToken).ConfigureAwait (false))
				return;

			if (!rows.TryGetValue (edit.UniqueId.Id, out var row) || row.GMailMessageId != item.GmailId ||
				GetImapIdentityModel (client.Capabilities) != item.IdentityModel) {
				HoldGmailFiling (db, item, "The Gmail source identity could not be verified.", cancellationToken);
				return;
			}

			if (Satisfied (edit, row)) {
				await VerifyGmailFilingAsync (db, item, client, GmailLabelEffect.Unchanged, cancellationToken).ConfigureAwait (false);
				return;
			}

			if (filing.Action == GmailFilingAction.Move && (edit.Present
				? filing.RemoveLabel != null && (!originalFolder || !row.GMailLabels!.Contains (filing.RemoveLabel, StringComparer.Ordinal))
				: !row.GMailLabels!.Contains (filing.AddLabel!, StringComparer.Ordinal))) {
				HoldGmailFiling (db, item, "The Gmail move no longer has its original source and verified destination.", cancellationToken);
				return;
			}

			var check = CheckEdit (item, row, folder.PermanentFlags, version);

			PublishEdits (db, version, [check], cancellationToken);

			if (check.State != ImapEditState.Uncertain)
				return;

			ulong? modseq = version.HighestModSeq == 0 ? null : row.ModSeq;
			bool rejected, conditional, transient = false;

			try {
				var modified = await StoreEditsAsync (folder, edit, uids, modseq, cancellationToken).ConfigureAwait (false);

				if (modified.Count > 1 || (modified.Count == 1 && modified[0].Id != edit.UniqueId.Id))
					throw new InvalidDataException ("MODIFIED did not identify the dispatched Gmail UID.");

				rejected = conditional = modified.Count != 0;
			} catch (ImapCommandException ex) {
				rejected = true;
				conditional = false;
				transient = IsTransientStoreFailure (ex);
			}

			if (conditional || transient) {
				// A tagged rejection is not proof that the requested delta is still unmet.
				var current = await ObserveEditsAsync (folder, uids, version, selection, item.IdentityModel, cancellationToken).ConfigureAwait (false);

				if (current.TryGetValue (edit.UniqueId.Id, out var observed) && observed.GMailMessageId == item.GmailId &&
					!Satisfied (edit, observed) && (transient || (observed.ModSeq > modseq && CanRebase (item, observed, version)))) {
					PublishEdits (db, version, [new EditResult (item, observed, ImapEditState.Queued,
						"Revalidate the rejected Gmail STORE on the next pass.")], cancellationToken);
					return;
				}
			}

			// Removing the selected label or trashing the message can expunge this
			// very UID. Never reuse the pre-STORE selection as the verification snapshot.
			await VerifyGmailFilingAsync (db, item, client, rejected ? null : GmailLabelEffect.Applied, cancellationToken).ConfigureAwait (false);
		}

		async Task VerifyGmailFilingAsync (SqliteConnection db, EditTarget item, IImapClient client, GmailLabelEffect? effect,
			CancellationToken cancellationToken)
		{
			var edit = item.Edit;
			var filing = edit.GmailFiling!;
			var source = await SelectFilingFolderAsync (client, item.Name, item.MailboxId, edit.UniqueId.Validity,
				FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);
			var sourceCount = source?.Count;
			bool? gone = source == null ? null : !(await FindSourceUidsAsync (source, [edit.UniqueId], cancellationToken).ConfigureAwait (false)).Contains (edit.UniqueId.Id);
			FolderVersion version = default;
			IMessageSummary? row = null;
			bool verified = false;

			if (item.Destination is { } target && target.Validity == filing.DestinationValidity) {
				var destination = await SelectFilingFolderAsync (client, target.Name, target.MailboxId, target.Validity,
					FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

				if (destination != null && GmailFolderLabel (destination) == filing.AddLabel) {
					version = GmailVersion (destination);
					row = await FindGmailDestinationAsync (destination, item, cancellationToken).ConfigureAwait (false);
					verified = row != null && (edit.Present || ((gone == true || edit.FolderKey != filing.SourceFolderKey) &&
						Satisfied (edit, row) && filing.ResultKey is Guid key && MatchesGmailResult (db, key, target.Mailbox, row.UniqueId)));
				}
			} else if (filing.Action == GmailFilingAction.Archive && source != null) {
				version = GmailVersion (source);

				using var selection = new Selection (source);

				if (gone == false) {
					var rows = await ObserveEditsAsync (source, [edit.UniqueId], version, selection, item.IdentityModel, cancellationToken).ConfigureAwait (false);

					row = rows.GetValueOrDefault (edit.UniqueId.Id);
					verified = row != null && row.GMailMessageId == item.GmailId && Satisfied (edit, row);
				} else if (GmailFolderLabel (source) == GmailInbox) {
					var remaining = await source.SearchAsync (SearchQuery.GMailMessageId (item.GmailId!.Value), cancellationToken).ConfigureAwait (false);

					selection.Check (version.Validity, version.Count);
					verified = remaining.Count == 0;
				}
			}

			if (GetImapIdentityModel (client.Capabilities) != item.IdentityModel) {
				PublishEdits (db, default, [new EditResult (item, null, ImapEditState.Uncertain, "Gmail message identity is unavailable.")], cancellationToken);
				return;
			}

			PublishGmailFiling (db, item, version, row, gone, sourceCount, verified, effect, cancellationToken);
		}

		void PublishGmailFiling (SqliteConnection db, EditTarget item, FolderVersion version, IMessageSummary? row,
			bool? gone, int? sourceCount, bool verified, GmailLabelEffect? effect, CancellationToken cancellationToken)
		{
			var edit = item.Edit;
			var filing = edit.GmailFiling!;
			using var tx = db.BeginTransaction ();

			StampJournal (tx, item.Revision);

			int inserted = verified && row != null ? WriteSummaries (tx, item.Destination?.Mailbox ?? item.Mailbox, version, [row], item.IdentityModel, cancellationToken) : 0;
			int retired = 0;

			if (gone == true) {
				using var retire = Command (tx, "UPDATE imap_members SET retired=1 WHERE id=$member AND retired=0");

				retire.Parameters.AddWithValue ("$member", item.Member);
				retired = retire.ExecuteNonQuery ();
			}

			if (verified) {
				RecordGmailEffect (tx, edit, row, effect ?? GmailLabelEffect.Reconciled);
			} else {
				using var hold = Command (tx, """
					UPDATE imap_edits SET state=$state,problem=$problem,last_attempt=(SELECT revision FROM replica) WHERE stable=$edit
					""");
				var state = effect switch {
					null => ImapEditState.Conflict,
					GmailLabelEffect.Unchanged => ImapEditState.Queued,
					_ => ImapEditState.Uncertain
				};

				hold.Parameters.AddWithValue ("$edit", edit.Id);
				hold.Parameters.AddWithValue ("$state", (int) state);
				hold.Parameters.AddWithValue ("$problem", effect == null ? "The server rejected the Gmail label change." :
					"The Gmail filing effect is not yet verified.");

				if (hold.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("The pending Gmail filing no longer exists.");
			}

			UpdateFilingCoverage (tx, item.Mailbox, edit.UniqueId.Validity, sourceCount, -retired);

			if (item.Destination is { } destination)
				UpdateFilingCoverage (tx, destination.Mailbox, filing.DestinationValidity!.Value, version.Validity == 0 ? null : version.Count, inserted);

			if (verified && (!edit.Present || filing.Action == GmailFilingAction.Trash)) {
				using var invalidate = Command (tx, """
					UPDATE imap_folders SET complete=0 WHERE id<>$source AND id<>$destination AND ($trash OR gmail_label=$removed)
						AND EXISTS (SELECT 1 FROM imap_members p JOIN gmail_filings b ON b.message=p.message
							WHERE b.edit=$edit AND p.folder=imap_folders.id AND p.validity=imap_folders.validity AND p.retired=0)
					""");

				invalidate.Parameters.AddWithValue ("$source", item.Mailbox);
				invalidate.Parameters.AddWithValue ("$destination", item.Destination?.Mailbox ?? 0);
				invalidate.Parameters.AddWithValue ("$trash", filing.Action == GmailFilingAction.Trash);
				invalidate.Parameters.AddWithValue ("$removed", (object?) filing.RemoveLabel ?? DBNull.Value);
				invalidate.Parameters.AddWithValue ("$edit", edit.Id);
				invalidate.ExecuteNonQuery ();
			}

			ReconcileMemberships (tx, item.IdentityModel, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			tx.Commit ();
		}

		static void RecordGmailEffect (SqliteTransaction tx, PendingImapEdit edit, IMessageSummary? row, GmailLabelEffect effect)
		{
			var filing = edit.GmailFiling!;

			if (row == null) {
				// A confirmed Inbox absence establishes only this one negative label.
				using var archive = Command (tx, "DELETE FROM gmail_labels WHERE message=(SELECT shared FROM imap_edits WHERE stable=$edit) AND name=$inbox");

				archive.Parameters.AddWithValue ("$edit", edit.Id);
				archive.Parameters.AddWithValue ("$inbox", GmailInbox);
				archive.ExecuteNonQuery ();
			}

			using var record = Command (tx, """
				UPDATE gmail_filings SET added=CASE WHEN $adding THEN $effect ELSE added END,
					removed=CASE WHEN NOT $adding THEN $effect ELSE removed END,
					result=CASE WHEN $adding THEN (SELECT id FROM imap_members p WHERE p.folder=gmail_filings.destination
						AND p.validity=gmail_filings.validity AND p.uid=$uid AND p.message=gmail_filings.message AND p.retired=0) ELSE result END
				WHERE edit=$edit RETURNING result
				""");

			record.Parameters.AddWithValue ("$edit", edit.Id);
			record.Parameters.AddWithValue ("$adding", edit.Present);
			record.Parameters.AddWithValue ("$effect", (int) effect);
			record.Parameters.AddWithValue ("$uid", (object?) row?.UniqueId.Id ?? DBNull.Value);
			var result = record.ExecuteScalar ();

			if (result == null || (edit.Present && result == DBNull.Value))
				throw new InvalidOperationException ("The Gmail filing result could not be bound to its verified occurrence.");

			if (edit.Present && filing.RemoveLabel != null) {
				using var advance = Command (tx, $"""
					UPDATE imap_edits SET present=0,label=$label,original=1,state={(int) ImapEditState.Queued},last_attempt=0,problem=NULL
					WHERE stable=$edit
					""");

				advance.Parameters.AddWithValue ("$label", filing.RemoveLabel);
				advance.Parameters.AddWithValue ("$edit", edit.Id);

				if (advance.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("The pending Gmail move no longer exists.");
			} else {
				RemoveEdit (tx, edit.Id);
			}
		}
	}
}
