// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Lets the user choose a saved card to review with a new message address.
	/// </summary>
	internal partial class ContactPickerWindow : Window
	{
		ContactChoice[] choices = [];

		/// <summary>
		/// Initializes the picker without selecting or modifying any contact.
		/// </summary>
		/// <param name="book">The account book containing the cached and local contacts.</param>
		/// <param name="recipient">The unsaved message mailbox and its available account.</param>
		internal ContactPickerWindow (AccountBook book, RecipientContact recipient)
		{
			InitializeComponent ();

			Heading.Text = "Choose a contact for " + recipient.Mailbox.Address;
			Contacts.SelectionChanged += (_, _) => ContinueButton.IsEnabled = Contacts.SelectedItem is ContactChoice;
			ContinueButton.Click += (_, _) => {
				if (Contacts.SelectedItem is ContactChoice choice)
					Close (choice);
			};
			Cancel.Click += (_, _) => Close ();
			Opened += async (_, _) => {
				Search.Focus ();

				try {
					choices = await Task.Run (() => recipient.ListChoices (book));
				} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
					Status.Text = "Cannot load contacts: " + ex.Message;
					return;
				}

				if (!IsVisible)
					return;

				Search.TextChanged += (_, _) => Filter ();
				Filter ();
			};
		}

		void Filter ()
		{
			var query = Search.Text?.Trim () ?? string.Empty;
			var matches = query.Length == 0 ? choices : choices.Where (choice => choice.Matches (query)).ToArray ();

			Contacts.SelectedIndex = -1;
			Contacts.ItemsSource = matches;
			Status.IsVisible = matches.Length == 0;
			Status.Text = choices.Length == 0 ? "No saved contacts in the available address books." : "No matching contacts.";
		}
	}
}
