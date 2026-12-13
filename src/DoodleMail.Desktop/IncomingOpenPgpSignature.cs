// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes signatures on a complete top-level PGP/MIME body without authenticating outer message headers.
	/// </summary>
	internal static class IncomingOpenPgpSignature
	{
		const string Malformed = "Cannot verify: malformed or unsupported OpenPGP signature.";
		const int MaxSignatureBytes = 256 * 1024;

		static bool IsSignatureType (string? type) =>
			string.Equals (type, "application/pgp-signature", StringComparison.OrdinalIgnoreCase) ||
			string.Equals (type, "application/x-pgp-signature", StringComparison.OrdinalIgnoreCase);

		static bool Expired (DateTime created, long seconds) => seconds > 0 && created.AddSeconds (seconds) <= DateTime.UtcNow;

		static bool HasBackSignature (PgpSignatureSubpacketVector? packets, PgpPublicKey primary, PgpPublicKey key)
		{
			var signatures = packets?.GetEmbeddedSignatures ();

			if (signatures == null)
				return false;

			for (int i = 0; i < signatures.Count; i++) {
				var back = signatures[i];

				if (back.SignatureType != PgpSignature.PrimaryKeyBinding ||
					Expired (back.CreationTime, back.GetHashedSubPackets ()?.GetSignatureExpirationTime () ?? 0))
					continue;

				back.InitVerify (key);

				if (back.VerifyCertification (primary, key))
					return true;
			}

			return false;
		}

		static bool BoundSigningKey (PgpPublicKey primary, PgpPublicKey key)
		{
			if (primary.GetFingerprint ().AsSpan ().SequenceEqual (key.GetFingerprint ()))
				return true;

			// A signature proves possession of the subkey, not a relationship to the verified primary.
			foreach (var binding in key.GetSignaturesOfType (PgpSignature.SubkeyBinding)) {
				var packets = binding.GetHashedSubPackets ();

				if (packets == null || Expired (binding.CreationTime, packets.GetSignatureExpirationTime ()) ||
					(packets.GetKeyFlags () != 0 && (packets.GetKeyFlags () & PgpKeyFlags.CanSign) == 0))
					continue;

				binding.InitVerify (primary);

				if (!binding.VerifyCertification (primary, key))
					continue;

				if (HasBackSignature (packets, primary, key) || HasBackSignature (binding.GetUnhashedSubPackets (), primary, key))
					return true;
			}

			return false;
		}

		static MailboxAddress? SingleFrom (MimeMessage message)
		{
			if (message.From.Count != 1 || message.From[0] is not MailboxAddress from || from.Domain.Length == 0)
				return null;

			var headers = message.Headers.Where (h => h.Id == HeaderId.From).Take (2).ToArray ();

			return headers.Length == 1 && MailboxAddress.TryParse (headers[0].RawValue, out var parsed) && parsed.Address == from.Address ? from : null;
		}

		static PgpSignatureList? ReadSignatures (MimePart part, CancellationToken token)
		{
			// MultipartSigned.Verify handles MIME canonicalization. Inspect the same detached packets for
			// signature type and expiry, which MimeKit's IDigitalSignature does not expose.
			if (part.Content?.Stream is not { Length: <= MaxSignatureBytes })
				return null;

			using var stream = new MemoryStream ();
			part.Content.DecodeTo (stream, token);
			stream.Position = 0;

			using var decoded = PgpUtilities.GetDecoderStream (stream);
			var obj = new PgpObjectFactory (decoded).NextPgpObject ();

			if (obj is PgpCompressedData compressed) {
				using var uncompressed = compressed.GetDataStream ();
				var bytes = new byte[MaxSignatureBytes + 1];

				token.ThrowIfCancellationRequested ();

				int count = uncompressed.ReadAtLeast (bytes, bytes.Length, false);

				if (count > MaxSignatureBytes)
					return null;

				using var bounded = new MemoryStream (bytes, 0, count, false);

				obj = new PgpObjectFactory (bounded).NextPgpObject ();
			}

			return obj is PgpSignatureList { Count: > 0 and <= 8 } signatures ? signatures : null;
		}

		static string Describe (IDigitalSignature signature, PgpSignature packet, Dictionary<PgpPublicKeyRing, KeyVerification> keys)
		{
			var hashed = packet.GetHashedSubPackets ();

			if (packet.SignatureType is not (PgpSignature.BinaryDocument or PgpSignature.CanonicalTextDocument) ||
				hashed?.GetCriticalTags ().Any (tag => tag is not (SignatureSubpacketTag.CreationTime or SignatureSubpacketTag.ExpireTime or
					SignatureSubpacketTag.IssuerKeyId or SignatureSubpacketTag.IssuerFingerprint)) == true)
				return Malformed;

			if (signature.SignerCertificate is not OpenPgpDigitalCertificate cert)
				return $"Unknown signer: no unambiguous local public key for {packet.KeyId:X16}.";

			if (!signature.Verify ())
				return "Bad signature: the signed body did not verify.";

			var ring = cert.KeyRing;
			var primary = ring.GetPublicKey ();
			var key = cert.PublicKey;

			if (!BoundSigningKey (primary, key))
				return "Valid body signature, but the signing subkey is not authenticated by the primary key.";

			string fingerprint = Convert.ToHexString (primary.GetFingerprint ());
			string status;

			if (primary.HasRevocation () || key.HasRevocation ()) {
				status = "Valid body signature, but the signing certificate is revoked";
			} else if (Expired (primary.CreationTime, ring.GetValidSeconds (primary)) || Expired (key.CreationTime, ring.GetValidSeconds (key))) {
				status = "Valid body signature, but the signing certificate is expired";
			} else if (Expired (packet.CreationTime, hashed?.GetSignatureExpirationTime () ?? 0)) {
				status = "Expired body signature";
			} else if (packet.CreationTime < key.CreationTime || packet.CreationTime > DateTime.UtcNow) {
				status = "Body signature has an invalid creation time";
			} else if (signature.DigestAlgorithm is not (DigestAlgorithm.Sha256 or DigestAlgorithm.Sha384 or DigestAlgorithm.Sha512 or DigestAlgorithm.Sha224)) {
				status = "Body signature uses a weak or unsupported digest";
			} else {
				status = keys[ring] switch {
					KeyVerification.Verified => "Valid body signature; verified From mailbox and primary fingerprint",
					KeyVerification.Distrusted => "Valid body signature, but this From mailbox and fingerprint are distrusted",
					_ => "Valid body signature; From mailbox and fingerprint not verified"
				};
			}

			return $"{status}: {fingerprint}.";
		}

		/// <summary>
		/// Checks a complete PGP/MIME body using only the profile's public certificates and local mailbox decisions.
		/// </summary>
		/// <remarks>
		/// Nested signed entities do not cover unsigned siblings. A malformed wrapper, unavailable key store, or
		/// failed signature check yields a status rather than preventing display of the original message body.
		/// </remarks>
		/// <returns>A human-readable body signature status, or null for a body without a top-level PGP/MIME signature.</returns>
		internal static string? Check (MimeMessage message, OpenPgpKeyStore store, CancellationToken cancellationToken = default)
		{
			if (message.Body is not MultipartSigned signed)
				return null;

			var protocol = signed.ContentType.Parameters["protocol"]?.Trim ();
			bool signaturePart = signed.Count >= 2 && IsSignatureType (signed[1].ContentType.MimeType);

			if (!IsSignatureType (protocol) && !signaturePart)
				return null;

			if (!IsSignatureType (protocol) || !signaturePart || signed.Count != 2 || signed[1] is not MimePart part)
				return Malformed;

			try {
				cancellationToken.ThrowIfCancellationRequested ();

				var packets = ReadSignatures (part, cancellationToken);

				if (packets == null)
					return Malformed;

				var keys = store.ReadVerificationKeys (SingleFrom (message), cancellationToken);
				using var context = new OfflineOpenPgpContext (keys.Keys);
				var signatures = signed.Verify (context, cancellationToken);

				if (signatures.Count != packets.Count)
					return Malformed;

				var results = new string[signatures.Count];

				for (int i = 0; i < signatures.Count; i++) {
					cancellationToken.ThrowIfCancellationRequested ();
					results[i] = Describe (signatures[i], packets[i], keys);
				}

				return string.Join ("\n", results);
			} catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) {
				return "Cannot verify the OpenPGP signature with the local public keys.";
			}
		}
	}
}
