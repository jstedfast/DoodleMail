// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage {
	/// <summary>
	/// Persists account profiles, caller-protected credentials, and folder preferences in a database separate from the message archive.
	/// </summary>
	/// <remarks>
	/// The database is opened on demand. The caller encrypts credential bytes before saving them
	/// and decrypts them after reading them; profile names and folder settings are stored in plaintext.
	/// </remarks>
	public sealed partial class AccountBook
	{
		readonly string directory;

		/// <summary>
		/// Creates an account book for the specified directory.
		/// </summary>
		/// <remarks>
		/// Construction does not create the directory or verify access to it.
		/// </remarks>
		/// <param name="directory">The directory containing the account database.</param>
		public AccountBook (string directory)
		{
			this.directory = directory;
		}

		SqliteConnection Open ()
		{
			Directory.CreateDirectory (directory);

			var db = new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = Path.Combine (directory, "accounts.db"), Pooling = false
			}.ToString ());

			try {
				db.Open ();
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "PRAGMA user_version";

				long version = (long) cmd.ExecuteScalar ()!;

				if (version == 0) {
					using var transaction = db.BeginTransaction ();
					cmd.Transaction = transaction;

					// Another opener may have initialized the database while we waited.
					version = (long) cmd.ExecuteScalar ()!;
					if (version == 0) {
						CreateAccountSchema (cmd);
						transaction.Commit ();
						return db;
					}

					transaction.Commit ();
					cmd.Transaction = null;
				}

				if (version is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8))
					throw new NotSupportedException ($"Unsupported Doodle Mail account database version {version}. Preserve the database for recovery.");

				// Pre-release v1 did not include the Archive mapping.
				cmd.CommandText = "SELECT 1 FROM pragma_table_info('options') WHERE name='archive'";
				if (cmd.ExecuteScalar () == null)
					throw new InvalidDataException ("Unrecognized account database schema; preserve the database for recovery.");

				if (version < 8) {
					using var transaction = db.BeginTransaction ();
					cmd.Transaction = transaction;
					cmd.CommandText = "PRAGMA user_version";

					version = (long) cmd.ExecuteScalar ()!;
					if (version == 1) {
						cmd.CommandText = """
							ALTER TABLE sender_names ADD COLUMN description TEXT NOT NULL DEFAULT '';
							UPDATE sender_names SET description=name;
							""";
						cmd.ExecuteNonQuery ();
					}

					if (version < 3)
						CreateContactSchema (cmd);
					else if (version == 3)
						CreateContactDetails (cmd);
					else if (version == 4 && !HasContactFavorites (cmd))
						UpgradeContactDetails (cmd);

					if (version < 5)
						AddContactFields (cmd);
					if (version < 6)
						AddContactPersonalDetails (cmd);
					if (version < 7)
						CreateSendingIdentities (cmd);
					if (version < 8)
						AddAccountOrder (cmd);

					transaction.Commit ();
				}

				return db;
			} catch {
				db.Dispose ();

				throw;
			}
		}

		static void CreateAccountSchema (SqliteCommand cmd)
		{
			cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' LIMIT 1";

			if (cmd.ExecuteScalar () != null)
				throw new InvalidDataException ("Unrecognized account database; preserve the database for recovery.");

			cmd.CommandText = """
				CREATE TABLE profiles (
					id TEXT PRIMARY KEY NOT NULL, provider INTEGER NOT NULL,
					login TEXT COLLATE NOCASE NOT NULL, host TEXT COLLATE NOCASE NOT NULL,
					port INTEGER NOT NULL, credential BLOB NOT NULL, UNIQUE (host,port,login));
				CREATE TABLE options (id TEXT PRIMARY KEY NOT NULL,
					starttls INTEGER NOT NULL, configured INTEGER NOT NULL, sent TEXT, drafts TEXT,
					server_saves_sent INTEGER NOT NULL DEFAULT 0, archive TEXT);
				CREATE TABLE submission_settings (id TEXT PRIMARY KEY NOT NULL, host TEXT NOT NULL,
					port INTEGER NOT NULL, security INTEGER NOT NULL, username TEXT NOT NULL, credential BLOB);
				CREATE TABLE account_addresses (id TEXT PRIMARY KEY NOT NULL, address TEXT NOT NULL);
				CREATE TABLE sender_names (id TEXT PRIMARY KEY NOT NULL, name TEXT NOT NULL, description TEXT NOT NULL DEFAULT '');
				CREATE TABLE photo_grants (id TEXT PRIMARY KEY NOT NULL, directory INTEGER NOT NULL, credential BLOB NOT NULL);
				CREATE TABLE inbox_status (id TEXT PRIMARY KEY NOT NULL, unread INTEGER NOT NULL);
				CREATE TABLE folder_status (id TEXT NOT NULL, folder TEXT NOT NULL,
					unread INTEGER NOT NULL, PRIMARY KEY (id,folder));
				CREATE TABLE folder_expansion (node TEXT PRIMARY KEY NOT NULL, expanded INTEGER NOT NULL);
				""";
			cmd.ExecuteNonQuery ();
			CreateContactSchema (cmd);
			AddContactFields (cmd);
			AddContactPersonalDetails (cmd);
			CreateSendingIdentities (cmd);
			AddAccountOrder (cmd);
		}

		static void AddAccountOrder (SqliteCommand cmd)
		{
			cmd.CommandText = """
				ALTER TABLE profiles ADD COLUMN sort_order INTEGER;
				PRAGMA user_version=8;
				""";
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Loads account profiles without reading their credentials.
		/// </summary>
		/// <remarks>
		/// Each call reads a fresh snapshot. Changing the returned collection does not update saved accounts.
		/// </remarks>
		/// <returns>The profiles in the saved order, or by login and host until an order is saved.</returns>
		/// <exception cref="SqliteException">
		/// The account database could not be opened or read.
		/// </exception>
		public List<MailAccount> List ()
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT id,provider,login,profiles.host,profiles.port,coalesce(starttls,0),coalesce(configured,0),sent,drafts,
					s.host,s.port,s.security,s.username,address,coalesce(name,''),coalesce(server_saves_sent,0),archive,coalesce(description,''),preferred_sender
					FROM profiles LEFT JOIN options USING(id) LEFT JOIN account_addresses USING(id)
					LEFT JOIN sender_names USING(id)
					LEFT JOIN submission_settings s USING(id) ORDER BY sort_order,login,profiles.host
				""";

			using var reader = cmd.ExecuteReader ();
			var accounts = new List<MailAccount> ();

			while (reader.Read ()) {
				accounts.Add (new MailAccount (reader.GetGuid (0), (MailHost) reader.GetInt32 (1), reader.GetString (2), reader.GetString (3), reader.GetInt32 (4)) {
					Security = (ConnectionSecurity) reader.GetInt32 (5),
					FoldersConfigured = reader.GetBoolean (6),
					Smtp = reader.IsDBNull (9) ? null : new SmtpSettings (reader.GetString (9), reader.GetInt32 (10), (ConnectionSecurity) reader.GetInt32 (11), reader.GetString (12)),
					EmailAddress = reader.IsDBNull (13) ? null : reader.GetString (13),
					DisplayName = reader.GetString (14),
					Description = reader.GetString (17),
					PreferredSender = reader.IsDBNull (18) ? null : reader.GetString (18),
					ServerSavesSent = reader.GetBoolean (15),
					Archive = reader.IsDBNull (16) ? null : reader.GetString (16),
					Sent = reader.IsDBNull (7) ? null : reader.GetString (7),
					Drafts = reader.IsDBNull (8) ? null : reader.GetString (8)
				});
			}

			return accounts;
		}

		/// <summary>
		/// Saves the order in which <see cref="List"/> returns accounts.
		/// </summary>
		/// <remarks>
		/// All positions change together. New accounts follow the ordered profiles, and deleting a
		/// profile leaves the relative order of the remaining accounts unchanged.
		/// </remarks>
		/// <param name="ids">Every saved account identifier exactly once, in display order.</param>
		/// <exception cref="ArgumentException">
		/// An identifier appears more than once.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The identifiers do not match the current set of accounts. The saved order is unchanged.
		/// </exception>
		/// <exception cref="SqliteException">
		/// The database could not commit the new order.
		/// </exception>
		public void SetAccountOrder (IReadOnlyList<Guid> ids)
		{
			const string changed = "The set of saved accounts has changed.";

			if (ids.Distinct ().Count () != ids.Count)
				throw new ArgumentException ("An account cannot appear more than once.", nameof (ids));

			using var db = Open ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "SELECT count(*) FROM profiles";

			if ((long) cmd.ExecuteScalar ()! != ids.Count)
				throw new InvalidOperationException (changed);

			cmd.CommandText = "UPDATE profiles SET sort_order=$position WHERE id=$id";

			var position = cmd.Parameters.Add ("$position", SqliteType.Integer);
			var id = cmd.Parameters.Add ("$id", SqliteType.Text);

			for (int i = 0; i < ids.Count; i++) {
				position.Value = i;
				id.Value = ids[i];

				if (cmd.ExecuteNonQuery () != 1)
					throw new InvalidOperationException (changed);
			}

			transaction.Commit ();
		}

		/// <summary>
		/// Removes the profile, saved credentials, and account folder preferences. Archived messages are not removed.
		/// </summary>
		/// <remarks>
		/// Deleting an unknown identifier has no effect. This operation does not delete a remote mailbox or its offline cache.
		/// </remarks>
		/// <param name="id">The saved account identifier.</param>
		/// <exception cref="SqliteException">
		/// The database could not commit the removal.
		/// </exception>
		public void Delete (Guid id)
		{
			using var db = OpenWithContacts ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = """
				DELETE FROM profiles WHERE id=$id;
				DELETE FROM options WHERE id=$id;
				DELETE FROM submission_settings WHERE id=$id;
				DELETE FROM sender_names WHERE id=$id;
				DELETE FROM sending_identities WHERE id=$id;
				DELETE FROM photo_grants WHERE id=$id;
				DELETE FROM contact_grants WHERE id=$id;
				DELETE FROM contacts.addresses WHERE id=$id;
				DELETE FROM contacts.details WHERE id=$id;
				DELETE FROM contacts.contact_groups WHERE id=$id;
				DELETE FROM account_addresses WHERE id=$id;
				DELETE FROM folder_status WHERE id=$id;
				DELETE FROM inbox_status WHERE id=$id;
				DELETE FROM folder_expansion WHERE node=$node OR node LIKE $children;
				""";
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$node", id.ToString ("N"));
			cmd.Parameters.AddWithValue ("$children", $"{id:N}/%");

			cmd.ExecuteNonQuery ();
			transaction.Commit ();
		}

		/// <summary>
		/// Reads the incoming credential without decrypting it.
		/// </summary>
		/// <remarks>
		/// These are opaque bytes supplied when the profile was saved. Only the caller knows whether they represent a password or an OAuth token cache.
		/// </remarks>
		/// <param name="id">The saved account identifier.</param>
		/// <returns>The caller-protected password or token-cache bytes.</returns>
		/// <exception cref="KeyNotFoundException">
		/// The account no longer exists.
		/// </exception>
		/// <exception cref="SqliteException">
		/// The account database could not be opened or read.
		/// </exception>
		public byte[] ReadCredential (Guid id)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT credential FROM profiles WHERE id=$id";
			cmd.Parameters.AddWithValue ("$id", id);

			return cmd.ExecuteScalar () as byte[] ?? throw new KeyNotFoundException ("Account no longer exists.");
		}

		/// <summary>
		/// Stores a renewed protected OAuth credential unless another operation already replaced or removed it.
		/// </summary>
		/// <remarks>
		/// Compares the stored bytes directly. Pass the original protected bytes rather than protecting the
		/// old credential again. A mismatch or a deleted profile leaves the database unchanged.
		/// </remarks>
		/// <param name="id">The account whose incoming credential was renewed.</param>
		/// <param name="previous">The bytes read before renewal began.</param>
		/// <param name="renewed">The caller-protected replacement token cache.</param>
		/// <exception cref="SqliteException">
		/// The account database could not be opened or updated.
		/// </exception>
		public void UpdateOAuthCredential (Guid id, byte[] previous, byte[] renewed)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "UPDATE profiles SET credential=$renewed WHERE id=$id AND credential=$previous";
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$previous", previous);
			cmd.Parameters.AddWithValue ("$renewed", renewed);
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Reads the separately stored submission credential.
		/// </summary>
		/// <remarks>
		/// An unknown account and an account without a separate submission credential both return <see langword="null"/>.
		/// </remarks>
		/// <param name="id">The saved account identifier.</param>
		/// <returns>The protected bytes, or null if none are stored.</returns>
		/// <exception cref="SqliteException">
		/// The account database could not be opened or read.
		/// </exception>
		public byte[]? ReadSmtpCredential (Guid id)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT credential FROM submission_settings WHERE id=$id";
			cmd.Parameters.AddWithValue ("$id", id);

			return cmd.ExecuteScalar () as byte[];
		}

		/// <summary>
		/// Reads the separately authorized sender-photo credential and directory preference.
		/// </summary>
		/// <remarks>
		/// The credential is returned as stored; the caller must unprotect it before use.
		/// An unknown account and an account without a photo grant both return <see langword="null"/>.
		/// </remarks>
		/// <param name="id">Saved account identifier.</param>
		/// <returns>The caller-protected grant, or null if contacts access is off.</returns>
		/// <exception cref="SqliteException">
		/// The account database could not be opened or read.
		/// </exception>
		public (byte[] Credential, bool Directory)? ReadPhotoGrant (Guid id)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT credential,directory FROM photo_grants WHERE id=$id";
			cmd.Parameters.AddWithValue ("$id", id);

			using var reader = cmd.ExecuteReader ();
			return reader.Read () ? ((byte[]) reader[0], reader.GetBoolean (1)) : null;
		}

		/// <summary>
		/// Saves a caller-protected photo grant for an existing account, or removes it without changing mail credentials.
		/// </summary>
		/// <remarks>
		/// Passing <see langword="null"/> removes the stored grant and its directory preference.
		/// Removal succeeds even when the account has no saved grant; it does not revoke authorization at the provider.
		/// </remarks>
		/// <param name="id">Saved account identifier.</param>
		/// <param name="credential">Protected grant, or null to disable provider lookups.</param>
		/// <param name="directory">Whether organization directory lookups were authorized.</param>
		/// <exception cref="KeyNotFoundException">
		/// The caller tried to save a grant for an account that no longer exists.
		/// </exception>
		/// <exception cref="SqliteException">
		/// The account database could not be updated.
		/// </exception>
		public void SetPhotoGrant (Guid id, byte[]? credential, bool directory)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.Parameters.AddWithValue ("$id", id);
			if (credential == null) {
				cmd.CommandText = "DELETE FROM photo_grants WHERE id=$id";
				cmd.ExecuteNonQuery ();
				return;
			}

			cmd.CommandText = """
				INSERT OR REPLACE INTO photo_grants (id,credential,directory)
				SELECT id,$credential,$directory FROM profiles WHERE id=$id
				""";
			cmd.Parameters.AddWithValue ("$credential", credential);
			cmd.Parameters.AddWithValue ("$directory", directory);

			if (cmd.ExecuteNonQuery () == 0)
				throw new KeyNotFoundException ("Account no longer exists.");
		}

		/// <summary>
		/// Updates connection settings for an existing profile. Changing the SMTP host or username prevents reuse of the old SMTP credential.
		/// </summary>
		/// <remarks>
		/// The incoming port and credentials, sender name, folder assignments, and any supplied submission settings
		/// are updated together. This operation does not rename the incoming host or login.
		/// </remarks>
		/// <param name="account">The account profile to persist.</param>
		/// <param name="incomingPassword">New protected incoming credential bytes, or null to retain the current credential.</param>
		/// <param name="smtpPassword">New protected SMTP credential bytes, or null if none were supplied.</param>
		/// <param name="clearSmtpPassword">True to discard the saved SMTP credential rather than reuse it.</param>
		/// <exception cref="KeyNotFoundException">
		/// The account no longer exists.
		/// </exception>
		/// <exception cref="SqliteException">
		/// The database rejected a setting or could not commit the changes.
		/// </exception>
		public void UpdateSettings (MailAccount account, byte[]? incomingPassword, byte[]? smtpPassword, bool clearSmtpPassword)
		{
			using var db = Open ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "UPDATE profiles SET port=$port,credential=coalesce($password,credential) WHERE id=$id";
			cmd.Parameters.AddWithValue ("$id", account.Id);
			cmd.Parameters.AddWithValue ("$port", account.Port);
			cmd.Parameters.AddWithValue ("$password", (object?) incomingPassword ?? DBNull.Value);

			if (cmd.ExecuteNonQuery () != 1)
				throw new KeyNotFoundException ("Account no longer exists.");

			cmd.CommandText = """
				INSERT OR REPLACE INTO options (id,starttls,configured,sent,drafts,server_saves_sent,archive)
					VALUES ($id,$security,$configured,$sent,$drafts,$serverSavesSent,$archive);
				INSERT OR REPLACE INTO sender_names (id,name,description,preferred_sender) VALUES ($id,$name,$description,$preferred);
				""";
			cmd.Parameters.AddWithValue ("$security", (int) account.Security);
			cmd.Parameters.AddWithValue ("$archive", (object?) account.Archive ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$configured", account.FoldersConfigured);
			cmd.Parameters.AddWithValue ("$sent", (object?) account.Sent ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$drafts", (object?) account.Drafts ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$serverSavesSent", account.ServerSavesSent);
			cmd.Parameters.AddWithValue ("$name", account.DisplayName);
			cmd.Parameters.AddWithValue ("$description", account.Description);
			cmd.Parameters.AddWithValue ("$preferred", (object?) account.PreferredSender ?? DBNull.Value);
			cmd.ExecuteNonQuery ();

			if (account.Smtp is { } smtp) {
				cmd.CommandText = """
					INSERT INTO submission_settings VALUES ($id,$host,$smtpPort,$smtpSecurity,$user,$secret)
					ON CONFLICT(id) DO UPDATE SET host=excluded.host,port=excluded.port,security=excluded.security,username=excluded.username,
						credential=CASE WHEN $clear OR host <> excluded.host COLLATE NOCASE OR username <> excluded.username
							THEN excluded.credential ELSE coalesce(excluded.credential,credential) END
					""";
				cmd.Parameters.AddWithValue ("$host", smtp.Host);
				cmd.Parameters.AddWithValue ("$smtpPort", smtp.Port);
				cmd.Parameters.AddWithValue ("$smtpSecurity", (int) smtp.Security);
				cmd.Parameters.AddWithValue ("$user", smtp.Username);
				cmd.Parameters.AddWithValue ("$secret", (object?) smtpPassword ?? DBNull.Value);
				cmd.Parameters.AddWithValue ("$clear", clearSmtpPassword);
				cmd.ExecuteNonQuery ();
			}

			transaction.Commit ();
		}

		/// <summary>
		/// Reads the last saved unread counts without contacting the server.
		/// </summary>
		/// <remarks>
		/// Folder names are matched ordinally. A missing entry means no count has been recorded, not that every message has been read.
		/// </remarks>
		/// <param name="id">The saved account identifier.</param>
		/// <returns>A map from server folder name to unread count; unrecorded folders are absent.</returns>
		/// <exception cref="SqliteException">
		/// The account database could not be opened or read.
		/// </exception>
		public Dictionary<string, int> FolderUnreadCounts (Guid id)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT 'INBOX',unread FROM inbox_status WHERE id=$id
					AND NOT EXISTS (SELECT 1 FROM folder_status WHERE id=$id AND folder='INBOX')
				UNION ALL SELECT folder,unread FROM folder_status WHERE id=$id
				""";
			cmd.Parameters.AddWithValue ("$id", id);

			using var reader = cmd.ExecuteReader ();
			var counts = new Dictionary<string, int> (StringComparer.Ordinal);

			while (reader.Read ())
				counts[reader.GetString (0)] = reader.GetInt32 (1);

			return counts;
		}

		/// <summary>
		/// Saves a refreshed mailbox count without changing account settings or counts for other folders.
		/// </summary>
		/// <remarks>
		/// Updates the local count returned by <see cref="FolderUnreadCounts"/>. It does not contact the
		/// server or change any message flags. A stored zero is distinct from a folder with no recorded count.
		/// </remarks>
		/// <param name="id">The saved account identifier.</param>
		/// <param name="folder">The full server folder name.</param>
		/// <param name="unread">The number of unread messages observed in the folder.</param>
		/// <exception cref="SqliteException">
		/// The account database could not be opened or updated.
		/// </exception>
		public void SetFolderUnreadCount (Guid id, string folder, int unread)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "INSERT OR REPLACE INTO folder_status (id,folder,unread) VALUES ($id,$folder,$unread)";
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$folder", folder);
			cmd.Parameters.AddWithValue ("$unread", unread);
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Saves refreshed folder counts together without rewriting the account or its credential.
		/// </summary>
		/// <remarks>
		/// Counts for unreported folders are unchanged. If the account was deleted during the refresh,
		/// no counts are written.
		/// </remarks>
		/// <param name="id">The saved account identifier.</param>
		/// <param name="unread">Unread counts keyed by full server folder name.</param>
		/// <exception cref="SqliteException">
		/// The account database could not be opened or updated.
		/// </exception>
		public void SetFolderUnreadCounts (Guid id, IReadOnlyDictionary<string, int> unread)
		{
			using var db = Open ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.Parameters.AddWithValue ("$id", id);
			WriteFolderUnreadCounts (cmd, unread);
			transaction.Commit ();
		}

		static void WriteFolderUnreadCounts (SqliteCommand cmd, IReadOnlyDictionary<string, int> unread)
		{
			cmd.CommandText = "INSERT OR REPLACE INTO folder_status (id,folder,unread) SELECT id,$folder,$unread FROM profiles WHERE id=$id";
			var folder = cmd.Parameters.Add ("$folder", SqliteType.Text);
			var count = cmd.Parameters.Add ("$unread", SqliteType.Integer);

			foreach (var pair in unread) {
				folder.Value = pair.Key;
				count.Value = pair.Value;
				cmd.ExecuteNonQuery ();
			}
		}

		/// <summary>
		/// Reads saved expansion choices for the folder tree.
		/// </summary>
		/// <remarks>
		/// The returned dictionary is a snapshot. Use <see cref="SetFolderExpanded"/> to persist a change.
		/// </remarks>
		/// <returns>A snapshot keyed by persistent tree node key.</returns>
		/// <exception cref="SqliteException">
		/// The account database could not be opened or read.
		/// </exception>
		public Dictionary<string, bool> FolderExpansion ()
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT node,expanded FROM folder_expansion";

			using var reader = cmd.ExecuteReader ();
			var states = new Dictionary<string, bool> (StringComparer.Ordinal);

			while (reader.Read ())
				states.Add (reader.GetString (0), reader.GetBoolean (1));

			return states;
		}

		/// <summary>
		/// Persists a tree node's expansion state for the next session.
		/// </summary>
		/// <remarks>
		/// Updates only the named tree node; changing a parent does not overwrite the saved expansion choices for its children.
		/// </remarks>
		/// <param name="key">The persistent folder-tree node key.</param>
		/// <param name="expanded">True for an expanded node; false for a collapsed node.</param>
		/// <exception cref="SqliteException">
		/// The expansion choice could not be stored.
		/// </exception>
		public void SetFolderExpanded (string key, bool expanded)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "INSERT OR REPLACE INTO folder_expansion VALUES ($key,$expanded)";
			cmd.Parameters.AddWithValue ("$key", key);
			cmd.Parameters.AddWithValue ("$expanded", expanded);
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Stores a profile and its folder options together with supplied credential bytes. Callers must protect credentials before saving.
		/// </summary>
		/// <remarks>
		/// Saving an existing profile refreshes its incoming credential and folder options without replacing
		/// an existing submission profile. Use <see cref="UpdateSettings"/> to edit outgoing settings.
		/// </remarks>
		/// <param name="account">The account profile to persist.</param>
		/// <param name="protectedCredential">The already-protected incoming password or token cache.</param>
		/// <param name="unread">Optional last-known unread counts keyed by server folder name.</param>
		/// <param name="protectedSmtpPassword">Optional already-protected SMTP password for new submission settings.</param>
		/// <exception cref="SqliteException">
		/// Another profile uses the same incoming host, port, and login, or the database could not commit the profile.
		/// </exception>
		public void Save (MailAccount account, byte[] protectedCredential, IReadOnlyDictionary<string, int>? unread = null, byte[]? protectedSmtpPassword = null)
		{
			using var db = Open ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			// Until the first manual reorder, max(sort_order) stays NULL and List sorts by login and host.
			cmd.CommandText = """
				INSERT INTO profiles (id,provider,login,host,port,credential,sort_order)
					VALUES ($id,$provider,$login,$host,$port,$credential,(SELECT max(sort_order)+1 FROM profiles))
				ON CONFLICT(id) DO UPDATE SET credential=excluded.credential;
				INSERT OR REPLACE INTO options (id,starttls,configured,sent,drafts,server_saves_sent,archive)
					VALUES ($id,$starttls,$configured,$sent,$drafts,$serverSavesSent,$archive);
				INSERT INTO sender_names (id,name,description,preferred_sender)
					VALUES ($id,$name,$description,$preferred) ON CONFLICT(id) DO NOTHING;
				""";
			cmd.Parameters.AddWithValue ("$id", account.Id);
			cmd.Parameters.AddWithValue ("$provider", (int) account.Provider);
			cmd.Parameters.AddWithValue ("$login", account.Login);
			cmd.Parameters.AddWithValue ("$host", account.Host);
			cmd.Parameters.AddWithValue ("$port", account.Port);
			cmd.Parameters.AddWithValue ("$credential", protectedCredential);
			cmd.Parameters.AddWithValue ("$starttls", (int) account.Security);
			cmd.Parameters.AddWithValue ("$name", account.DisplayName);
			cmd.Parameters.AddWithValue ("$description", account.Description);
			cmd.Parameters.AddWithValue ("$preferred", (object?) account.PreferredSender ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$archive", (object?) account.Archive ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$serverSavesSent", account.ServerSavesSent);
			cmd.Parameters.AddWithValue ("$configured", account.FoldersConfigured);
			cmd.Parameters.AddWithValue ("$sent", (object?) account.Sent ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$drafts", (object?) account.Drafts ?? DBNull.Value);
			cmd.ExecuteNonQuery ();

			if (account.EmailAddress != null) {
				cmd.CommandText = "INSERT OR REPLACE INTO account_addresses VALUES ($id,$address)";
				cmd.Parameters.AddWithValue ("$address", account.EmailAddress);
				cmd.ExecuteNonQuery ();
			}

			if (account.Smtp is { } smtp) {
				cmd.CommandText = """
					INSERT INTO submission_settings VALUES ($id,$smtpHost,$smtpPort,$security,$username,$smtpPassword)
					ON CONFLICT(id) DO NOTHING
					""";
				cmd.Parameters.AddWithValue ("$smtpHost", smtp.Host);
				cmd.Parameters.AddWithValue ("$smtpPort", smtp.Port);
				cmd.Parameters.AddWithValue ("$security", (int) smtp.Security);
				cmd.Parameters.AddWithValue ("$username", smtp.Username);
				cmd.Parameters.AddWithValue ("$smtpPassword", (object?) protectedSmtpPassword ?? DBNull.Value);
				cmd.ExecuteNonQuery ();
			}

			if (unread != null)
				WriteFolderUnreadCounts (cmd, unread);

			transaction.Commit ();
		}
	}
}
