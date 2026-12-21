// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// The clicked mailbox, its optional saved contact, and the account that owns the contact or can create it.
	/// A null account denotes the device-local address book.
	/// </summary>
	/// <remarks>
	/// The mailbox retains the message's spelling and display name even if the saved contact
	/// uses another name. A missing contact does not prevent creating one for that mailbox.
	/// </remarks>
	/// <param name="Mailbox">The address selected in the message.</param>
	/// <param name="Contact">The cached match, or <see langword="null"/> if the address is unsaved.</param>
	/// <param name="Account">The provider account to use, or <see langword="null"/> for a local contact.</param>
	internal sealed record RecipientContact (MailboxAddress Mailbox, CachedContact? Contact, MailAccount? Account)
	{
		/// <summary>
		/// Looks up a recipient offline. For an unsaved mailbox, selects the message account only if its
		/// provider supports contact creation and its contacts permission is available.
		/// </summary>
		/// <param name="book">The account book containing cached contacts and contact grants.</param>
		/// <param name="accountId">The message account ID, or <see langword="null"/> to search locally.</param>
		/// <param name="mailbox">The selected mailbox to look up by email address.</param>
		/// <returns>The mailbox with its saved contact, if found, and the address book to use for editing or creation.</returns>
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
