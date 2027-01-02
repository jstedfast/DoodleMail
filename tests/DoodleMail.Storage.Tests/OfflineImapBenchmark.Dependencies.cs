// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// A single account pass follows a staged move across mailbox selections, including the
		/// destination flag that cannot acquire a UID until the producer is verified.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaAccountPassFollowsFilingDependencies (bool gmail)
		{
			var peer = new FilingPeer { AllowDelete = true, NativeMove = false };
			var server = new Server (3, objectId: false) { Replay = true, Gmail = gmail, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var key = page.Messages.Single ().Memberships.Single ().Key;

				if (gmail) {
					store.QueueGmailFiling (page, [key], GmailFilingAction.Move, peer.Destination);
					store.QueueImapFlag (store.ReadImapPage ([peer.Source], 0, 1), key, MessageFlags.Flagged, true);
				} else {
					store.QueueImapFlag (page, key, MessageFlags.Flagged, true);
					var operation = store.QueueImapFiling (store.ReadImapPage ([peer.Source], 0, 1), [key], peer.Destination, true);

					store.QueueImapFilingFlag (store.ReadImapFiling (operation).Single ().ResultKey, MessageFlags.Flagged, true);
				}

				peer.Reply = command => {
					if (command == "UID COPY 3 Projects") {
						peer.Projects.Add (37, 3);
						return "OK [COPYUID 18 3 37] copied";
					}
					Assert.That (command, Is.EqualTo ("UID EXPUNGE 3"));
					Assert.That (peer.Deleted.Remove (3), Is.True);
					peer.Removed.Add (3);
					return "OK removed";
				};
				server.StoreReply = command => {
					peer.Commands.Add (command);
					switch (command) {
					case "UID STORE 3 +FLAGS.SILENT (\\Flagged)":
						server.Flagged.Add (3, 1);
						break;
					case "UID STORE 3 +FLAGS.SILENT (\\Deleted)":
						peer.Deleted.Add (3, 1);
						break;
					case "UID STORE 3 +X-GM-LABELS.SILENT (Projects)":
						peer.Projects.Add (37, 3);
						break;
					case "UID STORE 3 -X-GM-LABELS.SILENT (\\Inbox)":
						peer.Removed.Add (3);
						break;
					case "UID STORE 37 +FLAGS.SILENT (\\Flagged)":
						server.Flagged.Add (37, 1);
						break;
					default:
						throw new AssertionException ("Unexpected STORE: " + command);
					}
					return "OK stored";
				};

				store = new OfflineMailStore (path, peer.Account);
				Assert.ThrowsAsync<InvalidOperationException> (() => store.ReplayImapAccountAsync (Guid.NewGuid (), client, token));
				Assert.That (await store.ReplayImapAccountAsync (peer.Account, client, token), Is.Null);
				Assert.That (peer.Commands, Is.EqualTo (gmail ? new[] {
					"UID STORE 3 +X-GM-LABELS.SILENT (Projects)", "UID STORE 3 -X-GM-LABELS.SILENT (\\Inbox)",
					"UID STORE 37 +FLAGS.SILENT (\\Flagged)"
				} : new[] {
					"UID STORE 3 +FLAGS.SILENT (\\Flagged)", "UID COPY 3 Projects", "UID STORE 3 +FLAGS.SILENT (\\Deleted)",
					"UID EXPUNGE 3", "UID STORE 37 +FLAGS.SILENT (\\Flagged)"
				}));
			});
		}

		/// <summary>
		/// A confirmed disappearance drops the unsent producer and its provisional flags together.
		/// Losing only the destination does not invalidate later edits to the original source.
		/// </summary>
		[TestCase ("inventory")]
		[TestCase ("preflight")]
		[TestCase ("destination")]
		public Task ReplicaDropsOnlyObsoleteFilingWork (string missing)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Filing = peer, Replay = true };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 3);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();
				var operation = store.QueueImapFiling (page, [keys[0]], peer.Destination, true);
				var result = store.ReadImapFiling (operation).Single ().ResultKey;

				store.QueueImapFilingFlag (result, MessageFlags.Flagged, true);
				store.QueueImapFilingFlag (result, MessageFlags.Seen, true);
				var same = store.QueueImapFlag (store.ReadImapPage ([peer.Source], 0, 3), keys[0], MessageFlags.Seen, true);
				var other = store.QueueImapFlag (store.ReadImapPage ([peer.Source], 0, 3), keys[1], MessageFlags.Seen, false);

				if (missing == "destination")
					peer.MissingDestination = true;
				else
					peer.Removed.Add (3);
				if (missing == "inventory") {
					await inbox.OpenAsync (FolderAccess.ReadOnly, token);
					await store.SynchronizeImapFolderAsync (peer.Source, inbox, client.Capabilities, token);
				} else {
					await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				}

				store = new OfflineMailStore (path, peer.Account);
				var receipt = store.ReadImapFiling (operation).Single ();

				Assert.That (receipt is { Discarded: true, State: null, Acknowledged: null, Delivered: false }, Is.True);
				Assert.That (receipt.SourceRemoved, Is.EqualTo (missing == "destination" ? null : (bool?) true));
				Assert.That (store.ReadPendingImapEdits ().Select (e => e.Id), Is.EqualTo (missing == "destination" ? new[] { same, other } : new[] { other }));
				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				Assert.That (await store.ReplayImapEditsAsync (peer.Account, peer.Source, inbox, client.Capabilities, token), Is.Null);
				Assert.That (peer.Commands, Is.Empty);
				Assert.That (server.Stores, Is.EqualTo (missing == "destination" ? 2 : 1));
			});
		}

		/// <summary>
		/// Do not treat an omitted FETCH row as proof that a UID is gone. SEARCH must agree.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaChecksMissingFlagTargets (bool gone)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var key = page.Messages.Single ().Memberships.Single ().Key;
				var id = store.QueueImapFlag (page, key, MessageFlags.Seen, true);

				if (gone)
					peer.Removed.Add (3);
				server.BeforeReply = (command, response) => {
					if (command.StartsWith ("UID FETCH ", StringComparison.Ordinal))
						response.Clear ();
				};
				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				var next = await store.ReplayImapEditsAsync (peer.Account, peer.Source, inbox, client.Capabilities, token);

				if (gone)
					Assert.That (next, Is.Null);
				else
					Assert.That (next?.Id, Is.EqualTo (id));
				Assert.That (store.ReadImapPage ([peer.Source], 0, 3).Messages, Has.Count.EqualTo (gone ? 2 : 3));
				Assert.That (server.Stores, Is.Zero);
			});
		}

		/// <summary>
		/// A held filing blocks its source and result, not another copy, even after reopening the replica.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaBypassesUnresolvedFiling (bool denied)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Filing = peer, Replay = true };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 2);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();
				var first = store.QueueImapFiling (page, [keys[0]], peer.Destination, true);
				var receipt = store.ReadImapFiling (first).Single ();
				var flag = store.QueueImapFilingFlag (receipt.ResultKey, MessageFlags.Flagged, true);
				var same = store.QueueImapFlag (store.ReadImapPage ([peer.Source], 0, 2), keys[0], MessageFlags.Seen, true);
				var second = store.QueueImapFiling (store.ReadImapPage ([peer.Source], 0, 2), [keys[1]], peer.Destination, false);

				peer.Reply = command => denied ? "NO [NOPERM] denied" : "OK no mapping";
				var next = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				Assert.That (next?.Filing?.OperationId, Is.EqualTo (second));
				store = new OfflineMailStore (path, peer.Account);
				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				Assert.That (await store.ReplayImapEditsAsync (peer.Account, peer.Source, inbox, client.Capabilities, token), Is.EqualTo (next));
				peer.Reply = command => {
					peer.Projects.Add (37, 2);
					return "OK [COPYUID 18 2 37] copied";
				};
				var held = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				Assert.That (held?.Id, Is.EqualTo (receipt.EditId));
				Assert.That (held?.State, Is.EqualTo (denied ? ImapEditState.Conflict : ImapEditState.Uncertain));
				Assert.That (store.ReadImapFiling (second).Single ().Delivered, Is.True);
				Assert.That (store.ReadPendingImapEdits ().Select (e => e.Id), Is.EqualTo (new[] { receipt.EditId, flag, same }));
				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID MOVE 3 Projects", "UID COPY 2 Projects" }));
				Assert.That (server.Stores, Is.Zero);
			});
		}

		/// <summary>
		/// Only shared, unsent edits follow a Gmail message. The alternate UID may arrive later and
		/// must still identify the original X-GM-MSGID before STORE.
		/// </summary>
		[TestCase (true, false)]
		[TestCase (false, false)]
		[TestCase (true, true)]
		public Task ReplicaRebindsSharedGmailEdits (bool known, bool replaced)
		{
			var server = new Server (5, objectId: true) { Gmail = true, Replay = true, HighestModSeq = 10 };
			var account = Guid.NewGuid ();
			var source = Guid.NewGuid ();
			var destination = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (source, inbox, client.Capabilities, token);
				if (known) {
					await projects.OpenAsync (FolderAccess.ReadOnly, token);
					await store.SynchronizeImapFolderAsync (destination, projects, client.Capabilities, token);
					await inbox.OpenAsync (FolderAccess.ReadOnly, token);
				}
				var page = store.ReadImapPage ([source], 0, 1);
				var message = page.Messages.Single ();
				var member = message.Memberships.Single ().Key;
				var star = store.QueueImapFlag (page, member, MessageFlags.Flagged, true);
				var label = store.QueueGmailLabel (store.ReadImapPage ([source], 0, 1), member, "Work", true);

				store.QueueImapFlag (store.ReadImapPage ([source], 0, 1), member, MessageFlags.Answered, true);
				server.Expunges = 5;
				await client.NoOpAsync (token);
				await store.SynchronizeImapFolderAsync (source, inbox, client.Capabilities, token);
				store = new OfflineMailStore (path, account);
				Assert.That (store.ReadPendingImapEdits ().Select (e => e.Id), Is.EqualTo (new[] { star, label }));
				if (!known) {
					await inbox.OpenAsync (FolderAccess.ReadWrite, token);
					var waiting = await store.ReplayImapEditsAsync (account, source, inbox, client.Capabilities, token);

					Assert.That (waiting?.Id, Is.EqualTo (star));
					Assert.That (waiting?.Problem, Does.Contain ("synchronized occurrence"));
					Assert.That (server.Stores, Is.Zero);
				}

				await projects.OpenAsync (FolderAccess.ReadWrite, token);
				if (!known)
					await store.SynchronizeImapFolderAsync (destination, projects, client.Capabilities, token);
				var rebound = store.ReadPendingImapEdits ();

				Assert.That (rebound.All (e => e.FolderKey == destination && e.MessageKey == message.Key &&
					e.UniqueId.Id == 1 && e.UniqueId.Validity == Validity + 1), Is.True);
				if (replaced)
					server.BeforeReply = (command, response) => response.Replace ($"X-GM-MSGID {message.GmailMessageId}", "X-GM-MSGID 42");
				server.StoreReply = command => {
					Assert.That (command, Is.EqualTo ("UID STORE 1 (UNCHANGEDSINCE 1) +FLAGS.SILENT (\\Flagged)"));
					server.Flagged[5] = 11;
					return "OK stored";
				};
				var next = await store.ReplayImapEditsAsync (account, destination, projects, client.Capabilities, token);

				if (replaced) {
					Assert.That (next?.State, Is.EqualTo (ImapEditState.Conflict));
					Assert.That (store.ReadPendingImapEdits ().Last ().Id, Is.EqualTo (label));
				} else {
					Assert.That (next, Is.Null);
					Assert.That (store.ReadImapPage ([destination], 0, 1, gmailLabel: "Work").Messages.Single ().Key, Is.EqualTo (message.Key));
				}
				Assert.That (server.Stores, Is.EqualTo (replaced ? 0 : 1));
			});
		}

		/// <summary>
		/// An interrupted STORE stays pinned to its original UID and blocks only the same Gmail message,
		/// including later edits queued on a different placement of that message.
		/// </summary>
		[Test]
		public Task ReplicaNeverResendsUncertainGmailWorkThroughAnotherPlacement ()
		{
			var server = new Server (10, objectId: false) { Gmail = true, Replay = true, InterruptStore = true };
			var account = Guid.NewGuid ();
			var source = Guid.NewGuid ();
			var destination = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (source, inbox, client.Capabilities, token);
				await projects.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (destination, projects, client.Capabilities, token);
				var page = store.ReadImapPage ([source], 5, 1);
				var first = store.QueueImapFlag (page, page.Messages.Single ().Memberships.Single ().Key, MessageFlags.Seen, false);
				var copies = store.ReadImapPage ([destination], 0, 2);
				var later = store.QueueGmailLabel (copies, copies.Messages[1].Memberships.Single ().Key, "Work", true);

				store.QueueImapFlag (store.ReadImapPage ([destination], 0, 1), copies.Messages[0].Memberships.Single ().Key, MessageFlags.Flagged, true);
				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				Assert.ThrowsAsync<MailKit.Net.Imap.ImapProtocolException> (() => store.ReplayImapEditsAsync (account, source, inbox, client.Capabilities, token));

				server.InterruptStore = false;
				server.Expunges = 5;
				await WithReplicaAsync (server, async (_, retry, folder, other, stop) => {
					store = new OfflineMailStore (path, account);
					await retry.NoOpAsync (stop);
					await store.SynchronizeImapFolderAsync (source, folder, retry.Capabilities, stop);
					await other.OpenAsync (FolderAccess.ReadWrite, stop);
					server.StoreReply = command => {
						Assert.That (command, Is.EqualTo ("UID STORE 2 +FLAGS.SILENT (\\Flagged)"));
						server.Flagged[10] = 1;
						return "OK stored";
					};
					await store.ReplayImapEditsAsync (account, destination, other, retry.Capabilities, stop);
					var pending = store.ReadPendingImapEdits ();

					Assert.That (pending.Select (edit => edit.Id), Is.EqualTo (new[] { first, later }));
					Assert.That (pending[0].State, Is.EqualTo (ImapEditState.Uncertain));
					Assert.That (pending[0].FolderKey, Is.EqualTo (source));
					Assert.That (pending[1].FolderKey, Is.EqualTo (destination));
					Assert.That (server.Stores, Is.EqualTo (2));
				});
			});
		}

		/// <summary>
		/// Seeing a new generation before synchronization must not authorize the recycled UID.
		/// Only a complete inventory and fresh Gmail identity verification can release the edit.
		/// </summary>
		[Test]
		public Task ReplicaWaitsForGmailGenerationReconciliation ()
		{
			var server = new Server (3, objectId: true) { Gmail = true, Replay = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 1);
				var original = page.Messages.Single ().Memberships.Single ();

				store.QueueImapFlag (page, original.Key, MessageFlags.Seen, true);
				server.BeforeReply = (command, response) => response.Replace ($"UIDVALIDITY {Validity}", "UIDVALIDITY 42");
				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				var deferred = await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token);

				Assert.That (deferred?.State, Is.EqualTo (ImapEditState.Queued));
				Assert.That (deferred?.MembershipKey, Is.EqualTo (original.Key));
				Assert.That (server.Stores, Is.Zero);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var rebound = store.ReadPendingImapEdits ().Single ();

				Assert.That (rebound.UniqueId.Validity, Is.EqualTo (42));
				Assert.That (rebound.MembershipKey, Is.Not.EqualTo (original.Key));
				Assert.That (await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token), Is.Null);
				Assert.That (server.Stores, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// Retry only a verified unmet delta after a temporary rejection or an unrelated MODIFIED change,
		/// and do not spin on the same server response in one replay pass.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaDefersRetryableStore (bool modified)
		{
			var server = new Server (3, objectId: false) { Replay = true, HighestModSeq = 10 };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 1);
				var id = store.QueueImapFlag (page, page.Messages.Single ().Memberships.Single ().Key, MessageFlags.Flagged, true);

				server.StoreReply = command => {
					if (server.Stores == 1) {
						if (modified)
							server.BeforeReply = (line, response) => response.Replace ("UID 3 MODSEQ (1) FLAGS ()", "UID 3 MODSEQ (11) FLAGS (\\Answered)");
						return modified ? "OK [MODIFIED 3] changed" : "NO [UNAVAILABLE] busy";
					}
					Assert.That (command, Is.EqualTo ($"UID STORE 3 (UNCHANGEDSINCE {(modified ? 11 : 1)}) +FLAGS.SILENT (\\Flagged)"));
					server.Flagged[3] = 12;
					return "OK stored";
				};
				var retry = await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token);

				Assert.That (retry?.Id, Is.EqualTo (id));
				Assert.That (retry?.State, Is.EqualTo (ImapEditState.Queued));
				Assert.That (server.Stores, Is.EqualTo (1));
				store = new OfflineMailStore (path, account);
				Assert.That (await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token), Is.Null);
				Assert.That (server.Stores, Is.EqualTo (2));
			});
		}
	}
}
