// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage {
	/// <summary>
	/// A member of a contact list or category.
	/// </summary>
	/// <remarks>
	/// A reference follows the saved card. A standalone mailbox has no card ID. Outlook can supply both a
	/// card ID and separate routing information that must survive subsequent edits.
	/// </remarks>
	/// <param name="ContactId">The saved card ID, or an empty string for an unlinked recipient.</param>
	/// <param name="Address">The routing address, or an empty string for a card reference.</param>
	/// <param name="Name">The recipient name supplied with the address.</param>
	/// <param name="Type">The routing type, such as <c>contact</c> or <c>oneOff</c>.</param>
	/// <param name="MemberId">The Outlook member identifier, if supplied.</param>
	public sealed record ContactGroupMember (string ContactId, string Address = "", string Name = "", string Type = "contact", string MemberId = "")
	{
		/// <summary>
		/// Gets whether this membership follows a saved card instead of carrying its own routing information.
		/// </summary>
		/// <remarks>
		/// Only references are stored as links to cards. Other members retain their own routing details.
		/// </remarks>
		/// <value>True if a card ID is present but both the member ID and routing address are empty.</value>
		[System.Text.Json.Serialization.JsonIgnore]
		public bool IsReference {
			get { return ContactId.Length > 0 && MemberId.Length == 0 && Address.Length == 0; }
		}
	}

	/// <summary>
	/// A recipient list or a colored category in one address book.
	/// </summary>
	/// <remarks>
	/// The resource ID identifies the group to its provider. Use <see cref="Key"/> to match the group to
	/// memberships imported with contacts.
	/// </remarks>
	/// <param name="AccountId">The address book ID, or <see cref="Guid.Empty"/> for Local Contacts.</param>
	/// <param name="Id">The local identifier or provider resource ID.</param>
	/// <param name="Name">The display name of the list or category.</param>
	/// <param name="IsCategory">True for a category; false for a recipient list.</param>
	/// <param name="Color">The Outlook color preset, or <c>none</c> for no color.</param>
	public sealed record ContactGroup (Guid AccountId, string Id, string Name, bool IsCategory, string Color = "none")
	{
		/// <summary>
		/// Gets the private list description saved on this device, independent of provider updates.
		/// </summary>
		/// <remarks>
		/// Refreshing a provider list preserves the description by resource ID.
		/// </remarks>
		/// <value>The device's notes for the list, or an empty string if none were saved.</value>
		public string Description { get; init; } = string.Empty;

		/// <summary>
		/// Gets the version used to reject stale edits.
		/// </summary>
		/// <remarks>
		/// Device groups receive a new version on each save. Provider groups use the version supplied by the
		/// service, when available.
		/// </remarks>
		/// <value>An opaque revision identifier, or an empty string for an unversioned group.</value>
		public string Version { get; init; } = string.Empty;

		/// <summary>
		/// Gets the contact references and recipients in this group.
		/// </summary>
		/// <remarks>
		/// Categories contain only references and can include cards without email. Lists can also contain
		/// independently addressed recipients.
		/// </remarks>
		/// <value>The saved memberships, which may include more than one route to the same person.</value>
		public IReadOnlyList<ContactGroupMember> Members { get; init; } = [];

		/// <summary>
		/// Gets the key used to match group memberships.
		/// </summary>
		/// <remarks>
		/// Outlook stamps category names rather than master category IDs on contacts. Other groups use their
		/// resource IDs.
		/// </remarks>
		/// <value>The normalized category key for provider categories; otherwise, <see cref="Id"/>.</value>
		public string Key {
			get { return IsCategory && !IsLocal ? CategoryKey (Name) : Id; }
		}

		/// <summary>
		/// Gets whether the group is managed on this device.
		/// </summary>
		/// <remarks>
		/// This includes categories created for Google accounts, even though their contacts are synchronized.
		/// </remarks>
		/// <value>True for the local address book or a group whose ID begins with <c>local:</c>.</value>
		public bool IsLocal {
			get { return AccountId == Guid.Empty || Id.StartsWith ("local:", StringComparison.Ordinal); }
		}

		/// <summary>
		/// Gets whether this list can be expanded but not edited or deleted.
		/// </summary>
		/// <remarks>
		/// Google no longer allows contacts to be added back to its legacy system labels.
		/// </remarks>
		/// <value>True when the list is restricted to read-only use; otherwise, false.</value>
		public bool IsReadOnly { get; internal init; }

		/// <summary>
		/// Checks whether the reviewed group still matches the current snapshot.
		/// </summary>
		/// <remarks>
		/// The comparison includes the version, local description and routing details, but ignores member
		/// order.
		/// </remarks>
		/// <param name="current">The current group, or <see langword="null"/> if it no longer exists.</param>
		/// <returns>True if the snapshots match; otherwise, false.</returns>
		public bool Matches (ContactGroup? current)
		{
			return current != null && current.AccountId == AccountId && current.Id == Id && current.IsCategory == IsCategory &&
				current.IsReadOnly == IsReadOnly && current.Version == Version && current.Name == Name && current.Color == Color &&
				current.Description == Description && current.Members.ToHashSet ().SetEquals (Members);
		}

		/// <summary>
		/// Gets the case-insensitive key of an Outlook category.
		/// </summary>
		/// <remarks>
		/// A prefix distinguishes category names from other group identifiers in the same address book.
		/// </remarks>
		/// <param name="name">The category name stored on the contact.</param>
		/// <returns>The normalized membership key.</returns>
		public static string CategoryKey (string name)
		{
			return "category:" + name.ToUpperInvariant ();
		}
	}

	public sealed partial class AccountBook
	{
		/// <summary>
		/// Creates the group and membership tables for an address book.
		/// </summary>
		/// <remarks>
		/// A deletion trigger removes links to deleted cards without changing independently stored recipients.
		/// </remarks>
		/// <param name="cmd">The caller-owned command, already associated with the database.</param>
		/// <param name="schema">The database schema for the selected address book.</param>
		static void CreateContactGroups (SqliteCommand cmd, string schema)
		{
			bool local = schema != "contacts";

			cmd.CommandText = $"""
				CREATE TABLE IF NOT EXISTS {schema}.contact_groups (
					id TEXT NOT NULL, group_key TEXT NOT NULL, resource TEXT NOT NULL, name TEXT NOT NULL, name_key TEXT NOT NULL,
					category INTEGER NOT NULL, color TEXT NOT NULL, version TEXT NOT NULL, recipients TEXT NOT NULL,
					PRIMARY KEY (id,group_key));
				CREATE TABLE IF NOT EXISTS {schema}.group_links (
					id TEXT NOT NULL, group_key TEXT NOT NULL, contact TEXT NOT NULL, synced INTEGER NOT NULL,
					PRIMARY KEY (id,group_key,contact));
				CREATE INDEX IF NOT EXISTS {schema}.links_by_contact ON group_links (id,contact);
				CREATE TRIGGER IF NOT EXISTS {schema}.remove_contact_links AFTER DELETE ON {(local ? "people" : "details")}
				BEGIN
					DELETE FROM group_links WHERE {(local ? string.Empty : "id=OLD.id AND ")}contact=OLD.contact;
				END;
				""";
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Replaces one kind of provider group in the contact cache.
		/// </summary>
		/// <remarks>
		/// The caller commits the snapshot with the contact changes. Device groups and descriptions of
		/// surviving lists are preserved.
		/// </remarks>
		/// <param name="db">The open database connection owned by the caller.</param>
		/// <param name="transaction">The transaction that owns the group changes.</param>
		/// <param name="id">The mailbox ID.</param>
		/// <param name="groups">The complete provider snapshot for the requested kind.</param>
		/// <param name="categories">True to replace categories; false to replace lists.</param>
		/// <exception cref="InvalidDataException">
		/// A group is local, belongs to a different account or has the wrong kind.
		/// </exception>
		static void ReplaceGroups (SqliteConnection db, SqliteTransaction transaction, Guid id, IReadOnlyList<ContactGroup> groups, bool categories)
		{
			using var cmd = db.CreateCommand ();
			var descriptions = new Dictionary<string, string> ();

			cmd.Transaction = transaction;
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$category", categories);

			if (!categories) {
				cmd.CommandText = "SELECT resource,description FROM contacts.contact_groups WHERE id=$id AND category=0 AND description<>''";

				using var reader = cmd.ExecuteReader ();
				while (reader.Read ())
					descriptions.Add (reader.GetString (0), reader.GetString (1));
			}

			cmd.CommandText = "DELETE FROM contacts.contact_groups WHERE id=$id AND category=$category AND resource NOT LIKE 'local:%'";
			cmd.ExecuteNonQuery ();

			foreach (var group in groups) {
				if (group.AccountId != id || group.IsCategory != categories || group.IsLocal)
					throw new InvalidDataException ("Unexpected contact group in the provider response.");

				InsertGroup (db, transaction, descriptions.TryGetValue (group.Id, out var text) ? group with { Description = text } : group);
			}
		}

		/// <summary>
		/// Inserts a group and its independently routed recipients.
		/// </summary>
		/// <remarks>
		/// The caller stores card references separately in the membership table within the same transaction.
		/// </remarks>
		/// <param name="db">The open database connection owned by the caller.</param>
		/// <param name="transaction">The transaction that owns the group changes.</param>
		/// <param name="group">The group to insert.</param>
		static void InsertGroup (SqliteConnection db, SqliteTransaction transaction, ContactGroup group)
		{
			using var cmd = db.CreateCommand ();
			var schema = group.AccountId == Guid.Empty ? "main" : "contacts";
			var recipients = group.Members.Where (member => !member.IsReference);

			cmd.Transaction = transaction;
			cmd.CommandText = $"""
				INSERT INTO {schema}.contact_groups (id,group_key,resource,name,name_key,category,color,version,recipients,description)
				VALUES ($id,$key,$resource,$name,$nameKey,$category,$color,$version,$recipients,$description)
				""";
			cmd.Parameters.AddWithValue ("$id", group.AccountId);
			cmd.Parameters.AddWithValue ("$key", group.Key);
			cmd.Parameters.AddWithValue ("$resource", group.Id);
			cmd.Parameters.AddWithValue ("$name", group.Name);
			cmd.Parameters.AddWithValue ("$nameKey", group.Name.ToUpperInvariant ());
			cmd.Parameters.AddWithValue ("$category", group.IsCategory);
			cmd.Parameters.AddWithValue ("$color", group.Color);
			cmd.Parameters.AddWithValue ("$version", group.Version);
			cmd.Parameters.AddWithValue ("$description", group.Description);
			cmd.Parameters.AddWithValue ("$recipients", JsonSerializer.Serialize (recipients.ToArray (), StorageJson.Default.ContactGroupMemberArray));
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Reads all lists and categories from one address book without contacting a provider.
		/// </summary>
		/// <remarks>
		/// The snapshot includes populated legacy Google labels as read-only lists. Reading the groups does
		/// not expand card references into addresses.
		/// </remarks>
		/// <param name="id">The address book ID, or <see cref="Guid.Empty"/> for Local Contacts.</param>
		/// <returns>The lists and categories with their stored memberships.</returns>
		public IReadOnlyList<ContactGroup> ListContactGroups (Guid id)
		{
			using var db = id == Guid.Empty ? OpenLocalContacts () : OpenWithContacts ();
			using var cmd = db.CreateCommand ();

			return ReadGroups (cmd, id);
		}

		/// <summary>
		/// Reads group definitions and combines their stored recipients with contact links.
		/// </summary>
		/// <remarks>
		/// A name search returns at most five lists, preferring prefix matches. Without a search, both lists
		/// and categories are eligible.
		/// </remarks>
		/// <param name="cmd">The caller-owned command, already associated with the database.</param>
		/// <param name="id">The address book ID, or <see cref="Guid.Empty"/> for Local Contacts.</param>
		/// <param name="query">The list name fragment, or <see langword="null"/> to omit the name filter.</param>
		/// <param name="key">The exact membership key, or <see langword="null"/> to include all keys.</param>
		/// <returns>The matching groups in display order.</returns>
		static List<ContactGroup> ReadGroups (SqliteCommand cmd, Guid id, string? query = null, string? key = null)
		{
			var schema = id == Guid.Empty ? "main" : "contacts";
			var result = new List<ContactGroup> ();

			cmd.Parameters.Clear ();
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$query", (object?) query?.ToUpperInvariant () ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$key", (object?) key ?? DBNull.Value);

			// Google still reports legacy memberships on contacts even when there are no user-created lists.
			cmd.CommandText = $"""
				WITH legacy(group_key,name) AS (VALUES
					('contactGroups/family','Family'), ('contactGroups/friends','Friends'), ('contactGroups/coworkers','Coworkers')
				), groups AS (
					SELECT group_key,resource,name,name_key,category,color,version,recipients,description,0 AS read_only
					FROM {schema}.contact_groups WHERE id=$id
					UNION ALL
					SELECT group_key,group_key,name,upper(name),0,'none','','[]','',1 FROM legacy
					WHERE EXISTS (SELECT 1 FROM {schema}.group_links l WHERE l.id=$id AND l.group_key=legacy.group_key AND l.synced=1)
				)
				SELECT resource,name,category,color,version,recipients,description,
					(SELECT json_group_array(contact) FROM {schema}.group_links l WHERE l.id=$id AND l.group_key=g.group_key),read_only
				FROM groups g WHERE ($key IS NULL OR group_key=$key)
					AND ($query IS NULL OR (category=0 AND instr(name_key,$query)>0))
				ORDER BY category,instr(name_key,$query)=1 DESC,name_key
				{(query == null ? string.Empty : "LIMIT 5")}
				""";

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				var name = reader.GetString (1);
				var members = JsonSerializer.Deserialize (reader.GetString (5), StorageJson.Default.ContactGroupMemberArray)!.ToList ();

				foreach (var contact in JsonSerializer.Deserialize (reader.GetString (7), StorageJson.Default.StringArray)!)
					members.Add (new ContactGroupMember (contact));

				result.Add (new ContactGroup (id, reader.GetString (0), name, reader.GetBoolean (2), reader.GetString (3)) {
					Version = reader.GetString (4), Members = members, Description = reader.GetString (6), IsReadOnly = reader.GetBoolean (8)
				});
			}

			return result;
		}

		/// <summary>
		/// Saves a device group or caches a confirmed provider edit.
		/// </summary>
		/// <remarks>
		/// The group and its links are committed together. Account groups require the reviewed grant and
		/// cursor. New list references require email, but existing provider memberships can be retained or
		/// removed. Deleting a group never deletes the contacts.
		/// </remarks>
		/// <param name="original">The reviewed group, or <see langword="null"/> when creating one.</param>
		/// <param name="replacement">The group to store, or <see langword="null"/> to delete the reviewed group.</param>
		/// <param name="grant">The credential and cursor for the reviewed account snapshot, or <see langword="null"/> for Local Contacts.</param>
		/// <returns>The committed group with its new version for subsequent edits, or <see langword="null"/> after deletion.</returns>
		/// <exception cref="ArgumentNullException">
		/// Both <paramref name="original"/> and <paramref name="replacement"/> are <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The replacement changes group identity or kind, has a blank name, or assigns a recipient other than
		/// a card reference to a category.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The group is read-only, the snapshot or grant is stale, a local name is taken, a referenced card is
		/// missing, or a new list reference lacks email.
		/// </exception>
		public ContactGroup? SaveContactGroup (ContactGroup? original, ContactGroup? replacement, (byte[] Credential, string Cursor)? grant)
		{
			var group = original ?? replacement ?? throw new ArgumentNullException (nameof (replacement));

			if (group.IsReadOnly)
				throw new InvalidOperationException ("This contact list is read-only.");

			var id = group.AccountId;
			var schema = id == Guid.Empty ? "main" : "contacts";
			using var db = id == Guid.Empty ? OpenLocalContacts () : OpenWithContacts ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;

			bool checkName = group.IsLocal && replacement != null && replacement.Name != original?.Name;
			var groups = ReadGroups (cmd, id, key: checkName ? null : group.Key);
			var current = groups.FirstOrDefault (candidate => candidate.Key == group.Key);

			cmd.Parameters.Clear ();
			cmd.Parameters.AddWithValue ("$id", id);

			if (id != Guid.Empty) {
				cmd.CommandText = "SELECT 1 FROM contact_grants WHERE id=$id AND credential=$credential AND cursor=$cursor";
				cmd.Parameters.AddWithValue ("$credential", grant?.Credential ?? []);
				cmd.Parameters.AddWithValue ("$cursor", grant?.Cursor ?? string.Empty);

				if (grant == null || cmd.ExecuteScalar () == null)
					throw new InvalidOperationException ("The account changed. Sync contacts before trying again.");
			}

			if (original == null ? current != null : !original.Matches (current))
				throw new InvalidOperationException ("This group changed. Reopen it before trying again.");

			cmd.Parameters.AddWithValue ("$key", group.Key);
			cmd.CommandText = $"""
				DELETE FROM {schema}.contact_groups WHERE id=$id AND group_key=$key;
				DELETE FROM {schema}.group_links WHERE id=$id AND group_key=$key;
				""";
			cmd.ExecuteNonQuery ();

			if (replacement != null) {
				if (replacement.AccountId != id || replacement.Key != group.Key || replacement.Id != group.Id ||
					replacement.IsCategory != group.IsCategory || string.IsNullOrWhiteSpace (replacement.Name) ||
					(replacement.IsCategory && replacement.Members.Any (member => !member.IsReference)))
					throw new ArgumentException ("Invalid group or membership.", nameof (replacement));

				if (checkName && groups.Any (candidate => candidate.Key != group.Key && candidate.IsCategory == group.IsCategory &&
					candidate.Name.Equals (replacement.Name, StringComparison.OrdinalIgnoreCase)))
					throw new InvalidOperationException ("That name is already in use.");

				if (group.IsLocal)
					replacement = replacement with { Version = Guid.NewGuid ().ToString ("N") };

				InsertGroup (db, transaction, replacement);

				var links = replacement.Members.Where (member => member.IsReference).Select (member => member.ContactId).Distinct ().ToArray ();

				if (!replacement.IsCategory && links.Length > 0) {
					var added = links.Except (current?.Members.Select (member => member.ContactId) ?? []).ToArray ();

					cmd.CommandText = $"""
						SELECT count(DISTINCT contact) FROM {schema}.addresses
						WHERE {(id == Guid.Empty ? string.Empty : "id=$id AND ")}contact IN (SELECT value FROM json_each($added))
						""";
					cmd.Parameters.AddWithValue ("$added", JsonSerializer.Serialize (added, StorageJson.Default.StringArray));

					if ((long) cmd.ExecuteScalar ()! != added.Length)
						throw new InvalidOperationException ("Contact list members require an email address.");
				}

				cmd.CommandText = $"""
					INSERT INTO {schema}.group_links (id,group_key,contact,synced)
					SELECT $id,$key,contact,$synced FROM {(id == Guid.Empty ? "people WHERE" : "contacts.details WHERE id=$id AND")}
						contact IN (SELECT value FROM json_each($contacts))
					""";
				cmd.Parameters.AddWithValue ("$synced", !group.IsLocal);
				cmd.Parameters.AddWithValue ("$contacts", JsonSerializer.Serialize (links, StorageJson.Default.StringArray));

				if (cmd.ExecuteNonQuery () != links.Length)
					throw new InvalidOperationException ("A selected contact no longer exists in this address book.");
			}

			transaction.Commit ();
			return replacement;
		}

		/// <summary>
		/// Searches recipient lists by name in the sending account and Local Contacts.
		/// </summary>
		/// <remarks>
		/// Each list is expanded from the same database snapshot as its definition. Cards without email are
		/// skipped and mailboxes are deduplicated within each list.
		/// </remarks>
		/// <param name="accountId">The sending account ID, or <see cref="Guid.Empty"/> to search only Local Contacts.</param>
		/// <param name="query">The list name fragment to match, ignoring case.</param>
		/// <returns>Matching lists with at least one recipient, or an empty collection for a blank query.</returns>
		public IReadOnlyList<(ContactGroup List, ContactAddress[] Recipients)> SearchRecipientLists (Guid accountId, string query)
		{
			var result = new List<(ContactGroup, ContactAddress[])> ();

			if (string.IsNullOrWhiteSpace (query))
				return result;

			foreach (var id in new[] { accountId, Guid.Empty }.Distinct ()) {
				using var db = id == Guid.Empty ? OpenLocalContacts () : OpenWithContacts ();
				using var transaction = db.BeginTransaction (deferred: true);
				using var cmd = db.CreateCommand ();

				cmd.Transaction = transaction;

				var groups = ReadGroups (cmd, id, query.Trim ());

				foreach (var group in groups) {
					var recipients = ResolveList (cmd, group);

					if (recipients.Length != 0)
						result.Add ((group, recipients));
				}

				transaction.Commit ();
			}

			return result;
		}

		/// <summary>
		/// Expands a saved list into recipients in its own address book.
		/// </summary>
		/// <remarks>
		/// Card references use the current first address. Independently routed members retain the address
		/// stored with the list.
		/// </remarks>
		/// <param name="id">The address book ID, or <see cref="Guid.Empty"/> for Local Contacts.</param>
		/// <param name="key">The list's membership key.</param>
		/// <returns>The distinct mailboxes, excluding cards without email.</returns>
		/// <exception cref="InvalidOperationException">
		/// The key does not identify an available recipient list.
		/// </exception>
		public ContactAddress[] GetContactListRecipients (Guid id, string key)
		{
			using var db = id == Guid.Empty ? OpenLocalContacts () : OpenWithContacts ();
			using var transaction = db.BeginTransaction (deferred: true);
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;

			var group = ReadGroups (cmd, id, key: key).SingleOrDefault ();

			if (group == null || group.IsCategory)
				throw new InvalidOperationException ("This contact list is no longer available.");

			var result = ResolveList (cmd, group);

			transaction.Commit ();

			return result;
		}

		/// <summary>
		/// Resolves a list's contact links and independently stored mailboxes.
		/// </summary>
		/// <remarks>
		/// Local cards use the user's address order. Provider cards use import order rather than alphabetical
		/// display order.
		/// </remarks>
		/// <param name="cmd">The caller-owned command, already associated with the database.</param>
		/// <param name="group">The list to expand.</param>
		/// <returns>One recipient per address, ignoring case.</returns>
		static ContactAddress[] ResolveList (SqliteCommand cmd, ContactGroup group)
		{
			var local = group.AccountId == Guid.Empty;
			var addresses = new Dictionary<string, ContactAddress> (StringComparer.OrdinalIgnoreCase);

			cmd.Parameters.Clear ();
			cmd.Parameters.AddWithValue ("$id", group.AccountId);
			cmd.Parameters.AddWithValue ("$key", group.Key);
			cmd.CommandText = $"""
				SELECT name,address FROM (
					SELECT a.name,a.address,row_number() OVER (PARTITION BY a.contact ORDER BY {(local ? "a.position" : "a.rowid")}) AS choice
					FROM {(local ? "group_links l JOIN addresses a ON" : "contacts.group_links l JOIN contacts.addresses a ON a.id=l.id AND")}
						a.contact=l.contact WHERE l.id=$id AND l.group_key=$key
				) WHERE choice=1
				""";

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ())
				addresses.TryAdd (reader.GetString (1), new ContactAddress (reader.GetString (0), reader.GetString (1)));

			foreach (var member in group.Members) {
				if (member.Address.Length > 0)
					addresses.TryAdd (member.Address, new ContactAddress (member.Name, member.Address));
			}

			return addresses.Values.ToArray ();
		}
	}
}
