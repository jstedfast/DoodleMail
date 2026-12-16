// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits an IMAP account's filing destinations and server-side sent-copy policy.
	/// </summary>
	internal partial class FilingFoldersForm : UserControl
	{
		(int Sent, int Drafts, int Archive, bool Copies) initial;
		string[] names = [];

		(int, int, int, bool) Selection => (SentList.SelectedIndex, DraftList.SelectedIndex, ArchiveList.SelectedIndex, ServerCopies.IsChecked == true);

		/// <summary>
		/// Indicates whether saving should replace the account's existing filing policy.
		/// </summary>
		internal bool HasChanges => Selection != initial;

		/// <summary>
		/// Creates the folder editor before an account is selected.
		/// </summary>
		public FilingFoldersForm ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Shows selectable mailboxes and retains assigned names absent from the latest folder list.
		/// </summary>
		internal void LoadAccount (MailAccount account, FolderChoices choices)
		{
			var missing = new[] { choices.Sent, choices.Drafts, account.Archive }.OfType<string> ().Except (choices.Names, StringComparer.Ordinal).ToArray ();
			string[] items = ["(Unassigned)", ..choices.Names, ..missing.Select (name => $"{name} (not in folder list)")];

			names = [..choices.Names, ..missing];
			SentList.ItemsSource = DraftList.ItemsSource = items;
			SentList.SelectedIndex = Array.IndexOf (names, choices.Sent) + 1;
			DraftList.SelectedIndex = Array.IndexOf (names, choices.Drafts) + 1;
			ArchiveList.ItemsSource = new[] { "(Automatic)" }.Concat (items.Skip (1)).ToArray ();
			ArchiveList.SelectedIndex = Array.IndexOf (names, account.Archive) + 1;
			ServerCopies.IsChecked = account.ServerSavesSent;
			initial = Selection;
		}

		string? SelectedName (ComboBox list) => list.SelectedIndex > 0 ? names[list.SelectedIndex - 1] : null;

		/// <summary>
		/// Returns a profile with the displayed assignments, without writing the account store.
		/// </summary>
		internal MailAccount Apply (MailAccount account)
		{
			return account with { FoldersConfigured = true, Sent = SelectedName (SentList), Drafts = SelectedName (DraftList),
				Archive = SelectedName (ArchiveList), ServerSavesSent = ServerCopies.IsChecked == true };
		}
	}
}
