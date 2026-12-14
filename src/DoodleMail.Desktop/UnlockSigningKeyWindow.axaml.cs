// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Prompts for the selected personal key's passphrase for one submission, without storing it.
	/// </summary>
	internal partial class UnlockSigningKeyWindow : Window
	{
		/// <summary>
		/// Creates the unlock prompt with a masked passphrase field.
		/// </summary>
		public UnlockSigningKeyWindow ()
		{
			InitializeComponent ();
			Opened += (_, _) => Passphrase.Focus ();
			Closed += (_, _) => Passphrase.Clear ();
		}

		/// <summary>
		/// Identifies the sender and full primary fingerprint the user is about to unlock.
		/// </summary>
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
