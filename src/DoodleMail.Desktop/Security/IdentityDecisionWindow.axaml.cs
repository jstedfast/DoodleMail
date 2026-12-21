// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Requests explicit confirmation before changing a local mailbox and fingerprint decision.
	/// </summary>
	/// <remarks>
	/// The caller should persist the proposed decision only if the dialog returns <see langword="true"/>.
	/// It applies to the displayed mailbox, not every identity on the key.
	/// </remarks>
	internal partial class IdentityDecisionWindow : Window
	{
		/// <summary>
		/// Displays the full identity binding and the proposed action without changing the key store.
		/// </summary>
		/// <remarks>
		/// Cancel receives initial focus so that opening the prompt does not select the proposed action.
		/// </remarks>
		/// <param name="identity">The mailbox and full primary fingerprint to review.</param>
		/// <param name="decision">Whether to verify, distrust or clear the local decision for this pair.</param>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="decision"/> is not a supported verification state.
		/// </exception>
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
