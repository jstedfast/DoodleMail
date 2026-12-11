// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Interop;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Backs up an explicitly selected personal email identity without changing the Windows store.
	/// </summary>
	internal partial class ExportDigitalIdWindow : Window
	{
		X509Certificate2? selected;

		/// <summary>
		/// Opens an empty export form; the store is read only when the user browses.
		/// </summary>
		internal ExportDigitalIdWindow ()
		{
			InitializeComponent ();
			Closed += (_, _) => {
				selected?.Dispose ();
				Password.Clear ();
				Confirm.Clear ();
			};
		}

		void OnBrowse (object sender, RoutedEventArgs e)
		{
			try {
				using var store = new X509Store (StoreName.My, StoreLocation.CurrentUser);
				store.Open (OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
				var personal = store.Certificates;
				try {
					var eligible = personal.Find (X509FindType.FindByApplicationPolicy, "1.3.6.1.5.5.7.3.4", validOnly: false);
					var choices = new X509Certificate2Collection ();
					foreach (var certificate in eligible) {
						if (certificate.HasPrivateKey && certificate.GetNameInfo (X509NameType.EmailName, false).Length != 0)
							choices.Add (certificate);
					}
					if (choices.Count == 0) {
						Feedback.Text = "No personal email certificates with private keys were found.";
						return;
					}

					var picked = X509Certificate2UI.SelectFromCollection (choices, "Select a digital ID", "Choose the personal email certificate to back up.",
						X509SelectionFlag.SingleSelection, new WindowInteropHelper (this).Handle);
					if (picked.Count == 0)
						return;

					selected?.Dispose ();
					selected = new X509Certificate2 (picked[0]);
					Identity.Text = selected.GetNameInfo (X509NameType.EmailName, false);
					Identity.ToolTip = selected.Thumbprint;
					Password.Clear ();
					Confirm.Clear ();
					Feedback.Text = "";
					UpdateExport ();
					Password.Focus ();
				} finally {
					foreach (var certificate in personal)
						certificate.Dispose ();
				}
			} catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException) {
				Feedback.Text = "Cannot select a digital ID: " + ex.Message;
			}
		}

		void UpdateExport ()
		{
			using var password = Password.SecurePassword;
			using var confirmation = Confirm.SecurePassword;

			Export.IsEnabled = selected != null && password.Length != 0 && confirmation.Length != 0;
			Feedback.Text = "";
		}

		void OnPasswordChanged (object sender, RoutedEventArgs e)
		{
			UpdateExport ();
		}

		void OnExport (object sender, RoutedEventArgs e)
		{
			if (selected == null || !Export.IsEnabled)
				return;

			var password = Password.Password;
			if (string.IsNullOrWhiteSpace (password) || password != Confirm.Password) {
				Feedback.Text = "Enter the same nonblank password in both fields.";
				Confirm.Focus ();
				return;
			}

			var dialog = new Microsoft.Win32.SaveFileDialog {
				Title = "Save digital ID backup", Filter = "Digital ID backup (*.pfx)|*.pfx", DefaultExt = ".pfx", OverwritePrompt = true
			};
			if (dialog.ShowDialog (this) != true)
				return;

			try {
				MailSecurity.ExportDigitalId (selected, dialog.FileName, password);
				DialogResult = true;
			} catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException) {
				Feedback.Text = "Cannot export this digital ID. Its private key must permit export. " + ex.Message;
			}
		}
	}
}
