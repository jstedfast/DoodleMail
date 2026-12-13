// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Search;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class LocalMailKitTests
	{
		[Test]
		public void CrossStoreMoveKeepsOriginalWhenAppendFails ()
		{
			var root = Directory.CreateTempSubdirectory ();
			try {
				using var first = new LocalStore (Path.Combine (root.FullName, "first"));
				using var second = new LocalStore (Path.Combine (root.FullName, "second"));
				first.Connect ("localhost");
				second.Connect ("localhost");
				var source = first.Inbox;
				var destination = second.Inbox;
				using var message = new MimeMessage { Subject = "keep me" };
				var uid = source.Append (message, MessageFlags.None)!.Value;
				second.Disconnect (false);

				Assert.ThrowsAsync<ServiceNotConnectedException> (async () =>
					await Desktop.FolderActions.TransferAsync (source, destination, [uid], true, true, null, default));
				Assert.That (source.Search (SearchQuery.NotDeleted), Is.EqualTo (new[] { uid }));
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (false, false)]
		[TestCase (true, false)]
		[TestCase (true, true)]
		public async Task FilingSelectionPreservesContentAndUnrelatedMemberships (bool acrossStores, bool move)
		{
			var root = Directory.CreateTempSubdirectory ();
			try {
				using var first = new LocalStore (Path.Combine (root.FullName, "first"));
				using var second = new LocalStore (Path.Combine (root.FullName, "second"));
				first.Connect ("localhost");
				second.Connect ("localhost");
				var source = first.Inbox;
				var destination = (acrossStores ? second : first).CreateFolder ("Filed");
				using var message = new MimeMessage { Subject = "selected", Body = new TextPart ("plain") { Text = "body" } };
				var date = new DateTimeOffset (2020, 3, 5, 12, 0, 0, TimeSpan.Zero);
				var uid = source.Append (message, MessageFlags.Seen | MessageFlags.Flagged, date)!.Value;
				var other = source.Append (message, MessageFlags.Deleted)!.Value;
				source.Open (FolderAccess.ReadOnly);
				using var original = source.GetMessage (uid);

				await Desktop.FolderActions.TransferAsync (source, destination, [uid], move, acrossStores, null, default);

				Assert.That (source.Search (SearchQuery.All), Is.EqualTo (move ? new[] { other } : new[] { uid, other }));
				destination.Open (FolderAccess.ReadOnly);
				var filed = destination.Fetch (0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate).Single ();
				Assert.That (filed.Flags, Is.EqualTo (MessageFlags.Seen | MessageFlags.Flagged));
				Assert.That (filed.InternalDate, Is.EqualTo (date));
				using var copy = destination.GetMessage (filed.UniqueId);
				Assert.That (copy.TextBody, Is.EqualTo (original.TextBody));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public async Task MovingToTrashKeepsOtherMembershipsAndTheMessageBody ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				using var store = new LocalStore (dir.FullName);
				store.Connect ("localhost");
				var inbox = store.Inbox;
				var trash = store.GetFolder (SpecialFolder.Trash)!;
				using var message = new MimeMessage { Subject = "selected", Body = new TextPart ("plain") { Text = "recoverable" } };

				inbox.Open (FolderAccess.ReadWrite);
				var selected = inbox.Append (message)!.Value;
				var other = inbox.Append (message, MessageFlags.Deleted)!.Value;
				using var original = inbox.GetMessage (selected);
				await Desktop.FolderActions.MoveSelectionAsync (inbox, trash, [selected], default);

				Assert.That (inbox.Search (SearchQuery.All), Is.EqualTo (new[] { other }));
				trash.Open (FolderAccess.ReadOnly);
				using var recovered = trash.GetMessage (trash.Search (SearchQuery.All).Single ());
				Assert.That (recovered.TextBody, Is.EqualTo (original.TextBody));
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public void MarkSearchSelectionChangesOnlyMatchingMemberships ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				using var store = new LocalStore (dir.FullName);
				store.Connect ("localhost");
				var folder = store.CreateFolder ("Work");
				var copy = store.CreateFolder ("Copy");
				using var message = new MimeMessage { Subject = "selected", Body = new TextPart ("plain") { Text = "test" } };
				folder.Append (message, MessageFlags.Deleted);
				folder.Append (message, MessageFlags.Seen);
				message.Subject = "other";
				folder.Append (message);
				copy.Append (message);
				var ids = folder.Query ("selected", MailSortField.Index, false, default)
					.Select (id => new UniqueId (folder.UidValidity, checked ((uint) id))).ToArray ();

				Assert.That (ids, Has.Length.EqualTo (2));
				Assert.That (store.SetSelectionUnread (folder.Id, ids, false), Is.EqualTo (1));
				Assert.That (store.SetSelectionUnread (folder.Id, ids, false), Is.Zero);
				Assert.That (folder.UnreadCount, Is.EqualTo (1));
				Assert.That (copy.UnreadCount, Is.EqualTo (1));
				Assert.That (store.SetSelectionUnread (folder.Id, ids, true), Is.EqualTo (2));
				folder.Open (FolderAccess.ReadOnly);
				Assert.That (folder.Fetch (0, 0, MessageSummaryItems.Flags)[0].Flags, Is.EqualTo (MessageFlags.Deleted));
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public async Task FolderMenuChangesHierarchyAndMarksOnlyTheChosenFolderRead ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-folder-menu-");

			try {
				using var store = new LocalStore (root.FullName);
				store.Connect ("localhost");
				var source = store.CreateFolder ("Source");
				var dest = store.CreateFolder ("Destination");
				var child = (await Desktop.FolderActions.ApplyAsync (source, "create", "Child", null, default))!;
				using var message = new MimeMessage { Subject = "shared", Body = new TextPart ("plain") { Text = "message" } };
				source.Append (message);
				child.Append (message, MessageFlags.Deleted);
				child.Append (message, MessageFlags.Seen);
				Assert.That (await Desktop.FolderActions.CountsAsync (child, default), Is.EqualTo ("2 items (1 unread)"));

				Assert.ThrowsAsync<InvalidOperationException> (async () => await Desktop.FolderActions.ApplyAsync (source, "delete", "", null, default));
				Assert.ThrowsAsync<InvalidOperationException> (async () => await Desktop.FolderActions.ApplyAsync (source, "move", "", child, default));
				Assert.ThrowsAsync<InvalidOperationException> (async () => await Desktop.FolderActions.ApplyAsync (store.Inbox, "rename", "Renamed", null, default));
				await Desktop.FolderActions.ApplyAsync (child, "rename", "Renamed", null, default);
				await Desktop.FolderActions.ApplyAsync (child, "move", "", dest, default);
				Assert.That (child.FullName, Is.EqualTo ("Destination/Renamed"));
				await Desktop.FolderActions.ApplyAsync (child, "move", "Nested", source, default);
				Assert.That (child.FullName, Is.EqualTo ("Source/Nested/Renamed"));

				var displayOrder = Desktop.FolderActions.ParentsFirst (store.GetFolders ()).Select (f => f.FullName).ToList ();
				Assert.That (displayOrder, Does.Contain ("Source/Nested"));
				Assert.That (displayOrder.IndexOf (child.FullName), Is.GreaterThan (displayOrder.IndexOf ("Source/Nested")));

				await Desktop.FolderActions.ApplyAsync (child, "read", "", null, default);
				Assert.That (await Desktop.FolderActions.CountsAsync (child, default), Is.EqualTo ("2 items (0 unread)"));
				child.Open (FolderAccess.ReadOnly);
				Assert.That (child.Fetch (0, -1, MessageSummaryItems.Flags)[0].Flags, Is.EqualTo (MessageFlags.Seen | MessageFlags.Deleted));
				Assert.That (source.UnreadCount, Is.EqualTo (1));
				await Desktop.FolderActions.ApplyAsync (child, "delete", "", null, default);
				Assert.That (dest.GetSubfolders (), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (SpecialFolder.Junk)]
		[TestCase (SpecialFolder.Trash)]
		public async Task EmptyFolderRemovesOnlyItsOwnMemberships (SpecialFolder role)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-empty-");

			try {
				using var store = new LocalStore (root.FullName);
				store.Connect ("localhost");
				var folder = store.GetFolder (role)!;
				var child = folder.Create ("Keep", true)!;
				using var message = new MimeMessage { Subject = "shared", Body = new TextPart ("plain") { Text = "keep this copy" } };

				folder.Open (FolderAccess.ReadWrite);
				var uid = folder.Append (message)!.Value;
				var copy = folder.CopyTo (uid, child)!.Value;
				folder.Append (message);
				folder.Close ();

				await Desktop.FolderEmptying.EmptyAsync (folder, CancellationToken.None);
				await Desktop.FolderEmptying.EmptyAsync (folder, CancellationToken.None);

				folder.Open (FolderAccess.ReadOnly);
				Assert.That (folder.Count, Is.Zero);
				child.Open (FolderAccess.ReadOnly);
				Assert.ThrowsAsync<InvalidOperationException> (async () => await Desktop.FolderEmptying.EmptyAsync (child, CancellationToken.None));
				using var retained = child.GetMessage (copy);
				Assert.That (retained.Subject, Is.EqualTo ("shared"));
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task MovingAndDeletingFoldersPreservesIdentityAndSharedMessages (bool async)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-hierarchy-");

			try {
				using var local = new LocalStore (root.FullName);
				local.Connect ("localhost");
				IMailFolder folder = local.CreateFolder ("Old");
				var child = folder.Create ("Child", true)!;
				var parent = local.CreateFolder ("Later");
				var generation = folder.UidValidity;
				Assert.Throws<InvalidOperationException> (() => folder.Delete ());
				Assert.Throws<InvalidOperationException> (() => folder.Rename (child, "Cycle"));
				Assert.Throws<InvalidOperationException> (() => local.Inbox.Delete ());
				Assert.Throws<InvalidOperationException> (() => local.Outbox.Rename (parent, "Queue"));

				if (async)
					await folder.RenameAsync (parent, "New");
				else
					folder.Rename (parent, "New");

				Assert.That (folder.UidValidity, Is.EqualTo (generation));
				Assert.That (local.GetFolder ("Later/New/Child"), Is.SameAs (child));

				using (var reopened = new LocalStore (root.FullName)) {
					reopened.Connect ("localhost");
					Assert.That (reopened.GetFolder ("Later/New/Child").Id, Is.EqualTo (child.Id));
				}

				using var mime = new MimeMessage { Subject = "shared", Body = new TextPart ("plain") { Text = "body" } };
				child.Open (FolderAccess.ReadWrite);
				var uid = child.Append (mime)!.Value;
				var shared = child.CopyTo (uid, folder)!.Value;
				child.Append (mime);

				if (async)
					await child.DeleteAsync ();
				else
					child.Delete ();

				Assert.That (child.Exists || child.IsOpen, Is.False);
				Assert.That (Directory.GetFiles (root.FullName, "*.eml", SearchOption.AllDirectories), Has.Length.EqualTo (1));
				folder.Open (FolderAccess.ReadOnly);
				using var retained = folder.GetMessage (shared);
				Assert.That (retained.Subject, Is.EqualTo ("shared"));
				folder.Delete ();
				parent.Delete ();
				Assert.That (local.CreateFolder ("Later").Id, Is.GreaterThan (parent.Id));
				Assert.That (Directory.GetFiles (root.FullName, "*.eml", SearchOption.AllDirectories), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task BatchAppendAndReplacePreserveDatesAndMemberships (bool async)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-replace-");

			try {
				using var local = new LocalStore (root.FullName);
				local.Connect ("localhost");
				IMailFolder inbox = local.Inbox;
				IMailFolder other = local.CreateFolder ("Saved");
				inbox.Open (FolderAccess.ReadWrite);
				using var first = new MimeMessage { Subject = "first", Body = new TextPart ("plain") { Text = "one" } };
				using var second = new MimeMessage { Subject = "second", Body = new TextPart ("plain") { Text = "two" } };
				var date = new DateTimeOffset (1995, 5, 6, 12, 34, 56, TimeSpan.FromHours (3)).AddTicks (1234);
				var batch = new IAppendRequest[] { new AppendRequest (first, MessageFlags.Seen, date.AddDays (1)), new AppendRequest (second, MessageFlags.None, date) };
				var ids = async ? await inbox.AppendAsync (FormatOptions.Default, batch) : inbox.Append (FormatOptions.Default, batch);
				Assert.That (ids.Select (id => id.Id), Is.EqualTo (new uint[] { 1, 2 }));
				var sorted = local.ReadSortedPage (LocalMailbox.Inbox, MailSortField.Date, false, 0, 2);
				Assert.That (sorted[0].Subject, Is.EqualTo ("second"));
				Assert.That (sorted[0].Received, Is.EqualTo (date));
				var copy = inbox.CopyTo (ids[0], other)!.Value;
				var request = new ReplaceRequest (second, MessageFlags.Deleted, date) { Destination = other };
				var replacement = async ? await inbox.ReplaceAsync (FormatOptions.Default, 0, request) : inbox.Replace (FormatOptions.Default, ids[0], request);
				Assert.That (inbox.Count, Is.EqualTo (1));
				other.Open (FolderAccess.ReadOnly);
				var results = other.Fetch (0, -1, MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.UniqueId);
				Assert.That (results[0].UniqueId, Is.EqualTo (copy));
				Assert.That (results[0].Flags, Is.EqualTo (MessageFlags.Seen));
				Assert.That (results[1].UniqueId, Is.EqualTo (replacement));
				Assert.That (results[1].InternalDate, Is.EqualTo (date));
				Assert.That (results[1].Flags, Is.EqualTo (MessageFlags.Deleted));
				using var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "archive.db")};Pooling=False");
				db.Open ();
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "CREATE TRIGGER reject_second BEFORE INSERT ON emails WHEN NEW.subject='second' BEGIN SELECT RAISE(ABORT,'test failure'); END";
				cmd.ExecuteNonQuery ();
				Assert.Throws<SqliteException> (() => inbox.Append (FormatOptions.Default, batch));
				Assert.Throws<SqliteException> (() => inbox.Replace (FormatOptions.Default, ids[1], new ReplaceRequest (second)));
				Assert.That (inbox.Search (SearchQuery.All), Is.EqualTo (new[] { ids[1] }));
				Assert.That (Directory.GetFiles (root.FullName, "*.eml", SearchOption.AllDirectories), Has.Length.EqualTo (3));
				var sameFolder = new ReplaceRequest (first, MessageFlags.Seen, date);
				var newUid = async ? await inbox.ReplaceAsync (FormatOptions.Default, ids[1], sameFolder) :
					inbox.Replace (FormatOptions.Default, 0, sameFolder);
				Assert.That (newUid!.Value.Id, Is.EqualTo (3));
				Assert.That (inbox.Count, Is.EqualTo (1));
				Assert.That (inbox.Search (SearchQuery.Seen), Is.EqualTo (new[] { newUid.Value }));
				using var reopened = new LocalStore (root.FullName);
				Assert.That (reopened.ReadPage ().Single ().Received, Is.EqualTo (date));
			} finally {
				root.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task LocalSessionIsPreauthenticatedAndDisconnectClosesFolders (bool async)
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-local-session-");

			try {
				using IMailStore store = new LocalStore (root.FullName);
				Assert.That (store.IsAuthenticated || store.IsConnected, Is.False);
				Assert.Throws<OperationCanceledException> (() => store.Connect ("localhost", cancellationToken: new CancellationToken (true)));
				Assert.Throws<ServiceNotConnectedException> (() => _ = store.Inbox);
				var events = new List<string> ();
				store.Connected += (_, _) => events.Add ("connected");
				store.Authenticated += (_, _) => events.Add ("authenticated");
				store.Disconnected += (_, _) => events.Add ("disconnected");
				using var unused = new MemoryStream ();

				if (async) {
					await store.ConnectAsync (unused, "test.invalid");
					await store.AuthenticateAsync ("ignored", "not-an-encryption-key");
				} else {
					store.Connect (unused, "test.invalid");
					store.Authenticate ("ignored", "not-an-encryption-key");
				}

				Assert.That (store.IsAuthenticated && store.IsConnected, Is.True);
				Assert.That (store.IsEncrypted || store.IsSecure, Is.False);
				var ns = store.PersonalNamespaces.Single ();
				var top = store.GetFolder (ns);
				Assert.That (top.CanOpen, Is.False);
				foreach (var (role, attribute) in new[] {
					(SpecialFolder.Drafts, FolderAttributes.Drafts),
					(SpecialFolder.Sent, FolderAttributes.Sent),
					(SpecialFolder.Archive, FolderAttributes.Archive),
					(SpecialFolder.Trash, FolderAttributes.Trash),
					(SpecialFolder.Junk, FolderAttributes.Junk)
				}) {
					var folder = store.GetFolder (role);
					Assert.That (folder, Is.SameAs (store.GetFolder (role == SpecialFolder.Junk ? "Junk Mail" : role.ToString ())));
					Assert.That (folder!.Attributes.HasFlag (attribute), Is.True);
					Assert.Throws<InvalidOperationException> (() => folder.Delete ());
					Assert.Throws<InvalidOperationException> (() => folder.Rename (top, "Renamed"));
				}

				var parent = async ? await top.CreateAsync ("Projects", true) : top.Create ("Projects", true);
				var child = async ? await parent!.CreateAsync ("2026", true) : parent!.Create ("2026", true);
				Assert.That (store.GetFolder ("Projects/2026"), Is.SameAs (child));
				Assert.That (child!.ParentFolder, Is.SameAs (parent));
				Assert.That (store.GetFolders (ns).Contains (child), Is.True);
				Assert.That (parent.GetSubfolders (false).Single (), Is.SameAs (child));

				if (async)
					await child.OpenAsync (FolderAccess.ReadOnly);
				else
					child.Open (FolderAccess.ReadOnly);

				Assert.That (child.IsOpen, Is.True);
				Assert.Throws<NotSupportedException> (() => child.GetQuota ());

				if (async)
					await store.DisconnectAsync (true);
				else
					store.Disconnect (true);

				Assert.That (events, Is.EqualTo (new[] { "connected", "authenticated", "disconnected" }));
				Assert.That (store.IsAuthenticated || store.IsConnected || child.IsOpen, Is.False);
				Assert.That (unused.CanRead, Is.True);
				Assert.Throws<ServiceNotConnectedException> (() => child.Open (FolderAccess.ReadWrite));
				store.Connect ("localhost");
				Assert.That (child.IsOpen, Is.False);
				store.Dispose ();
				Assert.Throws<ObjectDisposedException> (() => store.Connect ("localhost"));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public async Task FilingAndExpungingKeepCopiesIndependent ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-local-filing-");

			try {
				using IMailStore store = new LocalStore (root.FullName);
				store.Connect ("localhost");
				var inbox = store.Inbox;
				var saved = (await inbox.CreateAsync ("Saved", true))!;
				inbox.Open (FolderAccess.ReadWrite);
				using var mime = new MimeMessage { Subject = "memo", Body = new TextPart ("plain") { Text = "contents" } };
				var uid = (await inbox.AppendAsync (mime, MessageFlags.Seen))!.Value;
				var copy = inbox.CopyTo (uid, saved)!.Value;
				await inbox.AddFlagsAsync (uid, MessageFlags.Deleted, true);
				Assert.That (await inbox.SearchAsync (SearchQuery.Deleted), Is.EqualTo (new[] { uid }));
				saved.Open (FolderAccess.ReadOnly);
				var summary = (await saved.FetchAsync (new[] { copy }, MessageSummaryItems.Flags | MessageSummaryItems.Envelope)).Single ();
				Assert.That (summary.Flags, Is.EqualTo (MessageFlags.Seen));
				Assert.That (summary.Envelope!.Subject, Is.EqualTo ("memo"));
				Assert.Throws<FolderNotOpenException> (() => saved.AddFlags (copy, MessageFlags.Deleted, true));
				await inbox.ExpungeAsync (new[] { uid });
				Assert.That (inbox.Count, Is.Zero);
				using var message = await saved.GetMessageAsync (copy);
				Assert.That (message.Subject, Is.EqualTo ("memo"));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public async Task LocalUidReadsSurviveReopenAndRejectOtherGenerations ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-local-uid-");

			try {
				var bytes = "From: sender@example.org\r\nSubject: memo\r\n\r\none\ntwo"u8.ToArray ();
				UniqueId original;

				using (var local = new LocalStore (root.FullName)) {
					using var input = new MemoryStream (bytes);
					var row = local.Import (input);
					IMailStore store = local;
					await store.ConnectAsync ("localhost");
					var folder = store.Inbox;
					await folder.OpenAsync (FolderAccess.ReadOnly);
					original = new UniqueId (folder.UidValidity, (uint) row.Uid);
					Assert.That (folder.UidNext!.Value.Id, Is.EqualTo (original.Id + 1));
					Assert.That (folder.Count, Is.EqualTo (1));
				}

				using IMailStore reopened = new LocalStore (root.FullName);
				reopened.Connect ("localhost");
				var inbox = reopened.Inbox;
				inbox.Open (FolderAccess.ReadOnly);
				Assert.That (inbox.UidValidity, Is.EqualTo (original.Validity));
				using var stream = await inbox.GetStreamAsync (original);
				using var copy = new MemoryStream ();
				await stream.CopyToAsync (copy);
				Assert.That (copy.ToArray (), Is.EqualTo (bytes));
				using var mime = inbox.GetMessage (0);
				Assert.That (mime.Subject, Is.EqualTo ("memo"));
				Assert.That (inbox.Unread, Is.EqualTo (1));
				Assert.Throws<ArgumentException> (() => inbox.GetMessage (new UniqueId (original.Validity + 1, original.Id)));
			} finally {
				root.Delete (true);
			}
		}
	}
}
