// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Describes whether an outstanding IMAP edit can be sent or only reconciled.
	/// </summary>
	public enum ImapEditState
	{
		/// <summary>
		/// The current step is unsent or was verifiably unapplied. Replay waits for its dependencies
		/// and an available target, then checks the current server state before dispatch.
		/// </summary>
		Queued = 0,

		/// <summary>
		/// A mutation may have reached the server. Only verify the result; never automatically resend.
		/// </summary>
		Uncertain = 1,

		/// <summary>
		/// A precondition failed or the server refused the change. The confirmed value is visible again.
		/// </summary>
		Conflict = 2
	}

	/// <summary>
	/// The durable step of an ordinary IMAP operation that can permanently remove a membership.
	/// </summary>
	/// <remarks>
	/// These values are stored in the journal. Only a move dispatched as COPY can progress from
	/// delivery to cleanup. An ambiguous native MOVE must never become a separate delete.
	/// </remarks>
	public enum ImapRemovalStep
	{
		/// <summary>
		/// No staged removal. Includes native MOVE, regular copies and flag-only deletion.
		/// </summary>
		None = 0,

		/// <summary>
		/// A fallback move has claimed UID COPY. Verify the destination before touching the source.
		/// </summary>
		Copy = 1,

		/// <summary>
		/// Mark the source of a verified copy or a confirmed Junk or Trash occurrence Deleted,
		/// or verify a previous attempt.
		/// </summary>
		MarkDeleted = 2,

		/// <summary>
		/// Expunge only the selected, verified Deleted UID, or check whether it has disappeared.
		/// </summary>
		Expunge = 3
	}

	/// <summary>
	/// An ordered, unresolved flag, label, filing or selected expunge request.
	/// </summary>
	/// <param name="Id">The durable local operation key.</param>
	/// <param name="MessageKey">The logical message, or an empty key until a filing result is bound.</param>
	/// <param name="MembershipKey">The occurrence currently bound for dispatch, possibly a provisional filing result.</param>
	/// <param name="FolderKey">The stable mailbox key qualifying the UID.</param>
	/// <param name="UniqueId">The mailbox generation and UID, or Invalid for an unbound dependent.</param>
	/// <param name="UnchangedSince">The occurrence's conditional STORE precondition, if known.</param>
	/// <param name="Flag">The system flag to change, or None for a non-STORE step.</param>
	/// <param name="GmailLabel">The exact Gmail label, or null for a flag edit.</param>
	/// <param name="Present">Whether the flag or label should be present after this step. Unused for ordinary IMAP filing.</param>
	/// <param name="State">Whether the edit is queued, uncertain or blocked.</param>
	/// <param name="Problem">The reason this edit is held or deferred, if any.</param>
	public sealed record PendingImapEdit (Guid Id, Guid MessageKey, Guid MembershipKey, Guid FolderKey, UniqueId UniqueId,
		ulong? UnchangedSince, MessageFlags Flag, string? GmailLabel, bool Present, ImapEditState State, string? Problem)
	{
		/// <summary>
		/// Gets the source and destination evidence for a copy or move, or null for a flag or label edit.
		/// </summary>
		public ImapFilingItem? Filing { get; init; }

		/// <summary>
		/// Gets the label effects and verified destination of a Gmail filing step, or null for other edits.
		/// </summary>
		public GmailFilingItem? GmailFiling { get; init; }

		/// <summary>
		/// Gets the current source removal step. The edit state applies to this step only.
		/// </summary>
		public ImapRemovalStep RemovalStep { get; init; }

		/// <summary>
		/// Gets whether this standalone removal also authorized setting Deleted. Unlike
		/// selected expunge, it retains that flag intent through both journal steps.
		/// </summary>
		internal bool Emptying => Filing == null && RemovalStep != ImapRemovalStep.None && Flag == MessageFlags.Deleted;
	}

	public sealed partial class OfflineMailStore
	{
		/// <summary>
		/// Queues one non-deleting system flag change against an occurrence on the supplied page.
		/// </summary>
		/// <remarks>
		/// Gmail Seen and Flagged follow the logical message across verified occurrences until dispatch.
		/// Other flags are occurrence-local.
		/// The page must still describe the current complete snapshot. No network request is made.
		/// </remarks>
		/// <param name="page">The snapshot from which the user chose the occurrence.</param>
		/// <param name="membershipKey">The stable key of the chosen occurrence.</param>
		/// <param name="flag">Seen, Flagged, Answered or Draft.</param>
		/// <param name="present">True to add the flag; false to remove it.</param>
		/// <returns>The committed edit ID.</returns>
		public Guid QueueImapFlag (ImapReplicaPage page, Guid membershipKey, MessageFlags flag, bool present)
		{
			return QueueImapFlagBatch (page, [membershipKey], flag, present)[0];
		}

		/// <summary>
		/// Queues the same flag delta for distinct occurrences in one local commit.
		/// </summary>
		/// <remarks>
		/// The selection commits all or nothing. Each edit has its own replay outcome.
		/// Unsent Gmail Seen and Flagged edits can follow another occurrence of the same message.
		/// Other flags remain occurrence-local and expire when that occurrence is confirmed gone.
		/// </remarks>
		/// <param name="page">The current complete snapshot containing the entire selection.</param>
		/// <param name="membershipKeys">The exact occurrence keys in replay order.</param>
		/// <param name="flag">Seen, Flagged, Answered or Draft.</param>
		/// <param name="present">True to add the flag; false to remove it.</param>
		/// <param name="cancellationToken">Cancels the selection before commit, leaving no partial intent.</param>
		/// <returns>One durable edit ID per selected occurrence, in selection order.</returns>
		public IReadOnlyList<Guid> QueueImapFlagBatch (ImapReplicaPage page, IReadOnlyList<Guid> membershipKeys,
			MessageFlags flag, bool present, CancellationToken cancellationToken = default)
		{
			ValidateFlag (flag);

			return QueueEdits (page, membershipKeys, flag, null, present, cancellationToken);
		}

		static void ValidateFlag (MessageFlags flag)
		{
			if (flag is not (MessageFlags.Seen or MessageFlags.Flagged or MessageFlags.Answered or MessageFlags.Draft))
				throw new ArgumentOutOfRangeException (nameof (flag));
		}

		/// <summary>
		/// Queues a user label addition or removal on the Gmail message behind a selected occurrence.
		/// </summary>
		/// <remarks>
		/// Only the named label is patched. This does not create a folder membership, change an IMAP
		/// keyword or perform a system action such as moving a message to Trash. An unsent edit can
		/// follow the same Gmail message to another verified occurrence if the original disappears.
		/// </remarks>
		/// <param name="page">The current, complete snapshot containing the occurrence.</param>
		/// <param name="membershipKey">The exact occurrence to use when contacting Gmail.</param>
		/// <param name="label">The non-system label name, preserved exactly.</param>
		/// <param name="present">True to add the label; false to remove it.</param>
		/// <returns>The committed edit ID.</returns>
		public Guid QueueGmailLabel (ImapReplicaPage page, Guid membershipKey, string label, bool present)
		{
			return QueueGmailLabelBatch (page, [membershipKey], label, present)[0];
		}

		/// <summary>
		/// Queues a shared Gmail label delta for a selection in one local commit.
		/// </summary>
		/// <remarks>
		/// Each edit follows the account-wide Gmail message ID. No mailbox membership is synthesized.
		/// A stale, missing or non-Gmail occurrence rejects the whole selection.
		/// </remarks>
		/// <param name="page">The current complete snapshot containing the entire selection.</param>
		/// <param name="membershipKeys">Distinct occurrence keys in replay order.</param>
		/// <param name="label">The exact non-system Gmail label name.</param>
		/// <param name="present">True to add the label; false to remove it.</param>
		/// <param name="cancellationToken">Cancels the selection before commit, leaving no partial intent.</param>
		/// <returns>One durable edit ID per selected occurrence, in selection order.</returns>
		public IReadOnlyList<Guid> QueueGmailLabelBatch (ImapReplicaPage page, IReadOnlyList<Guid> membershipKeys,
			string label, bool present, CancellationToken cancellationToken = default)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace (label);

			if (!IsGmailUserLabel (label))
				throw new ArgumentException ("Expected a Gmail user label.", nameof (label));

			return QueueEdits (page, membershipKeys, MessageFlags.None, label, present, cancellationToken);
		}

		ImapReplicaMembership[] SelectMemberships (ImapReplicaPage page, IReadOnlyList<Guid> membershipKeys, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (page);
			ArgumentNullException.ThrowIfNull (membershipKeys);

			cancellationToken.ThrowIfCancellationRequested ();

			if (page.Incarnation != incarnation || !page.IsComplete || !page.IsCurrent)
				throw new InvalidOperationException ("Select an occurrence from a current, complete page of this mail replica.");

			if (membershipKeys.Count == 0)
				throw new ArgumentException ("Select at least one occurrence.", nameof (membershipKeys));

			var available = page.Messages.SelectMany (message => message.Memberships).ToDictionary (m => m.Key);
			var targets = new ImapReplicaMembership[membershipKeys.Count];

			for (int i = 0; i < targets.Length; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!available.Remove (membershipKeys[i], out var target))
					throw new ArgumentException ("An occurrence is missing from the page or selected twice.", nameof (membershipKeys));

				targets[i] = target;
			}

			return targets;
		}

		/// <summary>
		/// Queues setting or clearing the Deleted flag in place on ordinary IMAP occurrences.
		/// </summary>
		/// <remarks>
		/// This is a flag edit only. It never queues an expunge. To move to Trash instead,
		/// use <see cref="QueueImapFiling"/> with the chosen Trash mailbox and move enabled.
		/// </remarks>
		/// <param name="page">The current complete page containing the selection.</param>
		/// <param name="membershipKeys">The exact membership keys in replay order.</param>
		/// <param name="deleted">True to mark Deleted, false to clear the flag.</param>
		/// <param name="cancellationToken">Cancels the selection before commit.</param>
		/// <returns>One durable flag edit key per occurrence.</returns>
		public IReadOnlyList<Guid> QueueImapDeleted (ImapReplicaPage page, IReadOnlyList<Guid> membershipKeys, bool deleted,
			CancellationToken cancellationToken = default)
		{
			return QueueEdits (page, membershipKeys, MessageFlags.Deleted, null, deleted, cancellationToken);
		}

		/// <summary>
		/// Queues permanent removal of selected ordinary IMAP occurrences already marked Deleted.
		/// </summary>
		/// <remarks>
		/// An earlier queued mark is allowed. Replay through <see cref="ReplayImapFilingBatchAsync"/>
		/// requires UIDPLUS and verifies the flag on each exact UID again. It never marks an
		/// unmarked message, temporarily clears unrelated flags or expunges the whole mailbox.
		/// </remarks>
		/// <param name="page">The current complete page showing the selected messages as Deleted.</param>
		/// <param name="membershipKeys">The exact membership keys in replay order.</param>
		/// <param name="cancellationToken">Cancels the entire selection before commit.</param>
		/// <returns>One durable expunge edit key per occurrence.</returns>
		public IReadOnlyList<Guid> QueueImapExpunge (ImapReplicaPage page, IReadOnlyList<Guid> membershipKeys,
			CancellationToken cancellationToken = default)
		{
			return QueueEdits (page, membershipKeys, MessageFlags.None, null, false, cancellationToken, ImapRemovalStep.Expunge);
		}

		const FolderAttributes EmptyRoles = FolderAttributes.Junk | FolderAttributes.Trash;
		const FolderAttributes ProtectedRoles = FolderAttributes.Inbox | FolderAttributes.All | FolderAttributes.Sent |
			FolderAttributes.Drafts | FolderAttributes.Archive | FolderAttributes.NoSelect | FolderAttributes.NonExistent;

		/// <summary>
		/// Commits the confirmed, unfiltered inventory of a Junk or Trash folder for permanent removal.
		/// </summary>
		/// <remarks>
		/// Each occurrence has one durable mark-and-expunge operation. A single transaction
		/// rejects a partial page, a changed revision or a mailbox without UIDPLUS. Replay
		/// rechecks the role and exact generation before either mutation, never later arrivals.
		/// Gmail removals cannot follow the message to a different label.
		/// </remarks>
		/// <returns>The journal identifiers of the selected occurrences.</returns>
		public IReadOnlyList<Guid> QueueImapEmptyFolder (Guid folderKey, ImapReplicaPage page, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (page);

			cancellationToken.ThrowIfCancellationRequested ();

			var members = page.Messages.SelectMany (message => message.Memberships).ToArray ();

			if (members.Any (member => member.FolderKey != folderKey))
				throw new InvalidOperationException ("The selection contains another mailbox.");

			return QueueEdits (page, members.Select (member => member.Key).ToArray (), MessageFlags.Deleted, null, true,
				cancellationToken, ImapRemovalStep.MarkDeleted);
		}

		Guid[] QueueEdits (ImapReplicaPage page, IReadOnlyList<Guid> membershipKeys, MessageFlags flag, string? label,
			bool present, CancellationToken cancellationToken, ImapRemovalStep removal = ImapRemovalStep.None)
		{
			var targets = SelectMemberships (page, membershipKeys, cancellationToken);
			var ids = new Guid[targets.Length];
			using var db = Open ();
			using var tx = db.BeginTransaction ();
			using var cmd = Command (tx, $"""
				INSERT INTO imap_edits(stable,member,shared,expected,flag,label,present,state,removal,original)
				SELECT $id,p.id,CASE WHEN $shared THEN g.message END,p.modseq,$flag,$label,$present,$queued,$removal,
					CASE WHEN $label IS NULL THEN ((p.flags | coalesce(g.flags,0)) & $flag)<>0
						ELSE EXISTS (SELECT 1 FROM gmail_labels WHERE message=g.message AND name=$label) END
				FROM imap_members p JOIN imap_folders f ON f.id=p.folder LEFT JOIN gmail g ON g.message=p.message
				WHERE p.stable=$member AND f.stable=$folder AND f.complete=1 AND f.validity=p.validity
					AND p.validity=$validity AND p.uid=$uid AND p.retired=0 AND ($label IS NULL OR g.message IS NOT NULL)
					AND (NOT $deletion OR (SELECT identity_model FROM replica)={(int) MessageIdentityModel.ImapMessage})
					AND ($removal<>{(int) ImapRemovalStep.Expunge} OR coalesce((SELECT present FROM imap_edits WHERE member=p.id
						AND flag={(int) MessageFlags.Deleted} AND state<>{(int) ImapEditState.Conflict} ORDER BY id DESC LIMIT 1),
						p.flags & {(int) MessageFlags.Deleted})<>0)
				""");

			var id = cmd.Parameters.Add ("$id", SqliteType.Text);
			var member = cmd.Parameters.Add ("$member", SqliteType.Text);
			var folder = cmd.Parameters.Add ("$folder", SqliteType.Text);
			var validity = cmd.Parameters.Add ("$validity", SqliteType.Integer);
			var uid = cmd.Parameters.Add ("$uid", SqliteType.Integer);

			AdvanceRevision (tx, page.Revision, contentRevision: page.ContentRevision);
			bool emptying = removal == ImapRemovalStep.MarkDeleted;

			if (emptying) {
				using var check = Command (tx, $"""
					SELECT f.synchronized_count FROM imap_folders f JOIN imap_filing_support s ON s.folder=f.id
					LEFT JOIN imap_hierarchy h ON h.folder=f.id
					WHERE f.stable=$folder AND f.complete AND s.uidplus AND (s.attributes & {(int) EmptyRoles})<>0
						AND (coalesce(h.attributes,s.attributes) & {(int) EmptyRoles})<>0
						AND ((s.attributes | coalesce(h.attributes,0)) & {(int) ProtectedRoles})=0
					""");

				check.Parameters.AddWithValue ("$folder", targets[0].FolderKey);
				if (check.ExecuteScalar () is not long count || count != targets.Length)
					throw new InvalidOperationException ("Empty Folder requires a complete Junk or Trash inventory and UIDPLUS.");
			}

			cmd.Parameters.AddWithValue ("$shared", label != null || (flag & GmailShared) != 0);
			cmd.Parameters.AddWithValue ("$flag", (int) flag);
			cmd.Parameters.AddWithValue ("$label", (object?) label ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$present", present);
			cmd.Parameters.AddWithValue ("$queued", (int) ImapEditState.Queued);
			cmd.Parameters.AddWithValue ("$removal", (int) removal);
			cmd.Parameters.AddWithValue ("$deletion", !emptying && (flag == MessageFlags.Deleted || removal == ImapRemovalStep.Expunge));

			for (int i = 0; i < targets.Length; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				id.Value = ids[i] = Guid.CreateVersion7 ();
				member.Value = targets[i].Key;
				folder.Value = targets[i].FolderKey;
				validity.Value = targets[i].UniqueId.Validity;
				uid.Value = targets[i].UniqueId.Id;

				if (cmd.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("The selected occurrence is stale or does not support this edit.");
			}

			cancellationToken.ThrowIfCancellationRequested ();
			tx.Commit ();

			return ids;
		}

		sealed record EditTarget (PendingImapEdit Edit, long Revision, long Mailbox, long Member, string Name, string? MailboxId,
			ulong? GmailId, bool Stale, bool Complete, MessageIdentityModel IdentityModel, FilingDestination? Destination, bool? Original);

		enum JournalScope { All, Ready, Flags, Filing, Claimed }

		IEnumerable<EditTarget> ReadJournal (SqliteConnection db, int limit = -1, JournalScope scope = JournalScope.All,
			Guid? folderKey = null, long through = long.MaxValue, List<EditTarget>? claimed = null)
		{
			using var cmd = db.CreateCommand ();
			string selection = scope switch {
				JournalScope.All => "SELECT * FROM imap_edits",
				JournalScope.Ready => "SELECT * FROM ready_imap_edits",
				JournalScope.Flags => "SELECT * FROM ready_imap_edits WHERE folder_key=$folder AND filing IS NULL AND NOT gmail_filing AND removal=0 AND last_attempt<=$through",
				JournalScope.Filing => "SELECT * FROM ready_imap_edits WHERE (filing IS NOT NULL OR gmail_filing OR removal<>0) AND last_attempt<=$through",
				JournalScope.Claimed => "SELECT * FROM imap_edits WHERE stable IN (SELECT value FROM json_each($ids))",
				_ => throw new ArgumentOutOfRangeException (nameof (scope))
			};
			string order = scope is JournalScope.All or JournalScope.Claimed ? "e.id" : "e.last_attempt,e.id";

			cmd.CommandText = $"""
				SELECT r.revision,e.stable,m.stable,p.stable,f.stable,p.validity,p.uid,e.expected,e.flag,e.label,e.present,
					e.state,CASE WHEN e.shared IS NOT NULL AND e.state={(int) ImapEditState.Queued} AND (p.retired OR p.validity<>f.validity)
						THEN 'Waiting for a synchronized occurrence of this Gmail message.' ELSE e.problem END,
					f.id,p.id,f.name,f.mailbox_id,g.remote,p.retired OR p.validity<>f.validity,f.complete,r.identity_model,
					d.id,d.name,d.mailbox_id,d.validity,d.complete,{FilingColumns},e.original,{GmailFilingColumns}
				FROM replica r LEFT JOIN (SELECT * FROM ({selection}) e ORDER BY {order} LIMIT $limit) e ON true
				LEFT JOIN imap_filings i ON i.edit=e.filing LEFT JOIN gmail_filings b ON b.edit=e.stable
				LEFT JOIN imap_members origin ON origin.id=b.source LEFT JOIN imap_members result ON result.id=b.result
				LEFT JOIN imap_folders original_folder ON original_folder.id=origin.folder
				LEFT JOIN imap_folders d ON d.id=coalesce(i.destination,b.destination)
				LEFT JOIN imap_members p ON p.id=e.member
				LEFT JOIN imap_folders f ON f.id=coalesce(p.folder,i.destination) LEFT JOIN messages m ON m.id=p.message
				LEFT JOIN gmail g ON g.message=m.id WHERE r.incarnation=$incarnation ORDER BY {order}
				""";
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);
			cmd.Parameters.AddWithValue ("$limit", limit);

			if (scope == JournalScope.Flags)
				cmd.Parameters.AddWithValue ("$folder", folderKey);

			if (scope is JournalScope.Flags or JournalScope.Filing) {
				cmd.Parameters.AddWithValue ("$through", through);
			} else if (scope == JournalScope.Claimed) {
				ArgumentNullException.ThrowIfNull (claimed);

				var ids = claimed.Select (item => item.Edit.Id.ToString ("D").ToUpperInvariant ()).ToArray ();

				cmd.Parameters.AddWithValue ("$ids", JsonSerializer.Serialize (ids, StorageJson.Default.StringArray));
			}

			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The mail replica was replaced.");

			if (reader.IsDBNull (1))
				yield break;

			int removal = reader.GetOrdinal ("removal");
			int original = reader.GetOrdinal ("original");
			int gmail = reader.GetOrdinal ("gmail_operation");

			do {
				bool bound = !reader.IsDBNull (14);
				var uid = bound ? new UniqueId ((uint) reader.GetInt64 (5), (uint) reader.GetInt64 (6)) : UniqueId.Invalid;
				var destination = reader.IsDBNull (21) ? null : new FilingDestination (reader.GetInt64 (21), reader.GetString (22),
					reader.IsDBNull (23) ? null : reader.GetString (23), (uint) reader.GetInt64 (24), reader.GetBoolean (25));
				var edit = new PendingImapEdit (reader.GetGuid (1), bound ? reader.GetGuid (2) : Guid.Empty,
					bound ? reader.GetGuid (3) : reader.GetGuid (26), reader.GetGuid (4),
					uid, ReadUnsigned (reader, 7), (MessageFlags) reader.GetInt32 (8), reader.IsDBNull (9) ? null : reader.GetString (9),
					reader.GetBoolean (10), (ImapEditState) reader.GetInt32 (11), reader.IsDBNull (12) ? null : reader.GetString (12)) {
					Filing = bound && !reader.IsDBNull (26) ? ReadFiling (reader, 26) : null,
					GmailFiling = reader.IsDBNull (gmail) ? null : ReadGmailFilingItem (reader, gmail),
					RemovalStep = (ImapRemovalStep) reader.GetInt32 (removal)
				};

				yield return new EditTarget (edit, reader.GetInt64 (0), reader.GetInt64 (13), bound ? reader.GetInt64 (14) : 0, reader.GetString (15),
					reader.IsDBNull (16) ? null : reader.GetString (16), ReadUnsigned (reader, 17), !bound || reader.GetBoolean (18), reader.GetBoolean (19),
					(MessageIdentityModel) reader.GetInt32 (20), destination, reader.IsDBNull (original) ? null : reader.GetBoolean (original));
			} while (reader.Read ());
		}

		PendingImapEdit? NextEdit (SqliteConnection db)
		{
			return (ReadJournal (db, 1, JournalScope.Ready).FirstOrDefault () ?? ReadJournal (db, 1).FirstOrDefault ())?.Edit;
		}

		/// <summary>
		/// Reads the oldest outstanding edit for status reporting without materializing the full journal.
		/// </summary>
		/// <returns>The oldest edit, including held work, or null if the journal is empty.</returns>
		public PendingImapEdit? ReadOldestImapEdit ()
		{
			using var db = Open ();

			return ReadJournal (db, 1).FirstOrDefault ()?.Edit;
		}

		/// <summary>
		/// Lists outstanding edits in enqueue order, including held edits whose original UID is no longer live.
		/// </summary>
		/// <remarks>
		/// This is not a dispatch list. Earlier edits block the same occurrence, shared Gmail message
		/// or provisional result, but do not block independent work. A missing Gmail placement alone
		/// does not establish that the logical message has been deleted.
		/// </remarks>
		/// <returns>The account's durable edit queue at one local revision.</returns>
		public IReadOnlyList<PendingImapEdit> ReadPendingImapEdits ()
		{
			using var db = Open ();

			return ReadJournal (db).Select (item => item.Edit).ToArray ();
		}

		// Process exit releases ownership without turning an interrupted mutation back into a queued edit.
		static FileStream AcquireReplay (SqliteConnection db)
		{
			return new FileStream (db.DataSource + ".replay", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
		}

		/// <summary>
		/// Abandons a held edit or the oldest local intent without undoing any remote effect or removing later edits.
		/// </summary>
		/// <remarks>
		/// An uncertain command may already have succeeded. Discard never sends a compensating command.
		/// Discarding a filing holds its unbound dependents for review and preserves the receipt.
		/// </remarks>
		/// <param name="id">The operation ID shown to the user.</param>
		/// <param name="state">The state the user reviewed, which must not have changed.</param>
		public void DiscardImapEdit (Guid id, ImapEditState state)
		{
			DiscardImapEdit (id, state, null);
		}

		/// <summary>
		/// Abandons a reviewed held edit or the first queued edit only if its target, step and evidence
		/// are unchanged. Does not undo any effects on the server or remove dependent edits.
		/// </summary>
		/// <remarks>
		/// A move can progress from copying to source cleanup without changing its ID or queue state.
		/// Compare the whole receipt under the replay lease before accepting a dialog's confirmation.
		/// </remarks>
		/// <param name="reviewed">The exact edit returned by <see cref="ReadPendingImapEdits"/>.</param>
		public void DiscardImapEdit (PendingImapEdit reviewed)
		{
			ArgumentNullException.ThrowIfNull (reviewed);

			DiscardImapEdit (reviewed.Id, reviewed.State, reviewed);
		}

		void DiscardImapEdit (Guid id, ImapEditState state, PendingImapEdit? reviewed)
		{
			using var db = Open ();
			using var lease = AcquireReplay (db);
			var target = state == ImapEditState.Queued ? ReadJournal (db, 1).FirstOrDefault () :
				ReadJournal (db).FirstOrDefault (item => item.Edit.Id == id);

			if (target == null || target.Edit.Id != id || target.Edit.State != state || reviewed != null &&
				(target.Edit != reviewed || target.Edit.UniqueId.Validity != reviewed.UniqueId.Validity))
				throw new InvalidOperationException ("The pending edit no longer matches the reviewed operation.");

			using var tx = db.BeginTransaction ();

			AdvanceRevision (tx, target.Revision);

			if (target.Edit.Filing != null)
				DiscardFiling (tx, id);

			if (target.Edit.GmailFiling != null)
				DiscardGmailFiling (tx, id);

			RemoveEdit (tx, id);
			tx.Commit ();
		}

		static void RemoveEdit (SqliteTransaction tx, Guid id)
		{
			using var cmd = Command (tx, "DELETE FROM imap_edits WHERE stable=$id");

			cmd.Parameters.AddWithValue ("$id", id);

			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The pending edit no longer exists.");
		}
	}
}
