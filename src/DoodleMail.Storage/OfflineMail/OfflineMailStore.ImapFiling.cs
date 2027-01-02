// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Imap;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Identifies a synchronized mailbox and the filing capabilities last observed during inventory.
	/// </summary>
	/// <remarks>
	/// These hints are for offline command selection only. Replay checks the live connection and
	/// the identities of both mailboxes before dispatching a mutation.
	/// </remarks>
	/// <param name="Key">The stable replica mailbox key, not a legacy cache key.</param>
	/// <param name="Name">The exact full IMAP name.</param>
	/// <param name="Attributes">Special-use attributes relevant to filing.</param>
	/// <param name="Gmail">Whether the inventory uses Gmail message and label identity.</param>
	/// <param name="UidPlus">Whether the server advertised UIDPLUS.</param>
	/// <param name="Move">Whether the server advertised MOVE.</param>
	public sealed record ImapFilingFolder (Guid Key, string Name, FolderAttributes Attributes, bool Gmail, bool UidPlus, bool Move);

	/// <summary>
	/// Records the independent source and destination outcomes of filing one ordinary IMAP occurrence.
	/// </summary>
	/// <remarks>
	/// Acknowledgment, a valid COPYUID pair and a verified destination are different evidence.
	/// Neither disappearance of the source nor a matching MIME Message-Id proves delivery.
	/// The receipt describes this operation, not the current availability of the result after later edits.
	/// </remarks>
	/// <param name="OperationId">The selection's durable operation key.</param>
	/// <param name="EditId">The individual queue entry, used when discarding a held item.</param>
	/// <param name="SourceKey">The original membership key, retained even after expunge.</param>
	/// <param name="SourceFolderKey">The original mailbox key.</param>
	/// <param name="SourceUid">The exact original UID and generation.</param>
	/// <param name="DestinationFolderKey">The requested mailbox, not a role to resolve again.</param>
	/// <param name="DestinationValidity">The destination generation at queue time.</param>
	/// <param name="Move">True for a requested move (native or staged), false for a copy.</param>
	/// <param name="ResultKey">The reserved destination membership key, provisional until delivery is verified.</param>
	/// <param name="Acknowledged">True for tagged success, false for rejection, null without a durable reply.</param>
	/// <param name="SourceRemoved">Whether the exact source UID was absent on verification, or null if unchecked.</param>
	/// <param name="MappedUid">The validated COPYUID pair's destination, if supplied. Not permission to send a dependent edit.</param>
	/// <param name="Delivered">Whether the mapped destination was observed and bound to the result key.</param>
	/// <param name="Discarded">Whether the user abandoned this intent or its source or destination disappeared before dispatch.</param>
	/// <param name="State">The outstanding state, or null after completion or discard.</param>
	/// <param name="Problem">The reason the item is held, if any.</param>
	public sealed record ImapFilingItem (Guid OperationId, Guid EditId, Guid SourceKey, Guid SourceFolderKey, UniqueId SourceUid,
		Guid DestinationFolderKey, uint DestinationValidity, bool Move, Guid ResultKey, bool? Acknowledged, bool? SourceRemoved,
		UniqueId? MappedUid, bool Delivered, bool Discarded, ImapEditState? State, string? Problem)
	{
		/// <summary>
		/// Gets the outstanding step of a staged move, or None when no source cleanup remains queued.
		/// </summary>
		public ImapRemovalStep RemovalStep { get; init; }
	}

	public sealed partial class OfflineMailStore
	{
		sealed record FilingDestination (long Mailbox, string Name, string? MailboxId, uint Validity, bool Complete);

		const FolderAttributes FilingRoles = FolderAttributes.Inbox | FolderAttributes.Archive | FolderAttributes.All |
			FolderAttributes.Trash | FolderAttributes.Junk | FolderAttributes.Drafts | FolderAttributes.Sent |
			FolderAttributes.Important | FolderAttributes.Flagged;

		static void BindFilingSupport (SqliteCommand cmd, IMailFolder folder, ImapCapabilities capabilities)
		{
			cmd.Parameters.AddWithValue ("$attributes", (int) (folder.Attributes & FilingRoles));
			cmd.Parameters.AddWithValue ("$uidplus", capabilities.Contains (ImapCapability.UidPlus));
			cmd.Parameters.AddWithValue ("$move", capabilities.Contains (ImapCapability.Move));
		}

		/// <summary>
		/// Lists complete mailbox bindings suitable for planning offline filing without selecting a server folder.
		/// </summary>
		/// <remarks>
		/// Excludes unsupported Gmail roles. All Mail and Trash have special semantics and are not user labels.
		/// Queuing still requires a current selection and rechecks the destination in the same transaction.
		/// </remarks>
		/// <returns>The revision and known mailbox roles and stable keys at that revision.</returns>
		public (long Revision, IReadOnlyList<ImapFilingFolder> Folders) ReadImapFilingFolders ()
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();
			var folders = new List<ImapFilingFolder> ();

			cmd.CommandText = """
				SELECT f.stable,f.name,s.attributes,r.identity_model,s.uidplus,s.move,r.revision FROM replica r
				LEFT JOIN (imap_folders f JOIN imap_filing_support s ON s.folder=f.id)
					ON f.complete AND (r.identity_model=$ordinary OR f.gmail_label IS NOT NULL)
				WHERE r.incarnation=$incarnation
				""";
			cmd.Parameters.AddWithValue ("$ordinary", (int) MessageIdentityModel.ImapMessage);
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);
			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The mail replica was replaced.");

			long revision = reader.GetInt64 (6);

			if (!reader.IsDBNull (0)) {
				do {
					folders.Add (new ImapFilingFolder (reader.GetGuid (0), reader.GetString (1), (FolderAttributes) reader.GetInt32 (2),
						(MessageIdentityModel) reader.GetInt32 (3) == MessageIdentityModel.GmailMessage, reader.GetBoolean (4), reader.GetBoolean (5)));
				} while (reader.Read ());
			}

			return (revision, folders);
		}

		const string FilingColumns = """
			i.result,i.operation,i.edit,p.stable,f.stable,p.validity,p.uid,d.stable,i.validity,i.move,
			i.acknowledged,i.removed,i.uid,i.delivered,i.discarded,e.state,e.problem,e.removal
			""";

		static ImapFilingItem ReadFiling (SqliteDataReader reader, int start)
		{
			var source = new UniqueId ((uint) reader.GetInt64 (start + 5), (uint) reader.GetInt64 (start + 6));
			uint validity = (uint) reader.GetInt64 (start + 8);
			UniqueId? mapped = reader.IsDBNull (start + 12) ? null : new UniqueId (validity, (uint) reader.GetInt64 (start + 12));

			return new ImapFilingItem (reader.GetGuid (start + 1), reader.GetGuid (start + 2), reader.GetGuid (start + 3),
				reader.GetGuid (start + 4), source, reader.GetGuid (start + 7), validity, reader.GetBoolean (start + 9),
				reader.GetGuid (start), reader.IsDBNull (start + 10) ? null : reader.GetBoolean (start + 10),
				reader.IsDBNull (start + 11) ? null : reader.GetBoolean (start + 11), mapped, reader.GetBoolean (start + 13),
				reader.GetBoolean (start + 14), reader.IsDBNull (start + 15) ? null : (ImapEditState) reader.GetInt32 (start + 15),
				reader.IsDBNull (start + 16) ? null : reader.GetString (start + 16)) {
				RemovalStep = reader.IsDBNull (start + 17) ? ImapRemovalStep.None : (ImapRemovalStep) reader.GetInt32 (start + 17)
			};
		}

		/// <summary>
		/// Reads this selection's pending items and completed receipts in the original selection order.
		/// </summary>
		/// <param name="operationId">The key returned by <see cref="QueueImapFiling"/>.</param>
		/// <returns>One result per source membership, or an empty list for an unknown operation.</returns>
		public IReadOnlyList<ImapFilingItem> ReadImapFiling (Guid operationId)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();
			var items = new List<ImapFilingItem> ();

			cmd.CommandText = $"""
				SELECT {FilingColumns} FROM replica r LEFT JOIN imap_filings i ON i.operation=$operation
				LEFT JOIN imap_members p ON p.id=i.source LEFT JOIN imap_folders f ON f.id=p.folder
				LEFT JOIN imap_folders d ON d.id=i.destination
				LEFT JOIN imap_edits e ON e.stable=i.edit
				WHERE r.incarnation=$incarnation ORDER BY i.id
				""";
			cmd.Parameters.AddWithValue ("$operation", operationId);
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);
			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The mail replica was replaced.");

			if (reader.IsDBNull (0))
				return items;

			do {
				items.Add (ReadFiling (reader, 0));
			} while (reader.Read ());

			return items;
		}

		/// <summary>
		/// Queues a same-account copy or move from a complete snapshot of ordinary IMAP mail.
		/// </summary>
		/// <remarks>
		/// The entire selection commits with the existing edit queue. Sources remain visible as pending;
		/// a provisional result is not a server UID or an inventory row. Gmail filing requires label
		/// changes rather than independent copies and is not accepted here.
		/// If the original UID or the destination is confirmed gone before dispatch, the unsent item and
		/// its provisional edits are discarded together. An interrupted filing is never discarded this way.
		/// </remarks>
		/// <param name="page">The current snapshot containing every source membership.</param>
		/// <param name="membershipKeys">Distinct occurrence keys in replay order.</param>
		/// <param name="destinationFolderKey">Another synchronized mailbox, including the specific Trash mailbox for trashing.</param>
		/// <param name="move">True for UID MOVE or verified COPY and source cleanup; false for UID COPY alone.</param>
		/// <param name="cancellationToken">Cancels before commit without queuing a prefix.</param>
		/// <returns>The operation key for <see cref="ReadImapFiling"/>.</returns>
		public Guid QueueImapFiling (ImapReplicaPage page, IReadOnlyList<Guid> membershipKeys, Guid destinationFolderKey,
			bool move, CancellationToken cancellationToken = default)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (destinationFolderKey, Guid.Empty);

			var targets = SelectMemberships (page, membershipKeys, cancellationToken);
			var operation = Guid.CreateVersion7 ();
			using var db = Open ();
			using var tx = db.BeginTransaction ();
			using var cmd = Command (tx, """
				INSERT INTO imap_filings(operation,edit,source,destination,validity,move,result)
				SELECT $operation,$edit,p.id,d.id,d.validity,$move,$result
				FROM imap_members p JOIN imap_folders f ON f.id=p.folder JOIN imap_folders d ON d.stable=$destination
				WHERE p.stable=$member AND f.stable=$folder AND f.complete=1 AND f.validity=p.validity
					AND p.validity=$validity AND p.uid=$uid AND p.retired=0 AND d.complete=1 AND f.id<>d.id
					AND (SELECT identity_model FROM replica)=$model;
				INSERT INTO imap_edits(stable,member,filing,expected,flag,present,state)
				SELECT i.edit,p.id,i.edit,p.modseq,0,0,$queued FROM imap_filings i JOIN imap_members p ON p.id=i.source
				WHERE i.edit=$edit;
				""");

			AdvanceRevision (tx, page.Revision, contentRevision: page.ContentRevision);
			cmd.Parameters.AddWithValue ("$operation", operation);
			cmd.Parameters.AddWithValue ("$destination", destinationFolderKey);
			cmd.Parameters.AddWithValue ("$move", move);
			cmd.Parameters.AddWithValue ("$model", (int) MessageIdentityModel.ImapMessage);
			cmd.Parameters.AddWithValue ("$queued", (int) ImapEditState.Queued);
			var edit = cmd.Parameters.Add ("$edit", SqliteType.Text);
			var result = cmd.Parameters.Add ("$result", SqliteType.Text);
			var member = cmd.Parameters.Add ("$member", SqliteType.Text);
			var folder = cmd.Parameters.Add ("$folder", SqliteType.Text);
			var validity = cmd.Parameters.Add ("$validity", SqliteType.Integer);
			var uid = cmd.Parameters.Add ("$uid", SqliteType.Integer);

			foreach (var target in targets) {
				cancellationToken.ThrowIfCancellationRequested ();
				edit.Value = Guid.CreateVersion7 ();
				result.Value = Guid.CreateVersion7 ();
				member.Value = target.Key;
				folder.Value = target.FolderKey;
				validity.Value = target.UniqueId.Validity;
				uid.Value = target.UniqueId.Id;

				if (cmd.ExecuteNonQuery () != 2)
					throw new InvalidOperationException ("Filing requires live occurrences and a different, synchronized ordinary IMAP destination.");
			}

			cancellationToken.ThrowIfCancellationRequested ();
			tx.Commit ();

			return operation;
		}

		/// <summary>
		/// Queues a flag on the provisional result of a pending copy or move, never on its source.
		/// </summary>
		/// <remarks>
		/// Only confirmation of the producer binds the edit to the new UID and MODSEQ. If already
		/// completed, select the confirmed membership from a fresh page instead.
		/// </remarks>
		/// <param name="resultKey">The reserved destination key from <see cref="ReadImapFiling"/>.</param>
		/// <param name="flag">Seen, Flagged, Answered or Draft.</param>
		/// <param name="present">True to add the flag, false to remove it.</param>
		/// <returns>The durable dependent edit key.</returns>
		public Guid QueueImapFilingFlag (Guid resultKey, MessageFlags flag, bool present)
		{
			ValidateFlag (flag);

			var id = Guid.CreateVersion7 ();
			using var db = Open ();
			using var tx = db.BeginTransaction ();
			using var cmd = Command (tx, """
				INSERT INTO imap_edits(stable,filing,flag,present,state)
				SELECT $id,i.edit,$flag,$present,$queued FROM imap_filings i JOIN imap_edits e ON e.stable=i.edit
				WHERE i.result=$result AND e.state<>$conflict;
				""");

			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$result", resultKey);
			cmd.Parameters.AddWithValue ("$flag", (int) flag);
			cmd.Parameters.AddWithValue ("$present", present);
			cmd.Parameters.AddWithValue ("$queued", (int) ImapEditState.Queued);
			cmd.Parameters.AddWithValue ("$conflict", (int) ImapEditState.Conflict);

			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The requested filing result is no longer pending.");

			StampJournal (tx);
			tx.Commit ();
			return id;
		}

		static void DiscardFiling (SqliteTransaction tx, Guid id)
		{
			using var cmd = Command (tx, """
				UPDATE imap_filings SET discarded=1 WHERE edit=$id;
				UPDATE imap_edits SET state=$conflict,problem='The filing result was discarded.'
				WHERE filing=$id AND member IS NULL;
				""");

			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$conflict", (int) ImapEditState.Conflict);
			cmd.ExecuteNonQuery ();
		}
	}
}
