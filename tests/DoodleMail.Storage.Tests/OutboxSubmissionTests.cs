// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class OutboxSubmissionTests
	{
		string root = null!;
		LocalStore store = null!;
		readonly Guid account = Guid.NewGuid ();

		[SetUp]
		public void SetUp ()
		{
			root = Path.Combine (TestContext.CurrentContext.TestDirectory, "outbox-" + Guid.NewGuid ().ToString ("N"));
			store = new LocalStore (root);
		}

		[TearDown]
		public void TearDown ()
		{
			store.Dispose ();
			Directory.Delete (root, true);
		}

		static MemoryStream Message ()
		{
			return new MemoryStream ("Subject: queue test\r\n\r\noriginal"u8.ToArray ());
		}

		[Test]
		public void ReadReceiptDecisionsSurviveReopenWithoutAnotherSubmission ()
		{
			using var message = Message ();
			store.DecideReadReceipt (account, "declined", null);
			store.DecideReadReceipt (account, "approved", message);
			using var reopened = new LocalStore (root);
			foreach (var key in new[] { "declined", "approved" }) {
				Assert.That (reopened.HasReadReceiptDecision (account, key), Is.True);
				message.Position = 0;
				reopened.DecideReadReceipt (account, key, message);
			}
			Assert.That (reopened.ReadPage (mailbox: LocalMailbox.Outbox), Has.Count.EqualTo (1));
		}

		[Test]
		public void CommittedSchedulesSurviveReopenAndOnlyDueMessagesCanBeClaimed ()
		{
			using var observer = new LocalStore (root);
			using var message = Message ();
			var due = DateTimeOffset.UtcNow.AddDays (1).ToOffset (TimeSpan.FromHours (3));
			int signals = 0;
			store.SubmissionQueued += (_, _) => {
				signals++;
				Assert.That (observer.NextSubmissionTime (), Is.Not.Null);
			};
			var future = store.Queue (account, message, due);
			Assert.That (observer.ClaimDueSubmission (due.AddTicks (-1)), Is.Null);
			Assert.Throws<InvalidOperationException> (() => observer.CompleteSubmission (future.EmailId));
			Assert.That (observer.NextSubmissionTime (), Is.EqualTo (due));

			message.Position = 0;
			var immediate = store.Queue (account, message);
			Assert.That (signals, Is.EqualTo (2));
			Assert.That (observer.ClaimDueSubmission (DateTimeOffset.UtcNow)?.EmailId, Is.EqualTo (immediate.EmailId));
			Assert.That (observer.ClaimDueSubmission (due), Is.EqualTo (new OutboxSubmission (future.EmailId, account, due, null, true)));
			Assert.That (observer.NextSubmissionTime (), Is.Null);
			Assert.Throws<InvalidOperationException> (() => store.Outbox.Delete (future.Uid));
			Assert.Throws<InvalidOperationException> (() => store.RetrySubmission (future.EmailId));
			observer.CompleteSubmission (future.EmailId);
			Assert.That (store.GetSubmission (future.EmailId), Is.Null);
			Assert.That (store.ReadPage (mailbox: LocalMailbox.Outbox).Single ().EmailId, Is.EqualTo (immediate.EmailId));
			var filed = store.ReadPage (mailbox: LocalMailbox.Sent).Single ();
			Assert.That ((filed.EmailId, filed.Unread), Is.EqualTo ((future.EmailId, false)));
			using var raw = store.OpenMessage (filed.EmailId);
			using var saved = new MemoryStream ();
			raw.CopyTo (saved);
			Assert.That (saved.ToArray (), Is.EqualTo (message.ToArray ()));
		}

		[Test]
		public void UndoAndSendNowAffectOnlyTheSelectedPendingSubmission ()
		{
			using var first = Message ();
			using var second = Message ();
			var delay = TimeSpan.FromMinutes (1);
			var start = DateTimeOffset.UtcNow;
			var canceled = store.QueueAfter (account, first, delay, null, null);
			var released = store.QueueAfter (account, second, delay, null, null);
			using var observer = new LocalStore (root);

			Assert.That (canceled.SendAt, Is.GreaterThanOrEqualTo (start + delay));
			Assert.That (observer.ClaimDueSubmission (canceled.SendAt.AddTicks (-1)), Is.Null);
			Assert.That (store.TryCancelSubmission (canceled.Row.EmailId, canceled.SendAt), Is.True);
			Assert.That (observer.GetSubmission (canceled.Row.EmailId), Is.Null);
			Assert.That (observer.ReadPage (mailbox: LocalMailbox.Outbox).Single ().EmailId, Is.EqualTo (released.Row.EmailId));
			Assert.That (observer.NextSubmissionTime (), Is.EqualTo (released.SendAt));

			int signals = 0;
			store.SubmissionQueued += (_, _) => signals++;
			Assert.That (store.TrySendNow (released.Row.EmailId, released.SendAt), Is.True);
			Assert.That (signals, Is.EqualTo (1));
			Assert.That (store.TryCancelSubmission (released.Row.EmailId, released.SendAt), Is.False);
			Assert.That (observer.ClaimDueSubmission (DateTimeOffset.UtcNow)?.EmailId, Is.EqualTo (released.Row.EmailId));
			Assert.That (observer.ClaimDueSubmission (DateTimeOffset.MaxValue), Is.Null);
		}

		[Test]
		public void CountdownCannotCancelClaimedMailOrRetryAnUnconfirmedSend ()
		{
			using var message = Message ();
			var (row, deadline) = store.QueueAfter (account, message, TimeSpan.FromSeconds (10), null, null);
			using var dispatcher = new LocalStore (root);

			Assert.That (dispatcher.ClaimDueSubmission (deadline)?.EmailId, Is.EqualTo (row.EmailId));
			Assert.That (store.TryCancelSubmission (row.EmailId, deadline), Is.False);
			Assert.That (store.TrySendNow (row.EmailId, deadline), Is.False);
			dispatcher.FailSubmission (row.EmailId, "Delivery interrupted");
			Assert.That (store.TryCancelSubmission (row.EmailId, deadline), Is.False);
			Assert.That (store.TrySendNow (row.EmailId, deadline), Is.False);
			Assert.That (dispatcher.GetSubmission (row.EmailId)?.Error, Is.EqualTo ("Delivery interrupted"));
			Assert.That (dispatcher.ClaimDueSubmission (DateTimeOffset.MaxValue), Is.Null);
		}

		[Test]
		public async Task CompetingDispatchersCannotShareAClaimAndRecoveryRequiresExplicitRetry ()
		{
			using var message = Message ();
			var row = store.Queue (account, message);
			using var other = new LocalStore (root);
			var claims = await Task.WhenAll (new[] { store, other }.Select (s => Task.Run (() => s.ClaimDueSubmission (DateTimeOffset.UtcNow))));
			Assert.That (claims.Count (c => c != null), Is.EqualTo (1));

			using var reopened = new LocalStore (root);
			Assert.That (reopened.GetSubmission (row.EmailId)?.Claimed, Is.True, "Opening a reader must not recover an active claim.");
			reopened.RecoverSubmissions ();
			Assert.That (reopened.GetSubmission (row.EmailId)?.Error, Does.Contain ("unknown"));
			Assert.That (reopened.ClaimDueSubmission (DateTimeOffset.MaxValue), Is.Null);
			int signals = 0;
			reopened.SubmissionQueued += (_, _) => {
				Assert.That (other.GetSubmission (row.EmailId)?.Error, Is.Null);
				signals++;
			};
			reopened.RetrySubmission (row.EmailId);
			Assert.That (signals, Is.EqualTo (1));
			Assert.That (other.ClaimDueSubmission (DateTimeOffset.UtcNow)?.EmailId, Is.EqualTo (row.EmailId));
			other.FailSubmission (row.EmailId, "Authentication failed");
			reopened.RecoverSubmissions ();
			Assert.That (store.GetSubmission (row.EmailId)?.Error, Is.EqualTo ("Authentication failed"));
			Assert.That (store.NextSubmissionTime (), Is.Null);
			store.Outbox.Delete (row.Uid);
			Assert.That (other.GetSubmission (row.EmailId), Is.Null);
		}

		[Test]
		public void FilingFailureRollsBackTheDequeueWithoutResending ()
		{
			using var message = Message ();
			var row = store.Queue (account, message);
			store.ClaimDueSubmission (DateTimeOffset.UtcNow);
			using (var db = new SqliteConnection ($"Data Source={Path.Combine (root, "archive.db")};Pooling=False")) {
				db.Open ();
				using var cmd = db.CreateCommand ();
				cmd.CommandText = "UPDATE mailboxes SET next_uid=4294967296 WHERE id=$sent";
				cmd.Parameters.AddWithValue ("$sent", LocalMailbox.Sent);
				cmd.ExecuteNonQuery ();
			}
			Assert.Throws<SqliteException> (() => store.CompleteSubmission (row.EmailId));
			using var reopened = new LocalStore (root);
			Assert.That (reopened.GetSubmission (row.EmailId)?.Claimed, Is.True);
			Assert.That (reopened.ReadPage (mailbox: LocalMailbox.Outbox).Single ().EmailId, Is.EqualTo (row.EmailId));
			Assert.That (reopened.ReadPage (mailbox: LocalMailbox.Sent), Is.Empty);
			Assert.That (reopened.ClaimDueSubmission (DateTimeOffset.MaxValue), Is.Null);
		}

	}
}
