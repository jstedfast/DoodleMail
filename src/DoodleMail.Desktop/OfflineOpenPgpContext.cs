// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Verifies signatures, signs MIME bodies or encrypts for recipients using only explicitly supplied keys.
	/// </summary>
	/// <remarks>
	/// No GnuPG configuration, network discovery, persistent imports, or mailbox-based key selection.
	/// </remarks>
	internal sealed class OfflineOpenPgpContext : OpenPgpContext
	{
		readonly Dictionary<long, PgpPublicKeyRing?> byKeyId = new Dictionary<long, PgpPublicKeyRing?> ();
		readonly Func<PgpSecretKey, string>? password;
		readonly PgpSecretKeyRing? personal;

		/// <summary>
		/// Finds a local personal certificate addressed by an OpenPGP envelope, including its historical subkeys.
		/// </summary>
		internal static OpenPgpIdentity FindRecipient (MimeMessage message, OpenPgpKeyStore keys, CancellationToken token)
		{
			if (message.Body is not MultipartEncrypted { Count: 2 } envelope || envelope[1] is not MimePart { Content: { } ciphertext }) {
				using var inline = InlineOpenPgp.Find (message, token);

				if (inline?.IsEncrypted != true)
					throw new FormatException ("Invalid OpenPGP envelope.");

				return FindRecipient (inline.RecipientKeyIds, keys, token);
			}

			using var content = new MimeKit.IO.MemoryBlockStream ();

			ciphertext.DecodeTo (content, token);
			content.Position = 0;

			using var decoded = PgpUtilities.GetDecoderStream (content);
			var packets = new PgpObjectFactory (decoded);
			var packet = packets.NextPgpObject ();

			if (packet is PgpMarker)
				packet = packets.NextPgpObject ();

			if (packet is not PgpEncryptedDataList encrypted)
				throw new FormatException ("Invalid OpenPGP encrypted data.");

			return FindRecipient (encrypted.GetEncryptedDataObjects ().OfType<PgpPublicKeyEncryptedData> ().Select (p => p.KeyId), keys, token);
		}

		static OpenPgpIdentity FindRecipient (IEnumerable<long> recipients, OpenPgpKeyStore keys, CancellationToken token)
		{
			var ids = recipients.ToHashSet ();

			foreach (var identity in keys.List ().Where (k => k.HasSecretKey).DistinctBy (k => k.Fingerprint)) {
				token.ThrowIfCancellationRequested ();

				var ring = new PgpPublicKeyRing (keys.Export (identity.Fingerprint, false));

				if (ring.GetPublicKeys ().Any (key => ids.Contains (key.KeyId)))
					return identity;
			}

			throw new InvalidOperationException ("No matching personal OpenPGP key was found. Import the recipient's private key in Settings → Mail → OpenPGP to unlock this message.");
		}

		/// <summary>
		/// Gets the single unambiguous From mailbox, if available for checking the signer's identity.
		/// </summary>
		internal MailboxAddress? From { get; private init; }

		/// <summary>
		/// Gets the profile decisions for the same key rings used to verify this message.
		/// </summary>
		internal IReadOnlyDictionary<PgpPublicKeyRing, KeyVerification> VerificationKeys { get; private init; } =
			System.Collections.ObjectModel.ReadOnlyDictionary<PgpPublicKeyRing, KeyVerification>.Empty;

		static MailboxAddress? SingleFrom (MimeMessage message)
		{
			if (message.From.Count != 1 || message.From[0] is not MailboxAddress from || from.Domain.Length == 0)
				return null;

			var headers = message.Headers.Where (h => h.Id == HeaderId.From).Take (2).ToArray ();

			return headers.Length == 1 && MailboxAddress.TryParse (headers[0].RawValue, out var parsed) && parsed.Address == from.Address ? from : null;
		}

		/// <summary>
		/// Creates a caller-owned verification context for one message, optionally with a personal key for explicit unlock.
		/// </summary>
		internal static OfflineOpenPgpContext ForReading (MimeMessage message, OpenPgpKeyStore store, CancellationToken token,
			PgpSecretKeyRing? personal = null, Func<PgpSecretKey, string>? password = null)
		{
			var from = SingleFrom (message);
			var keys = store.ReadVerificationKeys (from, token);

			return new OfflineOpenPgpContext (keys.Keys, password, personal) { From = from, VerificationKeys = keys };
		}

		/// <summary>
		/// Creates a context for one operation. Verification never invokes the optional signing passphrase callback.
		/// </summary>
		internal OfflineOpenPgpContext (IEnumerable<PgpPublicKeyRing>? publicRings = null, Func<PgpSecretKey, string>? password = null,
			PgpSecretKeyRing? personal = null)
		{
			this.password = password;
			this.personal = personal;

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
		/// Looks up the addressed key or subkey only in the personal ring supplied for this decryption.
		/// </summary>
		protected override PgpSecretKey GetSecretKey (long keyId, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			return personal?.GetSecretKey (keyId) is { IsPrivateKeyEmpty: false } key ? key :
				throw new PrivateKeyNotFoundException (keyId, "No matching private OpenPGP key was available to decrypt this message.");
		}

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
