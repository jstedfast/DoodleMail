// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using DoodleMail.Storage;
using Texts = DoodleMail.Desktop.Localization.Folders;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Edits one account default or one whole-mailbox override without removing cached mail.
	/// </summary>
	internal partial class OfflineDownloadsWindow : Window
	{
		static readonly ImapDownloadWindow[] windows = [ImapDownloadWindow.OnDemand, ImapDownloadWindow.SevenDays,
			ImapDownloadWindow.ThirtyDays, ImapDownloadWindow.NinetyDays, ImapDownloadWindow.OneYear, ImapDownloadWindow.All];

		/// <summary>
		/// Shows the saved settings and the selected mailbox's unfiltered text coverage.
		/// </summary>
		internal OfflineDownloadsWindow (string login, string name, ImapDownloadPolicy account, ImapDownloadPolicy? folder, ImapBodyCoverage coverage)
		{
			InitializeComponent ();

			Scope.ItemsSource = new[] { name, string.Format (Texts.DownloadAccountDefault, login) };
			Period.ItemsSource = new[] { Texts.DownloadOnDemand, Texts.DownloadSevenDays, Texts.DownloadThirtyDays,
				Texts.DownloadNinetyDays, Texts.DownloadYear, Texts.DownloadAll };
			Level.ItemsSource = new[] { Texts.DownloadText, Texts.DownloadRelated, Texts.DownloadOriginal };
			Coverage.Text = FormatCoverage (name, coverage);

			Scope.SelectionChanged += (_, _) => {
				Inherit.IsVisible = !AccountDefault;
				Inherit.IsChecked = !AccountDefault && folder == null;
				ShowPolicy (AccountDefault ? account : folder ?? account);
			};
			Inherit.IsCheckedChanged += (_, _) => ShowPolicy (Inherit.IsChecked == true ? account : folder ?? account);
			Period.SelectionChanged += (_, _) => UpdateOptions ();
			Level.SelectionChanged += (_, _) => UpdateOptions ();
			Scope.SelectedIndex = 0;
			CancelButton.Click += (_, _) => Close (false);
			SaveButton.Click += (_, _) => Close (true);
		}

		/// <summary>
		/// Describes text availability for a mailbox or account scope, including incomplete inventories.
		/// </summary>
		internal static string FormatCoverage (string name, ImapBodyCoverage coverage)
		{
			var summary = string.Format (Texts.DownloadCoverage, name, coverage.Complete, coverage.Partial, coverage.Missing,
				coverage.Unknown, coverage.NoText, coverage.Unavailable);

			return coverage.IsInventoryComplete ? summary : summary + " " + Texts.DownloadPartialInventory;
		}

		/// <summary>
		/// Gets whether saving affects all inheriting mailboxes rather than only this mailbox.
		/// </summary>
		internal bool AccountDefault => Scope.SelectedIndex == 1;

		/// <summary>
		/// Gets the selected policy, or null to remove a mailbox override.
		/// Originals already contain attachments and need no duplicate section transfers.
		/// </summary>
		internal ImapDownloadPolicy? Policy => Inherit.IsChecked == true ? null :
			new ImapDownloadPolicy (windows[Period.SelectedIndex], (ImapDownloadLevel) Level.SelectedIndex,
				Level.SelectedIndex != (int) ImapDownloadLevel.Original && Attachments.IsChecked == true);

		void ShowPolicy (ImapDownloadPolicy policy)
		{
			Period.SelectedIndex = Array.IndexOf (windows, policy.Window);
			Level.SelectedIndex = (int) policy.Level;
			Attachments.IsChecked = policy.IncludeAttachments;
			UpdateOptions ();
		}

		void UpdateOptions ()
		{
			Options.IsEnabled = Inherit.IsChecked != true;
			Level.IsEnabled = Period.SelectedIndex > 0;
			Attachments.IsEnabled = Level.IsEnabled && Level.SelectedIndex != (int) ImapDownloadLevel.Original;
		}
	}
}
