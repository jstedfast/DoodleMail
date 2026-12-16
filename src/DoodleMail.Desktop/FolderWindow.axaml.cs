// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Lets the user assign remote folders to the Sent, Drafts and Archive roles.
	/// </summary>
	/// <remarks>
	/// The stored choices are full mailbox names rather than localized display labels. The server's responsibility for saving sent mail is a separate choice.
	/// </remarks>
	internal partial class FolderWindow : Window
	{
		FolderWindow (FolderChoices choices, MailAccount account)
		{
			InitializeComponent ();
			FilingFolders.LoadAccount (account, choices);
		}

		/// <summary>
		/// Opens the folder assignment dialog for an account.
		/// </summary>
		/// <remarks>
		/// Acceptance produces a revised profile without modifying the supplied account.
		/// </remarks>
		/// <param name="owner">Window that owns the modal dialog.</param>
		/// <param name="account">Profile whose sent-copy policy is being reviewed.</param>
		/// <param name="choices">Available mailbox names and current role assignments.</param>
		/// <returns>The updated account, or null if the user dismissed the dialog.</returns>
		internal static async Task<MailAccount?> Review (Window owner, MailAccount account, FolderChoices choices)
		{
			var dialog = new FolderWindow (choices, account);

			return await dialog.ShowDialog<bool?> (owner) == true ? dialog.FilingFolders.Apply (account) : null;
		}

		void OnSave (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("FolderWindow.Save");
			Close (true);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}
	}
}
