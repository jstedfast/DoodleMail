// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using MimeKit;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Reviews the exact public certificate and optional email verification requests before publication.
	/// </summary>
	/// <remarks>
	/// A <see langword="true"/> result authorizes the caller to upload the public certificate.
	/// Leaving an address unchecked skips its verification request, not its inclusion in the certificate.
	/// </remarks>
	internal partial class PublishKeyWindow : Window
	{
		/// <summary>
		/// Shows the public identities without contacting the directory or opting any address into verification.
		/// </summary>
		/// <remarks>
		/// All user IDs are displayed, but only distinct, parseable mailbox addresses receive checkboxes.
		/// </remarks>
		/// <param name="primary">The primary public key supplying the fingerprint and user IDs for review.</param>
		internal PublishKeyWindow (PgpPublicKey primary)
		{
			InitializeComponent ();
			Opened += (_, _) => Cancel.Focus ();

			var ids = primary.GetUserIds ().ToArray ();
			var addresses = new HashSet<string> (StringComparer.Ordinal);

			Fingerprint.Text = Convert.ToHexString (primary.GetFingerprint ());
			Identities.ItemsSource = ids;

			foreach (var id in ids) {
				if (MailboxAddress.TryParse (id, out var mailbox) && addresses.Add (mailbox.Address))
					Addresses.Children.Add (new CheckBox { Content = mailbox.Address });
			}
		}

		/// <summary>
		/// Gets only the mailboxes explicitly checked by the user.
		/// </summary>
		/// <value>A snapshot of addresses chosen for verification, empty if none were selected.</value>
		internal string[] SelectedAddresses => Addresses.Children.OfType<CheckBox> ().Where (box => box.IsChecked == true)
			.Select (box => (string) box.Content!).ToArray ();

		void OnCancel (object? sender, RoutedEventArgs e) => Close (false);

		void OnPublish (object? sender, RoutedEventArgs e) => Close (true);
	}
}
