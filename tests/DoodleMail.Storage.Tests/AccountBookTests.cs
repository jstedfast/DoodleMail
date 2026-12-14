// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class AccountBookTests
	{
		[Test]
		public void ContactRefreshIsAtomicScopedAndCannotUndoOptOut ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-contacts-");

			try {
				var book = new AccountBook (root.FullName);
				var a = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "one", "imap.example", 993);
				var b = a with { Id = Guid.NewGuid (), Login = "two" };
				var address = new ContactAddress ("Élodie", "one@example.org");
				var snapshot = new ContactSyncBatch (true, [new ContactChange ("1", [address]), new ContactChange ("2", [address])], "first");
				var delta = new ContactSyncBatch (false, [new ContactChange ("1", []), new ContactChange ("2", [new ContactAddress ("Different", "new@example.org")])], "second");

				foreach (var account in new[] { a, b }) {
					book.Save (account, [9]);
					Assert.That (book.ApplyContactSync (account.Id, null, [1], snapshot, default), Is.True);
				}

				var grant = book.ReadContactGrant (a.Id);
				Assert.That (new AccountBook (root.FullName).SearchContacts (a.Id, "élo"), Is.EqualTo (new[] { address }));
				Assert.That (book.SearchContacts (a.Id, "%"), Is.Empty);
				Assert.Throws<OperationCanceledException> (() => book.ApplyContactSync (a.Id, grant, [2], delta, new CancellationToken (true)));
				Assert.That (book.ReadContactGrant (a.Id)!.Value.Cursor, Is.EqualTo ("first"));
				Assert.That (book.SearchContacts (a.Id, "one"), Is.EqualTo (new[] { address }));
				Assert.That (book.ApplyContactSync (a.Id, grant, [2], delta, default), Is.True);
				Assert.That (book.SearchContacts (a.Id, "one"), Is.Empty);
				Assert.That (book.SearchContacts (a.Id, "new").Single ().Name, Is.EqualTo ("Different"));

				grant = book.ReadContactGrant (a.Id);
				book.ClearContacts (a.Id);
				Assert.That (book.ApplyContactSync (a.Id, grant, [3], snapshot, default), Is.False);
				Assert.That (book.ReadContactGrant (a.Id), Is.Null);
				Assert.That (book.SearchContacts (a.Id, "example"), Is.Empty);
				Assert.That (book.SearchContacts (b.Id, "one"), Is.EqualTo (new[] { address }));
				book.Delete (b.Id);
				Assert.That (book.SearchContacts (b.Id, "example"), Is.Empty);
				Assert.That (book.ApplyContactSync (b.Id, null, [1], snapshot, default), Is.False);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void StoresSentCopyDefaultsAndExplicitOverrides ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-sent-");
			try {
				var gmail = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "google", "imap.gmail.com", 993);
				var outlook = new MailAccount (Guid.NewGuid (), MailHost.Microsoft365, "user@live.de", "outlook.office365.com", 993);
				var other = new MailAccount (Guid.NewGuid (), MailHost.Other, "generic", "mail.example", 993);
				var book = new AccountBook (root.FullName);

				book.Save (gmail with { Sent = "Archive/Sent" }, [1]);
				book.Save (other, [2]);
				book.Save (outlook, [3]);
				using (var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "accounts.db")};Pooling=False")) {
					db.Open ();
					using var cmd = db.CreateCommand ();
					cmd.CommandText = "PRAGMA user_version";
					Assert.That (cmd.ExecuteScalar (), Is.EqualTo (3));
				}

				var accounts = book.List ();
				var saved = accounts.Single (a => a.Id == gmail.Id);
				Assert.That (gmail.ServerSavesSent && saved.ServerSavesSent, Is.True);
				Assert.That (accounts.Single (a => a.Id == outlook.Id).ServerSavesSent, Is.True);
				Assert.That (saved.Sent, Is.EqualTo ("Archive/Sent"));
				Assert.That (other.ServerSavesSent || accounts.Single (a => a.Id == other.Id).ServerSavesSent, Is.False);
				Assert.That (saved.Archive, Is.Null);
				var reviewed = other with { FoldersConfigured = true, Drafts = "My drafts", Archive = "Work/Filed", ServerSavesSent = true };
				book.UpdateSettings (reviewed, null, null, false);
				book.Save (saved with { ServerSavesSent = false, Archive = "Saved" }, [1]);
				var reopened = new AccountBook (root.FullName).List ();
				Assert.That (reopened.Single (a => a.Id == other.Id), Is.EqualTo (reviewed));
				Assert.That (reopened.Single (a => a.Id == gmail.Id).ServerSavesSent, Is.False);
				Assert.That (reopened.Single (a => a.Id == gmail.Id).Archive, Is.EqualTo ("Saved"));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void VersionOneNameCanBeEditedIndependentlyAfterUpgrade ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-identity-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Pop3, "user", "pop.example.org", 995) { DisplayName = "Original name" };

				book.Save (account, [1]);
				using (var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "accounts.db")};Pooling=False")) {
					db.Open ();
					using var cmd = db.CreateCommand ();
					cmd.CommandText = "DROP TABLE contact_grants; DROP TABLE contact_addresses; ALTER TABLE sender_names DROP COLUMN description; PRAGMA user_version=1;";
					cmd.ExecuteNonQuery ();
				}

				var migrated = book.List ().Single ();
				Assert.That (migrated, Is.EqualTo (account with { Description = "Original name" }));

				var edited = migrated with { Description = "Private mailbox", DisplayName = "" };
				book.UpdateSettings (edited, null, null, false);
				Assert.That (new AccountBook (root.FullName).List ().Single (), Is.EqualTo (edited));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void DeleteRemovesOnlySelectedProfileAndItsCredentials ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-delete-");

			try {
				var book = new AccountBook (root.FullName);
				var a = new MailAccount (Guid.NewGuid (), MailHost.Other, "one", "imap.example", 993) {
					EmailAddress = "one@example.org", Smtp = new SmtpSettings ("smtp.example", 465, ConnectionSecurity.SslTls, "one")
				};
				var b = a with { Id = Guid.NewGuid (), Login = "two" };

				foreach (var account in new[] { a, b }) {
					book.Save (account, [1], new Dictionary<string, int> { ["INBOX"] = 2 }, [3]);
					book.SetFolderExpanded ($"{account.Id:N}/folder", true);
					book.SetPhotoGrant (account.Id, [4], true);
				}

				book.Delete (a.Id);
				Assert.That (book.ReadPhotoGrant (a.Id), Is.Null);
				Assert.That (book.ReadPhotoGrant (b.Id)!.Value.Credential, Is.EqualTo (new byte[] { 4 }));
				Assert.That (book.ReadPhotoGrant (b.Id)!.Value.Directory, Is.True);
				book.SetPhotoGrant (b.Id, null, false);
				Assert.That (book.ReadPhotoGrant (b.Id), Is.Null);
				Assert.That (book.ReadCredential (b.Id), Is.EqualTo (new byte[] { 1 }));
				Assert.That (book.List (), Is.EqualTo (new[] { b }));
				Assert.Throws<KeyNotFoundException> (() => book.ReadCredential (a.Id));
				Assert.That (book.FolderUnreadCounts (a.Id), Is.Empty);
				Assert.That (book.FolderExpansion ().Keys, Is.EqualTo (new[] { $"{b.Id:N}/folder" }));
				using var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "accounts.db")};Pooling=False");
				db.Open ();
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "SELECT id FROM submission_settings";
				Assert.That (Guid.Parse ((string)cmd.ExecuteScalar ()!), Is.EqualTo (b.Id));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void ManageUpdatesSettingsWithoutReassigningIdentityOrSecrets ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-manage-");

			try {
				var book = new AccountBook (root.FullName);
				var a = new MailAccount (Guid.NewGuid (), MailHost.Other, "login", "imap.example.org", 993) {
					EmailAddress = "alias@example.org", FoldersConfigured = true, Sent = "Sent",
					Smtp = new SmtpSettings ("smtp.example.org", 465, ConnectionSecurity.SslTls, "login")
				};
				book.Save (a, [1], protectedSmtpPassword: [2]);
				var edited = a with { Port = 143, Security = ConnectionSecurity.StartTls, DisplayName = "DoodleMail Tester", Description = "Personal mail" };
				book.UpdateSettings (edited, null, null, false);
				Assert.That (book.List ().Single (), Is.EqualTo (edited));
				Assert.That (book.ReadCredential (a.Id), Is.EqualTo (new byte[] { 1 }));
				using var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "accounts.db")};Pooling=False");
				db.Open ();
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "SELECT credential FROM submission_settings";
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (new byte[] { 2 }));
				edited = edited with { Smtp = edited.Smtp! with { Host = "submission.example.org" } };
				book.UpdateSettings (edited, [3], null, false);
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (DBNull.Value));
				Assert.That (book.ReadCredential (a.Id), Is.EqualTo (new byte[] { 3 }));
				book.UpdateSettings (edited, null, [4], false);
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (new byte[] { 4 }));
				book.UpdateSettings (edited, null, null, true);
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (DBNull.Value));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void FolderCountsSurviveRestartAndPartialRefresh ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-unread-");

			try {
				var book = new AccountBook (root.FullName);
				var a = new MailAccount (Guid.NewGuid (), MailHost.Other, "a", "mail.example", 993);
				var b = a with { Id = Guid.NewGuid (), Login = "b" };
				book.Save (a, [1], new Dictionary<string, int> { ["Work/Drafts"] = 65, ["Home/Drafts"] = 12 });
				book.Save (b, [2], new Dictionary<string, int> { ["Work/Drafts"] = 4 });
				book.Save (a, [1], new Dictionary<string, int> { ["Home/Drafts"] = 0 });
				book.SetFolderUnreadCount (a.Id, "Work/Drafts", 64);
				var reopened = new AccountBook (root.FullName);
				var counts = reopened.FolderUnreadCounts (a.Id);
				Assert.That (counts["Home/Drafts"], Is.Zero);
				Assert.That (counts["Work/Drafts"], Is.EqualTo (64));
				Assert.That (reopened.FolderUnreadCounts (b.Id)["Work/Drafts"], Is.EqualTo (4));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void ReopenKeepsCredentialsSeparateAndRejectsDuplicateMailbox ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-accounts-");

			try {
				var book = new AccountBook (root.FullName);
				var a = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "a@example.org", "imap.gmail.com", 993);
				var b = a with { Id = Guid.NewGuid (), Login = "b@example.org", FoldersConfigured = true, Sent = "Mail/Sent Items", Drafts = null,
					EmailAddress = "alias@example.org", Security = ConnectionSecurity.StartTls, Smtp = new SmtpSettings ("smtp.example.org", 465, ConnectionSecurity.SslTls, "other") };
				book.Save (a, [1]);
				book.Save (b, [2]);
				book.Save (a, [3]);
				book.SetFolderExpanded ($"{a.Id}/projects", true);
				book.SetFolderExpanded ($"{b.Id}/projects", true);
				book.SetFolderExpanded ($"{b.Id}/projects", false);
				Assert.Throws<SqliteException> (() => book.Save (b with { Id = Guid.NewGuid (), Login = b.Login.ToUpperInvariant () }, [4]));
				var reopened = new AccountBook (root.FullName);
				Assert.That (reopened.FolderExpansion ()[$"{a.Id}/projects"], Is.True);
				Assert.That (reopened.FolderExpansion ()[$"{b.Id}/projects"], Is.False);
				Assert.That (reopened.List (), Is.EqualTo (new[] { a, b }));
				Assert.That (reopened.ReadCredential (a.Id), Is.EqualTo (new byte[] { 3 }));
				Assert.That (reopened.ReadCredential (b.Id), Is.EqualTo (new byte[] { 2 }));
			} finally {
				root.Delete (true);
			}
		}
	}
}
