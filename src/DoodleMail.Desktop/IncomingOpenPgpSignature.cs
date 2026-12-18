// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Distinguishes successful, inconclusive, and failed checks in the message details dialog.
	/// </summary>
	internal enum SignatureMark { Passed, Warning, Failed }

	/// <summary>
	/// Describes one finding about the signed body or the local From-address decision.
	/// </summary>
	internal sealed record SignatureFinding (SignatureMark Mark, string Text)
	{
		/// <summary>
		/// Gets the outlined checklist glyph in a 20-unit viewport for both reader surfaces.
		/// </summary>
		internal string IconPath => Mark switch {
			SignatureMark.Passed => "M10,2 A8,8 0 1 1 10,18 A8,8 0 1 1 10,2 Z M5.5,10 L8.5,13 L14.5,7",
			SignatureMark.Warning => "M10,2 L18,17 H2 Z M10,7 V11 M10,14 V14.5",
			SignatureMark.Failed => "M10,2 A8,8 0 1 1 10,18 A8,8 0 1 1 10,2 Z M7,7 L13,13 M13,7 L7,13",
			_ => throw new ArgumentOutOfRangeException (nameof (Mark))
		};
	}

	/// <summary>
	/// Keeps one signature's findings and full primary fingerprint together, including in multi-signer mail.
	/// </summary>
	internal sealed record ReaderSignature (SignatureFinding Body, string? PrimaryFingerprint = null, SignatureFinding? FromHeader = null, SignatureFinding? LocalVerification = null)
	{
		/// <summary>
		/// Records a signature for which no usable mailbox identity could be established.
		/// </summary>
		internal ReaderSignature (SignatureMark mark, string text, string? fingerprint = null)
			: this (new SignatureFinding (mark, text), fingerprint)
		{
		}

		/// <summary>
		/// Formats the full findings for print headers.
		/// </summary>
		internal string Summary => string.Join (" ", new[] { Body.Text, FromHeader?.Text, LocalVerification?.Text, PrimaryFingerprint }.Where (text => text != null));

		SignatureFinding BannerFinding ()
		{
			var issue = new[] { Body, FromHeader, LocalVerification }.OfType<SignatureFinding> ().MaxBy (finding => finding.Mark)!;

			if (issue.Mark != SignatureMark.Passed)
				return Body.Mark == SignatureMark.Passed ? issue with { Text = Body.Text + " " + issue.Text } : issue;

			if (FromHeader == null || LocalVerification == null)
				return new SignatureFinding (SignatureMark.Warning, "Valid signature. The signing key was not verified for the From address.");

			return new SignatureFinding (SignatureMark.Passed, "Valid signature from a verified key.");
		}

		/// <summary>
		/// Gets the most serious finding across all signers, or no banner for unsigned mail.
		/// A passing banner requires every signature, From-address match and local key decision to pass.
		/// </summary>
		internal static SignatureFinding? Banner (IReadOnlyList<ReaderSignature> signatures)
		{
			var finding = signatures.Select (signature => signature.BannerFinding ()).MaxBy (item => item.Mark);

			if (finding == null)
				return null;

			if (signatures.Count == 1)
				return finding with { Text = "OpenPGP: " + finding.Text };

			if (finding.Mark == SignatureMark.Passed)
				return finding with { Text = $"OpenPGP: All {signatures.Count} signatures are valid and use verified keys." };

			return finding with { Text = $"OpenPGP ({signatures.Count} signatures): {finding.Text}" };
		}
	}

	/// <summary>
	/// Describes signatures on a complete top-level PGP/MIME body without authenticating outer message headers.
	/// </summary>
	internal static class IncomingOpenPgpSignature
	{
		static readonly ReaderSignature Malformed = new ReaderSignature (SignatureMark.Warning, "Cannot verify: malformed or unsupported OpenPGP signature.");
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

		static ReaderSignature Describe (IDigitalSignature signature, PgpSignature packet, Dictionary<PgpPublicKeyRing, KeyVerification> keys, MailboxAddress? from)
		{
			var hashed = packet.GetHashedSubPackets ();

			if (packet.SignatureType is not (PgpSignature.BinaryDocument or PgpSignature.CanonicalTextDocument) ||
				hashed?.GetCriticalTags ().Any (tag => tag is not (SignatureSubpacketTag.CreationTime or SignatureSubpacketTag.ExpireTime or
					SignatureSubpacketTag.IssuerKeyId or SignatureSubpacketTag.IssuerFingerprint)) == true)
				return Malformed;

			if (signature.SignerCertificate is not OpenPgpDigitalCertificate cert)
				return new ReaderSignature (SignatureMark.Warning, $"Unknown signer: no unambiguous local public key for {packet.KeyId:X16}.");

			if (!signature.Verify ())
				return new ReaderSignature (SignatureMark.Failed, "Bad signature: the signed body did not verify.");

			var ring = cert.KeyRing;
			var primary = ring.GetPublicKey ();
			var key = cert.PublicKey;

			if (!BoundSigningKey (primary, key))
				return new ReaderSignature (SignatureMark.Warning, "The signing subkey is not authenticated by the primary key.");

			string fingerprint = Convert.ToHexString (primary.GetFingerprint ());

			if (primary.HasRevocation () || key.HasRevocation ())
				return new ReaderSignature (SignatureMark.Failed, "The signing certificate has been revoked.", fingerprint);

			if (Expired (primary.CreationTime, ring.GetValidSeconds (primary)) || Expired (key.CreationTime, ring.GetValidSeconds (key)))
				return new ReaderSignature (SignatureMark.Warning, "The signing certificate has expired.", fingerprint);

			if (Expired (packet.CreationTime, hashed?.GetSignatureExpirationTime () ?? 0))
				return new ReaderSignature (SignatureMark.Warning, "The signature has expired.", fingerprint);

			if (packet.CreationTime < key.CreationTime || packet.CreationTime > DateTime.UtcNow)
				return new ReaderSignature (SignatureMark.Warning, "The signature has an invalid creation time.", fingerprint);

			if (signature.DigestAlgorithm is not (DigestAlgorithm.Sha256 or DigestAlgorithm.Sha384 or DigestAlgorithm.Sha512 or DigestAlgorithm.Sha224))
				return new ReaderSignature (SignatureMark.Warning, "The signature uses a weak or unsupported digest.", fingerprint);

			var body = new SignatureFinding (SignatureMark.Passed, "Valid signature.");

			if (from == null)
				return new ReaderSignature (body, fingerprint, new SignatureFinding (SignatureMark.Warning, "There is no single From address to check."));

			// A user ID advertises an address; it does not establish a local verification decision.
			bool listsAddress = primary.GetUserIds ().Any (id => MailboxAddress.TryParse (id, out var mailbox) &&
				mailbox.LocalPart == from.LocalPart && string.Equals (mailbox.Domain, from.Domain, StringComparison.OrdinalIgnoreCase));
			var address = listsAddress ? new SignatureFinding (SignatureMark.Passed, $"The signing key matches {from.Address} in the From header.") :
				new SignatureFinding (SignatureMark.Warning, $"The From address is not listed on this key: {from.Address}");
			var verification = keys[ring] switch {
				KeyVerification.Verified => new SignatureFinding (SignatureMark.Passed, "Key verified for this address in your profile."),
				KeyVerification.Distrusted => new SignatureFinding (SignatureMark.Failed, "Key distrusted for this address in your profile."),
				_ => new SignatureFinding (SignatureMark.Warning, "Key not verified for this address in your profile.")
			};

			return new ReaderSignature (body, fingerprint, address, verification);
		}

		/// <summary>
		/// Checks a complete PGP/MIME body using only the profile's public certificates and local mailbox decisions.
		/// </summary>
		/// <remarks>
		/// Nested signed entities do not cover unsigned siblings. A malformed wrapper, unavailable key store, or
		/// failed signature check yields a status rather than preventing display of the original message body.
		/// </remarks>
		/// <returns>Per-signature findings, or an empty list for a body without a top-level PGP/MIME signature.</returns>
		internal static IReadOnlyList<ReaderSignature> Check (MimeMessage message, OpenPgpKeyStore store, CancellationToken cancellationToken = default)
		{
			if (message.Body is not MultipartSigned signed)
				return [];

			var protocol = signed.ContentType.Parameters["protocol"]?.Trim ();
			bool signaturePart = signed.Count >= 2 && IsSignatureType (signed[1].ContentType.MimeType);

			if (!IsSignatureType (protocol) && !signaturePart)
				return [];

			if (!IsSignatureType (protocol) || !signaturePart || signed.Count != 2 || signed[1] is not MimePart part)
				return [Malformed];

			try {
				cancellationToken.ThrowIfCancellationRequested ();

				var packets = ReadSignatures (part, cancellationToken);

				if (packets == null)
					return [Malformed];

				var from = SingleFrom (message);
				var keys = store.ReadVerificationKeys (from, cancellationToken);
				using var context = new OfflineOpenPgpContext (keys.Keys);
				var signatures = signed.Verify (context, cancellationToken);

				if (signatures.Count != packets.Count)
					return [Malformed];

				var results = new ReaderSignature[signatures.Count];

				for (int i = 0; i < signatures.Count; i++) {
					cancellationToken.ThrowIfCancellationRequested ();
					results[i] = Describe (signatures[i], packets[i], keys, from);
				}

				return results;
			} catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) {
				return [new ReaderSignature (SignatureMark.Warning, "Cannot verify the OpenPGP signature with the local public keys.")];
			}
		}
	}
}
