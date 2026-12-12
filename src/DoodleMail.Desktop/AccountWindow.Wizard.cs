// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DoodleMail.Storage;
using MailKit;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using MimeKit;
using TlsAuthenticationException = System.Security.Authentication.AuthenticationException;

namespace DoodleMail.Desktop {
	public partial class AccountWindow
	{
		enum SetupPage { Address, Identity, Incoming, Outgoing }

		ProviderProfile? discoveredProfile;
		int preparedProtocol = -1;
		Endpoint? discoveredImap;
		string? preparedAddress;
		MailAccount? verified;
		bool wizardBusy;
		Border? invalid;
		SetupPage page;

		static bool ValidAddress (string input)
		{
			string text = input.Trim ();

			return MailboxAddress.TryParse (text, out var mailbox) && mailbox.Address == text &&
				mailbox.Domain.Length > 0;
		}

		void UpdateContinue ()
		{
			if (Continue == null)
				return;

			Continue.IsEnabled = !wizardBusy && (page switch {
				SetupPage.Address => ValidAddress (Email.Text),
				SetupPage.Incoming => Servers.ValidateIncoming () == null,
				SetupPage.Outgoing => verified != null && Servers.ValidateOutgoing (true) == null,
				_ => true
			});
		}

		void OnWizardChanged (object sender, RoutedEventArgs e)
		{
			if (invalid?.Child == sender || MicrosoftImapHelp?.Visibility == Visibility.Visible || GmailImapHelp?.Visibility == Visibility.Visible)
				ClearError ();

			UpdateContinue ();
		}

		void ClearError ()
		{
			invalid?.ClearValue (Border.BorderBrushProperty);
			invalid = null;
			MicrosoftImapHelp.Visibility = Visibility.Collapsed;
			GmailImapHelp.Visibility = Visibility.Collapsed;
			Info.ClearValue (TextBlock.ForegroundProperty);
			Info.Text = "";
		}

		void SetErrorText (string text)
		{
			Info.Foreground = Brushes.Red;
			Info.Text = text;
		}

		void ShowPage (SetupPage next)
		{
			page = next;
			AddressPage.Visibility = next == SetupPage.Address ? Visibility.Visible : Visibility.Collapsed;
			IdentityDetails.Visibility = next == SetupPage.Identity ? Visibility.Visible : Visibility.Collapsed;
			ServerPage.Visibility = next is SetupPage.Incoming or SetupPage.Outgoing ? Visibility.Visible : Visibility.Collapsed;
			Servers.IncomingSection.Visibility = next == SetupPage.Incoming ? Visibility.Visible : Visibility.Collapsed;
			Servers.OutgoingSection.Visibility = next == SetupPage.Outgoing ? Visibility.Visible : Visibility.Collapsed;
			Back.Visibility = next == SetupPage.Address ? Visibility.Collapsed : Visibility.Visible;
			Continue.Content = next == SetupPage.Outgoing ? "_Finish" : "C_ontinue";

			UpdateContinue ();
		}

		void OnBack (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Back");

			ClearError ();

			verified = null;

			ShowPage (page switch {
				SetupPage.Outgoing => SetupPage.Incoming,
				SetupPage.Incoming => SetupPage.Identity,
				_ => SetupPage.Address
			});

			FocusPage ();
		}

		void FocusPage ()
		{
			Control target = page switch {
				SetupPage.Identity => AccountDescription,
				SetupPage.Incoming => Servers.IncomingUser,
				SetupPage.Outgoing => Servers.SmtpUser,
				_ => Email
			};

			target.Focus ();
		}

		async Task<bool> TryBrowserSignInAsync (string address, MailHost? provider)
		{
			if (provider is not { } host || !AccountSignIn.HasRegistration (host))
				return false;

			var account = new MailAccount (Guid.NewGuid (), host, address, host == MailHost.Gmail ? "imap.gmail.com" : "outlook.office365.com", 993) {
				EmailAddress = address
			};

			Info.Text = host == MailHost.Gmail ? "Signing in with Google..." : "Signing in with Microsoft...";

			await ConnectAccountAsync (account, "");

			return true;
		}

