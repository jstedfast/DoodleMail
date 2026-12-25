// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class AccountBookTests
	{
		/// <summary>
		/// Local lists follow saved cards across edits and deletion, without confusing raw addresses with
		/// contacts.
		/// </summary>
		/// <remarks>
		/// The card and an independent recipient initially share a mailbox. Reopening the book and editing the
		/// card must expose both addresses without allowing a stale group edit.
		/// </remarks>
		[Test]
		public void LocalContactListResolvesCurrentAddressesAndPreservesStandaloneMembers ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-list-");

			try {
				var book = new AccountBook (root.FullName);
				var person = new ContactChange (string.Empty, [new ContactAddress ("Ada", "ada@example.org")]) { DisplayName = "Ada" };
				var id = book.SaveLocalContact (person, null);
				var group = new ContactGroup (Guid.Empty, "local:1", "Team", false) {
					Members = [new ContactGroupMember (id), new ContactGroupMember (string.Empty, "ADA@example.org", string.Empty, "oneOff")]
				};

				book.SaveContactGroup (null, group, null);
				var category = book.SaveContactGroup (null, new ContactGroup (Guid.Empty, "local:2", "Team", true, "preset5"), null)!;
				var assigned = book.SaveContactGroup (category, category with { Members = [new ContactGroupMember (id)] }, null)!;

				var reopened = new AccountBook (root.FullName);
				var lists = reopened.SearchRecipientLists (Guid.NewGuid (), "tea");
				var original = reopened.ReadLocalContact (id)!;

				Assert.That (assigned.Matches (reopened.ListContactGroups (Guid.Empty).Single (candidate => candidate.IsCategory)), Is.True);
				Assert.Throws<InvalidOperationException> (() => book.SaveContactGroup (category, null, null));
				Assert.That (lists.Single ().Recipients.Single ().Address, Is.EqualTo ("ada@example.org"));
				reopened.SaveLocalContact (person with { Addresses = [new ContactAddress ("Ada", "new@example.org")] }, original);
				Assert.That (book.GetContactListRecipients (Guid.Empty, group.Key).Select (recipient => recipient.Address),
					Is.EquivalentTo (new[] { "new@example.org", "ADA@example.org" }));
				reopened.DeleteLocalContacts ([reopened.ReadLocalContact (id)!]);
				Assert.That (book.GetContactListRecipients (Guid.Empty, group.Key).Single ().Address, Is.EqualTo ("ADA@example.org"));
				Assert.That (book.ListContactGroups (Guid.Empty).Single (candidate => candidate.IsCategory).Members, Is.Empty);
				Assert.Throws<InvalidOperationException> (() => book.SaveContactGroup (lists.Single ().List, null, null));
				var updated = book.ListContactGroups (Guid.Empty).Single (candidate => !candidate.IsCategory);
				book.SaveContactGroup (updated, updated with { Name = "Staff", Description = "Office contacts" }, null);
				Assert.That (reopened.ListContactGroups (Guid.Empty).Single (candidate => !candidate.IsCategory).Description, Is.EqualTo ("Office contacts"));
				Assert.That (book.SearchRecipientLists (Guid.Empty, "team"), Is.Empty);
				book.SaveContactGroup (book.ListContactGroups (Guid.Empty).Single (candidate => !candidate.IsCategory), null, null);
				Assert.That (book.ListContactGroups (Guid.Empty).Single ().Color, Is.EqualTo ("preset5"));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Removing the last mailbox clears local list links but preserves categories and independently
		/// entered addresses.
		/// </summary>
		/// <remarks>
		/// Keeping one address preserves both list links. A rejected attempt to add the addressless card back
		/// must leave the list unchanged.
		/// </remarks>
		[Test]
		public void LocalContactLosesListMembershipOnlyWhenLastEmailIsRemoved ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-list-email-");

			try {
				var book = new AccountBook (root.FullName);
				var first = new ContactAddress ("Ada", "ada@example.org");
				var second = new ContactAddress ("Ada", "work@example.org");
				var contact = new ContactChange (string.Empty, [first, second]) { DisplayName = "Ada" };
				var id = book.SaveLocalContact (contact, null);
				var card = new ContactGroupMember (id);
				var standalone = new ContactGroupMember (string.Empty, second.Address, "Ada", "oneOff");
				var list = new ContactGroup (Guid.Empty, "local:1", "Team", false) { Members = [card, standalone] };
				var category = new ContactGroup (Guid.Empty, "local:2", "Friends", true) { Members = [card] };

				book.SaveContactGroup (null, list, null);
				book.SaveContactGroup (null, list with { Id = "local:3", Name = "Staff", Members = [card] }, null);
				book.SaveContactGroup (null, category, null);
				book.SaveLocalContact (contact with { Addresses = [second] }, book.ReadLocalContact (id));
				Assert.That (book.ListContactGroups (Guid.Empty).All (group => group.Members.Contains (card)), Is.True);

				book.SaveLocalContact (contact with { Addresses = [] }, book.ReadLocalContact (id));
				var groups = book.ListContactGroups (Guid.Empty);
				var team = groups.Single (group => group.Id == list.Id);

				Assert.That (groups.Single (group => group.IsCategory).Members, Is.EqualTo (category.Members));
				Assert.That (groups.Single (group => group.Name == "Staff").Members, Is.Empty);
				Assert.That (team.Members, Is.EqualTo (new[] { standalone }));
				Assert.Throws<InvalidOperationException> (() => book.SaveContactGroup (team, team with { Members = [card, standalone] }, null));
				Assert.That (book.ListContactGroups (Guid.Empty).Single (group => group.Id == list.Id).Matches (team), Is.True);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Google labels follow provider changes, while account-local categories survive contact refreshes.
		/// </summary>
		/// <remarks>
		/// Advancing the cursor invalidates the earlier grant. The refreshed label keeps its private
		/// description, and clearing the account removes its groups.
		/// </remarks>
		[Test]
		public void ProviderGroupsRespectContactGrantsAndLocalCategoryOwnership ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-groups-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "user", "imap.example", 993);
				var list = new ContactGroup (account.Id, "contactGroups/team", "Team", false);
				var card = new ContactChange ("people/1", [new ContactAddress ("Ada", "ada@example.org"), new ContactAddress ("Ada", "a@example.org")]) {
					GroupKeys = [list.Key]
				};
				var batch = new ContactSyncBatch (true, [card], "first") { Lists = [list] };
				var category = new ContactGroup (account.Id, "local:a", "Friends", true, "preset4") { Members = [new ContactGroupMember (card.Id)] };

				book.Save (account, []);
				Assert.That (book.ApplyContactSync (account.Id, null, [], batch, default), Is.True);
				var grant = book.ReadContactGrant (account.Id);
				book.SaveContactGroup (null, category, grant);
				var saved = book.ListContactGroups (account.Id).Single (group => !group.IsCategory);
				book.SaveContactGroup (saved, saved with { Description = "Private notes" }, grant);
				Assert.That (book.ListContacts (account.Id).Single ().PrimaryAddress, Is.EqualTo ("ada@example.org"));
				Assert.That (book.SearchRecipientLists (account.Id, "team").Single ().Recipients.Single ().Address, Is.EqualTo ("ada@example.org"));
				Assert.That (book.SearchRecipientLists (Guid.NewGuid (), "team"), Is.Empty);

				var refresh = batch with { Cursor = "second", Changes = [card with { GroupKeys = [] }] };

				Assert.That (book.ApplyContactSync (account.Id, grant, [], refresh, default), Is.True);
				Assert.That (book.ListContactGroups (account.Id).Single (group => group.IsCategory).Members, Is.EqualTo (category.Members));
				Assert.That (book.ListContactGroups (account.Id).Single (group => !group.IsCategory).Description, Is.EqualTo ("Private notes"));
				Assert.That (book.SearchRecipientLists (account.Id, "team"), Is.Empty);
				Assert.Throws<InvalidOperationException> (() => book.SaveContactGroup (list, null, grant));
				Assert.That (book.ApplyContactSync (account.Id, grant, [], refresh with { Lists = [] }, default), Is.False);
				Assert.That (book.ListContactGroups (account.Id), Has.Count.EqualTo (2));
				book.ClearContacts (account.Id);
				Assert.That (book.ListContactGroups (account.Id), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// An omitted list snapshot retains Outlook routes, including cards outside the default folder.
		/// </summary>
		/// <remarks>
		/// A later successful empty snapshot removes the lists but not the contacts or their categories.
		/// </remarks>
		[Test]
		public void OutlookListsRetainProviderRecipientsAcrossPartialRefresh ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-outlook-groups-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Microsoft365, "user", "imap.example", 993);
				var category = new ContactGroup (account.Id, "cat", "Team", true, "preset3");
				var card = new ContactChange ("card", [new ContactAddress ("Ada", "other@example.org")]) { GroupKeys = [category.Key] };
				var list = new ContactGroup (account.Id, "list", "Team", false) {
					Version = "v1", Members = [
						new ContactGroupMember ("card", "ada@example.org", "Ada", "contact", "routing-id"),
						new ContactGroupMember ("outside", "external@example.org", "Guest", "contact", "other-id"),
						new ContactGroupMember (string.Empty, "extra@example.org", string.Empty, "oneOff")
					]
				};
				var batch = new ContactSyncBatch (true, [card], "first") { Lists = [list], Categories = [category] };

				book.Save (account, []);
				Assert.That (book.ApplyContactSync (account.Id, null, [], batch, default), Is.True);
				var partial = new ContactSyncBatch (false, [card with { GroupKeys = null }], "second");

				Assert.That (book.ApplyContactSync (account.Id, book.ReadContactGrant (account.Id), [], partial, default), Is.True);
				var cached = book.SearchRecipientLists (account.Id, "Team").Single ();

				Assert.That (list.Matches (cached.List), Is.True);
				Assert.That (cached.Recipients.Select (recipient => recipient.Address), Is.EquivalentTo (list.Members.Select (member => member.Address)));
				book.SaveContactGroup (cached.List, list with { Members = [list.Members[1]], Version = "v2" }, book.ReadContactGrant (account.Id));
				Assert.That (book.GetContactListRecipients (account.Id, list.Key).Single ().Address, Is.EqualTo ("external@example.org"));

				var empty = new ContactSyncBatch (false, [], "third") { Lists = [] };

				Assert.That (book.ApplyContactSync (account.Id, book.ReadContactGrant (account.Id), [], empty, default), Is.True);
				Assert.That (book.ListContactGroups (account.Id).Single ().Members.Single ().ContactId, Is.EqualTo (card.Id));
				Assert.That (book.SearchRecipientLists (account.Id, "Team"), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public void BulkFavoritesAddMixedSelectionThenRemoveIt (bool local)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-bulk-favorites-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "user", "imap.example", 993);
				var changes = new[] { "Alice", "Bob", "Chris" }.Select (name =>
					new ContactChange (name, []) { IsDeleted = false, DisplayName = name }).ToArray ();
				var owner = local ? Guid.Empty : account.Id;
				string[] ids;

				if (local) {
					ids = changes.Select (change => book.SaveLocalContact (change, null)).ToArray ();
				} else {
					book.Save (account, []);
					book.ApplyContactSync (account.Id, null, [], new ContactSyncBatch (true, changes, "cursor"), default);
					ids = changes.Select (change => change.Id).ToArray ();
				}

				book.SetContactFavorites (owner, [ids[0], ids[2]], true);
				Assert.That (book.SetContactFavorites (owner, ids[..2], true), Is.EqualTo (1));
				var added = local ? book.ListLocalContacts () : book.ListContacts (owner);
				Assert.That (added.Select (p => p.IsFavorite), Is.EqualTo (new[] { true, true, true }));

				Assert.That (book.SetContactFavorites (owner, ids[..2], false), Is.EqualTo (2));
				var removed = local ? book.ListLocalContacts () : book.ListContacts (owner);
				Assert.That (removed.Where (p => p.IsFavorite).Select (p => p.Id), Is.EqualTo (new[] { ids[2] }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void LocalContactFieldsAndFavoritesSurviveRestartAndProviderCacheReset ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-local-people-");

			try {
				var book = new AccountBook (root.FullName);
				var change = new ContactChange ("not-a-local-id", [new ContactAddress ("Ada", "ada@example.org")]) {
					DisplayName = "Countess Lovelace", GivenName = "Ada", FamilyName = "Lovelace", Company = "Engine",
					JobTitle = "Programmer", Department = "Research", Birthday = "--12-10", Anniversary = "--07-08",
					WorkLocation = "London", CompanyNamePronunciation = "EN-jin",
					SignificantOther = "William", Notes = "line one\nline two", CreatedAt = DateTimeOffset.UtcNow.AddYears (-1),
					EmailFields = [new ContactField ("Laboratory", "ada@example.org")], Phones = [new ContactField ("Desk", "123")],
					PostalAddresses = [new ContactField ("Workshop", "PO Box 42") { Parts = new ContactAddressParts ("High St", "Bath", "", "UK", "ABC") }],
					Websites = [new ContactField ("Research", "https://example.org")]
				};
				var id = book.SaveLocalContact (change, null);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "user", "imap.example", 993);

				Assert.That (id, Is.Not.EqualTo (change.Id));
				Assert.That (Directory.GetFiles (root.FullName).Select (Path.GetFileName), Is.EqualTo (new[] { "local-contacts.db" }));
				Assert.That (book.SetLocalContactFavorite (id, true), Is.True);
				Assert.That (book.SetLocalContactFavorite (id, true), Is.False);
				book.Save (account, []);
				book.ApplyContactSync (account.Id, null, [], new ContactSyncBatch (true, [change], "cursor"), default);
				File.Delete (Path.Combine (root.FullName, "contacts.db"));
				book = new AccountBook (root.FullName);

				Assert.That (book.ListContacts (account.Id), Is.Empty);
				book.Delete (account.Id);
				var person = book.ListLocalContacts ().Single ();
				Assert.That (person.Id, Is.EqualTo (id));
				Assert.That (person.AccountId, Is.EqualTo (Guid.Empty));
				Assert.That (person.Name, Is.EqualTo (change.DisplayName));
				Assert.That (person.GivenName, Is.EqualTo (change.GivenName));
				Assert.That (person.FamilyName, Is.EqualTo (change.FamilyName));
				Assert.That (person.Company, Is.EqualTo (change.Company));
				Assert.That ((person.WorkLocation, person.CompanyNamePronunciation), Is.EqualTo (("London", "EN-jin")));
				Assert.That (person.JobTitle, Is.EqualTo (change.JobTitle));
				Assert.That (person.Department, Is.EqualTo (change.Department));
				Assert.That (person.Birthday, Is.EqualTo (change.Birthday));
				Assert.That (person.Anniversary, Is.EqualTo (change.Anniversary));
				Assert.That (person.SignificantOther, Is.EqualTo (change.SignificantOther));
				Assert.That (person.Notes, Is.EqualTo (change.Notes));
				Assert.That (person.EmailFields, Is.EqualTo (change.EmailFields));
				Assert.That (person.Phones, Is.EqualTo (change.Phones));
				Assert.That (person.PostalAddresses, Is.EqualTo (change.PostalAddresses));
				Assert.That (person.Websites, Is.EqualTo (change.Websites));
				Assert.That (book.SaveLocalContact (change with { Addresses = [], DisplayName = "Addressless", CreatedAt = DateTimeOffset.UtcNow }, person), Is.EqualTo (id));

				person = book.ListLocalContacts ().Single ();
				Assert.That (person.AddedAt, Is.EqualTo (change.CreatedAt));
				Assert.That (person.IsFavorite, Is.True);
				Assert.That (person.Name, Is.EqualTo ("Addressless"));
				Assert.That (person.HasEmailAddress, Is.False);
				Assert.That (book.SearchRecipientContacts (account.Id, "ada"), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void LocalContactUpgradePreservesFavoriteAndEditRevision ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-local-contacts-upgrade-");

			try {
				var book = new AccountBook (root.FullName);
				var change = new ContactChange ("", [new ContactAddress ("Ada", "ada@example.org")]) { Notes = "Original" };
				var id = book.SaveLocalContact (change, null);
				book.SetLocalContactFavorite (id, true);
				var original = book.ListLocalContacts ().Single ();

				using (var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "local-contacts.db")};Pooling=False")) {
					db.Open ();
					using var cmd = db.CreateCommand ();
					cmd.CommandText = """
						DROP TRIGGER remove_contact_links;
						DROP TABLE group_links;
						DROP TABLE contact_groups;
						DROP TABLE photos;
						DROP INDEX local_address_key;
						ALTER TABLE people DROP COLUMN work_location;
						ALTER TABLE people DROP COLUMN company_name_pronunciation;
						PRAGMA user_version=1;
						""";
					cmd.ExecuteNonQuery ();
				}

				book = new AccountBook (root.FullName);
				var person = book.ListLocalContacts ().Single ();
				Assert.That (book.ListContactGroups (Guid.Empty), Is.Empty);
				Assert.That ((person.WorkLocation, person.CompanyNamePronunciation), Is.EqualTo (("", "")));
				Assert.That ((person.IsFavorite, person.Notes, person.AddedAt), Is.EqualTo ((true, "Original", original.AddedAt)));
				Assert.That (person.Addresses, Is.EqualTo (original.Addresses));
				book.SaveLocalContact (change with { WorkLocation = "Office", CompanyNamePronunciation = "EN-jin" }, original);
				person = book.ListLocalContacts ().Single ();
				Assert.That ((person.WorkLocation, person.CompanyNamePronunciation), Is.EqualTo (("Office", "EN-jin")));
				Assert.Throws<InvalidOperationException> (() => book.SaveLocalContact (change, original));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void StaleOrMissingLocalSnapshotsCannotOverwriteOrPartiallyDeleteDuplicates ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-local-snapshots-");

			try {
				var book = new AccountBook (root.FullName);
				var change = new ContactChange ("", []) { DisplayName = "Alex" };
				book.SaveLocalContact (change, null);
				book.SaveLocalContact (change, null);
				var pair = book.ListLocalContacts ();
				Assert.That (pair.Count, Is.EqualTo (2));
				Assert.That (pair[0].Id, Is.Not.EqualTo (pair[1].Id));

				var secondBook = new AccountBook (root.FullName);
				secondBook.SaveLocalContact (change with { Notes = "Just edited" }, pair[1]);
				Assert.Throws<InvalidOperationException> (() => book.SaveLocalContact (change, pair[1]));
				Assert.Throws<InvalidOperationException> (() => book.DeleteLocalContacts (pair));
				var edited = book.ReadLocalContact (pair[1].Id)!;
				Assert.That (edited.Notes, Is.EqualTo ("Just edited"));

				secondBook.DeleteLocalContacts ([edited]);
				Assert.That (book.ReadLocalContact (edited.Id), Is.Null);
				Assert.Throws<InvalidOperationException> (() => book.SaveLocalContact (change, edited));
				Assert.Throws<InvalidOperationException> (() => book.DeleteLocalContacts ([pair[0], edited]));
				Assert.That (book.ListLocalContacts ().Single ().Id, Is.EqualTo (pair[0].Id));
				book.DeleteLocalContacts ([pair[0]]);
				Assert.That (book.ListLocalContacts (), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void RecipientDetailsPreferTheMessageAccountThenLocalAndReturnAllAddresses ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-recipient-details-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "one", "imap.example", 993);
				var other = account with { Id = Guid.NewGuid (), Login = "two" };
				var address = new ContactAddress ("Ada", "ada@example.org");
				var alias = new ContactAddress ("Ada", "alias@example.org");
				var change = new ContactChange ("provider", [address, alias]) { Company = "Engine" };
				var local = book.SaveLocalContact (change, null);

				book.Save (account, []);
				book.Save (other, []);
				book.ApplyContactSync (account.Id, null, [], new ContactSyncBatch (true, [change], "cursor"), default);

				var person = book.FindRecipientContact (account.Id, " ALIAS@EXAMPLE.ORG ")!;
				Assert.That (book.ReadContactAddresses (account.Id, default).Contains ("ALIAS@EXAMPLE.ORG"), Is.True);
				Assert.That (book.ReadContactAddresses (other.Id, default), Is.Empty);
				Assert.That (book.ReadContactAddresses (Guid.Empty, default), Is.EquivalentTo (new[] { address.Address, alias.Address }));
				Assert.That ((person.Id, person.AccountId, person.Company), Is.EqualTo ((change.Id, account.Id, change.Company)));
				Assert.That (person.Addresses, Is.EquivalentTo (new[] { address.Address, alias.Address }));
				Assert.That (book.FindRecipientContact (account.Id, "ada"), Is.Null);
				Assert.That (book.FindRecipientContact (other.Id, alias.Address)?.Id, Is.EqualTo (local));
				Assert.That (book.FindRecipientContact (Guid.Empty, address.Address)?.AccountId, Is.EqualTo (Guid.Empty));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void RecipientSearchRanksAndLimitsAfterCombiningLocalAndSelectedAccount ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-local-ranking-");

			try {
				var book = new AccountBook (root.FullName);
				var selected = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "first", "imap.example", 993);
				var other = selected with { Id = Guid.NewGuid (), Login = "second" };
				var exact = new ContactAddress ("Exact", "q@example.org");
				var favorite = new ContactAddress ("Z local favorite", "Q@EXAMPLE.ORG.uk");
				var alias = new ContactAddress ("A provider alias", "q@example.org.uk");
				var substring = new ContactAddress ("Substring", "a-q@example.org");
				var hidden = new ContactAddress ("Private", exact.Address + ".secret");
				var rows = Enumerable.Range (0, 12).Select (i => new ContactChange (i.ToString (),
					[new ContactAddress ("Prefix " + i.ToString ("D2"), exact.Address + "." + i)])).ToList ();

				rows.Add (new ContactChange ("exact", [exact]));
				rows.Add (new ContactChange ("alias", [alias]));
				book.Save (selected, []);
				book.Save (other, []);
				book.ApplyContactSync (selected.Id, null, [], new ContactSyncBatch (true, rows, "one"), default);
				book.ApplyContactSync (other.Id, null, [], new ContactSyncBatch (true, [new ContactChange ("hidden", [hidden])], "two"), default);
				book.SetLocalContactFavorite (book.SaveLocalContact (new ContactChange ("", [favorite]), null), true);
				book.SetLocalContactFavorite (book.SaveLocalContact (new ContactChange ("", [substring]), null), true);

				Assert.That (book.SearchContacts (selected.Id, exact.Address)[1], Is.EqualTo (alias));
				var results = book.SearchRecipientContacts (selected.Id, "  " + exact.Address.ToUpperInvariant () + " ");
				Assert.That (results, Is.EqualTo (new[] { exact, favorite }.Concat (rows.Take (8).Select (row => row.Addresses.Single ()))));
				Assert.That (book.SearchRecipientContacts (selected.Id, ".secret"), Is.Empty);
				book.ClearContacts (selected.Id);
				Assert.That (book.SearchRecipientContacts (selected.Id, exact.Address), Is.EqualTo (new[] { favorite, substring }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void AddressBookGroupsByProviderIdentityInsteadOfNameOrMailbox ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-people-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "one", "imap.example", 993);
				var shared = new ContactAddress ("Alex", "team@example.org");
				var snapshot = new ContactSyncBatch (true, [
					new ContactChange ("1", [shared, new ContactAddress ("Alex", "alex@example.org")]),
					new ContactChange ("2", [shared]), new ContactChange ("3", [new ContactAddress ("", "info@example.org")])
				], "cursor");

				book.Save (account, [9]);
				book.ApplyContactSync (account.Id, null, [1], snapshot, default);
				var people = book.ListContacts (account.Id);

				Assert.That (people.Count, Is.EqualTo (3));
				Assert.That (people.All (p => p.AccountId == account.Id), Is.True);
				Assert.That (people.Single (p => p.Id == "1").Addresses, Is.EquivalentTo (new[] { "team@example.org", "alex@example.org" }));
				Assert.That (people.Single (p => p.Id == "3").Name, Is.EqualTo ("info@example.org"));
				Assert.That (book.ListContacts (Guid.NewGuid ()), Is.Empty);
				book.ClearContacts (account.Id);
				Assert.That (book.ListContacts (account.Id), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void RecipientFavoritesBreakTiesWithoutOutrankingBetterMatches ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-recipient-ranking-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "one", "imap.example", 993);
				var exact = new ContactAddress ("Alex Adams", "alex@example.org");
				var favorite = new ContactAddress ("Alex Zimmer", "alex@example.org.uk");
				var alias = new ContactAddress ("Alex Baker", favorite.Address);
				var substring = new ContactAddress ("Dr. Alex", "dr.alex@example.org");
				var snapshot = new ContactSyncBatch (true, [
					new ContactChange ("1", [exact]), new ContactChange ("2", [favorite]),
					new ContactChange ("3", [alias]), new ContactChange ("4", [substring])
				], "cursor");

				book.Save (account, [9]);
				book.ApplyContactSync (account.Id, null, [1], snapshot, default);
				book.SetContactFavorite (account.Id, "2", true);
				book.SetContactFavorite (account.Id, "4", true);

				Assert.That (book.SearchContacts (account.Id, "Alex"), Is.EqualTo (new[] { favorite, exact, substring }));
				Assert.That (book.SearchContacts (account.Id, "ALEX@example.org"), Is.EqualTo (new[] { exact, favorite, substring }));
				book.SetContactFavorite (account.Id, "2", false);
				Assert.That (book.SearchContacts (account.Id, "Alex"), Is.EqualTo (new[] { exact, alias, substring }));
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (3, false)]
		[TestCase (4, false)]
		[TestCase (4, true)]
		[TestCase (5, true)]
		public void ExistingContactsSurviveMigrationAndReceiveMissingFieldsOnRefresh (int version, bool hasFavorites)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-contact-upgrade-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Microsoft365, "one", "imap.example", 993);
				var address = new ContactAddress ("The Countess", "ada@example.org");
				var change = new ContactChange ("1", [address]);
				var other = change with { Id = "2" };
				var snapshot = new ContactSyncBatch (true, [change, other], "old-cursor");
				var created = new DateTimeOffset (2014, 3, 5, 0, 0, 0, TimeSpan.FromHours (2));

				book.Save (account, [9]);
				book.ApplyContactSync (account.Id, null, [1], snapshot, default);
				book.SetContactFavorite (account.Id, other.Id, true);
				using (var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "accounts.db")};Pooling=False")) {
					db.Open ();
					using var cmd = db.CreateCommand ();
					cmd.CommandText = """
						ATTACH DATABASE $cache AS contacts;
						INSERT INTO contact_addresses SELECT * FROM contacts.addresses;
						INSERT INTO contact_details SELECT id,contact,given_name,family_name,company,added_at,display_name,
							favorite,phones,postal_addresses,job_title,department,birthday,websites,notes FROM contacts.details;
						DETACH DATABASE contacts;
						""";
					var cachePath = Path.Combine (root.FullName, "contacts.db");
					cmd.Parameters.AddWithValue ("$cache", cachePath);
					cmd.ExecuteNonQuery ();
					File.Delete (cachePath);
					cmd.CommandText = """
						ALTER TABLE profiles DROP COLUMN sort_order;
						DROP TABLE sending_identities;
						ALTER TABLE sender_names DROP COLUMN preferred_sender;
						ALTER TABLE contact_details DROP COLUMN birthday;
						ALTER TABLE contact_details DROP COLUMN websites;
						ALTER TABLE contact_details DROP COLUMN notes;
						""";
					if (version < 5)
						cmd.CommandText += "ALTER TABLE contact_addresses DROP COLUMN label;";
					if (version == 3) {
						cmd.CommandText += "DROP TABLE contact_details; PRAGMA user_version=3";
					} else {
						if (version == 4) {
							cmd.CommandText += """
								ALTER TABLE contact_details DROP COLUMN phones;
								ALTER TABLE contact_details DROP COLUMN postal_addresses;
								ALTER TABLE contact_details DROP COLUMN job_title;
								ALTER TABLE contact_details DROP COLUMN department;
								""";
						}
						cmd.CommandText += $"UPDATE contact_details SET added_at=1, company='Old Co'; PRAGMA user_version={version};";
						if (!hasFavorites)
							cmd.CommandText += "ALTER TABLE contact_details DROP COLUMN display_name; ALTER TABLE contact_details DROP COLUMN favorite;";
					}
					cmd.ExecuteNonQuery ();
				}

				var beforeMigration = DateTimeOffset.UtcNow;
				var grant = book.ReadContactGrant (account.Id)!.Value;
				var cached = book.ListContacts (account.Id);
				var firstSeen = cached.Single (p => p.Id == other.Id).AddedAt;

				Assert.That (grant.Credential, Is.EqualTo (new byte[] { 1 }));
				Assert.That (grant.Cursor, Is.Empty);
				Assert.That (cached.Count, Is.EqualTo (2));
				Assert.That (cached[0].Addresses, Is.EqualTo (new[] { address.Address }));
				Assert.That (cached[0].EmailFields, Is.EqualTo (new[] { new ContactField ("Email", address.Address) }));
				Assert.That (cached.Single (p => p.Id == other.Id).IsFavorite, Is.EqualTo (hasFavorites));
				Assert.That (cached[0].Name, Is.EqualTo (address.Name));
				Assert.That ((cached[0].Birthday, cached[0].Notes), Is.EqualTo (("", "")));
				Assert.That (cached[0].Websites, Is.Empty);
				if (version == 3)
					Assert.That (firstSeen, Is.InRange (beforeMigration, DateTimeOffset.UtcNow));
				else {
					Assert.That (firstSeen.UtcTicks, Is.EqualTo (1));
					Assert.That (cached[0].Company, Is.EqualTo ("Old Co"));
				}

				change = change with { GivenName = "Ada", FamilyName = "Lovelace", Company = "Engine Co", CreatedAt = created, Birthday = "--12-10" };
				snapshot = snapshot with { Changes = [change, other], Cursor = "new-cursor" };
				Assert.That (book.ApplyContactSync (account.Id, grant, [2], snapshot, default), Is.True);

				var reopened = new AccountBook (root.FullName);
				Assert.That (reopened.ReadContactGrant (account.Id)!.Value.Cursor, Is.EqualTo ("new-cursor"));
				var people = reopened.ListContacts (account.Id);
				var person = people.Single (p => p.Id == change.Id);

				Assert.That ((person.GivenName, person.FamilyName, person.Company), Is.EqualTo (("Ada", "Lovelace", "Engine Co")));
				Assert.That (person.AddedAt, Is.EqualTo (created));
				Assert.That (person.Birthday, Is.EqualTo ("--12-10"));
				Assert.That (people.Single (p => p.Id == other.Id).AddedAt, Is.EqualTo (firstSeen));
				Assert.That (people.Single (p => p.Id == other.Id).IsFavorite, Is.EqualTo (hasFavorites));

				var edit = new ContactSyncBatch (false, [change with { GivenName = "Augusta Ada", CreatedAt = null }], snapshot.Cursor);
				Assert.That (reopened.ApplyContactSync (account.Id, reopened.ReadContactGrant (account.Id), [2], edit, default), Is.True);
				person = reopened.ListContacts (account.Id).Single (p => p.Id == change.Id);
				Assert.That (person.GivenName, Is.EqualTo ("Augusta Ada"));
				Assert.That (person.AddedAt, Is.EqualTo (created));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void BackgroundFolderRefreshPreservesRenewedCredentialsAndAccountRemoval ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-oauth-poll-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "user", "imap.example", 993);
				var counts = new Dictionary<string, int> { ["INBOX"] = 3, ["Work"] = 0 };

				book.Save (account, [1], new Dictionary<string, int> { ["Other"] = 2 });
				book.UpdateOAuthCredential (account.Id, [1], [2]);
				book.SetFolderUnreadCounts (account.Id, counts);

				var reopened = new AccountBook (root.FullName);

				Assert.That (reopened.ReadCredential (account.Id), Is.EqualTo (new byte[] { 2 }));
				Assert.That (reopened.FolderUnreadCounts (account.Id), Is.EquivalentTo (new Dictionary<string, int> {
					["INBOX"] = 3, ["Work"] = 0, ["Other"] = 2
				}));

				reopened.Delete (account.Id);
				book.SetFolderUnreadCounts (account.Id, counts);
				Assert.That (reopened.FolderUnreadCounts (account.Id), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void StaleOAuthRenewalCannotOverwriteAReconnectedAccount ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-oauth-renew-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "user", "imap.example", 993);

				book.Save (account, [1]);
				book.UpdateOAuthCredential (account.Id, [1], [2]);
				Assert.That (book.ReadCredential (account.Id), Is.EqualTo (new byte[] { 2 }));
				book.Save (account, [3]);
				book.UpdateOAuthCredential (account.Id, [2], [4]);
				Assert.That (book.ReadCredential (account.Id), Is.EqualTo (new byte[] { 3 }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void RemovingContactsCacheKeepsAccountsAndRequestsAFullSync ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-contacts-reset-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "user", "imap.example", 993);
				var snapshot = new ContactSyncBatch (true, [new ContactChange ("1", [new ContactAddress ("Ada", "ada@example.org")])], "cursor");
				var cachePath = Path.Combine (root.FullName, "contacts.db");

				book.Save (account, [9]);
				book.ApplyContactSync (account.Id, null, [1], snapshot, default);
				var prior = book.ReadContactGrant (account.Id);
				using (var db = new SqliteConnection ($"Data Source={cachePath};Pooling=False")) {
					db.Open ();
					using var cmd = db.CreateCommand ();
					cmd.CommandText = "PRAGMA user_version";
					Assert.That (cmd.ExecuteScalar (), Is.EqualTo (5));
				}
				File.Delete (cachePath);

				Assert.That (book.List ().Single ().Id, Is.EqualTo (account.Id));
				Assert.That (book.ReadCredential (account.Id), Is.EqualTo (new byte[] { 9 }));
				var grant = book.ReadContactGrant (account.Id)!.Value;
				Assert.That (grant.Credential, Is.EqualTo (new byte[] { 1 }));
				Assert.That (grant.Cursor, Is.Empty);
				Assert.That (book.ListContacts (account.Id), Is.Empty);
				Assert.That (book.ApplyContactSync (account.Id, prior, [1], snapshot, default), Is.False);
				Assert.That (book.ApplyContactSync (account.Id, grant, [1], snapshot, default), Is.True);
				Assert.That (book.ListContacts (account.Id).Single ().Name, Is.EqualTo ("Ada"));
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (1)]
		[TestCase (2)]
		[TestCase (3)]
		public void UpgradingContactsKeepsFavoritesAndRefreshesMissingFields (int version)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-contacts-upgrade-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "user", "imap.example", 993);
				var change = new ContactChange ("1", [new ContactAddress ("Ada", "ada@example.org")]) {
					Anniversary = "--07-08", SignificantOther = "William"
				};
				var snapshot = new ContactSyncBatch (true, [change], "old-cursor");
				book.Save (account, [9]);
				book.ApplyContactSync (account.Id, null, [1], snapshot, default);
				book.SetContactFavorite (account.Id, "1", true);
				using (var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "contacts.db")};Pooling=False")) {
					db.Open ();
					using var cmd = db.CreateCommand ();
					cmd.CommandText = """
						DROP TRIGGER remove_contact_links;
						DROP TABLE group_links;
						DROP TABLE contact_groups;
						""";
					if (version < 3)
						cmd.CommandText += "ALTER TABLE details DROP COLUMN work_location; ALTER TABLE details DROP COLUMN company_name_pronunciation;";
					if (version == 1)
						cmd.CommandText += "ALTER TABLE details DROP COLUMN anniversary; ALTER TABLE details DROP COLUMN significant_other;";
					cmd.CommandText += $"PRAGMA user_version={version};";
					cmd.ExecuteNonQuery ();
				}

				var person = book.ListContacts (account.Id).Single ();
				Assert.That (book.ListContactGroups (account.Id), Is.Empty);
				Assert.That ((person.Name, person.IsFavorite), Is.EqualTo (("Ada", true)));
				Assert.That ((person.Anniversary, person.SignificantOther), Is.EqualTo (version == 1 ? ("", "") : ("--07-08", "William")));
				Assert.That ((person.WorkLocation, person.CompanyNamePronunciation), Is.EqualTo (("", "")));
				var grant = book.ReadContactGrant (account.Id)!.Value;
				Assert.That (grant.Cursor, Is.Empty);
				Assert.That (grant.Credential, Is.EqualTo (new byte[] { 1 }));

				var refreshed = change with { WorkLocation = "Office", CompanyNamePronunciation = "EN-jin" };
				book.ApplyContactSync (account.Id, grant, [2], snapshot with { Changes = [refreshed], Cursor = "new-cursor" }, default);
				person = book.ListContacts (account.Id).Single ();
				Assert.That ((person.WorkLocation, person.CompanyNamePronunciation, person.IsFavorite), Is.EqualTo (("Office", "EN-jin", true)));
				Assert.That (book.ReadContactGrant (account.Id)!.Value.Cursor, Is.EqualTo ("new-cursor"));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void ContactDetailsUseOnlyCachedMailboxesAndAreReplacedOnEdit ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-contact-fields-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "one", "imap.example", 993);
				var change = new ContactChange ("1", [
					new ContactAddress ("Ada", "z@example.org"), new ContactAddress ("Ada", "a@example.org"),
					new ContactAddress ("Ada", "A@example.org")
				]) {
					EmailFields = [new ContactField ("School", "a@EXAMPLE.org"), new ContactField ("", "z@example.org"),
						new ContactField ("Old", "gone@example.org")],
					Phones = [new ContactField ("", " "), new ContactField ("Work", "+1 555"), new ContactField ("Home", "+1 222")],
					PostalAddresses = [new ContactField ("Work", "1 Main St\nLondon"), new ContactField ("Home", "")],
					JobTitle = "Engineer", Department = "Research", Birthday = "early December", Notes = "  First line\r\n\nLast line  ",
					Anniversary = "--02-29", SignificantOther = "Alex",
					WorkLocation = "London", CompanyNamePronunciation = "EN-jin",
					Websites = [new ContactField ("Work", "https://example.org"), new ContactField ("", " "),
						new ContactField ("Blog", "https://example.org/blog")]
				};
				var snapshot = new ContactSyncBatch (true, [change], "cursor");

				book.Save (account, [9]);
				book.ApplyContactSync (account.Id, null, [1], snapshot, default);
				var person = new AccountBook (root.FullName).ListContacts (account.Id).Single ();

				Assert.That (person.EmailFields, Is.EqualTo (new[] { new ContactField ("School", "A@example.org"), new ContactField ("Email", "z@example.org") }));
				Assert.That (person.EmailFields.Select (field => field.Value), Is.EqualTo (person.Addresses));
				Assert.That (person.Phones, Is.EqualTo (change.Phones.Skip (1)));
				Assert.That (person.PostalAddresses, Is.EqualTo (change.PostalAddresses.Take (1)));
				Assert.That ((person.JobTitle, person.Department), Is.EqualTo (("Engineer", "Research")));
				Assert.That ((person.WorkLocation, person.CompanyNamePronunciation), Is.EqualTo (("London", "EN-jin")));
				Assert.That (person.Birthday, Is.EqualTo (change.Birthday));
				Assert.That ((person.Anniversary, person.SignificantOther), Is.EqualTo (("--02-29", "Alex")));
				Assert.That (person.Websites, Is.EqualTo (new[] { change.Websites[0], change.Websites[2] }));
				Assert.That (person.Notes, Is.EqualTo (change.Notes));

				var edit = new ContactChange (change.Id, change.Addresses);
				book.ApplyContactSync (account.Id, book.ReadContactGrant (account.Id), [1], new ContactSyncBatch (false, [edit], "cursor"), default);
				person = book.ListContacts (account.Id).Single ();

				Assert.That (person.EmailFields.Select (field => field.Label), Is.All.EqualTo ("Email"));
				Assert.That (person.Phones, Is.Empty);
				Assert.That (person.PostalAddresses, Is.Empty);
				Assert.That ((person.JobTitle, person.Department), Is.EqualTo (("", "")));
				Assert.That ((person.WorkLocation, person.CompanyNamePronunciation), Is.EqualTo (("", "")));
				Assert.That ((person.Birthday, person.Notes), Is.EqualTo (("", "")));
				Assert.That ((person.Anniversary, person.SignificantOther), Is.EqualTo (("", "")));
				Assert.That (person.Websites, Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void AddresslessFavoriteSurvivesEditsAndFullRefreshWithoutBecomingASuggestion ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-contact-favorite-");

			try {
				var book = new AccountBook (root.FullName);
				var a = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "one", "imap.example", 993);
				var b = a with { Id = Guid.NewGuid (), Login = "two" };
				var contact = new ContactChange ("people/one", []) {
					DisplayName = "The Countess", GivenName = "Ada", FamilyName = "King", Company = "Engine Co", IsDeleted = false
				};
				var snapshot = new ContactSyncBatch (true, [contact], "first");

				foreach (var account in new[] { a, b }) {
					book.Save (account, [9]);
					book.ApplyContactSync (account.Id, null, [1], snapshot, default);
				}

				var person = book.ListContacts (a.Id).Single ();
				Assert.That ((person.Id, person.AccountId, person.Name, person.GivenName, person.FamilyName, person.Company),
					Is.EqualTo ((contact.Id, a.Id, "The Countess", "Ada", "King", "Engine Co")));
				Assert.That (person.Addresses, Is.Empty);
				Assert.That (book.SearchContacts (a.Id, "Countess"), Is.Empty);
				Assert.That (book.SetContactFavorite (a.Id, contact.Id, true), Is.True);
				Assert.That (book.SetContactFavorite (a.Id, contact.Id, true), Is.False);
				Assert.That (book.SetContactFavorite (a.Id, "missing", true), Is.False);
				Assert.That (book.ListContacts (b.Id).Single ().IsFavorite, Is.False);

				var address = new ContactAddress ("Ada", "ada@example.org");
				var edit = new ContactSyncBatch (false, [contact with { Addresses = [address], DisplayName = "Ada" }], snapshot.Cursor);
				book.ApplyContactSync (a.Id, book.ReadContactGrant (a.Id), [1], edit, default);
				Assert.That (book.SearchContacts (a.Id, "Ada").Single (), Is.EqualTo (address));
				Assert.That (book.ListContacts (a.Id).Single ().IsFavorite, Is.True);
				book.ApplyContactSync (a.Id, book.ReadContactGrant (a.Id), [2], snapshot, default);

				book = new AccountBook (root.FullName);
				var refreshed = book.ListContacts (a.Id).Single ();
				Assert.That ((refreshed.Name, refreshed.AddedAt, refreshed.IsFavorite), Is.EqualTo ((person.Name, person.AddedAt, true)));
				Assert.That (refreshed.Addresses, Is.Empty);
				Assert.That (book.SearchContacts (a.Id, "ada"), Is.Empty);
				Assert.That (book.SetContactFavorite (a.Id, contact.Id, false), Is.True);
				Assert.That (book.ListContacts (a.Id).Single ().IsFavorite, Is.False);
			} finally {
				root.Delete (true);
			}
		}

		[TestCase ("delta")]
		[TestCase ("snapshot")]
		[TestCase ("opt-out")]
		[TestCase ("account")]
		public void RemovedContactsDoNotKeepTheirCachedCreationTime (string removal)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-contact-removal-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Microsoft365, "one", "imap.example", 993);
				var change = new ContactChange ("1", [new ContactAddress ("One", "one@example.org")]) { CreatedAt = DateTimeOffset.UnixEpoch };
				var snapshot = new ContactSyncBatch (true, [change], "first");

				book.Save (account, [1]);
				book.ApplyContactSync (account.Id, null, [1], snapshot, default);
				book.SetContactFavorite (account.Id, change.Id, true);
				switch (removal) {
				case "account":
					book.Delete (account.Id);
					book.Save (account, [1]);
					break;
				case "opt-out":
					book.ClearContacts (account.Id);
					break;
				default:
					var batch = removal == "delta" ? new ContactSyncBatch (false, [change with { Addresses = [] }], "removed") :
						new ContactSyncBatch (true, [], "removed");
					book.ApplyContactSync (account.Id, book.ReadContactGrant (account.Id), [1], batch, default);
					break;
				}

				Assert.That (book.ListContacts (account.Id), Is.Empty);
				var before = DateTimeOffset.UtcNow;
				snapshot = snapshot with { Changes = [change with { CreatedAt = null }] };
				book.ApplyContactSync (account.Id, book.ReadContactGrant (account.Id), [1], snapshot, default);
				Assert.That (book.ListContacts (account.Id).Single ().AddedAt, Is.InRange (before, DateTimeOffset.UtcNow));
				Assert.That (book.ListContacts (account.Id).Single ().IsFavorite, Is.False);
			} finally {
				root.Delete (true);
			}
		}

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

		/// <summary>
		/// Upgraded profiles keep their alphabetical order until reordered. Sender groups follow
		/// that order across restarts, credential updates, removal and new account setup.
		/// </summary>
		[Test]
		public void AccountOrderSurvivesMigrationAndProfileChanges ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				var book = new AccountBook (root.FullName);
				var work = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "work@example.org", "imap.gmail.com", 993);
				var home = work with { Id = Guid.NewGuid (), Login = "home@example.org" };
				var alias = new SendingIdentity (work, "alias@example.org", "Alias", null, false, true);

				book.Save (work, [1]);
				book.Save (home, [2]);
				book.ReplaceSendingIdentities (work, [alias with { Address = work.Login, IsDefault = true }, alias]);

				using (var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "accounts.db")};Pooling=False")) {
					db.Open ();
					using var cmd = db.CreateCommand ();

					cmd.CommandText = "ALTER TABLE profiles DROP COLUMN sort_order; PRAGMA user_version=7;";
					cmd.ExecuteNonQuery ();
				}

				Assert.That (book.List (), Is.EqualTo (new[] { home, work }));
				book.SetAccountOrder ([work.Id, home.Id]);
				book.Save (work, [3]);

				var reopened = new AccountBook (root.FullName);
				var senders = reopened.GetSendingIdentities (reopened.List ());

				Assert.That (senders.Select (sender => sender.Address), Is.EqualTo (new[] { work.Login, alias.Address, home.Login }));
				reopened.Save (work with { Id = Guid.NewGuid (), Login = "b@example.org" }, [5]);
				reopened.Save (work with { Id = Guid.NewGuid (), Login = "a@example.org" }, [4]);
				reopened.Delete (home.Id);
				Assert.That (reopened.List ().Select (account => account.Login), Is.EqualTo (new[] { work.Login, "b@example.org", "a@example.org" }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// An incomplete, duplicate or stale list cannot partially overwrite the saved order.
		/// </summary>
		[Test]
		public void InvalidAccountOrderLeavesAllPositionsUnchanged ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				var book = new AccountBook (root.FullName);
				var a = new MailAccount (Guid.NewGuid (), MailHost.Other, "a", "imap.example", 993);
				var b = a with { Id = Guid.NewGuid (), Login = "b" };

				book.Save (a, [1]);
				book.Save (b, [2]);
				book.SetAccountOrder ([b.Id, a.Id]);

				Assert.Throws<ArgumentException> (() => book.SetAccountOrder ([a.Id, a.Id]));
				Assert.Throws<InvalidOperationException> (() => book.SetAccountOrder ([a.Id]));
				Assert.Throws<InvalidOperationException> (() => book.SetAccountOrder ([a.Id, Guid.NewGuid ()]));
				Assert.That (book.List (), Is.EqualTo (new[] { b, a }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Upgrading an existing account preserves its login and local override across provider refreshes.
		/// Deleted addresses cannot remain selected or leak into another profile.
		/// </summary>
		[Test]
		public void SendingIdentitiesFollowTheAccountAcrossRefreshAndRestart ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "me@example.org", "imap.gmail.com", 993);
				var other = new MailAccount (Guid.NewGuid (), MailHost.Other, "local", "imap.example.org", 993) { EmailAddress = "work@example.org" };
				var primary = new SendingIdentity (account, account.Login, "Me", null, false, true);
				var alias = new SendingIdentity (account, "work@example.org", "Work", "reply@example.org", true, true);

				book.Save (account, [1]);
				book.Save (other, [2]);
				using (var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "accounts.db")};Pooling=False")) {
					db.Open ();
					using var cmd = db.CreateCommand ();

					cmd.CommandText = """
						ALTER TABLE profiles DROP COLUMN sort_order;
						DROP TABLE sending_identities;
						ALTER TABLE sender_names DROP COLUMN preferred_sender;
						PRAGMA user_version=6;
						""";
					cmd.ExecuteNonQuery ();
				}

				Assert.That (book.GetSendingIdentities ([account]).Single ().Address, Is.EqualTo (account.Login));
				book.ReplaceSendingIdentities (account, [primary, alias]);
				Assert.That (book.GetSendingIdentities ([account, other]), Is.EqualTo (new[] { alias, primary, SendingIdentity.FromAccount (other) }));
				book.UpdateSettings (account with { PreferredSender = account.Login }, null, null, false);
				book.ReplaceSendingIdentities (account, [alias, primary]);

				var reopened = new AccountBook (root.FullName);
				var saved = reopened.List ().Single (profile => profile.Id == account.Id);

				Assert.That (reopened.GetSendingIdentities ([saved]).First ().Address, Is.EqualTo (account.Login));
				Assert.That (reopened.ReadCredential (account.Id), Is.EqualTo (new byte[] { 1 }));
				Assert.Throws<SqliteException> (() => reopened.ReplaceSendingIdentities (account, [alias, primary, primary]));
				Assert.That (reopened.GetSendingIdentities ([saved]), Has.Count.EqualTo (2));

				reopened.UpdateSettings (saved with { PreferredSender = alias.Address }, null, null, false);
				reopened.ReplaceSendingIdentities (account, [primary with { IsDefault = true }]);
				Assert.That (reopened.List ().Single (profile => profile.Id == account.Id).PreferredSender, Is.Null);
				reopened.Delete (account.Id);
				Assert.Throws<KeyNotFoundException> (() => reopened.ReplaceSendingIdentities (account, [alias, primary]));
				reopened.Save (account, [3]);
				Assert.That (reopened.GetSendingIdentities ([account]).Single ().IsProviderManaged, Is.False);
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
					Assert.That (cmd.ExecuteScalar (), Is.EqualTo (8));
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
					cmd.CommandText = """
						ALTER TABLE profiles DROP COLUMN sort_order;
						DROP TABLE sending_identities;
						ALTER TABLE sender_names DROP COLUMN preferred_sender;
						DROP TABLE contact_grants; DROP TABLE contact_addresses; DROP TABLE contact_details;
						ALTER TABLE sender_names DROP COLUMN description;
						PRAGMA user_version=1;
						""";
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
