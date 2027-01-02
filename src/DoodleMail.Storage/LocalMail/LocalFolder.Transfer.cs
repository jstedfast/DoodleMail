// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	public sealed partial class LocalFolder
	{
		void CheckTransferGeneration (SqliteTransaction transaction)
		{
			using var cmd = transaction.Connection!.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "SELECT uid_validity FROM mailboxes WHERE id=$id";
			cmd.Parameters.AddWithValue ("$id", Id);

			if (cmd.ExecuteScalar () is not long validity || validity != UidValidity)
				throw new InvalidOperationException ("The local mailbox generation changed during the transfer.");
		}

		/// <summary>
		/// Imports one original message and its supported flags and arrival date in the same
		/// archive transaction. Returns the new generation-qualified membership UID.
		/// </summary>
		/// <remarks>
		/// The caller owns the readable stream positioned at the start of the message.
		/// Deleted, Recent, keywords and provider-specific labels do not travel across stores.
		/// Cancellation before commit rolls back the entire import.
		/// </remarks>
		public UniqueId ImportTransfer (Stream original, MessageFlags flags, DateTimeOffset received, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (original);

			RequireDestination (cancellationToken);

			if (Id == LocalMailbox.Outbox)
				throw new InvalidOperationException ("Queue outgoing messages with a sending account.");

			var row = store.WriteMessages ((tx, paths) => {
				CheckTransferGeneration (tx);

				return store.Append (tx, paths, file => original.CopyTo (file), Id, null, null, (flags & MessageFlags.Seen) == 0,
					false, received, cancellationToken, (flags & MessageFlags.Flagged) != 0, (flags & MessageFlags.Answered) != 0)!;
			}, cancellationToken);

			RefreshAfterMutation ();

			return ToUid (row.Uid);
		}

		/// <summary>
		/// Removes only the generation-qualified membership still pointing to the original
		/// archive message. The caller must verify the new copy before requesting removal.
		/// </summary>
		/// <remarks>
		/// Checks both identities in the removal transaction. A different copy sharing
		/// the same archive bytes is not affected. The Outbox is never a move source.
		/// </remarks>
		public void RemoveTransferred (UniqueId uid, Guid emailId, CancellationToken cancellationToken)
		{
			RequireOpen (true, cancellationToken);

			if (Id == LocalMailbox.Outbox || uid.Validity != UidValidity || !uid.IsValid)
				throw new InvalidOperationException ("The source does not identify a transferable local membership.");

			var selection = new Selection (this, [uid], cancellationToken);
			var index = store.WriteMessages ((tx, _) => {
				CheckTransferGeneration (tx);
				var rows = selection.Read (tx);

				if (rows is not [var row] || row.Email != emailId || (row.Flags & MessageFlags.Deleted) != 0)
					throw new InvalidOperationException ("The local message changed during the transfer.");

				LocalStore.RemoveMembership (tx, Id, row.Uid, false);
				return row.Index;
			}, cancellationToken);

			RefreshAfterMutation (() => OnMessageExpunged (new MessageEventArgs (index, uid)));
			store.CleanDeletedMessages ();
		}
	}
}
