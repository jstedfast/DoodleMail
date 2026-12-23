// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage {
	/// <summary>
	/// A From mailbox and its optional Reply-To address, independent of the account's login.
	/// </summary>
	/// <param name="Account">The profile that supplies credentials, filing folders and the Outbox account ID.</param>
	/// <param name="Address">The sender's mailbox address.</param>
	/// <param name="DisplayName">The name to put in the From header.</param>
	/// <param name="ReplyTo">An optional mailbox to receive replies.</param>
	/// <param name="IsDefault">Whether this is the provider's default, before local preferences.</param>
	/// <param name="IsProviderManaged">Whether the address came from the provider rather than the local profile.</param>
	public sealed record SendingIdentity (MailAccount Account, string Address, string DisplayName, string? ReplyTo,
		bool IsDefault, bool IsProviderManaged)
	{
		/// <summary>
		/// Creates the local From choice for an account without provider-managed identities.
		/// </summary>
		/// <param name="account">The profile supplying the local name, address and submission settings.</param>
		/// <returns>The configured sender, falling back to the login when there is no separate address.</returns>
		public static SendingIdentity FromAccount (MailAccount account)
		{
			return new SendingIdentity (account, account.EmailAddress ?? account.Login, account.DisplayName, null, true, false);
		}

		/// <summary>
		/// Gets the sender label, identifying the owning login when sending as an alias.
		/// </summary>
		public string Label {
			get {
				var mailbox = DisplayName.Length == 0 ? Address : $"{DisplayName} <{Address}>";

				if (!IsProviderManaged)
					return $"{mailbox} ({Account.Host})";

				return Address.Equals (Account.Login, StringComparison.OrdinalIgnoreCase) ? mailbox : $"{mailbox} ({Account.Login})";
			}
		}
	}

	public sealed partial class AccountBook
	{
		static void CreateSendingIdentities (SqliteCommand cmd)
		{
			cmd.CommandText = """
				ALTER TABLE sender_names ADD COLUMN preferred_sender TEXT;
				CREATE TABLE sending_identities (
					id TEXT NOT NULL, address TEXT COLLATE NOCASE NOT NULL, name TEXT NOT NULL,
					reply_to TEXT, is_default INTEGER NOT NULL, PRIMARY KEY (id,address));
				PRAGMA user_version=7;
				""";
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Lists cached From choices in profile order, with the preferred sender first for each account.
		/// </summary>
		/// <remarks>
		/// No credentials or network access are needed. Until a provider snapshot is available,
		/// the configured profile address remains usable, including for manual mail servers.
		/// </remarks>
		/// <param name="accounts">The profiles to include, with their local preferences.</param>
		/// <returns>One or more sending identities for each profile.</returns>
		public List<SendingIdentity> GetSendingIdentities (IReadOnlyList<MailAccount> accounts)
		{
			using var db = Open ();
			using var cmd = db.CreateCommand ();
			var identities = new List<SendingIdentity> ();

			cmd.CommandText = """
				SELECT address,name,reply_to,is_default FROM sending_identities WHERE id=$id
				ORDER BY address IS $preferred DESC,is_default DESC,address
				""";
			cmd.Parameters.Add ("$id", SqliteType.Text);
			cmd.Parameters.Add ("$preferred", SqliteType.Text);

			foreach (var account in accounts) {
				int start = identities.Count;

				cmd.Parameters["$id"].Value = account.Id;
				cmd.Parameters["$preferred"].Value = (object?) account.PreferredSender ?? DBNull.Value;

				using var reader = cmd.ExecuteReader ();

				while (reader.Read ()) {
					identities.Add (new SendingIdentity (account, reader.GetString (0), reader.GetString (1),
						reader.IsDBNull (2) ? null : reader.GetString (2), reader.GetBoolean (3), true));
				}

				if (identities.Count == start)
					identities.Add (SendingIdentity.FromAccount (account));
			}

			return identities;
		}

		/// <summary>
		/// Replaces one account's provider-managed From addresses with a complete verified snapshot.
		/// </summary>
		/// <remarks>
		/// A failure leaves the previous snapshot intact. A removed local override reverts to the
		/// provider default; messages already in the Outbox keep their serialized headers.
		/// </remarks>
		/// <param name="account">The profile used to obtain the snapshot.</param>
		/// <param name="identities">All usable identities, including exactly one provider default.</param>
		/// <exception cref="ArgumentException">
		/// The snapshot has no unique default or contains an identity belonging to another profile.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The profile no longer exists or no longer matches the requesting account.
		/// </exception>
		public void ReplaceSendingIdentities (MailAccount account, IReadOnlyList<SendingIdentity> identities)
		{
			if (identities.Count (identity => identity.IsDefault) != 1 ||
				identities.Any (identity => !identity.IsProviderManaged || identity.Account.Id != account.Id))
				throw new ArgumentException ("Expected a complete set of sending identities for this account.", nameof (identities));

			using var db = Open ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "SELECT 1 FROM profiles WHERE id=$id AND login=$login AND provider=$provider";
			cmd.Parameters.AddWithValue ("$id", account.Id);
			cmd.Parameters.AddWithValue ("$login", account.Login);
			cmd.Parameters.AddWithValue ("$provider", (int) account.Provider);

			if (cmd.ExecuteScalar () == null)
				throw new KeyNotFoundException ("Account no longer exists.");

			cmd.CommandText = "DELETE FROM sending_identities WHERE id=$id";
			cmd.ExecuteNonQuery ();

			cmd.CommandText = "INSERT INTO sending_identities (id,address,name,reply_to,is_default) VALUES ($id,$address,$name,$reply,$default)";
			cmd.Parameters.Add ("$address", SqliteType.Text);
			cmd.Parameters.Add ("$name", SqliteType.Text);
			cmd.Parameters.Add ("$reply", SqliteType.Text);
			cmd.Parameters.Add ("$default", SqliteType.Integer);

			foreach (var identity in identities) {
				cmd.Parameters["$address"].Value = identity.Address;
				cmd.Parameters["$name"].Value = identity.DisplayName;
				cmd.Parameters["$reply"].Value = (object?) identity.ReplyTo ?? DBNull.Value;
				cmd.Parameters["$default"].Value = identity.IsDefault;
				cmd.ExecuteNonQuery ();
			}

			cmd.CommandText = """
				UPDATE sender_names SET preferred_sender=NULL WHERE id=$id AND preferred_sender IS NOT NULL
					AND NOT EXISTS (SELECT 1 FROM sending_identities WHERE id=$id AND address=preferred_sender)
				""";
			cmd.ExecuteNonQuery ();
			transaction.Commit ();
		}
	}
}
