// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Requests explicit confirmation before changing a local mailbox and fingerprint decision.
	/// </summary>
	internal partial class IdentityDecisionWindow : Window
	{
		/// <summary>
		/// Displays the full identity binding and the proposed action without changing the key store.
		/// </summary>
		internal IdentityDecisionWindow (OpenPgpIdentity identity, KeyVerification decision)
		{
			InitializeComponent ();

			(Title, Explanation.Text, Confirm.Content) = decision switch {
				KeyVerification.Verified => ("Verify identity", "Verify only if you have independently confirmed this full fingerprint for this mailbox.", "_Verify identity"),
				KeyVerification.Distrusted => ("Distrust identity", "Mark this fingerprint as distrusted for this mailbox?", "_Distrust identity"),
				KeyVerification.Unverified => ("Clear decision", "Remove your local verification decision for this mailbox and fingerprint?", "C_lear decision"),
				_ => throw new ArgumentOutOfRangeException (nameof (decision))
			};
			Mailbox.Text = identity.Mailbox;
			Fingerprint.Text = identity.Fingerprint;
			Opened += (_, _) => Cancel.Focus ();
		}

		void OnCancel (object? sender, RoutedEventArgs e) => Close (false);

		void OnConfirm (object? sender, RoutedEventArgs e) => Close (true);
	}
}
