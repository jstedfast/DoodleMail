// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Provides shared desktop protection and error handling for profile OpenPGP keys.
	/// </summary>
	internal static class OpenPgpProfile
	{
		static readonly byte[] ProtectionDomain = "DoodleMail.OpenPGP.Secret.v1"u8.ToArray ();

		/// <summary>
		/// Identifies storage, key format and credential protection failures suitable for user feedback.
		/// </summary>
		internal static bool IsKeyError (Exception ex)
		{
			return ex is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException or PgpException
				or ArgumentException or NotSupportedException or FormatException or CryptographicException or KeyNotFoundException or InvalidOperationException;
		}

		/// <summary>
		/// Wraps an already passphrase-encrypted keyring for database storage under the current desktop user.
		/// </summary>
		internal static byte[] ProtectSecret (byte[] encrypted)
		{
			return CredentialProtection.Protect (encrypted, ProtectionDomain);
		}

		/// <summary>
		/// Removes the desktop protection without unlocking the OpenPGP private key.
		/// </summary>
		internal static byte[] UnprotectSecret (byte[] wrapped)
		{
			return CredentialProtection.Unprotect (wrapped, ProtectionDomain);
		}
	}
}
