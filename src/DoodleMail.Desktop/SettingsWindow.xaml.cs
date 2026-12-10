// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using DoodleMail.Storage;
using Google.Apis.Auth;
using Microsoft.Data.Sqlite;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Manages saved accounts and reading-pane preferences.
	/// </summary>
	/// <remarks>
	/// Account changes are handed back to the host; the settings window also lets the user
	/// choose the remote folders used for sent mail and drafts.
	/// </remarks>
	public partial class SettingsWindow : Window
	{
		/// <summary>
		/// Pairs an editable account with the labels and provider icon shown in the account list.
		/// </summary>
		/// <remarks>
		/// The address, service label and icon are presentation values. Account operations use the underlying profile rather than matching the displayed address.
		/// </remarks>
		/// <param name="Account">The account selected for editing or removal.</param>
		/// <param name="Address">Address label displayed for the account.</param>
		/// <param name="Service">Provider or protocol label followed by the host.</param>
		/// <param name="Icon">Resource URI for the provider image.</param>
		sealed record AccountRow (MailAccount Account, string Address, string Service, Uri Icon);

		readonly Func<MailAccount, byte[]?, byte[]?, bool, Task<List<MailAccount>>> saveAccount;
		readonly Func<Window, MailAccount, Task<List<MailAccount>?>> deleteAccount;
		readonly Func<Window, Task<List<MailAccount>?>> addAccount;
		readonly Action<bool> setGravatar;
		readonly Action<bool> setLayout;
		readonly AccountBook book;

		CancellationTokenSource? photoConsent;
		MailAccount? reviewedFolders;
		bool smtpPrefilled;
		bool showingTypography;

		/// <summary>
		/// Initializes account, reading pane, and composition preferences.
		/// </summary>
		/// <remarks>
		/// Account changes run through the host callbacks so the settings list can reflect the resulting profiles.
		/// </remarks>
		/// <param name="book">Account book used to populate the initial list.</param>
		/// <param name="below">Whether the reader starts below the list.</param>
		/// <param name="setLayout">Applies the chosen reading pane position.</param>
		/// <param name="setGravatar">Updates sender photo lookups after the preference is saved.</param>
		/// <param name="addAccount">Runs account setup with the dialog as owner.</param>
		/// <param name="saveAccount">Saves profile and credential changes and returns the refreshed account list.</param>
		/// <param name="deleteAccount">Handles account removal and returns the resulting list if confirmed.</param>
		internal SettingsWindow (AccountBook book, bool below, Action<bool> setLayout, Action<bool> setGravatar, Func<Window, Task<List<MailAccount>?>> addAccount,
			Func<MailAccount, byte[]?, byte[]?, bool, Task<List<MailAccount>>> saveAccount, Func<Window, MailAccount, Task<List<MailAccount>?>> deleteAccount)
		{
			InitializeComponent ();

			WindowSizePreference.Attach (this, "settingsWindowSize");

			Servers.SmtpHost.TextChanged += OnOutgoingIdentityChanged;
			Servers.SmtpUser.TextChanged += OnOutgoingIdentityChanged;
			this.book = book;
			Closed += (_, _) => ClearPasswords ();
			Closed += (_, _) => photoConsent?.Cancel ();
			this.setLayout = setLayout;
			this.setGravatar = setGravatar;
			GravatarPhotos.IsChecked = Preferences.User.Get<bool> ("gravatarPhotos");
			this.addAccount = addAccount;
			this.saveAccount = saveAccount;
			this.deleteAccount = deleteAccount;
			SetAccounts (book.List ());
			BelowPane.IsChecked = below;
			RightPane.IsChecked = !below;
			ShowListDensity (Preferences.User.Density);

			int delay = Preferences.User.AutoReadSeconds;

			AutoReadDelay.ItemsSource = new[] { 1, 2, 3, 5, 10, 15, 30, 60, delay }.Distinct ().Order ().ToArray ();
			ShowAutoRead ();
			AutoReadDelay.SelectionChanged += OnAutoReadDelay;
			ShowComposeFormat ();
			ReadingFamily.ItemsSource = ComposeFamily.ItemsSource = MailFontChoices.Families;
			ReadingPoints.ItemsSource = ComposePoints.ItemsSource = MailFont.Sizes;
			ShowTypography ();

			foreach (var list in new[] { ReadingFamily, ReadingPoints, ComposeFamily, ComposePoints })
				list.SelectionChanged += OnTypography;
		}

		void ShowListDensity (ListDensity density)
		{
			SmallDensity.IsChecked = density == ListDensity.Small;
			MediumDensity.IsChecked = density == ListDensity.Medium;
			LargeDensity.IsChecked = density == ListDensity.Large;
		}

		/// <summary>
		/// Notifies the reader when the automatic read mode or its delay has been saved.
		/// </summary>
		internal event Action? AutoReadChanged;

		void ShowAutoRead ()
		{
			var mode = Preferences.User.AutomaticRead;

			ImmediateRead.IsChecked = mode == AutoReadMode.Immediately;
			DelayedRead.IsChecked = mode == AutoReadMode.AfterDelay;
			NeverRead.IsChecked = mode == AutoReadMode.Never;
			AutoReadDelay.SelectedItem = Preferences.User.AutoReadSeconds;
		}

		void OnAutoReadMode (object sender, RoutedEventArgs e)
		{
			try {
				Preferences.User.AutomaticRead = sender == ImmediateRead ? AutoReadMode.Immediately : sender == NeverRead ? AutoReadMode.Never : AutoReadMode.AfterDelay;
				AutoReadChanged?.Invoke ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				ShowAutoRead ();
				MessageBox.Show (this, "Cannot save the automatic read mode: " + ex.Message, "Settings", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void OnAutoReadDelay (object sender, RoutedEventArgs e)
		{
			if (AutoReadDelay.SelectedItem is not int seconds || seconds == Preferences.User.AutoReadSeconds)
				return;

			try {
				Preferences.User.AutoReadSeconds = seconds;
				AutoReadChanged?.Invoke ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				ShowAutoRead ();
				MessageBox.Show (this, "Cannot save the automatic read delay: " + ex.Message, "Settings", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void OnListDensity (object sender, RoutedEventArgs e)
		{
			var density = sender == SmallDensity ? ListDensity.Small : sender == LargeDensity ? ListDensity.Large : ListDensity.Medium;

			try {
				Preferences.User.Density = density;
				((App) Application.Current).ApplyListDensity (density);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				ShowListDensity (Preferences.User.Density);
				MessageBox.Show (this, "Cannot save text size and spacing: " + ex.Message, "Settings", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void OnGravatar (object sender, RoutedEventArgs e)
		{
			bool enabled = GravatarPhotos.IsChecked == true;

			try {
				Preferences.User.Set ("gravatarPhotos", enabled);
				setGravatar (enabled);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				GravatarPhotos.IsChecked = !enabled;
				MessageBox.Show (this, "Cannot save sender photo preference: " + ex.Message, "Settings", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void ShowTypography ()
		{
			showingTypography = true;
			var settings = Preferences.User.Typography;

			ReadingFamily.SelectedItem = MailFontChoices.Families.Contains (settings.Reading.Family) ? settings.Reading.Family : MailTypography.Default.Reading.Family;
			ComposeFamily.SelectedItem = MailFontChoices.Families.Contains (settings.Composing.Family) ? settings.Composing.Family : MailTypography.Default.Composing.Family;
			ReadingPoints.SelectedItem = settings.Reading.Points;
			ComposePoints.SelectedItem = settings.Composing.Points;
			HtmlFamily.IsChecked = settings.OverrideHtmlFamily;
			HtmlSize.IsChecked = settings.OverrideHtmlSize;

			showingTypography = false;
		}

		void OnTypography (object sender, RoutedEventArgs e)
		{
			if (showingTypography || ReadingFamily.SelectedItem is not string reading || ReadingPoints.SelectedItem is not double readSize ||
				ComposeFamily.SelectedItem is not string composing || ComposePoints.SelectedItem is not double composeSize)
				return;
			try {
				Preferences.User.Typography = new MailTypography (new MailFont (reading, readSize), new MailFont (composing, composeSize), HtmlFamily.IsChecked == true, HtmlSize.IsChecked == true);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				ShowTypography ();
				MessageBox.Show (this, "Cannot save mail fonts: " + ex.Message, "Settings", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void ShowComposeFormat ()
		{
			bool html = Preferences.User.DefaultComposeFormat == TextFormat.Html;

			HtmlFormat.IsChecked = html;
			PlainFormat.IsChecked = !html;
		}

		void OnComposeFormat (object sender, RoutedEventArgs e)
		{
			try {
				Preferences.User.DefaultComposeFormat = HtmlFormat.IsChecked == true ? TextFormat.Html : TextFormat.Plain;
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				ShowComposeFormat ();
				MessageBox.Show (this, "Cannot save the default composition format: " + ex.Message, "Settings", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void SetAccounts (IReadOnlyList<MailAccount> accounts)
		{
			AccountsList.ItemsSource = accounts.Select (Row).ToArray ();
			EmptyNotice.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
		}

		async void OnAddAccount (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.AddAccount");

			if (await addAccount (this) is { } accounts)
				SetAccounts (accounts);
		}

		static AccountRow Row (MailAccount account)
		{
			string address = account.EmailAddress ?? account.Login;
			string host = account.Host.TrimEnd ('.').ToLowerInvariant ();
			bool outlook = address.Split ('@').Last ().ToLowerInvariant () is "outlook.com" or "hotmail.com" or "live.com" or "msn.com";
			string service, logo;

			switch (account.Provider, host) {
			case (MailHost.Gmail, _):
			case (_, "imap.gmail.com" or "imap.googlemail.com" or "pop.gmail.com"):
				(service, logo) = ("Gmail", "google");
				break;
			case (MailHost.Microsoft365, _):
			case (_, "outlook.office365.com" or "imap-mail.outlook.com"):
				(service, logo) = outlook ? ("Outlook.com", "outlook") : ("Microsoft 365 / Exchange Online", "office365");
				break;
			case (_, "imap.mail.yahoo.com" or "pop.mail.yahoo.com" or "imap.mail.yahoo.co.jp" or "pop.mail.yahoo.co.jp"):
				(service, logo) = ("Yahoo! Mail", "yahoo");
				break;
			default:
				(service, logo) = (account.Provider == MailHost.Pop3 ? "POP3" : "IMAP", "other");
				break;
			}

			return new AccountRow (account, address, $"{service} · {account.Host}", new Uri ($"pack://application:,,,/DoodleMail.Desktop;component/Assets/Providers/{logo}.png"));
		}

		void OnManage (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.Manage");

			if (sender is not FrameworkElement { DataContext: AccountRow row })
				return;

			AccountsList.SelectedItem = row;

			var account = row.Account;

			ContactPhotoOptions.Visibility = account.Provider is MailHost.Microsoft365 or MailHost.Gmail ? Visibility.Visible : Visibility.Collapsed;
			if (ContactPhotoOptions.Visibility == Visibility.Visible) {
				ShowPhotoPermissions (account.Id);
				PhotoPermissionStatus.Text = "";
			}

			reviewedFolders = null;
			ReviewFolders.Visibility = account.Provider == MailHost.Pop3 ? Visibility.Collapsed : Visibility.Visible;
			EmailAddress.Text = row.Address;
			SenderName.Text = account.DisplayName;
			Servers.LoadAccount (account);

			try {
				// OAuth profiles store a token cache rather than an incoming password.
				if (Servers.IncomingPassword.IsEnabled)
					Servers.IncomingPassword.Password = AccountSignIn.UnprotectPassword (book.ReadCredential (account.Id), account.Id);

				if (book.ReadSmtpCredential (account.Id) is { } smtp) {
					Servers.SmtpPassword.Password = AccountSignIn.UnprotectPassword (smtp, account.Id);
					smtpPrefilled = true;
				}
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or
				CryptographicException or KeyNotFoundException) {
				ClearPasswords ();
				MessageBox.Show (this, "Cannot load the saved passwords: " + ex.Message, "Manage account", MessageBoxButton.OK, MessageBoxImage.Error);

				return;
			}

			EditError.Text = "";
			AccountListPage.Visibility = Visibility.Collapsed;
			ManagePage.Visibility = Visibility.Visible;
			EditScroll.ScrollToTop ();
			SenderName.Focus ();
		}

		void OnReviewFolders (object sender, RoutedEventArgs e)
		{
			if (AccountsList.SelectedItem is not AccountRow row)
				return;

			try {
				var account = reviewedFolders ?? row.Account;
				var choices = MailDiscovery.CachedFolders (account);

				if (FolderWindow.Review (this, account, choices) is { } updated)
					reviewedFolders = updated;

				EditError.Text = choices.Names.Length == 0 ? "No folders have been synced. Reconnect to this account to refresh the folder list." : "";
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or
				InvalidOperationException or JsonException) {
				EditError.Text = "Cannot load the saved folder list: " + ex.Message;
			}
		}

		void ShowPhotoPermissions (Guid id)
		{
			var directory = ((App) Application.Current).PhotoDirectory (id);

			ContactPhotos.IsChecked = directory.HasValue;
			DirectoryPhotos.IsChecked = directory == true;
		}

		async void OnPhotoPermissions (object sender, RoutedEventArgs e)
		{
			if (AccountsList.SelectedItem is not AccountRow { Account: var account } ||
				account.Provider is not (MailHost.Microsoft365 or MailHost.Gmail))
				return;

			bool directory = ContactPhotos.IsChecked == true && DirectoryPhotos.IsChecked == true;
			using var consent = new CancellationTokenSource ();

			photoConsent = consent;
			IsEnabled = false;
			PhotoPermissionStatus.Text = "";

			try {
				byte[]? credential = null;

				if (ContactPhotos.IsChecked == true) {
					PhotoPermissionStatus.Text = "Waiting for browser authorization...";
					var access = await AccountSignIn.PhotoAccessAsync (account, directory, null, consent.Token);
					credential = access.Credential;
				}

				consent.Token.ThrowIfCancellationRequested ();
				book.SetPhotoGrant (account.Id, credential, directory);

				((App) Application.Current).SetPhotoAccount (book, account, credential == null ? null : (credential, directory));

				DirectoryPhotos.IsChecked = directory;
				PhotoPermissionStatus.Text = credential == null ? "Provider photos are off." : "Photo permissions saved.";
			} catch (Exception ex) when (MainWindow.IsConnectionError (ex) || ex is InvalidJwtException) {
				ShowPhotoPermissions (account.Id);
				PhotoPermissionStatus.Text = "Photo permissions were not changed: " + ex.Message;
			} finally {
				photoConsent = null;
				IsEnabled = true;
			}
		}

		async void OnDeleteAccount (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.DeleteAccount");

			if (AccountsList.SelectedItem is not AccountRow row)
				return;

			IsEnabled = false;

			try {
				if (await deleteAccount (this, row.Account) is { } accounts) {
					SetAccounts (accounts);
					OnBackToList (sender, e);
				}
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or
				KeyNotFoundException or InvalidOperationException or NotSupportedException or FormatException or JsonException) {
				EditError.Text = "Cannot delete account: " + ex.Message;
			} finally {
				IsEnabled = true;
			}
		}

		void OnOutgoingIdentityChanged (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.OutgoingIdentityChanged");

			if (!smtpPrefilled || AccountsList.SelectedItem is not AccountRow { Account.Smtp: { } smtp })
				return;

			if (StringComparer.OrdinalIgnoreCase.Equals (smtp.Host, Servers.SmtpHost.Text.Trim ()) && smtp.Username == Servers.SmtpUser.Text.Trim ())
				return;

			Servers.SmtpPassword.Clear ();
			smtpPrefilled = false;
		}

		void ClearPasswords ()
		{
			smtpPrefilled = false;
			Servers.IncomingPassword.Clear ();
			Servers.SmtpPassword.Clear ();
		}

		void OnBackToList (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.BackToList");

			ClearPasswords ();

			ManagePage.Visibility = Visibility.Collapsed;
			AccountListPage.Visibility = Visibility.Visible;
			AccountsList.Focus ();
		}

		async void OnSaveAccount (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.SaveAccount");

			if (AccountsList.SelectedItem is not AccountRow row)
				return;

			var account = row.Account;

			if (Servers.ValidateFields (requireSmtp: account.Smtp != null) is { } error) {
				EditError.Text = error;

				return;
			}

			int port = int.Parse (Servers.IncomingPort.Text);
			var smtp = Servers.ReadSmtp ();
			string password = Servers.IncomingPassword.Password, outgoing = Servers.SmtpPassword.Password;
			bool clear = outgoing.Length == 0;
			var security = (ConnectionSecurity) Servers.IncomingSecurity.SelectedIndex;

			if ((security == ConnectionSecurity.None && account.Security != security ||
				smtp?.Security == ConnectionSecurity.None && account.Smtp?.Security != smtp.Security) &&
				MessageBox.Show (this, "Without TLS, someone on the network may read your mail and password. Save anyway?",
					"Unencrypted connection", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			IsEnabled = false;

			try {
				var updated = (reviewedFolders ?? account) with { Port = port, Security = security, Smtp = smtp, DisplayName = SenderName.Text.Trim () };
				var accounts = await saveAccount (updated, password.Length == 0 ? null : AccountSignIn.ProtectPassword (password, account.Id),
					outgoing.Length == 0 ? null : AccountSignIn.ProtectPassword (outgoing, account.Id), clear);

				SetAccounts (accounts);
				AccountsList.SelectedItem = AccountsList.Items.OfType<AccountRow> ().FirstOrDefault (r => r.Account.Id == account.Id);
				OnBackToList (sender, e);
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or
				CryptographicException or KeyNotFoundException or InvalidOperationException) {
				EditError.Text = "Cannot save account settings: " + ex.Message;
			} finally {
				IsEnabled = true;
			}
		}

		void OnLayout (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.Layout");

			setLayout (BelowPane.IsChecked == true);
		}
	}
}
