// SPDX-License-Identifier: GPL-3.0-only

using MailKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Empties a designated Junk or Trash mailbox without deleting the folder.
	/// </summary>
	/// <remarks>
	/// The local archive and IMAP implement the same MailKit flag and expunge operations.
	/// Display names and filtered message-list rows are not used to choose what to delete.
	/// </remarks>
	internal static class FolderEmptying
	{
		/// <summary>
		/// Checks whether a selectable mailbox has a role that permits emptying it.
		/// </summary>
		/// <remarks>
		/// A user-created mailbox named Spam or Trash is not sufficient.
		/// </remarks>
		/// <param name="attributes">Attributes of the mailbox itself, not its parent.</param>
		/// <returns>True for a selectable Junk or Trash mailbox.</returns>
		internal static bool CanEmpty (FolderAttributes attributes)
		{
			return (attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0 &&
				(attributes & (FolderAttributes.Junk | FolderAttributes.Trash)) != 0;
		}

		/// <summary>
		/// Marks the mailbox contents deleted and expunges them.
		/// </summary>
		/// <remarks>
		/// The caller owns the session. The mailbox is closed without a second expunge, including
		/// on failure; a partially completed operation is not automatically retried.
		/// </remarks>
		/// <param name="folder">The confirmed local or remote mailbox.</param>
		/// <param name="cancellationToken">Cancellation token for the mailbox operations.</param>
		/// <returns>A task that completes after the folder is emptied and closed.</returns>
		/// <exception cref="InvalidOperationException">
		/// The mailbox is not Junk or Trash, or could not be opened for writing.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal static async Task EmptyAsync (IMailFolder folder, CancellationToken cancellationToken)
		{
			if (!CanEmpty (folder.Attributes))
				throw new InvalidOperationException ("Only designated Junk and Trash folders can be emptied.");

			var access = await folder.OpenAsync (FolderAccess.ReadWrite, cancellationToken).ConfigureAwait (false);

			try {
				if (access != FolderAccess.ReadWrite || (folder.PermanentFlags & MessageFlags.Deleted) == 0 || !CanEmpty (folder.Attributes))
					throw new InvalidOperationException ("The selected folder is no longer a writable Junk or Trash folder.");

				if (folder.Count != 0) {
					await folder.AddFlagsAsync (UniqueIdRange.All, MessageFlags.Deleted, true, cancellationToken).ConfigureAwait (false);
					await folder.ExpungeAsync (cancellationToken).ConfigureAwait (false);
				}
			} finally {
				if (folder.IsOpen)
					await folder.CloseAsync (false, CancellationToken.None).ConfigureAwait (false);
			}
		}
	}
}
