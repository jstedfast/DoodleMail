// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		static async Task WithReplicaAsync (Server server, Func<string, ImapClient, IMailFolder, IMailFolder, CancellationToken, Task> exercise,
			TimeSpan? timeout = null, bool allowRanges = false, string? workDirectory = null)
		{
			using var stop = new CancellationTokenSource (timeout ?? TimeSpan.FromMinutes (2));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var directory = workDirectory == null ? Directory.CreateTempSubdirectory ("doodlemail-replica-") :
				Directory.CreateDirectory (Path.Combine (workDirectory, $"doodlemail-replica-{Guid.NewGuid ():N}"));

			listener.Start ();
			var peer = server.ServeAsync (listener, stop.Token);

			try {
				using var client = server.Multipart == null && !allowRanges ? new ImapClient () : new ReplicaImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				if (client.Capabilities.Contains (ImapCapability.QuickResync))
					await client.EnableAsync (ImapFeatures.QuickResync, stop.Token);
				var folders = await client.GetFoldersAsync (client.PersonalNamespaces[0], cancellationToken: stop.Token);
				var inbox = folders.Single (f => f.FullName == "INBOX");
				var projects = folders.Single (f => f.FullName == "Projects");

				await inbox.OpenAsync (FolderAccess.ReadOnly, stop.Token);
				await exercise (directory.FullName, client, inbox, projects, stop.Token);
				if (client.IsConnected)
					await client.DisconnectAsync (true, stop.Token);
			} finally {
				try {
					await peer;
				} finally {
					directory.Delete (true);
				}
			}
		}

		/// <summary>
		/// Measures a fresh IMAP inventory and an unchanged rescan, including loopback protocol work but not MIME downloads.
		/// </summary>
		[Test, Explicit ("Measures the DoodleMail-owned replica on 300,000 Gmail memberships for #67.")]
		public Task CandidateReplica ()
		{
			var server = new Server (250000, objectId: false) { Gmail = true };
			var account = Guid.NewGuid ();
			var inboxKey = Guid.NewGuid ();
			var projectsKey = Guid.NewGuid ();
			Guid[] scope = [inboxKey, projectsKey];

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				using var meter = new WalMeter (path, "replica.db");

				meter.Start ();
				await store.SynchronizeImapFolderAsync (inboxKey, inbox, client.Capabilities, token);
				meter.Report ("Initial Inbox inventory");

				await projects.OpenAsync (FolderAccess.ReadOnly, token);
				meter.Start ();
				await store.SynchronizeImapFolderAsync (projectsKey, projects, client.Capabilities, token);
				meter.Report ("Initial Projects inventory");

				store = new OfflineMailStore (path, account);
				meter.Start ();
				await store.SynchronizeImapFolderAsync (projectsKey, projects, client.Capabilities, token);
				meter.Report ("Unchanged Projects rescan");

				var samples = new List<double> ();
				for (int i = 0; i < 21; i++) {
					long start = Stopwatch.GetTimestamp ();
					var page = store.ReadImapPage (scope, i * PageSize, PageSize, gmailLabel: "Later");

					samples.Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
					Assert.That (page.IsComplete, Is.True);
					Assert.That (page.Messages, Has.Count.EqualTo (PageSize));
					Assert.That (page.Messages.All (m => m.Memberships.Count == 2), Is.True);
					Assert.That (page.Messages[0].Memberships[0].UniqueId.Id, Is.EqualTo (250000 - i * PageSize * 10));
				}
				ReportLatency ("Combined Later label pages", samples);
				Assert.That (store.ReadImapPage (scope, 249999, 2).Messages.Single ().GmailMessageId, Is.EqualTo (ulong.MaxValue));
				Assert.That (store.ReadImapPage ([projectsKey], 49999, 2).Messages.Single ().Memberships.Single ().UniqueId.Id, Is.EqualTo (1));

				var original = store.ReadImapPage (scope, 0, PageSize, gmailLabel: "Later");
				var target = original.Messages[0].Memberships.Single (m => m.FolderKey == inboxKey);

				meter.Start ();
				store.QueueGmailLabel (original, target.Key, "Later", false);
				meter.Report ("Queue removal of one shared label");
				store = new OfflineMailStore (path, account);
				meter.Start ();
				var pending = store.ReadImapPage (scope, 0, PageSize, gmailLabel: "Later");
				meter.Report ("First Later page with pending removal");
				Assert.That (pending.Messages[0].Key, Is.EqualTo (original.Messages[1].Key));

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				server.StoreReply = command => command == "UID STORE 250000 -X-GM-LABELS.SILENT (Later)" ? "OK stored" : "BAD unexpected STORE";
				server.BeforeReply = (command, response) => {
					if (server.Stores == 1 && command.StartsWith ("UID FETCH 250000 ", StringComparison.Ordinal))
						response.Replace (" \"Later\"", string.Empty);
				};
				meter.Start ();
				var held = await store.ReplayImapEditsAsync (account, inboxKey, inbox, client.Capabilities, token);
				meter.Report ("Verify, remove and confirm one shared label");
				Assert.That (held, Is.Null);
				Assert.That (server.Stores, Is.EqualTo (1));
				Assert.That (store.ReadImapPage ([projectsKey], 0, 1, gmailLabel: "Later").Messages.Single ().Key, Is.EqualTo (pending.Messages[0].Key));
			}, TimeSpan.FromHours (1));
		}

		/// <summary>
		/// Compares unchanged, flag/label and same-count membership refreshes on equivalent Gmail inventories.
		/// </summary>
		[Test, Explicit ("Measures incremental IMAP refresh on a 250,000-message Inbox for #67.")]
		public async Task CandidateReplicaRefresh ()
		{
			await MeasureReplicaRefreshAsync ("Plain", false, false);
			await MeasureReplicaRefreshAsync ("CONDSTORE", true, false);
			await MeasureReplicaRefreshAsync ("QRESYNC", true, true);
		}

		static Task MeasureReplicaRefreshAsync (string mode, bool condstore, bool quick)
		{
			const int count = 250000;
			var server = new Server (count, objectId: false) { Gmail = true, HighestModSeq = condstore ? 10UL : null, QuickResync = quick };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				using var meter = new WalMeter (path, "replica.db");

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				store = new OfflineMailStore (path, account);
				meter.Start ();
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				meter.Report ($"{mode} unchanged");

				for (uint uid = 1; uid <= count / 100; uid++)
					server.Flagged[uid] = 11;
				if (condstore)
					server.HighestModSeq = 11;
				meter.Start ();
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				meter.Report ($"{mode} 2,500 remote stars, keywords and labels");

				meter.Start ();
				var first = store.ReadImapPage ([key], 0, PageSize, gmailLabel: "Work", keyword: "Review");
				meter.Report ($"{mode} first matching page");
				Assert.That (first.IsComplete, Is.True);
				Assert.That (first.Messages, Has.Count.EqualTo (PageSize));
				Assert.That (first.Messages[0].Memberships.Single ().UniqueId.Id, Is.EqualTo (2500));
				Assert.That (first.Messages.All (m => m.Memberships.Single ().Flags == MessageFlags.Flagged), Is.True);

				server.Expunges = server.Arrivals = 200;
				if (condstore)
					server.HighestModSeq = 12;
				await client.NoOpAsync (token);
				meter.Start ();
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				meter.Report ($"{mode} 200 arrivals + 200 expunges");

				var newest = store.ReadImapPage ([key], 0, 1);
				var oldest = store.ReadImapPage ([key], count - 1, 2);

				Assert.That (newest.IsComplete, Is.True);
				Assert.That (newest.Messages.Single ().Memberships.Single ().UniqueId.Id, Is.EqualTo (count + 200));
				Assert.That (oldest.Messages.Single ().Memberships.Single ().UniqueId.Id, Is.EqualTo (201));
				Assert.That (store.ReadImapPage ([key], 0, count, gmailLabel: "Work", keyword: "Review").Messages, Has.Count.EqualTo (2300));
			}, TimeSpan.FromHours (1));
		}

		/// <summary>
		/// Counts a shared Gmail message once in arrival order while retaining its distinct actionable occurrences.
		/// </summary>
		[Test]
		public Task ReplicaPagesRepeatedGmailIdentityByNewestArrival ()
		{
			var server = new Server (4, objectId: false) { Gmail = true };
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				server.BeforeReply = (command, response) =>
					response.Replace ($"X-GM-MSGID {ulong.MaxValue - 2}", $"X-GM-MSGID {ulong.MaxValue}");
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 1, 1);
				var members = page.Messages.Single ().Memberships;

				Assert.That (members.Select (m => m.UniqueId.Id), Is.EqualTo (new uint[] { 1, 3 }));
				var newest = store.CaptureImapResults ([key], MailSortField.Date, true, cancellationToken: token);
				var oldest = store.CaptureImapResults ([key], MailSortField.Date, false, cancellationToken: token);

				Assert.That (newest.Count, Is.EqualTo (3));
				Assert.That (newest.Read (1, 1, token).Messages.Single ().Key, Is.EqualTo (page.Messages.Single ().Key));
				Assert.That (oldest.Read (1, 1, token).Messages.Single ().Memberships, Is.EqualTo (members));
				Assert.That (newest.ReadRows (1, 1, token).Single ().Thread.MembershipKey, Is.EqualTo (members[1].Key));
				Assert.That (oldest.ReadThreads (1, 1, token).Single ().MembershipKey, Is.EqualTo (members[1].Key));
				store.QueueImapFlag (page, members[0].Key, MessageFlags.Flagged, true);
				page = store.ReadImapPage ([key], 1, 2);
				Assert.That (page.Messages[0].Memberships.All (m => m.Flags.HasFlag (MessageFlags.Flagged)), Is.True);
				Assert.That (page.Messages[1].Memberships.Single ().UniqueId.Id, Is.EqualTo (2));
				Assert.That (store.ReadImapPage ([key], 3, 1).Messages, Is.Empty);
			});
		}

		/// <summary>
		/// Verifies Gmail identity, shared state, scoped paging and distinct keyword and label namespaces over IMAP.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaGroupsGmailLabelsBeforePaging (bool objectId)
		{
			var server = new Server (200, objectId) { Gmail = true };
			var account = Guid.NewGuid ();
			var inboxKey = Guid.NewGuid ();
			var projectsKey = Guid.NewGuid ();
			Guid[] scope = [inboxKey, projectsKey];

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (inboxKey, inbox, client.Capabilities, token);
				var partial = store.ReadImapPage (scope, 0, 200);
				var first = partial.Messages[0];

				Assert.That (partial.IsComplete, Is.False);
				Assert.That (partial.Messages[^1].GmailMessageId, Is.EqualTo (ulong.MaxValue));
				Assert.That (first.GmailLabels, Does.Contain ("Later"));
				Assert.That (first.Memberships, Has.Count.EqualTo (1));
				Assert.That (store.ReadImapPage ([projectsKey], 0, 1).Messages, Is.Empty);

				server.BeforeReply = (command, response) => {
					if (command.StartsWith ("UID FETCH ", StringComparison.Ordinal))
						response.Replace (" FLAGS ()", " FLAGS (\\Seen \\Flagged \\Answered Review)");
				};
				await projects.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (projectsKey, projects, client.Capabilities, token);
				store = new OfflineMailStore (path, account);
				var page = store.ReadImapPage (scope, 0, 1, gmailLabel: "Later");
				var hit = page.Messages.Single ();
				var targets = hit.Memberships;

				Assert.That (page.IsComplete, Is.True);
				Assert.That (page.Incarnation, Is.EqualTo (partial.Incarnation));
				Assert.That (page.Revision, Is.GreaterThan (partial.Revision));
				Assert.That (hit.Key, Is.EqualTo (first.Key));
				Assert.That (targets, Has.Count.EqualTo (2));
				Assert.That (targets[0].Key, Is.EqualTo (first.Memberships.Single ().Key));
				Assert.That (targets[0].Key, Is.Not.EqualTo (targets[1].Key));
				Assert.That (targets[0].UniqueId.Id, Is.EqualTo (200));
				Assert.That (targets[0].UniqueId.Validity, Is.EqualTo (Validity));
				Assert.That (targets[1].UniqueId.Id, Is.EqualTo (40));
				Assert.That (targets[1].UniqueId.Validity, Is.EqualTo (Validity + 1));
				Assert.That (targets[0].Flags, Is.EqualTo (SharedFlags));
				Assert.That (targets[1].Flags, Is.EqualTo (SharedFlags | MessageFlags.Answered));
				Assert.That (store.ReadImapPage (scope, 0, 1, keyword: "review").Messages.Single ().Memberships.Single ().Key, Is.EqualTo (targets[1].Key));
				Assert.That (store.ReadImapPage (scope, 0, 1, gmailLabel: "Review").Messages, Is.Empty);
				Assert.That (store.ReadImapPage ([projectsKey], 0, 1).Messages.Single ().Memberships.Single ().Key, Is.EqualTo (targets[1].Key));

				var collision = store.ReadImapPage (scope, 10, 1, gmailLabel: "Later").Messages.Single ();

				Assert.That (collision.MessageId, Is.EqualTo (hit.MessageId));
				Assert.That (collision.Key, Is.Not.EqualTo (hit.Key));
				Assert.That (store.ReadImapPage (scope, 0, 300).Messages, Has.Count.EqualTo (200));

				server.BeforeReply = (command, response) => response.Replace (" \"Later\"", " \"Review\"");
				await store.SynchronizeImapFolderAsync (projectsKey, projects, client.Capabilities, token);
				var refreshed = store.ReadImapPage (scope, 0, 1, gmailLabel: "Review").Messages.Single ();

				Assert.That (refreshed.Key, Is.EqualTo (first.Key));
				Assert.That (refreshed.Memberships.Select (m => m.Key), Is.EqualTo (targets.Select (m => m.Key)));
				Assert.That (refreshed.Memberships.All (m => m.Flags == MessageFlags.None), Is.True);
				Assert.That (refreshed.GmailLabels, Does.Contain ("Projects"));
				Assert.That (store.ReadImapPage (scope, 0, 1, gmailLabel: "Later").Messages, Is.Empty);
				Assert.That (store.ReadImapPage (scope, 0, 1, keyword: "review").Messages, Is.Empty);
				Assert.Throws<InvalidDataException> (() => new OfflineMailStore (path, Guid.NewGuid ()));

				server.BeforeReply = null;
				await inbox.OpenAsync (FolderAccess.ReadOnly, token);
				server.Expunges = 200;
				await client.NoOpAsync (token);
				await store.SynchronizeImapFolderAsync (inboxKey, inbox, client.Capabilities, token);
				var survivor = store.ReadImapPage (scope, 0, 1).Messages.Single ();

				Assert.That (survivor.Key, Is.EqualTo (first.Key));
				Assert.That (survivor.Memberships.Single ().Key, Is.EqualTo (targets[1].Key));
			});
		}

		/// <summary>
		/// Checks that identical EMAILID and Message-Id do not share ordinary IMAP flags or revive a stale UID.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaKeepsOrdinaryDeliveriesAndGenerationsSeparate (bool quick)
		{
			var server = new Server (1, objectId: true) { HighestModSeq = quick ? 10UL : null, QuickResync = quick };
			var inboxKey = Guid.NewGuid ();
			var projectsKey = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				server.BeforeReply = (command, response) => response.Replace (" FLAGS (\\Seen)", " FLAGS ()");
				await store.SynchronizeImapFolderAsync (inboxKey, inbox, client.Capabilities, token);
				server.BeforeReply = null;
				await projects.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (projectsKey, projects, client.Capabilities, token);
				var results = store.ReadImapPage ([inboxKey, projectsKey], 0, 2).Messages;
				var original = results.Single (m => m.Memberships.Single ().FolderKey == inboxKey);

				Assert.That (results, Has.Count.EqualTo (2));
				Assert.That (results[0].MessageId, Is.EqualTo (results[1].MessageId));
				Assert.That (original.GmailLabels, Is.Null);
				Assert.That (original.Memberships.Single ().Flags, Is.EqualTo (MessageFlags.None));
				Assert.That (results.Single (m => m.Key != original.Key).Memberships.Single ().Flags, Is.EqualTo (MessageFlags.Seen));

				await inbox.OpenAsync (FolderAccess.ReadOnly, token);
				server.BeforeReply = (command, response) => response.Replace ($"UIDVALIDITY {Validity}", "UIDVALIDITY 42");
				if (!quick)
					await inbox.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (inboxKey, inbox, client.Capabilities, token);
				var replacement = store.ReadImapPage ([inboxKey], 0, 2).Messages.Single ();

				Assert.That (replacement.Key, Is.Not.EqualTo (original.Key));
				Assert.That (replacement.Memberships.Single ().Key, Is.Not.EqualTo (original.Memberships.Single ().Key));
				Assert.That (replacement.Memberships.Single ().UniqueId.Validity, Is.EqualTo (42));

				server.Expunges = 1;
				await client.NoOpAsync (token);
				await store.SynchronizeImapFolderAsync (inboxKey, inbox, client.Capabilities, token);
				var empty = store.ReadImapPage ([inboxKey], 0, 2);

				Assert.That (empty.IsComplete, Is.True);
				Assert.That (empty.Messages, Is.Empty);
				Assert.That (store.ReadImapPage ([projectsKey], 0, 1).Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.Seen));
			});
		}

		/// <summary>
		/// Reconciles a same-count swap and a cross-label edit without downloading known envelopes again.
		/// </summary>
		[TestCase (false, false), TestCase (true, false), TestCase (true, true)]
		public Task ReplicaRefreshesOnlyNewEnvelopes (bool condstore, bool quick)
		{
			var server = new Server (10, objectId: false) { Gmail = true, HighestModSeq = condstore ? 10UL : null, QuickResync = quick };
			var account = Guid.NewGuid ();
			var inboxKey = Guid.NewGuid ();
			var projectsKey = Guid.NewGuid ();
			var wire = new List<string> ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (inboxKey, inbox, client.Capabilities, token);
				await projects.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (projectsKey, projects, client.Capabilities, token);
				var before = store.ReadImapPage ([inboxKey, projectsKey], 0, 10);

				await inbox.OpenAsync (FolderAccess.ReadOnly, token);
				server.Expunges = server.Arrivals = 1;
				server.Flagged[10] = 12;
				server.HighestModSeq = condstore ? 13UL : null;
				await client.NoOpAsync (token);
				store = new OfflineMailStore (path, account);
				server.BeforeReply = (command, response) => wire.Add (command);
				await store.SynchronizeImapFolderAsync (inboxKey, inbox, client.Capabilities, token);

				var after = store.ReadImapPage ([inboxKey, projectsKey], 0, 20);
				var changed = store.ReadImapPage ([inboxKey, projectsKey], 0, 1, gmailLabel: "Work").Messages.Single ();
				var envelope = wire.Single (line => line.Contains ("ENVELOPE"));

				Assert.That (envelope, Does.StartWith ("UID FETCH 11 "));
				Assert.That (wire.Contains ("UID SEARCH ALL"), Is.EqualTo (!quick));
				Assert.That (wire.Any (line => line.Contains ("CHANGEDSINCE 10")), Is.EqualTo (condstore && !quick));
				if (quick) {
					Assert.That (wire, Does.Contain ($"EXAMINE INBOX (QRESYNC ({Validity} 10))"));
					Assert.That (wire.Single (line => line.StartsWith ("UID FETCH ") && !line.Contains ("ENVELOPE") && !line.Contains ("INTERNALDATE")),
						Does.StartWith ("UID FETCH 10 "));
				}
				Assert.That (after.IsComplete, Is.True);
				Assert.That (after.Messages, Has.Count.EqualTo (10));
				Assert.That (after.Messages[0].Memberships.Single ().UniqueId.Id, Is.EqualTo (11));
				Assert.That (after.Messages.Skip (1).Select (m => m.Key), Is.EqualTo (before.Messages.Take (9).Select (m => m.Key)));
				Assert.That (changed.Key, Is.EqualTo (before.Messages[0].Key));
				Assert.That (changed.Memberships.Select (m => m.Key), Is.EqualTo (before.Messages[0].Memberships.Select (m => m.Key)));
				Assert.That (changed.Memberships.All (m => m.Flags == MessageFlags.Flagged), Is.True);
				Assert.That (changed.Memberships[0].Keywords, Does.Contain ("Review"));
				Assert.That (changed.Memberships[1].Keywords, Is.Empty);
				Assert.That (changed.Memberships[0].ModSeq, Is.EqualTo (condstore ? 12UL : (ulong?) null));
				Assert.That (changed.Memberships[1].ModSeq, Is.EqualTo (condstore ? 1UL : (ulong?) null));
			});
		}

		/// <summary>
		/// Rejects an incomplete or unsupported replica without replacing the account's existing database.
		/// </summary>
		[TestCase (1, typeof (InvalidDataException))]
		[TestCase (2, typeof (NotSupportedException))]
		public void ReplicaRejectsIncompatibleSchemas (int version, Type expectedError)
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-replica-");
			var account = Guid.NewGuid ();
			var incarnation = Guid.NewGuid ();

			try {
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder {
					DataSource = Path.Combine (directory.FullName, "replica.db"),
					Pooling = false
				}.ToString ());
				using var cmd = db.CreateCommand ();

				db.Open ();
				cmd.CommandText = $"""
					PRAGMA application_id=0x444D5250;
					PRAGMA user_version={version};
					CREATE TABLE replica (account TEXT PRIMARY KEY, incarnation TEXT NOT NULL);
					INSERT INTO replica VALUES ($account,$incarnation);
					""";
				cmd.Parameters.AddWithValue ("$account", account);
				cmd.Parameters.AddWithValue ("$incarnation", incarnation);
				cmd.ExecuteNonQuery ();
				db.Close ();

				Assert.Throws (expectedError, () => new OfflineMailStore (directory.FullName, account));
				db.Open ();
				cmd.CommandText = "PRAGMA user_version";
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (version));
				cmd.CommandText = "SELECT incarnation FROM replica WHERE account=$account";
				Assert.That (Guid.Parse ((string) cmd.ExecuteScalar ()!), Is.EqualTo (incarnation));
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Preserves identity and pending edits across restart when a connection's Gmail capabilities change.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaPreservesIdentityModelAcrossRestart (bool gmail)
		{
			var server = new Server (3, objectId: false) { Gmail = gmail };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var incompatible = new ImapCapabilities (gmail ? [] : [ImapCapability.GMailExt1]);

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 1);
				var original = page.Messages.Single ();
				var id = store.QueueImapFlag (page, original.Memberships.Single ().Key, MessageFlags.Seen, true);

				store = new OfflineMailStore (path, account);
				Assert.ThrowsAsync<InvalidOperationException> (() => store.SynchronizeImapFolderAsync (key, inbox, incompatible, token));
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var current = store.ReadImapPage ([key], 0, 1).Messages.Single ();

				Assert.That (current.Key, Is.EqualTo (original.Key));
				Assert.That (current.Memberships.Single ().Key, Is.EqualTo (original.Memberships.Single ().Key));
				Assert.That (current.Memberships.Single ().HasPendingEdits, Is.True);
				Assert.That (store.ReadPendingImapEdits ().Single ().Id, Is.EqualTo (id));
				var held = await store.ReplayImapEditsAsync (account, key, inbox, incompatible, token);

				Assert.That (held?.Id, Is.EqualTo (id));
				Assert.That (held?.State, Is.EqualTo (ImapEditState.Conflict));
				Assert.That (server.Stores, Is.Zero);
			});
		}

		/// <summary>
		/// Reconciles a mailbox first synchronized without MODSEQ before using its new QRESYNC checkpoint.
		/// </summary>
		[Test]
		public Task ReplicaReconcilesMissingCheckpointBeforeUsingQuickResync ()
		{
			var server = new Server (3, objectId: false) { HighestModSeq = 0, QuickResync = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var wire = new List<string> ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var before = store.ReadImapPage ([key], 0, 3);

				Assert.That (before.Messages.All (m => m.Memberships.Single ().ModSeq == null), Is.True);

				server.Flagged[3] = 11;
				server.HighestModSeq = 11;
				server.BeforeReply = (command, response) => wire.Add (command);
				store = new OfflineMailStore (path, account);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var after = store.ReadImapPage ([key], 0, 3);

				Assert.That (wire, Does.Contain ("UID SEARCH ALL"));
				Assert.That (wire.Any (line => line.Contains ("QRESYNC") || line.Contains ("CHANGEDSINCE") || line.Contains ("ENVELOPE")), Is.False);
				Assert.That (after.Incarnation, Is.EqualTo (before.Incarnation));
				Assert.That (after.Messages.Select (m => m.Key), Is.EqualTo (before.Messages.Select (m => m.Key)));
				Assert.That (after.Messages[0].Memberships.Single ().Key, Is.EqualTo (before.Messages[0].Memberships.Single ().Key));
				Assert.That (after.Messages[0].Memberships.Single ().Flags, Is.EqualTo (MessageFlags.Flagged));

				wire.Clear ();
				store = new OfflineMailStore (path, account);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				Assert.That (wire.Single (), Is.EqualTo ($"EXAMINE INBOX (QRESYNC ({Validity} 11))"));
				Assert.That (store.ReadImapPage ([key], 0, 1).Revision, Is.EqualTo (after.Revision));
			});
		}

		/// <summary>
		/// A tagged QRESYNC refusal deselects the folder. Preserve access and reconcile through CONDSTORE.
		/// </summary>
		[Test]
		public Task ReplicaRetriesRejectedQuickSelection ()
		{
			var server = new Server (3, objectId: false) { HighestModSeq = 10, QuickResync = true };
			var key = Guid.NewGuid ();
			var wire = new List<string> ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				server.RejectQuickResync = true;
				server.HighestModSeq = 11;
				server.Flagged[2] = 11;
				server.BeforeReply = (command, response) => wire.Add (command);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);

				Assert.That (inbox.Access, Is.EqualTo (FolderAccess.ReadWrite));
				Assert.That (wire[0], Does.StartWith ("SELECT INBOX (QRESYNC"));
				Assert.That (wire[1], Is.EqualTo ("SELECT INBOX (CONDSTORE)"));
				Assert.That (wire, Does.Contain ("UID SEARCH ALL"));
				Assert.That (wire.Single (line => line.StartsWith ("UID FETCH ")), Does.Contain ("CHANGEDSINCE 10"));
				Assert.That (store.ReadImapPage ([key], 0, 3, keyword: "Review").Messages.Single ().Memberships.Single ().UniqueId.Id, Is.EqualTo (2));
			});
		}

		/// <summary>
		/// Distinguishes an unchanged selection from an unexplained MODSEQ advance without a change report.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaChecksAnEmptyDelta (bool quick)
		{
			var server = new Server (3, objectId: false) { HighestModSeq = 10, QuickResync = quick };
			var key = Guid.NewGuid ();
			var wire = new List<string> ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				server.BeforeReply = (command, response) => {
					wire.Add (command);
					if (command.Contains ("QRESYNC"))
						response.Replace ("* 2 FETCH (UID 2 FLAGS (\\Flagged Review) MODSEQ (11))\r\n", string.Empty);
				};
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				Assert.That (wire.Contains ("UID SEARCH ALL"), Is.EqualTo (!quick));
				Assert.That (wire.Any (line => line.StartsWith ("UID FETCH ")), Is.False);

				wire.Clear ();
				server.Flagged[2] = 11;
				server.HighestModSeq = 11;
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var changed = store.ReadImapPage ([key], 0, 3, keyword: "Review");

				Assert.That (wire, Does.Contain ("UID SEARCH ALL"));
				Assert.That (changed.IsComplete, Is.True);
				Assert.That (changed.Messages.Single ().Memberships.Single ().UniqueId.Id, Is.EqualTo (2));
			});
		}

		/// <summary>
		/// Empty CHANGEDSINCE pages around a single changed occurrence do not retire unchanged UIDs or lose progress.
		/// </summary>
		[Test]
		public Task ReplicaCommitsSparseConditionalPages ()
		{
			var server = new Server (4097, objectId: false) { HighestModSeq = 10 };
			var key = Guid.NewGuid ();
			var account = Guid.NewGuid ();
			var wire = new List<string> ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				server.Flagged[2049] = 11;
				server.HighestModSeq = 11;
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 4097);

				Assert.That (page.IsComplete, Is.True);
				Assert.That (page.Messages, Has.Count.EqualTo (4097));
				Assert.That (page.Messages[2048].Memberships.Single ().Flags, Is.EqualTo (MessageFlags.Flagged));

				server.Flagged[4097] = 12;
				server.HighestModSeq = 12;
				server.BeforeReply = (command, response) => wire.Add (command);
				store = new OfflineMailStore (path, account);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				Assert.That (wire.Count (line => line.Contains ("CHANGEDSINCE 11")), Is.EqualTo (3));
				Assert.That (store.ReadImapPage ([key], 0, 3, keyword: "Review").Messages, Has.Count.EqualTo (2));
			});
		}

		/// <summary>
		/// Checks that a high per-message FETCH cannot skip a lower change and NOMODSEQ invalidates the checkpoint.
		/// </summary>
		[Test]
		public Task ReplicaUsesTheSelectBoundaryAcrossRestarts ()
		{
			var server = new Server (3, objectId: false) { HighestModSeq = 10 };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var wire = new List<string> ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				server.Flagged[2] = 22;
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				Assert.That (inbox.HighestModSeq, Is.EqualTo (22));

				server.HighestModSeq = 22;
				server.Flagged[3] = 15;
				server.BeforeReply = (command, response) => wire.Add (command);
				store = new OfflineMailStore (path, account);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var flags = store.ReadImapPage ([key], 0, 3, keyword: "Review");

				Assert.That (wire.Single (line => line.StartsWith ("UID FETCH ")), Does.Contain ("CHANGEDSINCE 10"));
				Assert.That (flags.Messages.Select (m => m.Memberships.Single ().ModSeq), Is.EqualTo (new ulong[] { 15, 22 }));

				wire.Clear ();
				server.HighestModSeq = 0;
				server.Flagged.Clear ();
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				Assert.That (wire.Any (line => line.Contains ("CHANGEDSINCE")), Is.False);
				Assert.That (store.ReadImapPage ([key], 0, 3).Messages.All (m => m.Memberships.Single ().ModSeq == null), Is.True);
				Assert.That (store.ReadImapPage ([key], 0, 3, keyword: "Review").Messages, Is.Empty);

				wire.Clear ();
				server.HighestModSeq = 30;
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				Assert.That (wire.Single (line => line.StartsWith ("UID FETCH ")), Does.Not.Contain ("CHANGEDSINCE"));
			});
		}

		/// <summary>
		/// Falls back when QRESYNC cannot explain EXISTS, and never checkpoints a partial or stale Gmail observation.
		/// </summary>
		[TestCase (false, false), TestCase (true, false), TestCase (true, true)]
		public Task ReplicaReconcilesMissingQuickResponsesAndIncompleteGmailChanges (bool stale, bool reconcile)
		{
			var server = new Server (10, objectId: false) { HighestModSeq = 10, QuickResync = true, Gmail = true };
			var key = Guid.NewGuid ();
			var account = Guid.NewGuid ();
			var wire = new List<string> ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				server.Expunges = server.Arrivals = 1;
				server.HighestModSeq = 12;
				await client.NoOpAsync (token);
				server.BeforeReply = (command, response) => {
					wire.Add (command);
					response.Replace ("* 10 FETCH (UID 11 FLAGS () MODSEQ (12))\r\n", string.Empty);
				};
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				Assert.That (wire, Does.Contain ("UID SEARCH ALL"));
				Assert.That (store.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ().UniqueId.Id, Is.EqualTo (11));

				server.HighestModSeq = 15;
				server.Flagged[10] = 15;
				wire.Clear ();
				server.BeforeReply = (command, response) => {
					wire.Add (command);
					if (reconcile && command.Contains ("QRESYNC"))
						response.Replace ("UIDNEXT 12", "UIDNEXT 13");
					if (command.StartsWith ("UID FETCH ", StringComparison.Ordinal)) {
						if (stale)
							response.Replace ("MODSEQ (15)", "MODSEQ (14)");
						else
							response.Replace (" X-GM-LABELS (\\Inbox \"Projects\" \"Later\" \"Work\")", string.Empty);
					}
				};
				Assert.ThrowsAsync<InvalidDataException> (() => store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token));
				var interrupted = store.ReadImapPage ([key], 0, 1, gmailLabel: "Later");

				Assert.That (wire.Contains ("UID SEARCH ALL"), Is.EqualTo (reconcile));
				Assert.That (interrupted.IsComplete, Is.False);
				Assert.That (interrupted.Messages.Single ().GmailLabels, Does.Not.Contain ("Work"));

				wire.Clear ();
				server.BeforeReply = (command, response) => wire.Add (command);
				store = new OfflineMailStore (path, account);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				Assert.That (wire, Does.Contain ("UID SEARCH ALL"));
				Assert.That (wire.Any (line => line.Contains ("QRESYNC") || line.Contains ("CHANGEDSINCE")), Is.False);
				Assert.That (store.ReadImapPage ([key], 0, 1, gmailLabel: "Work").Messages.Single ().Key, Is.EqualTo (interrupted.Messages.Single ().Key));
			});
		}

		/// <summary>
		/// Rejects an inventory when the server replaces one UID during FETCH without changing the count.
		/// </summary>
		[Test]
		public Task ReplicaRejectsSameCountChurn ()
		{
			var server = new Server (2, objectId: false);
			var key = Guid.NewGuid ();

			server.BeforeReply = (command, response) => {
				if (command.StartsWith ("UID FETCH ", StringComparison.Ordinal))
					response.Append ("* 1 EXPUNGE\r\n* 2 EXISTS\r\n");
			};
			return WithReplicaAsync (server, (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				Assert.ThrowsAsync<InvalidOperationException> (() => store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token));
				var page = store.ReadImapPage ([key], 0, 2);

				Assert.That (inbox.Count, Is.EqualTo (2));
				Assert.That (page.IsComplete, Is.False);
				Assert.That (page.Messages, Is.Empty);
				return Task.CompletedTask;
			});
		}

		/// <summary>
		/// Exercises interruption between durable pages and rollback of a conflicting Gmail binding inside a page.
		/// </summary>
		[Test]
		public Task ReplicaRetriesAnIncompleteInventoryWithoutReplacingIdentities ()
		{
			var server = new Server (2049, objectId: false) { Gmail = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			int requests = 0;

			server.BeforeReply = (command, response) => {
				if (command.StartsWith ("UID FETCH ", StringComparison.Ordinal) && ++requests == 2)
					response.Clear ();
			};
			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				Assert.ThrowsAsync<InvalidDataException> (() => store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token));
				store = new OfflineMailStore (path, account);
				var interrupted = store.ReadImapPage ([key], 0, 2050);
				var first = interrupted.Messages[^1];

				Assert.That (interrupted.IsComplete, Is.False);
				Assert.That (interrupted.Messages, Has.Count.EqualTo (2048));
				server.BeforeReply = null;
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var resumed = store.ReadImapPage ([key], 0, 2050);

				Assert.That (resumed.IsComplete, Is.True);
				Assert.That (resumed.Messages, Has.Count.EqualTo (2049));
				Assert.That (resumed.Messages[^1].Memberships.Single ().Key, Is.EqualTo (first.Memberships.Single ().Key));

				server.BeforeReply = (command, response) => {
					response.Replace (" FLAGS ()", " FLAGS (\\Flagged)");
					response.Replace ($"X-GM-MSGID {ulong.MaxValue - 1}", "X-GM-MSGID 123");
				};
				Assert.ThrowsAsync<InvalidDataException> (() => store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token));
				var failed = store.ReadImapPage ([key], 2048, 1);

				Assert.That (failed.IsComplete, Is.False);
				Assert.That (failed.Messages.Single ().Key, Is.EqualTo (first.Key));
				Assert.That (failed.Messages.Single ().Memberships.Single ().Flags, Is.EqualTo (MessageFlags.None));
			});
		}
	}
}
