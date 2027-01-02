// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using MailKit;
using MailKit.Net.Imap;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Measures the schema 1 benchmark's unread prefix with concurrent page reads and shared-connection message opens.
		/// </summary>
		[Test, Explicit ("Measures bulk IMAP replay and foreground reads for #67.")]
		public Task CandidateReplicaReplay ()
		{
			const int count = 250000;
			const int selected = count / 100;
			var server = new Server (count, objectId: false);
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				using var meter = new WalMeter (path, "replica.db");
				var pages = new List<double> ();
				var opens = new List<double> ();
				var yields = new List<double> ();

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], count - selected, selected);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();

				Assert.That (keys, Has.Length.EqualTo (selected));
				Assert.That (page.Messages.All (m => m.Memberships.Single ().Flags == MessageFlags.None), Is.True);
				for (int i = 0; i < 21; i++)
					MeasureReplayPage (store, key, count, pages);
				ReportLatency ("Idle Inbox pages", pages);
				pages.Clear ();

				foreach (bool read in new[] { true, false }) {
					string action = read ? "read" : "unread";
					int start = server.Stores;

					meter.Start ();
					store.QueueImapFlagBatch (page, keys, MessageFlags.Seen, read, token);
					meter.Report ($"Queue 2,500 {action}");
					meter.Start ();
					var held = await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token);
					meter.Report ($"Drain {action} without foreground work ({server.Stores - start} STOREs)");

					Assert.That (held, Is.Null);
					page = store.ReadImapPage ([key], count - selected, selected);
					Assert.That (page.Messages.SelectMany (m => m.Memberships).All (m => !m.HasPendingEdits &&
						m.Flags.HasFlag (MessageFlags.Seen) == read), Is.True);
				}

				int previous = server.Stores;
				PendingImapEdit? next;

				store.QueueImapFlagBatch (page, keys, MessageFlags.Seen, true, token);
				meter.Start ();
				var replay = store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token);

				try {
					while (!replay.IsCompleted)
						MeasureReplayPage (store, key, count, pages);
				} finally {
					next = await replay;
				}
				meter.Report ($"Batched read with concurrent pages ({server.Stores - previous} STOREs)");
				ReportLatency ("Inbox pages during replay", pages);
				TestContext.Progress.WriteLine ($"Slowest concurrent page: {pages.Max ():F3} ms; over 50 ms: {pages.Count (ms => ms > 50)}");
				Assert.That (next, Is.Null);
				page = store.ReadImapPage ([key], count - selected, selected);
				Assert.That (page.Messages.All (m => m.Memberships.Single () is { Flags: MessageFlags.Seen, HasPendingEdits: false }), Is.True);

				// Model a foreground open arriving just as each replay turn begins.
				previous = server.Stores;
				store.QueueImapFlagBatch (page, keys, MessageFlags.Seen, false, token);
				meter.Start ();
				long requested = Stopwatch.GetTimestamp ();

				next = await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, async stop => {
					yields.Add (Stopwatch.GetElapsedTime (requested).TotalMilliseconds);
					var uid = new UniqueId (Validity, (uint) (count - opens.Count % 8));
					using var stream = await inbox.GetStreamAsync (uid, stop);
					using var message = MimeMessage.Load (stream, stop);

					opens.Add (Stopwatch.GetElapsedTime (requested).TotalMilliseconds);
					Assert.That (message.MessageId, Is.EqualTo ($"m{uid.Id}@example.test"));
					requested = Stopwatch.GetTimestamp ();
					return true;
				}, token);
				meter.Report ($"Replay unread with foreground opens ({server.Stores - previous} STOREs)");
				Assert.That (next, Is.Null);
				ReportLatency ("Wait for shared connection", yields);
				ReportLatency ("Wait + fetch and parse 8 KiB original", opens);
				TestContext.Progress.WriteLine ($"Slowest foreground open: {opens.Max ():F3} ms");
				Assert.That (server.Stores - previous, Is.EqualTo (opens.Count).And.LessThan (selected));
				page = store.ReadImapPage ([key], count - selected, selected);
				Assert.That (page.Messages.All (m => m.Memberships.Single () is { Flags: MessageFlags.None, HasPendingEdits: false }), Is.True);
			}, TimeSpan.FromHours (1));
		}

		static void MeasureReplayPage (OfflineMailStore store, Guid key, int count, List<double> samples)
		{
			int offset = samples.Count % 21 * PageSize;
			long start = Stopwatch.GetTimestamp ();
			var page = store.ReadImapPage ([key], offset, PageSize);

			samples.Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
			Assert.That (page.IsComplete, Is.True);
			Assert.That (page.Messages, Has.Count.EqualTo (PageSize));
			Assert.That (page.Messages[0].Memberships.Single ().UniqueId.Id, Is.EqualTo (count - offset));
		}

		/// <summary>
		/// Rejects holes, duplicates and stale bindings without committing a prefix or invalidating the original page.
		/// </summary>
		[Test]
		public Task ReplicaQueuesTheEntireSelectionOrNothing ()
		{
			var server = new Server (3, objectId: false);
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 3);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();
				var last = page.Messages[^1];
				var recycled = last.Memberships.Single () with { UniqueId = new UniqueId (Validity, 99) };
				var stale = page with { Messages = [page.Messages[0], page.Messages[1], last with { Memberships = [recycled] }] };

				Assert.Throws<ArgumentException> (() => store.QueueImapFlagBatch (page, [], MessageFlags.Seen, true));
				Assert.Throws<ArgumentException> (() => store.QueueImapFlagBatch (page, [keys[0], keys[0]], MessageFlags.Seen, true));
				Assert.Throws<ArgumentException> (() => store.QueueImapFlagBatch (page, [keys[0], Guid.NewGuid ()], MessageFlags.Seen, true));
				Assert.Throws<InvalidOperationException> (() => store.QueueImapFlagBatch (stale, keys, MessageFlags.Seen, true));
				Assert.That (store.ReadPendingImapEdits (), Is.Empty);

				var ids = store.QueueImapFlagBatch (page, keys, MessageFlags.Seen, true, token);
				var queued = store.ReadImapPage ([key], 0, 3);

				Assert.That (queued.Revision, Is.EqualTo (page.Revision + 1));
				Assert.That (queued.Messages.All (m => m.Memberships.Single ().HasPendingEdits), Is.True);
				Assert.Throws<InvalidOperationException> (() => store.QueueImapFlagBatch (page, keys, MessageFlags.Seen, false));

				store = new OfflineMailStore (path, account);
				Assert.That (store.ReadPendingImapEdits ().Select (e => e.Id), Is.EqualTo (ids));
				Assert.That (store.ReadImapPage ([key], 0, 3).Revision, Is.EqualTo (queued.Revision));
				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				Assert.That (await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token), Is.Null);
				Assert.That (server.Stores, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// Matches conditional results and missing verification rows by UID, not by selection or response position.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaReconcilesPartialLabelStore (bool taggedFailure)
		{
			var server = new Server (5, objectId: false) { Gmail = true, HighestModSeq = 10 };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 5);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();
				var ids = store.QueueGmailLabelBatch (page, keys, "Work", true, token);
				var later = store.QueueImapFlagBatch (store.ReadImapPage ([key], 0, 5), keys, MessageFlags.Flagged, true);

				server.Flagged[4] = 11;
				server.StoreReply = command => {
					Assert.That (command, Is.EqualTo ("UID STORE 1:3,5 (UNCHANGEDSINCE 1) +X-GM-LABELS.SILENT (Work)"));
					var pending = store.ReadPendingImapEdits ();

					Assert.That (pending.Where (e => e.State == ImapEditState.Uncertain).Select (e => e.UniqueId.Id),
						Is.EqualTo (new uint[] { 5, 3, 2, 1 }));
					server.Flagged[1] = 12;
					server.Flagged[3] = 13;
					return taggedFailure ? "NO partial failure" : "OK [MODIFIED 2] conflict";
				};
				server.BeforeReply = (command, response) => {
					if (server.Stores != 0 && command.StartsWith ("UID FETCH ", StringComparison.Ordinal))
						response.Length = response.ToString ().IndexOf ("* 5 FETCH", StringComparison.Ordinal);
				};

				var next = await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, _ => Task.FromResult (false), token);

				store = new OfflineMailStore (path, account);
				var outstanding = store.ReadPendingImapEdits ();

				Assert.That (next?.Id, Is.EqualTo (later[1]));
				Assert.That (outstanding.Select (e => e.Id), Is.EqualTo (new[] { ids[0], ids[3] }.Concat (later)));
				Assert.That (outstanding[0].State, Is.EqualTo (taggedFailure ? ImapEditState.Conflict : ImapEditState.Uncertain));
				Assert.That (outstanding[1].State, Is.EqualTo (ImapEditState.Conflict));
				Assert.That (outstanding.Skip (2).Select (e => e.UnchangedSince),
					Is.EqualTo (taggedFailure ? new ulong[] { 1, 1, 1, 1, 1 } : new ulong[] { 1, 1, 13, 1, 12 }));
				Assert.That (store.ReadImapPage ([key], 0, 5, gmailLabel: "Work").Messages.Select (m => m.Memberships.Single ().UniqueId.Id),
					Is.EqualTo (taggedFailure ? new uint[] { 4, 3, 1 } : new uint[] { 5, 4, 3, 1 }));
				server.BeforeReply = null;
				server.Flagged[5] = 14;
				store.DiscardImapEdit (ids[0], outstanding[0].State);
				Assert.That (await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token), Is.EqualTo (outstanding[1]));
				Assert.That (store.ReadPendingImapEdits ().Select (e => e.Id), Is.EqualTo (new[] { ids[3], later[3] }));
				Assert.That (server.Stores, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// A changed, unrelated flag splits a conditional batch without losing the intended delta or the tail.
		/// </summary>
		[Test]
		public Task ReplicaRebasesUnrelatedBulkFlagChanges ()
		{
			var server = new Server (4, objectId: false) { HighestModSeq = 10, Replay = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 4);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();
				store.QueueImapFlagBatch (page, keys, MessageFlags.Flagged, true);

				server.HighestModSeq = 11;
				server.BeforeReply = (command, response) => response.Replace ("UID 3 MODSEQ (1) FLAGS ()", "UID 3 MODSEQ (11) FLAGS (\\Answered)");
				server.StoreReply = command => {
					string expected = server.Stores switch {
						1 => "4 (UNCHANGEDSINCE 1)",
						2 => "3 (UNCHANGEDSINCE 11)",
						_ => "1:2 (UNCHANGEDSINCE 1)"
					};

					Assert.That (command, Is.EqualTo ($"UID STORE {expected} +FLAGS.SILENT (\\Flagged)"));
					Assert.That (UniqueIdSet.TryParse (command.Split (' ')[2], out var uids), Is.True);
					foreach (var uid in uids!)
						server.Flagged[uid.Id] = 12;
					return "OK stored";
				};
				Assert.That (await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token), Is.Null);
				Assert.That (store.ReadImapPage ([key], 0, 4).Messages.All (m => m.Memberships.Single ().Flags.HasFlag (MessageFlags.Flagged)), Is.True);
				Assert.That (server.Stores, Is.EqualTo (3));
			});
		}

		/// <summary>
		/// Cancellation between different conditional versions keeps the verified prefix and leaves later edits unsent.
		/// </summary>
		[Test]
		public Task ReplicaResumesAtNextConditionalBatchAfterCancellation ()
		{
			var server = new Server (3, objectId: false) { HighestModSeq = 10, Replay = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			server.Flagged[3] = 7;
			server.Flagged[2] = server.Flagged[1] = 1;
			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				using var cancel = CancellationTokenSource.CreateLinkedTokenSource (token);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 3);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();
				var ids = store.QueueImapFlagBatch (page, keys, MessageFlags.Flagged, false);

				server.StoreReply = command => {
					if (server.Stores == 1) {
						Assert.That (command, Is.EqualTo ("UID STORE 3 (UNCHANGEDSINCE 7) -FLAGS.SILENT (\\Flagged)"));
						server.Flagged.Remove (3);
					} else {
						Assert.That (command, Is.EqualTo ("UID STORE 1:2 (UNCHANGEDSINCE 1) -FLAGS.SILENT (\\Flagged)"));
						server.Flagged.Clear ();
					}
					return "OK stored";
				};
				server.BeforeReply = (command, response) => response.Replace ("UID 3 MODSEQ (1)", "UID 3 MODSEQ (11)");
				Assert.CatchAsync<OperationCanceledException> (() => store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, _ => {
					cancel.Cancel ();
					return Task.FromResult (true);
				}, cancel.Token));

				store = new OfflineMailStore (path, account);
				var pending = store.ReadPendingImapEdits ();

				Assert.That (pending.Select (e => e.Id), Is.EqualTo (ids.Skip (1)));
				Assert.That (pending.All (e => e.State == ImapEditState.Queued), Is.True);
				Assert.That (await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token), Is.Null);
				Assert.That (server.Stores, Is.EqualTo (2));
			});
		}

		/// <summary>
		/// Unlike a local append, a competing inventory invalidates the in-flight command's observations.
		/// </summary>
		[Test]
		public Task ReplicaRejectsRefreshDuringBulkReplay ()
		{
			var server = new Server (3, objectId: false);
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				var started = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
				using var resume = new ManualResetEventSlim ();

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 3);

				store.QueueImapFlagBatch (page, [page.Messages[1].Memberships.Single ().Key, page.Messages[2].Memberships.Single ().Key],
					MessageFlags.Seen, false);
				server.BeforeReply = (command, response) => {
					if (command.StartsWith ("UID STORE ", StringComparison.Ordinal)) {
						started.SetResult ();
						resume.Wait (token);
					}
				};
				var replay = store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token);

				try {
					await started.Task.WaitAsync (token);
					await WithReplicaAsync (new Server (3, objectId: false), async (_, other, folder, unused, stop) => {
						await store.SynchronizeImapFolderAsync (key, folder, other.Capabilities, stop);
					});
				} finally {
					resume.Set ();
				}
				Assert.ThrowsAsync<InvalidOperationException> (() => replay);
				Assert.That (store.ReadPendingImapEdits ().Select (e => e.State), Is.EqualTo (new[] { ImapEditState.Uncertain, ImapEditState.Uncertain }));
				Assert.That (await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token), Is.Null);
				Assert.That (server.Stores, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// Verifies an interrupted middle command without repeating it or claiming its unsent tail.
		/// </summary>
		[Test]
		public Task ReplicaRecoversPartialBulkStoreAfterDisconnect ()
		{
			var server = new Server (150, objectId: false) { Replay = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var sent = new HashSet<uint> ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 150);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();
				var ids = store.QueueImapFlagBatch (page, keys, MessageFlags.Flagged, true);
				uint missing = 0;

				server.StoreReply = command => {
					Assert.That (UniqueIdSet.TryParse (command.Split (' ')[2], out var uids), Is.True);
					if (server.Stores == 2) {
						missing = uids!.Max (uid => uid.Id);
						server.InterruptStore = true;
					}
					foreach (var uid in uids!) {
						Assert.That (sent.Add (uid.Id), Is.True, "A previously attempted UID was resent.");
						if (uid.Id != missing)
							server.Flagged[uid.Id] = 1;
					}
					return "OK stored";
				};
				Assert.ThrowsAsync<ImapProtocolException> (() => store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token));
				var pending = new OfflineMailStore (path, account).ReadPendingImapEdits ();

				Assert.That (pending[0].UniqueId.Id, Is.EqualTo (missing));
				Assert.That (pending.Count (e => e.State == ImapEditState.Uncertain), Is.GreaterThan (1));
				Assert.That (pending.Count (e => e.State == ImapEditState.Queued), Is.EqualTo (ids.Count - sent.Count).And.Positive);
				server.InterruptStore = false;
				await WithReplicaAsync (server, async (_, retry, folder, other, stop) => {
					var reopened = new OfflineMailStore (path, account);

					await folder.OpenAsync (FolderAccess.ReadWrite, stop);
					var held = await reopened.ReplayImapEditsAsync (account, key, folder, retry.Capabilities, stop);

					Assert.That (held?.UniqueId.Id, Is.EqualTo (missing));
					Assert.That (reopened.ReadPendingImapEdits ().Single ().State, Is.EqualTo (ImapEditState.Uncertain));
					Assert.That (server.Stores, Is.EqualTo (3));
					reopened.DiscardImapEdit (pending[0].Id, ImapEditState.Uncertain);
					Assert.That (await reopened.ReplayImapEditsAsync (account, key, folder, retry.Capabilities, stop), Is.Null);
					Assert.That (sent, Has.Count.EqualTo (ids.Count));
					var members = reopened.ReadImapPage ([key], 0, 150).Messages.SelectMany (m => m.Memberships);

					Assert.That (members.Single (m => !m.Flags.HasFlag (MessageFlags.Flagged)).UniqueId.Id, Is.EqualTo (missing));
				});
			});
		}

		/// <summary>
		/// Allows a foreground reader to append a new intent during STORE and borrow the connection before replay resumes.
		/// </summary>
		[Test]
		public Task ReplicaYieldsBetweenBatchesAndPreservesForegroundEdits ()
		{
			var server = new Server (3, objectId: false) { HighestModSeq = 10, Replay = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				var foreground = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 3);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();

				store.QueueImapFlagBatch (page, keys, MessageFlags.Flagged, true);
				server.StoreReply = command => {
					var current = foreground.ReadImapPage ([key], 0, 3);

					Assert.That (current.Messages.All (m => m.Memberships.Single ().Flags.HasFlag (MessageFlags.Flagged)), Is.True);
					foreground.QueueImapFlag (current, keys[0], MessageFlags.Flagged, false);
					server.Flagged[1] = server.Flagged[2] = server.Flagged[3] = 11;
					return "OK stored";
				};
				var next = await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, async stop => {
					using var stream = await inbox.GetStreamAsync (new UniqueId (Validity, 3), stop);

					Assert.That (stream.Length, Is.EqualTo (8192));
					return false;
				}, token);

				Assert.That (server.Stores, Is.EqualTo (1));
				Assert.That (next?.State, Is.EqualTo (ImapEditState.Queued));
				Assert.That (next?.UnchangedSince, Is.EqualTo (11));
				Assert.That (foreground.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.None));

				server.StoreReply = command => {
					Assert.That (command, Is.EqualTo ("UID STORE 3 (UNCHANGEDSINCE 11) -FLAGS.SILENT (\\Flagged)"));
					server.Flagged.Remove (3);
					return "OK stored";
				};
				server.BeforeReply = (command, response) => response.Replace ("MODSEQ (1)", "MODSEQ (12)");
				Assert.That (await foreground.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token), Is.Null);
				Assert.That (server.Stores, Is.EqualTo (2));
			});
		}

		/// <summary>
		/// Projects edits across Gmail occurrences before filtering, then verifies each conditional delta on the original UID.
		/// </summary>
		[Test]
		public Task ReplicaReplaysSharedEditsInOrder ()
		{
			var server = new Server (10, objectId: true) { Gmail = true, HighestModSeq = 10 };
			var account = Guid.NewGuid ();
			var inboxKey = Guid.NewGuid ();
			var projectsKey = Guid.NewGuid ();
			Guid[] scope = [inboxKey, projectsKey];
			var wire = new List<string> ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (inboxKey, inbox, client.Capabilities, token);
				await projects.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (projectsKey, projects, client.Capabilities, token);
				var page = store.ReadImapPage (scope, 0, 1);
				var message = page.Messages.Single ();
				var member = message.Memberships.Single (m => m.FolderKey == inboxKey);
				var first = store.QueueImapFlag (page, member.Key, MessageFlags.Seen, false);

				Assert.Throws<InvalidOperationException> (() => store.QueueGmailLabel (page, member.Key, "Wrong snapshot", true));
				var second = store.QueueGmailLabel (store.ReadImapPage (scope, 0, 1), member.Key, "Needs review", true);
				var third = store.QueueGmailLabel (store.ReadImapPage (scope, 0, 1), member.Key, "Later", false);

				store = new OfflineMailStore (path, account);
				await store.SynchronizeImapFolderAsync (projectsKey, projects, client.Capabilities, token);
				var projected = store.ReadImapPage (scope, 0, 1, gmailLabel: "Needs review").Messages.Single ();

				Assert.That (projected.Key, Is.EqualTo (message.Key));
				Assert.That (projected.Memberships, Has.Count.EqualTo (2));
				Assert.That (projected.Memberships.All (m => m.HasPendingEdits && !m.Flags.HasFlag (MessageFlags.Seen)), Is.True);
				Assert.That (store.ReadImapPage ([projectsKey], 0, 1, gmailLabel: "Later").Messages, Is.Empty);
				Assert.That (store.ReadImapPage (scope, 0, 1, keyword: "Needs review").Messages, Is.Empty);
				Assert.That (store.ReadPendingImapEdits ().Select (e => e.Id), Is.EqualTo (new[] { first, second, third }));

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				server.StoreReply = command => {
					var head = new OfflineMailStore (path, account).ReadPendingImapEdits ()[0];

					Assert.That (head.State, Is.EqualTo (ImapEditState.Uncertain));
					wire.Add (command);
					return "OK stored";
				};
				server.BeforeReply = (command, response) => {
					if (!command.StartsWith ("UID FETCH ", StringComparison.Ordinal) || server.Stores == 0)
						return;
					response.Replace ("MODSEQ (1)", $"MODSEQ ({10 + server.Stores})");
					response.Replace (" FLAGS (\\Seen)", " FLAGS (\\Answered Review)");
					if (server.Stores >= 2)
						response.Replace (" \"Projects\"", " \"Projects\" \"Needs review\"");
					if (server.Stores >= 3)
						response.Replace (" \"Later\"", string.Empty);
				};
				Assert.That (await store.ReplayImapEditsAsync (account, inboxKey, inbox, client.Capabilities, token), Is.Null);
				Assert.That (wire, Is.EqualTo (new[] {
					"UID STORE 10 (UNCHANGEDSINCE 1) -FLAGS.SILENT (\\Seen)",
					"UID STORE 10 (UNCHANGEDSINCE 11) +X-GM-LABELS.SILENT (\"Needs review\")",
					"UID STORE 10 (UNCHANGEDSINCE 12) -X-GM-LABELS.SILENT (Later)"
				}));

				store = new OfflineMailStore (path, account);
				var confirmed = store.ReadImapPage (scope, 0, 1, gmailLabel: "Needs review").Messages.Single ();

				Assert.That (confirmed.GmailLabels, Is.EquivalentTo (new[] { "\\Inbox", "Projects", "Needs review" }));
				Assert.That (confirmed.Memberships.All (m => !m.HasPendingEdits && !m.Flags.HasFlag (MessageFlags.Seen)), Is.True);
				Assert.That (confirmed.Memberships.Single (m => m.Key == member.Key).ModSeq, Is.EqualTo (13));
				Assert.That (confirmed.Memberships.Single (m => m.Key != member.Key).ModSeq, Is.EqualTo (1));
				Assert.That (store.ReadImapPage (scope, 0, 1, keyword: "Review").Messages.Single ().Memberships.Single ().Key, Is.EqualTo (member.Key));
				Assert.That (await store.ReplayImapEditsAsync (account, inboxKey, inbox, client.Capabilities, token), Is.Null);
				Assert.That (server.Stores, Is.EqualTo (3));
			});
		}

		/// <summary>
		/// A disconnect after dispatch permits observation, not a second STORE, even if the desired effect is absent.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaVerifiesInterruptedStoreWithoutResending (bool applied)
		{
			var server = new Server (3, objectId: false) { InterruptStore = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 3);
				var first = store.QueueImapFlag (page, page.Messages[0].Memberships.Single ().Key, MessageFlags.Seen, true);
				var second = store.QueueImapFlag (store.ReadImapPage ([key], 0, 3), page.Messages[1].Memberships.Single ().Key, MessageFlags.Seen, false);

				if (!applied)
					server.StoreReply = command => "OK ignored";
				Assert.ThrowsAsync<ImapProtocolException> (() => store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token));
				var pending = new OfflineMailStore (path, account).ReadPendingImapEdits ();

				Assert.That (pending.Select (e => e.Id), Is.EqualTo (new[] { first, second }));
				Assert.That (pending.Select (e => e.State), Is.EqualTo (new[] { ImapEditState.Uncertain, ImapEditState.Queued }));
				Assert.That (server.Stores, Is.EqualTo (1));

				server.InterruptStore = false;
				server.StoreReply = null;
				for (int i = 0; i < 2; i++) {
					await WithReplicaAsync (server, async (_, retry, folder, other, stop) => {
						var reopened = new OfflineMailStore (path, account);

						await folder.OpenAsync (FolderAccess.ReadWrite, stop);
						var held = await reopened.ReplayImapEditsAsync (account, key, folder, retry.Capabilities, stop);

						if (applied) {
							Assert.That (held, Is.Null);
							Assert.That (reopened.ReadPendingImapEdits (), Is.Empty);
							Assert.That (reopened.ReadImapPage ([key], 0, 2).Messages.Select (m => m.Memberships.Single ().Flags),
								Is.EqualTo (new[] { MessageFlags.Seen, MessageFlags.None }));
						} else {
							Assert.That (held?.Id, Is.EqualTo (first));
							Assert.That (held?.State, Is.EqualTo (ImapEditState.Uncertain));
							Assert.That (reopened.ReadPendingImapEdits ().Single ().State, Is.EqualTo (ImapEditState.Uncertain));
							Assert.That (reopened.ReadImapPage ([key], 1, 1).Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.None));
						}
					});
				}
				Assert.That (server.Stores, Is.EqualTo (2));
			});
		}

		/// <summary>
		/// A permission failure holds edits on the same occurrence but does not block an unrelated UID.
		/// </summary>
		[Test]
		public Task ReplicaHoldsOnlyDependentEditsAcrossRestart ()
		{
			var server = new Server (3, objectId: false) { HighestModSeq = 10 };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 3);
				var first = store.QueueImapFlag (page, page.Messages[0].Memberships.Single ().Key, MessageFlags.Seen, true);
				var second = store.QueueImapFlag (store.ReadImapPage ([key], 0, 3), page.Messages[0].Memberships.Single ().Key, MessageFlags.Seen, false);
				store.QueueImapFlag (store.ReadImapPage ([key], 0, 3), page.Messages[1].Memberships.Single ().Key, MessageFlags.Seen, false);

				server.StoreReply = command => {
					Assert.That (command, Is.EqualTo ("UID STORE 3 (UNCHANGEDSINCE 1) +FLAGS.SILENT (\\Seen)"));
					server.Flagged[3] = 11;
					server.HighestModSeq = 11;
					server.StoreReply = null;
					return "NO [NOPERM] denied";
				};
				var held = await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token);

				Assert.That (held?.State, Is.EqualTo (ImapEditState.Conflict));
				Assert.That (held?.Problem, Does.Contain ("rejected STORE"));
				store = new OfflineMailStore (path, account);
				Assert.That (await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token), Is.EqualTo (held));
				Assert.That (server.Stores, Is.EqualTo (2));
				Assert.That (store.ReadImapPage ([key], 1, 1).Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.None));
				var result = store.ReadImapPage ([key], 0, 1, keyword: "Review").Messages.Single ().Memberships.Single ();

				Assert.That (result.Flags, Is.EqualTo (MessageFlags.Flagged));
				Assert.That (result.HasPendingEdits, Is.True);
				Assert.Throws<InvalidOperationException> (() => store.DiscardImapEdit (first, ImapEditState.Queued));
				Assert.Throws<InvalidOperationException> (() => store.DiscardImapEdit (second, ImapEditState.Queued));
				store.DiscardImapEdit (first, ImapEditState.Conflict);
				Assert.That (store.ReadPendingImapEdits ().Single ().Id, Is.EqualTo (second));
				Assert.That (await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token), Is.Null);
				Assert.That (store.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ().HasPendingEdits, Is.False);
			});
		}

		/// <summary>
		/// A server can return OK for a STORE that affected no message. A subsequent mismatch must not be acknowledged or resent.
		/// </summary>
		[Test]
		public Task ReplicaDoesNotTrustStoreOkAlone ()
		{
			var server = new Server (3, objectId: false) { StoreReply = command => "OK ignored" };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 1);
				var member = page.Messages.Single ().Memberships.Single ();
				var id = store.QueueImapFlag (page, member.Key, MessageFlags.Seen, true);
				var held = await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token);

				Assert.That (held?.State, Is.EqualTo (ImapEditState.Uncertain));
				Assert.That (store.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.Seen));
				store = new OfflineMailStore (path, account);
				Assert.That ((await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token))?.Id, Is.EqualTo (id));
				store.DiscardImapEdit (id, ImapEditState.Uncertain);
				Assert.That (store.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.None));
				Assert.That (server.Stores, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// An edit satisfied elsewhere does not grant permission to overwrite a later change made by another client.
		/// </summary>
		[Test]
		public Task ReplicaKeepsTheVersionOfLaterEditsWhenTheServerAlreadyMatches ()
		{
			var server = new Server (3, objectId: false) { HighestModSeq = 10, Replay = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 1);
				var member = page.Messages.Single ().Memberships.Single ();

				store.QueueImapFlag (page, member.Key, MessageFlags.Flagged, true);
				var second = store.QueueImapFlag (store.ReadImapPage ([key], 0, 1), member.Key, MessageFlags.Flagged, false);

				Assert.That (store.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.None));
				server.HighestModSeq = 11;
				server.Flagged[3] = 11;
				var held = await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token);

				Assert.That (held?.Id, Is.EqualTo (second));
				Assert.That (held?.UnchangedSince, Is.EqualTo (1));
				Assert.That (held?.State, Is.EqualTo (ImapEditState.Conflict));
				Assert.That (store.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.Flagged));
				Assert.That (server.Stores, Is.Zero);
			});
		}

		/// <summary>
		/// Projects only the selected ordinary IMAP copy and never retargets a recycled UID after a generation reset.
		/// </summary>
		[Test]
		public Task ReplicaRejectsStaleDispatchTargets ()
		{
			var server = new Server (1, objectId: true);
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var other = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				await projects.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (other, projects, client.Capabilities, token);
				var page = store.ReadImapPage ([key, other], 0, 2);
				var member = page.Messages.SelectMany (m => m.Memberships).Single (m => m.FolderKey == key);

				Assert.Throws<InvalidOperationException> (() => store.QueueGmailLabel (page, member.Key, "Work", true));
				Assert.Throws<ArgumentOutOfRangeException> (() => store.QueueImapFlag (page, member.Key, MessageFlags.Deleted, true));
				var id = store.QueueImapFlag (page, member.Key, MessageFlags.Seen, false);

				Assert.That (store.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.None));
				Assert.That (store.ReadImapPage ([other], 0, 1).Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.Seen));
				Assert.ThrowsAsync<InvalidOperationException> (() => store.ReplayImapEditsAsync (account, key, projects, client.Capabilities, token));
				Assert.ThrowsAsync<InvalidOperationException> (() => store.ReplayImapEditsAsync (Guid.NewGuid (), other, projects, client.Capabilities, token));

				server.BeforeReply = (command, response) => response.Replace ($"UIDVALIDITY {Validity}", "UIDVALIDITY 42");
				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var held = await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token);
				var replacement = store.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ();

				Assert.That (held?.Id, Is.EqualTo (id));
				Assert.That (held?.State, Is.EqualTo (ImapEditState.Conflict));
				Assert.That (held?.UniqueId.Validity, Is.EqualTo (Validity));
				Assert.That (replacement.Key, Is.Not.EqualTo (member.Key));
				Assert.That (replacement.HasPendingEdits, Is.False);
				Assert.That (replacement.Flags, Is.EqualTo (MessageFlags.Seen));
				Assert.That (server.Stores, Is.Zero);
			});
		}
	}
}
