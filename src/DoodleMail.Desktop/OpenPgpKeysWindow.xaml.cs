// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Manages shared public certificates and local mailbox verification decisions without opening a mail connection.
	/// </summary>
	internal partial class OpenPgpKeysWindow : Window
	{
		readonly OpenPgpKeyStore store;

		/// <summary>
		/// Creates the public-key manager for the current DoodleMail profile.
		/// </summary>
		/// <param name="store">Store shared by the profile's accounts.</param>
		internal OpenPgpKeysWindow (OpenPgpKeyStore store)
		{
			InitializeComponent ();
			this.store = store;
		}

		static bool IsKeyError (Exception ex)
		{
			return ex is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException or PgpException
				or ArgumentException or NotSupportedException or FormatException;
		}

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
			Copy.IsEnabled = Export.IsEnabled = row != null;
			Decisions.IsEnabled = row?.Mailbox != null;
		}

		async void OnImport (object sender, RoutedEventArgs e)
		{
			var dialog = new OpenFileDialog { Title = "Import exported public keys", Filter = "OpenPGP public keys|*.asc;*.pgp;*.gpg|All files|*.*" };
			if (dialog.ShowDialog (this) != true)
				return;

			IsEnabled = false;
			try {
				using var file = File.OpenRead (dialog.FileName);
				if (file.Length > 16 * 1024 * 1024)
					throw new InvalidDataException ("Select a public key export no larger than 16 MiB.");
				var data = new byte[(int) file.Length];
				await file.ReadExactlyAsync (data);
				var fingerprints = await Task.Run (() => store.Import (data));
				RefreshKeys (fingerprints[0]);
				Status.Text = $"Imported or updated {fingerprints.Length} public certificate(s).";
			} catch (Exception ex) when (IsKeyError (ex)) {
				Status.Text = "Cannot import public keys: " + ex.Message;
			} finally {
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
			string prompt = decision switch {
				KeyVerification.Verified => "Have you independently confirmed this full fingerprint with the owner of this mailbox?",
				KeyVerification.Distrusted => "Distrust this fingerprint for this mailbox?",
				_ => "Clear your verification decision for this mailbox and fingerprint?"
			};
			if (MessageBox.Show (this, $"{prompt}\n\n{row.Mailbox}\n{row.Fingerprint}", Title,
				MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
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
