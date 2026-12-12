// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Selects how a personal key becomes an account's preferred key.
	/// </summary>
	internal enum PersonalKeyAction { Generate, Import, Select }

	/// <summary>
	/// Confirms the account identity and, when needed, obtains a passphrase for one key operation.
	/// </summary>
	internal partial class PersonalKeyWindow : Window
	{
		readonly OpenPgpKeyStore store;
		readonly PersonalKeyAction action;
		readonly byte[]? secretKey;
		bool busy;

		/// <summary>
		/// Initializes an account-specific generation, import or selection operation.
		/// </summary>
		/// <param name="store">Profile key store.</param>
		/// <param name="accounts">Saved accounts from this profile.</param>
		/// <param name="action">Operation the user requested.</param>
		/// <param name="importPath">File name to display for an import.</param>
		/// <param name="secretKey">Key file contents borrowed until the modal dialog closes; the caller clears them.</param>
		/// <param name="fingerprint">Fingerprint to use when selecting a stored key.</param>
		internal PersonalKeyWindow (OpenPgpKeyStore store, IReadOnlyList<MailAccount> accounts, PersonalKeyAction action,
			string? importPath, byte[]? secretKey, string? fingerprint)
		{
			InitializeComponent ();
			this.store = store;
			this.action = action;
			this.secretKey = secretKey;
			Fingerprint = fingerprint;
			Title = action switch {
				PersonalKeyAction.Generate => "New personal key",
				PersonalKeyAction.Import => "Import secret key",
				_ => "Use personal key for account"
			};
			Explanation.Text = action switch {
				PersonalKeyAction.Generate => "Generate a signing key and an encryption subkey for this account. Use a strong passphrase you can recover; DoodleMail does not save it.",
				PersonalKeyAction.Import => $"Restore {Path.GetFileName (importPath)} using its existing passphrase. Choose the account whose mailbox appears on the key.",
				_ => $"Set this personal key as the account's preferred key:\n{fingerprint}"
			};
			Apply.Content = action switch { PersonalKeyAction.Generate => "_Generate", PersonalKeyAction.Import => "_Import", _ => "_Use key" };
			Generation.Visibility = Confirmation.Visibility = action == PersonalKeyAction.Generate ? Visibility.Visible : Visibility.Collapsed;
			Passphrases.Visibility = action == PersonalKeyAction.Select ? Visibility.Collapsed : Visibility.Visible;
			Accounts.ItemsSource = accounts;
			Accounts.SelectedIndex = 0;
			Closed += (_, _) => { Passphrase.Clear (); Confirm.Clear (); };
		}

		/// <summary>
		/// Gets the preferred fingerprint after successful confirmation.
		/// </summary>
		/// <value>The full primary fingerprint, or null before a new key is saved.</value>
		internal string? Fingerprint { get; private set; }

		void OnAccountChanged (object sender, SelectionChangedEventArgs e)
		{
			if (Accounts.SelectedItem is not MailAccount account)
				return;

			Mailbox.Text = account.EmailAddress ?? account.Login;
			SenderName.Text = account.DisplayName;

			try {
				var current = store.GetPreferredFingerprint (account.Id);

				CurrentKey.Text = current == null ? "No preferred key for this account." : $"Current preferred key: {current}. Changing it keeps the old key.";
				Apply.IsEnabled = true;
				Feedback.Text = "";
			} catch (Exception ex) when (OpenPgpKeysWindow.IsKeyError (ex)) {
				Feedback.Text = "Cannot read the account's preference: " + ex.Message;
				Apply.IsEnabled = false;
			}
		}

		static char[] ReadPassphrase (PasswordReveal box)
		{
			using var value = box.SecurePassword;
			var chars = new char[value.Length];
			var pointer = Marshal.SecureStringToGlobalAllocUnicode (value);

			try {
				Marshal.Copy (pointer, chars, 0, chars.Length);
				return chars;
			} finally {
				Marshal.ZeroFreeGlobalAllocUnicode (pointer);
			}
		}

		async void OnApply (object sender, RoutedEventArgs e)
		{
			if (busy || Accounts.SelectedItem is not MailAccount account)
				return;

			var address = Mailbox.Text.Trim ();
			var name = SenderName.Text.Trim ();
			var passphrase = ReadPassphrase (Passphrase);

			try {
				if (action != PersonalKeyAction.Select && passphrase.Length == 0) {
					Feedback.Text = "Enter the key's passphrase.";
					return;
				}

				if (action == PersonalKeyAction.Generate) {
					var confirmation = ReadPassphrase (Confirm);

					try {
						if (passphrase.All (char.IsWhiteSpace) || !passphrase.AsSpan ().SequenceEqual (confirmation)) {
							Feedback.Text = "Enter the same nonblank passphrase in both fields.";
							return;
						}
					} finally {
						Array.Clear (confirmation);
					}
				}

				busy = true;
				IsEnabled = false;

				if (action == PersonalKeyAction.Generate) {
					DateTime? expires = Lifetime.SelectedIndex == 3 ? null : DateTime.UtcNow.AddYears (Lifetime.SelectedIndex + 1);

					Feedback.Text = "Generating your personal key...";
					Fingerprint = await Task.Run (() => store.GeneratePersonalKey (account.Id, name, address, passphrase, expires, OpenPgpKeysWindow.ProtectSecret));
				} else if (action == PersonalKeyAction.Import) {
					Feedback.Text = "Checking the key and passphrase...";
					Fingerprint = await Task.Run (() => store.ImportPersonalKey (account.Id, address, secretKey!, passphrase, OpenPgpKeysWindow.ProtectSecret));
				} else {
					store.SetPreferredFingerprint (account.Id, address, Fingerprint!);
				}

				busy = false;
				DialogResult = true;
			} catch (Exception ex) when (OpenPgpKeysWindow.IsKeyError (ex)) {
				Feedback.Text = ex.Message;
			} finally {
				Array.Clear (passphrase);
				busy = false;
				IsEnabled = true;
			}
		}

		/// <summary>
		/// Prevents dismissal while a key operation is being committed.
		/// </summary>
		/// <param name="e">Closing event whose cancellation keeps the operation visible.</param>
		protected override void OnClosing (CancelEventArgs e)
		{
			base.OnClosing (e);

			if (busy)
				e.Cancel = true;
		}
	}
}
