// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using DoodleMail.Desktop;
using DoodleMail.Storage;
using MailKit;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class LocalArchiveTests
	{
		[Test]
		public void UnifiedInboxUsesFilteredMembershipsAndReceiptTimesWithoutMessageFiles ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var first = Import (store, "Read");
				var second = Import (store, "Unread");

				inbox.SetUnread (first.Uid, false);
				inbox.SetUnread (second.Uid, true);
				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));

				var keys = store.GetFolderSortKeys (inbox.Id, MailSortField.Date, FolderFilter.Unread, default);
				var index = new UnifiedInboxIndex ([keys, [(second.Uid, second.Received.UtcTicks + 1, null)]], true, default);

				Assert.That (keys.Single ().Number, Is.EqualTo (second.Received.UtcTicks));
				Assert.That (index[0], Is.EqualTo ((1, second.Uid)));
				Assert.That (inbox.ReadRows ([index[1].Uid]).Single ().Subject, Is.EqualTo ("Unread"));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void RefinementUsesIndexedMetadataInResultOrderWithoutOpeningMessages ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var first = Import (store, "First\r\nFrom: alice@example.org");
				var second = Import (store, "Second\r\nFrom: bob@example.org\r\nContent-Disposition: attachment; filename=report.PDF");
				var third = Import (store, "Third\r\nFrom: alice@example.org");
				var fourth = Import (store, "Fourth\r\nContent-Disposition: attachment");
				var source = new SearchRefinement.Source (new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Local"),
					new SearchRefinement.Choice (SearchRefinement.Field.Folders, "Inbox"));

				foreach (var file in Directory.GetFiles (root.FullName, "*.eml", SearchOption.AllDirectories))
					File.Delete (file);

				long[] ids = [third.Uid, second.Uid, fourth.Uid, first.Uid];
				var rows = SearchRefinement.ReadLocal (store, LocalMailbox.Inbox, source, ids, default);
				var result = SearchRefinement.Apply (rows, [new SearchRefinement.Choice (SearchRefinement.Field.Senders, "alice@example.org")], true, default);

				Assert.That (result.Positions!.Select (i => ids[i]), Is.EqualTo (new[] { third.Uid, first.Uid }));
				Assert.That (rows[0].Types, Is.EqualTo (new[] { "No attachments" }));
				Assert.That (rows[1].Types, Is.EqualTo (new[] { "PDF" }));
				Assert.That (rows[2].Types, Is.EqualTo (new[] { "Other" }));
				Assert.Throws<InvalidOperationException> (() => SearchRefinement.ReadLocal (store, LocalMailbox.Sent, source, ids, default));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void RefinementKeepsIndexedRecipientsFlagsAndVisibleProtectionPerMembership ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var raw = "From: Ada <ada@example.org>\r\nTo: Alias <alias@example.com>\r\nImportance: high\r\n" +
					"List-Id: Announcements <News.Example.org>\r\nMIME-Version: 1.0\r\nContent-Type: multipart/signed; boundary=x\r\n\r\n" +
					"--x\r\nContent-Type: application/pkcs7-mime; smime-type=enveloped-data\r\n\r\nbody\r\n" +
					"--x\r\nContent-Type: application/pgp-signature\r\n\r\nsig\r\n--x--\r\n";
				using var stream = new MemoryStream (Encoding.ASCII.GetBytes (raw));
				using var message = MimeMessage.Load (stream);

				store.Connect ("localhost");

				var first = folder.Append (message, MessageFlags.Seen | MessageFlags.Answered)!.Value;
				var second = folder.Append (message, MessageFlags.Flagged)!.Value;
				var local = new HashSet<string> (StringComparer.OrdinalIgnoreCase) { "ADA@example.org" };
				var identities = new HashSet<string> (StringComparer.OrdinalIgnoreCase) { "alias@example.com" };
				var source = new SearchRefinement.Source (new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Local"),
					new SearchRefinement.Choice (SearchRefinement.Field.Folders, "Inbox"), new SearchRefinement.People (identities, local, null));

				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));

				var details = SearchRefinement.ReadLocal (store, folder.Id, source, [second.Id, first.Id], default);
				var choices = SearchRefinement.Apply (details, [], true, default).Groups.Values.SelectMany (group => group).ToDictionary ();
				var selected = choices.Keys.Where (choice => choice.Label is "Only me" or "In contacts" or "High" or "Replied" or "news.example.org").ToHashSet ();

				Assert.That (selected, Has.Count.EqualTo (5));
				Assert.That (SearchRefinement.Apply (details, selected, false, default).Positions, Is.EqualTo (new[] { 1 }));
				Assert.That (choices[new SearchRefinement.Choice (SearchRefinement.Field.Security, "Digitally signed")], Is.EqualTo (2));
				Assert.That (choices[new SearchRefinement.Choice (SearchRefinement.Field.Security, "Encrypted")], Is.EqualTo (2));
				Assert.That (StructuredQuery (folder, "is:signed", SearchSyntax.Gmail), Has.Length.EqualTo (2));
				Assert.That (StructuredQuery (folder, "is:encrypted", SearchSyntax.Gmail), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		static ConversationFolder ConversationEvidence (LocalFolder folder, MailSearchPlan.ConversationFilter filter)
		{
			var (rows, matches) = folder.QueryConversation (filter.Conditions, null, default);

			return ConversationFolder.Create (null, rows, row => row.Uid, matches, default);
		}

		/// <summary>
		/// Only selected folders contribute evidence. An outer folder or unread condition must not hide a read reply.
		/// </summary>
		[TestCase ("folder:Inbox thread:(folder:Sent from:me)", FolderFilter.All, false, true)]
		[TestCase ("thread:(from:me) thread:(from:alice)", FolderFilter.Unread, false, true)]
		[TestCase ("thread:(folder:Sent)", FolderFilter.Unread, false, true)]
		[TestCase ("-thread:(from:me)", FolderFilter.Unread, true, false)]
		[TestCase ("thread:(from:me) has:attachment", FolderFilter.All, false, true)]
		[TestCase ("thread:(from:me) ext:pdf", FolderFilter.All, false, true)]
		[TestCase ("thread:(regex:(from:^sales@)) regex:(ext:^pdf$)", FolderFilter.All, false, true)]
		[TestCase ("thread:(from:me has:attachment)", FolderFilter.All, false, false)]
		[TestCase ("(thread:(from:me) OR subject:missing) -folder:Sent", FolderFilter.All, false, true)]
		public void ConversationSearchKeepsEvidenceSeparateFromResultFilters (string text, FolderFilter view, bool alone, bool together)
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var sent = store.GetFolder (LocalMailbox.Sent);
				using var original = new MemoryStream ("Message-ID: <root@example.org>\r\nFrom: alice@example.org\r\nSubject: Issue\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename=report.pdf\r\n\r\npdf"u8.ToArray ());
				using var reply = new MemoryStream ("References: <root@example.org>\r\nFrom: sales@example.org\r\nSubject: Fix\r\n\r\nDone"u8.ToArray ());
				var first = inbox.Import (original);
				var response = sent.Import (reply);
				var plan = MailSearchPlan.Parse (text, SearchSyntax.Gmail).ForIdentities (["sales@example.org"]);
				var filter = new MailSearchPlan.ConversationFilter (plan, view);

				Assert.That (first.Uid, Is.EqualTo (response.Uid));
				inbox.SetUnread (first.Uid, true);
				sent.SetUnread (response.Uid, false);

				var received = ConversationEvidence (inbox, filter);
				var sentItems = ConversationEvidence (sent, filter);

				Assert.That (ConversationFolder.Select (filter, [received], default), Is.EqualTo (alone ? new[] { (0, 0) } : []));
				Assert.That (ConversationFolder.Select (filter, [received, sentItems], default), Is.EqualTo (together ? new[] { (0, 0) } : []));
				Assert.Throws<InvalidOperationException> (() => ConversationFolder.Select (filter, [received, sentItems with { Account = Guid.NewGuid () }], default));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void UnknownReplyCannotProveANegatedConversationCondition ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var sent = store.GetFolder (LocalMailbox.Sent);
				using var reply = new MemoryStream ("References: <root@example.org>\r\nSubject: Fix\r\n\r\nDone"u8.ToArray ());
				var plan = MailSearchPlan.Parse ("NOT thread:(regex:(body:^done))", SearchSyntax.Gmail);
				var filter = new MailSearchPlan.ConversationFilter (plan, FolderFilter.All);

				Import (store, "Issue\r\nMessage-ID: <root@example.org>");
				sent.Import (reply);
				var received = ConversationEvidence (inbox, filter);
				var sentItems = ConversationEvidence (sent, filter);
				var missing = sentItems with { Matches = [[]], Unknown = [[0]] };
				int unknown = 0;

				Assert.That (ConversationFolder.Select (filter, [received, missing], default, count => unknown = count), Is.Empty);
				Assert.That (unknown, Is.EqualTo (2));
				Assert.That (ConversationFolder.Select (filter, [received with { Unknown = [[0]] }, sentItems], default, count => unknown = count), Is.Empty);
				Assert.That (unknown, Is.Zero);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void DateJumpReturnsNearestEarlierMembershipInFilteredResultOrder ()
		{
			var root = Directory.CreateTempSubdirectory ();
			try {
				using var store = new LocalStore (root.FullName);
				using var message = new MimeMessage { Subject = "Date jump", Body = new TextPart ("plain") { Text = "test" } };
				var cutoff = new DateTimeOffset (2026, 12, 10, 0, 0, 0, TimeSpan.FromHours (-5));

				store.Connect ("localhost");
				var folder = store.Inbox;
				var nearest = folder.Append (message, MessageFlags.None, cutoff.AddDays (-3))!.Value;
				var older = folder.Append (message, MessageFlags.None, cutoff.AddMonths (-1))!.Value;
				folder.Append (message, MessageFlags.None, cutoff.AddMinutes (-1));
				var later = folder.Append (message, MessageFlags.None, cutoff)!.Value;

				long[] displayed = [later.Id, older.Id, nearest.Id];
				Assert.That (store.FindReceivedPosition (LocalMailbox.Inbox, displayed, cutoff, default), Is.EqualTo (2));
				Assert.That (store.FindReceivedPosition (LocalMailbox.Inbox, displayed, cutoff.AddYears (-1), default), Is.EqualTo (-1));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void SubfoldersSurviveReopenAndNamesAreScopedToTheirParent ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-hierarchy-");

			try {
				var store = new LocalStore (root.FullName);
				var first = store.CreateFolder ("Projects");
				var child = store.CreateFolder ("Archive", first.Id);
				var other = store.CreateFolder ("Archive", LocalMailbox.Inbox);
				var nested = store.CreateFolder ("Inbox", child.Id);
				Assert.Throws<InvalidOperationException> (() => store.CreateFolder (" archive ", first.Id));
				Assert.Throws<InvalidOperationException> (() => store.CreateFolder ("Inbox"));
				Assert.Throws<SqliteException> (() => store.CreateFolder ("Missing parent", long.MaxValue));
				using var stream = new MemoryStream ("Subject: nested\r\n\r\nbody"u8.ToArray ());
				var row = nested.Import (stream);
				var reopened = new LocalStore (root.FullName);
				var folders = reopened.GetFolders ().ToDictionary (f => f.Id);
				Assert.That (folders[first.Id].ParentId, Is.Null);
				Assert.That (folders[child.Id].ParentId, Is.EqualTo (first.Id));
				Assert.That (folders[other.Id].ParentId, Is.EqualTo (LocalMailbox.Inbox));
				Assert.That (reopened.GetFolder (nested.Id).ParentId, Is.EqualTo (child.Id));
				Assert.That (folders[nested.Id].ReadRows ([row.Uid]).Single (), Is.EqualTo (row));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void FilingChangesMembershipNotMessageBytes ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-filing-");

			try {
				var store = new LocalStore (root.FullName);
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var saved = store.CreateFolder ("Saved");
				Assert.Throws<InvalidOperationException> (() => store.CreateFolder (" saved "));
				var bytes = "Subject: separate copies\r\n\r\none\ntwo\r\nlast"u8.ToArray ();
				using var input = new MemoryStream (bytes);
				var original = inbox.Import (input);
				var a = inbox.CopyTo (original.Uid, saved);
				var b = saved.CopyTo (a, saved);
				Assert.That (a, Is.EqualTo (original.Uid), "UIDs are scoped to a folder");
				Assert.That (b, Is.Not.EqualTo (a));
				saved.SetUnread (a, false);
				Assert.That (inbox.UnreadCount, Is.EqualTo (1));
				Assert.That (saved.UnreadCount, Is.EqualTo (1));
				Assert.That (saved.ReadRows ([a, b]).Select (row => row.EmailId).Distinct (), Is.EqualTo (new[] { original.EmailId }));
				Assert.That (Directory.GetFiles (root.FullName, "*.eml", SearchOption.AllDirectories), Has.Length.EqualTo (1));
				Assert.Throws<KeyNotFoundException> (() => inbox.MoveTo (42, saved));
				Assert.Throws<InvalidOperationException> (() => inbox.MoveTo (original.Uid, store.Outbox));
				var moved = inbox.MoveTo (original.Uid, saved);
				Assert.That (moved, Is.EqualTo (b + 1), "failed move rolled back UID allocation");
				Assert.Throws<KeyNotFoundException> (() => inbox.OpenMessage (original.Uid));
				saved.Delete (a);
				saved.Delete (b);

				var reopened = new LocalStore (root.FullName).GetFolder (saved.Id);
				Assert.That (reopened.Name, Is.EqualTo ("Saved"));
				Assert.That (reopened.Query ("last", MailSortField.Date, false, default), Is.EqualTo (new[] { moved }));

				using (var file = reopened.OpenMessage (moved)) {
					using var copy = new MemoryStream ();
					file.CopyTo (copy);
					Assert.That (copy.ToArray (), Is.EqualTo (bytes));
				}

				reopened.Delete (moved);
				Assert.That (Directory.GetFiles (root.FullName, "*.eml", SearchOption.AllDirectories), Is.Empty);
				input.Position = 0;
				Assert.That (reopened.Import (input).Uid, Is.EqualTo (moved + 1));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// The same parsed query can select two same-named folders without combining their membership flags.
		/// </summary>
		[Test]
		public void FolderSearchMatchesEveryLeafOrOneFullPath ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scope-");

			try {
				using var store = new LocalStore (root.FullName);
				var projects = store.CreateFolder ("Projects");
				var first = store.CreateFolder ("Archives", projects.Id);
				var second = store.CreateFolder ("Archives", LocalMailbox.Inbox);
				using var input = new MemoryStream ("Subject: invoice\r\n\r\nbody"u8.ToArray ());
				var original = first.Import (input);
				var copy = first.CopyTo (original.Uid, second);
				var plan = MailSearchPlan.Parse ("account:LOCAL folder:archives subject:invoice", SearchSyntax.Gmail);

				second.SetUnread (copy, false);

				Assert.That (first.Query (plan, MailSortField.Date, false, FolderFilter.All, default), Is.EqualTo (new[] { original.Uid }));
				Assert.That (second.Query (plan, MailSortField.Date, false, FolderFilter.All, default), Is.EqualTo (new[] { copy }));
				Assert.That (second.Query (plan, MailSortField.Date, false, FolderFilter.Unread, default), Is.Empty);
				Assert.That (StructuredQuery (first, "folder:inbox/archives", SearchSyntax.Outlook), Is.Empty);
				Assert.That (StructuredQuery (second, "folder:inbox/archives", SearchSyntax.Outlook), Is.EqualTo (new[] { copy }));
				Assert.That (StructuredQuery (second, "account:work OR NOT folder:archives", SearchSyntax.Outlook), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		[Platform ("Win")]
		public void RestartRetriesCommittedBlockedDeletionButDoesNotSweepUnknownFiles ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-deferred-");

			try {
				var store = new LocalStore (root.FullName);
				using var message = new MemoryStream ("Subject: keep receipt\r\n\r\nmail"u8.ToArray ());
				var account = Guid.NewGuid ();
				var row = store.ImportPop (account, "unique", message)!;
				string path = Directory.GetFiles (root.FullName, "*.eml", SearchOption.AllDirectories).Single ();
				string unknown = Path.Combine (Path.GetDirectoryName (path)!, "unknown.eml");
				File.Copy (path, unknown);

				using (File.Open (path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
					store.GetFolder (LocalMailbox.Inbox).Delete (row.Uid);
					Assert.That (store.GetFolder (LocalMailbox.Inbox).Query ("", MailSortField.Date, true, default), Is.Empty);
					Assert.That (File.Exists (path), Is.True);
				}

				var reopened = new LocalStore (root.FullName);
				Assert.That (File.Exists (path), Is.False);
				Assert.That (File.Exists (unknown), Is.True);
				Assert.That (reopened.GetPopReceipts (account), Does.Contain ("unique"));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void ResultWindowKeepsItsOrderAfterAnArrival ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-window-");

			try {
				var store = new LocalStore (root.FullName);

				var last = Import (store, "Z");
				var first = Import (store, "A");
				var ids = store.GetResultUids (LocalMailbox.Inbox, "needle", MailSortField.Subject, false, default);
				Assert.That (ids, Is.EqualTo (new[] { first.Uid, last.Uid }));
				Import (store, "B");
				Assert.That (store.ReadResultRows (LocalMailbox.Inbox, ids.AsSpan (1, 1)).Single (), Is.EqualTo (last));
				Assert.That (store.ReadResultRows (LocalMailbox.Outbox, ids), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		static ArchiveRow Import (LocalStore store, string subject)
		{
			using var stream = new MemoryStream (Encoding.ASCII.GetBytes ($"Subject: {subject}\r\n\r\nneedle"));

			return store.Import (stream);
		}

		static long[] StructuredQuery (LocalFolder folder, string expression, SearchSyntax syntax, FolderFilter filter = FolderFilter.All)
		{
			var plan = MailSearchPlan.Parse (expression, syntax);

			return folder.Query (plan, MailSortField.Subject, true, filter, default);
		}

		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void RegexSearchMatchesIndividualDecodedValuesAndVisibleBodyText (SearchSyntax syntax)
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var mail = "Subject: Invoice 123\r\nFrom: =?utf-8?Q?Lee=2C_Amy?= <amy@example.org>\r\nTo: Team <team@example.org>\r\n" +
					"X-Client: Test 42\r\nList-Id: Updates <news.example.org>\r\nMessage-ID: <id123@example.org>\r\n" +
					"In-Reply-To: <parent@example.org>\r\nContent-Type: text/html\r\n\r\n<p title=\"hidden\">Payment <b>due</b> 31</p>";
				using var input = new MemoryStream (Encoding.ASCII.GetBytes (mail));
				var row = folder.Import (input);
				var literal = Import (store, @"^invoice \d+$");

				store.UpdateSearchIndex (false, default);

				Assert.That (StructuredQuery (folder, """subject:"^invoice \d+$" """, syntax), Is.EqualTo (new[] { literal.Uid }));
				Assert.That (StructuredQuery (folder, """regex:(subject:"^invoice \d+$" from:"^lee, amy$" participant:"^team@" from:"@example\.org$")""", syntax), Is.EqualTo (new[] { row.Uid }));
				Assert.That (StructuredQuery (folder, """regex:(from:"Amy.*amy@" OR subject:"(?-i)^invoice" OR body:hidden)""", syntax), Is.Empty);
				Assert.That (StructuredQuery (folder, """regex:(header:X-Client:"^test \d+$" listid:"^news\." messageid:"^id\d+@" references:^parent)""", syntax), Is.EqualTo (new[] { row.Uid }));
				Assert.That (StructuredQuery (folder, """NOT regex:(subject:(^invoice OR ^other))""", syntax), Is.EqualTo (new[] { literal.Uid }));

				var plan = MailSearchPlan.Parse ("""regex:("payment\s+due \d+")""", syntax);
				var (uids, snippets) = folder.QueryWithSnippets (plan, MailSortField.Index, false, FolderFilter.All, default);

				Assert.That (uids, Is.EqualTo (new[] { row.Uid }));
				Assert.That (snippets[row.Uid], Is.EqualTo ("Payment due 31"));
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void WildcardsMatchVisibleWordsAndExactMailboxDomains (SearchSyntax syntax)
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				using var mail = new MemoryStream ("Subject: Compiler\r\nFrom: Amy Lee <amy+work@EXAMPLE.org>\r\nTo: Team <team@work.test>\r\nContent-Type: text/html\r\n\r\n<p title=\"hidden\">Regress&#105;on found</p>"u8.ToArray ());
				using var other = new MemoryStream ("Subject: recompile compil*\r\nFrom: \"amy@example.org\" <amy@sub.example.org>\r\n\r\nunrelated"u8.ToArray ());
				var first = folder.Import (mail);
				var second = folder.Import (other);

				foreach (bool indexed in new[] { false, true }) {
					if (indexed)
						store.UpdateSearchIndex (false, default);

					Assert.That (StructuredQuery (folder, "compil* *sion", syntax), Is.EqualTo (new[] { first.Uid }));
					Assert.That (StructuredQuery (folder, "from:*@example.org recipient:*@work.test from:am* body:*gres*", syntax), Is.EqualTo (new[] { first.Uid }));
					Assert.That (StructuredQuery (folder, "-participant:*@example.org", syntax), Is.EqualTo (new[] { second.Uid }));
					Assert.That (StructuredQuery (folder, "subject:\"compil*\"", syntax), Is.EqualTo (new[] { second.Uid }));
					Assert.That (StructuredQuery (folder, "\"compil*\"", syntax), Is.EqualTo (new[] { second.Uid }));
					Assert.That (StructuredQuery (folder, "body:hid*", syntax), Is.Empty);
				}
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void ProximityChecksDecodedFieldsAndIndividualPartsBeforeAndAfterIndexing (SearchSyntax syntax)
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var mail = "Subject: Budget for next year\r\nFrom: =?utf-8?Q?Lee=2C_Amy?= <sales@example.org>\r\n" +
					"Content-Type: multipart/mixed; boundary=m\r\n\r\n" +
					"--m\r\nContent-Type: text/html\r\n\r\n<p title=\"hidden phrase\">Invo&#105;ce <b>total</b> due</p>\r\n" +
					"--m\r\nContent-Type: text/plain\r\n\r\ntomorrow\r\n" +
					"--m\r\nContent-Type: text/plain\r\nContent-Disposition: attachment\r\n\r\nhidden phrase\r\n--m--\r\n";
				using var input = new MemoryStream (Encoding.ASCII.GetBytes (mail));
				var row = folder.Import (input);
				var plan = MailSearchPlan.Parse ("\"invoice total\" ADJ/0 due", syntax);

				foreach (bool indexed in new[] { false, true }) {
					if (indexed)
						store.UpdateSearchIndex (false, default);

					var (uids, snippets) = folder.QueryWithSnippets (plan, MailSortField.Index, false, FolderFilter.All, default);

					Assert.That (uids, Is.EqualTo (new[] { row.Uid }));
					Assert.That (snippets[row.Uid], Is.EqualTo ("Invoice total due"));
					Assert.That (StructuredQuery (folder, "subject:(year NEAR/2 budget) from:(lee ADJ/0 amy)", syntax), Is.EqualTo (uids));
					Assert.That (StructuredQuery (folder, "NOT subject:(year ADJ/2 budget) body:total NEAR/0 invoice", syntax), Is.EqualTo (uids));
					Assert.That (StructuredQuery (folder, "year NEAR/5 invoice OR due NEAR/5 tomorrow OR hidden NEAR/1 phrase OR amy NEAR/1 sales", syntax), Is.Empty);
					Assert.That (StructuredQuery (folder, "subject:\"budget NEAR/3 year\"", syntax), Is.Empty);
				}
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void UpgradingRawHtmlIndexKeepsVisibleWordsSearchableDuringRebuild ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				const string html = """<p title="old raw">Invo&#105;ce <b>total</b></p>""";
				using var input = new MemoryStream (Encoding.ASCII.GetBytes ("Content-Type: text/html\r\n\r\n" + html));
				long uid;

				using (var store = new LocalStore (root.FullName))
					uid = store.GetFolder (LocalMailbox.Inbox).Import (input).Uid;

				using (var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "archive.db")};Pooling=False")) {
					using var cmd = db.CreateCommand ();

					db.Open ();
					db.CreateCollation ("BIRCH_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
					cmd.CommandText = """
						INSERT INTO email_search(body) VALUES($body);
						UPDATE emails SET search_rowid=last_insert_rowid();
						PRAGMA user_version=9;
						""";
					cmd.Parameters.AddWithValue ("$body", html.ToUpperInvariant ());
					cmd.ExecuteNonQuery ();
				}

				using var upgraded = new LocalStore (root.FullName);
				var inbox = upgraded.GetFolder (LocalMailbox.Inbox);
				const string query = "body:(invoice ADJ/0 total)";

				Assert.That (StructuredQuery (inbox, query, SearchSyntax.Gmail), Is.EqualTo (new[] { uid }));
				upgraded.UpdateSearchIndex (false, default);
				Assert.That (StructuredQuery (inbox, query, SearchSyntax.Gmail), Is.EqualTo (new[] { uid }));
				Assert.That (StructuredQuery (inbox, "body:(old ADJ/0 raw)", SearchSyntax.Gmail), Is.Empty);
				Assert.That (StructuredQuery (inbox, "body:\"old raw\"", SearchSyntax.Gmail), Is.EqualTo (new[] { uid }));
			} finally {
				root.Delete (true);
			}
		}

		static void RestoreLegacySchema (DirectoryInfo root, int version)
		{
			using var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "archive.db")};Pooling=False");
			using var cmd = db.CreateCommand ();

			db.Open ();
			db.CreateCollation ("BIRCH_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
			cmd.CommandText = "PRAGMA application_id";
			Assert.That (cmd.ExecuteScalar (), Is.EqualTo (0x444D4C41));
			cmd.CommandText = "PRAGMA user_version";
			Assert.That (cmd.ExecuteScalar (), Is.EqualTo (10));

			cmd.CommandText = """
				DROP TRIGGER delete_email_search;
				DROP TABLE email_search;
				DROP INDEX emails_search;
				ALTER TABLE emails DROP COLUMN search_rowid;
				""";
			if (version < 8)
				cmd.CommandText += "ALTER TABLE emails DROP COLUMN mime_protection;";
			if (version < 7)
				cmd.CommandText += "ALTER TABLE emails DROP COLUMN in_reply_to_headers;";
			if (version < 6)
				cmd.CommandText += "ALTER TABLE emails DROP COLUMN sender_headers; ALTER TABLE emails DROP COLUMN reply_to_headers;";
			if (version < 5)
				cmd.CommandText += "ALTER TABLE emails DROP COLUMN mime_types;";
			if (version < 4)
				cmd.CommandText += """
					ALTER TABLE emails DROP COLUMN to_headers;
					ALTER TABLE emails DROP COLUMN cc_headers;
					ALTER TABLE emails DROP COLUMN bcc_headers;
					ALTER TABLE emails DROP COLUMN sent_date;
					ALTER TABLE emails DROP COLUMN has_attachments;
					ALTER TABLE emails DROP COLUMN attachment_names;
					""";
			if (version < 3)
				cmd.CommandText += "DROP INDEX memberships_recipient; ALTER TABLE memberships DROP COLUMN recipients;";
			if (version < 2)
				cmd.CommandText += "ALTER TABLE emails DROP COLUMN list_id_headers;";
			cmd.CommandText += $"PRAGMA user_version={version}";
			cmd.ExecuteNonQuery ();
		}

		[Test]
		public void DraftAndForwardedSearchUseRecordedStateRatherThanFoldersOrSubjects ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				using var message = new MemoryStream ("Subject: Fwd: report\r\n\r\ntext"u8.ToArray ());
				var drafts = store.GetFolder (LocalMailbox.Drafts);
				var saved = store.SaveReplyDraft (Guid.Empty, message, false, null);
				var copy = drafts.CopyTo (saved.Uid, drafts);

				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));

				Assert.That (StructuredQuery (drafts, "is:draft -is:forwarded", SearchSyntax.Gmail), Is.EqualTo (new[] { saved.Uid }));
				Assert.That (StructuredQuery (drafts, "draft:no forwarded:no", SearchSyntax.Outlook), Is.EqualTo (new[] { copy }));
				Assert.That (StructuredQuery (drafts, "is:forwarded", SearchSyntax.Gmail), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void StructuredSearchUsesSortedMembershipMetadataBeforeOpeningMimeFiles ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-structured-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var a = Import (store, "Memo A");
				var z = Import (store, "Memo Z");
				var second = folder.CopyTo (a.Uid, folder);

				store.Connect ("localhost");
				folder.Open (FolderAccess.ReadWrite);
				folder.AddFlags (new UniqueId ((uint) second), MessageFlags.Seen | MessageFlags.Flagged | MessageFlags.Answered, true);
				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));

				Assert.That (StructuredQuery (folder, "subject:memo OR has:attachment", SearchSyntax.Gmail),
					Is.EqualTo (new[] { z.Uid, second, a.Uid }));
				Assert.That (StructuredQuery (folder, "subject:memo -is:starred", SearchSyntax.Gmail, FolderFilter.Unread),
					Is.EqualTo (new[] { z.Uid, a.Uid }));
				Assert.That (StructuredQuery (folder, "read:yes AND subject:memo", SearchSyntax.Outlook, FolderFilter.Flagged),
					Is.EqualTo (new[] { second }));
				Assert.That (StructuredQuery (folder, "is:answered", SearchSyntax.Gmail), Is.EqualTo (new[] { second }));
				Assert.That (StructuredQuery (folder, "is:unanswered", SearchSyntax.Gmail), Is.EqualTo (new[] { z.Uid, a.Uid }));
				Assert.That (StructuredQuery (folder, "answered:no subject:\"Memo A\"", SearchSyntax.Outlook), Is.EqualTo (new[] { a.Uid }));
				Assert.That (StructuredQuery (folder, "body:needle AND subject:missing", SearchSyntax.Outlook), Is.Empty);

				var plain = folder.QueryWithSnippets (MailSearchPlan.Parse ("memo", SearchSyntax.Gmail), MailSortField.Subject, true, FolderFilter.All, default);

				Assert.That (plain.Uids, Is.EqualTo (new[] { z.Uid, second, a.Uid }));
				Assert.That (plain.Snippets, Is.Empty, "A subject hit must not open the archived body.");

				var plan = MailSearchPlan.Parse ("has:attachment", SearchSyntax.Gmail);
				Assert.Throws<OperationCanceledException> (() => folder.Query (plan, MailSortField.Size, false, FolderFilter.All, new CancellationToken (true)));
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public void BodyExcerptsFollowTheMatchingAlternativeAndStayOutOfOrdinaryPages (bool indexed)
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var html = $"Subject: statement\r\nContent-Type: text/html\r\n\r\n<p>first {new string ('x', 200)} " +
					"<a href=\"https://example.org/hidden\">April &amp; May <b>Invoice</b></a></p>";
				using var input = new MemoryStream (Encoding.ASCII.GetBytes (html));
				var row = folder.Import (input);
				var other = Import (store, "Invoice");
				var plan = MailSearchPlan.Parse ("(body:first body:missing) OR body:invoice OR subject:invoice", SearchSyntax.Outlook);

				if (indexed)
					store.UpdateSearchIndex (false, default);

				var (ids, snippets) = folder.QueryWithSnippets (plan, MailSortField.Index, false, FolderFilter.All, default);

				Assert.That (ids, Is.EqualTo (folder.Query (plan, MailSortField.Index, false, FolderFilter.All, default)));
				Assert.That (ids, Is.EquivalentTo (new[] { row.Uid, other.Uid }));
				Assert.That (snippets.Keys, Is.EqualTo (new[] { row.Uid }));
				Assert.That (snippets[row.Uid], Does.StartWith ("\u2026").And.Contain ("April & May Invoice").And.Not.Contain ("<"));
				Assert.That (folder.ReadRows (ids).All (item => item.Preview == null), Is.True);

				var markup = MailSearchPlan.Parse ("body:hidden", SearchSyntax.Outlook);
				var hidden = folder.QueryWithSnippets (markup, MailSortField.Index, false, FolderFilter.All, default);

				Assert.That (hidden.Uids, Is.EqualTo (new[] { row.Uid }));
				Assert.That (hidden.Snippets, Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Independent thread groups can select different messages, but outer conditions and excerpts stay on their own UID.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public void ThreadSearchUsesTheFolderBeforeApplyingResultFilters (bool indexed)
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var plan = MailSearchPlan.Parse ("thread:(body:regression) thread:(from:bob ext:patch)", SearchSyntax.Outlook);
				using var original = new MemoryStream (Encoding.ASCII.GetBytes ("Message-ID: <root@example.org>\r\nFrom: alice@example.org\r\nSubject: Issue\r\n\r\nA regression"));
				using var response = new MemoryStream (Encoding.ASCII.GetBytes ("References: <root@example.org>\r\nFrom: bob@example.org\r\nSubject: Fix\r\n" +
					"Content-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=fix.patch\r\n\r\npatch"));

				Assert.That (folder.Query (plan, MailSortField.Index, false, FolderFilter.All, default), Is.Empty);

				var first = folder.Import (original);
				var reply = folder.Import (response);
				var unrelated = Import (store, "Other");

				folder.SetUnread (first.Uid, false);
				folder.SetUnread (reply.Uid, true);
				if (indexed)
					store.UpdateSearchIndex (false, default);

				var (ids, snippets) = folder.QueryWithSnippets (plan, MailSortField.Index, true, FolderFilter.All, default);

				Assert.That (ids, Is.EqualTo (new[] { reply.Uid, first.Uid }));
				Assert.That (snippets.Keys, Is.EqualTo (new[] { first.Uid }));
				Assert.That (snippets[first.Uid], Does.Contain ("regression"));
				Assert.That (folder.Query (plan, MailSortField.Subject, true, FolderFilter.Unread, default), Is.EqualTo (new[] { reply.Uid }));

				var attached = MailSearchPlan.Parse ("thread:(from:alice) has:attachment", SearchSyntax.Gmail);
				var combined = MailSearchPlan.Parse ("thread:(from:alice ext:patch)", SearchSyntax.Outlook);
				var excluded = MailSearchPlan.Parse ("NOT thread:(from:alice)", SearchSyntax.Outlook);

				Assert.That (folder.Query (attached, MailSortField.Index, false, FolderFilter.All, default), Is.EqualTo (new[] { reply.Uid }));
				Assert.That (folder.Query (combined, MailSortField.Index, false, FolderFilter.All, default), Is.Empty);
				Assert.That (folder.Query (excluded, MailSortField.Index, false, FolderFilter.All, default), Is.EqualTo (new[] { unrelated.Uid }));
			} finally {
				root.Delete (true);
			}
		}

		static long ImportMime (LocalFolder folder, string disposition)
		{
			var raw = $"""
				From: Amy <amy@example.test>
				To: Sales <sales@example.test>
				Cc: Lee <lee@example.test>
				Bcc: Pat <pat@example.test>
				Subject: multipart
				MIME-Version: 1.0
				Content-Type: multipart/mixed; boundary=outer

				--outer
				Content-Type: text/plain
				Content-Transfer-Encoding: base64

				aW52b2ljZQ==
				--outer
				Content-Type: text/plain; name=notes.txt
				Content-Disposition: {disposition}; filename=notes.txt

				private notes
				--outer--
				""";
			using var file = new MemoryStream (Encoding.ASCII.GetBytes (raw));

			return folder.Import (file).Uid;
		}

		/// <summary>
		/// Indexed searches skip unrelated files but still check literal substrings and the original MIME boundaries.
		/// </summary>
		[Test]
		public void TrigramsNarrowSearchWithoutChangingLiteralOrMimeMatches ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-trigrams-");

			try {
				using var store = new LocalStore (root.FullName);
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var attached = ImportMime (inbox, "attachment");
				var inline = ImportMime (inbox, "inline");
				using var input = new MemoryStream ("Subject: [Patch] one\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nCafé \"AND\" foo-bar"u8.ToArray ());
				var row = inbox.Import (input);

				store.UpdateSearchIndex (false, default);

				Assert.That (inbox.Query ("\"and\" FOO-", MailSortField.Index, false, default), Is.EqualTo (new[] { row.Uid }));
				Assert.That (inbox.Query ("AF\u00c9", MailSortField.Index, false, default), Is.EqualTo (new[] { row.Uid }));
				Assert.That (StructuredQuery (inbox, "body:vo OR subject:patch", SearchSyntax.Outlook), Is.EquivalentTo (new[] { attached, inline, row.Uid }));
				Assert.That (StructuredQuery (inbox, "NOT body:voice", SearchSyntax.Outlook), Is.EqualTo (new[] { row.Uid }));
				Assert.That (StructuredQuery (inbox, "body:private", SearchSyntax.Outlook), Is.EqualTo (new[] { inline }));
				Assert.That (StructuredQuery (inbox, "recipient:sale participant:amy filename:n*tes.txt ext:TXT", SearchSyntax.Gmail), Is.EqualTo (new[] { attached }));
				Assert.That (StructuredQuery (inbox, "cc:sales OR filename:other*.txt", SearchSyntax.Gmail), Is.Empty);
				Assert.That (StructuredQuery (inbox, "(hasattachment:yes body:voice) OR (hasattachment:no subject:patch)", SearchSyntax.Outlook),
					Is.EquivalentTo (new[] { attached, row.Uid }));

				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				Assert.That (inbox.Query ("missing", MailSortField.Index, false, default), Is.Empty);
				Assert.That (StructuredQuery (inbox, "invoice NEAR/1 missing", SearchSyntax.Outlook), Is.Empty);
				Assert.That (StructuredQuery (inbox, "missin*", SearchSyntax.Outlook), Is.Empty);
				Assert.That (inbox.Query ("[PATCH]", MailSortField.Index, false, default), Is.EqualTo (new[] { row.Uid }));
				Assert.That (StructuredQuery (inbox, "body:multipart OR body:notes.txt", SearchSyntax.Outlook), Is.Empty);
				Assert.That (StructuredQuery (inbox, "hasattachment:yes body:private", SearchSyntax.Outlook), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// The worker wakes after commit, skips a missing file and retries it on the next pass.
		/// </summary>
		[Test]
		public async Task SearchWorkerIndexesNewMailDespiteAnUnavailableMessage ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-index-worker-");

			try {
				using var store = new LocalStore (root.FullName);
				using var stop = new CancellationTokenSource ();
				using var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "archive.db")};Pooling=False");
				using var cmd = db.CreateCommand ();
				var original = Import (store, "Delayed");
				var path = Directory.GetFiles (root.FullName, "*.eml", SearchOption.AllDirectories).Single ();

				db.Open ();
				cmd.CommandText = "SELECT count(*) FROM emails WHERE search_rowid IS NOT NULL";
				File.Move (path, path + ".offline");
				var worker = store.RunSearchIndexerAsync (stop.Token);

				try {
					Import (store, "Next");
					Assert.That (() => cmd.ExecuteScalar (), Is.EqualTo (1).After (5000, 25));
					File.Move (path + ".offline", path);
					Assert.That (store.Search (LocalMailbox.Inbox, "needle", default).Select (row => row.Uid), Does.Contain (original.Uid));
					Import (store, "Last");
					Assert.That (() => cmd.ExecuteScalar (), Is.EqualTo (3).After (5000, 25));
				} finally {
					stop.Cancel ();

					try {
						await worker.WaitAsync (TimeSpan.FromSeconds (5));
					} catch (OperationCanceledException) when (worker.IsCanceled) {
					}
				}
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// An upgrade is lazy; interrupted work and later imports retain scan coverage until the next completed batch.
		/// </summary>
		[TestCase (1)]
		[TestCase (8)]
		public void SearchIndexResumesAndFollowsTheLastCopy (int version)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-index-upgrade-");

			try {
				long original;

				using (var store = new LocalStore (root.FullName))
					original = ImportMime (store.GetFolder (LocalMailbox.Inbox), "attachment");

				RestoreLegacySchema (root, version);

				using var upgraded = new LocalStore (root.FullName);
				var inbox = upgraded.GetFolder (LocalMailbox.Inbox);
				var copy = inbox.CopyTo (original, inbox);

				Assert.Throws<OperationCanceledException> (() => upgraded.UpdateSearchIndex (false, new CancellationToken (true)));
				Assert.That (StructuredQuery (inbox, "body:voice", SearchSyntax.Outlook), Is.EqualTo (new[] { copy, original }));
				upgraded.UpdateSearchIndex (false, default);
				var pending = Import (upgraded, "Pending");

				Assert.That (inbox.Query ("needle", MailSortField.Index, false, default), Is.EqualTo (new[] { pending.Uid }));
				Assert.That (StructuredQuery (inbox, "body:needle OR filename:notes", SearchSyntax.Outlook),
					Is.EquivalentTo (new[] { original, copy, pending.Uid }));

				using var reopened = new LocalStore (root.FullName);
				using var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "archive.db")};Pooling=False");
				using var cmd = db.CreateCommand ();

				db.Open ();
				cmd.CommandText = "SELECT count(*) FROM email_search";
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (1));
				reopened.UpdateSearchIndex (false, default);
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (2));
				reopened.UpdateSearchIndex (true, default);
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (2));
				inbox.Delete (original);
				Assert.That (StructuredQuery (inbox, "to:sales filename:notes body:invoice", SearchSyntax.Outlook), Is.EqualTo (new[] { copy }));
				inbox.Delete (copy);
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (1));
				Assert.That (StructuredQuery (inbox, "body:needle", SearchSyntax.Outlook), Is.EqualTo (new[] { pending.Uid }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void ListIdSearchUsesBracketedHeaderMetadataAcrossCopies ()
		{
			var root = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N")));
			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var matching = Import (store, "A\r\nCc: Ada <ada@example.org>\r\nList-Id: First <other.test>\r\nList-Id: Staff\r\n <Team.Lists.Example>");
				var copy = folder.CopyTo (matching.Uid, folder);
				var other = Import (store, "B\r\nList-Id: team.lists.example <bigteam.lists.example>");
				var absent = Import (store, "C");
				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));

				var loaded = folder.ReadRows ([copy]).Single ();

				Assert.That (loaded.Cc, Is.EqualTo ("Ada <ada@example.org>"));
				Assert.That (loaded.ListIdHeaders.Split ('\n').Select (MailingListId.FromHeader), Is.EqualTo (new[] { "other.test", "Team.Lists.Example" }));
				Assert.That (StructuredQuery (folder, "subject:C OR listid:<team.lists.example>", SearchSyntax.Gmail),
					Is.EqualTo (new[] { absent.Uid, copy, matching.Uid }));
				Assert.That (StructuredQuery (folder, "NOT listid:TEAM.LISTS.EXAMPLE", SearchSyntax.Outlook),
					Is.EqualTo (new[] { absent.Uid, other.Uid }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void StructuredDatesDistinguishTheSendersCalendarDayFromArchiveReceipt ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-structured-date-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				using var message = new MimeMessage { Subject = "Dated", Body = new TextPart ("plain") { Text = "text" } };
				var received = new DateTimeOffset (new DateTime (2021, 4, 17, 0, 0, 0, DateTimeKind.Local));

				store.Connect ("localhost");
				message.Date = new DateTimeOffset (2020, 3, 1, 23, 50, 0, TimeSpan.FromHours (-10));
				long first = folder.Append (message, MessageFlags.None, received)!.Value.Id;
				message.Date = message.Date.AddDays (1);
				long second = folder.Append (message, MessageFlags.None, received.AddDays (1))!.Value.Id;

				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				var source = new SearchRefinement.Source (new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Local"),
					new SearchRefinement.Choice (SearchRefinement.Field.Folders, "Inbox"));
				var group = store.ReadSearchDetails (folder.Id, [second, first], default).Single ();
				var details = SearchRefinement.ReadLocal (store, folder.Id, source, [second, first], default);

				Assert.That (group.Positions, Is.EquivalentTo (new[] { 0, 1 }));
				Assert.That (details.Select (row => row.Received), Is.EqualTo (new[] { new DateOnly (2021, 4, 18), new DateOnly (2021, 4, 17) }));
				Assert.That (StructuredQuery (folder, "sent:2020-03-01", SearchSyntax.Outlook), Is.EqualTo (new[] { first }));
				Assert.That (StructuredQuery (folder, "sent:2020-02-29..2020-03-01", SearchSyntax.Outlook), Is.EqualTo (new[] { first }));
				Assert.That (StructuredQuery (folder, "sent:2020-03-02..2020-03-03", SearchSyntax.Outlook), Is.EqualTo (new[] { second }));
				Assert.That (StructuredQuery (folder, "sent:2021-04-17", SearchSyntax.Outlook), Is.Empty);

				Assert.That (StructuredQuery (folder, "received:2021-04-17", SearchSyntax.Outlook), Is.EqualTo (new[] { first }));
				Assert.That (StructuredQuery (folder, "received:..2021-04-17 sent:2020-03", SearchSyntax.Outlook), Is.EqualTo (new[] { first }));
				Assert.That (StructuredQuery (folder, "sent:2020-03-02.. received:2021", SearchSyntax.Outlook), Is.EqualTo (new[] { second }));
				Assert.That (StructuredQuery (folder, "after:2021-04 before:2021-05", SearchSyntax.Gmail), Is.EquivalentTo (new[] { first, second }));
				Assert.That (StructuredQuery (folder, "after:2021/04/17 before:2021/04/18", SearchSyntax.Gmail), Is.EqualTo (new[] { first }));
				Assert.That (StructuredQuery (folder, "after:2021/04/18", SearchSyntax.Gmail), Is.EqualTo (new[] { second }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Relative age uses the indexed receipt instant, includes the entire cutoff second and
		/// measures every row against the reference captured before the messages were appended.
		/// </summary>
		[TestCase ("newer_than:1d", true)]
		[TestCase ("older_than:1d", false)]
		public void RelativeAgeIncludesTheCutoffSecond (string expression, bool younger)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-structured-age-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				using var message = new MimeMessage { Subject = "Archive", Body = new TextPart ("plain") { Text = "text" } };
				var plan = MailSearchPlan.Parse (expression, SearchSyntax.Gmail);
				var cutoff = DateTimeOffset.FromUnixTimeSeconds (plan.ReferenceTime.ToUnixTimeSeconds () - 86400).ToOffset (TimeSpan.FromHours (-7));

				store.Connect ("localhost");
				long before = folder.Append (message, MessageFlags.None, cutoff.AddTicks (-1))!.Value.Id;
				long start = folder.Append (message, MessageFlags.None, cutoff)!.Value.Id;
				long end = folder.Append (message, MessageFlags.None, cutoff.AddSeconds (1).AddTicks (-1))!.Value.Id;
				long after = folder.Append (message, MessageFlags.None, cutoff.AddSeconds (1))!.Value.Id;
				long future = folder.Append (message, MessageFlags.None, plan.ReferenceTime.AddDays (1))!.Value.Id;

				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				var uids = folder.Query (plan, MailSortField.Subject, false, FolderFilter.All, default);

				Assert.That (uids, Is.EquivalentTo (younger ? new[] { start, end, after, future } : new[] { before, start, end }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Fuzzy matching is rejected even when there are no messages on which to evaluate the predicate.
		/// </summary>
		[Test]
		public void EmptyArchiveRejectsFuzzySearch ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-structured-fuzzy-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);

				var error = Assert.Throws<InvalidOperationException> (() => StructuredQuery (folder, "subject:x OR fuzzy:archive", SearchSyntax.Gmail));
				Assert.That (error!.Message, Does.Contain ("fuzzy").IgnoreCase);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void StructuredSizesUseStrictBoundsOnArchivedOctetsWithoutOpeningTheFile ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-structured-size-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				using var input = new MemoryStream ("Subject: café\r\n\r\nété\r\n"u8.ToArray ());
				var uid = folder.Import (input).Uid;
				var size = input.Length;

				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				Assert.That (StructuredQuery (folder, $"larger:{size} OR smaller:{size}", SearchSyntax.Gmail), Is.Empty);
				Assert.That (StructuredQuery (folder, $"larger:{size - 1} smaller:{size + 1}", SearchSyntax.Gmail), Is.EqualTo (new[] { uid }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void DecodedHeadersAndAttachmentNamesAreNormalizedAtImport ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-decoded-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var raw = """
					Subject: =?utf-8?Q?Cafe=CC=81?=
					From: =?utf-8?Q?Rene=CC=81?= <sender@example.org>
					To: first@example.org
					To: =?utf-8?Q?Jose=CC=81?= <second@example.org>
					Date: invalid
					Content-Type: application/octet-stream
					Content-Disposition: attachment; filename*=utf-8''Cafe%CC%81.txt

					content
					""";
				using var file = new MemoryStream (Encoding.ASCII.GetBytes (raw));
				var row = folder.Import (file);

				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				Assert.That (StructuredQuery (folder, "subject:Caf\u00e9 from:Rene\u0301 to:first to:Jos\u00e9 has:attachment", SearchSyntax.Gmail),
					Is.EqualTo (new[] { row.Uid }));
				Assert.That (StructuredQuery (folder, "filename:AF\u00c9 ext:(pdf OR TXT) mimetype:application/*", SearchSyntax.Gmail),
					Is.EqualTo (new[] { row.Uid }));
				Assert.That (StructuredQuery (folder, "filename:Cafe\u0301.* AND NOT ext:pdf", SearchSyntax.Outlook),
					Is.EqualTo (new[] { row.Uid }));
				Assert.That (StructuredQuery (folder, "cc:first OR bcc:second OR sent:2020-01-01", SearchSyntax.Outlook), Is.Empty);
				Assert.That (folder.Query ("Cafe\u0301", MailSortField.Subject, false, default), Is.EqualTo (new[] { row.Uid }));

				var highlights = new MailSearchHighlights (MailSearchPlan.Parse ("filename:afe\u0301", SearchSyntax.Outlook));
				var hit = folder.ReadRows ([row.Uid], highlights).Single ();

				Assert.That (hit.MatchingAttachment, Is.EqualTo ("Caf\u00e9.txt"));
				Assert.That (highlights.FindAttachment (hit.MatchingAttachment!), Is.EqualTo (new[] { (1, 3) }));
				Assert.That (hit.Preview, Is.Null);
				Assert.That (folder.ReadRows ([row.Uid]).Single ().MatchingAttachment, Is.Null);

				using var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "archive.db")};Pooling=False");
				using var cmd = db.CreateCommand ();

				db.Open ();
				cmd.CommandText = "SELECT json_extract(attachment_names, '$[0]') FROM emails";
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo ("Caf\u00e9.txt"));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Only From and the three recipient fields count as participants, even for relayed mail.
		/// </summary>
		[Test]
		public void ParticipantSearchExcludesSenderAndReplyTo ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-participants-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var direct = ImportMime (folder, "inline");
				var list = Import (store, "List\r\nFrom: author@example.org\r\nSender: relay@example.org\r\n" +
					"Reply-To: =?utf-8?Q?Rene=CC=81?= <support@example.org>");

				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				Assert.That (StructuredQuery (folder, "participant:amy recipient:(sales lee pat)", SearchSyntax.Gmail), Is.EqualTo (new[] { direct }));
				Assert.That (StructuredQuery (folder, "recipient:amy OR participant:(relay OR support)", SearchSyntax.Outlook), Is.Empty);
				Assert.That (StructuredQuery (folder, "sender:RELAY replyto:Rene\u0301 -from:relay", SearchSyntax.Outlook), Is.EqualTo (new[] { list.Uid }));
				Assert.That (StructuredQuery (folder, "sender:amy OR replyto:amy", SearchSyntax.Gmail), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Header substrings match individual decoded fields, not body text or inferred threading links.
		/// </summary>
		[Test]
		public void NamedHeadersSearchRepeatedFieldsAndReuseIndexedValues ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-headers-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var mail = Import (store, "Test\r\nX-Note: first\r\nX-Note: =?utf-8?Q?Cafe=CC=81?=\r\n project\r\n" +
					"X-Mailer: Thunderbird\r\nMessage-Id: <abc@example.org>\r\nIn-Reply-To: <parent@example.org>\r\n" +
					"To: Team <team@example.org>\r\nContent-Type: text/plain");
				var other = Import (store, "Other\r\nReferences: <parent@example.org>");

				Assert.That (StructuredQuery (folder, "header:x-note:\"CAF\u00c9 project\" header:X-Mailer:thunder", SearchSyntax.Gmail),
					Is.EqualTo (new[] { mail.Uid }));
				Assert.That (StructuredQuery (folder, "header:\"X-Note:first Caf\u00e9\" OR header:X-Note:needle", SearchSyntax.Outlook), Is.Empty);
				Assert.That (StructuredQuery (folder, "header:Message-Id:abc header:Content-Type:text/ body:needle", SearchSyntax.Outlook),
					Is.EqualTo (new[] { mail.Uid }));
				Assert.That (StructuredQuery (folder, "header:References:parent", SearchSyntax.Gmail), Is.EqualTo (new[] { other.Uid }));
				Assert.That (StructuredQuery (folder, "-header:X-Note:first", SearchSyntax.Gmail), Is.EqualTo (new[] { other.Uid }));

				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				Assert.That (StructuredQuery (folder, "header:TO:team header:in-reply-to:parent", SearchSyntax.Gmail), Is.EqualTo (new[] { mail.Uid }));
				Assert.That (StructuredQuery (folder, "header:X-Note:missing subject:absent", SearchSyntax.Outlook), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Message IDs and references match complete identifiers independently of the folder UID and subject.
		/// </summary>
		[Test]
		public void IdentifierSearchDistinguishesOriginalsAndRepliesAcrossCopies ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-ids-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var original = Import (store, "Root\r\nMessage-ID: <root@example.org>");
				var copy = folder.CopyTo (original.Uid, folder);
				var reply = Import (store, "Reply\r\nMessage-ID: <reply@example.org>\r\nReferences: <root@example.org>\r\n" +
					"\t<other@example.org>\r\nIn-Reply-To: <parent@example.org> <second@example.org>");
				var direct = Import (store, "Direct\r\nIn-Reply-To: <root@example.org>");

				Import (store, "root@example.org\r\nMessage-ID: <notroot@example.org>\r\nReferences: <notroot@example.org>");
				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));

				Assert.That (StructuredQuery (folder, "messageid:<ROOT@example.org> -ext:pdf", SearchSyntax.Gmail), Is.EqualTo (new[] { copy, original.Uid }));
				Assert.That (StructuredQuery (folder, "references:root@example.org -ext:pdf", SearchSyntax.Outlook), Is.EqualTo (new[] { reply.Uid, direct.Uid }));
				Assert.That (StructuredQuery (folder, "references:other@example.org references:parent@example.org references:second@example.org", SearchSyntax.Gmail),
					Is.EqualTo (new[] { reply.Uid }));
				Assert.That (StructuredQuery (folder, "references:reply@example.org OR messageid:parent@example.org", SearchSyntax.Outlook), Is.Empty);
				Assert.That (reply.ThreadReferences, Is.EqualTo (new[] { "root@example.org", "other@example.org" }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Only the outer MIME wrapper counts, independent of signature verification or decryption.
		/// </summary>
		[TestCase ("multipart/signed; boundary=x; protocol=\"application/pgp-signature\"", true, false)]
		[TestCase ("multipart/encrypted; boundary=x; protocol=\"application/pgp-encrypted\"", false, true)]
		[TestCase ("application/pkcs7-mime; smime-type=signed-data", true, false)]
		[TestCase ("application/x-pkcs7-mime; smime-type=Enveloped-Data", false, true)]
		[TestCase ("application/pkcs7-mime; smime-type=authEnveloped-data", false, true)]
		[TestCase ("application/pkcs7-mime; smime-type=certs-only", false, false)]
		[TestCase ("multipart/mixed; boundary=x", false, false)]
		public void ProtectionSearchUsesIndexedOuterContentType (string type, bool signed, bool encrypted)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-protection-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var raw = $"Subject: Test\r\nMIME-Version: 1.0\r\nContent-Type: {type}\r\n\r\n" +
					"--x\r\nContent-Type: text/plain\r\n\r\ntext\r\n--x\r\nContent-Type: application/pgp-signature\r\n\r\nsig\r\n--x--\r\n";
				using var stream = new MemoryStream (Encoding.ASCII.GetBytes (raw));

				folder.Import (stream);
				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				Assert.That (StructuredQuery (folder, "is:signed", SearchSyntax.Gmail).Any (), Is.EqualTo (signed));
				Assert.That (StructuredQuery (folder, "is:encrypted", SearchSyntax.Gmail).Any (), Is.EqualTo (encrypted));
				Assert.That (StructuredQuery (folder, "issigned:false", SearchSyntax.Outlook).Any (), Is.EqualTo (!signed));
				Assert.That (StructuredQuery (folder, "encrypted:no", SearchSyntax.Outlook).Any (), Is.EqualTo (!encrypted));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Older archives retain leaf types and backfill the outer Content-Type on the first protection search.
		/// </summary>
		[Test]
		public void VersionSevenBackfillsProtectionOnDemand ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-legacy-protection-");
			var messages = Path.Combine (root.FullName, "messages");
			var offline = Path.Combine (root.FullName, "offline");

			try {
				long uid;

				using (var store = new LocalStore (root.FullName))
					uid = Import (store, "Protected\r\nContent-Type: application/pkcs7-mime; smime-type=enveloped-data").Uid;

				RestoreLegacySchema (root, 7);
				Directory.Move (messages, offline);

				using var reopened = new LocalStore (root.FullName);
				var folder = reopened.GetFolder (LocalMailbox.Inbox);

				Assert.That (StructuredQuery (folder, "mimetype:application/*", SearchSyntax.Gmail), Is.EqualTo (new[] { uid }));
				Directory.Move (offline, messages);
				Assert.That (StructuredQuery (folder, "-is:encrypted", SearchSyntax.Gmail), Is.Empty);
				Directory.Move (messages, offline);
				Assert.That (StructuredQuery (folder, "encrypted:yes signed:no", SearchSyntax.Outlook), Is.EqualTo (new[] { uid }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// The original message is only needed when the old thread index cannot decide a reference match.
		/// </summary>
		[Test]
		public void VersionSixReusesThreadDataAndBackfillsInReplyToOnDemand ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-legacy-ids-");
			var messages = Path.Combine (root.FullName, "messages");
			var offline = Path.Combine (root.FullName, "offline");

			try {
				long uid;

				using (var store = new LocalStore (root.FullName))
					uid = Import (store, "Reply\r\nMessage-ID: <reply@example.org>\r\nReferences: <root@example.org>\r\nIn-Reply-To: <parent@example.org>").Uid;

				RestoreLegacySchema (root, 6);
				Directory.Move (messages, offline);

				using var reopened = new LocalStore (root.FullName);
				var folder = reopened.GetFolder (LocalMailbox.Inbox);

				Assert.That (StructuredQuery (folder, "messageid:reply@example.org references:root@example.org", SearchSyntax.Gmail), Is.EqualTo (new[] { uid }));
				Directory.Move (offline, messages);
				Assert.That (StructuredQuery (folder, "NOT references:parent@example.org", SearchSyntax.Outlook), Is.Empty);
				Directory.Move (messages, offline);
				Assert.That (StructuredQuery (folder, "references:parent@example.org -references:missing@example.org", SearchSyntax.Gmail), Is.EqualTo (new[] { uid }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Reading an old archive only needs the original file when a new header is first tested.
		/// </summary>
		[Test]
		public void VersionFiveIndexesSenderAndReplyToOnDemandWithoutInvalidatingRecipients ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-legacy-addresses-");
			var messages = Path.Combine (root.FullName, "messages");
			var offline = Path.Combine (root.FullName, "offline");

			try {
				long uid;

				using (var store = new LocalStore (root.FullName))
					uid = Import (store, "List\r\nTo: amy@example.org\r\nSender: relay@example.org\r\nReply-To: team@example.org").Uid;

				RestoreLegacySchema (root, 5);
				Directory.Move (messages, offline);

				using var reopened = new LocalStore (root.FullName);
				var folder = reopened.GetFolder (LocalMailbox.Inbox);

				Assert.That (StructuredQuery (folder, "recipient:amy -sent:2020-01-01", SearchSyntax.Outlook), Is.EqualTo (new[] { uid }));
				Directory.Move (offline, messages);
				Assert.That (StructuredQuery (folder, "-sender:relay", SearchSyntax.Gmail), Is.Empty);
				Directory.Move (messages, offline);
				Assert.That (StructuredQuery (folder, "replyto:team sender:relay -has:attachment", SearchSyntax.Gmail), Is.EqualTo (new[] { uid }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void VersionFourReusesFilenamesAndIndexesMediaTypesOnDemand ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-legacy-mime-");
			var messages = Path.Combine (root.FullName, "messages");
			var offline = Path.Combine (root.FullName, "offline");

			try {
				long uid;

				using (var store = new LocalStore (root.FullName))
					uid = ImportMime (store.GetFolder (LocalMailbox.Inbox), "attachment");

				RestoreLegacySchema (root, 4);
				Directory.Move (messages, offline);

				using var reopened = new LocalStore (root.FullName);
				var folder = reopened.GetFolder (LocalMailbox.Inbox);

				Assert.That (StructuredQuery (folder, "filename:notes", SearchSyntax.Gmail), Is.EqualTo (new[] { uid }));
				Directory.Move (offline, messages);
				Assert.That (StructuredQuery (folder, "mimetype:text/plain", SearchSyntax.Outlook), Is.EqualTo (new[] { uid }));
				Directory.Move (messages, offline);
				Assert.That (StructuredQuery (folder, "mimetype:text/* ext:txt", SearchSyntax.Gmail), Is.EqualTo (new[] { uid }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void LegacySearchMetadataIsFilledOnDemandAndSharedAcrossFolders ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-legacy-search-");

			try {
				long attached, inline, copy, savedId;
				using (var store = new LocalStore (root.FullName)) {
					var folder = store.GetFolder (LocalMailbox.Inbox);
					var saved = store.CreateFolder ("Saved");

					attached = ImportMime (folder, "attachment");
					inline = ImportMime (folder, "inline");
					savedId = saved.Id;
					copy = folder.CopyTo (attached, saved);
				}

				RestoreLegacySchema (root, 3);
				var messages = Path.Combine (root.FullName, "messages");
				var offline = Path.Combine (root.FullName, "offline");

				Directory.Move (messages, offline);
				using (var store = new LocalStore (root.FullName)) {
					var folder = store.GetFolder (LocalMailbox.Inbox);

					Assert.That (StructuredQuery (folder, "subject:missing to:Sales", SearchSyntax.Gmail), Is.Empty);
					Directory.Move (offline, messages);
					Assert.That (StructuredQuery (folder, "cc:Lee", SearchSyntax.Gmail), Is.EqualTo (new[] { inline, attached }));
					Directory.Move (messages, offline);
					Assert.That (StructuredQuery (folder, "to:Sales bcc:Pat", SearchSyntax.Gmail), Is.EqualTo (new[] { inline, attached }));
					Directory.Move (offline, messages);
					Assert.That (StructuredQuery (folder, "has:attachment", SearchSyntax.Gmail), Is.EqualTo (new[] { attached }));
				}

				Directory.Move (messages, offline);
				using var reopened = new LocalStore (root.FullName);
				var archive = reopened.GetFolder (savedId);
				var inbox = reopened.GetFolder (LocalMailbox.Inbox);

				Assert.That (StructuredQuery (archive, "has:attachment bcc:Pat", SearchSyntax.Gmail), Is.EqualTo (new[] { copy }));
				Assert.That (StructuredQuery (archive, "filename:*.TXT mimetype:text/plain", SearchSyntax.Gmail), Is.EqualTo (new[] { copy }));
				Assert.That (StructuredQuery (inbox, "mimetype:text/* -filename:*", SearchSyntax.Gmail), Is.EqualTo (new[] { inline }));
				Assert.That (StructuredQuery (inbox, "-has:attachment", SearchSyntax.Gmail), Is.EqualTo (new[] { inline }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void StructuredSearchDistinguishesRecipientsDecodedBodyAndMimeDisposition ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-structured-mime-");

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				var attached = ImportMime (folder, "attachment");
				var inline = ImportMime (folder, "inline");
				var other = Import (store, "invoice");

				Assert.That (StructuredQuery (folder, "body:invoice", SearchSyntax.Gmail), Is.EqualTo (new[] { inline, attached }));
				Assert.That (StructuredQuery (folder, "from:AMY to:SALES cc:LEE bcc:PAT body:INVOICE", SearchSyntax.Outlook),
					Is.EqualTo (new[] { inline, attached }));
				Assert.That (StructuredQuery (folder, "to:pat OR bcc:sales OR cc:amy", SearchSyntax.Gmail), Is.Empty);
				Assert.That (StructuredQuery (folder, "body:private", SearchSyntax.Outlook), Is.EqualTo (new[] { inline }));
				Assert.That (StructuredQuery (folder, "(has:attachment header:Content-Type:multipart) OR (-has:attachment header:MIME-Version:1.0)", SearchSyntax.Gmail),
					Is.EqualTo (new[] { inline, attached }));
				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				Assert.That (StructuredQuery (folder, "has:attachment OR subject:invoice", SearchSyntax.Gmail),
					Is.EqualTo (new[] { attached, other.Uid }));
				Assert.That (StructuredQuery (folder, "subject:multipart -has:attachment", SearchSyntax.Gmail), Is.EqualTo (new[] { inline }));
				Assert.That (folder.UnreadCount, Is.EqualTo (3));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void FolderFiltersUseMembershipFlagsBeforeSearchingBodies ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-filters-");

			try {
				using var store = new LocalStore (root.FullName);
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var saved = store.CreateFolder ("Saved");
				var z = Import (store, "Memo Z");
				var a = Import (store, "Memo A");
				var other = Import (store, "Other");
				var copy = inbox.CopyTo (z.Uid, saved);

				store.Connect ("localhost");
				inbox.Open (FolderAccess.ReadWrite);
				inbox.AddFlags (new UniqueId ((uint) z.Uid), MessageFlags.Seen | MessageFlags.Flagged, true);
				inbox.AddFlags (new UniqueId ((uint) a.Uid), MessageFlags.Flagged, true);

				Assert.That (inbox.Query ("NEEDLE", MailSortField.Subject, false, FolderFilter.Flagged, default),
					Is.EqualTo (new[] { a.Uid, z.Uid }));
				Assert.That (inbox.Query ("memo", MailSortField.Subject, false, FolderFilter.Unread, default),
					Is.EqualTo (new[] { a.Uid }));
				Assert.That (saved.Query ("", MailSortField.Index, false, FolderFilter.Unread, default), Is.EqualTo (new[] { copy }));
				Assert.That (saved.Query ("", MailSortField.Index, false, FolderFilter.Flagged, default), Is.Empty);

				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				Assert.That (inbox.Query ("", MailSortField.Subject, false, FolderFilter.All, default),
					Is.EqualTo (inbox.Query ("", MailSortField.Subject, false, default)));
				Assert.That (inbox.Query ("", MailSortField.Index, true, FolderFilter.Unread, default),
					Is.EqualTo (new[] { other.Uid, a.Uid }));
				Assert.That (inbox.Query ("memo", MailSortField.Subject, true, FolderFilter.Flagged, default),
					Is.EqualTo (new[] { z.Uid, a.Uid }));
			} finally {
				root.Delete (true);
			}
		}

		[TestCase ("Importance: normal\r\nX-Priority: 1", 0)]
		[TestCase ("Importance: unknown\r\nX-Priority: 4 (Low)\r\nX-MSMail-Priority: High", -1)]
		[TestCase ("X-Priority: 1 (Highest)", 1)]
		[TestCase ("X-Priority: 10\r\nX-MSMail-Priority: LOW\r\nPriority: urgent", -1)]
		[TestCase ("Priority: Urgent", 1)]
		[TestCase ("Priority: non-urgent", -1)]
		[TestCase ("Severity: high", 0)]
		[TestCase (null, 0)]
		public void ImportanceUsesFirstRecognizedPriorityHeader (string? raw, int expected)
		{
			using var stream = new MemoryStream (Encoding.ASCII.GetBytes (raw + "\r\n\r\n"));
			Assert.That (MailImportance.Parse (raw == null ? null : HeaderList.Load (stream)), Is.EqualTo (expected));
		}

		[Test]
		public void PagesUseFolderWideMetadataWithoutOpeningMessages ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-sort-");

			try {
				var store = new LocalStore (root.FullName);

				var a = Import (store, "zulu", "bravo", "high", 0, 2020);
				var b = Import (store, "Alpha", "Zulu", "low", 500, 2010);
				var c = Import (store, "alpha", "alpha", "normal", 200, 2000);
				using var outbox = new MemoryStream ("Subject: alpha\r\n\r\nneedle"u8.ToArray ());
				store.Queue (Guid.NewGuid (), outbox);

				store = new LocalStore (root.FullName);
				Assert.That (store.Search (LocalMailbox.Inbox, "needle", default, MailSortField.Size, true),
					Is.EqualTo (new[] { b, c, a }));
				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				store = new LocalStore (root.FullName);

				CheckPages (store, MailSortField.Date, a, b, c);
				CheckPages (store, MailSortField.Index, a, b, c);
				CheckPages (store, MailSortField.From, c, a, b);
				CheckPages (store, MailSortField.To, a, b, c);
				CheckPages (store, MailSortField.Size, a, c, b);
				CheckPages (store, MailSortField.Importance, b, c, a);
				CheckPages (store, MailSortField.Subject, b, c, a);
				Assert.That (store.Search (LocalMailbox.Inbox, "example.org", default, MailSortField.Importance, false),
					Is.EqualTo (new[] { b, c, a }));
			} finally {
				root.Delete (true);
			}
		}

		static ArchiveRow Import (LocalStore store, string subject, string sender, string priority, int bodySize, int year)
		{
			var raw = $"Subject: {subject}\r\nFrom: {sender}@example.org\r\nTo: {priority}@example.org\r\nImportance: {priority}\r\n" +
				$"Date: 1 Jan {year} 00:00:00 +0000\r\n\r\nneedle" + new string ('x', bodySize);
			using var stream = new MemoryStream (Encoding.ASCII.GetBytes (raw));

			return store.Import (stream);
		}

		[Test]
		public void LegacyOutboxRecipientsAreIndexedAtFirstRecipientSort ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-recipients-");
			try {
				using (var store = new LocalStore (root.FullName)) {
					using var input = new MemoryStream ("From: me@example.org\r\nTo: Recipient <you@example.org>\r\nBcc: other@example.org\r\n\r\nbody"u8.ToArray ());
					store.Queue (Guid.NewGuid (), input);
				}

				RestoreLegacySchema (root, 2);

				using var reopened = new LocalStore (root.FullName);
				var row = reopened.ReadPage (mailbox: LocalMailbox.Outbox).Single ();
				Assert.That ((row.Sender, row.To), Is.EqualTo (("me@example.org", "Recipient <you@example.org>")));
				Assert.That (reopened.ReadSortedPage (LocalMailbox.Outbox, MailSortField.To, false, 0, 10).Single (), Is.EqualTo (row));
				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				Assert.That (reopened.ReadSortedPage (LocalMailbox.Outbox, MailSortField.To, true, 0, 10).Single (), Is.EqualTo (row));
			} finally {
				root.Delete (true);
			}
		}

		static void CheckPages (LocalStore store, MailSortField field, params ArchiveRow[] expected)
		{
			var first = store.ReadSortedPage (LocalMailbox.Inbox, field, false, 0, 1);
			var rest = store.ReadSortedPage (LocalMailbox.Inbox, field, false, 1, 2);
			Assert.That (first.Concat (rest), Is.EqualTo (expected), field.ToString ());
			Assert.That (store.ReadSortedPage (LocalMailbox.Inbox, field, true, 0, 10),
				Is.EqualTo (expected.AsEnumerable ().Reverse ()), field.ToString ());
		}

		[TestCase ("References: <root@example.org>\r\n\t<parent@example.org>\r\nIn-Reply-To: <ignored@example.org>\r\n", "root@example.org,parent@example.org")]
		[TestCase ("In-Reply-To: <parent@example.org>\r\n", "parent@example.org")]
		[TestCase ("References: (no usable id)\r\nIn-Reply-To: <parent@example.org>\r\n", "parent@example.org")]
		[TestCase ("", "")]
		public void ThreadReferencesSurviveImportPagingAndBodySearch (string headers, string expected)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-thread-");

			try {
				var store = new LocalStore (root.FullName);
				using var stream = new MemoryStream (Encoding.ASCII.GetBytes (
					"Message-ID: <child@example.org>\r\n" + headers + "Subject: test\r\n\r\nneedle"));
				var imported = store.Import (stream);
				Assert.That (imported.MessageId, Is.EqualTo ("child@example.org"));
				Assert.That (imported.ThreadReferences, Is.EqualTo (expected.Split (',', StringSplitOptions.RemoveEmptyEntries)));
				using var rootMessage = new MemoryStream ("Subject: unrelated\r\n\r\nbody"u8.ToArray ());
				var unrelated = store.Import (rootMessage);
				Assert.That (unrelated.MessageId, Is.Null);
				Assert.That (unrelated.ThreadReferences, Is.Empty);

				var reopened = new LocalStore (root.FullName);
				Assert.That (reopened.ReadPage (unrelated.Uid, 1).Single (), Is.EqualTo (imported));
				Assert.That (reopened.Search (LocalMailbox.Inbox, "needle", default).Single (), Is.EqualTo (imported));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void VersionOneReopensWithoutChangingMessagesOrUserFolders ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-archive-");
			try {
				long archiveId, nestedTrashId;
				uint validity;
				ArchiveRow row;
				using (var store = new LocalStore (root.FullName)) {
					store.Connect ("localhost");
					var saved = (LocalFolder) store.GetFolder (SpecialFolder.Archive)!;
					archiveId = saved.Id;
					validity = saved.UidValidity;
					nestedTrashId = store.CreateFolder ("Trash", saved.Id).Id;
					using var input = new MemoryStream ("Subject: retained\r\nList-Id: A <old.list.example>\r\n\r\nmail"u8.ToArray ());
					row = saved.Import (input);
					saved.SetUnread (row.Uid, false);
				}

				RestoreLegacySchema (root, 1);

				using var reopened = new LocalStore (root.FullName);
				reopened.Connect ("localhost");
				var archive = (LocalFolder) reopened.GetFolder (SpecialFolder.Archive)!;
				Assert.That ((archive.Id, archive.UidValidity, archive.Name), Is.EqualTo ((archiveId, validity, "Archive")));
				var retained = archive.ReadRows ([row.Uid]).Single ();
				Assert.That ((retained.EmailId, retained.Unread, retained.Flagged, retained.Answered), Is.EqualTo ((row.EmailId, false, false, false)));
				archive.Open (FolderAccess.ReadWrite);
				archive.AddFlags (new UniqueId (validity, (uint) row.Uid), MessageFlags.Flagged, true);
				Assert.That (archive.ReadRows ([row.Uid]).Single ().Flagged, Is.True);
				archive.RemoveFlags (new UniqueId (validity, (uint) row.Uid), MessageFlags.Flagged, true);
				Assert.That (archive.ReadRows ([row.Uid]).Single ().Flagged, Is.False);
				Assert.That (reopened.GetFolder (nestedTrashId).Attributes.HasFlag (FolderAttributes.Trash), Is.False);
				Assert.That (reopened.GetFolder (SpecialFolder.Trash)!.Name, Is.EqualTo ("Trash"));
				Assert.That (reopened.GetFolder (SpecialFolder.Junk)!.Name, Is.EqualTo ("Junk Mail"));
				Assert.That (StructuredQuery (archive, "listid:old.list.example", SearchSyntax.Outlook), Is.EqualTo (new[] { row.Uid }));
				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));
				Assert.That (StructuredQuery (archive, "listid:old.list.example", SearchSyntax.Gmail), Is.EqualTo (new[] { row.Uid }));
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (1, 0, typeof (InvalidDataException))]
		[TestCase (1, 0x42524348, typeof (InvalidDataException))] // BRCH
		[TestCase (1, 0x444D4C41, typeof (InvalidDataException))]
		[TestCase (2, 0x444D4C41, typeof (InvalidDataException))]
		[TestCase (3, 0x444D4C41, typeof (InvalidDataException))]
		[TestCase (4, 0x444D4C41, typeof (InvalidDataException))]
		[TestCase (5, 0x444D4C41, typeof (InvalidDataException))]
		[TestCase (5, 0, typeof (InvalidDataException))]
		[TestCase (6, 0x444D4C41, typeof (InvalidDataException))]
		[TestCase (6, 0, typeof (InvalidDataException))]
		[TestCase (7, 0x444D4C41, typeof (InvalidDataException))]
		[TestCase (7, 0, typeof (InvalidDataException))]
		[TestCase (8, 0x444D4C41, typeof (InvalidDataException))]
		[TestCase (8, 0, typeof (InvalidDataException))]
		[TestCase (9, 0x444D4C41, typeof (InvalidDataException))]
		[TestCase (9, 0, typeof (InvalidDataException))]
		[TestCase (10, 0x444D4C41, typeof (InvalidDataException))]
		[TestCase (10, 0, typeof (InvalidDataException))]
		[TestCase (11, 0x444D4C41, typeof (NotSupportedException))]
		[TestCase (11, 0, typeof (NotSupportedException))]
		public void OlderArchiveIsRejectedWithoutMigration (int version, int applicationId, Type expectedError)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-old-archive-");

			try {
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder {
					DataSource = Path.Combine (root.FullName, "archive.db"), Pooling = false
				}.ToString ());
				db.Open ();
				using var cmd = db.CreateCommand ();
				cmd.CommandText = $"PRAGMA user_version={version}; PRAGMA application_id={applicationId}";
				cmd.ExecuteNonQuery ();
				db.Close ();
				Assert.Throws (expectedError, () => new LocalStore (root.FullName));
				db.Open ();
				cmd.CommandText = "PRAGMA user_version";
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (version));
				cmd.CommandText = "PRAGMA application_id";
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (applicationId));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void SearchFindsDecodedBodyAndHeadersOnlyInSelectedMailbox ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-search-");

			try {
				var store = new LocalStore (root.FullName);
				using var body = new MemoryStream ("Content-Type: text/plain\r\nContent-Transfer-Encoding: base64\r\n\r\nbmVlZGxl"u8.ToArray ());
				using var header = new MemoryStream ("From: Needle <n@example.org>\r\nSubject: winter\r\n\r\nhello"u8.ToArray ());
				var first = store.Import (body);
				var second = store.Import (header);
				body.Position = 0;
				var queued = store.Queue (Guid.NewGuid (), body);
				Assert.That (store.Search (LocalMailbox.Inbox, "NEEDLE", default), Is.EqualTo (new[] { second, first }));
				Assert.That (store.Search (LocalMailbox.Inbox, "winter", default).Single (), Is.EqualTo (second));
				Assert.That (store.Search (LocalMailbox.Outbox, "needle", default).Single (), Is.EqualTo (queued));
				Assert.That (store.InboxUnreadCount (), Is.EqualTo (2));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void OutboxRoutingAndPopReceiptsSurviveRestart ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-queue-");

			try {
				var store = new LocalStore (root.FullName);
				var a = Guid.NewGuid ();
				var b = Guid.NewGuid ();
				var bytes = Encoding.ASCII.GetBytes ("From: other@example.org\r\nSubject: test\r\n\r\nunchanged");
				using var stream = new MemoryStream (bytes);
				var queued = store.Queue (a, stream);
				stream.Position = 0;
				store.ImportPop (a, "1", stream);
				var reopened = new LocalStore (root.FullName);
				stream.Position = 0;
				Assert.That (reopened.ImportPop (a, "1", stream), Is.Null);
				stream.Position = 0;
				Assert.That (reopened.ImportPop (b, "1", stream), Is.Not.Null);
				Assert.That (reopened.GetPopReceipts (a), Does.Contain ("1"));
				Assert.That (reopened.ReadPage (), Has.Count.EqualTo (2));
				Assert.That (reopened.InboxUnreadCount (), Is.EqualTo (2));
				var newest = reopened.ReadPage ()[0];
				Assert.That (newest.Unread, Is.True);
				reopened.MarkInboxRead (newest.Uid);
				Assert.That (reopened.InboxUnreadCount (), Is.EqualTo (1));
				Assert.That (reopened.ReadPage ()[0].Unread, Is.False);
				Assert.That (reopened.ReadPage (mailbox: LocalMailbox.Outbox).Single (), Is.EqualTo (queued));
				Assert.That (reopened.GetSendingAccount (queued.EmailId), Is.EqualTo (a));
				using var raw = reopened.OpenMessage (queued.EmailId);
				using var copy = new MemoryStream ();
				raw.CopyTo (copy);
				Assert.That (copy.ToArray (), Is.EqualTo (bytes));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void OriginalBytesAndIndependentImportsSurviveReopen ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-test-");

			try {
				var bytes = Encoding.ASCII.GetBytes ("From: DoodleMail <test@example.com>\r\nSubject: winter\r\n\r\none\ntwo\r\nthree");
				var store = new LocalStore (root.FullName);
				using var input = new MemoryStream (bytes);
				var first = store.Import (input);
				input.Position = 0;
				var second = store.Import (input);
				var reopened = new LocalStore (root.FullName);
				Assert.That (second.EmailId, Is.Not.EqualTo (first.EmailId));
				Assert.That (reopened.ReadPage (limit: 1).Single (), Is.EqualTo (second));
				Assert.That (reopened.ReadPage (second.Uid).Single (), Is.EqualTo (first));
				Assert.That (first.Subject, Is.EqualTo ("winter"));
				using var eml = reopened.OpenMessage (first.EmailId);
				using var saved = new MemoryStream ();
				eml.CopyTo (saved);
				Assert.That (saved.ToArray (), Is.EqualTo (bytes));
			} finally {
				root.Delete (true);
			}
		}
	}
}
