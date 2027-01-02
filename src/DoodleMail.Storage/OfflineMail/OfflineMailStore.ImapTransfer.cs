// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage
{
	/// <summary>
	/// Identifies a synchronized mailbox across a transfer between independent stores.
	/// </summary>
	/// <remarks>
	/// The account, database incarnation, folder key and UIDVALIDITY are independent.
	/// Verify the server name, MAILBOXID (when available), capabilities and generation
	/// on the live selection too. A Gmail label is not an ordinary IMAP membership.
	/// </remarks>
	public sealed record ImapTransferFolder (Guid Account, Guid Incarnation, Guid Key, string Name, uint Validity,
		string? MailboxId, bool UidPlus, bool Gmail, string? Label);

	public sealed partial class OfflineMailStore
	{
		/// <summary>
		/// Checks a captured transfer endpoint against its current inventory and, for a
		/// source, the original selection's inventory and search evidence revisions.
		/// </summary>
		/// <remarks>
		/// This read never advances a revision, dispatches edits or creates a membership.
		/// It does not substitute for checking the actual selected server mailbox.
		/// </remarks>
		public bool IsImapTransferCurrent (ImapTransferFolder folder, ImapReplicaPage? selection)
		{
			if (folder.Account != AccountId || folder.Incarnation != incarnation || folder.Validity == 0 ||
				selection != null && (selection.Incarnation != incarnation || !selection.IsComplete || !selection.IsCurrent))
				return false;

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT r.revision,r.content_revision,r.identity_model,s.uidplus,f.gmail_label
				FROM replica r JOIN imap_folders f ON f.stable=$key JOIN imap_filing_support s ON s.folder=f.id
				WHERE r.incarnation=$incarnation AND f.complete AND f.name=$name AND f.validity=$validity AND f.mailbox_id IS $mailbox
				""";
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);
			cmd.Parameters.AddWithValue ("$key", folder.Key);
			cmd.Parameters.AddWithValue ("$name", folder.Name);
			cmd.Parameters.AddWithValue ("$validity", folder.Validity);
			cmd.Parameters.AddWithValue ("$mailbox", (object?) folder.MailboxId ?? DBNull.Value);

			using var reader = cmd.ExecuteReader ();

			return reader.Read () && (selection == null || selection.Revision == reader.GetInt64 (0) &&
				(selection.ContentRevision == null || selection.ContentRevision == reader.GetInt64 (1))) &&
				folder.Gmail == ((MessageIdentityModel) reader.GetInt32 (2) == MessageIdentityModel.GmailMessage) &&
				folder.UidPlus == reader.GetBoolean (3) && folder.Label == (reader.IsDBNull (4) ? null : reader.GetString (4));
		}
	}
}
