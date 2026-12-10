// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Search;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ReplyTargetTests
	{
		readonly Guid sender = Guid.NewGuid ();
		readonly ReplyTarget imap = new ReplyTarget (null, Guid.NewGuid (), "Projects/Uno", 428, uint.MaxValue);
		string root = null!;
		LocalStore store = null!;

		[SetUp]
		public void SetUp ()
		{
			root = Path.Combine (TestContext.CurrentContext.TestDirectory, "reply-" + Guid.NewGuid ().ToString ("N"));
			store = new LocalStore (root);
		}

		[TearDown]
		public void TearDown ()
		{
			store.Dispose ();
			Directory.Delete (root, true);
		}

		static MemoryStream Message () => new MemoryStream ("Message-Id: <shared@example.test>\r\nSubject: sample\r\n\r\nbody"u8.ToArray ());

		[Test]
		public void AcceptedReplyUpdatesOnlyTheOriginalMembershipAndItsFutureCopies ()
		{
			using var original = Message ();
			using var reply = Message ();
			store.Connect ("localhost");
			var inbox = store.Inbox;
			var row = inbox.Import (original);
			var copy = inbox.CopyTo (row.Uid, inbox);
			var uid = new UniqueId (inbox.UidValidity, (uint) row.Uid);
			var target = new ReplyTarget (inbox.Id, null, null, uid.Validity, uid.Id);
			var queued = store.Queue (sender, reply, DateTimeOffset.UtcNow, target);

			inbox.Open (FolderAccess.ReadWrite);
			inbox.AddFlags (uid, MessageFlags.Flagged, true);
			store.ClaimDueSubmission (DateTimeOffset.MaxValue);
			Assert.That (inbox.Search (SearchQuery.Answered), Is.Empty);
			Assert.That (store.AcceptSubmission (queued.EmailId), Is.EqualTo (target));
			Assert.That (inbox.Search (SearchQuery.Answered), Is.EqualTo (new[] { uid }));
			Assert.That (inbox.Fetch (0, 0, MessageSummaryItems.Flags).Single ().Flags, Is.EqualTo (MessageFlags.Answered | MessageFlags.Flagged));
			Assert.That (inbox.ReadRows ([copy]).Single ().Answered, Is.False);

			var copiedAfter = inbox.CopyTo (row.Uid, inbox);
			inbox.RemoveFlags (uid, MessageFlags.Answered, true);
			Assert.That (inbox.ReadRows ([row.Uid]).Single ().Answered, Is.False);
			Assert.That (inbox.ReadRows ([copiedAfter]).Single ().Answered, Is.True);
		}

		[Test]
		public void StaleGenerationCannotFlagAnotherMembership ()
		{
			using var original = Message ();
			using var reply = Message ();
			var row = store.Import (original);
			var inbox = store.GetFolder (LocalMailbox.Inbox);
			var stale = new ReplyTarget (inbox.Id, null, null, inbox.UidValidity + 1, (uint) row.Uid);
			var queued = store.Queue (sender, reply, DateTimeOffset.UtcNow, stale);

			store.ClaimDueSubmission (DateTimeOffset.MaxValue);
			Assert.That (store.AcceptSubmission (queued.EmailId), Is.Null);
			Assert.That (inbox.ReadRows ([row.Uid]).Single ().Answered, Is.False);
			Assert.That (store.GetSubmission (queued.EmailId)!.Accepted, Is.True);
		}

		[TestCase (true)]
		[TestCase (false)]
		public void RemoteAnswerOutlivesFilingButACompletedAnswerIsNotRequeued (bool completeBeforeFiling)
		{
			using var reply = Message ();
			var queued = store.Queue (sender, reply, DateTimeOffset.UtcNow, imap);

			Assert.That (store.GetPendingAnswered (), Is.Empty);
			store.ClaimDueSubmission (DateTimeOffset.MaxValue);
			store.FailSubmission (queued.EmailId, "not sent");
			Assert.Throws<InvalidOperationException> (() => store.MarkSubmissionAccepted (queued.EmailId));
			Assert.That (store.GetPendingAnswered (), Is.Empty);

			store.RetrySubmission (queued.EmailId);
			store.ClaimDueSubmission (DateTimeOffset.MaxValue);
			Assert.That (store.AcceptSubmission (queued.EmailId), Is.EqualTo (imap));
			if (completeBeforeFiling)
				store.CompleteAnswered (queued.EmailId);
			store.MarkSubmissionAccepted (queued.EmailId);
			store.CompleteRemoteFiling (queued.EmailId, false);

			using var reopened = new LocalStore (root);
			if (!completeBeforeFiling) {
				Assert.That (reopened.GetPendingAnswered ().Single (), Is.EqualTo ((queued.EmailId, imap)));
				reopened.CompleteAnswered (queued.EmailId);
			}
			Assert.That (store.GetPendingAnswered (), Is.Empty);
		}

		[Test]
		public void FailedRemoteFlagTransactionDoesNotCommitAcceptance ()
		{
			using var reply = Message ();
			var queued = store.Queue (sender, reply, DateTimeOffset.UtcNow, imap);
			using var db = new SqliteConnection ($"Data Source={Path.Combine (root, "archive.db")};Pooling=False");

			store.ClaimDueSubmission (DateTimeOffset.MaxValue);
			db.Open ();
			using var cmd = db.CreateCommand ();
			cmd.CommandText = "CREATE TRIGGER stop_flag BEFORE UPDATE ON reply_links BEGIN SELECT RAISE(ABORT,'fail'); END;";
			cmd.ExecuteNonQuery ();

			Assert.Throws<SqliteException> (() => store.AcceptSubmission (queued.EmailId));
			Assert.That (store.GetSubmission (queued.EmailId)!.Accepted, Is.False);
			Assert.That (store.GetPendingAnswered (), Is.Empty);
		}

		[TestCase (true)]
		[TestCase (false)]
		public void OnlyUploadedReplyDraftRetainsAccountScopedLookupAfterRemoval (bool upload)
		{
			using var draft = Message ();
			var staged = store.SaveReplyDraft (sender, draft, true, imap);

			Assert.That (store.GetDraftAccount (staged.EmailId), Is.EqualTo (sender));
			Assert.That (store.GetDraftReplyTarget (staged.EmailId, Guid.Empty), Is.EqualTo (imap));
			if (upload)
				store.CompleteRemoteFiling (staged.EmailId, true);
			else
				store.GetFolder (LocalMailbox.Drafts).Delete (staged.Uid);

			using var reopened = new LocalStore (root);
			Assert.That (reopened.GetDraftAccount (staged.EmailId), Is.Null);
			Assert.That (reopened.GetDraftReplyTarget (staged.EmailId, Guid.Empty), Is.Null);
			Assert.That (reopened.GetDraftReplyTarget (staged.EmailId, imap.AccountId!.Value), Is.Null);
			Assert.That (reopened.GetDraftReplyTarget (staged.EmailId, sender), Is.EqualTo (upload ? imap : null));
		}

		[Test]
		public void LocalDraftMustStillBeLiveAndCannotBeLookedUpAsARemoteDraft ()
		{
			using var draft = Message ();
			var row = store.SaveReplyDraft (sender, draft, false, imap);

			Assert.That (store.GetDraftReplyTarget (row.EmailId, sender), Is.Null);
			Assert.That (store.GetDraftReplyTarget (row.EmailId, Guid.Empty), Is.EqualTo (imap));
			Assert.That (store.GetDraftAccount (row.EmailId), Is.EqualTo (sender));
			store.Connect ("localhost");
			var drafts = store.GetFolder (LocalMailbox.Drafts);
			drafts.Open (FolderAccess.ReadWrite);
			drafts.AddFlags (new UniqueId (drafts.UidValidity, (uint) row.Uid), MessageFlags.Deleted, true);
			Assert.That (store.GetDraftAccount (row.EmailId), Is.Null);
			Assert.That (store.GetDraftReplyTarget (row.EmailId, Guid.Empty), Is.Null);
		}
	}
}
