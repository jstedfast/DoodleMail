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
		/// Gets whether only the displayed inline block was checked, not attachments or alternative representations.
		/// </summary>
		internal bool Inline { get; init; }

		/// <summary>
		/// Gets whether the same plain-text part also contains text outside the signature.
		/// </summary>
		internal bool HasUnsignedText { get; init; }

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
		internal string Summary => (HasUnsignedText ? "Additional text is unsigned. " : Inline ? "Inline text only. " : "") +
			string.Join (" ", new[] { Body.Text, FromHeader?.Text, LocalVerification?.Text, PrimaryFingerprint }.Where (text => text != null));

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

			var scope = signatures.Any (s => s.Inline) ? "OpenPGP (inline text only)" : "OpenPGP";

			if (signatures.Any (s => s.HasUnsignedText))
				return new SignatureFinding (finding.Mark == SignatureMark.Failed ? SignatureMark.Failed : SignatureMark.Warning,
					$"{scope}: {finding.Text} Additional text is unsigned.");

			if (signatures.Count == 1)
				return finding with { Text = scope + ": " + finding.Text };

			if (finding.Mark == SignatureMark.Passed)
				return finding with { Text = $"{scope}: All {signatures.Count} signatures are valid and use verified keys." };

			return finding with { Text = $"{scope} ({signatures.Count} signatures): {finding.Text}" };
		}
	}

	/// <summary>
	/// Checks PGP/MIME bodies and inline text against local keys without authenticating outer message headers.
	/// </summary>
	internal static class IncomingOpenPgpSignature
	{
		static readonly ReaderSignature Malformed = new ReaderSignature (SignatureMark.Warning, "Cannot verify: malformed or unsupported OpenPGP signature.");
		const int MaxSignatureBytes = 256 * 1024;
		const int MaxSignatures = 8;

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

		static int DetachedSignatureCount (Stream stream, CancellationToken token)
		{
			// MultipartSigned.Verify does not bound decompression or the number of detached signatures.
			using var decoded = new ArmoredInputStream (stream);
			var obj = new PgpObjectFactory (decoded).NextPgpObject ();

			if (obj is PgpCompressedData compressed) {
				using var uncompressed = compressed.GetDataStream (MaxSignatureBytes);

				token.ThrowIfCancellationRequested ();
				obj = new PgpObjectFactory (uncompressed).NextPgpObject ();
			}

			return obj is PgpSignatureList signatures ? signatures.Count : 0;
		}

		static ReaderSignature Describe (IDigitalSignature signature, OfflineOpenPgpContext context)
		{
			var from = context.From;

			if (signature is not OpenPgpDigitalSignature pgp || pgp.SignatureType is not (PgpSignature.BinaryDocument or PgpSignature.CanonicalTextDocument) ||
				pgp.CriticalHashedSubpacketTags.Any (tag => tag is not (SignatureSubpacketTag.CreationTime or SignatureSubpacketTag.ExpireTime or
					SignatureSubpacketTag.IssuerKeyId or SignatureSubpacketTag.IssuerFingerprint)))
				return Malformed;

			if (signature.SignerCertificate is not OpenPgpDigitalCertificate cert)
				return new ReaderSignature (SignatureMark.Warning, pgp.IssuerKeyId is long id
					? $"Unknown signer: no unambiguous local public key for {id:X16}." : "Unknown signer: no issuer key ID.");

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

			if (Expired (pgp.CreationDate, pgp.SignatureExpirationTime ?? 0))
				return new ReaderSignature (SignatureMark.Warning, "The signature has expired.", fingerprint);

			if (pgp.CreationDate < key.CreationTime || pgp.CreationDate > DateTime.UtcNow)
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
			var verification = context.VerificationKeys.GetValueOrDefault (ring) switch {
				KeyVerification.Verified => new SignatureFinding (SignatureMark.Passed, "Key verified for this address in your profile."),
				KeyVerification.Distrusted => new SignatureFinding (SignatureMark.Failed, "Key distrusted for this address in your profile."),
				_ => new SignatureFinding (SignatureMark.Warning, "Key not verified for this address in your profile.")
			};

			return new ReaderSignature (body, fingerprint, address, verification);
		}

		/// <summary>
		/// Checks the signatures of one payload using the same local key and mailbox decisions as the operation that extracted it.
		/// </summary>
		internal static IReadOnlyList<ReaderSignature> CheckSignatures (DigitalSignatureCollection? signatures, OfflineOpenPgpContext context, CancellationToken token)
		{
			token.ThrowIfCancellationRequested ();

			if (signatures == null)
				return [];

			if (signatures.Count is 0 or > MaxSignatures)
				return [Malformed];

			var results = new ReaderSignature[signatures.Count];

			for (int i = 0; i < signatures.Count; i++) {
				token.ThrowIfCancellationRequested ();

				try {
					results[i] = Describe (signatures[i], context);
				} catch (Exception ex) when (ex is FormatException or IOException or InvalidDataException or ArgumentException or
					PgpException or DigitalSignatureVerifyException or NotSupportedException or InvalidOperationException or ArithmeticException) {
					results[i] = Malformed;
				}
			}

			return results;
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

				if (part.Content?.Stream is not { Length: <= MaxSignatureBytes })
					return [Malformed];

				using var signature = part.Content.Open ();
				int count = DetachedSignatureCount (signature, cancellationToken);

				if (count is 0 or > MaxSignatures)
					return [Malformed];

				using var context = OfflineOpenPgpContext.ForReading (message, store, cancellationToken);
				var signatures = signed.Verify (context, cancellationToken);

				return signatures.Count == count ? CheckSignatures (signatures, context, cancellationToken) : [Malformed];
			} catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) {
				return [new ReaderSignature (SignatureMark.Warning, "Cannot verify the OpenPGP signature with the local public keys.")];
			}
		}
	}
}
