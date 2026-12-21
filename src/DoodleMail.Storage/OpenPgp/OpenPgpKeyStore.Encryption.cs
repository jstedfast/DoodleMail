// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Storage {
	/// <summary>
	/// A mailbox's selected public encryption key and the evidence available for that selection.
	/// </summary>
	/// <remarks>
	/// The fingerprint identifies the certificate even when encryption uses a subkey. A sender's
	/// Autocrypt preference and the profile's verification decision are independent.
	/// </remarks>
	/// <param name="Key">The encryption-capable primary or its authenticated encryption subkey.</param>
	/// <param name="Fingerprint">Full uppercase hexadecimal fingerprint of the primary, not the subkey.</param>
	/// <param name="Verified">Whether the profile verified this exact mailbox and primary fingerprint.</param>
	/// <param name="PrefersEncryption">Whether this account has a current mutual direct advertisement for the selected key.</param>
	public sealed record OpenPgpEncryptionKey (PgpPublicKey Key, string Fingerprint, bool Verified, bool PrefersEncryption);

	public sealed partial class OpenPgpKeyStore
	{
		static bool OutsideKeyLifetime (PgpPublicKeyRing ring, PgpPublicKey key, DateTime now)
		{
			var seconds = ring.GetValidSeconds (key);

			return key.CreationTime > now || key.HasRevocation () || (seconds != 0 && key.CreationTime.AddSeconds (seconds) <= now);
		}

		static bool AuthorizesUse (PgpSignature sig, PgpPublicKey key, DateTime now, out bool encryption)
		{
			var packets = sig.GetHashedSubPackets ();
			encryption = false;

			if (packets == null || !packets.HasSignatureCreationTime () || sig.CreationTime < key.CreationTime ||
				sig.HashAlgorithm is not (HashAlgorithmTag.Sha224 or HashAlgorithmTag.Sha256 or HashAlgorithmTag.Sha384 or HashAlgorithmTag.Sha512))
				return false;

			if (packets.GetCriticalTags ().Any (tag => tag is not (SignatureSubpacketTag.CreationTime or SignatureSubpacketTag.ExpireTime or
				SignatureSubpacketTag.KeyExpireTime or SignatureSubpacketTag.KeyFlags or SignatureSubpacketTag.IssuerFingerprint or SignatureSubpacketTag.IssuerKeyId)))
				return false;

			var lifetime = packets.GetSignatureExpirationTime ();
			var keyLifetime = packets.GetKeyExpirationTime ();

			encryption = !packets.HasSubpacket (SignatureSubpacketTag.KeyFlags) ||
				(packets.GetKeyFlags () & PgpKeyFlags.CanEncryptCommunications) != 0;

			return (lifetime == 0 || sig.CreationTime.AddSeconds (lifetime) > now) &&
				(keyLifetime == 0 || key.CreationTime.AddSeconds (keyLifetime) > now);
		}

		static bool HasAuthorization (IEnumerable<PgpSignature> signatures, PgpPublicKey primary, PgpPublicKey key, string? id, DateTime now, out bool encryption)
		{
			DateTime? latest = null;
			bool usable = false;
			encryption = false;

			foreach (var sig in signatures) {
				bool revocation = sig.SignatureType == PgpSignature.CertificationRevocation;

				if (id == null ? sig.SignatureType != PgpSignature.SubkeyBinding : !sig.IsCertification () && !revocation)
					continue;

				// A user ID can also carry certifications made with someone else's signing algorithm.
				if (sig.KeyAlgorithm != primary.Algorithm &&
					!(sig.KeyAlgorithm is PublicKeyAlgorithmTag.RsaGeneral or PublicKeyAlgorithmTag.RsaSign &&
					  primary.Algorithm is PublicKeyAlgorithmTag.RsaGeneral or PublicKeyAlgorithmTag.RsaSign))
					continue;

				if (!revocation && (sig.CreationTime > now || sig.CreationTime < latest))
					continue;

				sig.InitVerify (primary);

				if (!(id == null ? sig.VerifyCertification (primary, key) : sig.VerifyCertification (id, primary)))
					continue;

				if (revocation)
					return false;

				// Do not resurrect an older grant after a newer signature expires or withdraws its key flags.
				bool current = AuthorizesUse (sig, key, now, out bool canEncrypt);

				if (latest == sig.CreationTime) {
					usable &= current;
					encryption &= canEncrypt;
				} else {
					latest = sig.CreationTime;
					usable = current;
					encryption = canEncrypt;
				}
			}

			return usable;
		}

		static PgpPublicKey? SelectEncryptionKey (PgpPublicKeyRing ring, string mailbox, DateTime now,
			PgpPublicKey? advertised = null, PgpSecretKeyRing? personal = null)
		{
			var primary = ring.GetPublicKey ();
			bool certified = false, primaryCanEncrypt = false;

			foreach (var id in primary.GetUserIds ()) {
				if (GetMailbox (id) != mailbox || !HasAuthorization (primary.GetSignaturesForId (id), primary, primary, id, now, out var encryption))
					continue;

				certified = true;
				primaryCanEncrypt |= encryption;
			}

			// Direct-key signatures may impose certificate-wide restrictions that we do not interpret.
			if (!certified || OutsideKeyLifetime (ring, primary, now) || primary.GetSignaturesOfType (PgpSignature.DirectKey).Any ())
				return null;

			foreach (var key in ring.GetPublicKeys ().Where (k => k.IsEncryptionKey)
				.OrderByDescending (k => advertised != null && k.HasFingerprint (advertised.GetFingerprint ()))
				.ThenBy (k => k.IsMasterKey).ThenByDescending (k => k.CreationTime)
				.ThenBy (k => Convert.ToHexString (k.GetFingerprint ()), StringComparer.Ordinal)) {
				if (personal != null && personal.GetSecretKey (key.GetFingerprint ()) is not { IsPrivateKeyEmpty: false })
					continue;

				if (key.IsMasterKey) {
					if (primaryCanEncrypt)
						return key;
				} else if (!OutsideKeyLifetime (ring, key, now) &&
					HasAuthorization (key.GetSignatures (), primary, key, null, now, out var encryption) && encryption) {
					return key;
				}
			}

			return null;
		}

		/// <summary>
		/// Resolves a usable, unambiguous encryption certificate for a self-certified mailbox.
		/// </summary>
		/// <remarks>
		/// Direct Autocrypt advertisements supplement this account's candidates but never confer local
		/// verification or erase newer local revocations. A conflicting verified binding blocks automatic replacement.
		/// </remarks>
		/// <param name="mailbox">Mailbox to encrypt to.</param>
		/// <param name="requiredFingerprint">Optional full primary fingerprint; never falls back to another certificate.</param>
		/// <param name="accountId">Composing account, or null to consider only locally imported certificates.</param>
		/// <returns>The selected key, or null when no safe choice can be made.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="mailbox"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A stored certificate does not match its fingerprint or a stored Autocrypt key cannot be parsed.
		/// </exception>
		public OpenPgpEncryptionKey? ResolveEncryptionKey (MailboxAddress mailbox, string? requiredFingerprint = null, Guid? accountId = null)
		{
			return ResolveEncryptionKey (mailbox, out _, requiredFingerprint, accountId);
		}

		/// <summary>
		/// Resolves a recipient key and distinguishes an explicitly distrusted key from a missing key.
		/// </summary>
		/// <remarks>
		/// The account's direct advertisement can supplement an imported certificate, but cannot
		/// establish verification. Multiple usable candidates yield no selection, even if one is verified.
		/// </remarks>
		/// <param name="mailbox">Mailbox whose local verification decisions apply.</param>
		/// <param name="distrusted">True if a distrusted certificate was excluded and no alternative was selected, not for ambiguous selections.</param>
		/// <param name="requiredFingerprint">Optional full primary fingerprint to require.</param>
		/// <param name="accountId">Composing account for direct Autocrypt advertisements.</param>
		/// <returns>The usable key, or null when no safe choice can be made.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="mailbox"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A stored certificate does not match its fingerprint or a stored Autocrypt key cannot be parsed.
		/// </exception>
		public OpenPgpEncryptionKey? ResolveEncryptionKey (MailboxAddress mailbox, out bool distrusted, string? requiredFingerprint = null, Guid? accountId = null)
		{
			ArgumentNullException.ThrowIfNull (mailbox);
			distrusted = false;

			var canonical = CanonicalizeMailbox (mailbox);
			var now = DateTimeOffset.UtcNow;
			using var db = Open ();
			using var transaction = db.BeginTransaction (deferred: true);
			using var cmd = db.CreateCommand ();
			var peer = accountId.HasValue ? ReadAutocryptPeer (db, accountId.Value, mailbox, transaction) : null;
			var direct = peer?.DirectKey;
			var directFp = direct == null ? null : Convert.ToHexString (direct.PrimaryKey.GetFingerprint ());
			var directRing = direct?.IsUsableAt (now) == true ? new PgpPublicKeyRing (direct.KeyData.ToArray ()) : null;
			OpenPgpEncryptionKey? selected = null;
			string? verifiedFp = null;
			bool excludedDistrusted = false;

			cmd.Transaction = transaction;
			cmd.CommandText = """
				SELECT c.packets, c.fingerprint, COALESCE(v.decision,0)
				FROM certificates c LEFT JOIN verification v ON v.fingerprint=c.fingerprint AND v.mailbox=$mailbox
				WHERE $fp IS NULL OR c.fingerprint=$fp
				""";
			cmd.Parameters.AddWithValue ("$mailbox", canonical);
			cmd.Parameters.AddWithValue ("$fp", (object?) requiredFingerprint?.ToUpperInvariant () ?? DBNull.Value);

			using var reader = cmd.ExecuteReader ();
			while (reader.Read ()) {
				string fp = reader.GetString (1);
				var decision = (KeyVerification) reader.GetInt32 (2);
				bool verified = decision == KeyVerification.Verified;

				if (verified) {
					if (verifiedFp != null || (requiredFingerprint == null && directFp != null && directFp != fp))
						return null;

					verifiedFp = fp;
				}

				var ring = new PgpPublicKeyRing ((byte[]) reader[0]);
				if (Convert.ToHexString (ring.GetPublicKey ().GetFingerprint ()) != fp)
					throw new InvalidDataException ("Stored OpenPGP certificate does not match its fingerprint.");

				if (fp == directFp && directRing != null) {
					ring = PgpPublicKeyRing.Join (ring, directRing);
					directRing = null;
				}

				if (decision == KeyVerification.Distrusted) {
					excludedDistrusted = true;
					continue;
				}

				var key = SelectEncryptionKey (ring, canonical, now.UtcDateTime, fp == directFp ? direct!.EncryptionKey : null);
				if (key == null)
					continue;

				if (selected != null)
					return null;

				selected = new OpenPgpEncryptionKey (key, fp, verified, false);
			}

			if (directRing != null && (requiredFingerprint == null || string.Equals (directFp, requiredFingerprint, StringComparison.OrdinalIgnoreCase))) {
				var key = SelectEncryptionKey (directRing, canonical, now.UtcDateTime);
				if (key != null) {
					if (selected != null)
						return null;

					selected = new OpenPgpEncryptionKey (key, directFp!, false, false);
				}
			}

			if (selected == null) {
				distrusted = excludedDistrusted;
				return null;
			}
			if (verifiedFp != null && verifiedFp != selected.Fingerprint)
				return null;

			bool mutual = selected.Fingerprint == directFp && direct!.IsUsableAt (now) && selected.Key.HasFingerprint (direct.EncryptionKey.GetFingerprint ()) &&
				peer!.Preference == AutocryptPreference.Mutual && peer.LastSeen - peer.DirectTimestamp <= TimeSpan.FromDays (35);

			return selected with { PrefersEncryption = mutual };
		}

		/// <summary>
		/// Selects an encryption key whose protected private material is present in the sender's preferred ring.
		/// </summary>
		/// <remarks>
		/// Checks the current merged public certificate against the personal ring. The callback removes only
		/// profile protection and transfers ownership of its returned bytes. No OpenPGP passphrase is needed.
		/// </remarks>
		/// <param name="accountId">Sending account.</param>
		/// <param name="mailbox">Sending mailbox whose identity must still be certified.</param>
		/// <param name="requiredFingerprint">Full primary fingerprint of the selected personal key.</param>
		/// <param name="unprotect">Removes local storage protection without retaining its input or output.</param>
		/// <returns>A public key the sender can decrypt with, or null if no such preferred key is available.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="mailbox"/> or <paramref name="unprotect"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The account ID is empty or the mailbox does not contain a complete email address.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The unwrapped ring lacks protected private material, or the ring, certificate and requested
		/// primary fingerprint do not agree.
		/// </exception>
		public OpenPgpEncryptionKey? ResolvePersonalEncryptionKey (Guid accountId, MailboxAddress mailbox, string requiredFingerprint, Func<byte[], byte[]> unprotect)
		{
			ArgumentNullException.ThrowIfNull (mailbox);
			ArgumentNullException.ThrowIfNull (unprotect);

			var canonical = ValidateAccountMailbox (accountId, mailbox.Address);
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT packets,protected_ring,COALESCE(decision,0) FROM preferred_keys
				JOIN certificates USING(fingerprint) JOIN personal_keys USING(fingerprint)
				LEFT JOIN verification ON verification.fingerprint=certificates.fingerprint AND mailbox=$mailbox
				WHERE account_id=$account AND certificates.fingerprint=$fp
				""";
			cmd.Parameters.AddWithValue ("$account", accountId);
			cmd.Parameters.AddWithValue ("$fp", requiredFingerprint);
			cmd.Parameters.AddWithValue ("$mailbox", canonical);

			using var reader = cmd.ExecuteReader ();
			if (!reader.Read () || (KeyVerification) reader.GetInt32 (2) == KeyVerification.Distrusted)
				return null;

			var ring = new PgpPublicKeyRing ((byte[]) reader[0]);
			var wrapped = (byte[]) reader[1];
			byte[]? bytes = null;

			try {
				bytes = unprotect (wrapped);
				var personal = ReadProtectedRing (bytes);

				if (Convert.ToHexString (ring.GetPublicKey ().GetFingerprint ()) != requiredFingerprint ||
					!personal.GetPublicKey ().HasFingerprint (ring.GetPublicKey ().GetFingerprint ()))
					throw new InvalidDataException ("The stored personal ring does not match its certificate.");

				var key = SelectEncryptionKey (ring, canonical, DateTime.UtcNow, personal: personal);
				return key == null ? null : new OpenPgpEncryptionKey (key, requiredFingerprint, (KeyVerification) reader.GetInt32 (2) == KeyVerification.Verified, false);
			} finally {
				CryptographicOperations.ZeroMemory (wrapped);
				if (bytes != null)
					CryptographicOperations.ZeroMemory (bytes);
			}
		}
	}
}
