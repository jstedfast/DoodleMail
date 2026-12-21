// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits an IMAP account's filing destinations and server-side sent-copy policy.
	/// </summary>
	/// <remarks>
	/// Loading a profile establishes the baseline for change detection. Applying edits produces a new profile;
	/// the host decides whether to persist it.
	/// </remarks>
	internal partial class FilingFoldersForm : UserControl
	{
		(int Sent, int Drafts, int Archive, bool Copies) initial;
		string[] names = [];

		(int, int, int, bool) Selection => (SentList.SelectedIndex, DraftList.SelectedIndex, ArchiveList.SelectedIndex, ServerCopies.IsChecked == true);

		/// <summary>
		/// Indicates whether saving should replace the account's existing filing policy.
		/// </summary>
		/// <value>True if a folder selection or the server-copy option differs from the last loaded selection.</value>
		internal bool HasChanges => Selection != initial;

		/// <summary>
		/// Creates the folder editor before an account is selected.
		/// </summary>
		/// <remarks>
		/// Call <see cref="LoadAccount"/> to populate the lists before reading or applying the selections.
		/// </remarks>
		public FilingFoldersForm ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Shows selectable mailboxes and retains assigned names absent from the latest folder list.
		/// </summary>
		/// <param name="account">The profile supplying the archive destination and sent-copy policy.</param>
		/// <param name="choices">Available mailbox names and the initial Sent and Drafts assignments.</param>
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
		/// <param name="account">The profile whose unrelated settings should be preserved.</param>
		/// <returns>A configured profile with null destinations for unassigned folders or automatic archiving.</returns>
		internal MailAccount Apply (MailAccount account)
		{
			return account with { FoldersConfigured = true, Sent = SelectedName (SentList), Drafts = SelectedName (DraftList),
				Archive = SelectedName (ArchiveList), ServerSavesSent = ServerCopies.IsChecked == true };
		}
	}
}
