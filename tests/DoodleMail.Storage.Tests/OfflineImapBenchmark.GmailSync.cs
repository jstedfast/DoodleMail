// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Publishes Inbox before opening localized All Mail, keeps Spam and Trash separate,
		/// and binds a user label only after observing its own UIDs.
		/// </summary>
		[Test]
		public Task ReplicaGmailSyncPrioritizesForegroundAndReusesEnvelopes ()
		{
			var server = new Server (10, objectId: false) { Gmail = true, Archived = 2 };
			var selected = Guid.NewGuid ();
			var all = Guid.NewGuid ();
			var label = Guid.NewGuid ();
			var junk = Guid.NewGuid ();
			var trash = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());
				var folders = new Dictionary<Guid, IMailFolder> {
					[label] = projects,
					[junk] = await client.GetFolderAsync ("Indesirables", token),
					[trash] = await client.GetFolderAsync ("Corbeille", token),
					[all] = await client.GetFolderAsync ("Tous", token),
					[selected] = inbox
				};
				var wire = new List<string> ();
				await using var sync = store.SynchronizeGmailFoldersAsync (selected, folders, client.Capabilities, token).GetAsyncEnumerator ();

				server.BeforeReply = (command, response) => wire.Add (command);
				Assert.That (await sync.MoveNextAsync (), Is.True);
				Assert.That (sync.Current, Is.EqualTo (selected));
				Assert.That (inbox.IsOpen, Is.True);
				Assert.That (wire.Any (line => line.StartsWith ("EXAMINE ")), Is.False);
				var page = store.ReadImapPage ([selected], 0, 1);
				var first = page.Messages.Single ();

				Assert.That (page.IsComplete, Is.True);
				Assert.That (store.ReadImapPage ([all], 0, 1).IsComplete, Is.False);
				store.QueueGmailLabel (page, first.Memberships.Single ().Key, "Pending", true);
				wire.Clear ();
				Assert.That (await sync.MoveNextAsync (), Is.True);
				Assert.That (sync.Current, Is.EqualTo (all));
				Assert.That (wire.Single (line => line.Contains ("ENVELOPE")), Does.StartWith ("UID FETCH 1:2 "));
				Assert.That (wire.Single (line => line.Contains ("INTERNALDATE")), Does.StartWith ("UID FETCH 1:12 "));
				var archived = store.ReadImapPage ([all], 0, 12);
				var known = store.ReadImapPage ([all], 0, 2, gmailLabel: "Projects").Messages[0];

				Assert.That (archived.Messages, Has.Count.EqualTo (12));
				Assert.That (archived.Messages[0].MessageId, Is.EqualTo ("m12@example.test"));
				Assert.That (archived.Messages[0].GmailLabels, Does.Not.Contain ("\\Inbox"));
				Assert.That (known.Key, Is.EqualTo (first.Key));
				Assert.That (known.Subject, Is.EqualTo (first.Subject));
				Assert.That (known.GmailLabels, Does.Contain ("Pending"));
				Assert.That (known.Memberships.Single ().UniqueId.Id, Is.EqualTo (12));
				Assert.That (known.Memberships.Single ().UniqueId.Validity, Is.EqualTo (Validity + 2));
				Assert.That (store.ReadImapPage ([label], 0, 2).Messages, Is.Empty);

				Assert.That (await sync.MoveNextAsync (), Is.True);
				Assert.That (sync.Current, Is.EqualTo (junk));
				Assert.That (await sync.MoveNextAsync (), Is.True);
				Assert.That (sync.Current, Is.EqualTo (trash));
				Assert.That (store.ReadImapPage ([junk], 0, 1).Messages.Single ().GmailLabels, Does.Contain ("\\Spam"));
				Assert.That (store.ReadImapPage ([trash], 0, 1).Messages.Single ().GmailLabels, Does.Contain ("\\Trash"));
				wire.Clear ();
				Assert.That (await sync.MoveNextAsync (), Is.True);
				Assert.That (sync.Current, Is.EqualTo (label));
				Assert.That (await sync.MoveNextAsync (), Is.False);
				Assert.That (wire.Any (line => line.Contains ("ENVELOPE")), Is.False);
				var scope = folders.Keys.ToArray ();
				var grouped = store.ReadImapPage (scope, 0, 1, gmailLabel: "Pending").Messages.Single ();

				Assert.That (grouped.Memberships.Select (m => m.UniqueId.Id), Is.EqualTo (new uint[] { 10, 12, 2 }));
				Assert.That (grouped.Memberships.All (m => m.HasPendingEdits), Is.True);
				Assert.That (store.ReadImapPage (scope, 0, 20).Messages, Has.Count.EqualTo (14));
			});
		}

		/// <summary>
		/// A selected label can synchronize alone. Cancelling before the next turn leaves Inbox untouched.
		/// </summary>
		[Test]
		public Task ReplicaGmailSyncDoesNotRequireAllMail ()
		{
			var server = new Server (10, objectId: false) { Gmail = true };
			var selected = Guid.NewGuid ();
			var other = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());
				var folders = new Dictionary<Guid, IMailFolder> { [other] = inbox, [selected] = projects };
				using var stop = CancellationTokenSource.CreateLinkedTokenSource (token);
				await using var sync = store.SynchronizeGmailFoldersAsync (selected, folders, client.Capabilities).GetAsyncEnumerator (stop.Token);

				Assert.That (await sync.MoveNextAsync (), Is.True);
				Assert.That (sync.Current, Is.EqualTo (selected));
				stop.Cancel ();
				Assert.CatchAsync<OperationCanceledException> (() => sync.MoveNextAsync ().AsTask ());
				Assert.That (projects.IsOpen, Is.True);
				Assert.That (store.ReadImapPage ([selected], 0, 3).Messages, Has.Count.EqualTo (2));
				Assert.That (store.ReadImapPage ([other], 0, 1).IsComplete, Is.False);
			});
		}

		/// <summary>
		/// Failure between Gmail identity and envelope observations cannot publish a partial batch,
		/// replace a known logical message, or advance the background folder's checkpoint.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaGmailSyncRejectsMissingOrReassignedEnvelopes (bool wrongId)
		{
			var server = new Server (5, objectId: false) { Gmail = true, Archived = 2, HighestModSeq = 10 };
			var account = Guid.NewGuid ();
			var selected = Guid.NewGuid ();
			var all = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				var folder = await client.GetFolderAsync ("Tous", token);

				await store.SynchronizeImapFolderAsync (selected, inbox, client.Capabilities, token);
				var first = store.ReadImapPage ([selected], 0, 1).Messages.Single ();

				await folder.OpenAsync (FolderAccess.ReadOnly, token);
				server.BeforeReply = (command, response) => {
					if (command.Contains ("ENVELOPE")) {
						if (wrongId)
							response.Replace ($"X-GM-MSGID {ulong.MaxValue - 5}", $"X-GM-MSGID {first.GmailMessageId}");
						else
							response.Clear ();
					}
				};
				Assert.ThrowsAsync<InvalidDataException> (() => store.SynchronizeImapFolderAsync (all, folder, client.Capabilities, token));
				store = new OfflineMailStore (path, account);
				var incomplete = store.ReadImapPage ([all], 0, 7);

				Assert.That (incomplete.IsComplete, Is.False);
				Assert.That (incomplete.Messages, Is.Empty);
				Assert.That (store.ReadImapPage ([selected], 0, 1).Messages.Single ().Key, Is.EqualTo (first.Key));
				server.BeforeReply = null;
				await store.SynchronizeImapFolderAsync (all, folder, client.Capabilities, token);
				var complete = store.ReadImapPage ([all, selected], 0, 7);

				Assert.That (complete.IsComplete, Is.True);
				Assert.That (complete.Messages, Has.Count.EqualTo (7));
				Assert.That (complete.Messages[2].Key, Is.EqualTo (first.Key));
				Assert.That (complete.Messages[2].Memberships, Has.Count.EqualTo (2));
			});
		}

		/// <summary>
		/// Measures the foreground and each background inventory independently, counting requested
		/// envelopes rather than inferring network savings from SQLite deduplication.
		/// </summary>
		[Test, Explicit ("Measures hybrid Gmail synchronization on 350,000 memberships for #67.")]
		public Task CandidateGmailHybrid ()
		{
			var server = new Server (50000, objectId: false) { Gmail = true, Archived = 200000 };
			var selected = Guid.NewGuid ();
			var all = Guid.NewGuid ();
			var label = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());
				var folders = new Dictionary<Guid, IMailFolder> {
					[selected] = inbox,
					[label] = projects,
					[all] = await client.GetFolderAsync ("Tous", token)
				};
				using var meter = new WalMeter (path, "replica.db");
				int envelopes = 0;

				server.BeforeReply = (command, response) => {
					if (command.StartsWith ("UID FETCH ", StringComparison.Ordinal) && command.Contains ("ENVELOPE")) {
						if (!UniqueIdSet.TryParse (command.Split (' ')[2], out var ids))
							throw new InvalidDataException ("Invalid envelope UID set.");
						envelopes += ids.Count;
					}
				};
				meter.Start ();
				await foreach (var key in store.SynchronizeGmailFoldersAsync (selected, folders, client.Capabilities, token)) {
					meter.Report ($"{folders[key].FullName}: {envelopes} envelopes");
					Assert.That (envelopes, Is.EqualTo (key == selected ? 50000 : key == all ? 200000 : 0));
					envelopes = 0;
					meter.Start ();
				}
				var result = store.ReadImapPage (folders.Keys, 0, 1, gmailLabel: "Projects");

				Assert.That (result.IsComplete, Is.True);
				Assert.That (result.Messages.Single ().Memberships, Has.Count.EqualTo (2));
			}, TimeSpan.FromHours (1));
		}
	}
}
