// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;
using Choice = DoodleMail.Desktop.SearchRefinement.Choice;
using Field = DoodleMail.Desktop.SearchRefinement.Field;

namespace DoodleMail.Storage.Tests
{
	[TestFixture]
	public class FolderCoverageTests
	{
		/// <summary>
		/// Checks that overlapping previews settle on the last saved edit for each membership.
		/// </summary>
		/// <param name="savedRead">Whether the first edit was saved for both messages.</param>
		/// <param name="savedUnread">Whether the later edit was saved for the second message.</param>
		[TestCase (false, false)]
		[TestCase (false, true)]
		[TestCase (true, false)]
		[TestCase (true, true)]
		public void OverlappingReadPreviewsResolveToLastSuccessfulEdit (bool savedRead, bool savedUnread)
		{
			var marks = new PendingReadMarks ();
			var first = Guid.NewGuid ();
			var second = Guid.NewGuid ();
			using var read = new CancellationTokenSource ();
			using var unread = new CancellationTokenSource ();

			marks.Preview (first, read.Token, false, true);
			marks.Preview (second, read.Token, false, true);
			marks.Preview (second, unread.Token, true, false);

			if (savedRead) {
				Assert.That (marks.Observe (first, false), Is.False);
				Assert.That (marks.Observe (second, false), Is.True);
			}

			Assert.That (marks.Complete (first, read.Token), Is.EqualTo (!savedRead));
			Assert.That (marks.Complete (second, read.Token), Is.Null);
			if (savedUnread)
				marks.Observe (second, true);
			Assert.That (marks.Complete (second, unread.Token), Is.EqualTo (savedUnread || !savedRead));
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task ListCleanupChecksCachedHeadersBeforeMovingImapUids (bool hasListId)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, listIds: hasListId);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "lists", true);
				var headers = new HeaderList ();

