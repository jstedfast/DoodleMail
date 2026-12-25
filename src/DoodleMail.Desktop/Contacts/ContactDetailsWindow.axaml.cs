// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shows a recipient's saved details or offers to add an unsaved mailbox to a new or existing contact.
	/// </summary>
	/// <remarks>
	/// Existing cards are edited in their owning address book. For an unsaved recipient, Local
	/// Contacts remains an option even when the message account can also create contacts.
	/// </remarks>
	internal partial class ContactDetailsWindow : Window
	{
		readonly AccountBook book;
		readonly RecipientContact recipient;

		/// <summary>
		/// Initializes the details window for a message recipient.
		/// </summary>
		/// <remarks>
		/// An unknown recipient is displayed without saving a contact. The dialog returns a mailbox
		/// only when the user chooses an email address to compose to.
		/// </remarks>
		/// <param name="book">The account book used to create or edit the contact.</param>
		/// <param name="recipient">The mailbox, its matching card if known, and the associated account.</param>
		internal ContactDetailsWindow (AccountBook book, RecipientContact recipient)
		{
			InitializeComponent ();

			this.book = book;
			this.recipient = recipient;

			var (mailbox, person, account) = recipient;
			var source = account?.Login ?? "Local Contacts";
			var display = person ?? new CachedContact (string.Empty, SenderBadge.NameOf (mailbox), [mailbox.Address]) {
				EmailFields = [new ContactField ("Email", mailbox.Address)]
			};

			Card.ShowContact (display);
			Card.AddressRequested += (contact, address) => Close (new ContactAddress (contact.Name, address));
			Card.Notice += async text => await MessageBox.ShowAsync (this, text, "Contact details");
			Card.EditContact.IsVisible = person != null;
			Card.EditContact.Click += async (_, _) => await OpenEditorAsync (account);

			SourceLabel.Text = person == null ? "New contact in: " + source : source;
			AddActions.IsVisible = person == null;
			AddWithChoice.IsVisible = account != null;
			AddLocalOnly.IsVisible = account == null;
			AddToAccount.Header = source;
			ToolTip.SetTip (AddWithChoice, "Add to " + source);
			AddWithChoice.Click += async (_, _) => await OpenEditorAsync (account);
			AddToAccount.Click += async (_, _) => await OpenEditorAsync (account);
			AddLocalOnly.Click += async (_, _) => await OpenEditorAsync (null);
			AddToLocal.Click += async (_, _) => await OpenEditorAsync (null);
			AddToExisting.Click += async (_, _) => {
				var picker = new ContactPickerWindow (book, recipient);

				if (await picker.ShowDialog<ContactChoice?> (this) is { } choice)
					await OpenEditorAsync (choice.Account, choice.Contact);
			};
			Dismiss.Click += (_, _) => Close ();
		}

		async Task OpenEditorAsync (MailAccount? destination, CachedContact? selected = null)
		{
			var person = selected ?? recipient.Contact;
			var editor = new ContactEditorWindow (book, destination, person) {
				InitialRecipient = person == null ? recipient.Mailbox : null,
				AddressToAdd = selected != null ? recipient.Mailbox.Address : null
			};

			if (await editor.ShowDialog<bool> (this))
				Close ();
		}
	}
}
