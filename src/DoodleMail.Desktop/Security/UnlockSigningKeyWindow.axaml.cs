// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Prompts for the selected personal key's passphrase for one signing or decryption operation.
	/// </summary>
	/// <remarks>
	/// Confirmation returns a nonempty character array without checking the passphrase. The caller
	/// must clear the array after use. Dismissing the prompt returns no passphrase.
	/// </remarks>
	internal partial class UnlockSigningKeyWindow : Window
	{
		/// <summary>
		/// Creates the unlock prompt with a masked passphrase field.
		/// </summary>
		/// <remarks>
		/// The field receives focus when the window opens and is cleared when it closes.
		/// </remarks>
		public UnlockSigningKeyWindow ()
		{
			InitializeComponent ();
			Opened += (_, _) => Passphrase.Focus ();
			Closed += (_, _) => Passphrase.Clear ();
		}

		/// <summary>
		/// Identifies the mailbox and personal key the user is about to unlock.
		/// </summary>
		/// <remarks>
		/// The prompt distinguishes opening an encrypted message from signing outgoing mail.
		/// Neither operation runs inside the dialog.
		/// </remarks>
		/// <param name="mailbox">The receiving or sending address associated with the key.</param>
		/// <param name="fingerprint">The full primary key fingerprint shown for confirmation.</param>
		/// <param name="decrypt"><see langword="true"/> to request decryption; <see langword="false"/> to request signing.</param>
		internal UnlockSigningKeyWindow (string mailbox, string fingerprint, bool decrypt = false) : this ()
		{
			if (decrypt) {
				Title = "Unlock OpenPGP message";
				Confirm.Content = "_Unlock";
				Identity.Text = $"Open this message with the personal key for {mailbox}:\n{fingerprint}";
			} else {
				Identity.Text = $"Sign this message as {mailbox} with key:\n{fingerprint}";
			}
		}

		void OnSign (object? sender, RoutedEventArgs e)
		{
			if (Passphrase.Password.Length != 0)
				Close (Passphrase.Password.ToCharArray ());
		}

		void OnCancel (object? sender, RoutedEventArgs e) => Close ();
	}
}
