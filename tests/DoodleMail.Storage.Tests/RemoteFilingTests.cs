// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class RemoteFilingTests
	{
		string root = null!;
		LocalStore store = null!;
		readonly Guid account = Guid.NewGuid ();

		[SetUp]
		public void SetUp ()
		{
			root = Path.Combine (TestContext.CurrentContext.TestDirectory, "remote-filing-" + Guid.NewGuid ().ToString ("N"));
			store = new LocalStore (root);
		}

		[TearDown]
		public void TearDown ()
		{
			store.Dispose ();
			Directory.Delete (root, true);
		}

		static MemoryStream Message () => new MemoryStream ("Subject: filing\r\n\r\nbody"u8.ToArray ());

		[Test]
		public void LocalAutosaveConsumesOnlyCapturedMembershipAndStaleSendRollsBack ()
		{
			using var first = Message ();
			using var next = Message ();
			using var send = Message ();
			var drafts = store.GetFolder (LocalMailbox.Drafts);
			var target = new ReplyTarget (null, account, "Inbox", 42, 1);
			var row = store.SaveReplyDraft (account, first, false, target);
			long copy = drafts.CopyTo (row.Uid, drafts);
			var original = new DraftRevision (row.EmailId, row.Uid);

			Assert.That (store.GetDraftAccount (row.EmailId, copy), Is.Null);
			Assert.That (store.GetDraftReplyTarget (new DraftRevision (row.EmailId, copy)), Is.Null);
			var replacement = store.SaveReplyDraft (account, next, false, target, original, null);
			Assert.Throws<InvalidOperationException> (() => store.Queue (account, send, DateTimeOffset.Now, target, original));

			Assert.That (store.ReadPage (mailbox: LocalMailbox.Outbox), Is.Empty);
			Assert.That (store.ReadPage (mailbox: LocalMailbox.Drafts).Select (r => r.Uid), Is.EquivalentTo (new[] { copy, replacement.Uid }));
			Assert.That (store.GetDraftReplyTarget (new DraftRevision (replacement.EmailId, replacement.Uid)), Is.EqualTo (target));
			using var bytes = store.OpenMessage (row.EmailId);
			Assert.That (bytes.Length, Is.EqualTo (first.Length));
			Assert.That (Directory.EnumerateFiles (Path.Combine (root, "messages"), "*", SearchOption.AllDirectories).Count (), Is.EqualTo (2));
		}

		[Test]
		public void ObsoleteUploadsWaitForLatestRevisionEvenAcrossAccountChangeAndRestart ()
		{
			using var one = Message ();
			using var two = Message ();
			using var three = Message ();
			using var four = Message ();
			var external = new DraftRevision (Guid.Empty, 0, account, "Original", 17, 5);
			var secondAccount = Guid.NewGuid ();

			var first = store.SaveReplyDraft (account, one, true, null, external, "Old drafts");
			Assert.That (store.BeginDraftUpload (first.EmailId, "Wrong"), Is.EqualTo (("Old drafts", false)));
			var second = store.SaveReplyDraft (secondAccount, two, true, null, new DraftRevision (first.EmailId, first.Uid), "Project drafts");
			store.CompleteDraftUpload (first.EmailId, 99, 15);
			Assert.That (store.GetDraftCleanup (), Is.Empty);
			var third = store.SaveReplyDraft (secondAccount, three, true, null, new DraftRevision (second.EmailId, second.Uid, secondAccount, "Project drafts"), "Other");
			Assert.That (store.BeginDraftUpload (second.EmailId, "Wrong"), Is.Null);
			Assert.That (store.GetRemoteDrafts ().Single ().EmailId, Is.EqualTo (third.EmailId));

			using var reopened = new LocalStore (root);
			Assert.That (reopened.BeginDraftUpload (third.EmailId, "Wrong"), Is.EqualTo (("Other", false)));
			Assert.That (reopened.GetDraftCleanup (), Is.Empty);
			reopened.CompleteDraftUpload (third.EmailId, 88, 46);
			Assert.That (reopened.GetDraftCleanup (), Is.EquivalentTo (new[] { external, new DraftRevision (Guid.Empty, 0, account, "Old drafts", 99, 15) }));
			foreach (var revision in reopened.GetDraftCleanup ())
				reopened.CompleteDraftCleanup (revision);

			// A still-open composer holds its local identity even after the dispatcher has filed it.
			var last = new DraftRevision (third.EmailId, third.Uid);
			var queued = reopened.Queue (account, four, DateTimeOffset.MaxValue, null, last);
			Assert.That (store.GetSubmission (queued.EmailId)!.Accepted, Is.False);
			Assert.That (store.GetDraftCleanup ().Single (), Is.EqualTo (new DraftRevision (Guid.Empty, 0, secondAccount, "Other", 88, 46)));
		}

		[Test]
		public void ServerSelectionBeforeAppendCompletionTransfersOlderCleanupToActualSuccessor ()
		{
			using var first = Message ();
			using var next = Message ();
			var older = new DraftRevision (Guid.Empty, 0, account, "Drafts", 7, 1);
			var original = store.SaveReplyDraft (account, first, true, null, older, "Drafts");
			store.BeginDraftUpload (original.EmailId, null);
			var justAppended = older with { RemoteUid = 2 };
			var successor = store.SaveReplyDraft (account, next, true, null, justAppended, "Drafts");

			store.CompleteDraftUpload (original.EmailId, 7, 2);
			Assert.That (store.GetRemoteDrafts ().Single ().EmailId, Is.EqualTo (successor.EmailId));
			Assert.That (store.GetDraftCleanup (), Is.Empty);
			store.BeginDraftUpload (successor.EmailId, null);
			store.CompleteDraftUpload (successor.EmailId, 7, 3);
			Assert.That (store.GetDraftCleanup (), Is.EquivalentTo (new[] { older, justAppended }));
		}

		[Test]
		public void InterruptedDraftUploadKeepsFirstKnownMappingAfterReopen ()
		{
			using var draft = Message ();
			using var send = Message ();
			var row = store.QueueRemoteDraft (account, draft);
			Assert.That (store.BeginDraftUpload (row.EmailId, "Original"), Is.EqualTo (("Original", false)));
			using var reopened = new LocalStore (root);
			Assert.That (reopened.BeginDraftUpload (row.EmailId, "Remapped"), Is.EqualTo (("Original", true)));

			reopened.CompleteDraftUpload (row.EmailId, 0, 0);
			reopened.Queue (account, send, DateTimeOffset.MaxValue, null, new DraftRevision (row.EmailId, row.Uid));
			Assert.That (reopened.GetDraftCleanup (), Is.Empty, "No APPENDUID: never guess which UID the marker belongs to.");
		}

		[Test]
		public void FailedStagingRollsBackConsumptionAndCleanupDependency ()
		{
			using var first = Message ();
			using var next = Message ();
			var original = new DraftRevision (Guid.Empty, 0, account, "Drafts", 50, 2);
			var row = store.SaveReplyDraft (account, first, true, null, original, "Drafts");
			using var db = new SqliteConnection ($"Data Source={Path.Combine (root, "archive.db")};Pooling=False");

			db.Open ();
			using var cmd = db.CreateCommand ();
			cmd.CommandText = "CREATE TRIGGER fail_stage BEFORE INSERT ON remote_drafts BEGIN SELECT RAISE(ABORT,'fail staging'); END;";
			cmd.ExecuteNonQuery ();
			Assert.Throws<SqliteException> (() => store.SaveReplyDraft (account, next, true, null, new DraftRevision (row.EmailId, row.Uid), "New"));
			Assert.That (store.GetRemoteDrafts ().Single ().EmailId, Is.EqualTo (row.EmailId));
			Assert.That (store.GetDraftCleanup (), Is.Empty);
			store.BeginDraftUpload (row.EmailId, null);
			store.CompleteDraftUpload (row.EmailId, 50, 3);
			Assert.That (store.GetDraftCleanup ().Single (), Is.EqualTo (original));
		}

		[Test]
		public void RemoteReplyAssociationRequiresExactAppendReceiptNotCopiedHeaderOrMapping ()
		{
			using var message = Message ();
			using var send = Message ();
			var target = new ReplyTarget (null, account, "Inbox", 42, 1);
			var row = store.SaveReplyDraft (account, message, true, target, null, "Drafts");
			var original = new DraftRevision (Guid.Empty, 0, account, "Drafts", 11, 3);

			store.BeginDraftUpload (row.EmailId, null);
			store.CompleteDraftUpload (row.EmailId, 11, 3);
			Assert.That (store.GetDraftReplyTarget (original), Is.EqualTo (target));
			Assert.That (store.GetDraftReplyTarget (original with { RemoteUid = 4 }), Is.Null);
			Assert.That (store.GetDraftReplyTarget (original with { Validity = 12 }), Is.Null);
			Assert.That (store.GetDraftReplyTarget (original with { RemoteFolder = "Copy" }), Is.Null);
			Assert.That (store.GetDraftReplyTarget (original with { RemoteAccount = Guid.NewGuid () }), Is.Null);
			store.Queue (account, send, DateTimeOffset.Now, target, original);
			Assert.That (store.GetDraftReplyTarget (original), Is.Null);
			Assert.That (store.GetDraftCleanup ().Single (), Is.EqualTo (original));
		}

		[Test]
		public void DraftSignalSeesCommittedWorkAndCompletionSurvivesReopen ()
		{
			using var message = Message ();
			Guid? notified = null;
			store.SubmissionQueued += (_, _) => {
				using var observer = new LocalStore (root);
				var draft = observer.GetRemoteDrafts ().Single ();
				Assert.That (draft.AccountId, Is.EqualTo (account));
				Assert.That (observer.ReadPage (mailbox: LocalMailbox.Drafts).Single ().EmailId, Is.EqualTo (draft.EmailId));
				notified = draft.EmailId;
			};
			var staged = store.QueueRemoteDraft (account, message);
			Assert.That (notified, Is.EqualTo (staged.EmailId));
			using var reopened = new LocalStore (root);
			Assert.Throws<InvalidOperationException> (() => reopened.CompleteRemoteFiling (staged.EmailId, false));
			reopened.CompleteRemoteFiling (staged.EmailId, true);
			Assert.That (store.GetRemoteDrafts (), Is.Empty);
			Assert.That (store.ReadPage (mailbox: LocalMailbox.Drafts), Is.Empty);
			Assert.Throws<FileNotFoundException> (() => store.OpenMessage (staged.EmailId));
		}

		[Test]
		public void StagingFailureLeavesNoMembershipFileOrSignal ()
		{
			using var db = new SqliteConnection ($"Data Source={Path.Combine (root, "archive.db")};Pooling=False");
			db.Open ();
			using var cmd = db.CreateCommand ();
			cmd.CommandText = "CREATE TRIGGER fail_stage BEFORE INSERT ON remote_drafts BEGIN SELECT RAISE(ABORT,'fail staging'); END;";
			cmd.ExecuteNonQuery ();
			using var message = Message ();
			store.SubmissionQueued += (_, _) => Assert.Fail ("A failed transaction must not wake the dispatcher.");
			Assert.Throws<SqliteException> (() => store.QueueRemoteDraft (account, message));
			Assert.That (store.GetRemoteDrafts (), Is.Empty);
			Assert.That (store.ReadPage (mailbox: LocalMailbox.Drafts), Is.Empty);
			Assert.That (Directory.EnumerateFiles (Path.Combine (root, "messages"), "*", SearchOption.AllDirectories), Is.Empty);
		}

		[TestCase (true)]
		[TestCase (false)]
		public void RemovingOriginalDraftCancelsWorkWithoutTouchingSameFolderCopy (bool move)
		{
			using var message = Message ();
			var staged = store.QueueRemoteDraft (account, message);
			var drafts = store.GetFolder (LocalMailbox.Drafts);
			var copy = drafts.CopyTo (staged.Uid, drafts);
			if (move)
				drafts.MoveTo (staged.Uid, store.GetFolder (LocalMailbox.Inbox));
			else
				drafts.Delete (staged.Uid);
			Assert.That (store.GetRemoteDrafts (), Is.Empty);
			store.CompleteRemoteFiling (staged.EmailId, true);
			Assert.That (store.ReadPage (mailbox: LocalMailbox.Drafts).Single ().Uid, Is.EqualTo (copy));
			using var bytes = store.OpenMessage (staged.EmailId);
			Assert.That (bytes.Length, Is.EqualTo (message.Length));
		}

		[TestCase (true)]
		[TestCase (false)]
		public void RemoteSentRequiresAcceptanceAndPreservesOnlyIndependentCopies (bool keepCopy)
		{
			using var message = Message ();
			var queued = store.Queue (account, message);
			if (keepCopy)
				store.Outbox.CopyTo (queued.Uid, store.GetFolder (LocalMailbox.Drafts));
			Assert.Throws<InvalidOperationException> (() => store.CompleteRemoteFiling (queued.EmailId, false));
			store.ClaimDueSubmission (DateTimeOffset.MaxValue);
			Assert.Throws<InvalidOperationException> (() => store.CompleteRemoteFiling (queued.EmailId, false));
			store.MarkSubmissionAccepted (queued.EmailId);
			store.CompleteRemoteFiling (queued.EmailId, true);
			Assert.That (store.GetSubmission (queued.EmailId)?.Accepted, Is.True);
			store.CompleteRemoteFiling (queued.EmailId, false);
			Assert.That (store.GetSubmission (queued.EmailId), Is.Null);
			Assert.That (store.ReadPage (mailbox: LocalMailbox.Outbox), Is.Empty);
			Assert.That (store.ReadPage (mailbox: LocalMailbox.Sent), Is.Empty);
			if (keepCopy) {
				Assert.That (store.ReadPage (mailbox: LocalMailbox.Drafts).Single ().EmailId, Is.EqualTo (queued.EmailId));
				using var bytes = store.OpenMessage (queued.EmailId);
				Assert.That (bytes.Length, Is.EqualTo (message.Length));
			} else {
				Assert.Throws<FileNotFoundException> (() => store.OpenMessage (queued.EmailId));
			}
		}
	}
}
