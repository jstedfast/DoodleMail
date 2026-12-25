// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage {
	/// <summary>
	/// One suggested mailbox and its optional contact display name.
	/// </summary>
	/// <remarks>
	/// A mailbox can represent either a saved contact or a standalone list recipient. Matching
	/// addresses alone do not establish that two recipients belong to the same contact.
	/// </remarks>
	/// <param name="Name">The display name, or an empty string when unavailable.</param>
	/// <param name="Address">The mailbox address without the display name.</param>
	public sealed record ContactAddress (string Name, string Address);

	/// <summary>
	/// Editable postal address components.
	/// </summary>
	/// <remarks>
	/// Empty strings denote unspecified components. The original formatted address can contain
	/// additional information and is kept separately in <see cref="ContactField.Value"/>.
	/// </remarks>
	/// <param name="Street">The street address.</param>
	/// <param name="City">The city or locality.</param>
	/// <param name="Region">The state, province or region.</param>
	/// <param name="Country">The country or territory.</param>
	/// <param name="PostalCode">The postal or ZIP code.</param>
	public sealed record ContactAddressParts (string Street, string City, string Region, string Country, string PostalCode);

	/// <summary>
	/// A contact value and its provider-supplied or neutral display label.
	/// </summary>
	/// <remarks>
	/// For postal addresses the value contains the formatted text. Set <see cref="Parts"/> when
	/// individual address components are also available.
	/// </remarks>
	/// <param name="Label">The field type or custom label.</param>
	/// <param name="Value">The text displayed for the field.</param>
	public sealed record ContactField (string Label, string Value)
	{
		/// <summary>
		/// Gets the structured postal address, or null for a formatted-only address or a non-postal field.
		/// </summary>
		/// <remarks>
		/// Value remains the provider's display text and can include components not exposed here, such as a PO box.
		/// </remarks>
		/// <value>The individual editable components, or <see langword="null"/> if only the field text is available.</value>
		[JsonIgnore (Condition = JsonIgnoreCondition.WhenWritingNull)]
		public ContactAddressParts? Parts { get; init; }
	}

	/// <summary>
	/// Replaces a cached provider contact, or removes it for a provider tombstone.
	/// </summary>
	/// <remarks>
	/// An empty address collection denotes deletion unless <see cref="IsDeleted"/> is explicitly
	/// set to <see langword="false"/> to retain a contact without email.
	/// </remarks>
	/// <param name="Id">The contact identifier in its address book, or an empty string for a new card.</param>
	/// <param name="Addresses">The contact's mailboxes in their original order.</param>
	public sealed record ContactChange (string Id, IReadOnlyList<ContactAddress> Addresses)
	{
		/// <summary>
		/// Gets the provider membership keys for this contact.
		/// </summary>
		/// <remarks>
		/// An empty collection clears synchronized links. A <see langword="null"/> value leaves them untouched
		/// when an edit omits membership data.
		/// </remarks>
		/// <value>The replacement set of <see cref="ContactGroup.Key"/> values, or <see langword="null"/> to skip membership changes.</value>
		public IReadOnlyList<string>? GroupKeys { get; init; }

		readonly bool? deleted;

		/// <summary>
		/// Gets or sets a replacement JPEG or PNG portrait. Null leaves an existing photo unchanged.
		/// </summary>
		/// <remarks>
		/// Assigning the image validates its contents immediately. The card retains the supplied
		/// array rather than a copy, so do not modify it after validation.
		/// </remarks>
		/// <value>The encoded image bytes, or <see langword="null"/> when no replacement was supplied.</value>
		/// <exception cref="InvalidDataException">
		/// The portrait is damaged, exceeds the supported size, or is neither JPEG nor PNG.
		/// </exception>
		public byte[]? Photo {
			get;
			init {
				if (value != null)
					ContactCardImport.GetPhotoMediaType (value);

				field = value;
			}
		}

		/// <summary>
		/// Gets whether the provider removed this identity.
		/// </summary>
		/// <remarks>
		/// When unspecified, an empty address list denotes deletion. Explicitly set this to
		/// <see langword="false"/> for a phone-only contact.
		/// </remarks>
		/// <value>True to delete the cached card; false to save it even if it has no mailbox.</value>
		public bool IsDeleted {
			get { return deleted ?? Addresses.Count == 0; }
			init { deleted = value; }
		}

		/// <summary>
		/// Gets the provider's display name, independent of any mailbox.
		/// </summary>
		/// <value>The supplied name, or an empty string if the card has no display name.</value>
		public string DisplayName { get; init; } = string.Empty;

		/// <summary>
		/// Gets the provider's structured given name, or an empty string.
		/// </summary>
		/// <value>The given-name component, not inferred from the display name.</value>
		public string GivenName { get; init; } = string.Empty;

		/// <summary>
		/// Gets the provider's structured family name, or an empty string.
		/// </summary>
		/// <value>The surname as supplied, including any prefixes or spaces.</value>
		public string FamilyName { get; init; } = string.Empty;

		/// <summary>
		/// Gets the provider's company name, or an empty string.
		/// </summary>
		/// <value>The organization associated with the contact.</value>
		public string Company { get; init; } = string.Empty;

		/// <summary>
		/// Gets the contact's work location, or an empty string when unavailable.
		/// </summary>
		/// <value>The office or site description, separate from the postal addresses.</value>
		public string WorkLocation { get; init; } = string.Empty;

		/// <summary>
		/// Gets the pronunciation of the company name, or an empty string when unavailable.
		/// </summary>
		/// <value>The phonetic spelling supplied for <see cref="Company"/>.</value>
		public string CompanyNamePronunciation { get; init; } = string.Empty;

		/// <summary>
		/// Gets labels for mailboxes in <see cref="Addresses"/>, matched without regard to case.
		/// </summary>
		/// <remarks>
		/// The addresses themselves come from <see cref="Addresses"/>. Adding a labeled field
		/// without a corresponding mailbox does not add a recipient.
		/// </remarks>
		/// <value>Fields whose values are email addresses. Unlabeled mailboxes are saved as <c>Email</c>.</value>
		public IReadOnlyList<ContactField> EmailFields { get; init; } = [];

		/// <summary>
		/// Gets the contact's labeled phone numbers in provider order.
		/// </summary>
		/// <value>Phone numbers as text with their type or custom label, or an empty list.</value>
		public IReadOnlyList<ContactField> Phones { get; init; } = [];

		/// <summary>
		/// Gets the contact's labeled postal addresses in provider order.
		/// </summary>
		/// <value>Formatted addresses with optional <see cref="ContactField.Parts"/>, or an empty list.</value>
		public IReadOnlyList<ContactField> PostalAddresses { get; init; } = [];

		/// <summary>
		/// Gets the contact's job title, or an empty string when unavailable.
		/// </summary>
		/// <value>The role the contact holds at the organization.</value>
		public string JobTitle { get; init; } = string.Empty;

		/// <summary>
		/// Gets the contact's department, or an empty string when unavailable.
		/// </summary>
		/// <value>The organizational unit within <see cref="Company"/>.</value>
		public string Department { get; init; } = string.Empty;

		/// <summary>
		/// Gets the birthday as an ISO date or timestamp, --MM-dd without a year, or other partial or free-text provider data.
		/// </summary>
		/// <value>The original date text, or an empty string if the birthday is unknown.</value>
		public string Birthday { get; init; } = string.Empty;

		/// <summary>
		/// Gets the anniversary supplied by the provider, including a yearless date when supported.
		/// </summary>
		/// <value>The anniversary text, or an empty string if not supplied.</value>
		public string Anniversary { get; init; } = string.Empty;

		/// <summary>
		/// Gets the name of the contact's significant other.
		/// </summary>
		/// <value>The partner's name, or an empty string if not supplied.</value>
		public string SignificantOther { get; init; } = string.Empty;

		/// <summary>
		/// Gets the contact's labeled websites in provider order.
		/// </summary>
		/// <value>Web addresses as text with their display labels, or an empty list.</value>
		public IReadOnlyList<ContactField> Websites { get; init; } = [];

		/// <summary>
		/// Gets the contact's notes, including line breaks.
		/// </summary>
		/// <value>Free-form text, or an empty string if the contact has no notes.</value>
		public string Notes { get; init; } = string.Empty;

		/// <summary>
		/// Gets the contact's creation time when supplied by the provider.
		/// </summary>
		/// <value>The original creation instant, or <see langword="null"/> to keep the cached first-seen time.</value>
		public DateTimeOffset? CreatedAt { get; init; }
	}

	/// <summary>
	/// A completed provider refresh and the cursor identifying its resulting snapshot.
	/// </summary>
	/// <remarks>
	/// Contact changes and any complete group snapshots are applied together. A failed group download need
	/// not discard a successful contact refresh.
	/// </remarks>
	/// <param name="ReplaceAll">True to replace the provider contacts; false to apply incremental changes.</param>
	/// <param name="Changes">The contact updates and deletions to apply.</param>
	/// <param name="Cursor">The synchronization cursor after applying the changes.</param>
	public sealed record ContactSyncBatch (bool ReplaceAll, IReadOnlyList<ContactChange> Changes, string Cursor)
	{
		/// <summary>
		/// Gets a complete list snapshot, or <see langword="null"/> to retain the last successful download.
		/// </summary>
		/// <remarks>
		/// An empty snapshot removes provider lists. It does not remove device groups.
		/// </remarks>
		/// <value>All downloaded recipient lists, or <see langword="null"/> if lists were not refreshed.</value>
		public IReadOnlyList<ContactGroup>? Lists { get; init; }

		/// <summary>
		/// Gets the Microsoft master categories, or <see langword="null"/> to leave categories untouched.
		/// </summary>
		/// <remarks>
		/// An empty snapshot clears provider category definitions. Contact assignments arrive separately with
		/// the contact changes.
		/// </remarks>
		/// <value>The complete category definitions, or <see langword="null"/> if no snapshot was obtained.</value>
		public IReadOnlyList<ContactGroup>? Categories { get; init; }
	}

	/// <summary>
	/// A person from a provider snapshot or the local address book, including all of their email addresses.
	/// </summary>
	/// <remarks>
	/// A saved card is identified by its address book and contact ID, not by its display name or
	/// any one address. A standalone list recipient uses an empty ID for display only.
	/// </remarks>
	/// <param name="Id">The contact ID within the address book, or an empty string for a display-only row.</param>
	/// <param name="Name">The name to display for this contact.</param>
	/// <param name="Addresses">The contact's email addresses in display order.</param>
	public sealed record CachedContact (string Id, string Name, IReadOnlyList<string> Addresses)
	{
		/// <summary>
		/// Identifies the mailbox that supplied this contact, or <see cref="Guid.Empty"/> for a local contact.
		/// </summary>
		/// <value>The address book in which <see cref="Id"/> identifies the card.</value>
		public Guid AccountId { get; init; }

		/// <summary>
		/// Gets the saved display name before any fallback to a mailbox, company or placeholder.
		/// </summary>
		/// <value>The stored name, which can be empty even when <see cref="Name"/> is not.</value>
		public string DisplayName { get; internal init; } = string.Empty;

		/// <summary>
		/// Identifies the durable local snapshot used to confirm an edit or deletion; null for provider contacts.
		/// </summary>
		/// <value>The opaque token that must still match the saved revision when applying a change.</value>
		internal string? LocalRevision { get; init; }

		/// <summary>
		/// Gets whether this device marks the contact as a favorite in this account.
		/// </summary>
		/// <value>True to prioritize this contact among equally ranked recipient matches.</value>
		public bool IsFavorite { get; init; }

		/// <summary>
		/// Gets whether a cached email address is available for composition.
		/// </summary>
		/// <value>True if <see cref="Addresses"/> contains at least one entry.</value>
		public bool HasEmailAddress {
			get { return Addresses.Count != 0; }
		}

		/// <summary>
		/// Gets the mailbox used when expanding a list, or <see langword="null"/> for a contact without email.
		/// </summary>
		/// <remarks>
		/// Provider cards display addresses alphabetically, but the first imported address is their list
		/// destination. Local cards retain the user's address order.
		/// </remarks>
		/// <value>The stored destination, falling back to the first address or <see langword="null"/> if none exist.</value>
		public string? PrimaryAddress {
			get { return field ?? Addresses.FirstOrDefault (); }
			internal init;
		}

		/// <summary>
		/// Gets the structured given name, or an empty string when unavailable.
		/// </summary>
		/// <value>The saved given-name component, independent of the display order.</value>
		public string GivenName { get; init; } = string.Empty;

		/// <summary>
		/// Gets the structured family name, or an empty string when unavailable.
		/// </summary>
		/// <value>The surname stored separately from the given name.</value>
		public string FamilyName { get; init; } = string.Empty;

		/// <summary>
		/// Gets the company name, or an empty string when unavailable.
		/// </summary>
		/// <value>The organization that can serve as a display name for an otherwise unnamed card.</value>
		public string Company { get; init; } = string.Empty;

		/// <summary>
		/// Gets the saved work location, or an empty string when unavailable.
		/// </summary>
		/// <value>The office or site description rather than a formatted postal address.</value>
		public string WorkLocation { get; init; } = string.Empty;

		/// <summary>
		/// Gets the saved pronunciation of the company name, or an empty string when unavailable.
		/// </summary>
		/// <value>The phonetic spelling of <see cref="Company"/>.</value>
		public string CompanyNamePronunciation { get; init; } = string.Empty;

		/// <summary>
		/// Gets the cached mailboxes in address order, with "Email" for an unspecified label.
		/// </summary>
		/// <value>One labeled field per entry in <see cref="Addresses"/> on a saved card.</value>
		public IReadOnlyList<ContactField> EmailFields { get; init; } = [];

		/// <summary>
		/// Gets the contact's cached, labeled phone numbers in provider order.
		/// </summary>
		/// <value>Phone numbers with their original formatting and labels, or an empty list.</value>
		public IReadOnlyList<ContactField> Phones { get; init; } = [];

		/// <summary>
		/// Gets the contact's cached, labeled postal addresses in provider order.
		/// </summary>
		/// <value>The formatted addresses and any saved address components, or an empty list.</value>
		public IReadOnlyList<ContactField> PostalAddresses { get; init; } = [];

		/// <summary>
		/// Gets the cached job title, or an empty string when unavailable.
		/// </summary>
		/// <value>The contact's role at the saved organization.</value>
		public string JobTitle { get; init; } = string.Empty;

		/// <summary>
		/// Gets the cached department, or an empty string when unavailable.
		/// </summary>
		/// <value>The organizational unit within <see cref="Company"/>.</value>
		public string Department { get; init; } = string.Empty;

		/// <summary>
		/// Gets the cached birthday as an ISO date or timestamp, --MM-dd without a year, or other partial or free-text provider data.
		/// </summary>
		/// <value>The saved date text, or an empty string if no birthday was recorded.</value>
		public string Birthday { get; init; } = string.Empty;

		/// <summary>
		/// Gets the cached anniversary date.
		/// </summary>
		/// <value>Date text that may omit the year, or an empty string if unknown.</value>
		public string Anniversary { get; init; } = string.Empty;

		/// <summary>
		/// Gets the cached name of the contact's significant other.
		/// </summary>
		/// <value>The partner's name, or an empty string if not recorded.</value>
		public string SignificantOther { get; init; } = string.Empty;

		/// <summary>
		/// Gets the contact's cached, labeled websites in provider order.
		/// </summary>
		/// <value>The saved web address strings and their labels, or an empty list.</value>
		public IReadOnlyList<ContactField> Websites { get; init; } = [];

		/// <summary>
		/// Gets the contact's cached notes, including line breaks.
		/// </summary>
		/// <value>The saved free-form text, or an empty string if no notes were recorded.</value>
		public string Notes { get; init; } = string.Empty;

		/// <summary>
		/// Gets the provider creation time, or when this device first cached the contact.
		/// </summary>
		/// <remarks>
		/// For older caches without a recorded date, the migration time stands in until a provider creation time is available.
		/// </remarks>
		/// <value>The creation or first-seen timestamp in UTC, not the time of the last edit.</value>
		public DateTimeOffset AddedAt { get; init; }
	}

	public sealed partial class AccountBook
	{
		static void CreateContactSchema (SqliteCommand cmd)
		{
			cmd.CommandText = """
				CREATE TABLE contact_grants (id TEXT PRIMARY KEY NOT NULL, credential BLOB NOT NULL, cursor TEXT NOT NULL);
				CREATE TABLE contact_addresses (id TEXT NOT NULL, contact TEXT NOT NULL, address TEXT NOT NULL,
					name TEXT NOT NULL, address_key TEXT NOT NULL, name_key TEXT NOT NULL, PRIMARY KEY (id, contact, address_key));
				""";
			cmd.ExecuteNonQuery ();
			CreateContactDetails (cmd);
		}

		static void CreateContactDetails (SqliteCommand cmd)
		{
			// Older caches have no first-seen date. Initialize them once, then backfill from the provider.
			cmd.CommandText = """
				CREATE TABLE contact_details (id TEXT NOT NULL, contact TEXT NOT NULL, given_name TEXT NOT NULL,
					family_name TEXT NOT NULL, company TEXT NOT NULL, added_at INTEGER NOT NULL,
					display_name TEXT NOT NULL DEFAULT '', favorite INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (id, contact));
				INSERT INTO contact_details (id,contact,given_name,family_name,company,added_at)
					SELECT DISTINCT id,contact,'','','',$now FROM contact_addresses;
				""";
			cmd.Parameters.AddWithValue ("$now", DateTimeOffset.UtcNow.UtcTicks);
			cmd.ExecuteNonQuery ();
		}

		static bool HasContactFavorites (SqliteCommand cmd)
		{
			cmd.CommandText = "SELECT 1 FROM pragma_table_info('contact_details') WHERE name='favorite'";
			return cmd.ExecuteScalar () != null;
		}

		static void UpgradeContactDetails (SqliteCommand cmd)
		{
			cmd.CommandText = """
				ALTER TABLE contact_details ADD COLUMN display_name TEXT NOT NULL DEFAULT '';
				ALTER TABLE contact_details ADD COLUMN favorite INTEGER NOT NULL DEFAULT 0;
				""";
			cmd.ExecuteNonQuery ();
		}

		static void AddContactFields (SqliteCommand cmd)
		{
			cmd.CommandText = """
				ALTER TABLE contact_addresses ADD COLUMN label TEXT NOT NULL DEFAULT 'Email';
				ALTER TABLE contact_details ADD COLUMN phones TEXT NOT NULL DEFAULT '[]';
				ALTER TABLE contact_details ADD COLUMN postal_addresses TEXT NOT NULL DEFAULT '[]';
				ALTER TABLE contact_details ADD COLUMN job_title TEXT NOT NULL DEFAULT '';
				ALTER TABLE contact_details ADD COLUMN department TEXT NOT NULL DEFAULT '';
				""";
			cmd.ExecuteNonQuery ();
		}

		static void AddContactPersonalDetails (SqliteCommand cmd)
		{
			cmd.CommandText = """
				ALTER TABLE contact_details ADD COLUMN birthday TEXT NOT NULL DEFAULT '';
				ALTER TABLE contact_details ADD COLUMN websites TEXT NOT NULL DEFAULT '[]';
				ALTER TABLE contact_details ADD COLUMN notes TEXT NOT NULL DEFAULT '';
				UPDATE contact_grants SET cursor='';
				PRAGMA user_version=6;
				""";
			cmd.ExecuteNonQuery ();
		}

		static string SerializeFields (IReadOnlyList<ContactField> fields)
		{
			return JsonSerializer.Serialize (fields.Where (field => !string.IsNullOrWhiteSpace (field.Value)).ToArray (), StorageJson.Default.ContactFieldArray);
		}

		SqliteConnection OpenWithContacts ()
		{
			var db = Open ();
			try {
				using var cmd = db.CreateCommand ();
				cmd.CommandText = "ATTACH DATABASE $path AS contacts";
				cmd.Parameters.AddWithValue ("$path", Path.Combine (directory, "contacts.db"));
				cmd.ExecuteNonQuery ();

				cmd.CommandText = "PRAGMA contacts.user_version";
				long version = (long) cmd.ExecuteScalar ()!;

				if (version is 0 or 1 or 2 or 3 or 4) {
					using var transaction = db.BeginTransaction ();

					cmd.Transaction = transaction;
					version = (long) cmd.ExecuteScalar ()!;

					if (version == 0) {
						CreateContactsCache (cmd);
						version = 1;
					}

					cmd.CommandText = "PRAGMA contacts.application_id";

					if ((long) cmd.ExecuteScalar ()! != ContactsApplicationId)
						throw new InvalidDataException ("Unrecognized contacts.db; preserve the file for recovery.");

					if (version == 1) {
						cmd.CommandText = """
							ALTER TABLE contacts.details ADD COLUMN anniversary TEXT NOT NULL DEFAULT '';
							ALTER TABLE contacts.details ADD COLUMN significant_other TEXT NOT NULL DEFAULT '';
							PRAGMA contacts.user_version=2;
							""";
						cmd.ExecuteNonQuery ();
						version = 2;
					}

					if (version == 2) {
						cmd.CommandText = """
							ALTER TABLE contacts.details ADD COLUMN work_location TEXT NOT NULL DEFAULT '';
							ALTER TABLE contacts.details ADD COLUMN company_name_pronunciation TEXT NOT NULL DEFAULT '';
							UPDATE main.contact_grants SET cursor='';
							PRAGMA contacts.user_version=3;
							""";
						cmd.ExecuteNonQuery ();
						version = 3;
					}

					if (version == 3) {
						CreateContactGroups (cmd, "contacts");
						cmd.CommandText = "UPDATE main.contact_grants SET cursor=''; PRAGMA contacts.user_version=4;";
						cmd.ExecuteNonQuery ();
						version = 4;
					}

					if (version == 4) {
						cmd.CommandText = "ALTER TABLE contacts.contact_groups ADD COLUMN description TEXT NOT NULL DEFAULT ''; PRAGMA contacts.user_version=5;";
						cmd.ExecuteNonQuery ();
						version = 5;
					}

					transaction.Commit ();
				}

				if (version != 5)
					throw new NotSupportedException ($"Unsupported contacts.db version {version}. Preserve the file and start with a new contacts cache.");

				cmd.Transaction = null;
				cmd.CommandText = "PRAGMA contacts.application_id";

				if ((long) cmd.ExecuteScalar ()! != ContactsApplicationId)
					throw new InvalidDataException ("Unrecognized contacts.db; preserve the file for recovery.");

				return db;
			} catch {
				db.Dispose ();
				throw;
			}
		}

		const int ContactsApplicationId = 0x444D4342; // "DMCB": Doodle Mail Contacts Book.

		static void CreateContactsCache (SqliteCommand cmd)
		{
			cmd.CommandText = "SELECT 1 FROM contacts.sqlite_schema WHERE name NOT LIKE 'sqlite_%' LIMIT 1";

			if (cmd.ExecuteScalar () != null)
				throw new InvalidDataException ("Unrecognized contacts.db; preserve the file for recovery.");

			// Import the previous account-file cache once. Empty legacy tables remain for account schema compatibility.
			cmd.CommandText = $"""
				CREATE TABLE contacts.addresses (id TEXT NOT NULL, contact TEXT NOT NULL, address TEXT NOT NULL,
					name TEXT NOT NULL, address_key TEXT NOT NULL, name_key TEXT NOT NULL, label TEXT NOT NULL DEFAULT 'Email',
					PRIMARY KEY (id, contact, address_key));
				CREATE TABLE contacts.details (id TEXT NOT NULL, contact TEXT NOT NULL, given_name TEXT NOT NULL,
					family_name TEXT NOT NULL, company TEXT NOT NULL, added_at INTEGER NOT NULL,
					display_name TEXT NOT NULL DEFAULT '', favorite INTEGER NOT NULL DEFAULT 0,
					phones TEXT NOT NULL DEFAULT '[]', postal_addresses TEXT NOT NULL DEFAULT '[]',
					job_title TEXT NOT NULL DEFAULT '', department TEXT NOT NULL DEFAULT '', birthday TEXT NOT NULL DEFAULT '',
					websites TEXT NOT NULL DEFAULT '[]', notes TEXT NOT NULL DEFAULT '', PRIMARY KEY (id, contact));
				INSERT INTO contacts.addresses SELECT id,contact,address,name,address_key,name_key,label FROM main.contact_addresses;
				INSERT INTO contacts.details SELECT id,contact,given_name,family_name,company,added_at,display_name,favorite,
					phones,postal_addresses,job_title,department,birthday,websites,notes FROM main.contact_details;
				DELETE FROM main.contact_addresses;
				DELETE FROM main.contact_details;
				UPDATE main.contact_grants SET cursor='';
				PRAGMA contacts.application_id={ContactsApplicationId};
				PRAGMA contacts.user_version=1;
				""";
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Reads the protected contacts credential and last committed cursor, or null if suggestions are disabled.
		/// </summary>
		/// <remarks>
		/// Retain both values unchanged for the comparison in <see cref="ApplyContactSync"/>.
		/// An empty cursor indicates that the next refresh must start from a full snapshot.
		/// </remarks>
		/// <param name="id">The account that authorized contact suggestions.</param>
		/// <returns>The caller-protected bytes and cursor, or <see langword="null"/> if the account has no grant.</returns>
		/// <exception cref="SqliteException">
		/// The account database or contact cache could not be opened or read.
		/// </exception>
		public (byte[] Credential, string Cursor)? ReadContactGrant (Guid id)
		{
			using var db = OpenWithContacts ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT credential,cursor FROM contact_grants WHERE id=$id";
			cmd.Parameters.AddWithValue ("$id", id);

			using var reader = cmd.ExecuteReader ();
			return reader.Read () ? ((byte[]) reader[0], reader.GetString (1)) : null;
		}

		/// <summary>
		/// Commits a completed contact refresh together with its protected credential and continuation cursor.
		/// </summary>
		/// <remarks>
		/// A null expected grant opts in an existing profile. A refresh whose grant has been removed or
		/// superseded is discarded, so an in-flight download cannot undo opt-out or restore a deleted account.
		/// Cancellation before commit keeps the previous snapshot intact.
		/// </remarks>
		/// <param name="id">The account whose provider contacts were downloaded.</param>
		/// <param name="expected">The grant read before the download, or <see langword="null"/> to enable suggestions.</param>
		/// <param name="credential">The caller-protected credential to save with the new cursor.</param>
		/// <param name="batch">The completed snapshot or incremental changes and any refreshed groups.</param>
		/// <param name="cancellationToken">Checked between contact updates and before committing the transaction.</param>
		/// <returns>True if committed; false if the account or grant no longer matches the expected state.</returns>
		/// <exception cref="ArgumentException">
		/// An incremental batch was supplied without an existing grant.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The cache is unrecognized or a group is local, belongs to another account or has the wrong kind.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was observed while applying the batch. No changes from the batch were committed.
		/// </exception>
		/// <exception cref="SqliteException">
		/// The databases could not be opened or the refresh could not be committed.
		/// </exception>
		public bool ApplyContactSync (Guid id, (byte[] Credential, string Cursor)? expected, byte[] credential,
			ContactSyncBatch batch, CancellationToken cancellationToken)
		{
			using var db = OpenWithContacts ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$credential", credential);
			cmd.Parameters.AddWithValue ("$cursor", batch.Cursor);

			if (expected is { } prior) {
				cmd.CommandText = "UPDATE contact_grants SET credential=$credential,cursor=$cursor WHERE id=$id AND credential=$prior AND cursor=$previous";
				cmd.Parameters.AddWithValue ("$prior", prior.Credential);
				cmd.Parameters.AddWithValue ("$previous", prior.Cursor);
			} else {
				if (!batch.ReplaceAll)
					throw new ArgumentException ("Enabling suggestions requires a complete snapshot.", nameof (batch));

				cmd.CommandText = "INSERT OR IGNORE INTO contact_grants SELECT id,$credential,$cursor FROM profiles WHERE id=$id";
			}

			if (cmd.ExecuteNonQuery () != 1)
				return false;

			if (batch.ReplaceAll) {
				cmd.CommandText = """
					CREATE TEMP TABLE remaining_contacts (contact TEXT PRIMARY KEY NOT NULL);
					INSERT INTO remaining_contacts SELECT contact FROM contacts.details WHERE id=$id;
					DELETE FROM contacts.addresses WHERE id=$id;
					""";
				cmd.ExecuteNonQuery ();
			}

			var contact = cmd.Parameters.Add ("$contact", SqliteType.Text);
			var name = cmd.Parameters.Add ("$name", SqliteType.Text);
			var address = cmd.Parameters.Add ("$address", SqliteType.Text);
			var nameKey = cmd.Parameters.Add ("$nameKey", SqliteType.Text);
			var addressKey = cmd.Parameters.Add ("$addressKey", SqliteType.Text);
			var given = cmd.Parameters.Add ("$given", SqliteType.Text);
			var family = cmd.Parameters.Add ("$family", SqliteType.Text);
			var company = cmd.Parameters.Add ("$company", SqliteType.Text);
			var created = cmd.Parameters.Add ("$created", SqliteType.Integer);
			var display = cmd.Parameters.Add ("$display", SqliteType.Text);
			var label = cmd.Parameters.Add ("$label", SqliteType.Text);
			var phones = cmd.Parameters.Add ("$phones", SqliteType.Text);
			var postal = cmd.Parameters.Add ("$postal", SqliteType.Text);
			var title = cmd.Parameters.Add ("$title", SqliteType.Text);
			var department = cmd.Parameters.Add ("$department", SqliteType.Text);
			var workLocation = cmd.Parameters.Add ("$workLocation", SqliteType.Text);
			var pronunciation = cmd.Parameters.Add ("$pronunciation", SqliteType.Text);
			var birthday = cmd.Parameters.Add ("$birthday", SqliteType.Text);
			var anniversary = cmd.Parameters.Add ("$anniversary", SqliteType.Text);
			var significantOther = cmd.Parameters.Add ("$significantOther", SqliteType.Text);
			var websites = cmd.Parameters.Add ("$websites", SqliteType.Text);
			var notes = cmd.Parameters.Add ("$notes", SqliteType.Text);
			cmd.Parameters.AddWithValue ("$now", DateTimeOffset.UtcNow.UtcTicks);

			foreach (var change in batch.Changes) {
				cancellationToken.ThrowIfCancellationRequested ();
				contact.Value = change.Id;
				cmd.CommandText = "DELETE FROM contacts.addresses WHERE id=$id AND contact=$contact";
				cmd.ExecuteNonQuery ();

				if (change.IsDeleted) {
					cmd.CommandText = "DELETE FROM contacts.details WHERE id=$id AND contact=$contact";
					cmd.ExecuteNonQuery ();
					continue;
				}

				if (batch.ReplaceAll) {
					cmd.CommandText = "DELETE FROM remaining_contacts WHERE contact=$contact";
					cmd.ExecuteNonQuery ();
				}

				cmd.CommandText = """
					INSERT INTO contacts.details (id,contact,given_name,family_name,company,added_at,display_name,phones,postal_addresses,
						job_title,department,birthday,websites,notes,anniversary,significant_other,work_location,company_name_pronunciation)
					VALUES ($id,$contact,$given,$family,$company,coalesce($created,$now),$display,$phones,$postal,$title,$department,
						$birthday,$websites,$notes,$anniversary,$significantOther,$workLocation,$pronunciation)
					ON CONFLICT (id,contact) DO UPDATE SET given_name=$given,family_name=$family,company=$company,
						added_at=coalesce($created,added_at),display_name=$display,phones=$phones,postal_addresses=$postal,
						job_title=$title,department=$department,birthday=$birthday,websites=$websites,notes=$notes,
						anniversary=$anniversary,significant_other=$significantOther,work_location=$workLocation,company_name_pronunciation=$pronunciation
					""";

				display.Value = change.DisplayName;
				given.Value = change.GivenName;
				family.Value = change.FamilyName;
				company.Value = change.Company;
				phones.Value = SerializeFields (change.Phones);
				postal.Value = SerializeFields (change.PostalAddresses);
				title.Value = change.JobTitle;
				department.Value = change.Department;
				workLocation.Value = change.WorkLocation;
				pronunciation.Value = change.CompanyNamePronunciation;
				birthday.Value = change.Birthday;
				anniversary.Value = change.Anniversary;
				significantOther.Value = change.SignificantOther;
				websites.Value = SerializeFields (change.Websites);
				notes.Value = change.Notes;
				created.Value = (object?) change.CreatedAt?.UtcTicks ?? DBNull.Value;
				cmd.ExecuteNonQuery ();

				if (change.GroupKeys != null) {
					cmd.CommandText = """
						DELETE FROM contacts.group_links WHERE id=$id AND contact=$contact AND synced=1;
						INSERT INTO contacts.group_links (id,group_key,contact,synced)
						SELECT DISTINCT $id,value,$contact,1 FROM json_each($keys);
						""";
					cmd.Parameters.AddWithValue ("$keys", JsonSerializer.Serialize (change.GroupKeys.ToArray (), StorageJson.Default.StringArray));
					cmd.ExecuteNonQuery ();
					cmd.Parameters.RemoveAt ("$keys");
				}

				cmd.CommandText = """
					INSERT OR REPLACE INTO contacts.addresses (id,contact,address,name,address_key,name_key,label)
					VALUES ($id,$contact,$address,$name,$addressKey,$nameKey,$label)
					""";

				var labels = new Dictionary<string, string> (StringComparer.OrdinalIgnoreCase);

				foreach (var field in change.EmailFields) {
					if (!string.IsNullOrWhiteSpace (field.Label) && !string.IsNullOrWhiteSpace (field.Value))
						labels.TryAdd (field.Value, field.Label);
				}

				foreach (var mailbox in change.Addresses) {
					if (string.IsNullOrWhiteSpace (mailbox.Address))
						continue;

					name.Value = mailbox.Name;
					address.Value = mailbox.Address;
					label.Value = labels.GetValueOrDefault (mailbox.Address, "Email");
					nameKey.Value = mailbox.Name.ToUpperInvariant ();
					addressKey.Value = mailbox.Address.ToUpperInvariant ();
					cmd.ExecuteNonQuery ();
				}
			}

			if (batch.ReplaceAll) {
				cmd.CommandText = "DELETE FROM contacts.details WHERE id=$id AND contact IN (SELECT contact FROM remaining_contacts)";
				cmd.ExecuteNonQuery ();
			}

			if (batch.Lists != null)
				ReplaceGroups (db, transaction, id, batch.Lists, false);

			if (batch.Categories != null)
				ReplaceGroups (db, transaction, id, batch.Categories, true);

			cancellationToken.ThrowIfCancellationRequested ();

			transaction.Commit ();

			return true;
		}

		/// <summary>
		/// Removes the local suggestions and authorization for one account without modifying provider contacts.
		/// </summary>
		/// <remarks>
		/// The grant, cached cards and account groups are removed together. The independent local
		/// address book is not cleared.
		/// </remarks>
		/// <param name="id">The account for which to disable contact suggestions.</param>
		/// <exception cref="SqliteException">
		/// The grant and cached contacts could not be removed together.
		/// </exception>
		public void ClearContacts (Guid id)
		{
			using var db = OpenWithContacts ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "DELETE FROM contact_grants WHERE id=$id; DELETE FROM contacts.addresses WHERE id=$id; DELETE FROM contacts.details WHERE id=$id; DELETE FROM contacts.contact_groups WHERE id=$id";
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.ExecuteNonQuery ();
			transaction.Commit ();
		}

		/// <summary>
		/// Lists all cached people in one account, including those without a mailbox.
		/// </summary>
		/// <remarks>
		/// Each card appears once, with addresses sorted by mailbox rather than import order.
		/// Use <see cref="CachedContact.PrimaryAddress"/> for list expansion.
		/// </remarks>
		/// <param name="id">The account whose provider cache to read.</param>
		/// <returns>A snapshot sorted by display name, ignoring case in the current culture.</returns>
		/// <exception cref="SqliteException">
		/// The contact cache could not be opened or read.
		/// </exception>
		public IReadOnlyList<CachedContact> ListContacts (Guid id)
		{
			using var db = OpenWithContacts ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"""
				SELECT {ContactColumns},NULL,first_value(address) OVER (PARTITION BY contact ORDER BY addresses.rowid)
				FROM contacts.details LEFT JOIN contacts.addresses USING (id,contact) WHERE id=$id ORDER BY contact,address_key
				""";
			cmd.Parameters.AddWithValue ("$id", id);

			return ReadPeople (cmd, id);
		}

		const string ContactColumns = """
			contact,coalesce(nullif(display_name,''),nullif(trim(name),''),nullif(trim(given_name || ' ' || family_name),''),
				address,nullif(company,''),'Unnamed contact'),address,given_name,family_name,company,added_at,favorite,
				label,phones,postal_addresses,job_title,department,birthday,websites,notes,anniversary,significant_other,work_location,company_name_pronunciation,display_name
			""";

		static IReadOnlyList<CachedContact> ReadPeople (SqliteCommand cmd, Guid id)
		{
			using var reader = cmd.ExecuteReader ();
			var contacts = new List<CachedContact> ();
			List<string>? addresses = null;
			List<ContactField>? emails = null;
			string? previous = null;

			while (reader.Read ()) {
				string contact = reader.GetString (0);

				if (contact != previous) {
					addresses = new List<string> ();
					emails = new List<ContactField> ();
					contacts.Add (new CachedContact (contact, reader.GetString (1), addresses) {
						AccountId = id, GivenName = reader.GetString (3), FamilyName = reader.GetString (4),
						Company = reader.GetString (5), AddedAt = new DateTimeOffset (reader.GetInt64 (6), TimeSpan.Zero),
						IsFavorite = reader.GetBoolean (7), EmailFields = emails,
						Phones = JsonSerializer.Deserialize (reader.GetString (9), StorageJson.Default.ContactFieldArray)!,
						PostalAddresses = JsonSerializer.Deserialize (reader.GetString (10), StorageJson.Default.ContactFieldArray)!,
						JobTitle = reader.GetString (11), Department = reader.GetString (12),
						Birthday = reader.GetString (13), Websites = JsonSerializer.Deserialize (reader.GetString (14), StorageJson.Default.ContactFieldArray)!,
						Notes = reader.GetString (15), Anniversary = reader.GetString (16), SignificantOther = reader.GetString (17),
						WorkLocation = reader.GetString (18), CompanyNamePronunciation = reader.GetString (19),
						DisplayName = reader.GetString (20), LocalRevision = reader.IsDBNull (21) ? null : reader.GetString (21),
						PrimaryAddress = id == Guid.Empty || reader.IsDBNull (22) ? null : reader.GetString (22)
					});
					previous = contact;
				}

				if (!reader.IsDBNull (2)) {
					var address = reader.GetString (2);

					addresses!.Add (address);
					emails!.Add (new ContactField (reader.GetString (8), address));
				}
			}

			return contacts.OrderBy (person => person.Name, StringComparer.CurrentCultureIgnoreCase).ToArray ();
		}

		/// <summary>
		/// Sets a local favorite without modifying the provider contact or its synchronization cursor.
		/// </summary>
		/// <remarks>
		/// Use <see cref="SetLocalContactFavorite"/> instead for a card in the independent local address book.
		/// </remarks>
		/// <param name="accountId">The account whose provider cache contains the card.</param>
		/// <param name="contactId">The provider's card ID within that account.</param>
		/// <param name="favorite">True to mark the card as a favorite; false to remove the mark.</param>
		/// <returns>True when the cached contact existed and its favorite state changed.</returns>
		/// <exception cref="SqliteException">
		/// The contact cache could not be updated.
		/// </exception>
		public bool SetContactFavorite (Guid accountId, string contactId, bool favorite)
		{
			using var db = OpenWithContacts ();

			return SetContactFavorites (db, accountId, [contactId], favorite) != 0;
		}

		/// <summary>
		/// Sets the favorite state of the specified contacts together, without contacting a provider.
		/// </summary>
		/// <remarks>
		/// Missing IDs and contacts already in the requested state are skipped. Changed local cards
		/// receive a new revision, invalidating older snapshots used to confirm edits.
		/// </remarks>
		/// <param name="accountId">The contacts' mailbox, or <see cref="Guid.Empty"/> for Local Contacts.</param>
		/// <param name="contactIds">The identifiers in that address book.</param>
		/// <param name="favorite">The desired favorite state.</param>
		/// <returns>The number of contacts whose state changed.</returns>
		public int SetContactFavorites (Guid accountId, IReadOnlyList<string> contactIds, bool favorite)
		{
			using var db = accountId == Guid.Empty ? OpenLocalContacts () : OpenWithContacts ();

			return SetContactFavorites (db, accountId == Guid.Empty ? null : accountId, contactIds, favorite);
		}

		static int SetContactFavorites (SqliteConnection db, Guid? accountId, IReadOnlyList<string> contactIds, bool favorite)
		{
			using var cmd = db.CreateCommand ();

			if (accountId.HasValue) {
				cmd.CommandText = "UPDATE contacts.details SET favorite=$favorite WHERE id=$id AND contact IN (SELECT value FROM json_each($contacts)) AND favorite<>$favorite";
				cmd.Parameters.AddWithValue ("$id", accountId.Value);
			} else {
				cmd.CommandText = "UPDATE people SET favorite=$favorite,revision=$revision WHERE contact IN (SELECT value FROM json_each($contacts)) AND favorite<>$favorite";
				cmd.Parameters.AddWithValue ("$revision", Guid.NewGuid ().ToString ("N"));
			}
			cmd.Parameters.AddWithValue ("$contacts", JsonSerializer.Serialize (contactIds.ToArray (), StorageJson.Default.StringArray));
			cmd.Parameters.AddWithValue ("$favorite", favorite);

			return cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Finds up to ten distinct mailboxes in the selected account.
		/// </summary>
		/// <remarks>
		/// Exact email addresses precede prefix matches, then substring matches; favorites come first
		/// within each group. Use <see cref="SearchRecipientContacts"/> to include the local address book.
		/// </remarks>
		/// <param name="id">The account whose cached provider addresses to search.</param>
		/// <param name="query">Text to find in a mailbox name or address, ignoring case and outer whitespace.</param>
		/// <returns>The ranked suggestions, or an empty list for a blank query or no matches.</returns>
		/// <exception cref="SqliteException">
		/// The contact cache could not be searched.
		/// </exception>
		public IReadOnlyList<ContactAddress> SearchContacts (Guid id, string query)
		{
			return SearchMailboxes (id, query, false);
		}

		/// <summary>
		/// Searches the local address book and the selected account's cached contacts without contacting a provider.
		/// </summary>
		/// <remarks>
		/// Matching ignores case and collapses duplicate addresses across both sources. A blank query
		/// returns no suggestions without opening either address book.
		/// </remarks>
		/// <param name="id">The sending account whose cache to include alongside local contacts.</param>
		/// <param name="query">Text to find in a mailbox name or address.</param>
		/// <returns>Up to ten distinct mailboxes, ranked by match quality, then favorite status and name.</returns>
		/// <exception cref="SqliteException">
		/// The local address book or account cache could not be searched.
		/// </exception>
		public IReadOnlyList<ContactAddress> SearchRecipientContacts (Guid id, string query)
		{
			return SearchMailboxes (id, query, true);
		}

		/// <summary>
		/// Reads distinct mailbox addresses without loading contact cards or contacting a provider.
		/// </summary>
		/// <param name="id">The account whose cached addresses to read, or an empty ID for local contacts.</param>
		/// <param name="cancellationToken">Cancels the address scan.</param>
		/// <returns>A case-insensitive snapshot of the addresses in that book.</returns>
		public IReadOnlySet<string> ReadContactAddresses (Guid id, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			using var db = id == Guid.Empty ? OpenLocalContacts () : OpenWithContacts ();
			using var cmd = db.CreateCommand ();
			var addresses = new HashSet<string> (StringComparer.OrdinalIgnoreCase);

			if (id == Guid.Empty) {
				cmd.CommandText = "SELECT address FROM addresses";
			} else {
				cmd.CommandText = "SELECT address FROM contacts.addresses WHERE id=$id";
				cmd.Parameters.AddWithValue ("$id", id);
			}

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();
				addresses.Add (reader.GetString (0).Trim ());
			}

			return addresses;
		}

		/// <summary>
		/// Finds the full contact for an exact mailbox address, ignoring case.
		/// </summary>
		/// <remarks>
		/// Prefers the selected account's cached contact to a device-local contact and never contacts
		/// the provider. If several cards in one address book match, the first by contact ID wins.
		/// </remarks>
		/// <param name="id">Message account, or an empty ID to search only the local address book.</param>
		/// <param name="address">The email address, without a display name.</param>
		/// <returns>The matching contact with all of its addresses, or null if not found.</returns>
		public CachedContact? FindRecipientContact (Guid id, string address)
		{
			var key = address.Trim ().ToUpperInvariant ();

			if (id != Guid.Empty) {
				using var db = OpenWithContacts ();
				using var cmd = db.CreateCommand ();

				cmd.CommandText = $"""
					SELECT {ContactColumns},NULL,first_value(address) OVER (PARTITION BY contact ORDER BY addresses.rowid)
					FROM contacts.details JOIN contacts.addresses USING (id,contact)
					WHERE id=$id AND contact=(SELECT contact FROM contacts.addresses WHERE id=$id AND address_key=$key ORDER BY contact LIMIT 1)
					ORDER BY address_key
					""";
				cmd.Parameters.AddWithValue ("$id", id);
				cmd.Parameters.AddWithValue ("$key", key);

				if (ReadPeople (cmd, id).FirstOrDefault () is { } person)
					return person;
			}

			using var local = OpenLocalContacts ();
			using var query = local.CreateCommand ();

			query.CommandText = $"""
				SELECT {ContactColumns},revision FROM people JOIN addresses USING (contact)
				WHERE contact=(SELECT contact FROM addresses WHERE address_key=$key ORDER BY contact LIMIT 1)
				ORDER BY position
				""";
			query.Parameters.AddWithValue ("$key", key);

			return ReadPeople (query, Guid.Empty).FirstOrDefault ();
		}

		IReadOnlyList<ContactAddress> SearchMailboxes (Guid id, string query, bool includeLocal)
		{
			if (string.IsNullOrWhiteSpace (query))
				return [];

			using var db = OpenWithContacts ();
			using var cmd = db.CreateCommand ();
			string localRows = string.Empty;

			if (includeLocal) {
				AttachLocalContacts (cmd);
				localRows = """
					UNION ALL SELECT name,address,name_key,address_key,contact,favorite
					FROM local.addresses JOIN local.people USING (contact)
					""";
			}

			cmd.CommandText = $"""
				WITH candidates AS (
					SELECT name,address,name_key,address_key,contact,favorite
					FROM contacts.addresses JOIN contacts.details USING (id,contact) WHERE id=$id
					{localRows}
				), matches AS (
					SELECT name,address,name_key,address_key,contact,favorite, CASE WHEN address_key=$q THEN 0
						WHEN instr(name_key,$q)=1 OR instr(address_key,$q)=1 THEN 1 ELSE 2 END AS rank
					FROM candidates WHERE instr(name_key,$q)>0 OR instr(address_key,$q)>0
				), ranked AS (
					SELECT *, row_number() OVER (PARTITION BY address_key ORDER BY rank,favorite DESC,name='',name_key,contact) AS choice
					FROM matches
				)
				SELECT name,address FROM ranked WHERE choice=1 ORDER BY rank,favorite DESC,name='',name_key,address_key LIMIT 10
				""";
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$q", query.Trim ().ToUpperInvariant ());

			using var reader = cmd.ExecuteReader ();
			var result = new List<ContactAddress> ();

			while (reader.Read ())
				result.Add (new ContactAddress (reader.GetString (0), reader.GetString (1)));

			return result;
		}
	}
}
