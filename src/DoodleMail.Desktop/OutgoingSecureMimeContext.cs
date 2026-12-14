// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.IO;
using MimeKit;
using MimeKit.Cryptography;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Selects the application's S/MIME backend and loads digital IDs for that backend.
	/// </summary>
	internal static class MailSecurity
	{
		/// <summary>
		/// Registers the Windows S/MIME backend with MimeKit before the desktop opens any messages.
		/// </summary>
		internal static void RegisterBackend ()
		{
			CryptographyContext.Register (static () => new OutgoingSecureMimeContext ());
		}

		/// <summary>
		/// Creates the caller-owned context for importing, signing, or encrypting mail.
		/// </summary>
		internal static SecureMimeContext CreateContext ()
		{
			return (SecureMimeContext) CryptographyContext.Create ("application/pkcs7-mime");
		}

		/// <summary>
		/// Imports a PKCS#12 identity through the caller's context after checking for a private key.
		/// </summary>
		internal static void ImportDigitalId (SecureMimeContext context, string path, string password)
		{
			using var file = new FileStream (path, FileMode.Open, FileAccess.Read, FileShare.Read);

			if (file.Length > 16 * 1024 * 1024)
				throw new InvalidDataException ("Choose a digital ID file no larger than 16 MB.");

			var data = new byte[checked ((int) file.Length)];

			try {
				file.ReadExactly (data);
				ValidateDigitalId (data, password);
				using var stream = new MemoryStream (data, writable: false);
				context.Import (stream, password);
			} finally {
				CryptographicOperations.ZeroMemory (data);
			}
		}

		/// <summary>
		/// Checks the password and presence of a private key before modifying persistent Windows stores.
		/// </summary>
		static void ValidateDigitalId (byte[] data, string password)
		{
			using var certificate = X509CertificateLoader.LoadPkcs12 (data, password, X509KeyStorageFlags.EphemeralKeySet);

			if (!certificate.HasPrivateKey)
				throw new InvalidDataException ("This file does not contain a private key. Choose a digital ID exported with its private key.");
		}

		/// <summary>
		/// Saves one certificate and its private key as a password-protected backup without changing its store.
		/// </summary>
		/// <remarks>
		/// The caller owns the certificate. An existing destination is replaced only after the backup is complete.
		/// </remarks>
		internal static void ExportDigitalId (X509Certificate2 certificate, string destination, string password)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace (password);

			if (!certificate.HasPrivateKey)
				throw new InvalidDataException ("This certificate has no private key to back up.");

			var temp = Path.Combine (Path.GetDirectoryName (Path.GetFullPath (destination))!, Path.GetRandomFileName ());
			var data = certificate.ExportPkcs12 (Pkcs12ExportPbeParameters.Pbes2Aes256Sha256, password);

			try {
				ValidateDigitalId (data, password);

				using var output = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);

				try {
					output.Write (data);
					output.Flush (flushToDisk: true);
					output.Close ();
					File.Move (temp, destination, true);
				} catch {
					output.Close ();
					File.Delete (temp);
					throw;
				}
			} finally {
				CryptographicOperations.ZeroMemory (data);
			}
		}
	}

	/// <summary>
	/// Uses Windows personal keys and trusted mailbox certificates for S/MIME.
	/// </summary>
	internal sealed class OutgoingSecureMimeContext : WindowsSecureMimeContext
	{
		/// <summary>
		/// Checks the same mailbox and chain policy as encryption, releasing the certificate after the check.
		/// </summary>
		public override bool CanEncrypt (MailboxAddress mailbox, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			using var certificate = GetRecipientCertificate (mailbox);

			return certificate != null;
		}

		/// <summary>
		/// Encrypts a draft only to the owner's validated certificate, requiring its private key in the personal store.
		/// </summary>
		internal ApplicationPkcs7Mime EncryptDraft (MailboxAddress mailbox, MimeEntity body, CancellationToken token)
		{
			using var certificate = GetRecipientCertificate (mailbox) ?? throw new InvalidOperationException (
				"No trusted S/MIME encryption certificate is available for this draft's sending account.");
			using var store = new X509Store (StoreName.My, StoreLocation.CurrentUser);

			store.Open (OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);

			var matches = store.Certificates.Find (X509FindType.FindByThumbprint, certificate.Thumbprint, false);

			try {
				if (!matches.Any (item => item.HasPrivateKey))
					throw new InvalidOperationException ("The private S/MIME key for this draft's sending account is not available.");

				return ApplicationPkcs7Mime.Encrypt (this, new CmsRecipientCollection { new CmsRecipient (certificate) }, body, token);
			} finally {
				foreach (var item in matches)
					item.Dispose ();
			}
		}

		/// <summary>
		/// Imports into the current user's personal store without requesting exportable private keys.
		/// </summary>
		public override void Import (Stream stream, string password, CancellationToken cancellationToken = default)
		{
			base.Import (stream, password, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet, cancellationToken);
		}

		/// <summary>
		/// Requires a certificate for the exact mailbox, valid for secure email under Windows chain policy.
		/// </summary>
		protected override X509Certificate2? GetRecipientCertificate (MailboxAddress mailbox)
		{
			return ValidateMailboxCertificate (mailbox, base.GetRecipientCertificate (mailbox));
		}

		/// <summary>
		/// Requires a signing certificate with a private key for the exact From mailbox.
		/// </summary>
		protected override X509Certificate2? GetSignerCertificate (MailboxAddress mailbox)
		{
			return ValidateMailboxCertificate (mailbox, base.GetSignerCertificate (mailbox));
		}

		static X509Certificate2? ValidateMailboxCertificate (MailboxAddress mailbox, X509Certificate2? certificate)
		{
			if (certificate == null)
				return null;

			using var chain = new X509Chain ();

			chain.ChainPolicy.ApplicationPolicy.Add (new Oid ("1.3.6.1.5.5.7.3.4"));

			if (string.Equals (certificate.GetNameInfo (X509NameType.EmailName, false), mailbox.GetAddress (true), StringComparison.OrdinalIgnoreCase) &&
				chain.Build (certificate))
				return certificate;

			certificate.Dispose ();
			return null;
		}

		/// <summary>
		/// Uses AES-256 instead of falling back to legacy Triple DES when capabilities are unknown.
		/// </summary>
		protected override EncryptionAlgorithm GetPreferredEncryptionAlgorithm (System.Security.Cryptography.Pkcs.CmsRecipientCollection recipients)
		{
			return EncryptionAlgorithm.Aes256;
		}
	}
}
