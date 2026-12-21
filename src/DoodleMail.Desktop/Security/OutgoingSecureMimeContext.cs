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
	/// <remarks>
	/// Registration sets MimeKit's S/MIME factory for the process. The desktop creates a separate
	/// context for each operation; imported identities persist in the store after the context is disposed.
	/// </remarks>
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
		/// <returns>A new S/MIME context from MimeKit's registered factory. Dispose it when the operation finishes.</returns>
		/// <exception cref="NotSupportedException">
		/// No S/MIME factory has been registered.
		/// </exception>
		internal static SecureMimeContext CreateContext ()
		{
			return (SecureMimeContext) CryptographyContext.Create ("application/pkcs7-mime");
		}

		/// <summary>
		/// Imports a PKCS#12 identity through the caller's context after checking for a private key.
		/// </summary>
		/// <remarks>
		/// Validation uses an ephemeral key before passing the same bytes to the configured store.
		/// The file is closed and the working buffer cleared even if validation or import fails.
		/// </remarks>
		/// <param name="context">The caller-owned S/MIME context that receives the identity.</param>
		/// <param name="path">The local path of the PKCS#12 file.</param>
		/// <param name="password">The password protecting the file.</param>
		/// <exception cref="InvalidDataException">
		/// The file exceeds 16 MiB or the loaded identity lacks a private key.
		/// </exception>
		/// <exception cref="CryptographicException">
		/// The password is incorrect, the identity cannot be decoded or the certificate store rejects the import.
		/// </exception>
		/// <exception cref="IOException">
		/// The file could not be opened or read in full.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the digital ID file is denied.
		/// </exception>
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
		/// <param name="certificate">The selected personal certificate with an exportable private key.</param>
		/// <param name="destination">The local path at which to save the PKCS#12 backup.</param>
		/// <param name="password">The nonblank password to protect the backup.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="password"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <paramref name="password"/> is empty or consists only of whitespace.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The certificate or the validated backup lacks a private key.
		/// </exception>
		/// <exception cref="CryptographicException">
		/// The private key cannot be exported or the resulting backup cannot be reopened.
		/// </exception>
		/// <exception cref="IOException">
		/// The backup could not be written, flushed or moved into place.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the destination or its directory is denied.
		/// </exception>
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
	/// <remarks>
	/// A certificate must name the exact mailbox and pass chain validation for secure email.
	/// A domain match alone does not suffice. Draft encryption also requires the corresponding
	/// private key so that the account owner can reopen the saved message.
	/// </remarks>
	internal sealed class OutgoingSecureMimeContext : WindowsSecureMimeContext
	{
		/// <summary>
		/// Checks the same mailbox and chain policy as encryption, releasing the certificate after the check.
		/// </summary>
		/// <param name="mailbox">The intended recipient's exact mailbox.</param>
		/// <param name="cancellationToken">A token checked before accessing the certificate stores.</param>
		/// <returns><see langword="true"/> if a trusted encryption certificate matches the address; otherwise <see langword="false"/>.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested before certificate lookup.
		/// </exception>
		/// <exception cref="CryptographicException">
		/// A certificate store could not be read or chain validation could not run.
		/// </exception>
		public override bool CanEncrypt (MailboxAddress mailbox, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			using var certificate = GetRecipientCertificate (mailbox);

			return certificate != null;
		}

		/// <summary>
		/// Encrypts a draft only to the owner's validated certificate, requiring its private key in the personal store.
		/// </summary>
		/// <remarks>
		/// The certificate thumbprint must match an entry with a private key. Draft recipients are not
		/// added to the encrypted envelope, even if the composer has already addressed the message.
		/// </remarks>
		/// <param name="mailbox">The sending account's mailbox, used as the sole encryption recipient.</param>
		/// <param name="body">The caller-owned MIME entity to serialize and encrypt.</param>
		/// <param name="token">A token for canceling serialization and encryption after certificate selection.</param>
		/// <returns>A new S/MIME enveloped-data part for the caller to save as the draft body.</returns>
		/// <exception cref="InvalidOperationException">
		/// No trusted recipient certificate matches the account, or its private key is missing from the personal store.
		/// </exception>
		/// <exception cref="CryptographicException">
		/// The certificate stores could not be read or encryption failed.
		/// </exception>
		/// <exception cref="IOException">
		/// The draft body could not be serialized.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Draft serialization or encryption was canceled.
		/// </exception>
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
		/// <remarks>
		/// Private keys are persisted for the current user. Cancellation is checked before reading
		/// the input and does not roll back a store update already in progress.
		/// </remarks>
		/// <param name="stream">The readable PKCS#12 stream, left open for the caller.</param>
		/// <param name="password">The password used to unlock the PKCS#12 contents.</param>
		/// <param name="cancellationToken">A token checked before starting the import.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="stream"/> or <paramref name="password"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested before the import began.
		/// </exception>
		/// <exception cref="IOException">
		/// The PKCS#12 stream could not be read.
		/// </exception>
		/// <exception cref="CryptographicException">
		/// The password or PKCS#12 data is invalid, or the personal store could not be updated.
		/// </exception>
		public override void Import (Stream stream, string password, CancellationToken cancellationToken = default)
		{
			base.Import (stream, password, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet, cancellationToken);
		}

		/// <summary>
		/// Requires a certificate for the exact mailbox, valid for secure email under Windows chain policy.
		/// </summary>
		/// <param name="mailbox">The recipient address to match against the certificate's email name.</param>
		/// <returns>A caller-owned encryption certificate, or <see langword="null"/> if the candidate is absent or fails validation.</returns>
		/// <exception cref="CryptographicException">
		/// A certificate store could not be read or chain validation could not run.
		/// </exception>
		protected override X509Certificate2? GetRecipientCertificate (MailboxAddress mailbox)
		{
			return ValidateMailboxCertificate (mailbox, base.GetRecipientCertificate (mailbox));
		}

		/// <summary>
		/// Requires a signing certificate with a private key for the exact From mailbox.
		/// </summary>
		/// <param name="mailbox">The sender address to match against the certificate's email name.</param>
		/// <returns>A caller-owned signing certificate with a trusted secure-email chain, or <see langword="null"/> if none qualifies.</returns>
		/// <exception cref="CryptographicException">
		/// The personal store could not be read or chain validation could not run.
		/// </exception>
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
		/// <param name="recipients">The CMS recipients, whose individual preferences do not change this policy.</param>
		/// <returns><see cref="EncryptionAlgorithm.Aes256"/> for every recipient set.</returns>
		protected override EncryptionAlgorithm GetPreferredEncryptionAlgorithm (System.Security.Cryptography.Pkcs.CmsRecipientCollection recipients)
		{
			return EncryptionAlgorithm.Aes256;
		}
	}
}
