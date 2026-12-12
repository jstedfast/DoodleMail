// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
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
		internal string[] SelectedAddresses => Addresses.Children.OfType<CheckBox> ().Where (box => box.IsChecked == true)
			.Select (box => (string) box.Content!).ToArray ();

		void OnCancel (object? sender, RoutedEventArgs e) => Close (false);

		void OnPublish (object? sender, RoutedEventArgs e) => Close (true);
	}
}
