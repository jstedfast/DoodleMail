// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using Google.Apis.Auth.OAuth2.Responses;
using MailKit;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Identity.Client;
using TlsAuthenticationException = System.Security.Authentication.AuthenticationException;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Guides the user through adding an account or reconnecting an existing one.
	/// </summary>
	/// <remarks>
	/// A new account starts with address discovery. An existing account skips address entry
	/// and offers to reconnect; closing either dialog cancels its pending work.
	/// </remarks>
	internal partial class AccountWindow : Window
	{
		readonly AccountBook book;

		/// <summary>
		/// Gets or initializes the reader connection offered to the sign-in operation.
		/// </summary>
		/// <remarks>
		/// Supplying the main window's connection lets sign-in use the same reader session.
		/// </remarks>
		/// <value>The shared reader connection, or null when none was supplied.</value>
		internal ReaderConnection? ReaderConnection { get; init; }

		readonly LocalStore archive;
		readonly MailAccount? existing;
		readonly CancellationTokenSource stop = new CancellationTokenSource ();

		/// <summary>
		/// Gets the account returned by successful sign-in.
		/// </summary>
		/// <remarks>
		/// Read this result after the wizard has accepted the account.
		/// </remarks>
		/// <value>The connected profile, or null before a successful connection.</value>
		internal MailAccount? Connected { get; private set; }

		/// <summary>
		/// Gets the mailbox count reported during sign-in.
		/// </summary>
		/// <remarks>
		/// This is the reported total, not the length of the initial page.
		/// </remarks>
		/// <value>The reported count, initially zero.</value>
		internal int MessageCount { get; private set; }

		/// <summary>
		/// Gets the initial inbox rows returned during sign-in.
		/// </summary>
		/// <remarks>
		/// Callers can display these rows without requesting the first page again.
		/// </remarks>
		/// <value>The initial page, or null if sign-in supplied none.</value>
		internal InboxRow[]? InboxPage { get; private set; }

		/// <summary>
		/// Prepares the account wizard for address entry or for reconnecting a saved account.
		/// </summary>
		/// <remarks>
		/// Reconnect mode skips address entry; closing the window cancels an outstanding connection attempt.
		/// </remarks>
		/// <param name="book">The account database to use.</param>
		/// <param name="archive">The local store for downloaded messages.</param>
		/// <param name="existing">The account to reconnect, or null to add an account.</param>
		public AccountWindow (AccountBook book, LocalStore archive, MailAccount? existing = null)
		{
			InitializeComponent ();
			Servers.FieldChanged += OnWizardChanged;
			this.book = book;
			this.archive = archive;
			this.existing = existing;

			if (existing != null) {
				Continue.IsVisible = false;
				AddressPage.IsVisible = false;
				EditFolders.IsVisible = existing.Provider != MailHost.Pop3;
				DownloadPop.IsVisible = existing.Provider == MailHost.Pop3;
				Info.Text = $"Reconnect to {existing.Label} and check the Inbox.";
			} else {
				Title = "Add account";
				Connect.IsVisible = false;
				Opened += (_, _) => Email.Focus ();
			}

			Opened += OnOpened;
			Closed += (_, _) => stop.Cancel ();
		}

		void OnOpened (object? sender, EventArgs e)
		{
			// Keep the size-to-content dialog within the screen's work area; the scroll viewer takes the overflow.
			if (Screens.ScreenFromWindow (this) is { } screen)
				MaxHeight = screen.WorkingArea.Height / screen.Scaling;
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}

		Task<MailAccount?> ChooseFolders (MailAccount account, FolderChoices choices)
		{
			return FolderWindow.Review (this, account, choices);
		}

		async void OnConnect (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Connect");
			ClearError ();
			if (existing == null)
				return;

			Connect.IsEnabled = false;
			Info.Text = "Connecting securely...";

			try {
				await ConnectAccountAsync (existing, "");
			} finally {
				Connect.IsEnabled = true;
			}
		}

		async void OnOpenImapHelp (object? sender, RoutedEventArgs e)
		{
			e.Handled = true;

			if ((sender as Control)?.Tag is string url && !DesktopLauncher.Open (url))
				await MessageBox.ShowAsync (this, "Cannot open the help page in a web browser.", Title ?? "", MessageBoxButton.OK, MessageBoxImage.Error);
		}

		async Task ConnectAccountAsync (MailAccount account, string password)
		{
			try {
				(Connected, MessageCount, InboxPage) = await AccountSignIn.ConnectAsync (book, account, password, existing != null,
					!account.FoldersConfigured || EditFolders.IsChecked == true ? ChooseFolders : null,
					existing?.Provider == MailHost.Pop3 && DownloadPop.IsChecked == true ? archive : null, stop.Token, connection: ReaderConnection);

				if (IsVisible)
					Close (true);
			} catch (OperationCanceledException) {
				Info.Text = "Sign-in canceled.";
			} catch (InvalidOperationException ex) {
				SetErrorText (ex.Message);
			} catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067) {
				SetErrorText ("This mailbox is already in your account list.");
			} catch (AuthenticationException) when (account.Provider == MailHost.Microsoft365) {
				Info.Text = "Microsoft's IMAP server rejected the sign-in. Check access for your mailbox:";
				MicrosoftImapHelp.IsVisible = true;
			} catch (AuthenticationException) when (account.Provider == MailHost.Gmail) {
				Info.Text = "Gmail's IMAP server rejected the sign-in.";
				GmailImapHelp.IsVisible = true;
			} catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException or MsalException or TokenResponseException or
				AuthenticationException or SslHandshakeException or TimeoutException or TlsAuthenticationException or CommandException or ProtocolException or
				CryptographicException or SqliteException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException or FormatException or HttpListenerException or Win32Exception) {
				SetErrorText ($"Could not connect ({ex.GetType ().Name}). Check the account, app registration, IMAP access, and TLS settings.");
			}
		}
	}
}
