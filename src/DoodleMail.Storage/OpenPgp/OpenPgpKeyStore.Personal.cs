// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MimeKit;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace DoodleMail.Storage {
	public sealed partial class OpenPgpKeyStore
	{
		static string ValidateAccountMailbox (Guid accountId, string mailbox)
		{
			if (accountId == Guid.Empty)
				throw new ArgumentException ("Select an account.", nameof (accountId));

			ArgumentException.ThrowIfNullOrWhiteSpace (mailbox);

			if (mailbox.Any (char.IsControl) || !MailboxAddress.TryParse (mailbox, out var address) ||
				address.Address != mailbox || address.Domain.Length == 0 || address.LocalPart.Length == 0)
				throw new ArgumentException ("Specify one complete email address without a display name.", nameof (mailbox));

			return CanonicalizeMailbox (address);
		}

		static byte[] EncodePassphrase (char[] passphrase)
		{
			ArgumentNullException.ThrowIfNull (passphrase);

			if (passphrase.Length == 0)
				throw new ArgumentException ("A key passphrase is required.", nameof (passphrase));

			return new UTF8Encoding (false, true).GetBytes (passphrase);
		}

		/// <summary>
		/// Generates a 3072-bit RSA signing/certifying primary and a separate RSA encryption subkey,
		/// stores the protected ring, marks the new fingerprint verified for this mailbox, and selects it for this account.
		/// </summary>
		/// <remarks>
		/// The caller owns and clears the passphrase. The protector borrows the passphrase-encrypted binary
		/// key ring for this call and transfers ownership of its returned buffer to the store. Neither
		/// buffer may be retained by the protector. The passphrase is not stored.
		/// </remarks>
		/// <param name="accountId">Nonempty identifier of the account selecting this key.</param>
		/// <param name="name">Personal display name for the self-certified user ID.</param>
		/// <param name="mailbox">Single bare account email address.</param>
		/// <param name="passphrase">Nonempty OpenPGP key passphrase, encoded as UTF-8.</param>
		/// <param name="expiresUtc">Future UTC expiration of both keys, or null for no expiration.</param>
		/// <param name="protect">Applies the caller's local storage protection.</param>
		/// <returns>The full uppercase hexadecimal primary fingerprint.</returns>
		/// <exception cref="ArgumentNullException">
		/// The name, mailbox, passphrase or protection callback is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The account ID or passphrase is empty, the mailbox is not a complete bare address, or
		/// the display name is blank or contains control characters or angle brackets.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The supplied expiration is not a future UTC instant or the lifetime in whole seconds
		/// cannot be represented as a positive 32-bit unsigned integer.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The certificate does not currently certify the mailbox or the protector returned no data.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// A personal key with the generated fingerprint is already stored.
		/// </exception>
		public string GeneratePersonalKey (Guid accountId, string name, string mailbox, char[] passphrase, DateTime? expiresUtc, Func<byte[], byte[]> protect)
		{
			var canonical = ValidateAccountMailbox (accountId, mailbox);

			ArgumentNullException.ThrowIfNull (protect);
			ArgumentException.ThrowIfNullOrWhiteSpace (name);

			if (name.Any (char.IsControl) || name.IndexOfAny (['<', '>']) >= 0)
				throw new ArgumentException ("Specify a display name without controls or address brackets.", nameof (name));

			var id = new MailboxAddress (name.Trim (), canonical).ToString (false);
			var now = DateTimeOffset.UtcNow;
			var created = DateTimeOffset.FromUnixTimeSeconds (now.ToUnixTimeSeconds ()).UtcDateTime;
			var certification = new PgpSignatureSubpacketGenerator ();
			var binding = new PgpSignatureSubpacketGenerator ();

			if (expiresUtc.HasValue) {
				var expiry = expiresUtc.Value;
				var seconds = (long) (expiry - created).TotalSeconds;

				if (expiry.Kind != DateTimeKind.Utc || expiry <= now.UtcDateTime || seconds is < 1 or > uint.MaxValue)
					throw new ArgumentOutOfRangeException (nameof (expiresUtc), "Specify a future UTC expiration within the OpenPGP range.");

				certification.SetKeyExpirationTime (false, seconds);
				binding.SetKeyExpirationTime (false, seconds);
			}

			var password = EncodePassphrase (passphrase);

			try {
				var random = new SecureRandom ();
				var rsa = new RsaKeyPairGenerator ();
				rsa.Init (new RsaKeyGenerationParameters (BigInteger.ValueOf (65537), random, 3072, 128));
				var primary = new PgpKeyPair (PublicKeyAlgorithmTag.RsaGeneral, rsa.GenerateKeyPair (), created);
				var encryption = new PgpKeyPair (PublicKeyAlgorithmTag.RsaGeneral, rsa.GenerateKeyPair (), created);

				certification.SetSignatureCreationTime (false, created);
				certification.SetIssuerFingerprint (false, primary.PublicKey);
				certification.SetKeyFlags (false, PgpKeyFlags.CanCertify | PgpKeyFlags.CanSign);
				certification.SetFeature (false, Org.BouncyCastle.Bcpg.Sig.Features.FEATURE_MODIFICATION_DETECTION);
				certification.SetPreferredHashAlgorithms (false, [(int) HashAlgorithmTag.Sha256, (int) HashAlgorithmTag.Sha512]);
				certification.SetPreferredSymmetricAlgorithms (false, [(int) SymmetricKeyAlgorithmTag.Aes256, (int) SymmetricKeyAlgorithmTag.Aes128]);
				binding.SetSignatureCreationTime (false, created);
				binding.SetIssuerFingerprint (false, primary.PublicKey);
				binding.SetKeyFlags (false, PgpKeyFlags.CanEncryptCommunications | PgpKeyFlags.CanEncryptStorage);

				var generator = new PgpKeyRingGenerator (PgpSignature.PositiveCertification, primary, id,
					SymmetricKeyAlgorithmTag.Aes256, HashAlgorithmTag.Sha256, password, true, certification.Generate (), null, random);

				generator.AddSubKey (encryption, binding.Generate (), null, HashAlgorithmTag.Sha256);

				return SavePersonalKey (accountId, canonical, generator.GenerateSecretKeyRing (), generator.GeneratePublicKeyRing (), protect, generatedLocally: true);
			} finally {
				CryptographicOperations.ZeroMemory (password);
			}
		}

		static PgpSecretKeyRing ReadProtectedRing (byte[] encoded)
		{
			int start = 0, end = encoded.Length;

			while (start < end && IsWhitespace (encoded[start]))
				start++;

			if (start == end)
				throw new InvalidDataException ("The private key file is empty.");

			if ((encoded[start] & 0x80) == 0) {
				while (end > start && IsWhitespace (encoded[end - 1]))
					end--;

				var block = encoded.AsSpan (start, end - start);
				var header = "-----BEGIN PGP PRIVATE KEY BLOCK-----"u8;
				var footer = "-----END PGP PRIVATE KEY BLOCK-----"u8;

				if (block.Length <= header.Length + footer.Length || !block.StartsWith (header) || !block.EndsWith (footer) ||
					block[header.Length..^footer.Length].IndexOf ("\n-----"u8) >= 0 || block[header.Length..^footer.Length].IndexOf ("\r-----"u8) >= 0 ||
					block[header.Length] is not (10 or 13) || block[^(footer.Length + 1)] is not (10 or 13))
					throw new InvalidDataException ("Select one complete armored private key block or a binary secret key ring.");
			}

			using var input = new MemoryStream (encoded, start, end - start, false);
			using var decoded = PgpUtilities.GetDecoderStream (input);
			using var packets = new BcpgInputStream (decoded);

			if (packets.NextPacketTag () != PacketTag.SecretKey)
				throw new InvalidDataException ("A complete OpenPGP secret key ring is required.");

			var ring = new PgpSecretKeyRing (packets);

			if ((int) packets.NextPacketTag () >= 0 || !ring.GetSecretKey ().IsMasterKey)
				throw new InvalidDataException ("Select exactly one OpenPGP secret key ring.");

			foreach (var secret in ring.GetSecretKeys ()) {
				if (secret.IsPrivateKeyEmpty || secret.S2k?.Type == S2k.GnuDummyS2K)
					throw new InvalidDataException ("The key ring contains a stub instead of private key material.");

				if (secret.S2kUsage == 0 || secret.KeyEncryptionAlgorithm == SymmetricKeyAlgorithmTag.Null)
					throw new InvalidDataException ("All private keys must already be passphrase-protected.");
			}

			return ring;
		}

		static PgpPublicKeyRing PublicCertificate (PgpSecretKeyRing ring)
		{
			var keys = ring.GetSecretKeys ().Select (secret => secret.PublicKey).Concat (ring.GetExtraPublicKeys ());

			return new PgpPublicKeyRing (Transferable (keys));
		}

		static bool IsCurrentCertification (PgpPublicKey primary, string id, DateTime now, bool signing = false)
		{
			PgpSignature? latest = null;

			foreach (var signature in primary.GetSignaturesForId (id)) {
				if ((signature.KeyId != 0 && signature.KeyId != primary.KeyId) ||
					(!signature.IsCertification () && signature.SignatureType != PgpSignature.CertificationRevocation))
					continue;

				signature.InitVerify (primary);

				if (!signature.VerifyCertification (id, primary))
					continue;

				if (signature.SignatureType == PgpSignature.CertificationRevocation)
					return false;

				if (signature.CreationTime <= now && (latest == null || latest.CreationTime <= signature.CreationTime))
					latest = signature;
			}

			if (latest == null)
				return false;

			var subpackets = latest.GetHashedSubPackets ();
			long lifetime = subpackets?.GetSignatureExpirationTime () ?? 0;
			long keyLifetime = subpackets?.GetKeyExpirationTime () ?? 0;

			if (signing && subpackets?.HasSubpacket (SignatureSubpacketTag.KeyFlags) == true && (subpackets.GetKeyFlags () & PgpKeyFlags.CanSign) == 0)
				return false;

			return (lifetime == 0 || latest.CreationTime.AddSeconds (lifetime) > now) &&
				(keyLifetime == 0 || primary.CreationTime.AddSeconds (keyLifetime) > now);
		}

		static void RequireUsableIdentity (PgpPublicKeyRing certificate, string mailbox)
		{
			var primary = certificate.GetPublicKey ();
			var now = DateTime.UtcNow;
			long seconds = certificate.GetValidSeconds (primary);

			if (primary.HasRevocation () || primary.CreationTime > now || (seconds != 0 && primary.CreationTime.AddSeconds (seconds) <= now))
				throw new InvalidDataException ("This primary key is revoked or outside its validity period.");

			if (!primary.GetUserIds ().Any (id => GetMailbox (id) == mailbox && IsCurrentCertification (primary, id, now)))
				throw new InvalidDataException ("The primary key does not certify the selected account's email address.");
		}

		static bool MatchesPublicKey (AsymmetricKeyParameter? secret, AsymmetricKeyParameter key)
		{
			// A valid passphrase checksum alone does not bind the encrypted MPIs to the public packet.
			return (secret, key) switch {
				(RsaPrivateCrtKeyParameters s, RsaKeyParameters p) =>
					s.P.Multiply (s.Q).Equals (p.Modulus) &&
					s.Exponent.Multiply (p.Exponent).Mod (s.P.Subtract (BigInteger.One)).Equals (BigInteger.One) &&
					s.Exponent.Multiply (p.Exponent).Mod (s.Q.Subtract (BigInteger.One)).Equals (BigInteger.One),
				(DsaPrivateKeyParameters s, DsaPublicKeyParameters p) => p.Parameters.G.ModPow (s.X, p.Parameters.P).Equals (p.Y),
				(ElGamalPrivateKeyParameters s, ElGamalPublicKeyParameters p) => p.Parameters.G.ModPow (s.X, p.Parameters.P).Equals (p.Y),
				(ECPrivateKeyParameters s, ECPublicKeyParameters p) => p.Parameters.G.Multiply (s.D).Equals (p.Q),
				(Ed25519PrivateKeyParameters s, Ed25519PublicKeyParameters p) => s.GeneratePublicKey ().GetEncoded ().AsSpan ().SequenceEqual (p.GetEncoded ()),
				(Ed448PrivateKeyParameters s, Ed448PublicKeyParameters p) => s.GeneratePublicKey ().GetEncoded ().AsSpan ().SequenceEqual (p.GetEncoded ()),
				(X25519PrivateKeyParameters s, X25519PublicKeyParameters p) => s.GeneratePublicKey ().GetEncoded ().AsSpan ().SequenceEqual (p.GetEncoded ()),
				(X448PrivateKeyParameters s, X448PublicKeyParameters p) => s.GeneratePublicKey ().GetEncoded ().AsSpan ().SequenceEqual (p.GetEncoded ()),
				_ => false
			};
		}

		/// <summary>
		/// Imports one passphrase-protected secret key ring and selects it for an account whose mailbox
		/// has a current self-certification. Existing personal keys cannot be overwritten.
		/// </summary>
		/// <remarks>
		/// The caller owns and clears both input arrays. The protector borrows a separate binary ring
		/// and transfers ownership of its returned buffer; neither buffer may be retained. No passphrase
		/// or unlocked key is stored. Failure leaves the previous certificate and preference unchanged.
		/// </remarks>
		/// <param name="accountId">Nonempty identifier of the account selecting the key.</param>
		/// <param name="mailbox">Single bare account email address.</param>
		/// <param name="encoded">Binary ring or ASCII-armored private key block.</param>
		/// <param name="passphrase">UTF-8 passphrase for all private packets in the ring.</param>
		/// <param name="protect">Applies the caller's local storage protection.</param>
		/// <returns>The full uppercase hexadecimal primary fingerprint.</returns>
		/// <exception cref="ArgumentNullException">
		/// The mailbox, encoded ring, passphrase or protection callback is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The account ID or passphrase is empty or the mailbox is not a complete bare address.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The input is not a single protected ring with matching private keys and valid subkey bindings,
		/// the certificate does not currently certify the mailbox, or the protector returned no data.
		/// </exception>
		/// <exception cref="PgpException">
		/// A private key could not be extracted with the supplied passphrase.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The store already contains a personal key with this primary fingerprint.
		/// </exception>
		public string ImportPersonalKey (Guid accountId, string mailbox, byte[] encoded, char[] passphrase, Func<byte[], byte[]> protect)
		{
			var canonical = ValidateAccountMailbox (accountId, mailbox);

			ArgumentNullException.ThrowIfNull (encoded);
			ArgumentNullException.ThrowIfNull (protect);

			var ring = ReadProtectedRing (encoded);
			var primary = ring.GetPublicKey ();
			var password = EncodePassphrase (passphrase);

			try {
				foreach (var secret in ring.GetSecretKeys ()) {
					if (!MatchesPublicKey (secret.ExtractPrivateKeyRaw (password)?.Key, secret.PublicKey.GetKey ()))
						throw new InvalidDataException ("The key ring lacks matching supported private key material.");

					if (secret.IsMasterKey)
						continue;

					if (!secret.PublicKey.GetSignaturesOfType (PgpSignature.SubkeyBinding).Any (sig => {
						sig.InitVerify (primary);
						return sig.VerifyCertification (primary, secret.PublicKey);
					}))
						throw new InvalidDataException ("The private subkey has no valid primary key binding.");
				}
			} finally {
				CryptographicOperations.ZeroMemory (password);
			}

			return SavePersonalKey (accountId, canonical, ring, PublicCertificate (ring), protect, generatedLocally: false);
		}

		string SavePersonalKey (Guid accountId, string mailbox, PgpSecretKeyRing ring, PgpPublicKeyRing certificate, Func<byte[], byte[]> protect, bool generatedLocally)
		{
			var fingerprint = Convert.ToHexString (ring.GetPublicKey ().GetFingerprint ());

			RequireUsableIdentity (certificate, mailbox);

			var binary = ring.GetEncoded ();
			byte[]? wrapped = null;

			try {
				wrapped = protect (binary);

				if (wrapped is not { Length: > 0 })
					throw new InvalidDataException ("Local key protection returned no data.");

				using var db = Open ();
				using var transaction = db.BeginTransaction ();
				using var cmd = db.CreateCommand ();

				cmd.Transaction = transaction;

				var merged = MergeCertificate (cmd, fingerprint, certificate);

				RequireUsableIdentity (merged, mailbox);

				cmd.CommandText = "INSERT INTO personal_keys VALUES ($fp,$ring) ON CONFLICT(fingerprint) DO NOTHING";
				cmd.Parameters.AddWithValue ("$ring", wrapped);

				if (cmd.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("This personal key already exists and will not be overwritten.");

				if (generatedLocally)
					WriteVerification (cmd, fingerprint, mailbox, KeyVerification.Verified);

				SelectPreferred (cmd, accountId, fingerprint);
				transaction.Commit ();

				return fingerprint;
			} finally {
				CryptographicOperations.ZeroMemory (binary);
				if (wrapped != null)
					CryptographicOperations.ZeroMemory (wrapped);
			}
		}

		static void SelectPreferred (SqliteCommand cmd, Guid accountId, string fingerprint)
		{
			cmd.Parameters.Clear ();
			cmd.CommandText = """
				INSERT INTO preferred_keys VALUES ($account,$fp)
				ON CONFLICT(account_id) DO UPDATE SET fingerprint=excluded.fingerprint
				""";
			cmd.Parameters.AddWithValue ("$account", accountId);
			cmd.Parameters.AddWithValue ("$fp", fingerprint);
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Selects an existing personal key for an account without reimporting it or unlocking it.
		/// </summary>
		/// <remarks>
		/// The current merged certificate must be unrevoked, unexpired, and self-certify the selected
		/// mailbox. Selecting a key neither verifies its identity for others nor proves mailbox ownership.
		/// </remarks>
		/// <param name="accountId">Nonempty identifier of the account selecting the key.</param>
		/// <param name="mailbox">Single bare account email address.</param>
		/// <param name="fingerprint">Full primary fingerprint from the store.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="mailbox"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The account ID is empty or the mailbox is not a complete bare address.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// No stored personal key has this fingerprint, even if a public certificate exists.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The primary is revoked, outside its validity period or missing a current self-certification for the mailbox.
		/// </exception>
		public void SetPreferredFingerprint (Guid accountId, string mailbox, string fingerprint)
		{
			var canonical = ValidateAccountMailbox (accountId, mailbox);
			using var db = Open ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "SELECT packets FROM certificates JOIN personal_keys USING(fingerprint) WHERE fingerprint=$fp";
			cmd.Parameters.AddWithValue ("$fp", fingerprint);

			var data = cmd.ExecuteScalar () as byte[] ?? throw new KeyNotFoundException ("The selected personal key was not found.");

			RequireUsableIdentity (new PgpPublicKeyRing (data), canonical);
			SelectPreferred (cmd, accountId, fingerprint);

			transaction.Commit ();
		}

		/// <summary>
		/// Looks up the last personal key selected for an account without unlocking the key ring.
		/// </summary>
		/// <remarks>
		/// This reads the saved preference only. The certificate or its mailbox binding may have
		/// expired since selection, so the fingerprint alone does not establish current usability.
		/// </remarks>
		/// <param name="accountId">The account identifier.</param>
		/// <returns>The selected primary fingerprint, or null when no key has been selected.</returns>
		public string? GetPreferredFingerprint (Guid accountId)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT fingerprint FROM preferred_keys WHERE account_id=$account";
			cmd.Parameters.AddWithValue ("$account", accountId);

			return cmd.ExecuteScalar () as string;
		}

		/// <summary>
		/// Gets the passphrase-protected signing primary for the account and fingerprint confirmed by the sender.
		/// </summary>
		/// <remarks>
		/// Checks the current merged public certificate and mailbox decision before unwrapping any secret
		/// material. The returned key still requires its OpenPGP passphrase; it is not cached by the store.
		/// </remarks>
		/// <param name="accountId">Account selected in the composer.</param>
		/// <param name="mailbox">Sender address whose self-certification must still be valid.</param>
		/// <param name="fingerprint">Preferred primary fingerprint displayed in the unlock prompt.</param>
		/// <param name="unprotect">Removes local storage protection, transferring the returned byte array to the store.</param>
		/// <returns>The matching passphrase-protected primary with current public metadata.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="mailbox"/> or <paramref name="unprotect"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The account ID is empty or the mailbox is not a complete bare address.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The preferred personal key is missing or no longer matches the confirmed fingerprint.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The identity is distrusted or not currently authorized to sign, or the unwrapped ring
		/// does not contain the matching passphrase-protected signing primary.
		/// </exception>
		public PgpSecretKey GetPersonalSigningKey (Guid accountId, string mailbox, string fingerprint, Func<byte[], byte[]> unprotect)
		{
			var canonical = ValidateAccountMailbox (accountId, mailbox);
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			ArgumentNullException.ThrowIfNull (unprotect);
			cmd.CommandText = """
				SELECT packets,protected_ring,decision FROM preferred_keys
				JOIN certificates USING(fingerprint) JOIN personal_keys USING(fingerprint)
				LEFT JOIN verification ON verification.fingerprint=certificates.fingerprint AND mailbox=$mailbox
				WHERE account_id=$account AND certificates.fingerprint=$fp
				""";
			cmd.Parameters.AddWithValue ("$account", accountId);
			cmd.Parameters.AddWithValue ("$fp", fingerprint);
			cmd.Parameters.AddWithValue ("$mailbox", canonical);

			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new KeyNotFoundException ("The account's preferred OpenPGP key is missing or has changed.");

			if (!reader.IsDBNull (2) && reader.GetInt32 (2) == (int) KeyVerification.Distrusted)
				throw new InvalidDataException ("The signing key is distrusted for this address.");

			var certificate = new PgpPublicKeyRing ((byte[]) reader[0]);
			var primary = certificate.GetPublicKey ();

			RequireUsableIdentity (certificate, canonical);

			if (Convert.ToHexString (primary.GetFingerprint ()) != fingerprint ||
				!primary.GetUserIds ().Any (id => GetMailbox (id) == canonical && IsCurrentCertification (primary, id, DateTime.UtcNow, signing: true)))
				throw new InvalidDataException ("The preferred primary key is not authorized to sign for this address.");

			var wrapped = (byte[]) reader[1];
			byte[]? binary = null;

			try {
				binary = unprotect (wrapped);

				var secret = ReadProtectedRing (binary).GetSecretKey ();

				if (!secret.IsSigningKey || !secret.PublicKey.GetFingerprint ().AsSpan ().SequenceEqual (primary.GetFingerprint ()))
					throw new InvalidDataException ("The preferred key does not have a matching signing primary.");

				return PgpSecretKey.ReplacePublicKey (secret, primary);
			} finally {
				CryptographicOperations.ZeroMemory (wrapped);

				if (binary != null)
					CryptographicOperations.ZeroMemory (binary);
			}
		}

		/// <summary>
		/// Reads a passphrase-protected personal ring for decryption, including its historical subkeys.
		/// </summary>
		/// <remarks>
		/// Expiration and revocation constrain new encryption, not recovery of previously encrypted drafts.
		/// The callback returns an owned buffer that is cleared immediately after parsing.
		/// </remarks>
		/// <param name="fingerprint">The full primary fingerprint of the personal key, which need not be the current preference.</param>
		/// <param name="unprotect">Removes profile protection while preserving OpenPGP passphrase protection.</param>
		/// <returns>The stored secret key ring, still requiring its passphrase to use the private material.</returns>
		/// <exception cref="KeyNotFoundException">
		/// No stored personal key has the requested fingerprint.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The unwrapped data is not a single protected secret key ring or its primary fingerprint differs from the requested one.
		/// </exception>
		public PgpSecretKeyRing ReadPersonalKeyRing (string fingerprint, Func<byte[], byte[]> unprotect)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT protected_ring FROM personal_keys WHERE fingerprint=$fp";
			cmd.Parameters.AddWithValue ("$fp", fingerprint);

			var wrapped = cmd.ExecuteScalar () as byte[] ?? throw new KeyNotFoundException ("The personal decryption key was not found.");
			byte[]? binary = null;

			try {
				binary = unprotect (wrapped);

				var ring = ReadProtectedRing (binary);

				if (Convert.ToHexString (ring.GetPublicKey ().GetFingerprint ()) != fingerprint)
					throw new InvalidDataException ("The personal key does not match the selected fingerprint.");

				return ring;
			} finally {
				CryptographicOperations.ZeroMemory (wrapped);

				if (binary != null)
					CryptographicOperations.ZeroMemory (binary);
			}
		}

		/// <summary>
		/// Exports a portable, ASCII-armored private key block without removing OpenPGP passphrase protection.
		/// </summary>
		/// <remarks>
		/// The callback borrows the locally protected bytes and transfers ownership of its returned binary
		/// ring to the store. Both buffers are cleared after use. The caller owns and clears the backup.
		/// No passphrase is needed; revocations and other public certificate updates are included.
		/// </remarks>
		/// <param name="fingerprint">Full primary fingerprint from the store.</param>
		/// <param name="unprotect">Removes only the caller's local storage protection.</param>
		/// <returns>Passphrase-protected transferable secret key bytes in OpenPGP ASCII armor.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="unprotect"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The selected personal key and its public certificate could not be found together.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The callback returned no usable protected ring, or the secret ring or current certificate
		/// does not match the requested fingerprint.
		/// </exception>
		public byte[] BackupPersonalKey (string fingerprint, Func<byte[], byte[]> unprotect)
		{
			ArgumentNullException.ThrowIfNull (unprotect);

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT protected_ring,packets FROM personal_keys JOIN certificates USING(fingerprint) WHERE fingerprint=$fp";
			cmd.Parameters.AddWithValue ("$fp", fingerprint);

			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new KeyNotFoundException ("The selected personal key was not found.");

			var wrapped = (byte[]) reader[0];
			byte[]? binary = null;
			using var output = new MemoryStream ();

			try {
				binary = unprotect (wrapped) ?? throw new InvalidDataException ("Local key protection returned no data.");

				var secret = ReadProtectedRing (binary);
				var certificate = new PgpPublicKeyRing ((byte[]) reader[1]);

				if (Convert.ToHexString (secret.GetPublicKey ().GetFingerprint ()) != fingerprint ||
					Convert.ToHexString (certificate.GetPublicKey ().GetFingerprint ()) != fingerprint)
					throw new InvalidDataException ("The stored key does not match the requested fingerprint.");

				var merged = PgpPublicKeyRing.Join (PublicCertificate (secret), certificate);

				using (var armor = new ArmoredOutputStream (output)) {
					foreach (var key in merged.GetPublicKeys ()) {
						var privateKey = secret.GetSecretKey (key.GetFingerprint ());

						if (privateKey == null)
							key.Encode (armor, true);
						else
							PgpSecretKey.ReplacePublicKey (privateKey, key).Encode (armor);
					}
				}

				return output.ToArray ();
			} finally {
				CryptographicOperations.ZeroMemory (wrapped);

				if (binary != null)
					CryptographicOperations.ZeroMemory (binary);

				CryptographicOperations.ZeroMemory (output.GetBuffer ());
			}
		}
	}
}
