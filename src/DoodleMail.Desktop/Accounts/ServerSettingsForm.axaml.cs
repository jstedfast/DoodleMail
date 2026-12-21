// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Collects incoming and outgoing server addresses, ports, credentials, and TLS settings.
	/// </summary>
	/// <remarks>
	/// Incoming mail and SMTP have separate credentials and security selections.
	/// A change to either side notifies the hosting account dialog.
	/// </remarks>
	public partial class ServerSettingsForm : UserControl
	{
		/// <summary>
		/// Reports edits to incoming or outgoing settings.
		/// </summary>
		/// <remarks>
		/// The original field and event arguments are forwarded so the dialog can revalidate its inputs.
		/// </remarks>
		internal event EventHandler<RoutedEventArgs>? FieldChanged;

		/// <summary>
		/// Creates the incoming and SMTP editors and connects their change notifications.
		/// </summary>
		/// <remarks>
		/// Text edits, password changes, and security selections all notify the hosting dialog.
		/// </remarks>
		public ServerSettingsForm ()
		{
			InitializeComponent ();

			foreach (var field in new TextBox[] { IncomingHost, IncomingPort, IncomingUser, SmtpHost, SmtpPort, SmtpUser })
				field.TextChanged += OnFieldChanged;

			IncomingPassword.PasswordChanged += OnFieldChanged;
			SmtpPassword.PasswordChanged += OnFieldChanged;
			IncomingSecurity.SelectionChanged += OnFieldChanged;
			SmtpSecurity.SelectionChanged += OnFieldChanged;
		}

		void OnFieldChanged (object? sender, RoutedEventArgs e)
		{
			FieldChanged?.Invoke (sender, e);
		}

		/// <summary>
		/// Populates the connection security selector and selects its initial value.
		/// </summary>
		/// <remarks>
		/// The plaintext choice remains visible but disabled when the provider requires encryption.
		/// </remarks>
		/// <param name="choices">Selector to populate.</param>
		/// <param name="recommended">Preferred mode to mark and select, if any.</param>
		/// <param name="fallback">Initial mode when no recommendation is available.</param>
		/// <param name="allowPlaintext">Whether the unencrypted mode may be selected.</param>
		internal static void SetSecurityChoices (ComboBox choices, ConnectionSecurity? recommended, ConnectionSecurity fallback, bool allowPlaintext = true)
		{
			string[] labels = ["SSL/TLS", "StartTLS", "None"];
			choices.Items.Clear ();

			for (int i = 0; i < labels.Length; i++) {
				var security = (ConnectionSecurity) i;
				choices.Items.Add (new ComboBoxItem {
					Content = labels[i] + (recommended == security ? " (recommended)" : ""),
					IsEnabled = security != ConnectionSecurity.None || allowPlaintext
				});
			}

			choices.SelectedIndex = (int) (recommended ?? fallback);
		}

		/// <summary>
		/// Fills the editor with an existing account's connection settings.
		/// </summary>
		/// <remarks>
		/// Incoming identity is locked, and the incoming password field is shown only for password-based providers.
		/// </remarks>
		/// <param name="account">Saved account to display.</param>
		internal void LoadAccount (MailAccount account)
		{
			bool passwordLogin = account.Provider is MailHost.Other or MailHost.Pop3;
			IncomingUser.IsReadOnly = IncomingHost.IsReadOnly = true;
			IncomingHeading.Text = account.Provider == MailHost.Pop3 ? "Incoming mail (POP3)" : "Incoming mail (IMAP)";
			IncomingUser.Text = account.Login;
			IncomingHost.Text = account.Host;
			IncomingPort.Text = account.Port.ToString ();
			IncomingPassword.IsEnabled = passwordLogin;
			PasswordLabel.IsVisible = PasswordBorder.IsVisible = passwordLogin;
			SecretHint.IsVisible = !passwordLogin;
			SetSecurityChoices (IncomingSecurity, null, account.Security, passwordLogin);
			SmtpUser.Text = account.Smtp?.Username ?? "";
			SmtpHost.Text = account.Smtp?.Host ?? "";
			SmtpPort.Text = (account.Smtp?.Port ?? 587).ToString ();
			SetSecurityChoices (SmtpSecurity, null, account.Smtp?.Security ?? ConnectionSecurity.StartTls);
		}

		/// <summary>
		/// Checks the current incoming and outgoing fields for missing or invalid values.
		/// </summary>
		/// <remarks>
		/// A partially filled SMTP configuration is validated even when outgoing mail is optional.
		/// </remarks>
		/// <param name="requireSmtp">Whether a complete SMTP configuration is mandatory.</param>
		/// <returns>The first validation message, or null if the fields pass.</returns>
		internal string? ValidateFields (bool requireSmtp)
		{
			return ValidateIncoming () ?? ValidateOutgoing (requireSmtp);
		}

		/// <summary>
		/// Checks the fields required to authenticate to the incoming mail server.
		/// </summary>
		/// <returns>The first incoming settings error, or null if the required fields pass validation.</returns>
		internal string? ValidateIncoming ()
		{
			if (!IncomingHost.IsReadOnly && Uri.CheckHostName ((IncomingHost.Text ?? "").Trim ()) == UriHostNameType.Unknown)
				return "Enter a valid incoming hostname.";

			if (!IncomingUser.IsReadOnly && string.IsNullOrWhiteSpace (IncomingUser.Text))
				return "Enter an incoming username.";

			if (!ValidPort (IncomingPort.Text))
				return "Enter an incoming port between 1 and 65535.";

			if (IncomingSecurity.SelectedIndex < 0)
				return "Choose an incoming connection security type.";

			if (PasswordBorder.IsVisible && IncomingPassword.Password.Length == 0)
				return "Enter the incoming password.";

			return null;
		}

		/// <summary>
		/// Checks SMTP settings without requiring an outgoing password separate from the incoming one.
		/// </summary>
		/// <param name="requireSmtp">True to require SMTP even when the host, login and password are all blank.</param>
		/// <returns>A validation message for invalid SMTP settings, or null if valid or omitted when optional.</returns>
		internal string? ValidateOutgoing (bool requireSmtp)
		{
			if (requireSmtp || !string.IsNullOrWhiteSpace (SmtpHost.Text) || !string.IsNullOrWhiteSpace (SmtpUser.Text) || SmtpPassword.Password.Length != 0) {
				if (Uri.CheckHostName ((SmtpHost.Text ?? "").Trim ()) == UriHostNameType.Unknown || string.IsNullOrWhiteSpace (SmtpUser.Text) ||
					!ValidPort (SmtpPort.Text) || SmtpSecurity.SelectedIndex < 0)
					return "Enter a valid SMTP hostname, username, port (1–65535), and security type.";
			}

			return null;
		}

		static bool ValidPort (string? text)
		{
			return int.TryParse (text, out int port) && port is >= 1 and <= 65535;
		}

		/// <summary>
		/// Reads the outgoing configuration from the editor.
		/// </summary>
		/// <remarks>
		/// Validate the fields first; the password is handled separately from the returned settings.
		/// </remarks>
		/// <returns>SMTP settings with trimmed host and username, or null when no host was entered.</returns>
		/// <exception cref="FormatException">
		/// The SMTP port is not an integer.
		/// </exception>
		/// <exception cref="OverflowException">
		/// The SMTP port does not fit in a signed 32-bit integer.
		/// </exception>
		internal SmtpSettings? ReadSmtp ()
		{
			return string.IsNullOrWhiteSpace (SmtpHost.Text) ? null :
				new SmtpSettings (SmtpHost.Text!.Trim (), int.Parse (SmtpPort.Text ?? ""), (ConnectionSecurity) SmtpSecurity.SelectedIndex, (SmtpUser.Text ?? "").Trim ());
		}
	}
}
