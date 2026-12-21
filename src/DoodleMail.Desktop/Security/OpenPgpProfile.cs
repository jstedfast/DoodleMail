// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Provides shared desktop protection and error handling for profile OpenPGP keys.
	/// </summary>
	/// <remarks>
	/// The desktop protection layer uses entropy specific to OpenPGP secret keys. It supplements the
	/// key's passphrase and must be removed before producing a portable, passphrase-protected backup.
	/// </remarks>
	internal static class OpenPgpProfile
	{
		static readonly byte[] ProtectionDomain = "DoodleMail.OpenPGP.Secret.v1"u8.ToArray ();

		/// <summary>
		/// Identifies storage, key format and credential protection failures suitable for user feedback.
		/// </summary>
		/// <param name="ex">The exception caught during a key operation.</param>
		/// <returns><see langword="true"/> for a recognized key management failure; <see langword="false"/> for cancellation or other errors.</returns>
		internal static bool IsKeyError (Exception ex)
		{
			return ex is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException or PgpException
				or ArgumentException or NotSupportedException or FormatException or CryptographicException or KeyNotFoundException or InvalidOperationException;
		}

		/// <summary>
		/// Wraps an already passphrase-encrypted keyring for database storage under the current desktop user.
		/// </summary>
		/// <param name="encrypted">The passphrase-protected secret key ring, owned by the caller.</param>
		/// <returns>A new array containing the desktop-protected key ring.</returns>
		/// <exception cref="CryptographicException">
		/// The desktop protection key is invalid or encryption fails.
		/// </exception>
		/// <exception cref="IOException">
		/// The fallback credential key file cannot be read or created.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the fallback credential key file or its directory is denied.
		/// </exception>
		internal static byte[] ProtectSecret (byte[] encrypted)
		{
			return CredentialProtection.Protect (encrypted, ProtectionDomain);
		}

		/// <summary>
		/// Removes the desktop protection without unlocking the OpenPGP private key.
		/// </summary>
		/// <param name="wrapped">The protected bytes saved by <see cref="ProtectSecret"/>.</param>
		/// <returns>The passphrase-protected key ring in a new array that the caller should clear after use.</returns>
		/// <exception cref="CryptographicException">
		/// The stored value is damaged, unsupported or cannot be decrypted by the current desktop user.
		/// </exception>
		/// <exception cref="IOException">
		/// The fallback credential key file cannot be read or created.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the fallback credential key file or its directory is denied.
		/// </exception>
		internal static byte[] UnprotectSecret (byte[] wrapped)
		{
			return CredentialProtection.Unprotect (wrapped, ProtectionDomain);
		}
	}
}
