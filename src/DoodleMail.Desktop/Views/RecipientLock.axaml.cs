// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays key availability, message-wide OpenPGP encryption and local fingerprint verification separately.
	/// </summary>
	internal partial class RecipientLock : UserControl
	{
		/// <summary>
		/// Creates the initially hidden recipient indicator.
		/// </summary>
		public RecipientLock ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Shows a usable key's lock and verification badge, or a warning for an explicitly distrusted key.
		/// </summary>
		internal void SetState (bool available, bool encrypted, bool verified, bool distrusted)
		{
			IsVisible = available || distrusted;
			Distrusted.IsVisible = distrusted;
			Available.IsVisible = available && !encrypted;
			Encrypted.IsVisible = available && encrypted;
			Verified.IsVisible = verified;
		}
	}
}
