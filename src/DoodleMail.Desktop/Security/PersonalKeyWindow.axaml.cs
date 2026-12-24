// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Selects how a personal key becomes an account's preferred key.
	/// </summary>
	/// <remarks>
	/// Generation and import require a passphrase. Choosing a stored key changes only the account preference.
	/// </remarks>
	internal enum PersonalKeyAction
	{
		/// <summary>
		/// Create a signing key and encryption subkey for the account.
		/// </summary>
		Generate,

		/// <summary>
		/// Restore a secret key from a backup using its existing passphrase.
		/// </summary>
		Import,

		/// <summary>
		/// Prefer an existing personal key identified by its primary fingerprint.
		/// </summary>
		Select
	}

	/// <summary>
	/// Confirms the account identity and, when needed, obtains a passphrase for one key operation.
	/// </summary>
	/// <remarks>
	/// The window prevents dismissal while committing the change and returns <see langword="true"/>
	/// only after the preference is saved. Changing the preference retains the previous key.
	/// </remarks>
	internal partial class PersonalKeyWindow : Window
	{
		readonly OpenPgpKeyStore store;
		readonly PersonalKeyAction action;
		readonly byte[]? secretKey;
		bool busy;

		/// <summary>
		/// Initializes an account-specific generation, import or selection operation.
		/// </summary>
		/// <remarks>
		/// The first account is selected initially. Only generation prompts for confirmation of a new
		/// passphrase; both password fields are cleared when the window closes.
		/// </remarks>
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
				PersonalKeyAction.Generate => "Generate a signing key and an encryption subkey for this account. Use a strong passphrase you can recover; Doodle Mail does not save it.",
				PersonalKeyAction.Import => $"Restore {Path.GetFileName (importPath)} using its existing passphrase. Choose the account whose mailbox appears on the key.",
				_ => $"Set this personal key as the account's preferred key:\n{fingerprint}"
			};
			Apply.Content = action switch { PersonalKeyAction.Generate => "_Generate", PersonalKeyAction.Import => "_Import", _ => "_Use key" };
			if (action == PersonalKeyAction.Import)
				Apply.ContentTemplate = (IDataTemplate) App.Current.Resources["ImportButtonContent"]!;

			Generation.IsVisible = Confirmation.IsVisible = action == PersonalKeyAction.Generate;
			Passphrases.IsVisible = action != PersonalKeyAction.Select;
			Accounts.ItemsSource = accounts;
			Accounts.SelectedIndex = 0;
			Closed += (_, _) => { Passphrase.Clear (); Confirm.Clear (); };
		}

		/// <summary>
		/// Gets the preferred fingerprint after successful confirmation.
		/// </summary>
		/// <value>The initial selection, possibly <see langword="null"/>, replaced by the new full primary
		/// fingerprint after generation or import succeeds.</value>
		internal string? Fingerprint { get; private set; }

		void OnAccountChanged (object? sender, SelectionChangedEventArgs e)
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
			} catch (Exception ex) when (OpenPgpProfile.IsKeyError (ex)) {
				Feedback.Text = "Cannot read the account's preference: " + ex.Message;
				Apply.IsEnabled = false;
			}
		}

		void OnCancel (object? sender, RoutedEventArgs e) => Close (false);

		async void OnApply (object? sender, RoutedEventArgs e)
		{
			if (busy || Accounts.SelectedItem is not MailAccount account)
				return;

			var address = (Mailbox.Text ?? "").Trim ();
			var name = (SenderName.Text ?? "").Trim ();
			var passphrase = Passphrase.Password.ToCharArray ();

			try {
				if (action != PersonalKeyAction.Select && passphrase.Length == 0) {
					Feedback.Text = "Enter the key's passphrase.";
					return;
				}

				if (action == PersonalKeyAction.Generate) {
					var confirmation = Confirm.Password.ToCharArray ();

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
					Fingerprint = await Task.Run (() => store.GeneratePersonalKey (account.Id, name, address, passphrase, expires, OpenPgpProfile.ProtectSecret));
				} else if (action == PersonalKeyAction.Import) {
					Feedback.Text = "Checking the key and passphrase...";
					Fingerprint = await Task.Run (() => store.ImportPersonalKey (account.Id, address, secretKey!, passphrase, OpenPgpProfile.ProtectSecret));
				} else {
					store.SetPreferredFingerprint (account.Id, address, Fingerprint!);
				}

				busy = false;
				Close (true);
			} catch (Exception ex) when (OpenPgpProfile.IsKeyError (ex)) {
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
		protected override void OnClosing (WindowClosingEventArgs e)
		{
			base.OnClosing (e);

			if (busy)
				e.Cancel = true;
		}
	}
}
