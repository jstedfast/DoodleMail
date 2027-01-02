// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	public sealed partial class OfflineMailStore
	{
		/// <summary>
		/// Dispatches or verifies one bounded step of eligible IMAP filing, Gmail filing or selected expunge.
		/// </summary>
		/// <remarks>
		/// The caller owns the authenticated connection and serializes access. This method can leave either
		/// mailbox selected. Without MOVE, a verified COPY, a Deleted flag change and UID EXPUNGE run
		/// on separate calls. A Gmail turn handles one logical message and at most one label delta.
		/// Never uses sequence numbers, CLOSE or mailbox-wide EXPUNGE.
		/// An interrupted command is verification-only, even if the source still exists. No database
		/// transaction spans network I/O. A saved COPYUID survives cancellation of subsequent verification.
		/// </remarks>
		/// <param name="authenticatedAccount">The caller-verified local account identity for this connection.</param>
		/// <param name="client">The authenticated IMAP client for both mailboxes.</param>
		/// <param name="cancellationToken">Cancels network work or an uncommitted verification.</param>
		/// <returns>The next eligible edit, the oldest held edit if none are eligible, or null if drained.</returns>
		public async Task<PendingImapEdit?> ReplayImapFilingBatchAsync (Guid authenticatedAccount, IImapClient client,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (client);

			if (authenticatedAccount != accountId)
				throw new InvalidOperationException ("The authenticated account does not own this replica.");

			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			using var lease = AcquireReplay (db);
			var batch = ReadReplayBatch (db, JournalScope.Filing);

			if (batch.Count != 0)
				await ReplayFilingBatchAsync (db, batch, client, cancellationToken).ConfigureAwait (false);

			return NextEdit (db);
		}

		async Task ReplayFilingBatchAsync (SqliteConnection db, List<EditTarget> batch, IImapClient client, CancellationToken cancellationToken)
		{
			var head = batch[0].Edit;

			if (head.GmailFiling != null) {
				await ReplayGmailFilingAsync (db, batch[0], client, cancellationToken).ConfigureAwait (false);
				return;
			}

			if (head.RemovalStep is ImapRemovalStep.MarkDeleted or ImapRemovalStep.Expunge) {
				await ReplayRemovalAsync (db, batch, client, cancellationToken).ConfigureAwait (false);
				return;
			}

			if (head.State == ImapEditState.Queued) {
				if (!await DispatchFilingAsync (db, batch, client, cancellationToken).ConfigureAwait (false))
					return;

				// The next eligible batch need not be the one that produced this reply.
				var claimed = ReadJournal (db, scope: JournalScope.Claimed, claimed: batch).ToList ();

				if (claimed.Count != batch.Count || claimed.Any (item => item.Edit.State != ImapEditState.Uncertain))
					throw new InvalidOperationException ("The journal no longer contains the dispatched filing batch.");

				batch = claimed;
			}

			await VerifyFilingAsync (db, batch, client, cancellationToken).ConfigureAwait (false);
		}

		static async Task<IMailFolder?> SelectFilingFolderAsync (IImapClient client, string name, string? mailboxId,
			uint? validity, FolderAccess access, CancellationToken cancellationToken, bool reportMissing = false)
		{
			try {
				var folder = await client.GetFolderAsync (name, cancellationToken).ConfigureAwait (false);

				if (folder.FullName != name || !folder.Exists || (folder.Attributes & FolderAttributes.NoSelect) != 0)
					return null;

				await folder.OpenAsync (access, cancellationToken).ConfigureAwait (false);

				if (!folder.IsOpen || folder.UidValidity == 0 || (validity.HasValue && folder.UidValidity != validity) ||
					(mailboxId != null && (!client.Capabilities.Contains (ImapCapability.ObjectID) || folder.Id != mailboxId)) ||
					(access == FolderAccess.ReadWrite && folder.Access != access))
					return null;

				return folder;
			} catch (FolderNotFoundException) when (!reportMissing) {
				return null;
			} catch (ImapCommandException ex) when (ex.ResponseCodes.Any (code => code.Type == ImapResponseCodeType.NoPerm ||
				(!reportMissing && code.Type == ImapResponseCodeType.NonExistent))) {
				return null;
			}
		}

		static UniqueId[] FilingUids (List<EditTarget> batch)
		{
			return batch.Select (item => item.Edit.UniqueId).OrderBy (uid => uid.Id).ToArray ();
		}

		static bool SupportsFiling (ImapCapabilities capabilities)
		{
			return GetImapIdentityModel (capabilities) == MessageIdentityModel.ImapMessage &&
				capabilities.Contains (ImapCapability.UidPlus);
		}

		async Task<bool> DispatchFilingAsync (SqliteConnection db, List<EditTarget> batch, IImapClient client, CancellationToken cancellationToken)
		{
			var first = batch[0];
			var filing = first.Edit.Filing!;
			var target = first.Destination!;
			var stale = batch.Where (item => item.Stale).ToList ();
			bool nativeMove = filing.Move && client.Capabilities.Contains (ImapCapability.Move);
			bool fallback = filing.Move && !nativeMove;

			if (first.IdentityModel != MessageIdentityModel.ImapMessage || !SupportsFiling (client.Capabilities))
				return BlockFiling (db, batch, "Filing requires ordinary IMAP with UIDPLUS.", cancellationToken);

			if (target.Validity != filing.DestinationValidity)
				return BlockFiling (db, batch, "The original destination generation is no longer current.", cancellationToken);

			if (stale.Count != 0)
				return BlockFiling (db, stale, "The original source occurrence is no longer current.", cancellationToken);

			if (!first.Complete || !target.Complete)
				throw new InvalidOperationException ("Finish synchronizing both mailboxes before filing.");

			IMailFolder? destination;

			try {
				destination = await SelectFilingFolderAsync (client, target.Name, target.MailboxId, target.Validity,
					FolderAccess.ReadOnly, cancellationToken, reportMissing: true).ConfigureAwait (false);
			} catch (Exception ex) when (ex is FolderNotFoundException ||
				ex is ImapCommandException failure && failure.ResponseCodes.Any (code => code.Type == ImapResponseCodeType.NonExistent)) {
				using var tx = db.BeginTransaction ();

				StampJournal (tx, first.Revision);

				foreach (var item in batch) {
					cancellationToken.ThrowIfCancellationRequested ();
					DropObsoleteEdit (tx, item.Edit.Id, false);
				}

				tx.Commit ();
				return false;
			}

			if (destination == null)
				return BlockFiling (db, batch, "The destination mailbox, generation or access changed.", cancellationToken);

			uint? next = destination.UidNext?.Id;
			var source = await SelectFilingFolderAsync (client, first.Name, first.MailboxId, filing.SourceUid.Validity,
				filing.Move ? FolderAccess.ReadWrite : FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

			if (source == null || source == destination)
				return BlockFiling (db, batch, "The source mailbox, generation or access changed.", cancellationToken);

			if (fallback && (source.PermanentFlags & MessageFlags.Deleted) == 0)
				return BlockFiling (db, batch, "The source does not permit marking messages Deleted.", cancellationToken);

			var uids = FilingUids (batch);
			var version = new FolderVersion (source.UidValidity, source.Supports (FolderFeature.ModSequences) ? source.HighestModSeq : 0,
				source.UidNext?.Id, source.Count);
			using var selection = new Selection (source);
			var rows = await ObserveEditsAsync (source, uids, version, selection, first.IdentityModel, cancellationToken).ConfigureAwait (false);

			if (await ReconcileMissingAsync (db, batch, source, version, selection, rows, cancellationToken).ConfigureAwait (false))
				return false;

			var conflicts = batch.Where (item => !rows.TryGetValue (item.Edit.UniqueId.Id, out var row) ||
				(item.Edit.UnchangedSince.HasValue && (version.HighestModSeq == 0 || row.ModSeq != item.Edit.UnchangedSince))).ToList ();

			if (conflicts.Count != 0)
				return BlockFiling (db, conflicts, "The source UID disappeared or its version changed before filing.", cancellationToken);

			if (!SupportsFiling (client.Capabilities) || (nativeMove && !client.Capabilities.Contains (ImapCapability.Move)))
				return BlockFiling (db, batch, "IMAP filing capabilities changed during preflight.", cancellationToken);

			// Persist the choice with the claim, not the reply. A future connection's MOVE
			// capability says nothing about which command may already have reached the server.
			var request = new FilingRequest (destination, uids, () => {
				selection.Check (version.Validity, version.Count);
				PublishEdits (db, version, batch.Select (item => new EditResult (item, null, ImapEditState.Uncertain,
					"Awaiting verification of filing.", Step: fallback ? ImapRemovalStep.Copy : ImapRemovalStep.None)).ToList (), cancellationToken);
			}, map => SaveFilingReply (db, batch, map, next));

			try {
				if (nativeMove)
					await source.MoveToAsync (uids, request, cancellationToken).ConfigureAwait (false);
				else
					await source.CopyToAsync (uids, request, cancellationToken).ConfigureAwait (false);
			} catch (Exception ex) when (ex is ImapCommandException or FolderNotFoundException) {
				// Even a tagged MOVE rejection can have removed some source UIDs.
				SaveFilingReply (db, batch, null, next);
			}

			return true;
		}

		bool BlockFiling (SqliteConnection db, List<EditTarget> batch, string problem, CancellationToken cancellationToken)
		{
			PublishEdits (db, default, batch.Select (item => new EditResult (item, null, ImapEditState.Conflict, problem)).ToList (), cancellationToken);
			return false;
		}

		// Consume the per-command map, not the aggregate (which can reorder UID ranges).
		sealed class FilingRequest : CopyRequest, IMoveRequest
		{
			readonly UniqueId[] expected;
			readonly Action claim;
			readonly Action<UniqueIdMap> save;

			/// <summary>
			/// Associates one bounded UID command with its durable claim and reply transactions.
			/// </summary>
			internal FilingRequest (IMailFolder destination, UniqueId[] expected, Action claim, Action<UniqueIdMap> save)
				: base (destination)
			{
				this.expected = expected;
				this.claim = claim;
				this.save = save;
			}

			/// <summary>
			/// Claims only the exact preflighted UID set immediately before dispatch.
			/// </summary>
			public override void OnStarted (IMailFolder folder, IList<UniqueId> uids)
			{
				if (folder.UidValidity != expected[0].Validity || !uids.SequenceEqual (expected))
					throw new InvalidOperationException ("The IMAP command does not match the verified filing batch.");

				claim ();
			}

			/// <summary>
			/// Persists even an empty successful response before any follow-up request or cancellation check.
			/// </summary>
			public override void OnCompleted (IMailFolder folder, UniqueIdMap map)
			{
				save (map);
			}
		}

		static Dictionary<uint, uint> ValidateMapping (List<EditTarget> batch, UniqueIdMap? map, uint? next)
		{
			var mapped = new Dictionary<uint, uint> ();
			var destinations = new HashSet<uint> ();
			var filing = batch[0].Edit.Filing!;
			var requested = batch.Select (item => item.Edit.UniqueId.Id).ToHashSet ();

			if (map == null || map.Source.Count != map.Destination.Count || map.Count > batch.Count)
				return mapped;

			foreach (var (source, destination) in map) {
				if (source.Validity != filing.SourceUid.Validity || !requested.Remove (source.Id) ||
					destination.Validity != filing.DestinationValidity || !destination.IsValid || !destinations.Add (destination.Id)) {
					mapped.Clear ();
					break;
				}

				// UIDNEXT can rule out an already allocated UID, never prove a new one.
				if (!next.HasValue || destination.Id >= next.Value)
					mapped.Add (source.Id, destination.Id);
			}

			return mapped;
		}

		void SaveFilingReply (SqliteConnection db, List<EditTarget> batch, UniqueIdMap? map, uint? next)
		{
			var mapped = ValidateMapping (batch, map, next);
			using var tx = db.BeginTransaction ();
			using var cmd = Command (tx, """
				UPDATE imap_filings AS i SET acknowledged=$ok,uid=CASE WHEN
					NOT EXISTS (SELECT 1 FROM imap_members p WHERE p.folder=i.destination AND p.validity=i.validity AND p.uid=$uid)
					AND NOT EXISTS (SELECT 1 FROM imap_filings other WHERE other.destination=i.destination
						AND other.validity=i.validity AND other.uid=$uid) THEN $uid END
				WHERE i.edit=$edit AND acknowledged IS NULL
					AND EXISTS (SELECT 1 FROM imap_edits WHERE stable=i.edit AND state=$uncertain)
				""");

			// This is evidence about an already dispatched command, not an inventory observation.
			// A concurrent refresh must not throw it away or let it overwrite an occupied UID.
			StampJournal (tx);
			cmd.Parameters.AddWithValue ("$ok", map != null);
			cmd.Parameters.AddWithValue ("$uncertain", (int) ImapEditState.Uncertain);
			var edit = cmd.Parameters.Add ("$edit", SqliteType.Text);
			var uid = cmd.Parameters.Add ("$uid", SqliteType.Integer);

			foreach (var item in batch) {
				edit.Value = item.Edit.Id;
				uid.Value = mapped.TryGetValue (item.Edit.UniqueId.Id, out uint id) ? id : DBNull.Value;

				if (cmd.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("The pending filing no longer matches the command.");
			}

			tx.Commit ();
		}

		static async Task<HashSet<uint>> FindSourceUidsAsync (IMailFolder source, UniqueId[] uids, CancellationToken cancellationToken)
		{
			using var selection = new Selection (source);
			int count = source.Count;
			var found = await source.SearchAsync (SearchQuery.Uids (uids), cancellationToken).ConfigureAwait (false);
			var present = found.Select (uid => uid.Id).ToHashSet ();

			selection.Check (uids[0].Validity, count);

			if (present.Count != found.Count || found.Any (uid => uid.Validity != uids[0].Validity) ||
				!present.IsSubsetOf (uids.Select (uid => uid.Id)))
				throw new InvalidDataException ("The source verification returned unrelated UIDs.");

			return present;
		}

		async Task VerifyFilingAsync (SqliteConnection db, List<EditTarget> batch, IImapClient client, CancellationToken cancellationToken,
			bool expungeRejected = false)
		{
			var first = batch[0];

			if (GetImapIdentityModel (client.Capabilities) != first.IdentityModel)
				throw new InvalidOperationException ("The IMAP identity model changed during filing.");

			var source = await SelectFilingFolderAsync (client, first.Name, first.MailboxId, first.Edit.UniqueId.Validity,
				FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);
			int? sourceCount = source?.Count;
			var present = source == null ? null : await FindSourceUidsAsync (source, FilingUids (batch), cancellationToken).ConfigureAwait (false);
			FolderVersion version = default;
			IMessageSummary[] rows = [];

			if (first.Destination is { } target && first.Edit.Filing is { } filing && target.Validity == filing.DestinationValidity &&
				await SelectFilingFolderAsync (client, target.Name, target.MailboxId, target.Validity, FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false) is { } destination) {
				var mapped = batch.Select (item => item.Edit.Filing!.MappedUid).OfType<UniqueId> ().OrderBy (uid => uid.Id).ToArray ();

				version = new FolderVersion (destination.UidValidity, destination.Supports (FolderFeature.ModSequences) ? destination.HighestModSeq : 0,
					destination.UidNext?.Id, destination.Count);

				if (mapped.Length != 0) {
					using var selection = new Selection (destination);
					var fields = MutableFields (first.IdentityModel, version) | MessageSummaryItems.InternalDate;
					var request = SummaryRequest (fields, client.Capabilities);
					var fetched = await destination.FetchAsync (mapped, request, cancellationToken).ConfigureAwait (false);

					selection.Check (version.Validity, version.Count);
					rows = fetched.OrderBy (row => row.UniqueId.Id).ToArray ();
					ValidatePage (version, mapped, request, rows, first.IdentityModel, null, allowMissing: true);
				}
			}

			PublishFiling (db, batch, present, sourceCount, version, rows, expungeRejected, cancellationToken);
		}

		static void UpdateFilingCoverage (SqliteTransaction tx, long mailbox, uint validity, int? count, int delta)
		{
			// Keep the old MODSEQ as a lower bound, never advance it from targeted observations.
			// A changed UID window needs SEARCH before the next QRESYNC fast path is safe.
			using var cmd = Command (tx, """
				UPDATE imap_folders SET synchronized_count=synchronized_count+$delta,
					complete=coalesce(synchronized_count+$delta=$count,0),
					uidnext=CASE WHEN $delta=0 THEN uidnext END
				WHERE id=$folder AND validity=$validity AND complete=1
				""");

			cmd.Parameters.AddWithValue ("$folder", mailbox);
			cmd.Parameters.AddWithValue ("$validity", validity);
			cmd.Parameters.AddWithValue ("$count", (object?) count ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$delta", delta);
			cmd.ExecuteNonQuery ();
		}

		void PublishFiling (SqliteConnection db, List<EditTarget> batch, HashSet<uint>? present, int? sourceCount, FolderVersion version,
			IMessageSummary[] rows, bool expungeRejected, CancellationToken cancellationToken)
		{
			var first = batch[0];
			var observed = rows.Select (row => row.UniqueId.Id).ToHashSet ();
			using var tx = db.BeginTransaction ();
			using var record = Command (tx, """
				UPDATE imap_filings SET removed=coalesce($removed,removed),delivered=delivered OR $delivered WHERE edit=$edit
				""");
			using var retire = Command (tx, "UPDATE imap_members SET retired=1 WHERE id=$member AND retired=0");
			using var bind = Command (tx, """
				UPDATE imap_edits SET (member,expected,original)=(SELECT id,modseq,(flags & imap_edits.flag)<>0
					FROM imap_members WHERE stable=$result AND retired=0),
					filing=NULL WHERE filing=$edit AND member IS NULL
				""");
			using var hold = Command (tx, """
				UPDATE imap_edits SET state=$state,problem=$problem,last_attempt=(SELECT revision FROM replica) WHERE stable=$edit
				""");
			using var mark = Command (tx, $"""
				UPDATE imap_edits SET removal={(int) ImapRemovalStep.MarkDeleted},flag={(int) MessageFlags.Deleted},
					present=1,state={(int) ImapEditState.Queued},problem=NULL,last_attempt=0
				WHERE stable=$edit AND removal={(int) ImapRemovalStep.Copy}
				""");

			StampJournal (tx, first.Revision);
			int added = rows.Length == 0 ? 0 : WriteSummaries (tx, first.Destination!.Mailbox, version, rows, first.IdentityModel, cancellationToken);
			int retired = 0;

			foreach (var item in batch) {
				cancellationToken.ThrowIfCancellationRequested ();

				var edit = item.Edit;
				var filing = edit.Filing;
				bool? removed = present == null ? null : !present.Contains (edit.UniqueId.Id);
				bool delivered = filing?.MappedUid is UniqueId uid && observed.Contains (uid.Id);

				if (filing != null) {
					record.Parameters.Clear ();
					record.Parameters.AddWithValue ("$edit", edit.Id);
					record.Parameters.AddWithValue ("$removed", (object?) removed ?? DBNull.Value);
					record.Parameters.AddWithValue ("$delivered", delivered);
					record.ExecuteNonQuery ();
				}

				if (removed == true) {
					retire.Parameters.Clear ();
					retire.Parameters.AddWithValue ("$member", item.Member);
					retired += retire.ExecuteNonQuery ();
				}

				if (filing == null ? removed == true : delivered && (!filing.Move || removed == true)) {
					if (filing != null) {
						bind.Parameters.Clear ();
						bind.Parameters.AddWithValue ("$edit", edit.Id);
						bind.Parameters.AddWithValue ("$result", filing.ResultKey);
						bind.ExecuteNonQuery ();
					}

					RemoveEdit (tx, edit.Id);
				} else if (delivered && removed == false && edit.RemovalStep == ImapRemovalStep.Copy) {
					mark.Parameters.Clear ();
					mark.Parameters.AddWithValue ("$edit", edit.Id);

					if (mark.ExecuteNonQuery () != 1)
						throw new InvalidOperationException ("The verified copy no longer matches its cleanup step.");
				} else {
					bool rejected = expungeRejected || filing?.Acknowledged == false;
					string problem = expungeRejected ? "The server rejected UID EXPUNGE." :
						filing == null ? "Removal of the selected UID could not be verified." :
						filing.Acknowledged == false ? "The server rejected filing; check both mailboxes." :
						version.Validity == 0 ? "The destination mailbox, generation or access changed." :
						filing.MappedUid == null ? "No trustworthy COPYUID mapping is available." :
						!delivered ? "The mapped destination UID could not be verified." :
						removed == false ? "The destination was delivered but the source still exists." :
						"Source removal could not be verified.";

					hold.Parameters.Clear ();
					hold.Parameters.AddWithValue ("$edit", edit.Id);
					hold.Parameters.AddWithValue ("$state", (int) (rejected ? ImapEditState.Conflict : ImapEditState.Uncertain));
					hold.Parameters.AddWithValue ("$problem", problem);
					hold.ExecuteNonQuery ();
				}
			}

			UpdateFilingCoverage (tx, first.Mailbox, first.Edit.UniqueId.Validity, sourceCount, -retired);

			if (retired != 0)
				ReconcileMemberships (tx, first.IdentityModel, cancellationToken);

			if (first.Destination is { } destination)
				UpdateFilingCoverage (tx, destination.Mailbox, first.Edit.Filing!.DestinationValidity,
					version.Validity == 0 ? null : version.Count, added);

			cancellationToken.ThrowIfCancellationRequested ();
			tx.Commit ();
		}
	}
}
