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
		readonly string[] names;

		/// <summary>
		/// Gets the selected mailbox for sent messages.
		/// </summary>
		/// <remarks>
		/// An unavailable mailbox retained from an earlier configuration keeps its original name.
		/// </remarks>
		/// <value>The full mailbox name, or null for the unassigned option.</value>
		internal string? Sent {
			get {
				return SentList.SelectedIndex > 0 ? names[SentList.SelectedIndex - 1] : null;
			}
		}

		/// <summary>
		/// Gets the selected mailbox for saved drafts.
		/// </summary>
		/// <remarks>
		/// The display suffix for a missing mailbox is not part of the stored path.
		/// </remarks>
		/// <value>The full mailbox name, or null for the unassigned option.</value>
		internal string? Drafts {
			get {
				return DraftList.SelectedIndex > 0 ? names[DraftList.SelectedIndex - 1] : null;
			}
		}

		string? Archive {
			get {
				return ArchiveList.SelectedIndex > 0 ? names[ArchiveList.SelectedIndex - 1] : null;
			}
		}

		FolderWindow (FolderChoices choices, MailAccount account)
		{
			InitializeComponent ();

			var missing = new[] { choices.Sent, choices.Drafts, account.Archive }.OfType<string> ().Except (choices.Names, StringComparer.Ordinal).ToArray ();
			names = [..choices.Names, ..missing];
			string[] items = ["(Unassigned)", ..choices.Names, ..missing.Select (name => $"{name} (not in folder list)")];

			SentList.ItemsSource = DraftList.ItemsSource = items;
			SentList.SelectedIndex = Array.IndexOf (names, choices.Sent) + 1;
			DraftList.SelectedIndex = Array.IndexOf (names, choices.Drafts) + 1;
			ArchiveList.ItemsSource = new[] { "(Automatic)" }.Concat (items.Skip (1)).ToArray ();
			ArchiveList.SelectedIndex = Array.IndexOf (names, account.Archive) + 1;
			ServerCopies.IsChecked = account.ServerSavesSent;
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

			return await dialog.ShowDialog<bool?> (owner) == true ? account with { FoldersConfigured = true, Sent = dialog.Sent,
				Drafts = dialog.Drafts, Archive = dialog.Archive, ServerSavesSent = dialog.ServerCopies.IsChecked == true } : null;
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
