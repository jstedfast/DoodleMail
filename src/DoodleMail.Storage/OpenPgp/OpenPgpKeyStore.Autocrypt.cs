// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Cryptography;

namespace DoodleMail.Storage {
	public sealed partial class OpenPgpKeyStore
	{
		/// <summary>
		/// Records a direct sender observation from an incoming non-junk message.
		/// </summary>
		/// <remarks>
		/// The caller identifies the receiving account from the delivery source, not a message header.
		/// No advertised key is imported into the profile's public certificates or verification decisions.
		/// Setup messages, future receipt times and messages without a usable observation are ignored.
		/// A newer sighting need not replace the last valid direct advertisement.
		/// </remarks>
		/// <param name="accountId">Stable identifier of the receiving account.</param>
		/// <param name="message">Original received MIME message, not a draft, sent copy, or forwarded attachment.</param>
		/// <param name="receivedAt">Recorded receipt time, stable across repeated reads.</param>
		/// <exception cref="ArgumentException">
		/// <paramref name="accountId"/> is <see cref="Guid.Empty"/>.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="message"/> is <see langword="null"/>.
		/// </exception>
		public void ObserveAutocrypt (Guid accountId, MimeMessage message, DateTimeOffset receivedAt)
		{
			if (accountId == Guid.Empty)
				throw new ArgumentException ("Select a receiving account.", nameof (accountId));

			ArgumentNullException.ThrowIfNull (message);

			if (message.Headers.Contains (HeaderId.AutocryptSetupMessage) || receivedAt > DateTimeOffset.UtcNow)
				return;

			var observation = message.GetAutocryptObservation (receivedAt);

			if (observation == null)
				return;

			var incoming = new AutocryptPeerState (observation.Address).ApplyDirect (observation);
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			// A single atomic upsert keeps the last-seen and last-valid-advertisement clocks independent.
			cmd.CommandText = """
				INSERT INTO autocrypt_peers VALUES ($account,$address,$seen,$date,$packets,$mutual)
				ON CONFLICT(account,address) DO UPDATE SET
					last_seen = max(last_seen, excluded.last_seen),
					direct_date = CASE WHEN excluded.direct_date > coalesce(direct_date,-1) THEN excluded.direct_date ELSE direct_date END,
					packets = CASE WHEN excluded.direct_date > coalesce(direct_date,-1) THEN excluded.packets ELSE packets END,
					mutual = CASE WHEN excluded.direct_date > coalesce(direct_date,-1) THEN excluded.mutual ELSE mutual END
				WHERE excluded.last_seen > last_seen OR excluded.direct_date > coalesce(direct_date,-1)
				""";
			cmd.Parameters.AddWithValue ("$account", accountId);
			cmd.Parameters.AddWithValue ("$address", incoming.Address);
			cmd.Parameters.AddWithValue ("$seen", observation.EffectiveDate.UtcTicks);
			cmd.Parameters.AddWithValue ("$date", (object?) incoming.DirectTimestamp?.UtcTicks ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$packets", (object?) incoming.DirectKey?.KeyData.ToArray () ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$mutual", incoming.Preference == AutocryptPreference.Mutual);
			cmd.ExecuteNonQuery ();
		}

		static AutocryptPeerState? ReadAutocryptPeer (SqliteConnection db, Guid accountId, MailboxAddress address, SqliteTransaction? transaction = null)
		{
			ArgumentNullException.ThrowIfNull (address);

			var canonical = new AutocryptPeerState (address.Address).Address;
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "SELECT last_seen,direct_date,packets,mutual FROM autocrypt_peers WHERE account=$account AND address=$address";
			cmd.Parameters.AddWithValue ("$account", accountId);
			cmd.Parameters.AddWithValue ("$address", canonical);

			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				return null;

			var seen = new DateTimeOffset (reader.GetInt64 (0), TimeSpan.Zero);
			if (reader.IsDBNull (1))
				return new AutocryptPeerState (canonical, seen);

			if (!AutocryptKey.TryParse ((byte[]) reader[2], out var key))
				throw new InvalidDataException ("Invalid stored direct Autocrypt key.");

			var direct = new DateTimeOffset (reader.GetInt64 (1), TimeSpan.Zero);
			return new AutocryptPeerState (canonical, seen, key, direct,
				reader.GetBoolean (3) ? AutocryptPreference.Mutual : AutocryptPreference.NoPreference);
		}

		/// <summary>
		/// Reads a sender's direct advertisement and last-seen time for one receiving account.
		/// </summary>
		/// <remarks>
		/// A peer state does not authenticate its sender. Apply local verification decisions and
		/// check the certificate's current usability before selecting it for encryption.
		/// </remarks>
		/// <param name="accountId">The account on which messages from this sender were received.</param>
		/// <param name="address">The sender mailbox.</param>
		/// <returns>The persisted direct state, or null if the peer has not been observed.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="address"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The stored direct advertisement does not contain a parseable Autocrypt key.
		/// </exception>
		public AutocryptPeerState? ReadAutocryptPeer (Guid accountId, MailboxAddress address)
		{
			using var db = Open ();
			return ReadAutocryptPeer (db, accountId, address);
		}
	}
}
