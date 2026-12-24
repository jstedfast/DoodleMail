// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;
using MimeKit;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Storage {
	/// <summary>
	/// A local decision about one mailbox and one primary fingerprint, not introducer trust or key validity.
	/// </summary>
	/// <remarks>
	/// The decision applies across the profile's accounts but not to other addresses on the same
	/// certificate. A verified binding does not override expiration or revocation.
	/// </remarks>
	public enum KeyVerification
	{
		/// <summary>
		/// No local decision is recorded.
		/// </summary>
		Unverified,

		/// <summary>
		/// This profile generated the key for this mailbox, or the user independently confirmed the fingerprint.
		/// </summary>
		Verified,

		/// <summary>
		/// The user explicitly distrusts this binding.
		/// </summary>
		Distrusted
	}

	/// <summary>
	/// Describes one advertised identity in a stored public certificate.
	/// </summary>
	/// <remarks>
	/// One certificate may contribute multiple identities with different verification decisions.
	/// Treat the displayed name and mailbox as claims, not as proof of ownership.
	/// </remarks>
	/// <param name="Fingerprint">Full uppercase hexadecimal primary fingerprint.</param>
	/// <param name="UserId">Unverified identity text from the certificate, or empty if absent.</param>
	/// <param name="Mailbox">Mailbox extracted from this identity, or null if not parseable.</param>
	/// <param name="Verification">User's local decision about the mailbox and fingerprint.</param>
	/// <param name="HasRevocation">Whether the primary key carries a revocation signature; this is not signature validation.</param>
	public sealed record OpenPgpIdentity (string Fingerprint, string UserId, string? Mailbox, KeyVerification Verification, bool HasRevocation)
	{
		/// <summary>
		/// Gets the name claimed by the certificate for display beside the email address.
		/// </summary>
		/// <value>The display name, empty for an address alone, or the original user ID for a non-mailbox identity.</value>
		public string DisplayName => Mailbox != null && MailboxAddress.TryParse (UserId, out var address) ? address.Name ?? "" : UserId;

		/// <summary>
		/// Gets a display abbreviation ending in the last 16 hexadecimal digits of the primary fingerprint.
		/// </summary>
		/// <remarks>
		/// Use the full fingerprint for verification and clipboard operations.
		/// </remarks>
		/// <value>The fingerprint with an ellipsis replacing all but the final 16 digits when longer.</value>
		public string ShortFingerprint => Fingerprint.Length > 16 ? "\u2026" + Fingerprint[^16..] : Fingerprint;

		/// <summary>
		/// Gets the low 32 bits of the primary key ID as eight hexadecimal digits for display.
		/// </summary>
		/// <remarks>
		/// Short key IDs can collide. Use the full fingerprint for verification.
		/// </remarks>
		/// <value>The uppercase hexadecimal suffix, or <see langword="null"/> if no key ID was supplied.</value>
		public string? ShortKeyId { get; internal init; }

		/// <summary>
		/// Gets the creation time recorded on the primary key.
		/// </summary>
		/// <value>The UTC creation time, independent of when the certificate was imported.</value>
		public DateTime ValidFrom { get; internal init; }

		/// <summary>
		/// Gets the primary key's advertised expiration time, independent of revocation or local verification.
		/// </summary>
		/// <value>The UTC expiration time, or null when the key specifies no expiration.</value>
		public DateTime? ValidUntil { get; internal init; }

		/// <summary>
		/// Gets whether a protected personal key is stored for this certificate.
		/// </summary>
		/// <value>True when the profile holds a personal ring, whether or not it is selected for an account.</value>
		public bool HasSecretKey { get; init; }
	}

	/// <summary>
	/// Stores transferable public certificates and separate local verification decisions in openpgp.db.
	/// </summary>
	/// <remarks>
	/// The database is shared by the accounts in one Doodle Mail profile. Personal keys are stored separately
	/// from public certificates, protected both by their OpenPGP passphrase and the caller's protector.
	/// Importing a certificate establishes neither ownership of its advertised addresses nor suitability for encryption.
	/// </remarks>
	public sealed partial class OpenPgpKeyStore
	{
		readonly string directory;

		/// <summary>
		/// Opens the key store on demand in the supplied profile directory.
		/// </summary>
		/// <remarks>
		/// Construction only retains the directory path. The first database operation creates the
		/// directory and schema if needed and checks the version of an existing store.
		/// </remarks>
		/// <param name="directory">Directory containing the Doodle Mail account database.</param>
		public OpenPgpKeyStore (string directory)
		{
			this.directory = directory;
		}

		SqliteConnection Open ()
		{
			Directory.CreateDirectory (directory);

			var db = new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = Path.Combine (directory, "openpgp.db"), Pooling = false, ForeignKeys = true
			}.ToString ());

			try {
				db.Open ();

				using var transaction = db.BeginTransaction ();
				using var cmd = db.CreateCommand ();
				cmd.Transaction = transaction;
				cmd.CommandText = "PRAGMA user_version";

				var version = (long) cmd.ExecuteScalar ()!;

				if (version == 0) {
					cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' LIMIT 1";

					if (cmd.ExecuteScalar () != null)
						throw new InvalidDataException ("Unrecognized OpenPGP database; preserve the database for recovery.");

					cmd.CommandText = """
						CREATE TABLE certificates (fingerprint TEXT PRIMARY KEY NOT NULL, packets BLOB NOT NULL);
						CREATE TABLE verification (fingerprint TEXT NOT NULL REFERENCES certificates, mailbox TEXT NOT NULL,
							decision INTEGER NOT NULL CHECK(decision IN (1,2)), decided_utc INTEGER NOT NULL,
							PRIMARY KEY(fingerprint,mailbox));
						CREATE TABLE personal_keys (fingerprint TEXT PRIMARY KEY NOT NULL REFERENCES certificates, protected_ring BLOB NOT NULL);
						CREATE TABLE preferred_keys (account_id TEXT PRIMARY KEY NOT NULL, fingerprint TEXT NOT NULL REFERENCES personal_keys);
						CREATE TABLE autocrypt_peers (
							account TEXT NOT NULL, address TEXT NOT NULL, last_seen INTEGER NOT NULL,
							direct_date INTEGER, packets BLOB, mutual INTEGER NOT NULL,
							PRIMARY KEY(account,address)
						) WITHOUT ROWID;
						PRAGMA user_version=1;
						""";
					cmd.ExecuteNonQuery ();
				} else if (version != 1) {
					throw new NotSupportedException ($"Unsupported OpenPGP database version {version}.");
				}

				transaction.Commit ();

				return db;
			} catch {
				db.Dispose ();
				throw;
			}
		}

		static byte[] Transferable (IEnumerable<PgpPublicKey> keys)
		{
			using var output = new MemoryStream ();

			foreach (var key in keys)
				key.Encode (output, true);

			return output.ToArray ();
		}

		static bool IsWhitespace (byte value) => value is 9 or 10 or 13 or 32;

		static PgpPublicKeyRing MergeCertificate (SqliteCommand cmd, string fingerprint, PgpPublicKeyRing ring)
		{
			cmd.Parameters.Clear ();
			cmd.Parameters.AddWithValue ("$fp", fingerprint);
			cmd.CommandText = "SELECT packets FROM certificates WHERE fingerprint=$fp";

			if (cmd.ExecuteScalar () is byte[] saved)
				ring = PgpPublicKeyRing.Join (new PgpPublicKeyRing (saved), ring);

			cmd.CommandText = """
				INSERT INTO certificates VALUES ($fp,$packets)
				ON CONFLICT(fingerprint) DO UPDATE SET packets=excluded.packets
				""";
			cmd.Parameters.AddWithValue ("$packets", Transferable (ring.GetPublicKeys ()));

			cmd.ExecuteNonQuery ();

			return ring;
		}

		/// <summary>
		/// Imports a binary public-key bundle or an ASCII-armored public key block.
		/// </summary>
		/// <remarks>
		/// All certificates are merged in one transaction. Re-imports retain stored certifications,
		/// revocations and subkeys. Neither packet trust nor local decisions are imported.
		/// </remarks>
		/// <param name="data">Public OpenPGP file contents, not a secret keyring or a GnuPG keybox.</param>
		/// <returns>The distinct primary fingerprints imported, including already known keys.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="data"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The input is empty, its armor does not delimit one complete public key block, it contains
		/// no certificates, or a secret key or other unexpected packet appears instead of a certificate.
		/// </exception>
		/// <exception cref="IOException">
		/// The OpenPGP decoder could not read the encoded packets.
		/// </exception>
		public string[] Import (byte[] data)
		{
			ArgumentNullException.ThrowIfNull (data);

			int start = 0, end = data.Length;

			while (start < end && IsWhitespace (data[start]))
				start++;

			if (start == end)
				throw new InvalidDataException ("The file is empty.");

			if ((data[start] & 0x80) == 0) {
				while (end > start && IsWhitespace (data[end - 1]))
					end--;

				var block = data.AsSpan (start, end - start);
				var footer = "-----END PGP PUBLIC KEY BLOCK-----"u8;

				if (!block.StartsWith ("-----BEGIN PGP PUBLIC KEY BLOCK-----"u8) || !block.EndsWith (footer) ||
					block.IndexOf (footer) != block.Length - footer.Length)
					throw new InvalidDataException ("Select one complete armored public key block or a binary public key export.");
			}

			using var source = new MemoryStream (data, start, data.Length - start, false);
			using var decoded = PgpUtilities.GetDecoderStream (source);
			using var packets = new BcpgInputStream (decoded);
			var fingerprints = new HashSet<string> (StringComparer.Ordinal);
			using var db = Open ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;

			while ((int) packets.NextPacketTag () >= 0) {
				if (packets.NextPacketTag () == PacketTag.Marker) {
					packets.ReadPacket ();
					continue;
				}

				if (packets.NextPacketTag () != PacketTag.PublicKey)
					throw new InvalidDataException ("Expected an exported OpenPGP public certificate. Secret keys and other packet types cannot be imported here.");

				var ring = new PgpPublicKeyRing (packets);
				var fingerprint = Convert.ToHexString (ring.GetPublicKey ().GetFingerprint ());

				MergeCertificate (cmd, fingerprint, ring);

				fingerprints.Add (fingerprint);
			}

			if (fingerprints.Count == 0)
				throw new InvalidDataException ("The file contains no OpenPGP public certificates.");

			transaction.Commit ();

			return fingerprints.ToArray ();
		}

		static string CanonicalizeMailbox (MailboxAddress address)
		{
			return address.LocalPart + "@" + address.Domain.ToLowerInvariant ();
		}

		static string? GetMailbox (string id)
		{
			if (!MailboxAddress.TryParse (id, out var address) || address.Domain.Length == 0)
				return null;

			return CanonicalizeMailbox (address);
		}

		/// <summary>
		/// Lists certificate identities and local verification decisions without treating self-asserted user IDs as verified.
		/// </summary>
		/// <remarks>
		/// The list reports the presence of personal material without unlocking it. User IDs that
		/// cannot be parsed as mailboxes have no applicable verification decision.
		/// </remarks>
		/// <returns>One entry per user ID, or an entry without a mailbox for an unnamed certificate.</returns>
		public List<OpenPgpIdentity> List ()
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();
			var decisions = new Dictionary<(string, string), KeyVerification> ();
			var identities = new List<OpenPgpIdentity> ();

			cmd.CommandText = "SELECT fingerprint,mailbox,decision FROM verification";

			using (var reader = cmd.ExecuteReader ()) {
				while (reader.Read ())
					decisions.Add ((reader.GetString (0), reader.GetString (1)), (KeyVerification) reader.GetInt32 (2));
			}

			cmd.CommandText = """
				SELECT c.fingerprint,c.packets,p.fingerprint IS NOT NULL
				FROM certificates c LEFT JOIN personal_keys p USING(fingerprint) ORDER BY c.fingerprint
				""";

			using (var reader = cmd.ExecuteReader ()) {
				while (reader.Read ()) {
					var fp = reader.GetString (0);
					var ring = new PgpPublicKeyRing ((byte[]) reader[1]);
					var primary = ring.GetPublicKey ();
					var created = primary.CreationTime;
					long seconds = ring.GetValidSeconds (primary);
					DateTime? expires = seconds == 0 ? null : created.AddSeconds (seconds);
					bool hasRevocation = primary.HasRevocation ();

					foreach (var id in primary.GetUserIds ().DefaultIfEmpty ("")) {
						var mailbox = GetMailbox (id);
						var decision = mailbox == null ? KeyVerification.Unverified : decisions.GetValueOrDefault ((fp, mailbox));

						identities.Add (new OpenPgpIdentity (fp, id, mailbox, decision, hasRevocation) {
							ValidFrom = created, ValidUntil = expires, HasSecretKey = reader.GetBoolean (2),
							ShortKeyId = unchecked ((uint) primary.KeyId).ToString ("X8")
						});
					}
				}
			}

			return identities;
		}

		/// <summary>
		/// Reads public certificates and local decisions for a single From mailbox in one database snapshot.
		/// </summary>
		/// <remarks>
		/// Does not access personal keys. Key IDs locate signature candidates only; local decisions are always
		/// joined by the full primary fingerprint and canonical mailbox.
		/// </remarks>
		/// <param name="from">Single From mailbox, or null when no decision can apply.</param>
		/// <param name="cancellationToken">Token checked before decoding each certificate.</param>
		/// <returns>Public rings and their corresponding mailbox decisions.</returns>
		/// <exception cref="InvalidDataException">
		/// A stored certificate's primary fingerprint differs from its database identifier.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was observed before decoding a certificate. No partial dictionary is returned.
		/// </exception>
		public Dictionary<PgpPublicKeyRing, KeyVerification> ReadVerificationKeys (MailboxAddress? from, CancellationToken cancellationToken = default)
		{
			var mailbox = from == null ? null : CanonicalizeMailbox (from);
			var keys = new Dictionary<PgpPublicKeyRing, KeyVerification> ();
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT c.packets, c.fingerprint, COALESCE(v.decision,0)
				FROM certificates c LEFT JOIN verification v ON v.fingerprint=c.fingerprint AND v.mailbox=$mailbox
				""";
			cmd.Parameters.AddWithValue ("$mailbox", (object?) mailbox ?? DBNull.Value);

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();
				var ring = new PgpPublicKeyRing ((byte[]) reader[0]);
				var fingerprint = Convert.ToHexString (ring.GetPublicKey ().GetFingerprint ());

				if (fingerprint != reader.GetString (1))
					throw new InvalidDataException ("Stored OpenPGP certificate does not match its fingerprint.");

				keys.Add (ring, (KeyVerification) reader.GetInt32 (2));
			}

			return keys;
		}

		/// <summary>
		/// Exports one public certificate without local verification records.
		/// </summary>
		/// <remarks>
		/// Even for a personal key, this exports only public packets. Use <see cref="BackupPersonalKey"/>
		/// for a passphrase-protected backup containing private material.
		/// </remarks>
		/// <param name="fingerprint">Full primary fingerprint from the store.</param>
		/// <param name="armor">True to produce an ASCII-armored block; false for binary packets.</param>
		/// <returns>The transferable certificate including its certifications and subkeys.</returns>
		/// <exception cref="KeyNotFoundException">
		/// No stored public certificate has the supplied primary fingerprint.
		/// </exception>
		public byte[] Export (string fingerprint, bool armor)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT packets FROM certificates WHERE fingerprint=$fp";
			cmd.Parameters.AddWithValue ("$fp", fingerprint);

			var data = cmd.ExecuteScalar () as byte[] ?? throw new KeyNotFoundException ("The selected public certificate was not found.");

			if (!armor)
				return data;

			using var output = new MemoryStream ();
			using (var armored = new ArmoredOutputStream (output))
				armored.Write (data);

			return output.ToArray ();
		}

		/// <summary>
		/// Records or clears a local decision for an address advertised on a stored certificate.
		/// </summary>
		/// <remarks>
		/// The store checks the address against the current certificate, not just the supplied
		/// identity snapshot. Other addresses on that certificate retain their decisions.
		/// </remarks>
		/// <param name="identity">Selected identity including its full fingerprint and mailbox.</param>
		/// <param name="decision">New decision; unverified removes the record.</param>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="decision"/> is not a defined <see cref="KeyVerification"/> value.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The identity has no mailbox or the stored certificate does not advertise it.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The identity's primary fingerprint does not identify a stored certificate.
		/// </exception>
		public void SetVerification (OpenPgpIdentity identity, KeyVerification decision)
		{
			if (!Enum.IsDefined (decision))
				throw new ArgumentOutOfRangeException (nameof (decision));

			var ring = new PgpPublicKeyRing (Export (identity.Fingerprint, false));

			if (identity.Mailbox == null || !ring.GetPublicKey ().GetUserIds ().Any (id => GetMailbox (id) == identity.Mailbox))
				throw new ArgumentException ("Select an identity with a mailbox on this certificate.", nameof (identity));

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			WriteVerification (cmd, identity.Fingerprint, identity.Mailbox, decision);
		}

		static void WriteVerification (SqliteCommand cmd, string fingerprint, string mailbox, KeyVerification decision)
		{
			cmd.Parameters.Clear ();
			cmd.Parameters.AddWithValue ("$fp", fingerprint);
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);

			if (decision == KeyVerification.Unverified) {
				cmd.CommandText = "DELETE FROM verification WHERE fingerprint=$fp AND mailbox=$mailbox";
			} else {
				cmd.CommandText = "INSERT OR REPLACE INTO verification VALUES ($fp,$mailbox,$decision,unixepoch())";
				cmd.Parameters.AddWithValue ("$decision", (int) decision);
			}

			cmd.ExecuteNonQuery ();
		}
	}
}