		async Task DiscoverAsync ()
		{
			var address = Email.Text.Trim ();
			var domain = MailboxAddress.Parse (address).Domain;

			if (preparedAddress == address) {
				ShowPage (SetupPage.Identity);
				return;
			}

			Servers.IncomingPassword.Clear ();
			Servers.SmtpPassword.Clear ();
			AccountDescription.Clear ();
			SenderName.Clear ();
			preparedProtocol = -1;
			preparedAddress = null;
			Protocol.SelectedIndex = 0;

			if (await TryBrowserSignInAsync (address, IspDatabase.OAuthProvider (domain)))
				return;

			Info.Text = "Looking up IMAP and SMTP services...";

			var (profile, _) = await IspDatabase.Default.LookupAsync (address, stop.Token);
			stop.Token.ThrowIfCancellationRequested ();
			if (await TryBrowserSignInAsync (address, IspDatabase.OAuthProvider (profile?.Imap)))
				return;

			Endpoint? incoming = null, outgoing = null;
			string note = "";

			if (profile is not { Imap: not null, Smtp: not null }) {
				var results = await Task.WhenAll (
					MailDiscovery.SuggestEndpointAsync (address, false, stop.Token),
					MailDiscovery.SuggestEndpointAsync (address, true, stop.Token)
				);

				incoming = results[0].Endpoint;
				outgoing = results[1].Endpoint;
				note = string.Join (" ", results.Select (r => r.Note));
			}

			stop.Token.ThrowIfCancellationRequested ();

			discoveredProfile = profile;
			discoveredImap = incoming;
			preparedAddress = address;

			Servers.SmtpHost.Text = profile?.Smtp?.Host ?? outgoing?.Host ?? "";
			Servers.SmtpPort.Text = (profile?.Smtp?.Port ?? outgoing?.Port ?? 587).ToString ();

			ServerSettingsForm.SetSecurityChoices (Servers.SmtpSecurity, profile?.Smtp?.Security, outgoing?.StartTls != false ? ConnectionSecurity.StartTls : ConnectionSecurity.SslTls);

			Servers.SmtpUser.Text = profile?.Smtp?.Username ?? address;

			ServerTitle.Text = address;
			Info.Text = note;

			ShowPage (SetupPage.Identity);
		}

		async Task ShowIncomingAsync ()
		{
			bool pop = Protocol.SelectedIndex == 1;

			if (preparedProtocol != Protocol.SelectedIndex) {
				var server = pop ? discoveredProfile?.Pop3 : discoveredProfile?.Imap;
				var endpoint = pop ? null : discoveredImap;
				string address = Email.Text.Trim ();

				if (pop && server == null) {
					try {
						endpoint = await MailDiscovery.FindAsync (address, true, stop.Token);
					} catch (Exception ex) when (ex is DnsClient.DnsResponseException or SocketException or InvalidOperationException) {
						Info.Text = $"POP3 lookup failed: {ex.Message} Enter the settings from your provider.";
					}
				}

				stop.Token.ThrowIfCancellationRequested ();
				Servers.IncomingPassword.Clear ();
				Servers.IncomingHeading.Text = pop ? "Incoming mail (POP3)" : "Incoming mail (IMAP)";
				Servers.IncomingUser.Text = server?.Username ?? address;
				Servers.IncomingHost.Text = server?.Host ?? endpoint?.Host ?? "";
				Servers.IncomingPort.Text = (server?.Port ?? endpoint?.Port ?? (pop ? 995 : 993)).ToString ();

				ServerSettingsForm.SetSecurityChoices (Servers.IncomingSecurity, server?.Security,
					endpoint?.StartTls == true ? ConnectionSecurity.StartTls : ConnectionSecurity.SslTls);

				preparedProtocol = Protocol.SelectedIndex;
			}

			ShowPage (SetupPage.Incoming);
		}

