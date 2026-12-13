// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Manages shared public and personal keys and local mailbox verification decisions without opening a mail connection.
	/// </summary>
	internal partial class OpenPgpKeysWindow : Window
	{
		static readonly byte[] ProtectionDomain = "DoodleMail.OpenPGP.Secret.v1"u8.ToArray ();
		readonly OpenPgpKeyStore store;
		readonly AccountBook book;

		/// <summary>
		/// Creates the key manager for the current DoodleMail profile.
		/// </summary>
		/// <param name="store">Store shared by the profile's accounts.</param>
		/// <param name="book">Saved accounts that can select a preferred personal key.</param>
		internal OpenPgpKeysWindow (OpenPgpKeyStore store, AccountBook book)
		{
			InitializeComponent ();
			this.store = store;
			this.book = book;
		}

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
		internal static byte[] ProtectSecret (byte[] encrypted) =>
			CredentialProtection.Protect (encrypted, ProtectionDomain);

		/// <summary>
		/// Removes the desktop protection without unlocking the OpenPGP private key.
		/// </summary>
		internal static byte[] UnprotectSecret (byte[] wrapped) =>
			CredentialProtection.Unprotect (wrapped, ProtectionDomain);

		void RefreshKeys (string? fingerprint = null, string? mailbox = null)
		{
			var rows = store.List ();

			Keys.ItemsSource = rows;
			Keys.SelectedItem = rows.FirstOrDefault (row => row.Fingerprint == fingerprint && (mailbox == null || row.Mailbox == mailbox));
		}

		void OnLoaded (object? sender, RoutedEventArgs e)
		{
			try {
				RefreshKeys ();
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot read public keys: " + ex.Message;
			}
		}

		void OnSelection (object? sender, SelectionChangedEventArgs e)
		{
			var row = Keys.SelectedItem as OpenPgpIdentity;

			Fingerprint.Text = row?.Fingerprint ?? "";
			SelectedKeyMenu.IsEnabled = Export.IsEnabled = row != null;
			KeyDetails.IsVisible = row != null;
			Backup.IsEnabled = Prefer.IsEnabled = Publish.IsEnabled = row?.HasSecretKey == true;
			Decisions.IsEnabled = row?.Mailbox != null;
		}

		void OnClose (object? sender, RoutedEventArgs e) => Close ();

		async void OnGenerate (object? sender, RoutedEventArgs e) => await PersonalKeyAsync (PersonalKeyAction.Generate);

		async void OnPrefer (object? sender, RoutedEventArgs e) => await PersonalKeyAsync (PersonalKeyAction.Select);

		async void OnPublish (object? sender, RoutedEventArgs e)
		{
			if (Keys.SelectedItem is not OpenPgpIdentity { HasSecretKey: true } row)
				return;

			try {
				var ring = new PgpPublicKeyRing (store.Export (row.Fingerprint, false));
				var dialog = new PublishKeyWindow (ring.GetPublicKey ());

				if (await dialog.ShowDialog<bool?> (this) != true)
					return;

				IsEnabled = false;
				Status.Text = "Uploading the public certificate to keys.openpgp.org...";
				Status.Text = await KeyserverLookup.PublishAsync (ring, dialog.SelectedAddresses);
			} catch (Exception ex) when (IsKeyError (ex) || ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException) {
				Status.Text = "Publication: " + ex.Message;
			} finally {
				IsEnabled = true;
			}
		}

		async void OnLookup (object? sender, RoutedEventArgs e)
		{
			var dialog = new KeyserverWindow ();

			if (await dialog.ShowDialog<bool?> (this) != true || dialog.Certificate is not byte[] certificate)
				return;

			IsEnabled = false;

			try {
				var fingerprints = await Task.Run (() => store.Import (certificate));

				RefreshKeys (fingerprints.Single ());
				Status.Text = "Imported the selected public key. Local verification decisions are unchanged.";
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot import the selected key: " + ex.Message;
			} finally {
				IsEnabled = true;
			}
		}

		static bool IsSecretKeyFile (byte[] data)
		{
			int start = 0;

			while (start < data.Length && data[start] is 9 or 10 or 13 or 32)
				start++;

			if (start == data.Length || (data[start] & 0x80) == 0)
				return data.AsSpan (start).StartsWith ("-----BEGIN PGP PRIVATE KEY BLOCK-----"u8);

			using var stream = new MemoryStream (data, start, data.Length - start, false);
			using var packets = new BcpgInputStream (stream);

			return packets.NextPacketTag () == PacketTag.SecretKey;
		}

		async Task PersonalKeyAsync (PersonalKeyAction action, string? file = null, byte[]? secretKey = null)
		{
			try {
				var accounts = book.List ();

				if (accounts.Count == 0) {
					Status.Text = "Add a mail account before selecting a personal key.";
					return;
				}

				var dialog = new PersonalKeyWindow (store, accounts, action, file, secretKey, (Keys.SelectedItem as OpenPgpIdentity)?.Fingerprint);

				if (await dialog.ShowDialog<bool?> (this) != true)
					return;

				RefreshKeys (dialog.Fingerprint);

				Status.Text = action == PersonalKeyAction.Generate ? "Personal key created and selected. Back up the secret key and keep its passphrase safe."
					: "Preferred personal key saved for the selected account.";
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot manage the personal key: " + ex.Message;
			}
		}

		static string LocalPath (IStorageFile file) => file.TryGetLocalPath () ??
			throw new IOException ("Choose a file on a local filesystem.");

		async void OnBackup (object? sender, RoutedEventArgs e)
		{
			if (Keys.SelectedItem is not OpenPgpIdentity { HasSecretKey: true } row)
				return;

			try {
				using var file = await StorageProvider.SaveFilePickerAsync (new FilePickerSaveOptions {
					Title = "Back up passphrase-protected secret key", SuggestedFileName = row.Fingerprint + "-secret.asc",
					DefaultExtension = "asc", ShowOverwritePrompt = true,
					FileTypeChoices = [new FilePickerFileType ("Armored secret key backup") { Patterns = ["*.asc"] }]
				});

				if (file == null)
					return;

				var path = LocalPath (file);
				var data = store.BackupPersonalKey (row.Fingerprint, UnprotectSecret);

				try {
					var temp = Path.Combine (Path.GetDirectoryName (path)!, Path.GetRandomFileName ());
					var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };

					if (!OperatingSystem.IsWindows ())
						options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

					using var output = new FileStream (temp, options);

					try {
						output.Write (data);
						output.Flush (flushToDisk: true);
						output.Close ();
						File.Move (temp, path, true);
					} catch {
						output.Close ();
						File.Delete (temp);
						throw;
					}
				} finally {
					CryptographicOperations.ZeroMemory (data);
				}

				Status.Text = "Secret-key backup saved. Store it safely; restoring it requires the key's passphrase.";
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot back up the secret key: " + ex.Message;
			}
		}

		async void OnImport (object? sender, RoutedEventArgs e)
		{
			byte[]? data = null;

			try {
				var files = await StorageProvider.OpenFilePickerAsync (new FilePickerOpenOptions {
					Title = "Import OpenPGP keys", AllowMultiple = false,
					FileTypeFilter = [new FilePickerFileType ("OpenPGP keys") { Patterns = ["*.asc", "*.pgp", "*.gpg"] }, FilePickerFileTypes.All]
				});
				using var source = files.FirstOrDefault ();

				if (source == null)
					return;

				IsEnabled = false;
				var path = LocalPath (source);

				using (var file = File.OpenRead (path)) {
					if (file.Length > 16 * 1024 * 1024)
						throw new InvalidDataException ("Select a key export no larger than 16 MiB.");

					data = new byte[(int) file.Length];

					await file.ReadExactlyAsync (data);
				}

				if (IsSecretKeyFile (data)) {
					IsEnabled = true;
					await PersonalKeyAsync (PersonalKeyAction.Import, path, data);
					return;
				}

				var fingerprints = await Task.Run (() => store.Import (data));

				RefreshKeys (fingerprints[0]);

				Status.Text = $"Imported or updated {fingerprints.Length} public certificate(s).";
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot import keys: " + ex.Message;
			} finally {
				if (data != null)
					CryptographicOperations.ZeroMemory (data);

				IsEnabled = true;
			}
		}

		async void OnExport (object? sender, RoutedEventArgs e)
		{
			if (Keys.SelectedItem is not OpenPgpIdentity row)
				return;

			try {
				var armor = new FilePickerFileType ("Armored public key") { Patterns = ["*.asc"] };
				var binary = new FilePickerFileType ("Binary public key") { Patterns = ["*.pgp"] };
				var result = await StorageProvider.SaveFilePickerWithResultAsync (new FilePickerSaveOptions {
					Title = "Export public certificate", SuggestedFileName = row.Fingerprint, DefaultExtension = "asc",
					FileTypeChoices = [armor, binary], ShowOverwritePrompt = true
				});
				using var file = result.File;

				if (file == null)
					return;

				var path = LocalPath (file);
				bool armored = result.SelectedFileType != null ? result.SelectedFileType.Name == armor.Name :
					!string.Equals (Path.GetExtension (path), ".pgp", StringComparison.OrdinalIgnoreCase);

				File.WriteAllBytes (path, store.Export (row.Fingerprint, armored));
				Status.Text = "Exported the public certificate without local verification decisions.";
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot export the public key: " + ex.Message;
			}
		}

		async void OnCopy (object? sender, RoutedEventArgs e)
		{
			try {
				var clipboard = Clipboard ?? throw new NotSupportedException ("The clipboard is unavailable.");

				await clipboard.SetTextAsync (Fingerprint.Text);
				Status.Text = "Copied the full primary fingerprint.";
			} catch (Exception ex) when (ex is ExternalException || IsKeyError (ex)) {
				Status.Text = "Cannot copy the fingerprint: " + ex.Message;
			}
		}

		async void OnVerify (object? sender, RoutedEventArgs e) => await DecideAsync (KeyVerification.Verified);

		async void OnDistrust (object? sender, RoutedEventArgs e) => await DecideAsync (KeyVerification.Distrusted);

		async void OnClear (object? sender, RoutedEventArgs e) => await DecideAsync (KeyVerification.Unverified);

		async Task DecideAsync (KeyVerification decision)
		{
			if (Keys.SelectedItem is not OpenPgpIdentity { Mailbox: not null } row)
				return;

			var dialog = new IdentityDecisionWindow (row, decision);

			if (await dialog.ShowDialog<bool?> (this) != true)
				return;

			try {
				store.SetVerification (row, decision);
				RefreshKeys (row.Fingerprint, row.Mailbox);
				Status.Text = "Updated the local verification decision.";
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot update the verification decision: " + ex.Message;
			}
		}
	}
}
