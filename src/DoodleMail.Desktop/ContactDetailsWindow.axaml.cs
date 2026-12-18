// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shows a recipient's saved details, or the unsaved mailbox and a choice to create a contact.
	/// </summary>
	internal partial class ContactDetailsWindow : Window
	{
		readonly AccountBook book;
		readonly RecipientContact recipient;

		/// <summary>
		/// Shows the People card for a saved contact or a display-only card for an unknown recipient.
		/// Returns a mailbox only when the user chooses an email address to compose to.
		/// </summary>
		internal ContactDetailsWindow (AccountBook book, RecipientContact recipient)
		{
			InitializeComponent ();

			this.book = book;
			this.recipient = recipient;

			var (mailbox, person, account) = recipient;
			var source = account?.Login ?? "Local Contacts";
			var display = person ?? new CachedContact ("", SenderBadge.NameOf (mailbox), [mailbox.Address]) {
				EmailFields = [new ContactField ("Email", mailbox.Address)]
			};

			Card.ShowContact (display);
			Card.AddressRequested += (contact, address) => Close (new ContactAddress (contact.Name, address));
			Card.Notice += async text => await MessageBox.ShowAsync (this, text, "Contact details");
			Card.EditContact.IsVisible = person != null;
			Card.EditContact.Click += async (_, _) => await OpenEditorAsync (account);

			SourceLabel.Text = person == null ? "Save to: " + source : source;
			AddWithChoice.IsVisible = person == null && account != null;
			AddLocalOnly.IsVisible = person == null && account == null;
			AddToAccount.Header = source;
			ToolTip.SetTip (AddWithChoice, "Add to " + source);
			AddWithChoice.Click += async (_, _) => await OpenEditorAsync (account);
			AddToAccount.Click += async (_, _) => await OpenEditorAsync (account);
			AddLocalOnly.Click += async (_, _) => await OpenEditorAsync (null);
			AddToLocal.Click += async (_, _) => await OpenEditorAsync (null);
			Dismiss.Click += (_, _) => Close ();
		}

		async Task OpenEditorAsync (MailAccount? destination)
		{
			var person = recipient.Contact;
			var initial = person == null ? recipient.Mailbox : null;
			var editor = destination == null ? new ContactEditorWindow (book, person) { InitialRecipient = initial } :
				new ContactEditorWindow (destination, person) { InitialRecipient = initial };

			if (await editor.ShowDialog<bool> (this))
				Close ();
		}
	}
}
