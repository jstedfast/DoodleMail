// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Imap;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		sealed class FilingPeer
		{
			internal readonly Guid Account = Guid.NewGuid ();
			internal readonly Guid Source = Guid.NewGuid ();
			internal readonly Guid Destination = Guid.NewGuid ();
			internal readonly HashSet<uint> Removed = new HashSet<uint> ();
			internal readonly Dictionary<uint, ulong> Deleted = new Dictionary<uint, ulong> ();
			internal readonly SortedDictionary<uint, uint> Projects = new SortedDictionary<uint, uint> { [1] = 1 };
			internal readonly List<string> Commands = new List<string> ();
			internal string? SpecialUse;
			internal Func<string, string?> Reply = command => throw new InvalidDataException ($"Unexpected filing: {command}");
			internal bool InterruptVerification;
			internal bool MissingDestination;
			internal bool AllowDelete;
			internal bool NativeMove = true;

			/// <summary>
			/// Captures two complete mailboxes with distinct generations, both containing UID 1.
			/// </summary>
			internal async Task<OfflineMailStore> SeedAsync (string path, ImapClient client, IMailFolder inbox, IMailFolder projects,
				CancellationToken cancellationToken)
			{
				var store = new OfflineMailStore (path, Account);

				await store.SynchronizeImapFolderAsync (Source, inbox, client.Capabilities, cancellationToken);
				await projects.OpenAsync (FolderAccess.ReadOnly, cancellationToken);
				await store.SynchronizeImapFolderAsync (Destination, projects, client.Capabilities, cancellationToken);
				return store;
			}
		}

		/// <summary>
		/// Binds reversed COPYUID pairs in server order, then sends the dependent flag only on its verified destination.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaFilesExactMembershipsAndBindsDependentFlags (bool move)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: true) { Replay = true, Filing = peer, HighestModSeq = 10 };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 3);
				var keys = page.Messages.Take (2).Select (m => m.Memberships.Single ().Key).ToArray ();
				var operation = store.QueueImapFiling (page, keys, peer.Destination, move, token);
				var pending = store.ReadImapFiling (operation);
				var dependent = store.QueueImapFilingFlag (pending[0].ResultKey, MessageFlags.Flagged, true);

				Assert.That (pending.Select (item => item.SourceKey), Is.EqualTo (keys));
				Assert.That (store.ReadImapPage ([peer.Source], 0, 2).Messages.All (m => m.Memberships.Single ().HasPendingEdits), Is.True);
				Assert.That (store.ReadImapPage ([peer.Destination], 0, 3).Messages, Has.Count.EqualTo (1));
				Assert.That (store.ReadPendingImapEdits ().Last ().UniqueId.IsValid, Is.False);
				store = new OfflineMailStore (path, peer.Account);
				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				Assert.That ((await store.ReplayImapEditsAsync (peer.Account, peer.Source, inbox, client.Capabilities, token))?.Filing,
					Is.EqualTo (pending[0]));
				peer.Reply = command => {
					Assert.That (store.ReadImapFiling (operation).All (item => item.State == ImapEditState.Uncertain), Is.True);
					peer.Projects.Add (37, 3);
					peer.Projects.Add (42, 2);
					if (move)
						peer.Removed.UnionWith ([2, 3]);
					return $"OK [COPYUID {Validity + 1} 3:2 37,42] filed";
				};
				var next = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				Assert.That (peer.Commands, Is.EqualTo (new[] { move ? "UID MOVE 2:3 Projects" : "UID COPY 2:3 Projects" }));
				Assert.That (next?.Id, Is.EqualTo (dependent));
				Assert.That (next?.FolderKey, Is.EqualTo (peer.Destination));
				Assert.That (next?.MembershipKey, Is.EqualTo (pending[0].ResultKey));
				Assert.That (next?.UniqueId.Id, Is.EqualTo (37));
				Assert.That (next?.UniqueId.Validity, Is.EqualTo (Validity + 1));
				Assert.That (next?.UnchangedSince, Is.EqualTo (1));
				store = new OfflineMailStore (path, peer.Account);
				var receipts = store.ReadImapFiling (operation);
				var destination = store.ReadImapPage ([peer.Destination], 0, 3);

				Assert.That (receipts.Select (r => r.MappedUid?.Id), Is.EqualTo (new uint[] { 37, 42 }));
				Assert.That (receipts.All (r => r.Delivered && r.Acknowledged == true && r.State == null && r.SourceRemoved == move), Is.True);
				Assert.That (destination.Messages.Select (m => m.Memberships.Single ().Key).Take (2), Is.EqualTo (pending.Select (r => r.ResultKey)));
				Assert.That (destination.Messages[0].Key, Is.Not.EqualTo (page.Messages[0].Key));
				Assert.That (destination.Messages[0].MessageId, Is.EqualTo (page.Messages[0].MessageId));
				Assert.That (destination.Messages[0].Memberships.Single ().Flags.HasFlag (MessageFlags.Flagged), Is.True);
				Assert.That (store.ReadImapPage ([peer.Source], 0, 3).Messages, Has.Count.EqualTo (move ? 1 : 3));
				Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.EqualTo (next));

				server.StoreReply = command => {
					Assert.That (command, Is.EqualTo ("UID STORE 37 (UNCHANGEDSINCE 1) +FLAGS.SILENT (\\Flagged)"));
					server.Flagged[37] = 11;
					server.HighestModSeq = 11;
					return "OK stored";
				};
				await projects.OpenAsync (FolderAccess.ReadWrite, token);
				Assert.That (await store.ReplayImapEditsAsync (peer.Account, peer.Destination, projects, client.Capabilities, token), Is.Null);
				var wire = new List<string> ();

				server.BeforeReply = (command, response) => wire.Add (command);
				await store.SynchronizeImapFolderAsync (peer.Destination, projects, client.Capabilities, token);
				Assert.That (wire.Single (command => command.StartsWith ("UID FETCH ", StringComparison.Ordinal)), Does.Contain ("CHANGEDSINCE 10"));
				Assert.That (store.ReadImapPage ([peer.Destination], 0, 1).Messages.Single ().Memberships.Single ().Key, Is.EqualTo (pending[0].ResultKey));
				Assert.That (store.ReadImapPage ([peer.Source], 0, 3).Messages.All (m => !m.Memberships.Single ().Flags.HasFlag (MessageFlags.Flagged)), Is.True);
				Assert.That (peer.Commands, Has.Count.EqualTo (1));
				Assert.That (server.Stores, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// Keeps committed receipts and the unsent tail distinct from a lost COPY reply, even with every source still present.
		/// </summary>
		[Test]
		public Task ReplicaDoesNotRepeatAnInterruptedCopyBatch ()
		{
			var peer = new FilingPeer ();
			var server = new Server (130, objectId: false) { Replay = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 130);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();
				var operation = store.QueueImapFiling (page, keys, peer.Destination, false);

				peer.Reply = command => {
					Assert.That (UniqueIdSet.TryParse (command.Split (' ')[2], out var sent), Is.True);
					foreach (var uid in sent!)
						peer.Projects.Add (peer.Projects.Keys.Max () + 1, uid.Id);
					return peer.Commands.Count == 1 ? $"OK [COPYUID {Validity + 1} 67:130 2:65] copied" : null;
				};
				var next = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				Assert.That (next?.State, Is.EqualTo (ImapEditState.Queued));
				Assert.That (peer.Commands, Has.Count.EqualTo (1));
				Assert.ThrowsAsync<ImapProtocolException> (() => store.ReplayImapFilingBatchAsync (peer.Account, client, token));
				await WithReplicaAsync (server, async (_, retry, folder, destination, stop) => {
					var reopened = new OfflineMailStore (path, peer.Account);
					var held = await reopened.ReplayImapFilingBatchAsync (peer.Account, retry, stop);
					var receipts = reopened.ReadImapFiling (operation);

					Assert.That (held?.Id, Is.EqualTo (next!.Id));
					Assert.That (receipts.Take (64).All (r => r.Delivered && r.State == null), Is.True);
					Assert.That (receipts.Skip (64).Take (64).All (r => r.State == ImapEditState.Uncertain &&
						r.SourceRemoved == false && r.Acknowledged == null && r.MappedUid == null), Is.True);
					Assert.That (receipts.Skip (128).All (r => r.State == ImapEditState.Queued), Is.True);
					Assert.That (reopened.ReadImapPage ([peer.Destination], 0, 1).IsComplete, Is.False);
					Assert.That (reopened.ReadImapPage ([peer.Source], 0, 130).Messages, Has.Count.EqualTo (130));
				});
				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID COPY 67:130 Projects", "UID COPY 3:66 Projects" }));
			});
		}

		/// <summary>
		/// Holds lost replies across two reconnects, but can finish from a saved receipt even if inventory sync arrived first.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaRecoversMoveOnlyWithDurableMapping (bool receivedReply)
		{
			var peer = new FilingPeer { InterruptVerification = receivedReply };
			var server = new Server (3, objectId: false) { Replay = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var operation = store.QueueImapFiling (page, [page.Messages.Single ().Memberships.Single ().Key], peer.Destination, true);
				var result = store.ReadImapFiling (operation).Single ().ResultKey;
				var dependent = store.QueueImapFilingFlag (result, MessageFlags.Flagged, true);

				peer.Reply = command => {
					peer.Removed.Add (3);
					peer.Projects.Add (37, 3);
					return receivedReply ? $"OK [COPYUID {Validity + 1} 3 37] moved" : null;
				};
				Assert.ThrowsAsync<ImapProtocolException> (() => store.ReplayImapFilingBatchAsync (peer.Account, client, token));
				var interrupted = new OfflineMailStore (path, peer.Account).ReadImapFiling (operation).Single ();

				Assert.That (interrupted.State, Is.EqualTo (ImapEditState.Uncertain));
				Assert.That (interrupted.MappedUid?.Id, Is.EqualTo (receivedReply ? 37u : (uint?) null));
				Assert.That (interrupted.Delivered, Is.False);
				peer.InterruptVerification = false;
				for (int i = 0; i < 2; i++) {
					await WithReplicaAsync (server, async (_, retry, folder, destination, stop) => {
						var reopened = new OfflineMailStore (path, peer.Account);

						await reopened.SynchronizeImapFolderAsync (peer.Source, folder, retry.Capabilities, stop);
						await destination.OpenAsync (FolderAccess.ReadOnly, stop);
						await reopened.SynchronizeImapFolderAsync (peer.Destination, destination, retry.Capabilities, stop);
						var held = await reopened.ReplayImapFilingBatchAsync (peer.Account, retry, stop);
						var item = reopened.ReadImapFiling (operation).Single ();

						Assert.That (item.SourceRemoved, Is.True);
						Assert.That (item.Delivered, Is.EqualTo (receivedReply));
						Assert.That (held?.Id, Is.EqualTo (receivedReply ? dependent : item.EditId));
						Assert.That (reopened.ReadPendingImapEdits ().Last ().UniqueId.IsValid, Is.EqualTo (receivedReply));
						Assert.That (reopened.ReadImapPage ([peer.Destination], 0, 1).Messages.Single ().Memberships.Single ().Key == result,
							Is.EqualTo (receivedReply));
					});
				}
				Assert.That (peer.Commands, Has.Count.EqualTo (1));
				Assert.That (server.Stores, Is.Zero);
			});
		}

		/// <summary>
		/// A missing or replaced destination after MOVE cannot erase the receipt or authorize using the new mailbox.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaRetainsSourceLossWhenDestinationChangesAfterMove (bool missing)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Replay = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var operation = store.QueueImapFiling (page, [page.Messages.Single ().Memberships.Single ().Key], peer.Destination, true);

				peer.Reply = command => {
					peer.Removed.Add (3);
					peer.Projects.Add (37, 2);
					peer.MissingDestination = missing;
					server.BeforeReply = (line, response) => response.Replace ("UIDVALIDITY 18", "UIDVALIDITY 19");
					return "OK [COPYUID 18 3 37] moved";
				};
				var held = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				var receipt = new OfflineMailStore (path, peer.Account).ReadImapFiling (operation).Single ();

				Assert.That (held?.Filing, Is.EqualTo (receipt));
				Assert.That (receipt.State, Is.EqualTo (ImapEditState.Uncertain));
				Assert.That (receipt.MappedUid?.Id, Is.EqualTo (37));
				Assert.That (receipt.SourceRemoved, Is.True);
				Assert.That (receipt.Delivered, Is.False);
				Assert.That (store.ReadImapPage ([peer.Source], 0, 3).Messages, Has.Count.EqualTo (2));
				Assert.That (store.ReadImapPage ([peer.Destination], 0, 3).IsComplete, Is.False);
			});
		}

		/// <summary>
		/// Separates delivered, removed and unresolved siblings even when the server rejects a partially applied MOVE.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaSeparatesPartialMoveOutcomes (bool rejected)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Replay = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 3);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();
				var operation = store.QueueImapFiling (page, keys, peer.Destination, true);

				peer.Reply = command => {
					peer.Removed.UnionWith ([1, 3]);
					peer.Projects.Add (37, 3);
					peer.Projects.Add (42, 2);
					return rejected ? "NO partial move" : $"OK [COPYUID {Validity + 1} 2:3 42,37] partial move";
				};
				var held = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				store = new OfflineMailStore (path, peer.Account);
				var outcomes = store.ReadImapFiling (operation);

				Assert.That (outcomes.Select (item => item.SourceRemoved), Is.EqualTo (new[] { true, false, true }));
				Assert.That (outcomes.Select (item => item.Delivered), Is.EqualTo (new[] { !rejected, !rejected, false }));
				Assert.That (outcomes.All (item => item.Acknowledged == !rejected), Is.True);
				Assert.That (outcomes[2].MappedUid, Is.Null);
				Assert.That (held?.Filing, Is.EqualTo (outcomes[rejected ? 0 : 1]));
				Assert.That (held?.State, Is.EqualTo (rejected ? ImapEditState.Conflict : ImapEditState.Uncertain));
				Assert.That (store.ReadImapPage ([peer.Source], 0, 3).Messages.Single ().Memberships.Single ().Key, Is.EqualTo (keys[1]));
				Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.EqualTo (held));
				Assert.That (peer.Commands, Has.Count.EqualTo (1));
				Assert.That (server.Stores, Is.Zero);
			});
		}

		/// <summary>
		/// Neither success alone, an unrelated source, a recycled generation nor an occupied UID can release a dependent edit.
		/// </summary>
		[TestCase ("OK no mapping")]
		[TestCase ("OK [COPYUID 18 2 37] unexpected source")]
		[TestCase ("OK [COPYUID 19 3 37] wrong generation")]
		[TestCase ("OK [COPYUID 18 3 1] occupied destination")]
		[TestCase ("OK [COPYUID 18 3 30] existing unsynchronized UID")]
		public Task ReplicaHoldsUnprovenCopyAndBlocksDiscardedDependency (string reply)
		{
			var peer = new FilingPeer { Reply = command => reply };
			var server = new Server (3, objectId: false) { Replay = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var operation = store.QueueImapFiling (page, [page.Messages.Single ().Memberships.Single ().Key], peer.Destination, false);
				var dependent = store.QueueImapFilingFlag (store.ReadImapFiling (operation).Single ().ResultKey, MessageFlags.Seen, false);

				peer.Projects.Add (30, 3);
				var held = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				Assert.That (held?.Filing, Is.EqualTo (store.ReadImapFiling (operation).Single ()));
				Assert.That (held?.Filing is { Acknowledged: true, MappedUid: null, Delivered: false }, Is.True);
				Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.EqualTo (held));
				store.DiscardImapEdit (held!.Id, ImapEditState.Uncertain);
				store = new OfflineMailStore (path, peer.Account);
				await projects.OpenAsync (FolderAccess.ReadWrite, token);
				var blocked = await store.ReplayImapEditsAsync (peer.Account, peer.Destination, projects, client.Capabilities, token);

				Assert.That (blocked?.Id, Is.EqualTo (dependent));
				Assert.That (blocked?.State, Is.EqualTo (ImapEditState.Conflict));
				Assert.That (store.ReadImapFiling (operation).Single ().Discarded, Is.True);
				Assert.That (peer.Commands, Has.Count.EqualTo (1));
				Assert.That (server.Stores, Is.Zero);
			});
		}

		/// <summary>
		/// Rejects mixed invalid selections atomically and never uses MailKit's sequence or delete-and-expunge fallbacks.
		/// </summary>
		[TestCase ("source"), TestCase ("destination"), TestCase ("identity"), TestCase ("uidplus"), TestCase ("move")]
		public Task ReplicaRefusesUnsafeFiling (string reason)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: true) { Replay = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source, peer.Destination], 0, 4);
				var source = page.Messages.First ().Memberships.Single ().Key;
				var other = page.Messages.SelectMany (m => m.Memberships).Single (m => m.FolderKey == peer.Destination).Key;

				Assert.Throws<InvalidOperationException> (() => store.QueueImapFiling (page, [source, other], peer.Destination, true));
				Assert.That (store.ReadPendingImapEdits (), Is.Empty);
				var operation = store.QueueImapFiling (page, [source], peer.Destination, true);

				Assert.Throws<InvalidOperationException> (() => store.QueueImapFiling (page, [source], peer.Destination, true));
				Assert.ThrowsAsync<InvalidOperationException> (() => store.ReplayImapFilingBatchAsync (Guid.NewGuid (), client, token));
				if (reason == "uidplus")
					client.Capabilities.Disable (ImapCapability.UidPlus);
				if (reason == "move")
					client.Capabilities.Disable (ImapCapability.Move);
				server.BeforeReply = (command, response) => {
					if (reason == "identity")
						response.Replace ("boxProjects", "replacement");
					if (reason == "destination" && command.Contains ("Projects") || reason == "source" && command.Contains ("INBOX"))
						response.Replace ("UIDVALIDITY 1", "UIDVALIDITY 2");
				};
				var held = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				Assert.That (held?.State, Is.EqualTo (ImapEditState.Conflict));
				Assert.That (held?.Filing, Is.EqualTo (store.ReadImapFiling (operation).Single ()));
				Assert.That (peer.Commands, Is.Empty);
				Assert.That (server.Stores, Is.Zero);
			});
		}
	}
}
