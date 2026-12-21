// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage {
	public sealed partial class AccountBook
	{
		const int LocalContactsApplicationId = 0x444D4C43; // "DMLC"

		string LocalContactsPath {
			get { return Path.Combine (directory, "local-contacts.db"); }
		}

		SqliteConnection OpenLocalContacts ()
		{
			Directory.CreateDirectory (directory);
			var db = new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = LocalContactsPath, Pooling = false, ForeignKeys = true
			}.ToString ());

			try {
				db.Open ();
				using var cmd = db.CreateCommand ();
				EnsureLocalSchema (cmd, "main");
				return db;
			} catch {
				db.Dispose ();
				throw;
			}
		}

		void AttachLocalContacts (SqliteCommand cmd)
		{
			cmd.CommandText = "ATTACH DATABASE $localPath AS local";
			cmd.Parameters.AddWithValue ("$localPath", LocalContactsPath);
			cmd.ExecuteNonQuery ();
			EnsureLocalSchema (cmd, "local");
		}

		static void EnsureLocalSchema (SqliteCommand cmd, string schema)
		{
			cmd.CommandText = $"PRAGMA {schema}.user_version";

			long version = (long) cmd.ExecuteScalar ()!;

			if (version is 0 or 1 or 2 or 3 or 4) {
				using var transaction = cmd.Connection!.BeginTransaction ();

				cmd.Transaction = transaction;
				version = (long) cmd.ExecuteScalar ()!;

				if (version == 0) {
					cmd.CommandText = $"SELECT 1 FROM {schema}.sqlite_schema LIMIT 1";

					if (cmd.ExecuteScalar () != null)
						throw new InvalidDataException ("Unrecognized local-contacts.db; preserve the address book for recovery.");

					cmd.CommandText = $"""
						CREATE TABLE {schema}.people (
							contact TEXT PRIMARY KEY NOT NULL, revision TEXT NOT NULL, added_at INTEGER NOT NULL, favorite INTEGER NOT NULL DEFAULT 0,
							display_name TEXT NOT NULL, given_name TEXT NOT NULL, family_name TEXT NOT NULL, company TEXT NOT NULL,
							job_title TEXT NOT NULL, department TEXT NOT NULL, work_location TEXT NOT NULL DEFAULT '',
							company_name_pronunciation TEXT NOT NULL DEFAULT '', birthday TEXT NOT NULL, anniversary TEXT NOT NULL,
							significant_other TEXT NOT NULL, notes TEXT NOT NULL, phones TEXT NOT NULL, postal_addresses TEXT NOT NULL, websites TEXT NOT NULL);
						CREATE TABLE {schema}.addresses (
							contact TEXT NOT NULL REFERENCES people(contact) ON DELETE CASCADE, position INTEGER NOT NULL, label TEXT NOT NULL,
							name TEXT NOT NULL, address TEXT NOT NULL, name_key TEXT NOT NULL, address_key TEXT NOT NULL, PRIMARY KEY (contact,position));
						PRAGMA {schema}.application_id={LocalContactsApplicationId};
						PRAGMA {schema}.user_version=2;
						""";
					cmd.ExecuteNonQuery ();
					version = 2;
				} else if (version == 1) {
					VerifyLocalApplicationId (cmd, schema);

					cmd.CommandText = $"""
						ALTER TABLE {schema}.people ADD COLUMN work_location TEXT NOT NULL DEFAULT '';
						ALTER TABLE {schema}.people ADD COLUMN company_name_pronunciation TEXT NOT NULL DEFAULT '';
						PRAGMA {schema}.user_version=2;
						""";
					cmd.ExecuteNonQuery ();
					version = 2;
				}

				if (version == 2) {
					VerifyLocalApplicationId (cmd, schema);

					cmd.CommandText = $"""
						CREATE TABLE {schema}.photos (contact TEXT PRIMARY KEY NOT NULL REFERENCES people(contact) ON DELETE CASCADE, image BLOB NOT NULL);
						CREATE INDEX {schema}.local_address_key ON addresses (address_key);
						PRAGMA {schema}.user_version=3;
						""";
					cmd.ExecuteNonQuery ();
					version = 3;
				}

				if (version == 3) {
					VerifyLocalApplicationId (cmd, schema);
					CreateContactGroups (cmd, schema);
					cmd.CommandText = $"PRAGMA {schema}.user_version=4";
					cmd.ExecuteNonQuery ();
					version = 4;
				}

				if (version == 4) {
					VerifyLocalApplicationId (cmd, schema);
					cmd.CommandText = $"ALTER TABLE {schema}.contact_groups ADD COLUMN description TEXT NOT NULL DEFAULT ''; PRAGMA {schema}.user_version=5;";
					cmd.ExecuteNonQuery ();
					version = 5;
				}

				transaction.Commit ();
				cmd.Transaction = null;
			}

			if (version != 5)
				throw new NotSupportedException ($"Unsupported local-contacts.db version {version}. Preserve the address book for recovery.");

			VerifyLocalApplicationId (cmd, schema);
		}

		static void VerifyLocalApplicationId (SqliteCommand cmd, string schema)
		{
			cmd.CommandText = $"PRAGMA {schema}.application_id";

			if ((long) cmd.ExecuteScalar ()! != LocalContactsApplicationId)
				throw new InvalidDataException ("Unrecognized local-contacts.db; preserve the address book for recovery.");
		}

		/// <summary>
		/// Lists the people saved on this device, including contacts without mailboxes.
		/// </summary>
		/// <remarks>
		/// The local address book is independent of every account and its disposable provider cache.
		/// Each returned snapshot has an empty account ID and can confirm a subsequent edit or deletion.
		/// </remarks>
		/// <returns>Cards sorted by display name, with each card's addresses in saved order.</returns>
		/// <exception cref="SqliteException">
		/// The local address book could not be opened or read.
		/// </exception>
		public IReadOnlyList<CachedContact> ListLocalContacts ()
		{
			using var db = OpenLocalContacts ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"""
				SELECT {ContactColumns},revision FROM people LEFT JOIN addresses USING (contact) ORDER BY contact,position
				""";
			return ReadPeople (cmd, Guid.Empty);
		}

		/// <summary>
		/// Reads a single local contact by its persistent identity, or returns null if it no longer exists.
		/// </summary>
		/// <remarks>
		/// The returned snapshot can confirm an update without relying on the uniqueness of a name or email.
		/// </remarks>
		/// <param name="id">The persistent ID returned by <see cref="SaveLocalContact"/>.</param>
		/// <returns>The current card and its revision, or <see langword="null"/> if the ID is unknown.</returns>
		/// <exception cref="SqliteException">
		/// The local address book could not be opened or read.
		/// </exception>
		public CachedContact? ReadLocalContact (string id)
		{
			using var db = OpenLocalContacts ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"""
				SELECT {ContactColumns},revision FROM people LEFT JOIN addresses USING (contact) WHERE contact=$id ORDER BY position
				""";
			cmd.Parameters.AddWithValue ("$id", id);

			return ReadPeople (cmd, Guid.Empty).SingleOrDefault ();
		}

		/// <summary>
		/// Reads a local contact's embedded portrait by identity, including contacts without an email address.
		/// </summary>
		/// <remarks>
		/// An absent local address book is treated as a missing portrait. Reading a photo does not
		/// create an address book or attempt to retrieve an external image.
		/// </remarks>
		/// <param name="id">The persistent ID of the local card.</param>
		/// <returns>The encoded portrait bytes, or <see langword="null"/> if the card or its photo is absent.</returns>
		/// <exception cref="SqliteException">
		/// The local portrait could not be read.
		/// </exception>
		public byte[]? ReadLocalContactPhoto (string id)
		{
			return ReadLocalPhoto ("SELECT image FROM photos WHERE contact=$key", id);
		}

		/// <summary>
		/// Finds a portrait by exact mailbox address if it identifies one local contact with a photo.
		/// </summary>
		/// <remarks>
		/// Cards without a photo do not make a match ambiguous. Repeated addresses on the same
		/// card count as one match.
		/// </remarks>
		/// <param name="address">The mailbox address without a display name, matched case-insensitively.</param>
		/// <returns>The encoded image, or <see langword="null"/> if zero or multiple matching cards have photos.</returns>
		/// <exception cref="SqliteException">
		/// The local address book could not be searched for a portrait.
		/// </exception>
		public byte[]? FindLocalContactPhoto (string address)
		{
			return ReadLocalPhoto ("""
				SELECT image FROM photos WHERE contact=(
					SELECT min(contact) FROM addresses JOIN photos USING (contact)
					WHERE address_key=$key HAVING count(DISTINCT contact)=1)
				""", address.Trim ().ToUpperInvariant ());
		}

		byte[]? ReadLocalPhoto (string sql, string key)
		{
			if (!File.Exists (LocalContactsPath))
				return null;

			using var db = OpenLocalContacts ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = sql;
			cmd.Parameters.AddWithValue ("$key", key);
			return (byte[]?) cmd.ExecuteScalar ();
		}

		/// <summary>
		/// Creates a local contact, or replaces the fields of the contact identified by the original snapshot.
		/// </summary>
		/// <remarks>
		/// Creates a new identity even for identical contacts. Editing preserves identity, creation time and favorite
		/// status. Removing the last mailbox also removes the contact from local recipient lists in the
		/// same transaction. The contact, its categories and standalone list addresses are preserved.
		/// </remarks>
		/// <param name="change">The complete contact fields; its provider identity is ignored.</param>
		/// <param name="original">The snapshot returned by <see cref="ListLocalContacts"/>, or null to create.</param>
		/// <returns>The persistent local contact ID.</returns>
		/// <exception cref="InvalidOperationException">
		/// The original is not a current snapshot of this local contact.
		/// </exception>
		public string SaveLocalContact (ContactChange change, CachedContact? original)
		{
			using var db = OpenLocalContacts ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();
			var id = original?.Id ?? Guid.NewGuid ().ToString ("N");

			cmd.Transaction = transaction;
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$revision", Guid.NewGuid ().ToString ("N"));
			cmd.Parameters.AddWithValue ("$display", change.DisplayName);
			cmd.Parameters.AddWithValue ("$given", change.GivenName);
			cmd.Parameters.AddWithValue ("$family", change.FamilyName);
			cmd.Parameters.AddWithValue ("$company", change.Company);
			cmd.Parameters.AddWithValue ("$job", change.JobTitle);
			cmd.Parameters.AddWithValue ("$department", change.Department);
			cmd.Parameters.AddWithValue ("$workLocation", change.WorkLocation);
			cmd.Parameters.AddWithValue ("$pronunciation", change.CompanyNamePronunciation);
			cmd.Parameters.AddWithValue ("$birthday", change.Birthday);
			cmd.Parameters.AddWithValue ("$anniversary", change.Anniversary);
			cmd.Parameters.AddWithValue ("$other", change.SignificantOther);
			cmd.Parameters.AddWithValue ("$notes", change.Notes);
			cmd.Parameters.AddWithValue ("$phones", JsonSerializer.Serialize (change.Phones.ToArray (), StorageJson.Default.ContactFieldArray));
			cmd.Parameters.AddWithValue ("$postal", JsonSerializer.Serialize (change.PostalAddresses.ToArray (), StorageJson.Default.ContactFieldArray));
			cmd.Parameters.AddWithValue ("$websites", JsonSerializer.Serialize (change.Websites.ToArray (), StorageJson.Default.ContactFieldArray));

			if (original == null) {
				cmd.CommandText = """
					INSERT INTO people (contact,revision,added_at,display_name,given_name,family_name,company,job_title,department,
						birthday,anniversary,significant_other,notes,phones,postal_addresses,websites,work_location,company_name_pronunciation)
					VALUES ($id,$revision,$created,$display,$given,$family,$company,$job,$department,
						$birthday,$anniversary,$other,$notes,$phones,$postal,$websites,$workLocation,$pronunciation)
					""";
				cmd.Parameters.AddWithValue ("$created", (change.CreatedAt ?? DateTimeOffset.UtcNow).UtcTicks);
				cmd.ExecuteNonQuery ();
			} else {
				cmd.CommandText = """
					UPDATE people SET revision=$revision,display_name=$display,given_name=$given,family_name=$family,company=$company,
						job_title=$job,department=$department,birthday=$birthday,anniversary=$anniversary,significant_other=$other,
						work_location=$workLocation,company_name_pronunciation=$pronunciation,
						notes=$notes,phones=$phones,postal_addresses=$postal,websites=$websites WHERE contact=$id AND revision=$expected
					""";
				cmd.Parameters.AddWithValue ("$expected", RequireLocalRevision (original));

				if (cmd.ExecuteNonQuery () != 1)
					throw LocalContactChanged ();

				cmd.CommandText = "DELETE FROM addresses WHERE contact=$id";
				cmd.ExecuteNonQuery ();
			}

			WriteLocalAddresses (cmd, change);

			if (original?.HasEmailAddress == true && !change.Addresses.Any (mailbox => !string.IsNullOrWhiteSpace (mailbox.Address))) {
				cmd.CommandText = """
					DELETE FROM group_links WHERE contact=$id AND group_key IN
						(SELECT group_key FROM contact_groups WHERE category=0)
					""";
				cmd.ExecuteNonQuery ();
			}

			if (change.Photo != null) {
				cmd.CommandText = "INSERT OR REPLACE INTO photos (contact,image) VALUES ($id,$photo)";
				cmd.Parameters.AddWithValue ("$photo", change.Photo);
				cmd.ExecuteNonQuery ();
			}

			transaction.Commit ();
			return id;
		}

		static void WriteLocalAddresses (SqliteCommand cmd, ContactChange change)
		{
			var position = cmd.Parameters.Add ("$position", SqliteType.Integer);
			var label = cmd.Parameters.Add ("$label", SqliteType.Text);
			var address = cmd.Parameters.Add ("$address", SqliteType.Text);
			var name = cmd.Parameters.Add ("$name", SqliteType.Text);
			var addressKey = cmd.Parameters.Add ("$addressKey", SqliteType.Text);
			var nameKey = cmd.Parameters.Add ("$nameKey", SqliteType.Text);

			cmd.CommandText = """
				INSERT INTO addresses (contact,position,label,name,address,name_key,address_key)
				VALUES ($id,$position,$label,$name,$address,$nameKey,$addressKey)
				""";

			for (int i = 0; i < change.Addresses.Count; i++) {
				var mailbox = change.Addresses[i];

				if (string.IsNullOrWhiteSpace (mailbox.Address))
					continue;

				var field = i < change.EmailFields.Count && string.Equals (change.EmailFields[i].Value, mailbox.Address, StringComparison.OrdinalIgnoreCase)
					? change.EmailFields[i] : change.EmailFields.FirstOrDefault (f => string.Equals (f.Value, mailbox.Address, StringComparison.OrdinalIgnoreCase));
				var display = !string.IsNullOrWhiteSpace (mailbox.Name) ? mailbox.Name : change.DisplayName;

				if (string.IsNullOrWhiteSpace (display))
					display = (change.GivenName + " " + change.FamilyName).Trim ();

				position.Value = i;
				label.Value = string.IsNullOrWhiteSpace (field?.Label) ? "Email" : field.Label;
				name.Value = display;
				nameKey.Value = display.ToUpperInvariant ();
				address.Value = mailbox.Address;
				addressKey.Value = mailbox.Address.ToUpperInvariant ();
				cmd.ExecuteNonQuery ();
			}
		}

		static InvalidOperationException LocalContactChanged ()
		{
			return new InvalidOperationException ("This local contact changed or no longer exists. Reopen it before trying again.");
		}

		static string RequireLocalRevision (CachedContact original)
		{
			if (original.AccountId != Guid.Empty || original.LocalRevision == null)
				throw LocalContactChanged ();

			return original.LocalRevision;
		}

		/// <summary>
		/// Changes a local contact's favorite status without touching any provider contacts.
		/// </summary>
		/// <remarks>
		/// A change advances the card's revision. Read the card again before confirming an edit or deletion.
		/// </remarks>
		/// <param name="id">The persistent ID of the local card.</param>
		/// <param name="favorite">True to mark the card as a favorite; false to remove the mark.</param>
		/// <returns>True when the local contact existed and its favorite status changed.</returns>
		/// <exception cref="SqliteException">
		/// The local contact could not be updated.
		/// </exception>
		public bool SetLocalContactFavorite (string id, bool favorite)
		{
			return SetContactFavorites (Guid.Empty, [id], favorite) != 0;
		}

		/// <summary>
		/// Deletes the selected local contacts and their addresses together.
		/// </summary>
		/// <remarks>
		/// Each card must still have its reviewed revision. A conflict on any card rolls back
		/// the entire selection, including deletions already made in this transaction.
		/// </remarks>
		/// <param name="originals">The snapshots against which the user confirmed deletion.</param>
		/// <exception cref="InvalidOperationException">
		/// A supplied snapshot is stale, missing or not local. No contacts are deleted.
		/// </exception>
		public void DeleteLocalContacts (IReadOnlyList<CachedContact> originals)
		{
			using var db = OpenLocalContacts ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();
			var id = cmd.Parameters.Add ("$id", SqliteType.Text);
			var revision = cmd.Parameters.Add ("$revision", SqliteType.Text);

			cmd.Transaction = transaction;
			cmd.CommandText = "DELETE FROM people WHERE contact=$id AND revision=$revision";

			foreach (var original in originals) {
				id.Value = original.Id;
				revision.Value = RequireLocalRevision (original);

				if (cmd.ExecuteNonQuery () != 1)
					throw LocalContactChanged ();
			}

			transaction.Commit ();
		}
	}
}
