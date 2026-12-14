// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage {
	/// <summary>
	/// One suggested mailbox and its optional contact display name.
	/// </summary>
	public sealed record ContactAddress (string Name, string Address);

	/// <summary>
	/// Replaces all addresses of a provider contact; an empty list removes it.
	/// </summary>
	public sealed record ContactChange (string Id, IReadOnlyList<ContactAddress> Addresses);

	/// <summary>
	/// A completed provider refresh and the cursor identifying its resulting snapshot.
	/// </summary>
	public sealed record ContactSyncBatch (bool ReplaceAll, IReadOnlyList<ContactChange> Changes, string Cursor);

	public sealed partial class AccountBook
	{
		static void CreateContactSchema (SqliteCommand cmd)
		{
			cmd.CommandText = """
				CREATE TABLE contact_grants (id TEXT PRIMARY KEY NOT NULL, credential BLOB NOT NULL, cursor TEXT NOT NULL);
				CREATE TABLE contact_addresses (id TEXT NOT NULL, contact TEXT NOT NULL, address TEXT NOT NULL,
					name TEXT NOT NULL, address_key TEXT NOT NULL, name_key TEXT NOT NULL, PRIMARY KEY (id, contact, address_key));
				PRAGMA user_version=3;
				""";
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Reads the protected contacts credential and last committed cursor, or null if suggestions are disabled.
		/// </summary>
		public (byte[] Credential, string Cursor)? ReadContactGrant (Guid id)
		{
			using var db = Open ();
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
		public bool ApplyContactSync (Guid id, (byte[] Credential, string Cursor)? expected, byte[] credential,
			ContactSyncBatch batch, CancellationToken cancellationToken)
		{
			using var db = Open ();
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
				cmd.CommandText = "DELETE FROM contact_addresses WHERE id=$id";
				cmd.ExecuteNonQuery ();
			}

			var contact = cmd.Parameters.Add ("$contact", SqliteType.Text);
			var name = cmd.Parameters.Add ("$name", SqliteType.Text);
			var address = cmd.Parameters.Add ("$address", SqliteType.Text);
			var nameKey = cmd.Parameters.Add ("$nameKey", SqliteType.Text);
			var addressKey = cmd.Parameters.Add ("$addressKey", SqliteType.Text);

			foreach (var change in batch.Changes) {
				cancellationToken.ThrowIfCancellationRequested ();
				contact.Value = change.Id;
				cmd.CommandText = "DELETE FROM contact_addresses WHERE id=$id AND contact=$contact";
				cmd.ExecuteNonQuery ();

				cmd.CommandText = "INSERT OR REPLACE INTO contact_addresses VALUES ($id,$contact,$address,$name,$addressKey,$nameKey)";

				foreach (var mailbox in change.Addresses) {
					name.Value = mailbox.Name;
					address.Value = mailbox.Address;
					nameKey.Value = mailbox.Name.ToUpperInvariant ();
					addressKey.Value = mailbox.Address.ToUpperInvariant ();
					cmd.ExecuteNonQuery ();
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();

			transaction.Commit ();

			return true;
		}

		/// <summary>
		/// Removes the local suggestions and authorization for one account without modifying provider contacts.
		/// </summary>
		public void ClearContacts (Guid id)
		{
			using var db = Open ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "DELETE FROM contact_grants WHERE id=$id; DELETE FROM contact_addresses WHERE id=$id";
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.ExecuteNonQuery ();
			transaction.Commit ();
		}

		/// <summary>
		/// Finds up to ten distinct local mailboxes from the selected account, ranking prefix matches first.
		/// </summary>
		public IReadOnlyList<ContactAddress> SearchContacts (Guid id, string query)
		{
			if (string.IsNullOrWhiteSpace (query))
				return [];

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				WITH matches AS (
					SELECT *, CASE WHEN instr(name_key,$q)=1 OR instr(address_key,$q)=1 THEN 0 ELSE 1 END AS rank
					FROM contact_addresses WHERE id=$id AND (instr(name_key,$q)>0 OR instr(address_key,$q)>0)
				), ranked AS (
					SELECT *, row_number() OVER (PARTITION BY address_key ORDER BY rank,name='',name_key,contact) AS choice
					FROM matches
				)
				SELECT name,address FROM ranked WHERE choice=1 ORDER BY rank,name='',name_key,address_key LIMIT 10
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
