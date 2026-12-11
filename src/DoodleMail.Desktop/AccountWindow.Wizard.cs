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
		bool wizardBusy;
		Border? invalid;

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

			Continue.IsEnabled = !wizardBusy && ValidAddress (Email.Text) && (ServerPage.Visibility != Visibility.Visible ||
				Servers.ValidateFields (requireSmtp: true) == null);
		}

		void OnWizardChanged (object sender, RoutedEventArgs e)
		{
			if (invalid?.Child == sender)
				ClearError ();

			UpdateContinue ();
		}

		void ClearError ()
		{
			invalid?.ClearValue (Border.BorderBrushProperty);
			invalid = null;
			Info.ClearValue (TextBlock.ForegroundProperty);
			Info.Text = "";
		}

		void SetErrorText (string text)
		{
			Info.Foreground = Brushes.Red;
			Info.Text = text;
		}

		void OnAlternate (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Alternate");

			ClearError ();

			AddressPage.Visibility = Continue.Visibility = Visibility.Collapsed;
			Fields.Visibility = Back.Visibility = Connect.Visibility = Visibility.Visible;
			Login.Text = Email.Text.Trim ();

			ShowIdentityDetails ();

			Info.Text = "Choose a provider to connect.";
		}

		void OnBack (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Back");

			ClearError ();

			IdentityDetails.Visibility = ServerPage.Visibility = Fields.Visibility = Back.Visibility = Connect.Visibility = Visibility.Collapsed;
			AddressPage.Visibility = Continue.Visibility = Visibility.Visible;
			Servers.IncomingPassword.Clear ();
			Servers.SmtpPassword.Clear ();
			Password.Clear ();
			Info.Text = "";

			UpdateContinue ();

			Email.Focus ();
		}

		void OnProviderSignIn (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.ProviderSignIn");

			ServerPage.Visibility = Visibility.Collapsed;
			OnAlternate (sender, e);

			if (ProviderSignIn.Tag is MailHost.Gmail)
				Google.IsChecked = true;
			else
				Microsoft.IsChecked = true;
		}

		async Task DiscoverAsync ()
		{
			var address = Email.Text.Trim ();

			Info.Text = "Looking up IMAP and SMTP services...";

			var (profile, note) = await IspDatabase.Default.LookupAsync (address, stop.Token);
			Endpoint? incoming = null, outgoing = null;

			if (profile == null) {
				var results = await Task.WhenAll (
					MailDiscovery.SuggestEndpointAsync (address, false, stop.Token),
					MailDiscovery.SuggestEndpointAsync (address, true, stop.Token)
				);

				incoming = results[0].Endpoint;
				outgoing = results[1].Endpoint;
				note += " " + string.Join (" ", results.Select (r => r.Note));
			}

			stop.Token.ThrowIfCancellationRequested ();

			switch (profile?.Imap.OAuth == true ? profile.Imap.Host.ToLowerInvariant () : null) {
			case "imap.gmail.com":
			case "imap.googlemail.com":
				ProviderSignIn.Tag = MailHost.Gmail;
				break;
			case "outlook.office365.com":
				ProviderSignIn.Tag = MailHost.Microsoft365;
				break;
			default:
				ProviderSignIn.Tag = null;
				break;
			}

			ProviderSignIn.Visibility = ProviderSignIn.Tag == null ? Visibility.Collapsed : Visibility.Visible;
			ProviderSignIn.Content = ProviderSignIn.Tag is MailHost.Gmail ? "Use Google browser sign-in (recommended)" : "Use Microsoft browser sign-in (recommended)";

			Servers.IncomingUser.Text = profile?.Imap.Username ?? address;
			Servers.IncomingHost.Text = profile?.Imap.Host ?? incoming?.Host ?? "";
			Servers.IncomingPort.Text = (profile?.Imap.Port ?? incoming?.Port ?? 993).ToString ();

			ServerSettingsForm.SetSecurityChoices (Servers.IncomingSecurity, profile?.Imap.Security, incoming?.StartTls == true ? ConnectionSecurity.StartTls : ConnectionSecurity.SslTls);

			Servers.SmtpHost.Text = profile?.Smtp.Host ?? outgoing?.Host ?? "";
			Servers.SmtpPort.Text = (profile?.Smtp.Port ?? outgoing?.Port ?? 587).ToString ();

			ServerSettingsForm.SetSecurityChoices (Servers.SmtpSecurity, profile?.Smtp.Security, outgoing?.StartTls != false ? ConnectionSecurity.StartTls : ConnectionSecurity.SslTls);

			Servers.SmtpUser.Text = profile?.Smtp.Username ?? address;

			ShowIdentityDetails ();

			Info.Text = note + " Review the server names before signing in.";
			AddressPage.Visibility = Visibility.Collapsed;
			ServerPage.Visibility = Back.Visibility = Visibility.Visible;
		}

		void ShowIdentityDetails ()
		{
			ServerTitle.Text = ValidAddress (Email.Text) ? Email.Text.Trim () : "Account details";
			SenderIdentity.Visibility = Fields.Visibility != Visibility.Visible || Other.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
			IdentityDetails.Visibility = Visibility.Visible;
		}

		async Task VerifyAsync ()
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, Servers.IncomingUser.Text.Trim (), Servers.IncomingHost.Text.Trim (), int.Parse (Servers.IncomingPort.Text)) {
				EmailAddress = Email.Text.Trim (),
				Description = AccountDescription.Text.Trim (),
				DisplayName = SenderName.Text.Trim (),
				Security = (ConnectionSecurity) Servers.IncomingSecurity.SelectedIndex,
				Smtp = Servers.ReadSmtp ()
			};

			if (account.Security == ConnectionSecurity.None && MessageBox.Show (this,
				"Without TLS, someone on the network may read your IMAP password and mail. Connect anyway?",
				"Unencrypted IMAP connection", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			Info.Text = "Verifying IMAP sign-in...";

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
					text = "IMAP sign-in was rejected. Check your password or use your provider's browser sign-in option.";
					break;
				case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain or SocketError.NoRecovery }:
				case IOException io when io.Message.StartsWith ("Failed to resolve host:", StringComparison.Ordinal):
					invalid = Servers.HostBorder;
					text = "The IMAP hostname could not be resolved. Check the incoming server name.";
					break;
				case SocketException or TimeoutException:
					invalid = Servers.PortBorder;
					text = "Could not connect to the IMAP port. Check the port and network connection.";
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

			bool discovering = AddressPage.Visibility == Visibility.Visible;

			ClearError ();

			wizardBusy = true;
			IdentityDetails.IsEnabled = AddressPage.IsEnabled = ServerPage.IsEnabled = Continue.IsEnabled = Back.IsEnabled = false;

			try {
				if (discovering)
					await DiscoverAsync ();
				else
					await VerifyAsync ();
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

				if (IsVisible && ServerPage.Visibility == Visibility.Visible) {
					if (invalid?.Child is Control control)
						control.Focus ();
					else if (discovering)
						AccountDescription.Focus ();
				}
			}
		}
	}
}
