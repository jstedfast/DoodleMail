// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Verifies against explicitly supplied public certificates or signs with an explicitly supplied secret key.
	/// </summary>
	/// <remarks>
	/// No GnuPG configuration, network discovery, persistent imports, or mailbox-based key selection.
	/// </remarks>
	internal sealed class OfflineOpenPgpContext : OpenPgpContext
	{
		readonly Dictionary<long, PgpPublicKeyRing?> byKeyId = new Dictionary<long, PgpPublicKeyRing?> ();
		readonly Func<PgpSecretKey, string>? password;

		/// <summary>
		/// Creates a context for one operation. Verification never invokes the optional signing passphrase callback.
		/// </summary>
		internal OfflineOpenPgpContext (IEnumerable<PgpPublicKeyRing>? publicRings = null, Func<PgpSecretKey, string>? password = null)
		{
			this.password = password;

			foreach (var ring in publicRings ?? []) {
				foreach (var key in ring.GetPublicKeys ()) {
					if (!byKeyId.TryAdd (key.KeyId, ring))
						byKeyId[key.KeyId] = null;
				}
			}
		}

		/// <summary>
		/// Resolves only an unambiguous key ID in the supplied public certificates.
		/// </summary>
		protected override PgpPublicKeyRing? GetPublicKeyRing (long keyId, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();
			return byKeyId.GetValueOrDefault (keyId);
		}

		/// <summary>
		/// Resolves a public key locally without scheduling network or disk access.
		/// </summary>
		protected override Task<PgpPublicKeyRing?> GetPublicKeyRingAsync (long keyId, CancellationToken cancellationToken)
			=> Task.FromResult (GetPublicKeyRing (keyId, cancellationToken));

		/// <summary>
		/// Requests the passphrase for an explicitly supplied signing key; unavailable during verification.
		/// </summary>
		protected override string GetPasswordForKey (PgpSecretKey key) => password?.Invoke (key) ?? throw new NotSupportedException ();

		/// <summary>
		/// Secret key lookup for decryption is not supported.
		/// </summary>
		protected override PgpSecretKey GetSecretKey (long keyId, CancellationToken cancellationToken) => throw new NotSupportedException ();

		/// <summary>
		/// Returns false because this context does not select signing keys by mailbox.
		/// </summary>
		public override bool CanSign (MailboxAddress signer, CancellationToken cancellationToken = default) => false;

		/// <summary>
		/// Returns false because this context does not select encryption keys.
		/// </summary>
		public override bool CanEncrypt (MailboxAddress mailbox, CancellationToken cancellationToken = default) => false;

		/// <summary>
		/// Mailbox-based signing is not supported; the caller must select a secret key explicitly.
		/// </summary>
		public override PgpSecretKey GetSigningKey (MailboxAddress mailbox, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Encryption key lookup is not supported.
		/// </summary>
		public override IList<PgpPublicKey> GetPublicKeys (IEnumerable<MailboxAddress> mailboxes, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Public key imports are not supported.
		/// </summary>
		public override void Import (PgpPublicKeyRing keyring, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Public key bundle imports are not supported.
		/// </summary>
		public override void Import (PgpPublicKeyRingBundle bundle, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Secret key imports are not supported.
		/// </summary>
		public override void Import (PgpSecretKeyRing keyring, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Secret key bundle imports are not supported.
		/// </summary>
		public override void Import (PgpSecretKeyRingBundle bundle, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Export by mailbox is not supported.
		/// </summary>
		public override void Export (IEnumerable<MailboxAddress> mailboxes, Stream stream, bool armor, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Asynchronous export by mailbox is not supported.
		/// </summary>
		public override Task ExportAsync (IEnumerable<MailboxAddress> mailboxes, Stream stream, bool armor, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Creating a public-key MIME part by mailbox is not supported.
		/// </summary>
		public override MimePart Export (IEnumerable<MailboxAddress> mailboxes, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Asynchronously creating a public-key MIME part by mailbox is not supported.
		/// </summary>
		public override Task<MimePart> ExportAsync (IEnumerable<MailboxAddress> mailboxes, CancellationToken cancellationToken = default) => throw new NotSupportedException ();
	}
}
