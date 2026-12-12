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
		/// <exception cref="CryptographicException">
		/// The data is damaged, belongs to another user or account, or the keyring's master key changed.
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
		/// Stores and retrieves DoodleMail's master key through libsecret's non-variadic API.
		/// </summary>
		static class SecretService
		{
			const string Library = "libsecret-1.so.0", GLib = "libglib-2.0.so.0";
			const string SchemaName = "org.doodlemail.CredentialKey", Attribute = "purpose", AttributeValue = "credential-master-key";

			[StructLayout (LayoutKind.Sequential)]
			struct GError
			{
				public uint Domain;
				public int Code;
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

			internal static bool Store (string secret)
			{
				using var call = new Call ();
				using var label = new Utf8 ("DoodleMail credential key");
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
			sealed class Call : IDisposable
			{
				// SecretSchema: name, flags, 32 × {name, type}, reserved int, 7 reserved pointers. Over-allocate and zero.
				const int SchemaSize = 1024;

				readonly Utf8 name = new Utf8 (SchemaName), attribute = new Utf8 (Attribute), value = new Utf8 (AttributeValue);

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

				internal IntPtr Schema { get; }

				internal IntPtr Attributes { get; }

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
			sealed class Utf8 : IDisposable
			{
				internal Utf8 (string text)
				{
					Pointer = Marshal.StringToCoTaskMemUTF8 (text);
				}

				internal IntPtr Pointer { get; }

				public void Dispose ()
				{
					Marshal.ZeroFreeCoTaskMemUTF8 (Pointer);
				}
			}
		}
	}
}
