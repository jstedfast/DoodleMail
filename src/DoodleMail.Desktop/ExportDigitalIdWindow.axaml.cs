// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Backs up an explicitly selected personal email identity without changing the certificate store.
	/// </summary>
	/// <remarks>
	/// The current user's personal store is read only when the user browses. Eligible certificates are listed
	/// inside the window (subject, issuer and expiry) because the Windows certificate picker is not portable.
	/// The window closes with <c>true</c> after a successful export.
	/// </remarks>
	internal partial class ExportDigitalIdWindow : Window
	{
		/// <summary>
		/// One certificate offered in the picker list.
		/// </summary>
		/// <remarks>
		/// The window owns <paramref name="Certificate"/> and disposes it when the list is rebuilt or the window closes.
		/// </remarks>
		/// <param name="Certificate">Copy of the store certificate.</param>
		/// <param name="Subject">Email address or subject shown as the item's title.</param>
		/// <param name="Issuer">Issuer line shown below the subject.</param>
		/// <param name="Expires">Expiry line shown below the issuer.</param>
		internal sealed record DigitalIdChoice (X509Certificate2 Certificate, string Subject, string Issuer, string Expires);

		readonly List<X509Certificate2> choices = new List<X509Certificate2> ();
		X509Certificate2? selected;

		/// <summary>
		/// Opens an empty export form; the store is read only when the user browses.
		/// </summary>
		/// <remarks>
		/// Closing the window disposes every listed certificate and clears both password fields.
		/// </remarks>
		internal ExportDigitalIdWindow ()
		{
			InitializeComponent ();
			Closed += (_, _) => {
				DisposeChoices ();
				Password.Clear ();
				Confirm.Clear ();
			};
		}

		void DisposeChoices ()
		{
			selected = null;
			Certificates.ItemsSource = null;

			foreach (var certificate in choices)
				certificate.Dispose ();

			choices.Clear ();
		}

		void OnBrowse (object? sender, RoutedEventArgs e)
		{
			try {
				using var store = new X509Store (StoreName.My, StoreLocation.CurrentUser);
				store.Open (OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
				var personal = store.Certificates;
				try {
					var eligible = personal.Find (X509FindType.FindByApplicationPolicy, "1.3.6.1.5.5.7.3.4", validOnly: false);
					var items = new List<DigitalIdChoice> ();

					DisposeChoices ();
					Identity.Text = "";
					ToolTip.SetTip (Identity, null);
					UpdateExport ();

					foreach (var certificate in eligible) {
						if (!certificate.HasPrivateKey)
							continue;

						string email = certificate.GetNameInfo (X509NameType.EmailName, false);

						if (email.Length == 0)
							continue;

						var copy = new X509Certificate2 (certificate);
						choices.Add (copy);
						items.Add (new DigitalIdChoice (copy, email, "Issued by " + copy.GetNameInfo (X509NameType.SimpleName, true),
							"Expires " + copy.NotAfter.ToString ("d", CultureInfo.CurrentCulture)));
					}

					if (items.Count == 0) {
						Certificates.IsVisible = false;
						Feedback.Text = "No personal email certificates with private keys were found.";
						return;
					}

					Certificates.ItemsSource = items;
					Certificates.IsVisible = true;
					Feedback.Text = "Choose the personal email certificate to back up.";
					Certificates.Focus ();
				} finally {
					foreach (var certificate in personal)
						certificate.Dispose ();
				}
			} catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException) {
				Feedback.Text = "Cannot select a digital ID: " + ex.Message;
			}
		}

		void OnCertificateSelected (object? sender, SelectionChangedEventArgs e)
		{
			if (Certificates.SelectedItem is not DigitalIdChoice choice)
				return;

			selected = choice.Certificate;
			Identity.Text = choice.Subject;
			ToolTip.SetTip (Identity, selected.Thumbprint);
			Password.Clear ();
			Confirm.Clear ();
			Feedback.Text = "";
			UpdateExport ();
			Password.Focus ();
		}

		void UpdateExport ()
		{
			Export.IsEnabled = selected != null && Password.Password.Length != 0 && Confirm.Password.Length != 0;
			Feedback.Text = "";
		}

		void OnPasswordChanged (object? sender, RoutedEventArgs e)
		{
			UpdateExport ();
		}

		void OnDiscard (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}

		async void OnExport (object? sender, RoutedEventArgs e)
		{
			if (selected == null || !Export.IsEnabled)
				return;

			var password = Password.Password;
			if (string.IsNullOrWhiteSpace (password) || password != Confirm.Password) {
				Feedback.Text = "Enter the same nonblank password in both fields.";
				Confirm.Focus ();
				return;
			}

			var file = await StorageProvider.SaveFilePickerAsync (new FilePickerSaveOptions {
				Title = "Save digital ID backup",
				DefaultExtension = ".pfx",
				ShowOverwritePrompt = true,
				FileTypeChoices = [new FilePickerFileType ("Digital ID backup (*.pfx)") { Patterns = ["*.pfx"] }]
			});
			string? path = file?.TryGetLocalPath ();

			if (path == null || selected == null)
				return;

			try {
				MailSecurity.ExportDigitalId (selected, path, password);
				Close (true);
			} catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException) {
				Feedback.Text = "Cannot export this digital ID. Its private key must permit export. " + ex.Message;
			}
		}
	}
}
