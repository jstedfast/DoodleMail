// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays encryption availability, the message's encryption decision and local OpenPGP verification separately.
	/// </summary>
	/// <remarks>
	/// A recipient can have a usable key even if another recipient prevents encryption of the message.
	/// The verification badge describes the individual key, not the delivery mode.
	/// </remarks>
	internal partial class RecipientLock : UserControl
	{
		/// <summary>
		/// Creates the initially hidden recipient indicator.
		/// </summary>
		/// <remarks>
		/// Call <see cref="SetState"/> after resolving the recipient's key and the message's encryption policy.
		/// </remarks>
		public RecipientLock ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Shows the recipient's lock and verification badge or a warning about missing or distrusted credentials.
		/// </summary>
		/// <param name="available">Whether the recipient has a usable OpenPGP key or S/MIME certificate.</param>
		/// <param name="encrypted">Whether the composer plans to encrypt the entire message.</param>
		/// <param name="verified">Whether the user has verified the OpenPGP fingerprint locally.</param>
		/// <param name="distrusted">Whether to warn about distrust or a missing required key or certificate.</param>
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