				headers.Add (HeaderId.ListUnsubscribe, "<https://news.example.test/leave?token=AbC>");
				if (hasListId)
					headers.Add (HeaderId.ListId, "<news.example.test>");

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (folder => folder.FullName == "INBOX").Key;
				var page = await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);
				var inventory = page.Select (row => row.UniqueId).ToArray ();
				var command = ListUnsubscribe.FromHeaders (headers)!;

				cache.SetSummaryPolicy (key, new OfflineImapSummaryPolicy (headers: new HeaderSet (["List-Id"])));
				await cache.RefreshCachedPageExtrasAsync (client, key, inventory, stop.Token);
				Assert.Throws<InvalidOperationException> (() => ListCleanup.FindCached (cache, key, inventory, command, stop.Token));

				int before = wire.Count;
				cache.SetSummaryPolicy (key, new OfflineImapSummaryPolicy (headers: new HeaderSet (["List-Id", "List-Unsubscribe"])));
				var candidates = await ListCleanup.CachePageAsync (cache, client, key, inventory, stop.Token);
				var fetch = wire.Skip (before).Single ();

				Assert.That (fetch, Does.StartWith ("UID FETCH ").And.Contain ("BODY.PEEK[HEADER.FIELDS (LIST-UNSUBSCRIBE)]"));
				Assert.That (fetch, Does.Not.Contain ("token="));
				before = wire.Count;
				Assert.That (await ListCleanup.CachePageAsync (cache, client, key, inventory, stop.Token), Is.EqualTo (candidates));
				var ids = ListCleanup.FindCached (cache, key, candidates, command, stop.Token);

				Assert.That (ids.Select (uid => (uid.Validity, uid.Id)), Is.EquivalentTo (new[] { (17u, 1u), (17u, 3u) }));
				Assert.Throws<InvalidOperationException> (() => ListCleanup.FindCached (cache, key, [.. candidates, new UniqueId (17, 4)], command, stop.Token));
				Assert.Catch<InvalidOperationException> (() => ListCleanup.FindCached (cache, key, [new UniqueId (18, 1)], command, stop.Token));
				cache.QueueAddFlags (page.Single (row => row.UniqueId.Id == 3).Key, MessageFlags.Deleted);
				Assert.That (ListCleanup.FindCached (cache, key, candidates, command, stop.Token).Select (uid => uid.Id), Is.EqualTo (new uint[] { 1 }));
				Assert.That (wire.Count, Is.EqualTo (before), "Neither a warm folder nor a cleanup scan should fetch headers again.");
				await FolderActions.MoveSelectionAsync (client.Inbox, client.GetFolder (SpecialFolder.Trash), ids, stop.Token);
				await client.DisconnectAsync (true, stop.Token);
				Assert.That (wire, Does.Contain ("UID MOVE 1,3 Corbeille"));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[TestCase (false, null, "Archives")]
		[TestCase (true, null, "Tous")]
		[TestCase (true, "Projects", "Projects")]
		public async Task ArchiveMovesToConfiguredOrDesignatedFolder (bool gmail, string? configured, string expected)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var wire = new List<string> ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, gmail: gmail);

			try {
				using var client = new ImapClient ();
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				var destination = await FolderActions.ResolveMoveDestinationAsync (client, SpecialFolder.Archive, stop.Token, configured);
				Assert.That (destination?.FullName, Is.EqualTo (expected));
				foreach (var unavailable in new[] { "Missing", "Corbeille" }) {
					var error = Assert.ThrowsAsync<InvalidOperationException> (async () =>
						await FolderActions.ResolveMoveDestinationAsync (client, SpecialFolder.Archive, stop.Token, unavailable));
					Assert.That (error!.Message, Does.Contain ("Review filing folders"));
				}
				await FolderActions.MoveSelectionAsync (client.Inbox, destination, [new UniqueId (17, 1), new UniqueId (17, 3)], stop.Token);
				client.Capabilities.Disable (ImapCapability.Move);
				client.Capabilities.Disable (ImapCapability.UidPlus);
				Assert.ThrowsAsync<NotSupportedException> (async () => await FolderActions.ResolveMoveDestinationAsync (client, SpecialFolder.Archive, stop.Token));
				await client.DisconnectAsync (true, stop.Token);
				Assert.That (wire.Where (s => s.Contains ("MOVE ") || s.Contains ("STORE ") || s.Contains ("EXPUNGE")),
					Is.EqualTo (new[] { $"UID MOVE 1,3 {expected}" }));
			} finally {
				await peer;
			}
		}

		[Test]
		public void AttachmentExplanationsUseCachedStructureAndExcludeInlineNames ()
		{
			var matches = ImapAttachmentMatches.Create (MailSearchPlan.Parse ("filename:*.pdf", SearchSyntax.Gmail))!;
			var part = new BodyPartBasic (new ContentType ("application", "pdf"), "1") {
				ContentDisposition = new ContentDisposition ("attachment") { FileName = "report.PDF" }
			};
			var summary = new MessageSummary (0) { Body = part };

			Assert.That (matches.Find (summary), Is.EqualTo ("report.PDF"));
			Assert.That (matches.FindCached (part.ToString ()), Is.EqualTo ("report.PDF"));

			part.ContentDisposition.Disposition = "inline";
			Assert.That (matches.FindCached (part.ToString ()), Is.Null);
			Assert.That (matches.FindCached (null), Is.Null);
		}

		[Test]
		[SetCulture ("en-US")]
		public void RefinementDrillsIntoPopulatedYearsMonthsWeeksAndDays ()
		{
			var source = new SearchRefinement.Source (new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Work"),
				new SearchRefinement.Choice (SearchRefinement.Field.Folders, "Inbox"));
			var field = SearchRefinement.Field.Dates;
			var leapDay = new DateOnly (2024, 2, 29);
			SearchRefinement.Row[] rows = [
				new SearchRefinement.Row (source, "Alice", [], leapDay),
				new SearchRefinement.Row (source, "Bob", [], new DateOnly (2025, 1, 1)),
				new SearchRefinement.Row (source, "Alice", [], new DateOnly (2024, 2, 1)),
				new SearchRefinement.Row (source, "Alice", [], new DateOnly (2024, 1, 31)),
				new SearchRefinement.Row (source, "Bob", [], leapDay.AddDays (-1)),
				new SearchRefinement.Row (source, "Bob", [], leapDay)
			];
			var years = SearchRefinement.Apply (rows, [], true, default).Groups[field];
			var months = SearchRefinement.Apply (rows, [years[1].Key], true, default).Groups[field];
			var weeks = SearchRefinement.Apply (rows, [months[0].Key], true, default).Groups[field];
			var days = SearchRefinement.Apply (rows, [weeks[0].Key], true, default).Groups[field];
			var result = SearchRefinement.Apply (rows, [days[0].Key], true, default);

			Assert.That (years.Select (pair => (pair.Key.Label, pair.Value)), Is.EqualTo (new[] { ("2025", 1), ("2024", 5) }));
			Assert.That (months.Select (pair => pair.Value), Is.EqualTo (new[] { 4, 1 }));
			Assert.That (weeks.Select (pair => pair.Value), Is.EqualTo (new[] { 3, 1 }));
			Assert.That (weeks[0].Key.Range, Is.EqualTo (new SearchRefinement.ReceivedRange (new DateOnly (2024, 2, 25), leapDay, months[0].Key)));
			Assert.That (weeks[1].Key.Range!.Start, Is.EqualTo (new DateOnly (2024, 2, 1)));
			Assert.That (days[0].Key.Range, Is.EqualTo (new SearchRefinement.ReceivedRange (leapDay, leapDay, weeks[0].Key)));
			Assert.That (result.Positions, Is.EqualTo (new[] { 0, 5 }));
			Assert.That (result.Groups[field], Is.Empty);
		}

		/// <summary>
		/// Checks that empty months occupy a slot without widening the first or last selectable month.
		/// </summary>
		[Test]
		[SetCulture ("en-US")]
		public void RefinementDateBarsKeepEmptyMonthsAndClipToTheSelectedRange ()
		{
			var start = new DateOnly (2025, 1, 28);
			var end = new DateOnly (2025, 3, 5);
			var parent = SearchRefinement.DateChoice (start, end);
			var january = SearchRefinement.DateChoice (start, new DateOnly (2025, 1, 31), parent);
			var march = SearchRefinement.DateChoice (new DateOnly (2025, 3, 1), end, parent);
			var bars = SearchRefinement.DateBars ([KeyValuePair.Create (march, 2), KeyValuePair.Create (january, 5)]);

			Assert.That (bars.Select (bar => (bar.Label, bar.Count)), Is.EqualTo (new[] { ("J", 5), ("F", 0), ("M", 2) }));
			Assert.That (bars[0].Choice, Is.EqualTo (january));
			Assert.That (bars[2].Choice, Is.EqualTo (march));
		}

		/// <summary>
		/// Checks that grouped years retain every dated match without plotting undated messages.
		/// </summary>
		[Test]
		public void RefinementDateBarsBoundLongSpansAndExcludeUnknownDates ()
		{
			var oldest = SearchRefinement.DateChoice (DateOnly.MinValue, new DateOnly (1, 12, 31));
			var next = SearchRefinement.DateChoice (new DateOnly (2, 1, 1), new DateOnly (2, 12, 31));
			var newest = SearchRefinement.DateChoice (new DateOnly (9999, 1, 1), DateOnly.MaxValue);
			var unknown = KeyValuePair.Create (new Choice (Field.Dates, "Not cached"), 5);
			var bars = SearchRefinement.DateBars ([
				KeyValuePair.Create (newest, 2), KeyValuePair.Create (next, 3), KeyValuePair.Create (oldest, 4), unknown
			]);

			Assert.That (bars, Has.Length.LessThanOrEqualTo (20));
			Assert.That (bars[0].Count, Is.EqualTo (7));
			Assert.That (bars[^1].Count, Is.EqualTo (2));
			Assert.That (bars[^1].Choice.Range!.End, Is.EqualTo (DateOnly.MaxValue));
			Assert.That (bars.Sum (bar => bar.Count), Is.EqualTo (9));
			Assert.That (SearchRefinement.DateBars ([KeyValuePair.Create (newest, 2), unknown]), Is.Empty);
		}

		[Test]
		public void RefinementClipsCustomDateRangesAndCountsOnlyMatchingSenders ()
		{
			var source = new SearchRefinement.Source (new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Work"),
				new SearchRefinement.Choice (SearchRefinement.Field.Folders, "Inbox"));
			var field = SearchRefinement.Field.Dates;
			var alice = new SearchRefinement.Choice (SearchRefinement.Field.Senders, "Alice");
			var start = new DateOnly (2025, 3, 31);
			var end = new DateOnly (2025, 4, 2);
			var range = SearchRefinement.DateChoice (start, end);
			SearchRefinement.Row[] rows = [
				new SearchRefinement.Row (source, "Alice", [], end),
				new SearchRefinement.Row (source, "Bob", [], end),
				new SearchRefinement.Row (source, "Alice", [], start.AddDays (-1)),
				new SearchRefinement.Row (source, "Alice", [], start),
				new SearchRefinement.Row (source, "Alice", [], end.AddDays (1)),
				new SearchRefinement.Row (source, "Alice", [], null)
			];
			var all = SearchRefinement.Apply (rows, [], true, default);
			var result = SearchRefinement.Apply (rows, [range, alice], true, default);
			var choices = result.Groups[field];

			Assert.That (all.Partial, Is.True);
			Assert.That (all.Groups[field].Last ().Key.Label, Is.EqualTo ("Not cached"));
			Assert.That (SearchRefinement.Apply (rows, [all.Groups[field].Last ().Key], false, default).Positions, Is.EqualTo (new[] { 5 }));
			Assert.That (result.Positions, Is.EqualTo (new[] { 0, 3 }));
			Assert.That (result.Groups[alice.Field].ToDictionary ()[alice with { Label = "Bob" }], Is.EqualTo (1));
			Assert.That (choices.Select (pair => pair.Value), Is.EqualTo (new[] { 1, 1 }));
			Assert.That (choices[0].Key.Range!.End, Is.EqualTo (end));
			Assert.That (choices[1].Key.Range!.Start, Is.EqualTo (start));
			Assert.That (SearchRefinement.Apply (rows, [range, alice], false, default).Positions, Is.EqualTo (result.Positions));
			Assert.Throws<ArgumentOutOfRangeException> (() => SearchRefinement.DateChoice (end, start));
		}

		[Test]
		public void RefinementScopesSenderPhotosToTheContributingAccountWithoutMergingNames ()
		{
			var work = new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Mail", Guid.NewGuid ());
			var home = work with { Account = Guid.NewGuid () };
			var inbox = new SearchRefinement.Choice (SearchRefinement.Field.Folders, "Inbox", work.Account, work.Label);
			var first = new SearchRefinement.Source (work, inbox);
			var second = new SearchRefinement.Source (home, inbox with { Account = home.Account });
			const string shared = "Sam <sam@example.org>";
			const string other = "Sam <other@example.org>";
			SearchRefinement.Row[] rows = [
				new SearchRefinement.Row (first, shared, []),
				new SearchRefinement.Row (second, shared, []),
				new SearchRefinement.Row (second, other, []),
				new SearchRefinement.Row (first, shared, [])
			];

			var all = SearchRefinement.Apply (rows, [], true, default);
			var filtered = SearchRefinement.Apply (rows, [inbox], true, default);

			Assert.That (all.SenderAccounts[shared], Is.Null);
			Assert.That (all.SenderAccounts[other], Is.EqualTo (home.Account));
			Assert.That (filtered.SenderAccounts[shared], Is.EqualTo (work.Account));
			Assert.That (filtered.SenderAccounts.ContainsKey (other), Is.False);
			Assert.That (filtered.Positions, Is.EqualTo (new[] { 0, 3 }));
		}

		[Test]
		public void RefinementCountsAlternativesOncePerMembershipAndPreservesUnknownStructure ()
		{
			var work = new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Work", Guid.NewGuid ());
			var home = new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Home", Guid.NewGuid ());
			var inbox = new SearchRefinement.Choice (SearchRefinement.Field.Folders, "Inbox", work.Account);
			var local = new SearchRefinement.Source (work, inbox);
			var other = new SearchRefinement.Source (home, inbox with { Account = home.Account });
			var pdf = new SearchRefinement.Choice (SearchRefinement.Field.Attachments, "PDF");
			var patch = new SearchRefinement.Choice (SearchRefinement.Field.Attachments, "PATCH");
			var alice = new SearchRefinement.Choice (SearchRefinement.Field.Senders, "Alice");
			SearchRefinement.Row[] rows = [
				new SearchRefinement.Row (local, "Alice", SearchRefinement.AttachmentTypes (["one.PDF", "two.pdf", "code.patch"])),
				new SearchRefinement.Row (other, "Alice", SearchRefinement.AttachmentTypes (["one.pdf"])),
				new SearchRefinement.Row (local, "Bob", SearchRefinement.AttachmentTypes (["code.patch"])),
				new SearchRefinement.Row (local, "Alice", SearchRefinement.AttachmentTypes (null)),
				new SearchRefinement.Row (local, "Alice", SearchRefinement.AttachmentTypes ([]))
			];
			var result = SearchRefinement.Apply (rows, [work, alice, pdf, patch], true, default);
			var counts = result.Groups.Values.SelectMany (group => group).ToDictionary ();

			Assert.That (result.Partial, Is.True);
			Assert.That (result.Positions, Is.EqualTo (new[] { 0 }));
			Assert.That (counts[pdf], Is.EqualTo (1));
			Assert.That (counts[patch], Is.EqualTo (1));
			Assert.That (counts[home], Is.EqualTo (1));
			Assert.That (counts[alice with { Label = "Bob" }], Is.EqualTo (1));
			Assert.That (counts[pdf with { Label = "No attachments" }], Is.EqualTo (1));
			Assert.That (counts[pdf with { Label = "Not cached" }], Is.EqualTo (1));
			Assert.That (counts[other.Folder], Is.Zero);
			Assert.That (SearchRefinement.Apply (rows, [inbox, patch], false, default).Positions, Is.EqualTo (new[] { 0, 2 }));
			Assert.That (SearchRefinement.Apply (rows, [], true, default).Positions, Is.Null);
			Assert.Throws<OperationCanceledException> (() => SearchRefinement.Apply (rows, [pdf], true, new CancellationToken (true)));
		}

		[Test]
		public void RefinementUsesTheOwningAccountsAddressesAndDistinguishesMissingImapHeaders ()
		{
			var local = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
			var aliases = new HashSet<string> (StringComparer.OrdinalIgnoreCase) { "alias@example.org" };
			var contacts = new HashSet<string> (StringComparer.OrdinalIgnoreCase) { "person@example.net" };
			var work = new SearchRefinement.Source (new Choice (Field.Accounts, "Work"), new Choice (Field.Folders, "Inbox"),
				new SearchRefinement.People (aliases, local, contacts));
			var home = work with { Account = new Choice (Field.Accounts, "Home"), People = new SearchRefinement.People (contacts, local, null) };
			var envelope = new Envelope ();
			var headers = new HeaderSet ([.. ImapSortCache.ImportanceHeaders, "List-Id"]);
			var summary = new MessageSummary (0) { Envelope = envelope, Headers = new HeaderList (), Flags = MessageFlags.Flagged };

			envelope.From.Add (new MailboxAddress ("Display @ example.org", "Person@Example.NET"));
			envelope.To.Add (new MailboxAddress ("Me", "ALIAS@example.org"));
			envelope.Cc.Add (new MailboxAddress ("Me again", "alias@example.org"));
			envelope.Bcc.Add (new MailboxAddress ("Someone else", "other@example.org"));

			var first = SearchRefinement.FromSummary (work, summary, false, true, headers);
			var second = SearchRefinement.FromSummary (home, summary, null, false, new HeaderSet ());
			var result = SearchRefinement.Apply ([first, second], [new Choice (Field.Contacts, "In contacts")], true, default);
			var counts = result.Groups.Values.SelectMany (group => group).ToDictionary ();

			Assert.That (result.Positions, Is.EqualTo (new[] { 0 }));
			Assert.That (counts[new Choice (Field.Domains, "example.net")], Is.EqualTo (1));
			Assert.That (counts[new Choice (Field.Recipients, "alias@example.org")], Is.EqualTo (1));
			Assert.That (counts[new Choice (Field.Recipients, "other@example.org")], Is.EqualTo (1));
			Assert.That (counts[new Choice (Field.AddressedTo, "Me and others")], Is.EqualTo (1));
			Assert.That (counts[new Choice (Field.AddressedTo, "CC'd me")], Is.EqualTo (1));
			Assert.That (counts[new Choice (Field.AddressedTo, "Sent by me")], Is.Zero);
			Assert.That (counts[new Choice (Field.Status, "Flagged")], Is.EqualTo (1));
			Assert.That (counts[new Choice (Field.Status, "Unread")], Is.EqualTo (1));
			Assert.That (counts[new Choice (Field.Status, "Unanswered")], Is.EqualTo (1));
			Assert.That (counts[new Choice (Field.Importance, "Normal")], Is.EqualTo (1));
			Assert.That (counts[new Choice (Field.Lists, "Not a mailing list")], Is.EqualTo (1));
			Assert.That (second.ListId, Is.Null);
			Assert.That (second.Answered, Is.Null);
			Assert.That (second.Flagged, Is.True);
			Assert.That (second.Importance, Is.Null);
			Assert.That (second.Protection, Is.Null);
			Assert.That (SearchRefinement.Apply ([first, second], [new Choice (Field.Lists, "Not cached")], false, default).Positions,
				Is.EqualTo (new[] { 1 }));
		}

		[Test]
		public void RefinementDrillsIntoDistinctAttachmentCategoriesAndKeepsSelectedZeroCounts ()
		{
			var source = new SearchRefinement.Source (new Choice (Field.Accounts, "Work"), new Choice (Field.Folders, "Inbox"));
			var documents = new Choice (Field.Categories, "Documents");
			var pdf = new Choice (Field.Attachments, "PDF");
			var alice = new Choice (Field.Senders, "Alice");
			SearchRefinement.Row[] rows = [
				new SearchRefinement.Row (source, "Alice", ["DOCX", "ODT", "JPG"]),
				new SearchRefinement.Row (source, "Bob", ["PDF", "PNG"]),
				new SearchRefinement.Row (source, "Alice", ["ZIP"])
			];
			var all = SearchRefinement.Apply (rows, [], true, default);
			var group = SearchRefinement.Apply (rows, [documents], true, default);
			var empty = SearchRefinement.Apply (rows, [documents, pdf, alice], true, default);

			Assert.That (all.Groups[Field.Categories].ToDictionary ()[documents], Is.EqualTo (2));
			Assert.That (group.Positions, Is.EqualTo (new[] { 0, 1 }));
			Assert.That (group.Groups[Field.Attachments].Select (pair => pair.Key.Label), Is.EquivalentTo (new[] { "DOCX", "ODT", "PDF" }));
			Assert.That (empty.Positions, Is.Empty);
			Assert.That (empty.Groups[Field.Attachments].First (), Is.EqualTo (KeyValuePair.Create (pdf, 0)));
			Assert.That (SearchRefinement.CanNarrow (empty.Groups[Field.Attachments], 0, [pdf]), Is.True);
			Assert.That (SearchRefinement.CanNarrow (all.Groups[Field.Accounts], 3, []), Is.False);
			Assert.That (SearchRefinement.CanNarrow (all.Groups[Field.Categories], 3, []), Is.True);
		}

		[Test]
		public void RefinementSizeRangesAreDisjointAndOrderedAtEachBoundary ()
		{
			var source = new SearchRefinement.Source (new Choice (Field.Accounts, "Work"), new Choice (Field.Folders, "Inbox"));
			long?[] sizes = [null, 0, 102399, 102400, 1048575, 1048576, 5242879, 5242880, 10485759, 10485760];
			var rows = sizes.Select (size => new SearchRefinement.Row (source, "Alice", [], Size: size)).ToArray ();
			var groups = SearchRefinement.Apply (rows, [], true, default).Groups[Field.Size];

			Assert.That (groups.Select (pair => pair.Value), Is.EqualTo (new[] { 2, 2, 2, 2, 1, 1 }));
			Assert.That (SearchRefinement.Apply (rows, [groups[1].Key, groups[4].Key], false, default).Positions, Is.EqualTo (new[] { 3, 4, 9 }));
		}

		[TestCase ("has:attachment", new uint[] { 1 })]
		[TestCase ("-has:attachment", new uint[] { 2 })]
		[TestCase ("subject:known OR has:attachment", new uint[] { 2, 1 })]
		[TestCase ("filename:\"annual report\"", new uint[] { 1 }, false, "Annual Report.PDF")]
		[TestCase ("""regex:(filename:"^annual.*\.pdf$" ext:^pdf$)""", new uint[] { 1 }, false, "Annual Report.PDF")]
		[TestCase ("regex:(mimetype:^image/)", new uint[] { 2 })]
		[TestCase ("ext:(pdf OR docx)", new uint[] { 1 }, false, "Annual Report.PDF")]
		[TestCase ("-filename:*.pdf", new uint[] { 2 })]
		[TestCase ("mimetype:image/*", new uint[] { 2 })]
		[TestCase ("is:signed", new uint[] { 1 }, true)]
		[TestCase ("is:encrypted", new uint[] { 2 }, true)]
		[TestCase ("-is:signed", new uint[] { 2 }, true)]
		[TestCase ("-is:encrypted", new uint[] { 1 }, true)]
		[TestCase ("has:attachment -mimetype:image/png", new uint[] { 1 })]
		[TestCase ("subject:known OR ext:pdf", new uint[] { 2, 1 }, false, "Annual Report.PDF")]
		[TestCase ("-(-subject:known -filename:*.pdf)", new uint[] { 2, 1 }, false, "Annual Report.PDF")]
		public async Task AttachmentSearchUsesStructureNotBodiesAndOmitsVanishedUids (string text, uint[] expected, bool protectedMail = false,
			string? expectedName = null)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var wire = new List<string> ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, attachmentSearch: true, protectedMail: protectedMail);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "search", true);
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var folder = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);
				UniqueId[] ids = [new UniqueId (17, 3), new UniqueId (17, 2), new UniqueId (17, 1)];
				await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], ids.Length, stop.Token);
				var snapshot = cache.CreateQuerySnapshot (key, 17, ids);
				var plan = MailSearchPlan.Parse (text, SearchSyntax.Gmail);
				var criteria = new ImapSearchCriteria (plan.WithAttachments, plan.WithoutAttachments);
				int before = wire.Count;

				Assert.That (criteria.Candidates, Is.SameAs (SearchQuery.All));
				var cached = new List<Guid> ();
				criteria.ScanCache (cache, key, (_, matches) => cached.AddRange (matches), stop.Token);
				Assert.That (cached.Select (id => cache.GetCachedMembership (id)!.Uid), Is.EqualTo (expected.Where (uid => uid == 2)));
				var reported = new List<Guid> ();
				CachedSearchProgress? coverage = null;
				bool partial = criteria.SearchCached (cache, key, ids.Length, (progress, keys) => {
					coverage = progress;
					reported.AddRange (keys);
				}, stop.Token);
				var subject = SearchQuery.SubjectContains ("known");
				var indexed = new ImapSearchCriteria (subject, subject);

				Assert.That (reported, Is.EquivalentTo (cached));
				Assert.That (partial, Is.False, "Missing BODYSTRUCTURE is not a definite nonmatch.");
				Assert.That (coverage, Is.EqualTo (new CachedSearchProgress (3, 2)));
				reported.Clear ();
				Assert.That (indexed.SearchCached (cache, key, ids.Length, (_, keys) => reported.AddRange (keys), stop.Token), Is.True);
				Assert.That (reported.Select (id => cache.GetCachedMembership (id)!.Uid), Is.EqualTo (new uint[] { 2 }));
				Assert.That (indexed.SearchCached (cache, key, null, (_, _) => { }, stop.Token), Is.False);
				Assert.That (indexed.SearchCached (cache, key, ids.Length + 1, (_, _) => { }, stop.Token), Is.False);
				Assert.Throws<OperationCanceledException> (() => indexed.SearchCached (cache, key, ids.Length, (_, _) => { }, new CancellationToken (true)));
				var source = new SearchRefinement.Source (new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Work"),
					new SearchRefinement.Choice (SearchRefinement.Field.Folders, "Inbox"));
				var details = SearchRefinement.ReadSnapshot (cache, snapshot, source, stop.Token);

				Assert.That (details[0].Types, Is.EqualTo (new[] { "Not cached" }));
				Assert.That (details[1].Types, Is.Not.EqualTo (new[] { "Not cached" }));
				Assert.That (details[2].Types, Is.EqualTo (new[] { "Not cached" }));
				Assert.That (wire.Count, Is.EqualTo (before));

				var attachments = ImapAttachmentMatches.Create (plan);
				var matches = await criteria.RefineAsync (folder, 17, ids,
					(start, count) => snapshot.GetCachedPage (cache, start, count, stop.Token), () => Task.CompletedTask, stop.Token, attachments);

				var rows = snapshot.GetCachedPage (cache, 0, ids.Length, stop.Token).Rows;

				Assert.That (matches.Select (uid => uid.Id), Is.EqualTo (expected));
				Assert.That (attachments?.Find (rows.Single (r => r.Summary.UniqueId.Id == 1).Summary), Is.EqualTo (expectedName));
				Assert.That (attachments?.Find (rows.Single (r => r.Summary.UniqueId.Id == 2).Summary), Is.Null);
				if (text == "has:attachment")
					Assert.That (attachments?.FetchedTypes (new UniqueId (17, 1)), Is.EqualTo (new[] { "PDF" }));
				if (text == "is:signed")
					Assert.That (attachments?.FetchedProtection (new UniqueId (17, 1)), Is.EqualTo ("signed"));

				var fetch = wire.Skip (before).Where (s => s.StartsWith ("UID FETCH ")).Single ();
				Assert.That (fetch, Does.Contain ("BODYSTRUCTURE").And.Not.Contain ("BODY["));
				Assert.That (fetch.Split (' ')[2].Split (','), Is.EquivalentTo (new[] { "1", "3" }), "The cached structure must not be fetched again.");
				if (text.Contains ("-subject:known"))
					Assert.That (wire.Skip (before), Does.Contain ("UID SEARCH NOT SUBJECT known"));
				else if (text.Contains ("subject:known"))
					Assert.That (wire.Skip (before), Does.Contain ("UID SEARCH SUBJECT known"));

				if (text.Contains ("subject:known")) {
					before = wire.Count;
					criteria = criteria.WithCachedText (cache, key, 17, stop.Token);
					matches = await criteria.RefineAsync (folder, 17, ids,
						(start, count) => snapshot.GetCachedPage (cache, start, count, stop.Token), () => Task.CompletedTask, stop.Token);

					Assert.That (matches.Select (uid => uid.Id), Is.EqualTo (expected));
					Assert.That (wire.Skip (before), Has.None.Contains ("SUBJECT"));
				}
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Identifier searches use the base summary. Sender and Reply-To require explicit header results.
		/// </summary>
		[TestCase ("-sender:relay -replyto:support", 3, true)]
		[TestCase ("-header:Sender:relay -header:Reply-To:support", 3, true)]
		[TestCase ("header:x-mailer:thunder", 2, true)]
		[TestCase ("-references:root@example.org", 1, false)]
		[TestCase ("references:first@example.org", 3, false)]
		[TestCase ("messageid:root@example.org", 1, false)]
		[TestCase ("regex:(messageid:^root@)", 1, false)]
		[TestCase ("regex:(sender:^relay@)", 1, true)]
		[TestCase ("sender:*@example.org", 1, true)]
		[TestCase ("regex:(replyto:^support@ header:X-Mailer:^Thunder)", 2, true)]
		public async Task CachedHeaderSearchDistinguishesMissingHeadersFromUnfetchedHeaders (string text, int expected, bool needsHeaders)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, movingToTrash: true, messageIds: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "search", true);
				var query = FolderQuery.Parse (text, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
				var criteria = query.Criteria (false);
				var matches = new List<Guid> ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var page = await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);
				var ids = page.Select (row => row.UniqueId).ToArray ();

				if (needsHeaders) {
					Assert.That (criteria.SearchCached (cache, key, ids.Length, (_, keys) => matches.AddRange (keys), stop.Token), Is.False);
					Assert.That (matches, Is.Empty);

					cache.SetSummaryPolicy (key, new OfflineImapSummaryPolicy (headers: new HeaderSet (["Sender", "Reply-To", "X-Mailer"])));
					await cache.RefreshCachedPageExtrasAsync (client, key, ids, stop.Token);
				}
				var folder = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);
				var online = criteria.WithCachedText (cache, key, 17, stop.Token);
				var confirmed = await online.RefineAsync (folder, 17, ids, (_, _) => throw new AssertionException ("Unexpected metadata lookup."),
					() => Task.CompletedTask, stop.Token);

				Assert.That (confirmed.Single ().Id, Is.EqualTo (expected));
				await client.DisconnectAsync (true, stop.Token);
				Assert.That (criteria.SearchCached (cache, key, ids.Length, (_, keys) => matches.AddRange (keys), stop.Token), Is.True);
				Assert.That (cache.GetCachedMembership (matches.Single ())!.Uid, Is.EqualTo (expected));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Live and cached searches expand the same header links, without treating missing evidence as a negative match.
		/// </summary>
		[TestCase ("thread:(messageid:root@example.org) thread:(subject:reply)", new uint[] { 2, 1 })]
		[TestCase ("thread:(messageid:root@example.org) subject:reply", new uint[] { 2 })]
		[TestCase ("-thread:(subject:reply)", new uint[] { 3 })]
		[TestCase ("thread:(is:read) OR subject:test3", new uint[] { 3, 2, 1 }, "UID SEARCH SEEN")]
		[TestCase ("thread:(is:draft)", new uint[] { 3 }, "UID SEARCH DRAFT")]
		[TestCase ("thread:(is:forwarded)", new uint[] { 2, 1 }, "UID SEARCH KEYWORD $Forwarded")]
		public async Task ThreadSearchNeedsCompleteConversationEvidence (string text, uint[] expected, string? search = null)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, messageIds: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "search", true);
				var query = FolderQuery.Parse (text, MailSortField.Index, true, FolderFilter.All, SearchSyntax.Gmail, true);
				var criteria = query.Criteria (false);
				var summaries = new List<MessageSummary> ();
				var ids = new[] { new UniqueId (17, 1), new UniqueId (17, 2), new UniqueId (17, 3) };

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var selected = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);

				Assert.That (await ImapInbox.TryAppendThreadPageAsync (cache, client, key, 17, ids, summaries, stop.Token), Is.True);

				var before = wire.Count;
				var index = new MailThreadIndex<UniqueId> (ids, ConversationLayout.Threads (summaries, stop.Token), stop.Token);
				var threads = new Dictionary<MailSearchPlan.ThreadQuery, HashSet<UniqueId>> ();

				Assert.That (await ImapInbox.TryAppendThreadPageAsync (cache, client, key, 17, ids, [], stop.Token), Is.True);

				foreach (var (group, inner) in criteria.ThreadFilters!) {
					var filter = inner.WithCachedText (cache, key, 17, stop.Token);
					var hits = await filter.SearchMembersAsync (selected, 17, ids, _ => throw new AssertionException ("Unexpected metadata lookup."),
						() => Task.CompletedTask, stop.Token, null);

					threads.Add (group, index.Expand (hits, stop.Token));
				}

				var live = criteria.WithCachedText (cache, key, 17, stop.Token);
				var confirmed = await live.RefineAsync (selected, 17, ids.Reverse ().ToArray (), (_, _) => throw new AssertionException ("Unexpected metadata lookup."),
					() => Task.CompletedTask, stop.Token, threads: threads);

				Assert.That (confirmed.Select (uid => uid.Id), Is.EqualTo (expected));
				Assert.That (wire.Skip (before), Is.EqualTo (search == null ? Array.Empty<string> () : new[] { search }));

				var folder = cache.GetFolders ().Single (f => f.Key == key);
				var map = new MailboxPositions (directory.FullName, key, 17, 3, 4);
				var preview = new List<Guid> ();

				Assert.That (ImapInbox.SearchCachedSnapshot (directory.FullName, cache, folder, criteria, MailSortField.Index, true,
					(_, keys) => preview.AddRange (keys), () => { }, stop.Token), Is.Null);
				Assert.That (preview, Is.Empty);

				map.SaveSnapshot ([1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0]);
				map.SaveSeedProgress (3);

				var cached = ImapInbox.SearchCachedSnapshot (directory.FullName, cache, folder, criteria, MailSortField.Index, true,
					(_, _) => { }, () => Assert.Fail ("Expected complete thread metadata."), stop.Token);
				var unknown = FolderQuery.Parse ("NOT thread:(body:missing)", MailSortField.Index, true, FolderFilter.All, SearchSyntax.Outlook, true);

				Assert.That (cached?.Uids.Select (uid => uid.Id), Is.EqualTo (expected));
				Assert.That (unknown.Criteria (false).SearchCached (cache, key, 3, (_, keys) => preview.AddRange (keys), stop.Token), Is.False);
				Assert.That (preview, Is.Empty);

				var conditions = new MailSearchPlan.ConversationFilter (unknown.Plan!, FolderFilter.Unread);
				var filters = conditions.Conditions.Select (condition => unknown.ForThread (condition).Criteria (false));

				Assert.That (ImapSearchCriteria.CachedConditions (cache, key, 3, filters, stop.Token), Is.Null,
					"Unknown evidence in one folder must not satisfy a negated group in another.");
			} finally {
				await peer;
				MailboxPositions.ReleasePool (directory.FullName);
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Checks when a single-folder search can replace IMAP SEARCH and SORT with a cached UID snapshot.
		/// </summary>
		[Test]
		public async Task CachedSearchRequiresAnExactInventoryAndCompleteSortKeys ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, attachmentSearch: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "search", true);

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var selected = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);

				await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);

				var folder = cache.GetFolders ().Single (f => f.Key == key);
				var map = new MailboxPositions (directory.FullName, key, 17, 3, 4);
				var term = SearchQuery.SubjectContains ("test");
				var criteria = new ImapSearchCriteria (term, term);
				var preview = new List<Guid> ();
				int before = wire.Count;
				bool fallback = false;

				var partial = ImapInbox.SearchCachedSnapshot (directory.FullName, cache, folder, criteria, MailSortField.Index, true,
					(_, keys) => preview.AddRange (keys), () => fallback = true, stop.Token);

				Assert.That (partial, Is.Null);
				Assert.That (fallback, Is.True);
				Assert.That (preview, Has.Count.EqualTo (2));

				var source = new SearchRefinement.Source (new Choice (Field.Accounts, "Work"), new Choice (Field.Folders, "Inbox"));
				var first = SearchRefinement.ReadMemberships (cache, key, source, [preview[0]], null, stop.Token);
				var selectedType = new Choice (Field.Attachments, "Not cached");
				var uid = cache.GetCachedMembership (preview[0])!.Uid;
				var ordered = cache.CreateQuerySnapshot (key, 17, [new UniqueId (17, 2), new UniqueId (17, uid)]);
				var second = ordered.GetCachedPage (cache, 0, 1, stop.Token).Rows.Single ().Summary.Key;
				var extended = SearchRefinement.ReadMemberships (cache, key, source, [preview[0], second], first, stop.Token);
				var sorted = SearchRefinement.ReadSnapshot (cache, ordered, source, stop.Token);

				Assert.That (extended[0], Is.SameAs (first[0]));
				Assert.That (SearchRefinement.Apply (extended, [selectedType], true, stop.Token).Positions, Is.EqualTo (new[] { 0 }));
				Assert.That (SearchRefinement.Apply (sorted, [selectedType], true, stop.Token).Positions, Is.EqualTo (new[] { 1 }));
				Assert.Throws<OperationCanceledException> (() => SearchRefinement.ReadMemberships (cache, key, source,
					[preview[0], second], first, new CancellationToken (true)));
				Assert.Throws<InvalidOperationException> (() => SearchRefinement.ReadMemberships (cache, key, source,
					[preview[0], Guid.NewGuid ()], first, stop.Token));
				Assert.That (wire.Count, Is.EqualTo (before));

				map.SaveSnapshot ([1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0]);
				map.SaveSeedProgress (3);

				var result = ImapInbox.SearchCachedSnapshot (directory.FullName, cache, folder, criteria, MailSortField.Index, true,
					(_, _) => { }, () => Assert.Fail ("Expected a seeded inventory."), stop.Token);

				Assert.That (result, Is.Not.Null);
				var verified = result!.Value;
				Assert.That (verified.Window.MatchesWindow (selected), Is.True);
				Assert.That (new MailboxPositions (directory.FullName, key, 17, 3, 5).MatchesWindow (selected), Is.False);
				Assert.That (verified.Uids.Select (uid => (uid.Validity, uid.Id)), Is.EqualTo (new[] { (17u, 3u), (17u, 1u) }));
				Assert.That (verified.Snapshot.GetCachedPage (cache, 1, 1, stop.Token).Rows.Single ().Summary.UniqueId.Id, Is.EqualTo (1));

				var query = FolderQuery.Parse ("subject:known -ext:pdf", MailSortField.Index, true, FolderFilter.All, SearchSyntax.Gmail, true);
				var confirmed = ImapInbox.SearchCachedSnapshot (directory.FullName, cache, folder, query.Criteria (true), MailSortField.Index, true,
					(_, _) => { }, () => Assert.Fail ("The subject rules out all messages with missing structure."), stop.Token);
				Assert.That (confirmed?.Uids.Select (uid => uid.Id), Is.EqualTo (new uint[] { 2 }));

				var ties = ImapInbox.SearchCachedSnapshot (directory.FullName, cache, folder, criteria, MailSortField.Subject, true,
					(_, _) => { }, () => Assert.Fail (), stop.Token);
				Assert.That (ties?.Uids.Select (uid => uid.Id), Is.EqualTo (new uint[] { 1, 3 }));
				Assert.That (ImapInbox.SearchCachedSnapshot (directory.FullName, cache, folder, criteria, MailSortField.Date, true,
					(_, _) => { }, () => Assert.Fail (), stop.Token), Is.Null, "INTERNALDATE was not fetched.");

				var missing = SearchQuery.SubjectContains ("absent");
				CachedSearchProgress? coverage = null;
				var empty = ImapInbox.SearchCachedSnapshot (directory.FullName, cache, folder, new ImapSearchCriteria (missing, missing),
					MailSortField.Date, true, (progress, _) => coverage = progress, () => Assert.Fail (), stop.Token);
				Assert.That (empty?.Snapshot.Count, Is.Zero);
				Assert.That (coverage, Is.EqualTo (new CachedSearchProgress (3, 0)));

				var body = SearchQuery.BodyContains ("absent");
				fallback = false;
				var unknown = ImapInbox.SearchCachedSnapshot (directory.FullName, cache, folder, new ImapSearchCriteria (body, body),
					MailSortField.Index, true, (progress, _) => {
						Assert.That (fallback, Is.True);
						coverage = progress;
					}, () => fallback = true, stop.Token);

				Assert.That (unknown, Is.Null, "Uncached bodies cannot establish an empty result.");
				Assert.That (coverage, Is.EqualTo (new CachedSearchProgress (3, 3)));
				Assert.That (fallback, Is.True);

				var mixed = term.Or (body);
				var known = new List<Guid> ();

				Assert.That (new ImapSearchCriteria (mixed, mixed).SearchCached (cache, key, 3, (progress, keys) => {
					coverage = progress;
					known.AddRange (keys);
				}, stop.Token), Is.False);
				Assert.That (known, Is.EquivalentTo (preview));
				Assert.That (coverage, Is.EqualTo (new CachedSearchProgress (3, 1)), "Only messages not already matched by subject need body text.");
				Assert.That (wire.Count, Is.EqualTo (before));
			} finally {
				await peer;
				MailboxPositions.ReleasePool (directory.FullName);
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A new arrival may need an envelope but missing bodies never trigger a fetch or prove a negative.
		/// </summary>
		[TestCase ("""regex:(body:"^invo\w+$")""", false, new int[] { 1 }, new int[] { 4 })]
		[TestCase ("""NOT regex:(body:"^invo\w+$")""", false, new int[] { 2 }, new int[] { 4 })]
		[TestCase ("""regex:(subject:^arrival$ OR body:"^invo\w+$")""", true, new int[] { 4, 1 }, new int[] { 2 })]
		[TestCase ("NOT body:(invoice NEAR/2 total)", false, new int[] { 2, 1 }, new int[] { 4 })]
		[TestCase ("NOT body:*voice", false, new int[] { 2 }, new int[] { 4 })]
		[TestCase ("subject:arriv* OR body:*voi*", true, new int[] { 4, 1 }, new int[] { 2 })]
		public async Task LivePatternSearchOnlyFetchesMissingMetadata (string text, bool missingSecond, int[] expected, int[] pending)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, textSearch: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "search", true);

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var page = await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);

				foreach (var row in page.Where (row => row.UniqueId.Id == 1 || (!missingSecond && row.UniqueId.Id == 2)))
					await cache.DownloadMessageAsync (client, row.Key, stop.Token);

				var folder = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);
				var query = FolderQuery.Parse (text, MailSortField.Index, true, FolderFilter.All, SearchSyntax.Gmail, true);
				var criteria = query.Criteria (false).WithCachedText (cache, key, 17, stop.Token);
				var ids = (await folder.SortAsync (criteria.Candidates, [OrderBy.ReverseIndex], stop.Token)).ToArray ();
				var snapshot = cache.CreateQuerySnapshot (key, 17, ids);
				var unknown = new List<UniqueId> ();
				int before = wire.Count;
				var hits = await criteria.RefineAsync (folder, 17, ids, (start, count) => snapshot.GetCachedPage (cache, start, count, stop.Token),
					() => Task.CompletedTask, stop.Token, unknown: unknown.Add);

				Assert.That (hits.Select (uid => uid.Id), Is.EqualTo (expected));
				Assert.That (unknown.Select (uid => uid.Id), Is.EqualTo (pending));
				if (expected.Contains (4))
					Assert.That (wire.Skip (before).Single (), Does.StartWith ("UID FETCH 4 ").And.Contain ("ENVELOPE").And.Not.Contain ("BODY"));
				else
					Assert.That (wire.Count, Is.EqualTo (before));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[TestCase ("""NOT regex:(body:"invoice\s+total")""")]
		[TestCase ("NOT body:(invoice ADJ/0 total)")]
		public async Task SearchExcerptsUseOnlyCachedOriginalsAndTextSections (string text)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);

			listener.Start ();
			var wire = new List<string> ();
			var idling = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, excerpts: true, idle: true, stalled: idling);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "search", true);

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var folder = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var page = await cache.RefreshFirstPageAsync (client, folder, [OrderBy.Index], 3, stop.Token);
				var original = page.Single (row => row.UniqueId.Id == 1).Key;
				var partial = page.Single (row => row.UniqueId.Id == 2);
				var missing = page.Single (row => row.UniqueId.Id == 3).Key;

				await cache.DownloadMessageAsync (client, original, stop.Token);

				using var sync = CancellationTokenSource.CreateLinkedTokenSource (stop.Token);
				var connected = new TaskCompletionSource<ImapClient> (TaskCreationOptions.RunContinuationsAsynchronously);
				var worker = cache.RunAsync (new OfflineImapSyncOptions (_ => connected.Task), sync.Token);

				try {
					var download = cache.GetBodyPartAsync (partial.Key, partial.Body!, stop.Token);

					connected.SetResult (client);
					await await Task.WhenAny (download, worker);
					using var section = await download;

					// The worker refreshes folders after the download. Let the peer finish replying before cancellation.
					await await Task.WhenAny (idling.Task, worker, peer).WaitAsync (stop.Token);
					Assert.That (section, Is.TypeOf<TextPart> ());
					Assert.That (((TextPart) section).Text, Does.Contain ("Invoice"));
				} finally {
					sync.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}

				// With the worker stopped, no missing content can be downloaded.
				Assert.That (cache.GetCachedMembership (partial.Key)?.BodyStructure, Is.Not.Null);
				var before = wire.Count;
				var criteria = FolderQuery.Parse (text, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true).Criteria (false);
				var hits = new List<Guid> ();
				CachedSearchProgress coverage = default;
				var complete = criteria.SearchCached (cache, folder, 3, (progress, keys) => {
					coverage = progress;
					hits.AddRange (keys);
				}, stop.Token);

				Assert.That (complete, Is.False);
				Assert.That (coverage.Unknown, Is.EqualTo (1));
				Assert.That (hits, Is.EqualTo (new[] { partial.Key }));
				Assert.That (wire.Count, Is.EqualTo (before));

				var highlights = new MailSearchHighlights (MailSearchPlan.Parse ("body:invoice", SearchSyntax.Outlook));
				var hidden = new MailSearchHighlights (MailSearchPlan.Parse ("body:hidden", SearchSyntax.Outlook));
				var excerpt = await ImapInbox.CachedExcerptAsync (cache, original, highlights, stop.Token);

				Assert.That (excerpt, Does.StartWith ("\u2026").And.Contain ("Invoice total").And.EndWith ("\u2026"));
				Assert.That (await ImapInbox.CachedExcerptAsync (cache, original, hidden, stop.Token), Is.Null);
				Assert.That (await ImapInbox.CachedExcerptAsync (cache, partial.Key, highlights, stop.Token), Is.EqualTo ("Invoice & receipt"));
				Assert.That (await ImapInbox.CachedExcerptAsync (cache, partial.Key, hidden, stop.Token), Is.Null);
				Assert.That (await ImapInbox.CachedExcerptAsync (cache, missing, highlights, stop.Token), Is.Null);
				Assert.Throws<FileNotFoundException> (() => cache.OpenContent (partial.Key));
				Assert.That (cache.GetCachedMembership (original)!.PreviewText, Is.Null);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A foreground preview fetch and an opened message feed the same cache-only worker.
		/// The preview can supply search excerpts even though the original MIME section is absent.
		/// </summary>
		[Test]
		public async Task IndexerReusesCompletePreviewAfterForegroundLeaseEnds ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var indexing = CancellationTokenSource.CreateLinkedTokenSource (stop.Token);
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, excerpts: true);
			var worker = ImapCacheLease.RunIndexerAsync (directory.FullName, "search", indexing.Token);

			try {
				using var client = new ImapClient ();
				var policy = new OfflineImapSummaryPolicy ();
				Guid key;

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);

				using (var lease = ImapCacheLease.Acquire (directory.FullName, "search", policy, true)) {
					var cache = lease.Account;

					await cache.DiscoverFoldersAsync (client, stop.Token);

					var folder = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
					var page = await cache.RefreshFirstPageAsync (client, folder, [OrderBy.Index], 3, stop.Token);
					var preview = page.Single (row => row.UniqueId.Id == 2);

					key = preview.Key;
					await cache.DownloadMessageAsync (client, page[0].Key, stop.Token);
					cache.SetSummaryPolicy (folder, OfflineImapSummaryPolicy.Reader);
					await cache.RefreshCachedPageExtrasAsync (client, folder, [preview.UniqueId], stop.Token);
				}

				using var db = new SqliteConnection ($"Data Source={Path.Combine (directory.FullName, "account.db")};Pooling=False");
				using var command = db.CreateCommand ();

				db.Open ();
				command.CommandText = "SELECT COUNT(*) FROM content_trigrams";
				while ((long) command.ExecuteScalar ()! < 2) {
					if (worker.IsCompleted)
						await worker;
					await Task.Delay (30, stop.Token);
				}

				using var reader = ImapCacheLease.Acquire (directory.FullName, "search", policy, false);
				var highlights = new MailSearchHighlights (MailSearchPlan.Parse ("body:invoice", SearchSyntax.Outlook));

				Assert.That (await ImapInbox.CachedExcerptAsync (reader.Account, key, highlights, stop.Token), Is.EqualTo ("Invoice & receipt"));
				Assert.That (wire.Where (line => line.StartsWith ("UID FETCH 2 ")), Is.EqualTo (new[] {
					"UID FETCH 2 (UID BODYSTRUCTURE)", "UID FETCH 2 (BODY.PEEK[TEXT]<0.16384>)"
				}));
			} finally {
				indexing.Cancel ();
				try {
					await worker;
				} catch (OperationCanceledException) when (indexing.IsCancellationRequested) {
				} finally {
					await peer;
					directory.Delete (true);
				}
			}
		}

		[TestCase ("body:invoice", "BODY invoice", new uint[] { 4, 1 })]
		[TestCase ("-body:invoice", "NOT BODY invoice", new uint[] { 2 })]
		[TestCase ("invoice", "BODY invoice", new uint[] { 4, 1 })]
		[TestCase ("body:invoice", "BODY invoice", new uint[] { 4, 1 }, true)]
		[TestCase ("body:invoice", "BODY invoice", new uint[] { 4, 2, 1 }, false, true)]
		[TestCase ("subject:test OR body:invoice", "BODY invoice", new uint[] { 4, 2, 1 }, false, true)]
		public async Task TextCompletionSearchesOnlyUndecidedLiveUids (string text, string remoteTerm, uint[] expected, bool hideDeleted = false, bool missingBody = false)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, textSearch: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "search", true);

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var page = await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);

				foreach (var row in page) {
					if (!missingBody || row.UniqueId.Id != 2)
						await cache.DownloadMessageAsync (client, row.Key, stop.Token);
				}

				var folder = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);
				var query = FolderQuery.Parse (text, MailSortField.Index, true, FolderFilter.All, SearchSyntax.Outlook, true);
				var criteria = query.Criteria (hideDeleted).WithCachedText (cache, key, 17, stop.Token);
				int before = wire.Count;

				// UID 3 was a local hit but is gone. UID 4 arrived after the cached snapshot.
				var ids = (await folder.SortAsync (criteria.Candidates, [OrderBy.ReverseIndex], stop.Token)).ToArray ();
				var result = await criteria.RefineAsync (folder, 17, ids, (_, _) => throw new AssertionException ("Unexpected metadata lookup."),
					() => Task.CompletedTask, stop.Token);

				Assert.That (result.Select (uid => uid.Id), Is.EqualTo (expected));
				Assert.That (wire.Skip (before), Has.Count.EqualTo (2));
				Assert.That (wire[before], Is.EqualTo (hideDeleted ? "UID SEARCH UNDELETED" : "UID SEARCH ALL"));
				bool undecided = missingBody && text == "body:invoice";
				var scope = undecided ? "2,4" : "4";

				Assert.That (wire[before + 1], Does.StartWith ($"UID SEARCH UID {scope} ").And.Contain (remoteTerm));

				before = wire.Count;
				var decided = ids.Where (uid => uid.Id < 4 && (!undecided || uid.Id != 2)).ToArray ();
				var known = await criteria.RefineAsync (folder, 17, decided,
					(_, _) => throw new AssertionException ("Unexpected metadata lookup."), () => Task.CompletedTask, stop.Token);

				Assert.That (known.Select (uid => uid.Id), Is.EqualTo (expected.Where (uid => uid != 4 && (!undecided || uid != 2))));
				Assert.That (wire.Count, Is.EqualTo (before), "No text confirmation is needed when all live UIDs are decided.");

				Assert.ThrowsAsync<InvalidOperationException> (async () => await criteria.RefineAsync (folder, 18, ids,
					(_, _) => throw new AssertionException ("Unexpected metadata lookup."), () => Task.CompletedTask, stop.Token));
				Assert.That (wire.Count, Is.EqualTo (before));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[Test]
		public async Task SparseTextCompletionBatchesRangesAndServicesTheReader ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, textSearch: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "search", true);

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);
				var folder = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);
				var subject = SearchQuery.SubjectContains ("test");
				var criteria = new ImapSearchCriteria (subject, subject).WithCachedText (cache, key, 17, stop.Token);
				var unknown = Enumerable.Range (2, 150).Select (i => new UniqueId (17, (uint) i * 2)).ToArray ();
				UniqueId[] candidates = [.. unknown.Reverse (), new UniqueId (17, 1)];
				var serviced = new List<int> ();
				var progress = new List<(int, int)> ();
				int before = wire.Count;

				var result = await criteria.RefineAsync (folder, 17, candidates, (_, _) => throw new AssertionException ("Unexpected metadata lookup."), () => {
					serviced.Add (wire.Count - before);
					return Task.CompletedTask;
				}, stop.Token, progress: (completed, total) => progress.Add ((completed, total)));

				Assert.That (result.Select (uid => uid.Id), Is.EqualTo (new uint[] { 4, 1 }));
				Assert.That (wire.Skip (before), Has.Count.EqualTo (2));
				Assert.That (progress, Is.EqualTo (new[] { (0, 150), (128, 150), (150, 150) }));
				Assert.That (serviced, Does.Contain (1), "The reader must get a turn between IMAP commands.");
				var searched = new List<UniqueId> ();

				foreach (var command in wire.Skip (before)) {
					Assert.That (command, Does.StartWith ("UID SEARCH UID ").And.EndWith (" SUBJECT test"));
					Assert.That (UniqueIdSet.TryParse (command.Split (' ')[3], out var batch), Is.True);
					searched.AddRange (batch);
				}

				Assert.That (searched, Is.EqualTo (unknown));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A new account can have gaps throughout the live UID inventory but only a few cached decisions.
		/// The server disagrees about UIDs 1 and 2; only its match for undecided UID 4 should count.
		/// </summary>
		[Test]
		public async Task MostlyUncachedSparseFolderUsesOneTextSearchAndPreservesLocalDecisions ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, textSearch: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "search", true);

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var page = await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);

				foreach (var row in page)
					await cache.DownloadMessageAsync (client, row.Key, stop.Token);

				var folder = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);
				var term = SearchQuery.BodyContains ("invoice");
				var criteria = new ImapSearchCriteria (term, term).WithCachedText (cache, key, 17, stop.Token);
				var missing = Enumerable.Range (2, 214433).Select (i => new UniqueId (17, (uint) i * 2));
				UniqueId[] candidates = [.. missing.Reverse (), new UniqueId (17, 2), new UniqueId (17, 1)];
				var progress = new List<(int, int)> ();
				int before = wire.Count;

				var result = await criteria.RefineAsync (folder, 17, candidates, (_, _) => throw new AssertionException ("Unexpected metadata lookup."),
					() => Task.CompletedTask, stop.Token, progress: (completed, total) => progress.Add ((completed, total)));

				Assert.That (wire.Skip (before), Is.EqualTo (new[] { "UID SEARCH BODY invoice" }));
				Assert.That (result.Select (uid => uid.Id), Is.EqualTo (new uint[] { 4, 1 }));
				Assert.That (progress, Is.EqualTo (new[] { (0, 214433), (214433, 214433) }));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Checks the widened wire predicate, exact second-resolution result and cache-only preview without WITHIN.
		/// </summary>
		[TestCase ("older_than:1d", "BEFORE 3-Feb-2025", new uint[] { 1 })]
		[TestCase ("newer_than:1d", "SINCE 31-Jan-2025", new uint[] { 2, 1 })]
		[TestCase ("-older_than:1d", "NOT BEFORE 31-Jan-2025", new uint[] { 2 })]
		[TestCase ("older_than:1d OR subject:known", "OR BEFORE 3-Feb-2025 SUBJECT known", new uint[] { 2, 1 })]
		[TestCase ("older_than:1d OR subject:known", "ALL", new uint[] { 2, 1 }, true)]
		[TestCase ("newer_than:1d has:attachment", "SINCE 31-Jan-2025", new uint[] { 1 })]
		[TestCase ("-(older_than:1d has:attachment)", "ALL", new uint[] { 2 })]
		[TestCase ("newer_than:1d filename:*.pdf", "SINCE 31-Jan-2025", new uint[] { 1 })]
		public async Task AgeSearchRefinesMetadataWithoutWithin (string text, string coarse, uint[] expected, bool cachedText = false)
		{
			var directory = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N")));
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var wire = new List<string> ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, attachmentSearch: true, ageSearch: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "age", true);
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var folder = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);
				await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);
				var query = FolderQuery.Parse (text, MailSortField.Index, true, FolderFilter.All, SearchSyntax.Gmail, true);
				var criteria = query.Criteria (false, client.Capabilities);
				int before = wire.Count;

				var source = new SearchRefinement.Source (new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Work"),
					new SearchRefinement.Choice (SearchRefinement.Field.Folders, "Inbox"));
				var preview = cache.CreateQuerySnapshot (key, 17, [new UniqueId (17, 2), new UniqueId (17, 1)]);
				var details = SearchRefinement.ReadSnapshot (cache, preview, source, stop.Token);
				var received = new DateTimeOffset (2025, 2, 1, 0, 0, 1, TimeSpan.Zero);

				Assert.That (details[0].Received, Is.EqualTo (DateOnly.FromDateTime (received.LocalDateTime)));
				Assert.That (details[1].Received, Is.Null);
				Assert.That (criteria.AgeReference, Is.EqualTo (query.Plan!.ReferenceTime));
				criteria = criteria with { AgeReference = new DateTimeOffset (2025, 2, 2, 0, 0, 0, 500, TimeSpan.Zero) };
				var cached = new List<Guid> ();
				criteria.ScanCache (cache, key, (_, hits) => cached.AddRange (hits), stop.Token);
				Assert.That (cached.Select (id => cache.GetCachedMembership (id)!.Uid), Is.EqualTo (expected.Where (uid => uid == 2)));
				Assert.That (criteria.SearchCached (cache, key, 3, (_, _) => { }, stop.Token), Is.False);
				Assert.That (wire.Count, Is.EqualTo (before));

				if (cachedText)
					criteria = criteria.WithCachedText (cache, key, 17, stop.Token);

				Assert.That (criteria.NeedsRefinement, Is.True);
				var ids = (await folder.SearchAsync (criteria.Candidates, stop.Token)).Reverse ().ToArray ();
				var snapshot = cache.CreateQuerySnapshot (key, 17, ids);
				var matches = await criteria.RefineAsync (folder, 17, ids,
					(start, count) => snapshot.GetCachedPage (cache, start, count, stop.Token), () => Task.CompletedTask, stop.Token);

				Assert.That (matches.Select (uid => uid.Id), Is.EqualTo (expected));
				var commands = wire.Skip (before).ToArray ();
				Assert.That (commands[0], Is.EqualTo ("UID SEARCH " + coarse));
				var dateFetch = commands.Single (s => s.StartsWith ("UID FETCH ") && s.Contains ("INTERNALDATE"));
				Assert.That (dateFetch.Split (' ')[2].Split (','), Is.EquivalentTo (new[] { "1", "3" }));
				Assert.That (dateFetch, Does.EndWith ("(UID INTERNALDATE)"));
				Assert.That (commands.Any (s => s.Contains ("OLDER") || s.Contains ("YOUNGER") || s.Contains ("BODY[") || s.Contains ("BODY.PEEK")), Is.False);
				if (cachedText)
					Assert.That (commands, Has.None.Contains ("SUBJECT"));
				else if (text.Contains ("subject:known"))
					Assert.That (commands, Does.Contain ("UID SEARCH UID 2 SUBJECT known"));
				if (text.Contains ("has:attachment"))
					Assert.That (commands, Does.Contain ("UID FETCH 1 (UID BODYSTRUCTURE)"));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task PruningExpungedMembershipsDoesNotRefreshSurvivingSummaries (bool checkCoverage)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "drafts", true);

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);
				await FolderActions.MoveSelectionAsync (client.Inbox, await FolderActions.ResolveMoveDestinationAsync (client, SpecialFolder.Trash, stop.Token),
					[new UniqueId (17, 1), new UniqueId (17, 3)], stop.Token);

				int before = wire.Count;
				var folder = cache.GetFolders ().Single (f => f.Key == key);
				if (checkCoverage)
					Assert.That (await SummaryBackfill.CountCachedAsync (cache, folder, client.Inbox, stop.Token), Is.EqualTo (1));
				else
					await SummaryBackfill.PruneMissingAsync (cache, folder, client.Inbox, stop.Token);
				Assert.That (cache.GetSummaries (key).Select (r => r.UniqueId.Id), Is.EqualTo (new uint[] { 2 }));
				Assert.That (wire.Skip (before), Is.EqualTo (new[] { "UID SEARCH ALL" }));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Verifies that a confirmed move can reuse a surviving cached membership at its new index
		/// without fetching UIDs, flags or envelopes from the reselected mailbox.
		/// </summary>
		[Test]
		public async Task ConfirmedMoveReusesSurvivorWithoutFetchingThePage ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, movingToTrash: true, wire: wire);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "survivors", true);

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);

				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var page = await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);
				var trash = await FolderActions.ResolveMoveDestinationAsync (client, SpecialFolder.Trash, stop.Token);
				var original = new MailboxPositions (directory.FullName, key, client.Inbox.UidValidity, client.Inbox.Count, client.Inbox.UidNext!.Value.Id);
				var removed = new List<UniqueId> { page[0].UniqueId, page[2].UniqueId };

				original.Save (page.Select (row => new MailboxPositions.Entry (row.Index, row.UniqueId.Id, row.Key)));
				await FolderActions.MoveSelectionAsync (client.Inbox, trash, removed, stop.Token, batch => {
					cache.RemoveExpungedUids (key, batch, stop.Token);
					return Task.CompletedTask;
				});

				int before = wire.Count;
				var folder = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);
				var current = new MailboxPositions (directory.FullName, key, folder.UidValidity, folder.Count, folder.UidNext!.Value.Id);
				var ids = current.ReadAfterMove (removed, folder.Count, true);

				Assert.That (ids, Is.EqualTo (new[] { page[1].UniqueId }));

				var snapshot = cache.CreateQuerySnapshot (key, folder.UidValidity, ids!);
				var survivor = snapshot.GetCachedPage (cache, 0, folder.Count, stop.Token).Rows.Single ();

				Assert.That (survivor.ResultIndex, Is.Zero);
				Assert.That (survivor.Summary.Key, Is.EqualTo (page[1].Key));
				Assert.That (survivor.Summary.Envelope, Is.Not.Null);
				Assert.That (wire.Skip (before), Is.EqualTo (new[] { "EXAMINE INBOX" }));
			} finally {
				await peer;
				MailboxPositions.ReleasePool (directory.FullName);
				directory.Delete (true);
			}
		}

		[Test]
		public async Task MovingThenOpeningTrashAndInboxDoesNotSynchronizeTheWholeMailbox ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var wire = new List<string> ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true);

			try {
				using var client = new ImapClient ();
				Guid inbox;
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				using (var cache = new OfflineImapAccount (directory.FullName, "move", true)) {
					await cache.DiscoverFoldersAsync (client, stop.Token);
					inbox = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
					var trash = cache.GetFolders ().Single (f => f.FullName == "Corbeille").Key;
					await cache.RefreshFirstPageAsync (client, inbox, [OrderBy.Index], 3, stop.Token);
					Assert.Catch<InvalidOperationException> (() => cache.RemoveExpungedUids (inbox, [new UniqueId (18, 2)]));
					int before = wire.Count;

					await FolderActions.MoveSelectionAsync (client.Inbox, await FolderActions.ResolveMoveDestinationAsync (client, SpecialFolder.Trash, stop.Token),
						[new UniqueId (17, 1), new UniqueId (17, 3)], stop.Token, batch => {
							cache.RemoveExpungedUids (inbox, batch, stop.Token);
							return Task.CompletedTask;
						});
					Assert.That (wire.Skip (before).Count (command => command.StartsWith ("UID SEARCH") && command.Contains ("UID 1,3")), Is.EqualTo (2));
					Assert.That (wire.Skip (before), Does.Not.Contain ("UID SEARCH ALL"));
					var moved = await cache.RefreshFirstPageAsync (client, trash, [OrderBy.Index], 3, stop.Token);
					var remaining = await cache.RefreshFirstPageAsync (client, inbox, [OrderBy.Index], 3, stop.Token);
					Assert.That (moved.Select (r => r.UniqueId.Id), Is.EqualTo (new uint[] { 1, 2 }));
					Assert.That (remaining.Select (r => r.UniqueId.Id), Is.EqualTo (new uint[] { 2 }));
				}
				using var reopened = new OfflineImapAccount (directory.FullName, "move", true);
				Assert.That (reopened.GetSummaries (inbox, 0, 3, SortOrder.Ascending).Select (r => r.UniqueId.Id), Is.EqualTo (new uint[] { 2 }));
				await client.DisconnectAsync (true, stop.Token);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Checks a tagged NO after zero, some or all of the source expunges. Only verified
		/// removals reach the cache, and the move is neither retried nor reported as successful.
		/// </summary>
		[TestCase (0)]
		[TestCase (1)]
		[TestCase (2)]
		public async Task RejectedMoveChecksWhichSourceUidsDisappeared (int removed)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();
			var reconciled = new List<UniqueId> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, rejectedMoveRemovals: removed);

			try {
				using var client = new ImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);

				var trash = await FolderActions.ResolveMoveDestinationAsync (client, SpecialFolder.Trash, stop.Token);
				var error = Assert.CatchAsync (async () => await FolderActions.MoveSelectionAsync (client.Inbox, trash,
					[new UniqueId (17, 1), new UniqueId (17, 3)], stop.Token, batch => {
						reconciled.AddRange (batch);
						return Task.CompletedTask;
					}));

				Assert.That (error!.GetBaseException (), Is.TypeOf<ImapCommandException> ());
				Assert.That (error.Message, Does.Contain ("System Error"));
				if (removed > 0)
					Assert.That (error.Message, Does.Contain ("Check the destination"));
				Assert.That (reconciled.Select (uid => uid.Id), Is.EquivalentTo (new uint[] { 3, 1 }.Take (removed)));
				Assert.That (wire.Count (command => command.StartsWith ("UID MOVE ")), Is.EqualTo (1));
				Assert.That (wire.Last (), Does.StartWith ("UID SEARCH ").And.Contain ("UID 1,3"));
			} finally {
				await peer;
			}
		}

		[TestCase (true, true, false)]
		[TestCase (true, false, false)]
		[TestCase (false, false, false)]
		[TestCase (true, true, true)]
		public async Task DeleteTargetsOnlySelectedUids (bool move, bool uidPlus, bool retained)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var wire = new List<string> ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, retainAfterMove: retained);

			try {
				using var client = new ImapClient ();
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				if (!move)
					client.Capabilities.Disable (ImapCapability.Move);
				if (!uidPlus)
					client.Capabilities.Disable (ImapCapability.UidPlus);
				var trash = await FolderActions.ResolveMoveDestinationAsync (client, SpecialFolder.Trash, stop.Token);
				Assert.That (trash?.FullName, Is.EqualTo (move ? "Corbeille" : null));
				var epoch = MailboxPositions.Epoch.Observe (client.Inbox);
				if (retained) {
					var cachedAsRemoved = new List<UniqueId> ();
					Assert.ThrowsAsync<InvalidOperationException> (async () => await FolderActions.MoveSelectionAsync (client.Inbox, trash,
						[new UniqueId (17, 1), new UniqueId (17, 3)], stop.Token, batch => {
							cachedAsRemoved.AddRange (batch);
							return Task.CompletedTask;
						}));
					Assert.That (cachedAsRemoved, Is.Empty);
					Assert.That (wire.Count (line => line.StartsWith ("UID MOVE ")), Is.EqualTo (1));
					await client.DisconnectAsync (true, stop.Token);
					return;
				}
				await FolderActions.MoveSelectionAsync (client.Inbox, trash, [new UniqueId (17, 1), new UniqueId (17, 3)], stop.Token);
				Assert.That (epoch.RemovalRevision, Is.EqualTo (move ? 2 : 0));
				Assert.ThrowsAsync<InvalidOperationException> (async () => await FolderActions.MoveSelectionAsync (client.Inbox, trash, [new UniqueId (16, 2)], stop.Token));
				if (trash != null)
					Assert.ThrowsAsync<InvalidOperationException> (async () => await FolderActions.MoveSelectionAsync (trash, trash, [new UniqueId (17, 2)], stop.Token));
				if (move)
					Assert.ThrowsAsync<InvalidOperationException> (async () => await FolderActions.MoveSelectionAsync (client.Inbox, trash, [new UniqueId (17, 1), new UniqueId (17, 3)], stop.Token));
				await client.DisconnectAsync (true, stop.Token);
				Assert.That (wire.Where (s => s.Contains ("MOVE ") || s.Contains ("STORE ") || s.Contains ("COPY ") || s.Contains ("EXPUNGE") || s == "CLOSE"),
					Is.EqualTo (new[] { move ? "UID MOVE 1,3 Corbeille" : "UID STORE 1,3 +FLAGS.SILENT (\\Deleted)" }));
			} finally {
				await peer;
			}
		}

		[Test]
		[Explicit ("Measure local UID indexing on a disposable SQLite cache.")]
		public async Task BenchmarkIndexing ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromMinutes (2));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var directory = Directory.CreateTempSubdirectory ();
			var ids = Enumerable.Range (1, 20000).Select (i => new UniqueId (17, (uint) i)).ToArray ();
			var next = new UniqueId (17, (uint) ids.Length + 1);
			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, movingToTrash: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "indexing", true);
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);
				var map = new MailboxPositions (directory.FullName, key, 17, ids.Length, next.Id);

				for (int pass = 0; pass < 2; pass++) {
					var cursor = new SummaryBackfill ();
					var writes = new List<double> ();
					cursor.NeedsPage (17, ids.Length, next);
					map.SaveSeedProgress (0);
					var timer = Stopwatch.StartNew ();
					while (!await cursor.DiscoverAsync (map, () => Task.FromResult<IList<UniqueId>> (ids), () => true, page => {
						long start = Stopwatch.GetTimestamp ();
						cache.SeedMessageUids (key, 17, page, stop.Token);
						writes.Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
					}, stop.Token)) {
					}
					timer.Stop ();
					writes.Sort ();
					TestContext.Out.WriteLine ($"Pass {pass}: {writes.Count} batches, {timer.ElapsedMilliseconds} ms total, {writes[(writes.Count - 1) * 95 / 100]:F1} ms p95 seed, {writes[^1]:F1} ms max seed");
					Assert.That (map.ReadSeedProgress (), Is.EqualTo (ids.Length));
				}
			} finally {
				await peer;
				MailboxPositions.ReleasePool (directory.FullName);
				directory.Delete (true);
			}
		}

		[Test]
		public async Task EnvelopeCoverageSurvivesReopenButNotLossFollowedByAnEqualCount ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var directory = Directory.CreateTempSubdirectory ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, inboxArrivals: true);
			try {
				using var client = new ImapClient ();
				Guid folder;
				Guid? token;

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				using (var cache = new OfflineImapAccount (directory.FullName, "backfill", true)) {
					await cache.DiscoverFoldersAsync (client, stop.Token);
					folder = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
					await cache.RefreshUidPageAsync (client, folder, [new UniqueId (17, 2)], stop.Token);
					token = cache.GetEnvelopeCoverageToken (folder);
					Assert.That (token, Is.Not.Null);
				}

				using var reopened = new OfflineImapAccount (directory.FullName, "backfill", true);
				await reopened.RefreshUidPageAsync (client, folder, [new UniqueId (17, 2)], stop.Token);
				Assert.That (reopened.GetEnvelopeCoverageToken (folder), Is.EqualTo (token));
				reopened.RemoveExpungedUids (folder, [new UniqueId (17, 2)], stop.Token);
				await reopened.RefreshUidPageAsync (client, folder, [new UniqueId (17, 4)], stop.Token);
				Assert.That (reopened.GetCachedEnvelopeCount (folder), Is.EqualTo (1));
				Assert.That (reopened.GetEnvelopeCoverageToken (folder), Is.Not.EqualTo (token));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[Test]
		public async Task OfflineSearchDownloadsOnlyMissingSmallOriginalsFromTheCompletedWindow ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var directory = Directory.CreateTempSubdirectory ();
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, movingToTrash: true, offlineSearch: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "offline-search", true);
				var cursor = new SummaryBackfill ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);

				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var folder = await cache.OpenReadOnlyFolderAsync (client, key, stop.Token);
				var map = new MailboxPositions (directory.FullName, key, 17, 3, 4);

				await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 3, stop.Token);
				cursor.NeedsPage (folder);
				cursor.Capture ([new UniqueId (17, 1), new UniqueId (17, 2), new UniqueId (17, 3)]);
				cursor.Advance (3);

				Assert.That (await cursor.PrefetchOriginalsAsync (cache, client, key, map, 0, 2, 4096, stop.Token), Is.EqualTo (1));
				Assert.That (await cursor.PrefetchOriginalsAsync (cache, client, key, map, 0, 3, 10, stop.Token), Is.Zero);
				Assert.That (wire.Where (cmd => cmd.Contains ("BODY.PEEK[]")), Is.EqualTo (new[] { "UID FETCH 2 (BODY.PEEK[])" }));
				Assert.That (cache.SearchCachedUids (key, 17, SearchQuery.BodyContains ("invoice")).Matches, Is.EqualTo (new[] { new UniqueId (17, 2) }));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[Test]
		public async Task LargeBackfillPageDoesNotSplitAtTheInteractivePageLimit ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var directory = Directory.CreateTempSubdirectory ();
			var wire = new List<string> ();

			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, inboxArrivals: true);
			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "backfill", true);
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				var ids = Enumerable.Range (1, 250).Select (i => new UniqueId (17, (uint) (2 * i))).ToArray ();

				int fetched = await SummaryBackfill.FetchEnvelopesAsync (cache, client, key, 17, ids, stop.Token);

				Assert.That (fetched, Is.EqualTo (ids.Length));
				Assert.That (cache.GetCachedEnvelopeCount (key), Is.EqualTo (ids.Length));
				Assert.That (wire.Count (cmd => cmd.StartsWith ("UID FETCH ") && cmd.Contains ("ENVELOPE")), Is.EqualTo (1));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task ReconnectingToTheSameMailboxResumesBackgroundCursor (bool previews)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var cursor = new SummaryBackfill ();
			int retries = 0;

			listener.Start ();
			await ImapWatchRecovery.RunAsync (async () => {
				var peer = ServeAsync (listener, stop.Token, movingToTrash: true);

				try {
					using var client = new ImapClient ();
					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
					await client.Inbox.OpenAsync (FolderAccess.ReadOnly, stop.Token);

					bool needsCore = cursor.NeedsPage (client.Inbox);
					if (retries == 0) {
						cursor.Advance (previews ? client.Inbox.Count : 1);
						cursor.PreviewOffset = previews ? 1 : 0;
						throw new TimeoutException ();
					}

					Assert.That (needsCore, Is.EqualTo (!previews));
					Assert.That (cursor.Offset, Is.EqualTo (previews ? client.Inbox.Count : 1));
					Assert.That (cursor.PreviewOffset, Is.EqualTo (previews ? 1 : 0));
				} finally {
					await peer;
				}
			}, (_, _) => retries++, stop.Token);

			Assert.That (retries, Is.EqualTo (1));
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task CachedWindowRemainsReadableDuringBackgroundFetch (bool replaceView)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var view = CancellationTokenSource.CreateLinkedTokenSource (stop.Token);
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var directory = Directory.CreateTempSubdirectory ();
			var fetching = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			listener.Start ();
			int port = ((IPEndPoint) listener.LocalEndpoint).Port;
			var foregroundPeer = ServeAsync (listener, stop.Token, movingToTrash: true);
			try {
				using var foreground = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "background", true);
				await foreground.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (foreground, stop.Token);
				var key = cache.GetFolders ().Single (f => f.FullName == "INBOX").Key;
				await cache.RefreshFirstPageAsync (foreground, key, [OrderBy.ReverseIndex], 1, stop.Token);
				var snapshot = cache.CreateQuerySnapshot (key, 17, [new UniqueId (17, 3), new UniqueId (17, 2), new UniqueId (17, 1)]);
				var pendingUid = new UniqueId (17, 2);
				cache.SeedMessageUids (key, 17, [pendingUid], stop.Token);

				var backgroundPeer = ServeAsync (listener, stop.Token, movingToTrash: true, fetching: fetching, release: release.Task);
				try {
					using var background = new ImapClient ();
					await background.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.None, stop.Token);
					await background.Inbox.OpenAsync (FolderAccess.ReadOnly, stop.Token);
					var cursor = new SummaryBackfill ();
					cursor.NeedsPage (background.Inbox);
					cursor.Advance (1);
					var reports = new List<int> ();
					var fill = cursor.FillAsync (background.Inbox, 17, async () => {
						await snapshot.GetPageAsync (cache, background, cursor.Offset, 1, stop.Token);
						cursor.Advance (1);
						return cache.GetCachedEnvelopeCount (key);
					}, reports.Add, view.Token);

					await fetching.Task.WaitAsync (stop.Token);
					Assert.That (snapshot.GetCachedPage (cache, 0, 1, stop.Token).Rows.Single ().Summary.UniqueId.Id, Is.EqualTo (3));
					var phases = new List<string> ();
					using (var timings = new ActivityListener {
						ShouldListenTo = source => source.Name == "MailKit.Net.Imap.Offline.UidPage",
						Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
						ActivityStopped = activity => phases.Add (activity.OperationName)
					}) {
						ActivitySource.AddActivityListener (timings);
						var visible = await snapshot.GetPageAsync (cache, foreground, 2, 1, stop.Token);
						Assert.That (visible.Rows.Single ().Summary.UniqueId.Id, Is.EqualTo (1));
					}
					Assert.That (phases, Is.EqualTo (new[] { "cache.read-gate-wait", "imap.select", "imap.fetch", "cache.write-gate-wait", "sqlite.save-page" }));
					Assert.That (fill.IsCompleted, Is.False);

					if (replaceView) {
						cache.RemoveExpungedUids (key, [pendingUid], stop.Token);
						view.Cancel ();
					}
					release.SetResult ();
					if (replaceView)
						Assert.CatchAsync<OperationCanceledException> (async () => await fill);
					else
						await fill;
					Assert.That (reports, Is.EqualTo (replaceView ? Array.Empty<int> () : new[] { 3, 3 }));
					Assert.That (snapshot.GetCachedPage (cache, 1, 1, stop.Token).Rows.Count, Is.EqualTo (replaceView ? 0 : 1));
				} finally {
					release.TrySetResult ();
					await backgroundPeer;
				}
			} finally {
				await foregroundPeer;
				directory.Delete (true);
			}
		}

		[Test]
		public async Task ReconnectedMailboxPreservesOnlyAVerifiedMembershipWindow ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();

			UniqueId? next = null;
			uint validity = 0;
			int count = 0;

			for (int session = 0; session < 2; session++) {
				var peer = ServeAsync (listener, stop.Token, inboxArrivals: true);
				try {
					using var client = new ImapClient ();
					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
					var folder = client.Inbox;
					await folder.OpenAsync (FolderAccess.ReadOnly, stop.Token);

					if (session == 0) {
						next = folder.UidNext;
						validity = folder.UidValidity;
						count = folder.Count;
					} else {
						Assert.That (MailboxPositions.MatchesWindow (folder, validity, count, next), Is.True);
						Assert.That (MailboxPositions.MatchesWindow (folder, validity, count, null), Is.False);
						Assert.That (MailboxPositions.MatchesWindow (folder, validity, count, new UniqueId (next!.Value.Id + 1)), Is.False);
						Assert.That (MailboxPositions.MatchesWindow (folder, validity + 1, count, next), Is.False);
						Assert.That (MailboxPositions.MatchesWindow (folder, validity, count + 1, next), Is.False);
					}

					await client.DisconnectAsync (false, stop.Token);
				} finally {
					await peer;
				}
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task DisconnectedViewportCanReuseOnlyAnUnchangedMailboxWindow (bool arrival)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, inboxArrivals: true);

			try {
				using var client = new ImapClient ();
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await client.Inbox.OpenAsync (FolderAccess.ReadOnly, stop.Token);
				var offlineWindow = MailboxPositions.Epoch.Observe (client.Inbox).ObserveDisconnect (client, client.Inbox.UidNext);

				if (arrival)
					await client.NoOpAsync (stop.Token);

				await client.DisconnectAsync (false, stop.Token);
				Assert.That (offlineWindow (), Is.EqualTo (!arrival));
			} finally {
				await peer;
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task SummaryPrefetchReusesSelectedInboxButRechecksAfterFolderSwitch (bool replaced)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var wire = new List<string> ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, inboxArrivals: true, replaceOnReselect: replaced);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "arrival-prefetch", true);
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var local = cache.GetFolders ().Single (f => f.FullName == "INBOX");
				var folder = await cache.OpenReadOnlyFolderAsync (client, local.Key, stop.Token);
				var original = new InboxUidWindow (Enumerable.Range (1, folder.Count).Select (i => new UniqueId (17, (uint) (2 * i))).ToArray ());

				await client.NoOpAsync (stop.Token);
				var arrivals = await original.AppendAsync (folder, 17, 1025, stop.Token);
				var epoch = MailboxPositions.Epoch.Observe (folder);
				long revision = epoch.Revision;
				var page = cache.CreateQuerySnapshot (local.Key, 17, arrivals!.Read (0, 3, true));

				if (replaced) {
					var other = await client.GetFolderAsync ("Spam", stop.Token);
					await other.OpenAsync (FolderAccess.ReadOnly, stop.Token);
				}

				wire.Clear ();
				var summaries = await page.GetPageAsync (cache, client, 0, 3, stop.Token);

				Assert.That (wire.Count (cmd => cmd.StartsWith ("EXAMINE ")), Is.EqualTo (replaced ? 1 : 0));
				Assert.That (summaries.Rows.Count, Is.EqualTo (3));
				Assert.That (summaries.Rows.All (r => r.Summary.Envelope != null), Is.True);
				Assert.That (epoch.Revision != revision, Is.EqualTo (replaced));
				Assert.That (await arrivals.IsCurrentAsync (folder, 17, revision, stop.Token), Is.EqualTo (!replaced));
				await client.DisconnectAsync (true, stop.Token);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task InboxArrivalsPreserveTheOriginalSelectionAcrossPages (bool descending)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var wire = new List<string> ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, inboxArrivals: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "arrivals", true);
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var local = cache.GetFolders ().Single (f => f.FullName == "INBOX");
				var folder = await cache.OpenReadOnlyFolderAsync (client, local.Key, stop.Token);
				var original = new InboxUidWindow (Enumerable.Range (1, 512).Select (i => new UniqueId (17, (uint) (2 * i))).ToArray ());
				var selected = original.Read (31, 410, descending);
				var backfill = new SummaryBackfill (descending);
				backfill.NeedsPage (folder);
				backfill.Advance (512);

				await client.NoOpAsync (stop.Token);
				Assert.That (await original.AppendAsync (folder, 18, 1025, stop.Token), Is.Null);
				var first = await original.AppendAsync (folder, 17, 1025, stop.Token);
				backfill.Append (folder, original.Count, first!);
				Assert.That (backfill.Page (64).Select (id => id.Id), Is.EqualTo (descending ? new uint[] { 1030, 1028, 1026 } : new uint[] { 1026, 1028, 1030 }));
				backfill.Advance (3);
				Assert.That (backfill.NeedsPage (folder), Is.False);
				await client.NoOpAsync (stop.Token);
				var second = await first!.AppendAsync (folder, 17, first.Last + 1, stop.Token);
				int shift = descending ? second!.Count - original.Count : 0;
				var checkedIds = second!.Read (31 + shift, 410, descending);
				foreach (var batch in checkedIds.Chunk (OfflineImapAccount.SummaryFetchBatchSize)) {
					var keys = cache.SeedMessageUids (local.Key, 17, batch, stop.Token);
					cache.QueueFlagDelta (keys, StoreAction.Add, MessageFlags.Seen);
				}

				Assert.That (checkedIds, Is.EqualTo (selected));
				Assert.That (first.Read (descending ? 0 : 511, 4, descending).Select (id => id.Id),
					Is.EqualTo (descending ? new uint[] { 1030, 1028, 1026, 1024 } : new uint[] { 1024, 1026, 1028, 1030 }));
				var marked = cache.CreateQuerySnapshot (local.Key, 17, original.Read (0, 512, descending)).GetCachedPage (cache, 0, 512, stop.Token);
				Assert.That (marked.Rows.Where (r => r.Summary.IsSeen == true).Select (r => r.Summary.UniqueId), Is.EqualTo (selected));
				Assert.That (second.Read (descending ? shift : 0, 512, descending), Is.EqualTo (original.Read (0, 512, descending)));

				// The third change expunges one older UID and appends two. Net growth is not sufficient.
				await client.NoOpAsync (stop.Token);
				Assert.That (await second.AppendAsync (folder, 17, second.Last + 1, stop.Token), Is.Null);
				Assert.That (wire.Where (cmd => cmd.StartsWith ("FETCH ")), Is.EqualTo (new[] {
					"FETCH 512:515 UID", "FETCH 515:516 UID", "FETCH 516:517 UID"
				}));
				await client.DisconnectAsync (true, stop.Token);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task ExternalReadUpdatesTheCacheUnlessALocalUnreadIsPending (bool pendingUnread)
		{
			var directory = Directory.CreateTempSubdirectory ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var wire = new List<string> ();
			var peer = ServeAsync (listener, stop.Token, wire: wire, notifySeen: true);

			try {
				using var client = new ImapClient ();
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				Guid key;

				using (var cache = new OfflineImapAccount (directory.FullName, "external-flags", true)) {
					await cache.DiscoverFoldersAsync (client, stop.Token);
					var local = cache.GetFolders ().Single (f => f.FullName == "INBOX");
					var page = await cache.RefreshFirstPageAsync (client, local.Key, [OrderBy.Index], 1, stop.Token);
					key = page[0].Key;
					Assert.That (page[0].IsSeen, Is.False);
					local = cache.GetFolders ().Single (f => f.Key == local.Key);
					if (pendingUnread)
						cache.QueueFlagDelta ([key], StoreAction.Remove, MessageFlags.Seen);

					var folder = client.Inbox;
					var changes = await client.CreateIdleSession ().WaitForChangesAsync (stop.Token);
					var flags = new ImapFlagChanges (changes.Events, folder, folder.UidValidity, true);
					Assert.That (flags.RefreshCount, Is.True);
					Assert.That (flags.RefreshList, Is.False);
					Assert.That (flags.Indexes, Is.EquivalentTo (new[] { 0 }));
					var unstable = new ImapFlagChanges (changes.Events, folder, folder.UidValidity, false);
					Assert.That (unstable.Indexes, Is.Empty);
					Assert.That (unstable.RefreshList, Is.True);
					var unread = await flags.RefreshAsync (cache, local, client, folder, folder.UidValidity, stop.Token);
					Assert.That (unread[page[0].UniqueId], Is.EqualTo (pendingUnread));
					Assert.That (flags.UpdatedFlags[page[0].UniqueId].HasFlag (MessageFlags.Deleted | MessageFlags.Flagged), Is.True);
					Assert.That (flags.UpdatedFlags[page[0].UniqueId].HasFlag (MessageFlags.Answered), Is.False);
					Assert.That (flags.ChangedFilterFlags.HasFlag (MessageFlags.Flagged), Is.True);
					Assert.That (flags.DeletionChanged, Is.True);
					Assert.That (await FolderActions.ReadUnreadCountAsync (folder, stop.Token, client), Is.Zero);

					changes = await client.CreateIdleSession ().WaitForChangesAsync (stop.Token);
					flags = new ImapFlagChanges (changes.Events, folder, folder.UidValidity, true);
					await flags.RefreshAsync (cache, local, client, folder, folder.UidValidity, stop.Token);
					Assert.That (flags.UpdatedFlags[page[0].UniqueId] & (MessageFlags.Deleted | MessageFlags.Flagged), Is.EqualTo (MessageFlags.None));
					Assert.That (flags.UpdatedFlags[page[0].UniqueId].HasFlag (MessageFlags.Answered), Is.True);
					Assert.That (flags.ChangedFilterFlags, Is.EqualTo (MessageFlags.Flagged));
					Assert.That (flags.DeletionChanged, Is.True);
				}

				using var reopened = new OfflineImapAccount (directory.FullName, "external-flags", true);
				Assert.That (reopened.GetCachedMembership (key)!.IsSeen, Is.EqualTo (!pendingUnread));
				await client.DisconnectAsync (true, stop.Token);
				Assert.That (wire.Count (s => s.StartsWith ("UID FETCH ")), Is.EqualTo (2));
				Assert.That (wire.Any (s => s.Contains ("STORE ")), Is.False);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[Test]
		public async Task MarkSelectionUsesOnlySelectedUidsAndPreservesOtherFlags ()
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-selected-uids-");
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var wire = new List<string> ();
			var peer = ServeAsync (listener, stop.Token, wire: wire);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "flags", true);
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var folder = cache.GetFolders ().Single (f => f.FullName == "INBOX");
				await cache.OpenReadOnlyFolderAsync (client, folder.Key, stop.Token);
				UniqueId[] ids = [new UniqueId (17, 1), new UniqueId (17, 3)];
				var keys = cache.SeedMessageUids (folder.Key, 17, ids, stop.Token);
				cache.QueueFlagDelta (keys, StoreAction.Add, MessageFlags.Seen);
				await cache.ReplayFlagChangesAsync (client, stop.Token);
				await client.DisconnectAsync (true, stop.Token);
				await peer;
				Assert.That (wire.Where (cmd => cmd.StartsWith ("UID STORE ")), Is.EqualTo (new[] { "UID STORE 1,3 +FLAGS.SILENT (\\Seen)" }));
				Assert.That (cache.HasJournalEntries, Is.False);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[Test]
		public async Task ExpungeOfLastMessageRemovesItsCachedSummaryAcrossRestart ()
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-coverage-");
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var peer = ServeAsync (listener, stop.Token);

			try {
				Guid key;
				using (var client = new ImapClient ())
				using (var cache = new OfflineImapAccount (directory.FullName, "coverage", true)) {
					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
					await cache.DiscoverFoldersAsync (client, stop.Token);
					key = cache.GetFolders ().Single (f => f.FullName == "Spam").Key;
					await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 1, stop.Token);
					var local = cache.GetFolders ().Single (f => f.Key == key);
					var remote = await client.GetFolderAsync ("Spam", stop.Token);
					Assert.That (cache.GetCachedEnvelopeCount (key), Is.EqualTo (1));
					Assert.That (await FolderActions.CountsAsync (remote, stop.Token, client), Is.EqualTo ("1 item (1 unread)"));

					await client.NoOpAsync (stop.Token);
					Assert.That (remote.Count, Is.Zero);
					Assert.That (await SummaryBackfill.CountCachedAsync (cache, local, remote, stop.Token), Is.Zero);
					Assert.That (await FolderActions.CountsAsync (remote, stop.Token, client), Is.EqualTo ("0 items (0 unread)"));
					await client.DisconnectAsync (true, stop.Token);
				}

				using var reopened = new OfflineImapAccount (directory.FullName, "coverage", true);
				Assert.That (reopened.GetSummaries (key, 0, 1, SortOrder.Ascending), Is.Empty);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task QueuedFlagProjectsBeforeConnectionAndReadOnlyReplayRestoresBaseline (bool readOnly)
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-flags-");
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, readOnly, cachedModSeq: true);

			try {
				using var client = new ImapClient ();
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				Guid key;

				using (var cache = new OfflineImapAccount (directory.FullName, "flags", true)) {
					await cache.DiscoverFoldersAsync (client, stop.Token);
					var folder = cache.GetFolders ().Single (f => f.FullName == "INBOX");
					key = (await cache.RefreshFirstPageAsync (client, folder.Key, [OrderBy.Index], 1, stop.Token))[0].Key;
					Assert.That (cache.GetCachedMembership (key)!.ModSeq, Is.EqualTo (3UL));
					var edit = cache.QueueFlagDelta ([key], StoreAction.Add, MessageFlags.Seen);
					Assert.That (edit[0].UnchangedSince, Is.Null);
				}

				using var reopened = new OfflineImapAccount (directory.FullName, "flags", true);
				Assert.That (reopened.GetCachedMembership (key)!.Flags.HasFlag (MessageFlags.Seen), Is.True);
				var counts = new List<int> ();
				int rejected = await reopened.ReplayFlagChangesAsync (client, async changed => {
					counts.Add (await FolderActions.ReadUnreadCountAsync (changed, stop.Token, client));
				}, stop.Token);
				Assert.That (rejected, Is.EqualTo (readOnly ? 1 : 0));
				Assert.That (counts, Is.EqualTo (readOnly ? Array.Empty<int> () : new[] { 0 }));
				Assert.That (reopened.HasJournalEntries, Is.False);
				Assert.That (reopened.GetCachedMembership (key)!.Flags.HasFlag (MessageFlags.Seen), Is.EqualTo (!readOnly));
				await client.DisconnectAsync (true, stop.Token);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task InterruptedFlagStoreChecksServerBeforeRetry (bool applied)
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-interrupted-flags-");
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			int port = ((IPEndPoint) listener.LocalEndpoint).Port;
			var peer = ServeAsync (listener, stop.Token, dropStore: true);

			try {
				Guid key;
				using (var client = new ImapClient ())
				using (var cache = new OfflineImapAccount (directory.FullName, "flags", true)) {
					await client.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.None, stop.Token);
					await cache.DiscoverFoldersAsync (client, stop.Token);
					var folder = cache.GetFolders ().Single (f => f.FullName == "INBOX");
					key = (await cache.RefreshFirstPageAsync (client, folder.Key, [OrderBy.Index], 1, stop.Token))[0].Key;
					cache.QueueAddFlags (key, MessageFlags.Seen);
					await cache.ReplayFlagChangesAsync (client, stop.Token);
					Assert.That (cache.HasJournalEntries, Is.True);
				}

				await peer;
				var wire = new List<string> ();
				peer = ServeAsync (listener, stop.Token, initiallySeen: applied, wire: wire);
				using var retry = new ImapClient ();
				using var reopened = new OfflineImapAccount (directory.FullName, "flags", true);
				await retry.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.None, stop.Token);
				var counts = new List<int> ();
				await reopened.ReplayFlagChangesAsync (retry, async changed => {
					counts.Add (await FolderActions.ReadUnreadCountAsync (changed, stop.Token, retry));
				}, stop.Token);
				await retry.DisconnectAsync (true, stop.Token);
				await peer;

				Assert.That (wire.Any (cmd => cmd.StartsWith ("UID FETCH ")), Is.True);
				Assert.That (counts, Is.EqualTo (new[] { 0 }));
				Assert.That (wire.Count (cmd => cmd.StartsWith ("UID STORE ")), Is.EqualTo (applied ? 0 : 1));
				Assert.That (reopened.HasJournalEntries, Is.False);
				Assert.That (reopened.GetCachedMembership (key)!.Flags, Is.EqualTo (MessageFlags.Seen | MessageFlags.Flagged));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task OppositeOfflineEditsSurviveCanceledReplayInOrder (bool selectUncachedMessage)
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-offline-flags-");
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var wire = new List<string> ();
			var peer = ServeAsync (listener, stop.Token, wire: wire);

			try {
				using var client = new ImapClient ();
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				Guid key;

				using (var cache = new OfflineImapAccount (directory.FullName, "flags", true)) {
					await cache.DiscoverFoldersAsync (client, stop.Token);
					var folder = cache.GetFolders ().Single (f => f.FullName == "INBOX");
					var remote = await cache.OpenReadOnlyFolderAsync (client, folder.Key, stop.Token);
					key = cache.SeedMessageUids (folder.Key, remote.UidValidity, [new UniqueId (17, 1)], stop.Token)[0];
					Assert.That (cache.GetCachedMembership (key)!.IsSeen, Is.Null);
					cache.QueueAddFlags (key, MessageFlags.Seen);
					cache.QueueRemoveFlags (key, MessageFlags.Seen);
					Assert.CatchAsync<OperationCanceledException> (async () => await cache.ReplayFlagChangesAsync (client, new CancellationToken (true)));
				}

				using var reopened = new OfflineImapAccount (directory.FullName, "flags", true);
				Assert.That (reopened.GetCachedMembership (key)!.IsSeen, Is.False);
				var counts = new List<int> ();
				Func<IMailFolder, Task> confirmed = async changed => {
					counts.Add (await FolderActions.ReadUnreadCountAsync (changed, stop.Token, client));
				};
				if (selectUncachedMessage) {
					var folder = reopened.GetFolders ().Single (f => f.FullName == "INBOX");
					var selected = reopened.SeedMessageUids (folder.Key, 17, [new UniqueId (17, 2)], stop.Token)[0];
					Assert.That (await reopened.ReplayFlagChangesAsync (client, confirmed, () => counts.Count == 1, stop.Token), Is.Zero);
					Assert.That (reopened.HasJournalEntries, Is.True);
					await reopened.DownloadMessageAsync (client, selected, stop.Token);
				}
				Assert.That (await reopened.ReplayFlagChangesAsync (client, confirmed, stop.Token), Is.Zero);
				Assert.That (counts, Is.EqualTo (new[] { 0, 1 }));
				await client.DisconnectAsync (true, stop.Token);
				await peer;
				Assert.That (wire.Where (line => line.StartsWith ("UID STORE ")), Is.EqualTo (new[] {
							"UID STORE 1 +FLAGS.SILENT (\\Seen)", "UID STORE 1 -FLAGS.SILENT (\\Seen)"
						}));
				if (selectUncachedMessage) {
					int fetch = wire.FindIndex (line => line.StartsWith ("UID FETCH 2 ") && line.Contains ("BODY.PEEK[]"));
					Assert.That (fetch, Is.GreaterThan (wire.FindIndex (line => line.StartsWith ("UID STORE "))));
					Assert.That (fetch, Is.LessThan (wire.FindLastIndex (line => line.StartsWith ("UID STORE "))));
				} else {
					Assert.That (wire.Any (line => line.Contains ("FETCH")), Is.False);
				}
				Assert.That (reopened.HasJournalEntries, Is.False);
				Assert.That (reopened.GetCachedMembership (key)!.IsSeen, Is.False);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[Test]
		public async Task FlagReplayNeverDiscardsAnUnrelatedHeadOnReadOnlyMailbox ()
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-ordered-flags-");
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var peer = ServeAsync (listener, stop.Token, readOnly: true);

			try {
				using var client = new ImapClient ();
				using var cache = new OfflineImapAccount (directory.FullName, "flags", true);
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var folder = cache.GetFolders ().Single (f => f.FullName == "INBOX");
				var remote = await cache.OpenReadOnlyFolderAsync (client, folder.Key, stop.Token);
				var key = cache.SeedMessageUids (folder.Key, remote.UidValidity, [new UniqueId (17, 1)], stop.Token)[0];

				var other = cache.QueueSubscription (folder.Key, true);
				var edit = cache.QueueAddFlags (key, MessageFlags.Seen);
				Assert.That (await cache.ReplayFlagChangesAsync (client, stop.Token), Is.Zero);
				Assert.That (cache.GetSnapshot ().Operations.Select (op => op.Key), Is.EqualTo (new[] { other.Key, edit.Key }));
				await client.DisconnectAsync (true, stop.Token);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task CancelingWatchReleasesConnectionWhenServerStopsReplying (bool idle)
		{
			using var deadline = new CancellationTokenSource (TimeSpan.FromSeconds (12));
			using var stop = new CancellationTokenSource ();
			using var active = new CancellationTokenSource ();
			using var queued = new CancellationTokenSource ();
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var waiting = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			listener.Start ();
			var peer = ServeAsync (listener, deadline.Token, stalled: waiting, idle: idle);

			try {
				using var client = new ImapClient ();
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, deadline.Token);
				await client.Inbox.OpenAsync (FolderAccess.ReadOnly, deadline.Token);
				var wait = ImapWatchRecovery.WaitForChangesAsync (client, client.CreateIdleSession (), stop.Token, active.Token);

				await waiting.Task.WaitAsync (deadline.Token);
				ImapWatchRecovery.RequestHandoff (stop, () => active, optional: true);
				ImapWatchRecovery.RequestHandoff (queued, () => active, optional: false);
				Assert.CatchAsync<OperationCanceledException> (async () => await wait.WaitAsync (TimeSpan.FromSeconds (6)));
				Assert.That (client.IsConnected, Is.False);
			} finally {
				await peer;
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task OptionalPreviewWaitsForSlowWatchReplyAndReusesConnection (bool idle)
		{
			using var deadline = new CancellationTokenSource (TimeSpan.FromSeconds (12));
			using var watch = new CancellationTokenSource ();
			using var active = new CancellationTokenSource ();
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var waiting = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var reply = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			listener.Start ();
			var peer = ServeAsync (listener, deadline.Token, stalled: waiting, idle: idle, release: reply.Task);

			try {
				using var client = new ImapClient ();
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, deadline.Token);
				await client.Inbox.OpenAsync (FolderAccess.ReadOnly, deadline.Token);
				var wait = ImapWatchRecovery.WaitForChangesAsync (client, client.CreateIdleSession (), watch.Token, active.Token);

				await waiting.Task.WaitAsync (deadline.Token);
				ImapWatchRecovery.RequestHandoff (watch, () => active, optional: true);
				await Task.Delay (TimeSpan.FromMilliseconds (2500), deadline.Token);
				Assert.That (wait.IsCompleted, Is.False);

				reply.SetResult ();
				Assert.CatchAsync<OperationCanceledException> (async () => await wait.WaitAsync (deadline.Token));
				await client.NoOpAsync (deadline.Token);
				await client.DisconnectAsync (true, deadline.Token);
			} finally {
				reply.TrySetResult ();
				await peer;
			}
		}

		static async Task ServeAsync (TcpListener listener, CancellationToken cancellationToken, bool readOnly = false, bool dropStore = false,
			bool initiallySeen = false, List<string>? wire = null, bool cachedModSeq = false, bool notifySeen = false, bool inboxArrivals = false,
			bool replaceOnReselect = false, bool movingToTrash = false, bool retainAfterMove = false, bool gmail = false,
			TaskCompletionSource? stalled = null, bool idle = false, bool attachmentSearch = false, bool ageSearch = false,
			TaskCompletionSource? fetching = null, Task? release = null, int? rejectedMoveRemovals = null, bool listIds = false, bool messageIds = false,
			bool protectedMail = false, bool textSearch = false, bool excerpts = false, bool offlineSearch = false)
		{
			const string previewBody = "<html><body>Invoice &amp; receipt</body></html>";
			const string signed = "((\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 12 1)(\"APPLICATION\" \"PGP-SIGNATURE\" NIL NIL NIL \"7BIT\" 12) \"SIGNED\" (\"PROTOCOL\" \"application/pgp-signature\"))";
			const string encrypted = "(\"APPLICATION\" \"PKCS7-MIME\" (\"SMIME-TYPE\" \"enveloped-data\") NIL NIL \"BASE64\" 12)";
			const string attachment = "(\"APPLICATION\" \"PDF\" NIL NIL NIL \"BASE64\" 12 NIL (\"ATTACHMENT\" (\"FILENAME\" \"Annual Report.PDF\")))";
			const string image = "(\"IMAGE\" \"PNG\" NIL NIL NIL \"BASE64\" 12 NIL (\"INLINE\" NIL))";
			var secondBody = protectedMail ? encrypted : image;
			using var socket = await listener.AcceptTcpClientAsync (cancellationToken);
			using var stream = socket.GetStream ();
			using var reader = new StreamReader (stream, Encoding.ASCII);
			using var writer = new StreamWriter (stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
			await writer.WriteLineAsync ($"* PREAUTH [CAPABILITY IMAP4rev1 NAMESPACE{(movingToTrash ? " SPECIAL-USE MOVE UIDPLUS" : "")}{(gmail ? " X-GM-EXT-1" : "")}{(idle ? " IDLE" : "")}] ready");
			int count = inboxArrivals ? 512 : 1;
			int removed = 0;
			bool seen = initiallySeen;
			bool deleted = false;
			bool inTrash = false, moved = false, rejected = false;

			while (await reader.ReadLineAsync (cancellationToken) is { } line) {
				if (stalled != null && line == "DONE")
					continue;

				var parts = line.Split (' ', 2);
				string command = parts[1];
				if (stalled != null && command is "NOOP" or "IDLE") {
					if (command == "IDLE")
						await writer.WriteLineAsync ("+ idling");
					stalled.SetResult ();
					if (release != null) {
						if (command == "IDLE")
							Assert.That (await reader.ReadLineAsync (cancellationToken), Is.EqualTo ("DONE"));
						await release.WaitAsync (cancellationToken);
						await writer.WriteLineAsync ($"{parts[0]} OK completed");
						stalled = null;
					}
					continue;
				}

				wire?.Add (command);
				if (fetching != null && command.StartsWith ("UID FETCH ")) {
					fetching.TrySetResult ();
					await release!.WaitAsync (cancellationToken);
					var uid = int.Parse (command.Split (' ')[2]);
					await writer.WriteLineAsync ($"* {uid} FETCH (UID {uid} FLAGS () RFC822.SIZE 42 ENVELOPE (NIL \"background\" NIL NIL NIL NIL NIL NIL NIL NIL))");
				} else if (command == "NAMESPACE") {
					await writer.WriteLineAsync ("* NAMESPACE ((\"\" \"/\")) NIL NIL");
				} else if (command.StartsWith ("LIST ", StringComparison.Ordinal)) {
					if (!command.Contains ("Missing"))
						await writer.WriteLineAsync ("* LIST (\\HasNoChildren) \"/\" INBOX\r\n* LIST (\\HasNoChildren) \"/\" Spam" +
							(movingToTrash ? "\r\n* LIST (\\Trash) \"/\" Corbeille\r\n* LIST () \"/\" Projects\r\n" +
								(gmail ? "* LIST (\\All) \"/\" Tous" : "* LIST (\\Archive) \"/\" Archives") : ""));
				} else if (command.StartsWith ("LSUB ", StringComparison.Ordinal)) {
					await writer.WriteLineAsync ("* LSUB () \"/\" Spam");
				} else if (command.StartsWith ("SELECT ", StringComparison.Ordinal)) {
					await writer.WriteLineAsync ("* 3 EXISTS\r\n* FLAGS (\\Seen \\Flagged \\Deleted)\r\n* OK [PERMANENTFLAGS (\\Seen \\Flagged \\Deleted)] flags\r\n* OK [UIDVALIDITY 17] valid");
				} else if (command.StartsWith ("UID FETCH ") && command.Contains ("REPLY-TO") && command.Contains ("SENDER")) {
					for (int uid = 1; uid <= 3; uid++) {
						string header = uid == 1 ? "Sender: relay@example.org\r\n\r\n" : uid == 2 ? "Reply-To: support@example.org\r\nX-Mailer: Thunderbird\r\n\r\n" : "\r\n";

						await writer.WriteLineAsync ($"* {uid} FETCH (UID {uid} BODY[HEADER.FIELDS (SENDER REPLY-TO X-MAILER)] {{{header.Length}}}\r\n{header})");
					}
				} else if (command.StartsWith ("UID FETCH ") && command.Contains ("LIST-UNSUBSCRIBE")) {
					for (int uid = 1; uid <= 3; uid++) {
						string token = uid == 2 ? "abc" : "AbC";
						string header = $"List-Unsubscribe: <https://news.example.test/leave?token={token}>\r\n\r\n";

						await writer.WriteLineAsync ($"* {uid} FETCH (UID {uid} BODY[HEADER.FIELDS (LIST-UNSUBSCRIBE)] {{{header.Length}}}\r\n{header})");
					}
				} else if (command.StartsWith ("UID FETCH ") && command.Contains ("HEADER.FIELDS (LIST-ID)")) {
					for (int uid = 1; uid <= 3; uid++) {
						string header = !listIds ? "\r\n" : uid == 2 ? "List-Id: \"<news.example.test>\" <other.test>\r\n\r\n" : "List-Id: News <news.example.test>\r\n\r\n";

						await writer.WriteLineAsync ($"* {uid} FETCH (UID {uid} BODY[HEADER.FIELDS (LIST-ID)] {{{header.Length}}}\r\n{header})");
					}
				} else if (excerpts && command.StartsWith ("UID FETCH 1 ") && command.Contains ("BODY.PEEK[]")) {
					var body = "Content-Type: multipart/mixed; boundary=m\r\n\r\n--m\r\nContent-Type: text/plain\r\n" +
						"Content-Disposition: attachment\r\n\r\nhidden\r\n--m\r\nContent-Type: text/plain\r\n\r\n" +
						new string ('x', 200) + " Invoice total " + new string ('y', 200) + "\r\n--m--\r\n";

					await writer.WriteLineAsync ($"* 1 FETCH (UID 1 BODY[] {{{body.Length}}}\r\n{body})");
				} else if (excerpts && command == "UID FETCH 2 (UID BODYSTRUCTURE)") {
					await writer.WriteLineAsync ($"* 2 FETCH (UID 2 BODYSTRUCTURE (\"TEXT\" \"HTML\" NIL NIL NIL \"7BIT\" {previewBody.Length} 1))");
				} else if (excerpts && command == "UID FETCH 2 (BODY.PEEK[TEXT]<0.16384>)") {
					await writer.WriteLineAsync ($"* 2 FETCH (UID 2 BODY[TEXT]<0> {{{previewBody.Length}}}\r\n{previewBody})");
				} else if (excerpts && command.StartsWith ("UID FETCH 2 ") && command.Contains ("BODY.PEEK[1")) {
					var mime = command.Contains ("1.MIME");
					var body = mime ? "Content-Type: text/html\r\n\r\n" : "<p title=\"hidden\">Invoice &amp; receipt</p>";

					await writer.WriteLineAsync ($"* 2 FETCH (UID 2 BODY[{(mime ? "1.MIME" : "1")}] {{{body.Length}}}\r\n{body})");
				} else if (textSearch && command.StartsWith ("UID FETCH 4 ") && command.Contains ("ENVELOPE")) {
					await writer.WriteLineAsync ("* 3 FETCH (UID 4 ENVELOPE (NIL \"arrival\" NIL NIL NIL NIL NIL NIL NIL NIL))");
				} else if (textSearch && command.StartsWith ("UID FETCH ") && command.Contains ("BODY.PEEK[]")) {
					var uid = command.Split (' ')[2];
					var body = "Subject: test\r\n\r\n" + (uid == "2" ? "unrelated" : "invoice");

					await writer.WriteLineAsync ($"* {uid} FETCH (UID {uid} BODY[] {{{body.Length}}}\r\n{body})");
				} else if (offlineSearch && command == "UID FETCH 2 (BODY.PEEK[])") {
					var body = "Subject: test\r\n\r\ninvoice".PadRight (16384);

					await writer.WriteLineAsync ($"* 2 FETCH (UID 2 BODY[] {{{body.Length}}}\r\n{body})");
				} else if (command.StartsWith ("UID FETCH 2 ", StringComparison.Ordinal) && command.Contains ("BODY.PEEK[]", StringComparison.Ordinal)) {
					await writer.WriteLineAsync ("* 2 FETCH (UID 2 BODY[] {4}\r\ntest)");
				} else if (ageSearch && command.StartsWith ("UID FETCH ") && command.EndsWith ("(UID INTERNALDATE)")) {
					await writer.WriteLineAsync ("* 1 FETCH (UID 1 INTERNALDATE \"01-Feb-2025 13:00:00 +1300\")");
				} else if (command.StartsWith ("UID FETCH ", StringComparison.Ordinal) && command.EndsWith ("(UID BODYSTRUCTURE)", StringComparison.Ordinal)) {
					await writer.WriteLineAsync ($"* 1 FETCH (UID 1 BODYSTRUCTURE {(protectedMail ? signed : attachment)})\r\n" +
						$"* 2 FETCH (UID 2 BODYSTRUCTURE {secondBody})");
				} else if (command.StartsWith ("UID FETCH ", StringComparison.Ordinal) && command.EndsWith ("(UID FLAGS)", StringComparison.Ordinal)) {
					await writer.WriteLineAsync ($"* 1 FETCH (UID 1 FLAGS (\\Flagged{(seen ? " \\Seen" : "")}))\r\n* 2 FETCH (UID 2 FLAGS ())\r\n* 3 FETCH (UID 3 FLAGS (\\Seen))");
				} else if (movingToTrash && command.StartsWith ("UID MOVE ")) {
					if (rejectedMoveRemovals is int expunged) {
						rejected = true;
						if (expunged > 0)
							await writer.WriteLineAsync ("* 3 EXPUNGE");
						if (expunged == 2)
							await writer.WriteLineAsync ("* 1 EXPUNGE");
						await writer.WriteLineAsync ($"{parts[0]} NO [SERVERBUG] System Error");
						continue;
					}

					moved = !retainAfterMove;
					if (moved)
						await writer.WriteLineAsync ("* 3 EXPUNGE\r\n* 1 EXPUNGE");
				} else if (movingToTrash && command == "UID STORE 1,3 +FLAGS.SILENT (\\Deleted)") {
					deleted = true;
				} else if (command.StartsWith ("UID STORE ") && dropStore) {
					return;
				} else if (command is "UID STORE 1 +FLAGS.SILENT (\\Seen)" or "UID STORE 1,3 +FLAGS.SILENT (\\Seen)") {
					seen = true;
				} else if (command == "UID STORE 1 -FLAGS.SILENT (\\Seen)") {
					seen = false;
				} else if (command.StartsWith ("EXAMINE ", StringComparison.Ordinal)) {
					if (movingToTrash) {
						inTrash = command.Contains ("Corbeille");
						count = inTrash ? (moved ? 2 : 0) : (moved ? 1 : 3);
					}
					if (replaceOnReselect && count > 512)
						removed = 1;
					await writer.WriteLineAsync ($"* {count} EXISTS\r\n* FLAGS (\\Seen)\r\n* OK [UIDVALIDITY 17] valid\r\n* OK [UIDNEXT {(movingToTrash ? 4 : inboxArrivals ? (count + removed) * 2 + 1 : 2)}] next");
				} else if (messageIds && (command.StartsWith ("FETCH ") || command.StartsWith ("UID FETCH 1:3 "))) {
					Assert.That (command, Does.Contain ("BODY.PEEK[HEADER.FIELDS (REFERENCES)]"));
					for (int uid = 1; uid <= count; uid++) {
						var parent = uid == 3 ? "\"<first@example.org> <root@example.org>\"" : "NIL";
						var id = uid == 1 ? "root" : "notroot" + uid;
						var subject = uid == 2 ? "reply" : "test" + uid;
						var flags = uid == 1 ? "\\Seen $forwarded" : uid == 3 ? "\\Draft" : "";
						var header = uid == 1 ? "\r\n" : $"References: <{(uid == 2 ? "root" : "other")}@example.org>\r\n\r\n";

						await writer.WriteLineAsync ($"* {uid} FETCH (UID {uid} FLAGS ({flags}) ENVELOPE (NIL \"{subject}\" NIL NIL NIL NIL NIL NIL {parent} \"<{id}@example.org>\") BODY[HEADER.FIELDS (REFERENCES)] {{{header.Length}}}\r\n{header})");
					}
				} else if (movingToTrash && command.StartsWith ("FETCH ")) {
					for (int i = 1; i <= count; i++) {
						int uid = moved && !inTrash ? 2 : i;
						var structure = attachmentSearch && uid == 2 ? " BODYSTRUCTURE " + secondBody : "";
						if (excerpts)
							structure = " BODYSTRUCTURE (\"TEXT\" \"HTML\" NIL NIL NIL \"7BIT\" 42 1)";
						var date = (ageSearch && uid == 2) || (offlineSearch && uid > 1) ? " INTERNALDATE \"31-Jan-2025 14:00:01 -1000\"" : "";
						int size = offlineSearch && uid > 1 ? 16384 + uid - 2 : 42;
						var subject = attachmentSearch && uid == 2 ? "known" : "test";
						await writer.WriteLineAsync ($"* {i} FETCH (UID {uid} FLAGS () RFC822.SIZE {size} ENVELOPE (NIL \"{subject}\" NIL NIL NIL NIL NIL NIL NIL NIL){structure}{date})");
					}
				} else if (inboxArrivals && command.StartsWith ("UID FETCH ", StringComparison.Ordinal)) {
					Assert.That (UniqueIdSet.TryParse (command.Split (' ')[2], out var requested), Is.True);
					for (int index = 1; index <= count; index++) {
						var uid = new UniqueId ((uint) (2 * (index + removed)));
						if (requested.Contains (uid))
							await writer.WriteLineAsync ($"* {index} FETCH (UID {uid.Id} FLAGS () RFC822.SIZE 42 ENVELOPE (NIL \"arrival\" NIL NIL NIL NIL NIL NIL NIL NIL))");
					}
				} else if (messageIds && command == "UID SEARCH DRAFT") {
					await writer.WriteLineAsync ("* SEARCH 3");
				} else if (excerpts && command == "UID SEARCH ALL") {
					await writer.WriteLineAsync ("* SEARCH 1 2 3");
				} else if (textSearch && command is "UID SEARCH ALL" or "UID SEARCH UNDELETED") {
					await writer.WriteLineAsync ("* SEARCH 1 2 4");
				} else if (textSearch && command.StartsWith ("UID SEARCH ")) {
					// A server that disagrees on the cached messages must not override their verdicts.
					await writer.WriteLineAsync (command.Contains ("NOT BODY") ? "* SEARCH 1" : "* SEARCH 2 4");
				} else if (ageSearch && command == "UID SEARCH UID 2 SUBJECT known") {
					await writer.WriteLineAsync ("* SEARCH 2");
				} else if (ageSearch && command.StartsWith ("UID SEARCH ")) {
					await writer.WriteLineAsync ("* SEARCH 1 2 3");
				} else if (movingToTrash && command.StartsWith ("UID SEARCH ") && command.Contains ("UID 1,3")) {
					await writer.WriteLineAsync (rejected && rejectedMoveRemovals == 1 ? "* SEARCH 1" :
						moved || rejected && rejectedMoveRemovals == 2 ? "* SEARCH" : "* SEARCH 1 3");
				} else if (movingToTrash && moved && !inTrash && command == "UID SEARCH ALL") {
					await writer.WriteLineAsync ("* SEARCH 2");
				} else if (command == "UID SEARCH SUBJECT known") {
					await writer.WriteLineAsync ("* SEARCH 2");
				} else if (command == "UID SEARCH NOT SUBJECT known") {
					await writer.WriteLineAsync ("* SEARCH 1 3");
				} else if (command.StartsWith ("UID SEARCH ", StringComparison.Ordinal)) {
					await writer.WriteLineAsync (count == 0 || (seen && command.EndsWith ("UNSEEN", StringComparison.Ordinal)) ? "* SEARCH" : "* SEARCH 1");
				} else if (inboxArrivals && command.StartsWith ("FETCH ", StringComparison.Ordinal)) {
					var bounds = command.Split (' ')[1].Split (':').Select (int.Parse).ToArray ();
					for (int i = bounds[0]; i <= bounds[^1]; i++)
						await writer.WriteLineAsync ($"* {i} FETCH (UID {(i + removed) * 2})");
				} else if (inboxArrivals && command == "NOOP") {
					if (count == 516) {
						removed++;
						await writer.WriteLineAsync ("* 1 EXPUNGE");
					}
					count += count == 512 ? 3 : 1;
					await writer.WriteLineAsync ($"* {count} EXISTS");
				} else if (command.StartsWith ("FETCH ", StringComparison.Ordinal) || command.StartsWith ("UID FETCH ", StringComparison.Ordinal)) {
					await writer.WriteLineAsync ($"* 1 FETCH (UID 1 FLAGS ({(seen ? "\\Seen" : "")}{(deleted ? " \\Deleted \\Flagged" : " \\Answered")}){(cachedModSeq ? " MODSEQ (3)" : "")} RFC822.SIZE 42 ENVELOPE (NIL \"cached\" NIL NIL NIL NIL NIL NIL NIL NIL))");
				} else if (command == "NOOP" && notifySeen) {
					seen = true;
					deleted = !deleted;
					string flags = deleted ? "\\Seen \\Deleted \\Flagged" : "\\Seen \\Answered";
					await writer.WriteLineAsync ($"* 1 FETCH (FLAGS ({flags}))\r\n* 1 FETCH (UID 1 FLAGS ({flags}))");
				} else if (command == "NOOP") {
					count = 0;
					await writer.WriteLineAsync ("* 1 EXPUNGE");
				} else if (command == "LOGOUT") {
					await writer.WriteLineAsync ("* BYE done");
				} else {
					throw new InvalidOperationException ($"Unexpected test IMAP command: {command}");
				}

				string response = command.StartsWith ("EXAMINE ", StringComparison.Ordinal) || readOnly && command.StartsWith ("SELECT ") ? "[READ-ONLY] selected" :
					command.StartsWith ("SELECT ", StringComparison.Ordinal) ? "[READ-WRITE] selected" : "done";
				await writer.WriteLineAsync ($"{parts[0]} OK {response}");
				if (command == "LOGOUT")
					return;
			}
		}
	}
}
