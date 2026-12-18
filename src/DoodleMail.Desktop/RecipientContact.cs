// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// The clicked mailbox, its optional saved contact, and the account that owns the contact or can create it.
	/// A null account denotes the device-local address book.
	/// </summary>
	internal sealed record RecipientContact (MailboxAddress Mailbox, CachedContact? Contact, MailAccount? Account)
	{
		/// <summary>
		/// Looks up a recipient offline. For an unsaved mailbox, selects the message account only if its
		/// provider supports contact creation and its contacts permission is available.
		/// </summary>
		internal static RecipientContact Find (AccountBook book, Guid? accountId, MailboxAddress mailbox)
		{
			var id = accountId ?? Guid.Empty;
			var contact = book.FindRecipientContact (id, mailbox.Address);

			if (id == Guid.Empty || contact?.AccountId == Guid.Empty || (contact == null && book.ReadContactGrant (id) == null))
				return new RecipientContact (mailbox, contact, null);

			var account = book.List ().FirstOrDefault (a => a.Id == id && a.Provider is MailHost.Gmail or MailHost.Microsoft365);

			return new RecipientContact (mailbox, contact, account);
		}
	}
}
