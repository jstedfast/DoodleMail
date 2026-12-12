// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using MimeKit;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Reviews the exact public certificate and optional email verification requests before publication.
	/// </summary>
	internal partial class PublishKeyWindow : Window
	{
		/// <summary>
		/// Shows the public identities without contacting the directory or opting any address into verification.
		/// </summary>
		internal PublishKeyWindow (PgpPublicKey primary)
		{
			InitializeComponent ();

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
		internal string[] SelectedAddresses => Addresses.Children.OfType<CheckBox> ().Where (box => box.IsChecked == true)
			.Select (box => (string) box.Content).ToArray ();

		void OnPublish (object sender, RoutedEventArgs e) => DialogResult = true;
	}
}
