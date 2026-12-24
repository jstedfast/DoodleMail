// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Encrypts saved passwords and OAuth refresh tokens so that only the signed-in desktop user can read them.
	/// </summary>
	/// <remarks>
	/// <para>
	/// On Windows the bytes are protected with DPAPI for the current user, exactly as earlier releases stored them, so
	/// existing account books keep working.
	/// </para>
	/// <para>
	/// Elsewhere each value is sealed with AES-256-GCM under a random master key. The master key lives in the desktop's
	/// Secret Service keyring (GNOME Keyring, KWallet) through libsecret. When no keyring is reachable the key is kept in
	/// a file readable only by the user, and a warning is traced: that protects against other users but not against
	/// anyone who can read the user's files.
	/// </para>
	/// <para>
	/// The optional entropy is bound to the ciphertext (DPAPI entropy, or GCM associated data), so a value copied to a
	/// different account record will not decrypt.
	/// </para>
	/// </remarks>
	internal static class CredentialProtection
	{
		const byte FormatVersion = 1;
		const int NonceSize = 12, TagSize = 16, KeySize = 32;

		static readonly Lazy<byte[]> masterKey = new Lazy<byte[]> (() => OperatingSystem.IsWindows () ? throw new PlatformNotSupportedException () : LoadMasterKey (), LazyThreadSafetyMode.ExecutionAndPublication);

		/// <summary>
		/// Encrypts data for the current user.
		/// </summary>
		/// <param name="data">The secret to protect.</param>
		/// <param name="entropy">Extra bytes that must be supplied again to decrypt, or <see langword="null"/>.</param>
		/// <returns>A new array containing the protected value to persist in the account book.</returns>
		/// <exception cref="CryptographicException">
		/// The current user's protection key is invalid or encryption fails.
		/// </exception>
		/// <exception cref="IOException">
		/// The fallback key file cannot be read or created.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the fallback key file or its directory is denied.
		/// </exception>
		internal static byte[] Protect (byte[] data, byte[]? entropy)
		{
			if (OperatingSystem.IsWindows ())
				return ProtectedData.Protect (data, entropy, DataProtectionScope.CurrentUser);

			var sealedData = new byte[1 + NonceSize + TagSize + data.Length];
			var nonce = sealedData.AsSpan (1, NonceSize);
			var tag = sealedData.AsSpan (1 + NonceSize, TagSize);
			var cipher = sealedData.AsSpan (1 + NonceSize + TagSize);

			sealedData[0] = FormatVersion;
			RandomNumberGenerator.Fill (nonce);
			using (var aes = new AesGcm (masterKey.Value, TagSize))
				aes.Encrypt (nonce, data, cipher, tag, entropy);

			return sealedData;
		}

		/// <summary>
		/// Decrypts data produced by <see cref="Protect"/> for the current user.
		/// </summary>
		/// <param name="data">The protected bytes.</param>
		/// <param name="entropy">The entropy passed to <see cref="Protect"/>.</param>
		/// <returns>A new array containing the original secret. The caller should clear it after use.</returns>
		/// <exception cref="CryptographicException">
		/// The format is unsupported, the data is damaged, the entropy differs, or the current key cannot decrypt the value.
		/// </exception>
		/// <exception cref="IOException">
		/// The fallback key file cannot be read or created.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the fallback key file or its directory is denied.
		/// </exception>
		internal static byte[] Unprotect (byte[] data, byte[]? entropy)
		{
			if (OperatingSystem.IsWindows ())
				return ProtectedData.Unprotect (data, entropy, DataProtectionScope.CurrentUser);

			if (data.Length < 1 + NonceSize + TagSize || data[0] != FormatVersion)
				throw new CryptographicException ("The saved credential is not in a format this version can read.");

			var plain = new byte[data.Length - 1 - NonceSize - TagSize];

			using (var aes = new AesGcm (masterKey.Value, TagSize))
				aes.Decrypt (data.AsSpan (1, NonceSize), data.AsSpan (1 + NonceSize + TagSize), data.AsSpan (1 + NonceSize, TagSize), plain, entropy);

			return plain;
		}

		[System.Runtime.Versioning.UnsupportedOSPlatform ("windows")]
		static byte[] LoadMasterKey ()
		{
			try {
				if (SecretService.Lookup () is { } stored)
					return Convert.FromBase64String (stored);

				var key = RandomNumberGenerator.GetBytes (KeySize);

				if (SecretService.Store (Convert.ToBase64String (key)))
					return key;
			} catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or FormatException) {
				Trace.TraceWarning ("Secret Service is unavailable ({0}); using a private key file.", ex.GetType ().Name);
			}

			return LoadKeyFile ();
		}

		[System.Runtime.Versioning.UnsupportedOSPlatform ("windows")]
		static byte[] LoadKeyFile ()
		{
			var folder = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail");
			var path = Path.Combine (folder, "credential.key");

			Directory.CreateDirectory (folder);
			if (File.Exists (path))
				return File.ReadAllBytes (path);

			Trace.TraceWarning ("No desktop keyring; saved credentials are protected only by file permissions.");

			var key = RandomNumberGenerator.GetBytes (KeySize);
			var options = new FileStreamOptions {
				Mode = FileMode.CreateNew,
				Access = FileAccess.Write,
				UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
			};

			using (var file = new FileStream (path, options))
				file.Write (key);

			return key;
		}

		/// <summary>
		/// Stores and retrieves Doodle Mail's master key through libsecret's non-variadic API.
		/// </summary>
		/// <remarks>
		/// Only a successful lookup with no matching entry permits creating a new key in the keyring.
		/// A failed lookup instead lets the caller fall back to the private key file.
		/// </remarks>
		static class SecretService
		{
			const string Library = "libsecret-1.so.0", GLib = "libglib-2.0.so.0";
			const string SchemaName = "org.doodlemail.CredentialKey", Attribute = "purpose", AttributeValue = "credential-master-key";

			/// <summary>
			/// Describes a native error returned by GLib.
			/// </summary>
			/// <remarks>
			/// The marshalled copy borrows the message until the native error is freed.
			/// </remarks>
			[StructLayout (LayoutKind.Sequential)]
			struct GError
			{
				/// <summary>
				/// Identifies the GLib error domain that defines the error codes.
				/// </summary>
				public uint Domain;
				/// <summary>
				/// Identifies the failure within <see cref="Domain"/>.
				/// </summary>
				public int Code;
				/// <summary>
				/// Points to the error's NUL-terminated UTF-8 diagnostic.
				/// </summary>
				public IntPtr Message;
			}

			[DllImport (Library)]
			static extern IntPtr secret_password_lookupv_sync (IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

			[DllImport (Library)]
			static extern bool secret_password_storev_sync (IntPtr schema, IntPtr attributes, IntPtr collection, IntPtr label, IntPtr password, IntPtr cancellable, out IntPtr error);

			[DllImport (Library)]
			static extern void secret_password_free (IntPtr password);

			[DllImport (GLib)]
			static extern IntPtr g_hash_table_new (IntPtr hash, IntPtr equal);

			[DllImport (GLib)]
			static extern void g_hash_table_insert (IntPtr table, IntPtr key, IntPtr value);

			[DllImport (GLib)]
			static extern void g_hash_table_unref (IntPtr table);

			[DllImport (GLib)]
			static extern void g_error_free (IntPtr error);

			/// <summary>
			/// Looks up the credential master key in the desktop keyring.
			/// </summary>
			/// <returns>The stored Base64 text, or <see langword="null"/> if no matching entry exists.</returns>
			/// <exception cref="DllNotFoundException">
			/// A native library is unavailable or the Secret Service reports a lookup error.
			/// </exception>
			/// <exception cref="EntryPointNotFoundException">
			/// A required GLib or libsecret function is missing.
			/// </exception>
			internal static string? Lookup ()
			{
				using var call = new Call ();

				var found = secret_password_lookupv_sync (call.Schema, call.Attributes, IntPtr.Zero, out var error);

				if (Failed (error, "read"))
					throw new DllNotFoundException ("Secret Service lookup failed.");
				if (found == IntPtr.Zero)
					return null;

				try {
					return Marshal.PtrToStringUTF8 (found);
				} finally {
					secret_password_free (found);
				}
			}

			/// <summary>
			/// Saves the credential master key in the default Secret Service collection.
			/// </summary>
			/// <param name="secret">The Base64-encoded master key.</param>
			/// <returns><see langword="true"/> if the service confirms the save; <see langword="false"/> if it fails.</returns>
			/// <exception cref="DllNotFoundException">
			/// GLib or libsecret cannot be loaded.
			/// </exception>
			/// <exception cref="EntryPointNotFoundException">
			/// A required GLib or libsecret function is missing.
			/// </exception>
			internal static bool Store (string secret)
			{
				using var call = new Call ();
				using var label = new Utf8 ("Doodle Mail credential key");
				using var password = new Utf8 (secret);

				bool stored = secret_password_storev_sync (call.Schema, call.Attributes, IntPtr.Zero, label.Pointer, password.Pointer, IntPtr.Zero, out var error);

				return !Failed (error, "save") && stored;
			}

			static bool Failed (IntPtr error, string verb)
			{
				if (error == IntPtr.Zero)
					return false;

				var details = Marshal.PtrToStructure<GError> (error);

				Trace.TraceWarning ("Cannot {0} the credential key in the Secret Service: {1}", verb, Marshal.PtrToStringUTF8 (details.Message));
				g_error_free (error);
				return true;
			}

			/// <summary>
			/// Owns the unmanaged schema and attribute table for one libsecret call.
			/// </summary>
			/// <remarks>
			/// Both structures refer to the same attribute name. Keep them and their backing strings alive
			/// until the synchronous lookup or save completes.
			/// </remarks>
			sealed class Call : IDisposable
			{
				// SecretSchema: name, flags, 32 × {name, type}, reserved int, 7 reserved pointers. Over-allocate and zero.
				const int SchemaSize = 1024;

				readonly Utf8 name = new Utf8 (SchemaName), attribute = new Utf8 (Attribute), value = new Utf8 (AttributeValue);

				/// <summary>
				/// Allocates the credential key schema and populates its lookup attributes.
				/// </summary>
				/// <remarks>
				/// The purpose attribute identifies the same master key for every account in the desktop session.
				/// </remarks>
				/// <exception cref="DllNotFoundException">
				/// GLib cannot be loaded.
				/// </exception>
				/// <exception cref="EntryPointNotFoundException">
				/// GLib lacks a required string or hash table function.
				/// </exception>
				internal Call ()
				{
					var glib = NativeLibrary.Load (GLib);

					Schema = Marshal.AllocHGlobal (SchemaSize);
					Marshal.Copy (new byte[SchemaSize], 0, Schema, SchemaSize);
					Marshal.WriteIntPtr (Schema, 0, name.Pointer);
					Marshal.WriteInt32 (Schema, IntPtr.Size, 0); // SECRET_SCHEMA_NONE
					Marshal.WriteIntPtr (Schema, 2 * IntPtr.Size, attribute.Pointer);
					Marshal.WriteInt32 (Schema, 3 * IntPtr.Size, 0); // SECRET_SCHEMA_ATTRIBUTE_STRING

					Attributes = g_hash_table_new (NativeLibrary.GetExport (glib, "g_str_hash"), NativeLibrary.GetExport (glib, "g_str_equal"));
					g_hash_table_insert (Attributes, attribute.Pointer, value.Pointer);
				}

				/// <summary>
				/// Gets the schema describing Doodle Mail's keyring entry.
				/// </summary>
				/// <value>A borrowed pointer to the native <c>SecretSchema</c>, valid until disposal.</value>
				internal IntPtr Schema { get; }

				/// <summary>
				/// Gets the attributes used to locate or store the master key.
				/// </summary>
				/// <value>A borrowed pointer to the GLib hash table, valid until disposal.</value>
				internal IntPtr Attributes { get; }

				/// <summary>
				/// Releases the attribute table and schema before clearing and freeing their backing strings.
				/// </summary>
				/// <remarks>
				/// Dispose exactly once after the native call returns.
				/// </remarks>
				public void Dispose ()
				{
					g_hash_table_unref (Attributes);
					Marshal.FreeHGlobal (Schema);
					name.Dispose ();
					attribute.Dispose ();
					value.Dispose ();
				}
			}

			/// <summary>
			/// A NUL-terminated UTF-8 copy of a string in unmanaged memory.
			/// </summary>
			/// <remarks>
			/// Disposing the copy clears its native bytes but does not erase the original managed string.
			/// </remarks>
			sealed class Utf8 : IDisposable
			{
				/// <summary>
				/// Encodes a managed string for use by GLib or libsecret.
				/// </summary>
				/// <remarks>
				/// The caller must keep this instance alive until native code has finished reading the copy.
				/// </remarks>
				/// <param name="text">The text to copy, without embedded NUL characters.</param>
				internal Utf8 (string text)
				{
					Pointer = Marshal.StringToCoTaskMemUTF8 (text);
				}

				/// <summary>
				/// Gets the address of the encoded string.
				/// </summary>
				/// <value>A borrowed pointer to the first UTF-8 byte, valid until disposal.</value>
				internal IntPtr Pointer { get; }

				/// <summary>
				/// Clears and frees the unmanaged string.
				/// </summary>
				/// <remarks>
				/// Dispose exactly once, after the last use of <see cref="Pointer"/>.
				/// </remarks>
				public void Dispose ()
				{
					Marshal.ZeroFreeCoTaskMemUTF8 (Pointer);
				}
			}
		}
	}
}
