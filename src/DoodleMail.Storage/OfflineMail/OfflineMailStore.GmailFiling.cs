// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Identifies a durable Gmail filing intent, independent of mailbox names and localization.
	/// </summary>
	public enum GmailFilingAction
	{
		/// <summary>
		/// Apply a destination label without removing any existing label.
		/// </summary>
		Copy = 0,

		/// <summary>
		/// Verify the destination before removing the selected source label. All Mail has no label to remove.
		/// </summary>
		Move = 1,

		/// <summary>
		/// Remove only the Inbox label, leaving user labels intact.
		/// </summary>
		Archive = 2,

		/// <summary>
		/// Trash the whole Gmail message, not just one placement. This is not permanent deletion.
		/// </summary>
		Trash = 3
	}

	/// <summary>
	/// Describes the evidence for one requested Gmail label addition or removal.
	/// </summary>
	public enum GmailLabelEffect
	{
		/// <summary>
		/// The requested state already held before dispatch; no STORE was needed.
		/// </summary>
		Unchanged = 0,

		/// <summary>
		/// The server accepted a delta and its effect was verified.
		/// </summary>
		Applied = 1,

		/// <summary>
		/// The effect was observed after an ambiguous outcome. Its author is unknown.
		/// </summary>
		Reconciled = 2
	}

	/// <summary>
	/// Tracks the two independent label effects of filing one logical Gmail message.
	/// </summary>
	/// <remarks>
	/// The source is the originally chosen occurrence, not necessarily the UID used for a shared edit.
	/// The result records a verified destination occurrence, never a provisional UID. It is evidence
	/// of delivery, not a guarantee that the occurrence still exists after later changes.
	/// </remarks>
	/// <param name="OperationId">The durable selection key.</param>
	/// <param name="EditId">The journal entry for this message.</param>
	/// <param name="MessageKey">The account-local logical message key.</param>
	/// <param name="SourceKey">The selected membership key.</param>
	/// <param name="SourceFolderKey">The originally selected mailbox.</param>
	/// <param name="SourceUid">The original UID and mailbox generation.</param>
	/// <param name="Action">The requested filing behavior.</param>
	/// <param name="DestinationFolderKey">The captured destination, or null for archive.</param>
	/// <param name="DestinationValidity">The destination generation, or null for archive.</param>
	/// <param name="AddLabel">The exact label to add, if any.</param>
	/// <param name="RemoveLabel">The exact label to remove, if any.</param>
	/// <param name="Added">Evidence for the addition, or null when not requested or not verified.</param>
	/// <param name="Removed">Evidence for the removal, or null when not requested or not verified.</param>
	/// <param name="ResultKey">The verified destination occurrence, if any.</param>
	/// <param name="ResultUid">The destination UID and generation verified for this result, if any.</param>
	/// <param name="Discarded">Whether local intent was abandoned without compensating remote edits.</param>
	/// <param name="State">The outstanding step's status, or null after completion or discard.</param>
	/// <param name="Problem">The reason this step is held or deferred, if any.</param>
	public sealed record GmailFilingItem (Guid OperationId, Guid EditId, Guid MessageKey, Guid SourceKey, Guid SourceFolderKey,
		UniqueId SourceUid, GmailFilingAction Action, Guid? DestinationFolderKey, uint? DestinationValidity, string? AddLabel,
		string? RemoveLabel, GmailLabelEffect? Added, GmailLabelEffect? Removed, Guid? ResultKey, UniqueId? ResultUid,
		bool Discarded, ImapEditState? State, string? Problem);

	public sealed partial class OfflineMailStore
	{
		const string GmailInbox = "\\Inbox";
		const string GmailTrash = "\\Trash";
		const string GmailAll = "\\AllMail";

		/// <summary>
		/// Checks whether a label name can be edited without requesting a Gmail system action.
		/// </summary>
		/// <remarks>
		/// For names from LIST, also exclude special-use mailboxes by their attributes, since
		/// localized mailbox names need not identify their system role.
		/// </remarks>
		public static bool IsGmailUserLabel (string name)
		{
			return !string.IsNullOrWhiteSpace (name) && !name.Any (char.IsControl) && !name.StartsWith ('\\') &&
				!name.Equals ("INBOX", StringComparison.OrdinalIgnoreCase) &&
				!name.StartsWith ("[Gmail]/", StringComparison.OrdinalIgnoreCase) &&
				!name.StartsWith ("[GoogleMail]/", StringComparison.OrdinalIgnoreCase);
		}

		static string? GmailFolderLabel (IMailFolder folder)
		{
			if (folder.FullName.Equals ("INBOX", StringComparison.OrdinalIgnoreCase))
				return GmailInbox;

			if ((folder.Attributes & FolderAttributes.Trash) != 0)
				return GmailTrash;

			if ((folder.Attributes & FolderAttributes.All) != 0)
				return GmailAll;

			if ((folder.Attributes & (FolderAttributes.Drafts | FolderAttributes.Sent | FolderAttributes.Junk |
				FolderAttributes.Flagged | FolderAttributes.Important | FolderAttributes.Archive)) != 0 || !IsGmailUserLabel (folder.FullName))
				return null;

			return folder.FullName;
		}

		/// <summary>
		/// Queues a label-based Gmail filing operation for distinct logical messages in a single local commit.
		/// </summary>
		/// <remarks>
		/// Copy and move accept a synchronized user label or Inbox. Trash requires the synchronized
		/// special-use Trash mailbox. Archive has no destination: All Mail is not an editable label.
		/// Replay with <see cref="ReplayImapFilingBatchAsync"/>. A move from a label requires that
		/// placement until delivery. Once verified, removal can use a surviving occurrence of the same
		/// Gmail message. No destination membership is invented.
		/// </remarks>
		/// <param name="page">The current complete snapshot from which the sources were selected.</param>
		/// <param name="membershipKeys">One selected occurrence per logical message.</param>
		/// <param name="action">The requested label changes.</param>
		/// <param name="destinationFolderKey">The exact destination, omitted for archive.</param>
		/// <param name="cancellationToken">Cancels before commit without queuing a prefix.</param>
		/// <returns>The operation key for <see cref="ReadGmailFiling"/>.</returns>
		public Guid QueueGmailFiling (ImapReplicaPage page, IReadOnlyList<Guid> membershipKeys, GmailFilingAction action,
			Guid? destinationFolderKey = null, CancellationToken cancellationToken = default)
		{
			if (!Enum.IsDefined (action))
				throw new ArgumentOutOfRangeException (nameof (action));

			if ((action == GmailFilingAction.Archive) == destinationFolderKey.HasValue || destinationFolderKey == Guid.Empty)
				throw new ArgumentException ("Specify a destination for every Gmail action except Archive.", nameof (destinationFolderKey));

			var targets = SelectMemberships (page, membershipKeys, cancellationToken);
			var operation = Guid.CreateVersion7 ();
			using var db = Open ();
			using var tx = db.BeginTransaction ();
			using var cmd = Command (tx, """
				INSERT INTO gmail_filings(operation,edit,message,source,action,destination,validity,add_label,remove_label)
				SELECT $operation,$edit,g.message,p.id,$action,d.id,d.validity,d.gmail_label,
					CASE WHEN $archive THEN $inbox WHEN $move AND f.gmail_label<>$all THEN f.gmail_label END
				FROM imap_members p JOIN imap_folders f ON f.id=p.folder JOIN gmail g ON g.message=p.message
				LEFT JOIN imap_folders d ON d.stable=$destination
				WHERE p.stable=$member AND f.stable=$folder AND f.complete=1 AND f.validity=p.validity
					AND p.validity=$validity AND p.uid=$uid AND p.retired=0 AND f.gmail_label<>$trash
					AND ($archive OR (d.complete=1 AND f.id<>d.id AND d.gmail_label<>$all AND (d.gmail_label=$trash)=$trashing))
				ON CONFLICT(operation,message) DO NOTHING;
				INSERT INTO imap_edits(stable,member,shared,expected,flag,label,present,state,original)
				SELECT b.edit,p.id,b.message,p.modseq,0,coalesce(b.add_label,b.remove_label),b.add_label IS NOT NULL,$queued,
					EXISTS (SELECT 1 FROM gmail_labels WHERE message=b.message AND name=coalesce(b.add_label,b.remove_label))
				FROM gmail_filings b JOIN imap_members p ON p.id=b.source WHERE b.edit=$edit;
				""");

			AdvanceRevision (tx, page.Revision, contentRevision: page.ContentRevision);
			cmd.Parameters.AddWithValue ("$operation", operation);
			cmd.Parameters.AddWithValue ("$action", (int) action);
			cmd.Parameters.AddWithValue ("$destination", (object?) destinationFolderKey ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$archive", action == GmailFilingAction.Archive);
			cmd.Parameters.AddWithValue ("$move", action == GmailFilingAction.Move);
			cmd.Parameters.AddWithValue ("$trashing", action == GmailFilingAction.Trash);
			cmd.Parameters.AddWithValue ("$inbox", GmailInbox);
			cmd.Parameters.AddWithValue ("$trash", GmailTrash);
			cmd.Parameters.AddWithValue ("$all", GmailAll);
			cmd.Parameters.AddWithValue ("$queued", (int) ImapEditState.Queued);
			var edit = cmd.Parameters.Add ("$edit", SqliteType.Text);
			var member = cmd.Parameters.Add ("$member", SqliteType.Text);
			var folder = cmd.Parameters.Add ("$folder", SqliteType.Text);
			var validity = cmd.Parameters.Add ("$validity", SqliteType.Integer);
			var uid = cmd.Parameters.Add ("$uid", SqliteType.Integer);

			foreach (var target in targets) {
				cancellationToken.ThrowIfCancellationRequested ();
				edit.Value = Guid.CreateVersion7 ();
				member.Value = target.Key;
				folder.Value = target.FolderKey;
				validity.Value = target.UniqueId.Validity;
				uid.Value = target.UniqueId.Id;

				if (cmd.ExecuteNonQuery () != 2)
					throw new InvalidOperationException ("Select distinct live Gmail messages and a supported filing destination.");
			}

			cancellationToken.ThrowIfCancellationRequested ();

			tx.Commit ();

			return operation;
		}

		const string GmailFilingColumns = """
			b.operation AS gmail_operation,b.edit,m.stable,origin.stable,original_folder.stable,origin.validity,origin.uid,
			b.action,d.stable,b.validity,b.add_label,b.remove_label,b.added,b.removed,result.stable,result.uid,b.discarded,e.state,e.problem
			""";

		static GmailFilingItem ReadGmailFilingItem (SqliteDataReader reader, int start)
		{
			var source = new UniqueId ((uint) reader.GetInt64 (start + 5), (uint) reader.GetInt64 (start + 6));
			uint? validity = reader.IsDBNull (start + 9) ? null : (uint) reader.GetInt64 (start + 9);

			return new GmailFilingItem (reader.GetGuid (start), reader.GetGuid (start + 1), reader.GetGuid (start + 2),
				reader.GetGuid (start + 3), reader.GetGuid (start + 4), source, (GmailFilingAction) reader.GetInt32 (start + 7),
				reader.IsDBNull (start + 8) ? null : reader.GetGuid (start + 8), validity,
				reader.IsDBNull (start + 10) ? null : reader.GetString (start + 10),
				reader.IsDBNull (start + 11) ? null : reader.GetString (start + 11),
				reader.IsDBNull (start + 12) ? null : (GmailLabelEffect) reader.GetInt32 (start + 12),
				reader.IsDBNull (start + 13) ? null : (GmailLabelEffect) reader.GetInt32 (start + 13),
				reader.IsDBNull (start + 14) ? null : reader.GetGuid (start + 14),
				reader.IsDBNull (start + 15) ? null : new UniqueId (validity!.Value, (uint) reader.GetInt64 (start + 15)),
				reader.GetBoolean (start + 16), reader.IsDBNull (start + 17) ? null : (ImapEditState) reader.GetInt32 (start + 17),
				reader.IsDBNull (start + 18) ? null : reader.GetString (start + 18));
		}

		/// <summary>
		/// Reads a Gmail filing selection's outstanding steps and completed receipts in selection order.
		/// </summary>
		/// <param name="operationId">The operation key returned by <see cref="QueueGmailFiling"/>.</param>
		/// <returns>One receipt per selected message, or an empty list for an unknown operation.</returns>
		public IReadOnlyList<GmailFilingItem> ReadGmailFiling (Guid operationId)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();
			var items = new List<GmailFilingItem> ();

			cmd.CommandText = $"""
				SELECT {GmailFilingColumns} FROM replica r LEFT JOIN gmail_filings b ON b.operation=$operation
				LEFT JOIN messages m ON m.id=b.message LEFT JOIN imap_members origin ON origin.id=b.source
				LEFT JOIN imap_folders original_folder ON original_folder.id=origin.folder
				LEFT JOIN imap_folders d ON d.id=b.destination LEFT JOIN imap_members result ON result.id=b.result
				LEFT JOIN imap_edits e ON e.stable=b.edit WHERE r.incarnation=$incarnation ORDER BY b.id
				""";
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);
			cmd.Parameters.AddWithValue ("$operation", operationId);
			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The mail replica was replaced.");

			if (!reader.IsDBNull (0)) {
				do {
					items.Add (ReadGmailFilingItem (reader, 0));
				} while (reader.Read ());
			}

			return items;
		}
	}
}
