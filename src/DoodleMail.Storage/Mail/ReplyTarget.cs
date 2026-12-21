// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Identifies the original folder membership to mark Answered after SMTP acceptance.
	/// </summary>
	/// <remarks>
	/// A UID is meaningful only in its original mailbox and UIDVALIDITY generation, not across copies or accounts.
	/// </remarks>
	/// <param name="LocalMailboxId">The persistent local mailbox ID, or null for IMAP.</param>
	/// <param name="AccountId">The original IMAP account, independent of the sending account; null for local mail.</param>
	/// <param name="Folder">The exact IMAP folder full name, or null for local mail.</param>
	/// <param name="UidValidity">The original mailbox generation.</param>
	/// <param name="Uid">The original message's nonzero UID within that generation.</param>
	public sealed record ReplyTarget (long? LocalMailboxId, Guid? AccountId, string? Folder, uint UidValidity, uint Uid);
}
