// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Supplies the content of a recipient row in the contact editors and composer.
	/// </summary>
	/// <remarks>
	/// Display text is independent of the membership or mailbox that the caller accepts.
	/// </remarks>
	internal interface IRecipientRow
	{
		/// <summary>
		/// Gets the identity used to display a photo or initials.
		/// </summary>
		/// <value>The card, mailbox or label used by the avatar control.</value>
		object Avatar { get; }

		/// <summary>
		/// Gets the name or address shown on the first line.
		/// </summary>
		/// <value>The primary text identifying the recipient or list.</value>
		string Label { get; }

		/// <summary>
		/// Gets the address or list details, or an empty string to hide the second line.
		/// </summary>
		/// <value>Supplementary recipient information, empty when the label is sufficient.</value>
		string Subtitle { get; }
	}

	/// <summary>
	/// A display row for a list recipient or category member.
	/// </summary>
	/// <remarks>
	/// The editor can resolve a card's current name and photo without changing the membership or routing
	/// identifiers sent back to the provider.
	/// </remarks>
	/// <param name="Member">The membership to save.</param>
	/// <param name="Name">The name to display, if available.</param>
	/// <param name="Address">The address shown in the row, or an empty string for a card without email.</param>
	internal sealed record ContactListRecipient (ContactGroupMember Member, string Name, string Address) : IRecipientRow
	{
		/// <summary>
		/// Gets the saved card for the avatar, or the display label for a standalone recipient.
		/// </summary>
		/// <remarks>
		/// A saved card lets the avatar control load its photo. An unlinked mailbox supplies only text for
		/// initials.
		/// </remarks>
		/// <value>The resolved contact card, or the recipient's name or address when unlinked.</value>
		public object Avatar { get; private init; } = Name.Length > 0 ? Name : Address;

		/// <summary>
		/// Gets the first line of the recipient row.
		/// </summary>
		/// <remarks>
		/// The mailbox takes the place of a missing display name.
		/// </remarks>
		/// <value>The nonempty display name if available; otherwise, the address.</value>
		public string Label {
			get { return Name.Length > 0 ? Name : Address; }
		}

		/// <summary>
		/// Gets the second line of the recipient row.
		/// </summary>
		/// <remarks>
		/// The row omits a repeated address and explicitly identifies a contact without email.
		/// </remarks>
		/// <value>The address, an empty string if it is already the label, or <c>No email address</c> if absent.</value>
		public string Subtitle {
			get { return Address.Length == 0 ? "No email address" : Address == Label ? string.Empty : Address; }
		}

		/// <summary>
		/// Gets the group's saved cards and any standalone mailboxes for the contacts grid.
		/// </summary>
		/// <remarks>
		/// Only a contact ID establishes membership in a saved card. A mailbox without a matching card gets an
		/// empty ID for display and composition, never for address book operations.
		/// </remarks>
		/// <param name="group">The group whose members to show.</param>
		/// <param name="people">The saved contacts in this address book.</param>
		/// <returns>Matching saved cards followed by display-only cards for unresolved mailboxes.</returns>
		internal static IEnumerable<CachedContact> MemberCards (ContactGroup group, IReadOnlyList<CachedContact> people)
		{
			var ids = group.Members.Select (member => member.ContactId).ToHashSet (StringComparer.Ordinal);

			foreach (var person in people) {
				if (person.AccountId == group.AccountId && ids.Remove (person.Id))
					yield return person;
			}

			foreach (var member in group.Members) {
				if (member.Address.Length == 0 || !ids.Contains (member.ContactId))
					continue;

				var recipient = FromMember (member, null);

				yield return new CachedContact (string.Empty, recipient.Label, [member.Address]) {
					AccountId = group.AccountId,
					EmailFields = [new ContactField ("Email", member.Address)]
				};
			}
		}

		/// <summary>
		/// Builds a list membership for a contact with email.
		/// </summary>
		/// <remarks>
		/// Outlook stores a routing address and name alongside the card ID. Local and Google lists follow the
		/// card by ID alone.
		/// </remarks>
		/// <param name="person">The saved contact to add.</param>
		/// <param name="graphList">True for an Outlook distribution list; otherwise, false.</param>
		/// <returns>The membership to append to the list.</returns>
		/// <exception cref="InvalidOperationException">
		/// The contact has no primary email address.
		/// </exception>
		internal static ContactGroupMember MemberFor (CachedContact person, bool graphList)
		{
			if (string.IsNullOrWhiteSpace (person.PrimaryAddress))
				throw new InvalidOperationException ("Contact list members require an email address.");

			return graphList ? new ContactGroupMember (person.Id, person.PrimaryAddress, person.Name) : new ContactGroupMember (person.Id);
		}

		/// <summary>
		/// Replaces the reviewed standalone mailbox with the newly saved contact, retaining all other
		/// recipients.
		/// </summary>
		/// <remarks>
		/// The original member identifies the entry even if its address was changed in the contact editor.
		/// Outlook needs the new routing address; local lists follow the saved card by ID.
		/// </remarks>
		/// <param name="list">The editable list containing the standalone mailbox.</param>
		/// <param name="original">The reviewed standalone recipient to replace.</param>
		/// <param name="person">The newly saved card in the same address book.</param>
		/// <returns>A copy of the list with the reviewed entry replaced.</returns>
		/// <exception cref="InvalidOperationException">
		/// The list or recipient cannot be linked, the entry is missing, or the card is invalid for this list.
		/// </exception>
		internal static ContactGroup LinkMember (ContactGroup list, ContactGroupMember original, CachedContact person)
		{
			if (list.IsCategory || list.IsReadOnly || list.AccountId != person.AccountId || person.Id.Length == 0 ||
				original is not { Type: "oneOff", ContactId.Length: 0 })
				throw new InvalidOperationException ("This recipient cannot be linked to the contact.");

			var members = list.Members.ToArray ();
			int index = Array.IndexOf (members, original);

			if (index < 0)
				throw new InvalidOperationException ("The recipient is no longer in this list.");

			members[index] = MemberFor (person, !list.IsLocal);
			return list with { Members = members };
		}

		/// <summary>
		/// Finds editable lists affected by removing a contact's last email address.
		/// </summary>
		/// <remarks>
		/// A standalone recipient at the same address is not a membership of the card. Categories and
		/// read-only lists are unaffected.
		/// </remarks>
		/// <param name="groups">The groups in the contact's address book.</param>
		/// <param name="contactId">The ID of the saved card being edited.</param>
		/// <returns>The editable lists that contain the card.</returns>
		internal static ContactGroup[] ListsForRemoval (IEnumerable<ContactGroup> groups, string contactId)
		{
			return groups.Where (group => !group.IsCategory && !group.IsReadOnly && group.Members.Any (member => member.ContactId == contactId)).ToArray ();
		}

		/// <summary>
		/// Adds or removes selected cards without changing unrelated recipients.
		/// </summary>
		/// <remarks>
		/// New list members need email addresses. Categories use card IDs alone, and removing an existing
		/// member does not require an address.
		/// </remarks>
		/// <param name="group">The group to update.</param>
		/// <param name="people">The saved cards to add or remove.</param>
		/// <param name="provider">The mailbox provider, or <see langword="null"/> for Local Contacts.</param>
		/// <param name="add">True to add missing cards; false to remove the selected cards.</param>
		/// <returns>The updated group, or the original snapshot if membership already matches.</returns>
		/// <exception cref="InvalidOperationException">
		/// The group is read-only, a card is unsaved or belongs to another address book, or a new list member
		/// lacks email.
		/// </exception>
		internal static ContactGroup SetMembership (ContactGroup group, IReadOnlyList<CachedContact> people, MailHost? provider, bool add)
		{
			if (group.IsReadOnly)
				throw new InvalidOperationException ("This contact list is read-only.");

			if (people.Any (contact => contact.Id.Length == 0))
				throw new InvalidOperationException ("Only saved contacts can change group membership.");

			if (people.Any (contact => contact.AccountId != group.AccountId))
				throw new InvalidOperationException ("The contact belongs to another address book.");

			var members = group.Members.ToList ();

			if (add) {
				var ids = members.Select (member => member.ContactId).ToHashSet ();

				foreach (var person in people) {
					if (ids.Add (person.Id))
						members.Add (group.IsCategory ? new ContactGroupMember (person.Id) : MemberFor (person, provider == MailHost.Microsoft365));
				}
			} else {
				var ids = people.Select (contact => contact.Id).ToHashSet ();

				members.RemoveAll (member => ids.Contains (member.ContactId));
			}

			return members.Count == group.Members.Count ? group : group with { Members = members };
		}

		/// <summary>
		/// Keeps an existing member intact, resolving only the display details of a saved card.
		/// </summary>
		/// <remarks>
		/// An explicit routing address takes precedence over the card's current primary address.
		/// </remarks>
		/// <param name="member">The original membership to preserve.</param>
		/// <param name="person">The matching saved card, or <see langword="null"/> if none is available.</param>
		/// <returns>The display row for this membership.</returns>
		internal static ContactListRecipient FromMember (ContactGroupMember member, CachedContact? person)
		{
			var address = member.Address.Length > 0 ? member.Address : person?.PrimaryAddress ?? string.Empty;

			return person != null ? new ContactListRecipient (member, person.Name, address) { Avatar = person } :
				new ContactListRecipient (member, member.Name, address);
		}

		/// <summary>
		/// Finds contacts with email that have not already been added to the list.
		/// </summary>
		/// <remarks>
		/// A secondary address can match the query, but the list uses the primary address. Existing card IDs
		/// and primary mailboxes are excluded.
		/// </remarks>
		/// <param name="people">The saved contacts in this address book.</param>
		/// <param name="recipients">The current recipient rows.</param>
		/// <param name="graphList">True for an Outlook distribution list; otherwise, false.</param>
		/// <param name="query">The name or address fragment to match.</param>
		/// <returns>Up to ten suggestions, with exact primary addresses first.</returns>
		internal static ContactListRecipient[] Search (IReadOnlyList<CachedContact> people, IEnumerable<ContactListRecipient> recipients,
			bool graphList, string query)
		{
			var ids = recipients.Select (recipient => recipient.Member.ContactId).ToHashSet ();
			var addresses = recipients.Select (recipient => recipient.Address).Where (address => address.Length > 0).ToHashSet (StringComparer.OrdinalIgnoreCase);

			return people.Where (contact => !ids.Contains (contact.Id) && !string.IsNullOrWhiteSpace (contact.PrimaryAddress) &&
					!addresses.Contains (contact.PrimaryAddress) &&
					(contact.Name.Contains (query, StringComparison.CurrentCultureIgnoreCase) ||
						contact.Addresses.Any (address => address.Contains (query, StringComparison.OrdinalIgnoreCase))))
				.OrderByDescending (contact => string.Equals (contact.PrimaryAddress, query, StringComparison.OrdinalIgnoreCase))
				.ThenByDescending (contact => contact.Name.StartsWith (query, StringComparison.CurrentCultureIgnoreCase))
				.ThenBy (contact => contact.Name, StringComparer.CurrentCultureIgnoreCase)
				.Take (10).Select (contact => FromMember (MemberFor (contact, graphList), contact)).ToArray ();
		}

		/// <summary>
		/// Suggests saved contacts outside the category, showing the matching address when available.
		/// </summary>
		/// <remarks>
		/// Membership follows the card ID, even when contacts share an address or have no email. The address
		/// shown in a suggestion is never saved as a category member.
		/// </remarks>
		/// <param name="people">The saved contacts in this address book.</param>
		/// <param name="members">The current category member rows.</param>
		/// <param name="query">The name or address fragment to match.</param>
		/// <returns>Up to ten suggestions, with exact address matches first.</returns>
		internal static ContactListRecipient[] SearchCategory (IReadOnlyList<CachedContact> people, IEnumerable<ContactListRecipient> members, string query)
		{
			var ids = members.Select (recipient => recipient.Member.ContactId).ToHashSet ();
			var matches = from person in people
				where person.Id.Length > 0 && !ids.Contains (person.Id)
				let address = person.Addresses.FirstOrDefault (email => email.Equals (query, StringComparison.OrdinalIgnoreCase)) ??
					person.Addresses.FirstOrDefault (email => email.Contains (query, StringComparison.OrdinalIgnoreCase))
				where address != null || person.Name.Contains (query, StringComparison.CurrentCultureIgnoreCase)
				select new ContactListRecipient (new ContactGroupMember (person.Id), person.Name, address ?? person.PrimaryAddress ?? string.Empty) { Avatar = person };

			return matches.OrderByDescending (suggestion => suggestion.Address.Equals (query, StringComparison.OrdinalIgnoreCase))
				.ThenByDescending (suggestion => suggestion.Name.Equals (query, StringComparison.CurrentCultureIgnoreCase))
				.ThenByDescending (suggestion => suggestion.Name.StartsWith (query, StringComparison.CurrentCultureIgnoreCase))
				.ThenBy (suggestion => suggestion.Name, StringComparer.CurrentCultureIgnoreCase)
				.Take (10).ToArray ();
		}

		/// <summary>
		/// Resolves a typed mailbox to a saved primary address or, outside Google labels, a standalone
		/// recipient.
		/// </summary>
		/// <remarks>
		/// Only a single mailbox with a domain is accepted. Google labels cannot contain independently entered
		/// mailboxes.
		/// </remarks>
		/// <param name="people">The saved contacts in this address book.</param>
		/// <param name="provider">The mailbox provider, or <see langword="null"/> for Local Contacts.</param>
		/// <param name="text">The mailbox text entered in the editor.</param>
		/// <returns>The resolved recipient, or <see langword="null"/> if the mailbox is invalid or unsupported.</returns>
		internal static ContactListRecipient? Parse (IReadOnlyList<CachedContact> people, MailHost? provider, string text)
		{
			if (text.IndexOfAny (['\r', '\n']) >= 0 || !MailboxAddress.TryParse (text, out var mailbox) || string.IsNullOrEmpty (mailbox.Domain))
				return null;

			var person = people.FirstOrDefault (contact => string.Equals (contact.PrimaryAddress, mailbox.Address, StringComparison.OrdinalIgnoreCase));

			if (person != null)
				return FromMember (MemberFor (person, provider == MailHost.Microsoft365), person);

			if (provider == MailHost.Gmail)
				return null;

			return FromMember (new ContactGroupMember (string.Empty, mailbox.Address, mailbox.Name ?? string.Empty, "oneOff"), null);
		}
	}
}
