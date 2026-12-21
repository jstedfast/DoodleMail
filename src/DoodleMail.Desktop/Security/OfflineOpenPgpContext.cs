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
		/// <remarks>
		/// Compares the recipient IDs in the encrypted packets with public keys for which the profile has
		/// a secret key ring. This does not unlock a key or prove that decryption will succeed.
		/// </remarks>
		/// <param name="message">The caller-owned message containing a PGP/MIME envelope or inline encrypted block.</param>
		/// <param name="keys">The profile store to search for personal keys.</param>
		/// <param name="token">A token for canceling packet decoding and the search through personal keys.</param>
		/// <returns>The first personal identity whose primary key or subkey matches a recipient key ID.</returns>
		/// <exception cref="FormatException">
		/// The message has no recognized encrypted envelope or the expected encrypted data packets are absent.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// No personal key in the profile matches the recipient IDs.
		/// </exception>
		/// <exception cref="IOException">
		/// The encrypted packets or a local certificate could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Decoding or the key search was canceled.
		/// </exception>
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
		/// <value>The mailbox if a single raw From header agrees with the parsed address and has a domain;
		/// otherwise <see langword="null"/>.</value>
		internal MailboxAddress? From { get; private init; }

		/// <summary>
		/// Gets the profile decisions for the same key rings used to verify this message.
		/// </summary>
		/// <value>A snapshot mapping each loaded certificate to its verification state for <see cref="From"/>,
		/// or an empty dictionary when no profile decisions were loaded.</value>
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
		/// <remarks>
		/// The profile is read once. Without a single unambiguous From mailbox, signatures can still be
		/// checked against the public keys, but no mailbox verification decision is applied.
		/// </remarks>
		/// <param name="message">The message supplying the From header, not transferred to the context.</param>
		/// <param name="store">The profile store from which to read public certificates and mailbox decisions.</param>
		/// <param name="token">A token checked while loading certificates.</param>
		/// <param name="personal">The recipient's secret key ring for decryption, or <see langword="null"/> for verification alone.</param>
		/// <param name="password">The callback to unlock a requested secret key, if decryption is needed.</param>
		/// <returns>A context to dispose when finished reading the message.</returns>
		/// <exception cref="InvalidDataException">
		/// A stored public certificate does not match its recorded fingerprint.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The profile key database cannot be opened or queried.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Loading the profile certificates was canceled.
		/// </exception>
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
		/// <remarks>
		/// The context indexes primary keys and subkeys immediately. A key ID that occurs more than once
		/// is treated as ambiguous rather than selecting the first certificate.
		/// </remarks>
		/// <param name="publicRings">The public certificates to search by key ID, or <see langword="null"/> for none.</param>
		/// <param name="password">An optional callback that supplies a passphrase for signing or decryption.</param>
		/// <param name="personal">The only secret key ring to search for a decryption key, if supplied.</param>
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
		/// <param name="keyId">The primary or subkey ID named by the signature.</param>
		/// <param name="cancellationToken">A token checked before the in-memory lookup.</param>
		/// <returns>The containing certificate, or <see langword="null"/> for an absent or ambiguous ID.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested before the lookup.
		/// </exception>
		protected override PgpPublicKeyRing? GetPublicKeyRing (long keyId, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();
			return byKeyId.GetValueOrDefault (keyId);
		}

		/// <summary>
		/// Resolves a public key locally without scheduling network or disk access.
		/// </summary>
		/// <param name="keyId">The primary or subkey ID named by the signature.</param>
		/// <param name="cancellationToken">A token checked synchronously before the lookup.</param>
		/// <returns>A completed task containing the unique matching certificate, or <see langword="null"/> if none is unambiguous.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested before the task was created.
		/// </exception>
		protected override Task<PgpPublicKeyRing?> GetPublicKeyRingAsync (long keyId, CancellationToken cancellationToken)
			=> Task.FromResult (GetPublicKeyRing (keyId, cancellationToken));

		/// <summary>
		/// Requests a passphrase from the callback supplied for this signing or decryption operation.
		/// </summary>
		/// <param name="key">The secret key to unlock.</param>
		/// <returns>The passphrase provided by the caller's callback.</returns>
		/// <exception cref="NotSupportedException">
		/// No callback was supplied or it returned <see langword="null"/>.
		/// </exception>
		protected override string GetPasswordForKey (PgpSecretKey key) => password?.Invoke (key) ?? throw new NotSupportedException ();

		/// <summary>
		/// Looks up the addressed key or subkey only in the personal ring supplied for this decryption.
		/// </summary>
		/// <param name="keyId">The recipient key ID from the encrypted packet.</param>
		/// <param name="cancellationToken">A token checked before searching the personal ring.</param>
		/// <returns>The matching secret key containing private key material.</returns>
		/// <exception cref="PrivateKeyNotFoundException">
		/// The personal ring is absent or has no private key material for this ID.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested before the lookup.
		/// </exception>
		protected override PgpSecretKey GetSecretKey (long keyId, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			return personal?.GetSecretKey (keyId) is { IsPrivateKeyEmpty: false } key ? key :
				throw new PrivateKeyNotFoundException (keyId, "No matching private OpenPGP key was available to decrypt this message.");
		}

		/// <summary>
		/// Returns false because this context does not select signing keys by mailbox.
		/// </summary>
		/// <param name="signer">The sender mailbox, which is not looked up.</param>
		/// <param name="cancellationToken">Unused because no key search is performed.</param>
		/// <returns>Always <see langword="false"/>, even when an explicit signing key is available.</returns>
		public override bool CanSign (MailboxAddress signer, CancellationToken cancellationToken = default) => false;

		/// <summary>
		/// Reports whether this context can select encryption keys by mailbox.
		/// </summary>
		/// <param name="mailbox">The recipient mailbox, which is not looked up.</param>
		/// <param name="cancellationToken">Unused because no key search is performed.</param>
		/// <returns>Always <see langword="false"/>; the caller must supply the recipient keys directly.</returns>
		public override bool CanEncrypt (MailboxAddress mailbox, CancellationToken cancellationToken = default) => false;

		/// <summary>
		/// Mailbox-based signing is not supported; the caller must select a secret key explicitly.
		/// </summary>
		/// <param name="mailbox">The sender address that would identify a signing key.</param>
		/// <param name="cancellationToken">Ignored because the lookup is rejected immediately.</param>
		/// <returns>No signing key is returned.</returns>
		/// <exception cref="NotSupportedException">
		/// Always thrown because this context cannot select a signing key by address.
		/// </exception>
		public override PgpSecretKey GetSigningKey (MailboxAddress mailbox, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Rejects encryption key selection by recipient address.
		/// </summary>
		/// <param name="mailboxes">The intended recipients, not enumerated by this context.</param>
		/// <param name="cancellationToken">Ignored because the lookup is rejected immediately.</param>
		/// <returns>No recipient key list is returned.</returns>
		/// <exception cref="NotSupportedException">
		/// Always thrown because encryption requires explicitly selected keys.
		/// </exception>
		public override IList<PgpPublicKey> GetPublicKeys (IEnumerable<MailboxAddress> mailboxes, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Public key imports are not supported.
		/// </summary>
		/// <param name="keyring">The public certificate proposed for import.</param>
		/// <param name="cancellationToken">Ignored because no import is started.</param>
		/// <exception cref="NotSupportedException">
		/// Always thrown because the public key index is fixed at construction.
		/// </exception>
		public override void Import (PgpPublicKeyRing keyring, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Public key bundle imports are not supported.
		/// </summary>
		/// <param name="bundle">The collection of public certificates proposed for import.</param>
		/// <param name="cancellationToken">Ignored because no import is started.</param>
		/// <exception cref="NotSupportedException">
		/// Always thrown because certificates cannot be added to the operation's key index.
		/// </exception>
		public override void Import (PgpPublicKeyRingBundle bundle, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Secret key imports are not supported.
		/// </summary>
		/// <param name="keyring">The personal key ring proposed for import.</param>
		/// <param name="cancellationToken">Ignored because no import is started.</param>
		/// <exception cref="NotSupportedException">
		/// Always thrown because a personal key ring can only be supplied when creating the context.
		/// </exception>
		public override void Import (PgpSecretKeyRing keyring, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Secret key bundle imports are not supported.
		/// </summary>
		/// <param name="bundle">The collection of secret key rings proposed for import.</param>
		/// <param name="cancellationToken">Ignored because no import is started.</param>
		/// <exception cref="NotSupportedException">
		/// Always thrown because this context accepts at most one personal ring at construction.
		/// </exception>
		public override void Import (PgpSecretKeyRingBundle bundle, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Export by mailbox is not supported.
		/// </summary>
		/// <param name="mailboxes">Addresses whose public certificates were requested.</param>
		/// <param name="stream">The caller-owned destination, left open and unchanged.</param>
		/// <param name="armor">Whether ASCII armor was requested.</param>
		/// <param name="cancellationToken">Ignored because no export is started.</param>
		/// <exception cref="NotSupportedException">
		/// Always thrown because the context cannot select certificates by mailbox.
		/// </exception>
		public override void Export (IEnumerable<MailboxAddress> mailboxes, Stream stream, bool armor, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Asynchronous export by mailbox is not supported.
		/// </summary>
		/// <param name="mailboxes">Addresses whose public certificates were requested.</param>
		/// <param name="stream">The caller-owned destination, left open and unchanged.</param>
		/// <param name="armor">Whether ASCII armor was requested.</param>
		/// <param name="cancellationToken">Ignored because no export is started.</param>
		/// <returns>No task is returned; this method throws synchronously.</returns>
		/// <exception cref="NotSupportedException">
		/// Always thrown because the context cannot select certificates by mailbox.
		/// </exception>
		public override Task ExportAsync (IEnumerable<MailboxAddress> mailboxes, Stream stream, bool armor, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Creating a public-key MIME part by mailbox is not supported.
		/// </summary>
		/// <param name="mailboxes">Addresses whose public certificates were requested.</param>
		/// <param name="cancellationToken">Ignored because no MIME part is created.</param>
		/// <returns>No MIME part is returned.</returns>
		/// <exception cref="NotSupportedException">
		/// Always thrown because the context cannot export certificates by address.
		/// </exception>
		public override MimePart Export (IEnumerable<MailboxAddress> mailboxes, CancellationToken cancellationToken = default) => throw new NotSupportedException ();

		/// <summary>
		/// Asynchronously creating a public-key MIME part by mailbox is not supported.
		/// </summary>
		/// <param name="mailboxes">Addresses whose public certificates were requested.</param>
		/// <param name="cancellationToken">Ignored because no MIME part is created.</param>
		/// <returns>No task is returned; this method throws synchronously.</returns>
		/// <exception cref="NotSupportedException">
		/// Always thrown because the context cannot export certificates by address.
		/// </exception>
		public override Task<MimePart> ExportAsync (IEnumerable<MailboxAddress> mailboxes, CancellationToken cancellationToken = default) => throw new NotSupportedException ();
	}
}
