// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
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
	public partial class AccountWindow : Window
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
				Continue.Visibility = Visibility.Collapsed;
				AddressPage.Visibility = Visibility.Collapsed;
				Fields.Visibility = Visibility.Collapsed;
				EditFolders.Visibility = existing.Provider == MailHost.Pop3 ? Visibility.Collapsed : Visibility.Visible;
				DownloadPop.Visibility = existing.Provider == MailHost.Pop3 ? Visibility.Visible : Visibility.Collapsed;
				Info.Text = $"Reconnect to {existing.Label} and check the Inbox.";
			} else {
				Title = "DoodleMail | Add account";
				Connect.Visibility = Visibility.Collapsed;
				Loaded += (_, _) => Email.Focus ();
			}

			Closed += (_, _) => stop.Cancel ();
		}

		void OnProvider (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Provider");
			if (Manual != null) {
				Manual.Visibility = Other.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
				SenderIdentity.Visibility = Manual.Visibility;
			}
		}

		void OnProtocol (object sender, SelectionChangedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Protocol");
			SetDefaultPort ();
		}

		void OnTransport (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Transport");
			SetDefaultPort ();
		}

		void SetDefaultPort ()
		{
			if (Port != null)
				Port.Text = Protocol.SelectedIndex == 1 ? (StartTls.IsChecked == true ? "110" : "995") : (StartTls.IsChecked == true ? "143" : "993");
		}

		async void OnDiscover (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Discover");
			ClearError ();
			Back.IsEnabled = Fields.IsEnabled = Connect.IsEnabled = false;

			try {
				Info.Text = "Looking up mail services for your email domain...";
				var endpoint = await MailDiscovery.FindAsync (Login.Text.Trim (), Protocol.SelectedIndex == 1, stop.Token);

				if (endpoint == null) {
					Info.Text = "No usable DNS mail service found. Enter the settings from your provider.";

					return;
				}

				Host.Text = endpoint.Host;
				StartTls.IsChecked = endpoint.StartTls;
				Port.Text = endpoint.Port.ToString ();
				Info.Text = $"DNS suggests {endpoint.Host}:{endpoint.Port}. Verify this is your provider before connecting.";
			} catch (OperationCanceledException) {
				Info.Text = "Lookup canceled.";
			} catch (Exception ex) when (ex is DnsClient.DnsResponseException or SocketException or ArgumentException or InvalidOperationException) {
				Info.Text = $"Lookup failed: {ex.Message} You can enter settings manually.";
			} finally {
				Back.IsEnabled = Fields.IsEnabled = Connect.IsEnabled = true;
			}
		}

		MailAccount? ChooseFolders (MailAccount account, FolderChoices choices)
		{
			return FolderWindow.Review (this, account, choices);
		}

		async void OnConnect (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Connect");
			ClearError ();
			var provider = Google.IsChecked == true ? MailHost.Gmail : Other.IsChecked != true ? MailHost.Microsoft365 :
				Protocol.SelectedIndex == 1 ? MailHost.Pop3 : MailHost.Other;
			var login = Login.Text.Trim ();
			var host = Host.Text.Trim ();
			var port = 993;

			if (existing == null && (login.Length == 0 || (provider is MailHost.Other or MailHost.Pop3) &&
				(Uri.CheckHostName (host) == UriHostNameType.Unknown || !int.TryParse (Port.Text, out port) || port < 1 || port > 65535 || Password.Password.Length == 0))) {
				SetErrorText ("Enter a login and, for other IMAP providers, a valid host, TLS port, and password.");

				return;
			}

			IdentityDetails.IsEnabled = Back.IsEnabled = Fields.IsEnabled = Connect.IsEnabled = false;
			Info.Text = "Connecting securely...";

			try {
				var account = existing ?? new MailAccount (Guid.NewGuid (), provider, login, host, port) {
					Description = AccountDescription.Text.Trim (),
					DisplayName = provider is MailHost.Other or MailHost.Pop3 ? SenderName.Text.Trim () : "",
					EmailAddress = ValidAddress (Email.Text) ? Email.Text.Trim () : null,
					Security = Other.IsChecked == true && StartTls.IsChecked == true ? ConnectionSecurity.StartTls : ConnectionSecurity.SslTls };
				(Connected, MessageCount, InboxPage) = await AccountSignIn.ConnectAsync (book, account, Password.Password, existing != null,
					!account.FoldersConfigured || EditFolders.IsChecked == true ? ChooseFolders : null,
					existing?.Provider == MailHost.Pop3 && DownloadPop.IsChecked == true ? archive : null, stop.Token, connection: ReaderConnection);

				if (IsVisible)
					DialogResult = true;
			} catch (OperationCanceledException) {
				Info.Text = "Sign-in canceled.";
			} catch (InvalidOperationException ex) {
				SetErrorText (ex.Message);
			} catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067) {
				SetErrorText ("This mailbox is already in your account list.");
			} catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException or MsalException or TokenResponseException or
				AuthenticationException or SslHandshakeException or TimeoutException or TlsAuthenticationException or CommandException or ProtocolException or
				CryptographicException or SqliteException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException or FormatException or HttpListenerException or Win32Exception) {
				SetErrorText ($"Could not connect ({ex.GetType ().Name}). Check the account, app registration, IMAP access, and TLS settings.");
			} finally {
				IdentityDetails.IsEnabled = Back.IsEnabled = Fields.IsEnabled = Connect.IsEnabled = true;
			}
		}
	}
}
