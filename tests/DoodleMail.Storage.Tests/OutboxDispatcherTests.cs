// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using DoodleMail.Desktop;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class OutboxDispatcherTests
	{
		static MemoryStream Message ()
		{
			return new MemoryStream (Encoding.ASCII.GetBytes ("From: a@example.org\r\nTo: b@example.org\r\nSubject: test\r\n\r\nbody"));
		}

		[Test]
		public async Task DraftCleanupFailureRetriesAfterRestartWithoutAnotherAppendOrSend ()
		{
			var dir = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.TestDirectory, "draft-worker-" + Guid.NewGuid ().ToString ("N")));
			try {
				var account = Guid.NewGuid ();
				var previous = new DraftRevision (Guid.Empty, 0, account, "Old", 10, 77);
				using var store = new LocalStore (dir.FullName);
				using var message = Message ();
				using var timeout = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				using var stop = CancellationTokenSource.CreateLinkedTokenSource (timeout.Token);
				var failed = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
				var current = store.SaveReplyDraft (account, message, true, null, previous, "New");
				var worker = new OutboxDispatcher (store, dir.FullName, (_, _) => throw new AssertionException ("Draft sent"),
					(_, success) => { if (!success) failed.TrySetResult (); }, ex => ex is IOException,
					uploadDraft: (id, _, _) => {
						Assert.That (id, Is.EqualTo (current.EmailId));
						Assert.That (store.BeginDraftUpload (id, null), Is.EqualTo (("New", false)));
						Assert.That (store.GetDraftCleanup (), Is.Empty);
						return Task.FromResult<(uint, uint)?> ((11, 1));
					}, deleteDraft: (_, _) => throw new IOException ("Offline"));
				var work = worker.RunAsync (stop.Token);
				try {
					await failed.Task.WaitAsync (timeout.Token);
					Assert.That (store.GetRemoteDrafts (), Is.Empty);
					Assert.That (store.GetDraftCleanup ().Single (), Is.EqualTo (previous));
				} finally {
					stop.Cancel ();
					await work;
				}

				using var restart = CancellationTokenSource.CreateLinkedTokenSource (timeout.Token);
				var cleaned = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
				var resumed = new OutboxDispatcher (store, dir.FullName, (_, _) => throw new AssertionException ("Draft sent"),
					(_, success) => { if (success) cleaned.TrySetResult (); }, ex => ex is IOException,
					uploadDraft: (_, _, _) => throw new AssertionException ("Duplicate APPEND"), deleteDraft: (revision, _) => {
						Assert.That (revision, Is.EqualTo (previous));
						return Task.CompletedTask;
					});
				var recovery = resumed.RunAsync (restart.Token);
				try {
					await cleaned.Task.WaitAsync (timeout.Token);
					Assert.That (store.GetDraftCleanup (), Is.Empty);
				} finally {
					restart.Cancel ();
					await recovery;
				}
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public async Task QueuedMessageWakesDispatcherAndOnlyAcceptanceFilesIt ()
		{
			var dir = Directory.CreateTempSubdirectory ("doodlemail-delivery-");
			try {
				using var store = new LocalStore (dir.FullName);
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				var begun = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
				var accepted = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
				var filed = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
				var dispatcher = new OutboxDispatcher (store, dir.FullName, async (_, cancellationToken) => {
					begun.SetResult ();
					await accepted.Task.WaitAsync (cancellationToken);
				}, (_, sent) => { if (sent) filed.SetResult (); }, ex => ex is IOException);
				var work = dispatcher.RunAsync (stop.Token);
				try {
					using var message = Message ();
					var queued = store.Queue (Guid.NewGuid (), message);
					await begun.Task.WaitAsync (stop.Token);
					Assert.That (store.GetSubmission (queued.EmailId)?.Claimed, Is.True);
					Assert.That (store.GetFolder (LocalMailbox.Sent).Query ("", MailSortField.Date, false, default), Is.Empty);
					accepted.SetResult ();
					await filed.Task.WaitAsync (stop.Token);
					Assert.That (store.GetSubmission (queued.EmailId), Is.Null);
					Assert.That (store.GetFolder (LocalMailbox.Sent).Query ("", MailSortField.Date, false, default), Has.Length.EqualTo (1));
				} finally {
					stop.Cancel ();
					await work;
				}
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public async Task ReplyFromAnotherAccountRetriesOnlyTheOriginalFlagAfterRestart ()
		{
			var dir = Directory.CreateTempSubdirectory ("doodlemail-reply-");
			try {
				var sender = Guid.NewGuid ();
				var original = new ReplyTarget (null, Guid.NewGuid (), "Inbox", 27, 38);
				using var timeout = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				using (var store = new LocalStore (dir.FullName)) {
					using var message = Message ();
					var queued = store.Queue (sender, message, DateTimeOffset.UtcNow, original);
					var filed = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
					using var stop = CancellationTokenSource.CreateLinkedTokenSource (timeout.Token);
					var worker = new OutboxDispatcher (store, dir.FullName, (item, _) => {
						Assert.That (item.AccountId, Is.EqualTo (sender));
						Assert.That (store.GetPendingAnswered (), Is.Empty);
						return Task.CompletedTask;
					}, (_, ok) => { if (ok) filed.TrySetResult (); }, ex => ex is IOException, answerRemote: (target, _) => {
						Assert.That (target, Is.EqualTo (original));
						Assert.That (store.GetSubmission (queued.EmailId)?.Accepted, Is.True);
						throw new IOException ("Source account offline");
					});
					var running = worker.RunAsync (stop.Token);
					try {
						await filed.Task.WaitAsync (timeout.Token);
						Assert.That (store.GetSubmission (queued.EmailId), Is.Null);
						Assert.That (store.GetPendingAnswered ().Single ().Target, Is.EqualTo (original));
					} finally {
						stop.Cancel ();
						await running;
					}
				}

				using var reopened = new LocalStore (dir.FullName);
				using var restart = CancellationTokenSource.CreateLinkedTokenSource (timeout.Token);
				var marked = new TaskCompletionSource<ReplyTarget> (TaskCreationOptions.RunContinuationsAsynchronously);
				var resumed = new OutboxDispatcher (reopened, dir.FullName, (_, _) => throw new AssertionException ("Unexpected SMTP retry"),
					(_, _) => { }, ex => ex is IOException, answerRemote: (target, _) => Task.FromResult (target == original),
					answered: target => marked.TrySetResult (target));
				var recovery = resumed.RunAsync (restart.Token);
				try {
					Assert.That (await marked.Task.WaitAsync (timeout.Token), Is.EqualTo (original));
					Assert.That (reopened.GetPendingAnswered (), Is.Empty);
				} finally {
					restart.Cancel ();
					await recovery;
				}
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public async Task FilingFailureSurvivesRestartWithoutResubmissionOrBlockingOtherMail ()
		{
			var dir = Directory.CreateTempSubdirectory ("doodlemail-filing-");
			try {
				ArchiveRow first;
				using var timeout = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				using (var store = new LocalStore (dir.FullName)) {
					using var message = Message ();
					first = store.Queue (Guid.NewGuid (), message);
					using var db = new SqliteConnection ($"Data Source={Path.Combine (dir.FullName, "archive.db")};Pooling=False");
					db.Open ();
					using var cmd = db.CreateCommand ();
					cmd.CommandText = $"""
						CREATE TRIGGER block_filing BEFORE UPDATE OF mailbox ON memberships
						WHEN NEW.mailbox={LocalMailbox.Sent} AND NEW.email='{first.EmailId:N}'
						BEGIN SELECT RAISE(ABORT, 'cannot file'); END;
						""";
					cmd.ExecuteNonQuery ();
					using var stop = CancellationTokenSource.CreateLinkedTokenSource (timeout.Token);
					var blocked = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
					var filed = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
					int sends = 0;
					var dispatcher = new OutboxDispatcher (store, dir.FullName, (_, _) => {
						sends++;
						return Task.CompletedTask;
					}, (_, sent) => (sent ? filed : blocked).TrySetResult (), ex => ex is SqliteException);
					var work = dispatcher.RunAsync (stop.Token);
					try {
						await blocked.Task.WaitAsync (timeout.Token);
						Assert.That (store.GetSubmission (first.EmailId)?.Accepted, Is.True);
						Assert.Throws<InvalidOperationException> (() => store.RetrySubmission (first.EmailId));
						Assert.Throws<InvalidOperationException> (() => store.FailSubmission (first.EmailId, "not sent"));
						using var another = Message ();
						store.Queue (Guid.NewGuid (), another);
						await filed.Task.WaitAsync (timeout.Token);
						Assert.That (sends, Is.EqualTo (2));
					} finally {
						stop.Cancel ();
						await work;
					}
					cmd.CommandText = "DROP TRIGGER block_filing";
					cmd.ExecuteNonQuery ();
				}
				using var reopened = new LocalStore (dir.FullName);
				using var restart = CancellationTokenSource.CreateLinkedTokenSource (timeout.Token);
				var recovered = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
				var resumed = new OutboxDispatcher (reopened, dir.FullName, (_, _) => throw new AssertionException ("SMTP called on restart"),
					(_, sent) => { if (sent) recovered.TrySetResult (); }, ex => ex is SqliteException);
				var recovery = resumed.RunAsync (restart.Token);
				try {
					await recovered.Task.WaitAsync (timeout.Token);
					Assert.That (reopened.GetSubmission (first.EmailId), Is.Null);
					Assert.That (reopened.ReadPage (mailbox: LocalMailbox.Sent).Count (r => r.EmailId == first.EmailId), Is.EqualTo (1));
				} finally {
					restart.Cancel ();
					await recovery;
				}
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public async Task RestartFilesAcceptedMailAndOfflineDraftsWithoutSendingAgain ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				var account = Guid.NewGuid ();
				Guid sentId, draftId;
				using (var store = new LocalStore (dir.FullName)) {
					using var outgoing = Message ();
					using var draft = Message ();
					sentId = store.Queue (account, outgoing).EmailId;
					store.ClaimDueSubmission (DateTimeOffset.UtcNow);
					store.MarkSubmissionAccepted (sentId);
					store.QueueRemoteDraft (account, draft);
					draftId = store.GetRemoteDrafts ().Single ().EmailId;
				}
				using var archive = new LocalStore (dir.FullName);
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				var filed = new List<(Guid, bool)> ();
				var complete = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
				var worker = new OutboxDispatcher (archive, dir.FullName, (_, _) => throw new AssertionException ("Unexpected SMTP call"),
					(_, ok) => { if (ok && filed.Count == 2) complete.TrySetResult (); }, ex => ex is IOException,
					(id, owner, draft, _) => {
						Assert.That (owner, Is.EqualTo (account));
						filed.Add ((id, draft));
						return Task.FromResult (true);
					});
				var running = worker.RunAsync (stop.Token);
				try {
					await complete.Task.WaitAsync (stop.Token);
					Assert.That (filed, Is.EquivalentTo (new[] { (sentId, false), (draftId, true) }));
					Assert.That (archive.GetRemoteDrafts (), Is.Empty);
					Assert.That (archive.GetSubmission (sentId), Is.Null);
					Assert.That (archive.ReadPage (mailbox: LocalMailbox.Sent), Is.Empty);
					Assert.That (archive.ReadPage (mailbox: LocalMailbox.Drafts), Is.Empty);
				} finally {
					stop.Cancel ();
					await running;
				}
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public async Task SavingOfflineDraftWakesWorkerAndRetainsDraftAfterUploadFailure ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				using var store = new LocalStore (dir.FullName);
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				var failed = new TaskCompletionSource<string> (TaskCreationOptions.RunContinuationsAsynchronously);
				var worker = new OutboxDispatcher (store, dir.FullName, (_, _) => throw new AssertionException ("A draft must never use SMTP"),
					(notice, _) => failed.TrySetResult (notice), ex => ex is IOException,
					(_, _, draft, _) => draft ? throw new IOException ("Offline") : throw new AssertionException ("Expected draft upload"));
				var running = worker.RunAsync (stop.Token);
				try {
					using var message = Message ();
					store.QueueRemoteDraft (Guid.NewGuid (), message);
					Assert.That (await failed.Task.WaitAsync (stop.Token), Does.Contain ("Offline"));
					using var reopened = new LocalStore (dir.FullName);
					Assert.That (reopened.GetRemoteDrafts ().Single ().EmailId, Is.EqualTo (reopened.ReadPage (mailbox: LocalMailbox.Drafts).Single ().EmailId));
				} finally {
					stop.Cancel ();
					await running;
				}
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public async Task ReopenedQueueHoldsFailuresAndWaitsForScheduledTime ()
		{
			var dir = Directory.CreateTempSubdirectory ("doodlemail-schedule-");
			try {
				var now = DateTimeOffset.UtcNow;
				ArchiveRow due, later;
				using (var store = new LocalStore (dir.FullName)) {
					using var first = Message ();
					using var second = Message ();
					due = store.Queue (Guid.NewGuid (), first, now.AddMinutes (-1));
					later = store.Queue (Guid.NewGuid (), second, now.AddDays (1));
				}
				using var reopened = new LocalStore (dir.FullName);
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				var failed = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
				var sent = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
				int attempts = 0;
				var dispatcher = new OutboxDispatcher (reopened, dir.FullName, (item, _) => {
					Assert.That (item.EmailId, Is.EqualTo (due.EmailId));
					if (++attempts == 1)
						throw new IOException ("Connection lost");
					return Task.CompletedTask;
				}, (_, filed) => (filed ? sent : failed).TrySetResult (), ex => ex is IOException);
				var work = dispatcher.RunAsync (stop.Token);
				try {
					await failed.Task.WaitAsync (stop.Token);
					Assert.That (reopened.GetSubmission (due.EmailId)?.Error, Does.Contain ("Connection lost"));
					using (var reader = new LocalStore (dir.FullName)) {
						var rows = reader.ReadPage (mailbox: LocalMailbox.Outbox);
						Assert.That (rows.Single (r => r.EmailId == due.EmailId).DeliveryError, Is.EqualTo ("Connection lost"));
						Assert.That (rows.Single (r => r.EmailId == later.EmailId).DeliveryError, Is.Null);
					}
					Assert.That (reopened.GetSubmission (later.EmailId)?.Claimed, Is.False);
					Assert.That (reopened.GetFolder (LocalMailbox.Sent).Query ("", MailSortField.Date, false, default), Is.Empty);
					reopened.RetrySubmission (due.EmailId);
					await sent.Task.WaitAsync (stop.Token);
					Assert.That (attempts, Is.EqualTo (2));
				} finally {
					stop.Cancel ();
					await work;
				}
			} finally {
				dir.Delete (true);
			}
		}
	}
}