		async Task VerifyAsync ()
		{
			var account = new MailAccount (Guid.NewGuid (), Protocol.SelectedIndex == 1 ? MailHost.Pop3 : MailHost.Other,
				Servers.IncomingUser.Text.Trim (), Servers.IncomingHost.Text.Trim (), int.Parse (Servers.IncomingPort.Text)) {
				EmailAddress = Email.Text.Trim (),
				Description = AccountDescription.Text.Trim (),
				DisplayName = SenderName.Text.Trim (),
				Security = (ConnectionSecurity) Servers.IncomingSecurity.SelectedIndex
			};

			if (account.Security == ConnectionSecurity.None && MessageBox.Show (this,
				"Without TLS, someone on the network may read your incoming password and mail. Connect anyway?",
				"Unencrypted connection", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			Info.Text = "Verifying incoming mail sign-in...";

			await AccountSignIn.VerifyIncomingAsync (account, Servers.IncomingPassword.Password, stop.Token);

			stop.Token.ThrowIfCancellationRequested ();

			verified = account;
			Info.Text = "Incoming sign-in verified. Review the outgoing mail settings.";

			ShowPage (SetupPage.Outgoing);
		}

		async Task FinishAsync ()
		{
			var account = verified! with { Smtp = Servers.ReadSmtp () };
			Info.Text = "Finishing account setup...";

			(Connected, MessageCount, InboxPage) = await AccountSignIn.ConnectAsync (book, account, Servers.IncomingPassword.Password, false,
				ChooseFolders, null, stop.Token,
				connection: ReaderConnection, smtpPassword: Servers.SmtpPassword.Password);

			if (IsVisible)
				DialogResult = true;
		}

		void ShowVerificationError (Exception error)
		{
			string text = "Could not add the account: " + error.Message;

			for (Exception? ex = error; ex != null; ex = ex.InnerException) {
				switch (ex) {
				case AccountSignIn.ImapSecurityMismatchException:
					invalid = Servers.SecurityBorder;
					text = ex.Message;
					break;
				case SslHandshakeException or TlsAuthenticationException or NotSupportedException:
					invalid = Servers.SecurityBorder;
					text = "Could not establish the selected secure connection. Check the security type, port, and server certificate.";
					break;
				case AuthenticationException:
					invalid = Servers.PasswordBorder;
					text = "Incoming sign-in was rejected. Check your password and the authentication methods supported by your provider.";
					break;
				case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain or SocketError.NoRecovery }:
				case IOException io when io.Message.StartsWith ("Failed to resolve host:", StringComparison.Ordinal):
					invalid = Servers.HostBorder;
					text = "The incoming hostname could not be resolved. Check the incoming server name.";
					break;
				case SocketException or TimeoutException:
					invalid = Servers.PortBorder;
					text = "Could not connect to the incoming port. Check the port and network connection.";
					break;
				}

				if (invalid != null)
					break;
			}

			if (invalid != null)
				invalid.BorderBrush = Brushes.Red;

			SetErrorText (text);
		}

		async void OnContinue (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Continue");

			if (!Continue.IsEnabled)
				return;

			var previous = page;

			ClearError ();

			wizardBusy = true;
			IdentityDetails.IsEnabled = AddressPage.IsEnabled = ServerPage.IsEnabled = Continue.IsEnabled = Back.IsEnabled = false;

			try {
				switch (page) {
				case SetupPage.Address:
					await DiscoverAsync ();
					break;
				case SetupPage.Identity:
					await ShowIncomingAsync ();
					break;
				case SetupPage.Incoming:
					await VerifyAsync ();
					break;
				case SetupPage.Outgoing:
					await FinishAsync ();
					break;
				}
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			} catch (OperationCanceledException) {
				Info.Text = "Sign-in canceled. No account was added.";
			} catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067) {
				SetErrorText ("This mailbox is already in your account list.");
			} catch (Exception ex) when (ex is SocketException or IOException or TimeoutException or ProtocolException or CommandException or
				AuthenticationException or SslHandshakeException or TlsAuthenticationException or
				InvalidOperationException or NotSupportedException or SqliteException or CryptographicException or UnauthorizedAccessException or FormatException or ArgumentException) {
				ShowVerificationError (ex);
			} finally {
				wizardBusy = false;
				IdentityDetails.IsEnabled = AddressPage.IsEnabled = ServerPage.IsEnabled = Back.IsEnabled = true;
				UpdateContinue ();

				if (IsVisible) {
					if (invalid?.Child is Control control)
						control.Focus ();
					else if (previous != page)
						FocusPage ();
				}
			}
		}
	}
}
