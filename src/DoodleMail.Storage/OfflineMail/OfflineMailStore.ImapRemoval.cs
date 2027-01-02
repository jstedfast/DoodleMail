// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Imap;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	public sealed partial class OfflineMailStore
	{
		// A receipt proves delivery at one point in time, not that the copy still exists.
		static async Task<List<EditTarget>> FindUnsafeCopiesAsync (SqliteConnection db, List<EditTarget> batch,
			FilingDestination target, IImapClient client, CancellationToken cancellationToken)
		{
			var first = batch[0];
			var mapped = batch.Select (item => item.Edit.Filing?.MappedUid).OfType<UniqueId> ().OrderBy (uid => uid.Id).ToArray ();

			if (mapped.Length != batch.Count || mapped.Any (uid => uid.Validity != target.Validity) ||
				batch.Any (item => item.Edit.Filing is not { Move: true, Delivered: true, Acknowledged: true }))
				return batch;

			var folder = await SelectFilingFolderAsync (client, target.Name, target.MailboxId, target.Validity,
				FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

			if (folder == null)
				return batch;

			var version = new FolderVersion (folder.UidValidity, folder.Supports (FolderFeature.ModSequences) ? folder.HighestModSeq : 0,
				folder.UidNext?.Id, folder.Count);
			using var selection = new Selection (folder);
			var rows = await ObserveEditsAsync (folder, mapped, version, selection, first.IdentityModel, cancellationToken).ConfigureAwait (false);
			var known = ReadKnownUids (db, target.Mailbox, target.Validity, cancellationToken, mapped.Select (uid => (long) uid.Id));

			return batch.Where (item => item.Edit.Filing?.MappedUid is not UniqueId uid || !known.Contains (uid.Id) ||
				!rows.TryGetValue (uid.Id, out var row) || (row.Flags & MessageFlags.Deleted) != 0).ToList ();
		}

		void HoldRemoval (SqliteConnection db, List<EditTarget> batch, string problem, CancellationToken cancellationToken)
		{
			var state = batch[0].Edit.State == ImapEditState.Uncertain ? ImapEditState.Uncertain : ImapEditState.Conflict;

			PublishEdits (db, default, batch.Select (item => new EditResult (item, null, state, problem)).ToList (), cancellationToken);
		}

		static bool SupportsRemoval (EditTarget target, ImapCapabilities capabilities)
		{
			return capabilities.Contains (ImapCapability.UidPlus) && GetImapIdentityModel (capabilities) == target.IdentityModel &&
				(target.IdentityModel == MessageIdentityModel.ImapMessage || target.Edit.Emptying);
		}

		async Task ReplayRemovalAsync (SqliteConnection db, List<EditTarget> batch, IImapClient client, CancellationToken cancellationToken)
		{
			var first = batch[0];
			var edit = first.Edit;

			if (edit.RemovalStep == ImapRemovalStep.Expunge && edit.State == ImapEditState.Uncertain) {
				await VerifyFilingAsync (db, batch, client, cancellationToken).ConfigureAwait (false);
				return;
			}

			if (!SupportsRemoval (first, client.Capabilities)) {
				HoldRemoval (db, batch, "Selected removal requires the original IMAP identity model and UIDPLUS.", cancellationToken);
				return;
			}

			var unsafeCopies = first.Destination is { } target ?
				await FindUnsafeCopiesAsync (db, batch, target, client, cancellationToken).ConfigureAwait (false) : null;
			var folder = await SelectFilingFolderAsync (client, first.Name, first.MailboxId, edit.UniqueId.Validity,
				FolderAccess.ReadWrite, cancellationToken).ConfigureAwait (false);

			if (folder == null || edit.Emptying && ((folder.Attributes & EmptyRoles) == 0 ||
				(folder.Attributes & ProtectedRoles) != 0 || (folder.PermanentFlags & MessageFlags.Deleted) == 0)) {
				HoldRemoval (db, batch, "The source mailbox, generation or access changed before removal.", cancellationToken);
				return;
			}

			var uids = FilingUids (batch);
			var present = await FindSourceUidsAsync (folder, uids, cancellationToken).ConfigureAwait (false);

			// Reconcile source loss even when the corresponding copy has also disappeared.
			// Leave unaffected siblings queued, not claimed or conflicted.
			if (present.Count != batch.Count) {
				var missing = batch.Where (item => !present.Contains (item.Edit.UniqueId.Id)).ToList ();

				await VerifyFilingAsync (db, missing, client, cancellationToken).ConfigureAwait (false);
				return;
			}

			if (unsafeCopies is { Count: > 0 }) {
				HoldRemoval (db, unsafeCopies, "The verified destination copy is missing, marked Deleted or no longer current.", cancellationToken);
				return;
			}

			if (batch.Any (item => item.Stale) || !SupportsRemoval (first, client.Capabilities)) {
				HoldRemoval (db, batch, "The source or IMAP capabilities changed before removal.", cancellationToken);
				return;
			}

			if (!first.Complete)
				throw new InvalidOperationException ("Finish synchronizing the source before removal.");

			if (edit.RemovalStep == ImapRemovalStep.MarkDeleted) {
				await ReplayBatchAsync (db, batch, folder, client.Capabilities, cancellationToken).ConfigureAwait (false);
				return;
			}

			var version = new FolderVersion (folder.UidValidity, folder.Supports (FolderFeature.ModSequences) ? folder.HighestModSeq : 0,
				folder.UidNext?.Id, folder.Count);
			using var selection = new Selection (folder);
			var rows = await ObserveEditsAsync (folder, uids, version, selection, first.IdentityModel, cancellationToken).ConfigureAwait (false);
			var conflicts = new List<EditResult> ();

			foreach (var item in batch) {
				var row = rows.GetValueOrDefault (item.Edit.UniqueId.Id);

				if (row?.GMailMessageId != item.GmailId)
					row = null;

				if (row == null || (row.Flags & MessageFlags.Deleted) == 0 ||
					(item.Edit.UnchangedSince.HasValue && (version.HighestModSeq == 0 || row.ModSeq != item.Edit.UnchangedSince)))
					conflicts.Add (new EditResult (item, row, ImapEditState.Conflict, "The source changed or is no longer marked Deleted."));
			}

			if (conflicts.Count != 0) {
				PublishEdits (db, version, conflicts, cancellationToken);
				return;
			}

			// Without UIDPLUS MailKit emulates selected expunge by changing other messages'
			// flags and expunging the whole mailbox. Never enter that path.
			if (!SupportsRemoval (first, client.Capabilities)) {
				HoldRemoval (db, batch, "UIDPLUS is no longer available for selected expunge.", cancellationToken);
				return;
			}

			var request = new SelectedExpunge (uids, () => {
				selection.Check (version.Validity, version.Count);
				PublishEdits (db, version, batch.Select (item => new EditResult (item, null, ImapEditState.Uncertain,
					"Awaiting verification of UID EXPUNGE.")).ToList (), cancellationToken);
			});
			bool rejected = false;

			try {
				await folder.ExpungeAsync (uids, request, cancellationToken).ConfigureAwait (false);
			} catch (ImapCommandException) {
				rejected = true;
			}

			await VerifyFilingAsync (db, batch, client, cancellationToken, rejected).ConfigureAwait (false);
		}

		sealed class SelectedExpunge : ExpungeRequest
		{
			readonly UniqueId[] expected;
			readonly Action claim;

			/// <summary>
			/// Associates the verified selection with its durable dispatch claim.
			/// </summary>
			internal SelectedExpunge (UniqueId[] expected, Action claim)
			{
				this.expected = expected;
				this.claim = claim;
			}

			/// <summary>
			/// Claims only a single command containing exactly the verified UIDs in the original generation.
			/// </summary>
			public override void OnStarted (IMailFolder folder, IList<UniqueId> uids)
			{
				if (folder.UidValidity != expected[0].Validity || !uids.SequenceEqual (expected))
					throw new InvalidOperationException ("The UID EXPUNGE command does not match the verified selection.");

				claim ();
			}
		}
	}
}
