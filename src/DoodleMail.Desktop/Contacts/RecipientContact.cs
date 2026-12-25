// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// A saved card and its owning address book in the message recipient picker.
	/// </summary>
	/// <param name="Contact">The card to edit, including its original address order.</param>
	/// <param name="Account">The owning account, or <see langword="null"/> for Local Contacts.</param>
	internal sealed record ContactChoice (CachedContact Contact, MailAccount? Account)
	{
		/// <summary>
		/// Gets the address book in which the selected card will be edited.
		/// </summary>
		public string Source => Account?.Login ?? "Local Contacts";

		/// <summary>
		/// Gets identifying details to distinguish contacts with the same name.
		/// </summary>
		public string Details => string.Join (" | ", new[] { Contact.Company, string.Join (", ", Contact.Addresses),
			Contact.HasEmailAddress ? null : Contact.Phones.FirstOrDefault ()?.Value }.Where (text => !string.IsNullOrWhiteSpace (text)));

		/// <summary>
		/// Matches the saved name or any email address, including secondary addresses.
		/// </summary>
		/// <param name="query">The trimmed search text.</param>
		/// <returns>True if the card matches or the search is empty.</returns>
		internal bool Matches (string query)
		{
			return Contact.Name.Contains (query, StringComparison.CurrentCultureIgnoreCase) ||
				Contact.Addresses.Any (address => address.Contains (query, StringComparison.OrdinalIgnoreCase));
		}
	}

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

		/// <summary>
		/// Lists local cards and cached cards from the enabled message account, including cards without email.
		/// </summary>
		/// <remarks>
		/// A matching display name affects ordering only. The user must choose the card to edit.
		/// </remarks>
		/// <param name="book">The account book containing both contact caches.</param>
		/// <returns>All available cards, with matching names first and each group ordered by name.</returns>
		internal ContactChoice[] ListChoices (AccountBook book)
		{
			var choices = book.ListLocalContacts ().Select (person => new ContactChoice (person, null));
			var name = Mailbox.Name?.Trim ();

			if (Account != null)
				choices = choices.Concat (book.ListContacts (Account.Id).Select (person => new ContactChoice (person, Account)));

			return choices.OrderByDescending (choice => choice.Contact.Name.Equals (name, StringComparison.CurrentCultureIgnoreCase))
				.ThenBy (choice => choice.Contact.Name, StringComparer.CurrentCultureIgnoreCase).ToArray ();
		}

		/// <summary>
		/// Appends the message address for review unless the current card already includes it.
		/// </summary>
		/// <param name="addresses">Email slots from the opened card, in editor order.</param>
		/// <param name="address">The mailbox selected in the message.</param>
		/// <returns>The original slots in order, followed by the new address if absent.</returns>
		internal static IReadOnlyList<string> WithAddress (IReadOnlyList<string> addresses, string address)
		{
			return addresses.Any (value => value.Trim ().Equals (address, StringComparison.OrdinalIgnoreCase))
				? addresses : [.. addresses, address];
		}
	}
}
