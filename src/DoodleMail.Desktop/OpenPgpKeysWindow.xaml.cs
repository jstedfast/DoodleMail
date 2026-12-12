// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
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
		/// Identifies storage, key format and Windows protection failures suitable for user feedback.
		/// </summary>
		internal static bool IsKeyError (Exception ex)
		{
			return ex is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException or PgpException
				or ArgumentException or NotSupportedException or FormatException or CryptographicException or KeyNotFoundException or InvalidOperationException;
		}

		/// <summary>
		/// Wraps an already passphrase-encrypted keyring for database storage under this Windows user.
		/// </summary>
		internal static byte[] ProtectSecret (byte[] encrypted) =>
			ProtectedData.Protect (encrypted, ProtectionDomain, DataProtectionScope.CurrentUser);

		static byte[] UnprotectSecret (byte[] wrapped) =>
			ProtectedData.Unprotect (wrapped, ProtectionDomain, DataProtectionScope.CurrentUser);

		void RefreshKeys (string? fingerprint = null, string? mailbox = null)
		{
			var rows = store.List ();

			Keys.ItemsSource = rows;
			Keys.SelectedItem = rows.FirstOrDefault (row => row.Fingerprint == fingerprint && (mailbox == null || row.Mailbox == mailbox));
		}

		void OnLoaded (object sender, RoutedEventArgs e)
		{
			try {
				RefreshKeys ();
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot read public keys: " + ex.Message;
			}
		}

		void OnSelection (object sender, SelectionChangedEventArgs e)
		{
			var row = Keys.SelectedItem as OpenPgpIdentity;

			Fingerprint.Text = row?.Fingerprint ?? "";
			SelectedKeyMenu.IsEnabled = Export.IsEnabled = row != null;
			KeyDetails.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
			Backup.IsEnabled = Prefer.IsEnabled = Publish.IsEnabled = row?.HasSecretKey == true;
			Decisions.IsEnabled = row?.Mailbox != null;
		}

		void OnGenerate (object sender, RoutedEventArgs e) => PersonalKey (PersonalKeyAction.Generate);

		void OnPrefer (object sender, RoutedEventArgs e) => PersonalKey (PersonalKeyAction.Select);

		async void OnPublish (object sender, RoutedEventArgs e)
		{
			if (Keys.SelectedItem is not OpenPgpIdentity { HasSecretKey: true } row)
				return;

			try {
				var ring = new PgpPublicKeyRing (store.Export (row.Fingerprint, false));
				var dialog = new PublishKeyWindow (ring.GetPublicKey ()) { Owner = this };

				if (dialog.ShowDialog () != true)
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

		async void OnLookup (object sender, RoutedEventArgs e)
		{
			var dialog = new KeyserverWindow { Owner = this };

			if (dialog.ShowDialog () != true || dialog.Certificate is not byte[] certificate)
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

		void PersonalKey (PersonalKeyAction action, string? file = null, byte[]? secretKey = null)
		{
			try {
				var accounts = book.List ();

				if (accounts.Count == 0) {
					Status.Text = "Add a mail account before selecting a personal key.";
					return;
				}

				var dialog = new PersonalKeyWindow (store, accounts, action, file, secretKey, (Keys.SelectedItem as OpenPgpIdentity)?.Fingerprint) { Owner = this };

				if (dialog.ShowDialog () != true)
					return;

				RefreshKeys (dialog.Fingerprint);

				Status.Text = action == PersonalKeyAction.Generate ? "Personal key created and selected. Back up the secret key and keep its passphrase safe."
					: "Preferred personal key saved for the selected account.";
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot manage the personal key: " + ex.Message;
			}
		}

		void OnBackup (object sender, RoutedEventArgs e)
		{
			if (Keys.SelectedItem is not OpenPgpIdentity { HasSecretKey: true } row)
				return;

			var file = new SaveFileDialog { Title = "Back up passphrase-protected secret key", FileName = row.Fingerprint + "-secret",
				DefaultExt = ".asc", Filter = "Armored secret key backup|*.asc", OverwritePrompt = true };

			if (file.ShowDialog (this) != true)
				return;

			try {
				var data = store.BackupPersonalKey (row.Fingerprint, UnprotectSecret);

				try {
					var temp = Path.Combine (Path.GetDirectoryName (file.FileName)!, Path.GetRandomFileName ());
					using var output = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);

					try {
						output.Write (data);
						output.Flush (flushToDisk: true);
						output.Close ();
						File.Move (temp, file.FileName, true);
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

		async void OnImport (object sender, RoutedEventArgs e)
		{
			var dialog = new OpenFileDialog { Title = "Import OpenPGP keys", Filter = "OpenPGP keys|*.asc;*.pgp;*.gpg|All files|*.*" };

			if (dialog.ShowDialog (this) != true)
				return;

			IsEnabled = false;

			byte[]? data = null;

			try {
				using (var file = File.OpenRead (dialog.FileName)) {
					if (file.Length > 16 * 1024 * 1024)
						throw new InvalidDataException ("Select a key export no larger than 16 MiB.");

					data = new byte[(int) file.Length];

					await file.ReadExactlyAsync (data);
				}

				if (IsSecretKeyFile (data)) {
					IsEnabled = true;
					PersonalKey (PersonalKeyAction.Import, dialog.FileName, data);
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

		void OnExport (object sender, RoutedEventArgs e)
		{
			if (Keys.SelectedItem is not OpenPgpIdentity row)
				return;

			var dialog = new SaveFileDialog { Title = "Export public certificate", FileName = row.Fingerprint,
				Filter = "Armored public key|*.asc|Binary public key|*.pgp" };

			if (dialog.ShowDialog (this) != true)
				return;

			try {
				File.WriteAllBytes (dialog.FileName, store.Export (row.Fingerprint, dialog.FilterIndex == 1));
				Status.Text = "Exported the public certificate without local verification decisions.";
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot export the public key: " + ex.Message;
			}
		}

		void OnCopy (object sender, RoutedEventArgs e)
		{
			try {
				Clipboard.SetText (Fingerprint.Text);
				Status.Text = "Copied the full primary fingerprint.";
			} catch (ExternalException ex) {
				Status.Text = "Cannot copy the fingerprint: " + ex.Message;
			}
		}

		void OnVerify (object sender, RoutedEventArgs e) => Decide (KeyVerification.Verified);

		void OnDistrust (object sender, RoutedEventArgs e) => Decide (KeyVerification.Distrusted);

		void OnClear (object sender, RoutedEventArgs e) => Decide (KeyVerification.Unverified);

		void Decide (KeyVerification decision)
		{
			if (Keys.SelectedItem is not OpenPgpIdentity { Mailbox: not null } row)
				return;

			var dialog = new IdentityDecisionWindow (row, decision) { Owner = this };

			if (dialog.ShowDialog () != true)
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
