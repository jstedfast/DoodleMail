// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Imap;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Emptying a folder includes previously deleted UIDs, not a later arrival.
		/// A dropped expunge reply is reconciled after restart without a second dispatch.
		/// </summary>
		[TestCase (false, "\\Junk")]
		[TestCase (true, "\\Trash")]
		public Task ReplicaEmptiesOnlyConfirmedOccurrences (bool gmail, string role)
		{
			var peer = new FilingPeer { AllowDelete = true, SpecialUse = role };
			var server = new Server (4, objectId: false) { Filing = peer, Replay = true, Gmail = gmail };

			peer.Projects.Add (3, 3);
			peer.Deleted.Add (1, 1);
			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Destination], 0, 3);

				Assert.Throws<InvalidOperationException> (() => store.QueueImapEmptyFolder (peer.Source, store.ReadImapPage ([peer.Source], 0, 4)));
				Assert.Throws<InvalidOperationException> (() => store.QueueImapEmptyFolder (peer.Destination, store.ReadImapPage ([peer.Destination], 0, 1)));
				Assert.That (store.ReadPendingImapEdits (), Is.Empty);
				var ids = store.QueueImapEmptyFolder (peer.Destination, page, token);

				Assert.That (ids, Has.Count.EqualTo (2));
				Assert.Throws<InvalidOperationException> (() => store.QueueImapEmptyFolder (peer.Destination, page));
				peer.Projects.Add (4, 4);
				peer.Deleted.Add (4, 1);
				server.StoreReply = command => {
					Assert.That (command, Is.EqualTo ("UID STORE 3 +FLAGS.SILENT (\\Deleted)"));
					peer.Deleted.Add (3, 1);
					return "OK marked";
				};
				peer.Reply = command => {
					Assert.That (command, Is.EqualTo ("UID EXPUNGE 1,3"));
					peer.Projects.Remove (1);
					peer.Projects.Remove (3);
					return null;
				};

				store = new OfflineMailStore (path, peer.Account);
				Assert.ThrowsAsync<ImapProtocolException> (() => store.ReplayImapAccountAsync (peer.Account, client, token));
				Assert.That (store.ReadPendingImapEdits ().All (edit => edit.State == ImapEditState.Uncertain &&
					edit.RemovalStep == ImapRemovalStep.Expunge), Is.True);
				await WithReplicaAsync (server, async (_, retry, source, destination, stop) => {
					store = new OfflineMailStore (path, peer.Account);
					Assert.That (await store.ReplayImapAccountAsync (peer.Account, retry, stop), Is.Null);
					Assert.That (store.ReadImapPage ([peer.Destination], 0, 3).IsComplete, Is.False);
					await store.SynchronizeImapFolderAsync (peer.Destination, destination, retry.Capabilities, stop);
					var remaining = store.ReadImapPage ([peer.Destination], 0, 3);

					Assert.That (remaining.Messages.Single ().Memberships.Single ().UniqueId.Id, Is.EqualTo (4));
				});
				Assert.That (server.Stores, Is.EqualTo (1));
				Assert.That (peer.Commands, Has.Count.EqualTo (1));
			});
		}

		/// <summary>
		/// A server capability or mailbox generation change cannot turn Empty Folder into a broad expunge.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaStopsStaleEmptyFolder (bool generation)
		{
			var peer = new FilingPeer { AllowDelete = true, SpecialUse = "\\Trash" };
			var server = new Server (3, objectId: false) { Filing = peer, Replay = true };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);

				store.QueueImapEmptyFolder (peer.Destination, store.ReadImapPage ([peer.Destination], 0, 1));
				if (generation)
					server.BeforeReply = (_, response) => response.Replace ("UIDVALIDITY 18", "UIDVALIDITY 22");
				else
					client.Capabilities.Disable (ImapCapability.UidPlus);

				var held = await store.ReplayImapAccountAsync (peer.Account, client, token);

				Assert.That (held?.State, Is.EqualTo (ImapEditState.Conflict));
				Assert.That (server.Stores, Is.Zero);
				Assert.That (peer.Commands, Is.Empty);
			});
		}

		/// <summary>
		/// Loses the connection after a stored COPYUID, after STORE, or after UID EXPUNGE.
		/// Reconnecting with native MOVE available must not change the plan or repeat a command.
		/// </summary>
		[TestCase (ImapRemovalStep.Copy)]
		[TestCase (ImapRemovalStep.MarkDeleted)]
		[TestCase (ImapRemovalStep.Expunge)]
		public Task ReplicaRecoversEachFallbackMoveStep (ImapRemovalStep interrupted)
		{
			var peer = new FilingPeer { AllowDelete = true, NativeMove = false };
			var server = new Server (3, objectId: true) { Filing = peer, Replay = true, HighestModSeq = 10 };

			peer.Deleted.Add (1, 1);
			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var operation = store.QueueImapFiling (page, [page.Messages.Single ().Memberships.Single ().Key], peer.Destination, true);
				var item = store.ReadImapFiling (operation).Single ();
				var dependent = store.QueueImapFilingFlag (item.ResultKey, MessageFlags.Flagged, true);

				peer.Reply = command => {
					var claim = store.ReadImapFiling (operation).Single ();

					Assert.That (claim.State, Is.EqualTo (ImapEditState.Uncertain));
					if (command == "UID COPY 3 Projects") {
						Assert.That (claim.RemovalStep, Is.EqualTo (ImapRemovalStep.Copy));
						peer.Projects.Add (37, 3);
						peer.InterruptVerification = interrupted == ImapRemovalStep.Copy;
						return "OK [COPYUID 18 3 37] copied";
					}
					Assert.That (command, Is.EqualTo ("UID EXPUNGE 3"));
					Assert.That (claim.RemovalStep, Is.EqualTo (ImapRemovalStep.Expunge));
					Assert.That (peer.Deleted.Remove (3), Is.True);
					peer.Removed.Add (3);
					return interrupted == ImapRemovalStep.Expunge ? null : "OK expunged";
				};
				server.StoreReply = command => {
					var claim = store.ReadImapFiling (operation).Single ();

					Assert.That (claim is {
						Delivered: true, SourceRemoved: false, State: ImapEditState.Uncertain,
						RemovalStep: ImapRemovalStep.MarkDeleted
					}, Is.True);
					Assert.That (command, Is.EqualTo ("UID STORE 3 (UNCHANGEDSINCE 1) +FLAGS.SILENT (\\Deleted)"));
					peer.Deleted.Add (3, 11);
					server.HighestModSeq = 11;
					server.InterruptStore = interrupted == ImapRemovalStep.MarkDeleted;
					return "OK marked";
				};

				if (interrupted != ImapRemovalStep.Copy) {
					var mark = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

					Assert.That (mark?.RemovalStep, Is.EqualTo (ImapRemovalStep.MarkDeleted));
					Assert.That (mark?.State, Is.EqualTo (ImapEditState.Queued));
					store = new OfflineMailStore (path, peer.Account);
				}
				if (interrupted == ImapRemovalStep.Expunge) {
					var expunge = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

					Assert.That (expunge?.RemovalStep, Is.EqualTo (ImapRemovalStep.Expunge));
					Assert.That (expunge?.UnchangedSince, Is.EqualTo (11));
					store = new OfflineMailStore (path, peer.Account);
				}
				Assert.ThrowsAsync<ImapProtocolException> (() => store.ReplayImapFilingBatchAsync (peer.Account, client, token));
				var pending = new OfflineMailStore (path, peer.Account).ReadPendingImapEdits ();

				Assert.That (pending[0].RemovalStep, Is.EqualTo (interrupted));
				Assert.That (pending[0].State, Is.EqualTo (ImapEditState.Uncertain));
				Assert.That (pending[1].UniqueId.IsValid, Is.False);
				peer.InterruptVerification = server.InterruptStore = false;
				peer.NativeMove = true;
				for (int i = 0; i < 2; i++) {
					await WithReplicaAsync (server, async (_, retry, source, destination, stop) => {
						for (int step = 0; step < 3; step++) {
							store = new OfflineMailStore (path, peer.Account);
							var next = await store.ReplayImapFilingBatchAsync (peer.Account, retry, stop);

							if (next?.Id == dependent)
								break;
							Assert.That (next?.State, Is.EqualTo (ImapEditState.Queued));
						}
						var receipt = store.ReadImapFiling (operation).Single ();
						var flag = store.ReadPendingImapEdits ().Single ();

						Assert.That (receipt is { State: null, Delivered: true, SourceRemoved: true }, Is.True);
						Assert.That (flag.Id, Is.EqualTo (dependent));
						Assert.That (flag.MembershipKey, Is.EqualTo (item.ResultKey));
						Assert.That (flag.UniqueId.Id, Is.EqualTo (37));
						Assert.That (store.ReadImapPage ([peer.Source], 0, 3).Messages, Has.Count.EqualTo (2));
					});
				}
				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID COPY 3 Projects", "UID EXPUNGE 3" }));
				Assert.That (peer.Deleted.Keys, Is.EqualTo (new uint[] { 1 }));
				Assert.That (server.Stores, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// Rechecks both sides before each destructive step, including flag and MODSEQ changes after marking.
		/// </summary>
		[TestCase ("missing before mark")]
		[TestCase ("missing before expunge")]
		[TestCase ("unmarked")]
		[TestCase ("modified")]
		[TestCase ("uidplus")]
		[TestCase ("generation")]
		public Task ReplicaStopsUnsafeMoveCleanup (string change)
		{
			var peer = new FilingPeer { AllowDelete = true, NativeMove = false };
			var server = new Server (3, objectId: false) { Filing = peer, Replay = true, HighestModSeq = 10 };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var operation = store.QueueImapFiling (page, [page.Messages.Single ().Memberships.Single ().Key], peer.Destination, true);

				peer.Reply = command => {
					peer.Projects.Add (37, 3);
					return "OK [COPYUID 18 3 37] copied";
				};
				server.StoreReply = command => {
					peer.Deleted.Add (3, 11);
					server.HighestModSeq = 11;
					return "OK marked";
				};
				await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				if (change != "missing before mark")
					await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				switch (change) {
				case "missing before mark":
				case "missing before expunge":
					peer.Projects.Remove (37);
					break;
				case "unmarked":
					// Keep the reported MODSEQ unchanged to isolate the Deleted flag check.
					server.BeforeReply = (command, response) => response.Replace ("FLAGS (\\Deleted)", "FLAGS ()");
					break;
				case "modified":
					peer.Deleted[3] = 12;
					server.HighestModSeq = 12;
					break;
				case "uidplus":
					client.Capabilities.Disable (ImapCapability.UidPlus);
					break;
				case "generation":
					server.BeforeReply = (command, response) => response.Replace ("UIDVALIDITY 17", "UIDVALIDITY 22");
					break;
				}

				store = new OfflineMailStore (path, peer.Account);
				var held = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				var receipt = store.ReadImapFiling (operation).Single ();

				Assert.That (receipt is { State: ImapEditState.Conflict, Delivered: true, SourceRemoved: false }, Is.True);
				Assert.That (held?.Filing, Is.EqualTo (receipt));
				Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.EqualTo (held));
				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID COPY 3 Projects" }));
				Assert.That (server.Stores, Is.EqualTo (change == "missing before mark" ? 0 : 1));
			});
		}

		/// <summary>
		/// A second client can remove either side of one copied pair before cleanup.
		/// Only that pair is reconciled; the sibling still has its original queued cleanup.
		/// </summary>
		[TestCase (true, false)]
		[TestCase (false, true)]
		[TestCase (true, true)]
		public Task ReplicaReconcilesFallbackPairsIndependently (bool sourceGone, bool copyGone)
		{
			var peer = new FilingPeer { AllowDelete = true, NativeMove = false };
			var server = new Server (3, objectId: false) { Filing = peer, Replay = true };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 2);
				var keys = page.Messages.Select (message => message.Memberships.Single ().Key).ToArray ();
				var operation = store.QueueImapFiling (page, keys, peer.Destination, true);
				var result = store.ReadImapFiling (operation)[0].ResultKey;
				var dependent = store.QueueImapFilingFlag (result, MessageFlags.Flagged, true);

				peer.Reply = command => {
					peer.Projects.Add (37, 3);
					peer.Projects.Add (42, 2);
					return "OK [COPYUID 18 3:2 37,42] copied";
				};
				await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				if (sourceGone)
					peer.Removed.Add (3);
				if (copyGone)
					peer.Projects.Remove (37);

				store = new OfflineMailStore (path, peer.Account);
				await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				var receipts = store.ReadImapFiling (operation);
				var flag = store.ReadPendingImapEdits ().Single (edit => edit.Id == dependent);

				Assert.That (receipts[0].SourceRemoved, Is.EqualTo (sourceGone));
				Assert.That (receipts[0].State.HasValue, Is.EqualTo (copyGone));
				Assert.That (receipts[1] is { State: ImapEditState.Queued, RemovalStep: ImapRemovalStep.MarkDeleted }, Is.True);
				Assert.That (flag.UniqueId.IsValid, Is.EqualTo (!copyGone));
				if (copyGone)
					store.DiscardImapEdit (receipts[0].EditId, receipts[0].State!.Value);
				else
					Assert.That (flag.UniqueId.Id, Is.EqualTo (37));

				server.StoreReply = command => {
					Assert.That (command, Is.EqualTo ("UID STORE 2 +FLAGS.SILENT (\\Deleted)"));
					peer.Deleted.Add (2, 1);
					return "OK marked";
				};
				peer.Reply = command => {
					peer.Removed.Add (2);
					return "OK expunged";
				};
				await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				var pending = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				Assert.That (pending?.Id, Is.EqualTo (dependent));
				Assert.That (pending?.State, Is.EqualTo (copyGone ? ImapEditState.Conflict : ImapEditState.Queued));
				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID COPY 2:3 Projects", "UID EXPUNGE 2" }));
				Assert.That (server.Stores, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// Neither an acknowledged COPY without a mapping nor a lost reply authorizes cleanup or another copy.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaHoldsUnmappedFallbackCopy (bool lost)
		{
			var peer = new FilingPeer { AllowDelete = true, NativeMove = false };
			var server = new Server (3, objectId: false) { Filing = peer, Replay = true };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var operation = store.QueueImapFiling (page, [page.Messages.Single ().Memberships.Single ().Key], peer.Destination, true);

				peer.Reply = command => {
					peer.Projects.Add (37, 3);
					return lost ? null : "OK copied";
				};
				if (lost)
					Assert.ThrowsAsync<ImapProtocolException> (() => store.ReplayImapFilingBatchAsync (peer.Account, client, token));
				else
					await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				peer.NativeMove = true;
				await WithReplicaAsync (server, async (_, retry, source, destination, stop) => {
					store = new OfflineMailStore (path, peer.Account);
					await store.ReplayImapFilingBatchAsync (peer.Account, retry, stop);
					var receipt = store.ReadImapFiling (operation).Single ();

					Assert.That (receipt.State, Is.EqualTo (ImapEditState.Uncertain));
					Assert.That (receipt.RemovalStep, Is.EqualTo (ImapRemovalStep.Copy));
					Assert.That (receipt.Acknowledged, Is.EqualTo (lost ? null : (bool?) true));
					Assert.That (receipt.SourceRemoved, Is.False);
					Assert.That (receipt.Delivered, Is.False);
				});
				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID COPY 3 Projects" }));
				Assert.That (server.Stores, Is.Zero);
			});
		}

		/// <summary>
		/// An explicit expunge behind an offline mark waits for confirmation and requires UIDPLUS of its own.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaExpungesOnlyAfterAnExplicitRequest (bool uidPlus)
		{
			var peer = new FilingPeer { AllowDelete = true };
			var server = new Server (3, objectId: false) { Filing = peer, Replay = uidPlus, HighestModSeq = 10 };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var key = page.Messages.Single ().Memberships.Single ().Key;
				var mark = store.QueueImapDeleted (page, [key], true).Single ();
				var expunge = store.QueueImapExpunge (store.ReadImapPage ([peer.Source], 0, 1), [key]).Single ();

				Assert.That ((await store.ReplayImapFilingBatchAsync (peer.Account, client, token))?.Id, Is.EqualTo (mark));
				server.StoreReply = command => {
					peer.Deleted.Add (3, 11);
					server.HighestModSeq = 11;
					return "OK marked";
				};
				peer.Reply = command => {
					Assert.That (command, Is.EqualTo ("UID EXPUNGE 3"));
					peer.Removed.Add (3);
					return "OK expunged";
				};
				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				var next = await store.ReplayImapEditsAsync (peer.Account, peer.Source, inbox, client.Capabilities, token);

				Assert.That (next?.Id, Is.EqualTo (expunge));
				Assert.That (next?.UnchangedSince, Is.EqualTo (11));
				Assert.That (peer.Commands, Is.Empty);
				store = new OfflineMailStore (path, peer.Account);
				var held = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				if (uidPlus)
					Assert.That (held, Is.Null);
				else
					Assert.That (held?.State, Is.EqualTo (ImapEditState.Conflict));
				Assert.That (store.ReadImapPage ([peer.Source], 0, 3).Messages, Has.Count.EqualTo (uidPlus ? 2 : 3));
				Assert.That (peer.Commands, Has.Count.EqualTo (uidPlus ? 1 : 0));
				Assert.That (server.Stores, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// A flag-only delete is reversible, remains a membership and never schedules a permanent removal.
		/// </summary>
		[Test]
		public Task ReplicaMarksAndUnmarksWithoutExpunging ()
		{
			var peer = new FilingPeer { AllowDelete = true };
			var server = new Server (3, objectId: false) { Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var key = page.Messages.Single ().Memberships.Single ().Key;

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				foreach (bool deleted in new[] { true, false }) {
					store.QueueImapDeleted (page, [key], deleted);
					store = new OfflineMailStore (path, peer.Account);
					var projected = store.ReadImapPage ([peer.Source], 0, 1).Messages.Single ().Memberships.Single ();

					Assert.That (projected.Flags.HasFlag (MessageFlags.Deleted), Is.EqualTo (deleted));
					server.StoreReply = command => {
						Assert.That (command, Is.EqualTo ($"UID STORE 3 {(deleted ? '+' : '-')}FLAGS.SILENT (\\Deleted)"));
						if (deleted)
							peer.Deleted.Add (3, 1);
						else
							peer.Deleted.Remove (3);
						return "OK stored";
					};
					Assert.That (await store.ReplayImapEditsAsync (peer.Account, peer.Source, inbox, client.Capabilities, token), Is.Null);
					page = store.ReadImapPage ([peer.Source], 0, 1);
					var member = page.Messages.Single ().Memberships.Single ();

					Assert.That (member.Key, Is.EqualTo (key));
					Assert.That (member.Flags.HasFlag (MessageFlags.Deleted), Is.EqualTo (deleted));
					Assert.That (member.HasPendingEdits, Is.False);
				}
				Assert.That (peer.Commands, Is.Empty);
				Assert.That (server.Stores, Is.EqualTo (2));
			});
		}

		/// <summary>
		/// A tagged failure or lost reply can expunge some selected UIDs. Retire only verified absences, never resend.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaReconcilesPartialSelectedExpunge (bool disconnect)
		{
			var peer = new FilingPeer { AllowDelete = true };
			var server = new Server (4, objectId: false) { Filing = peer, Replay = true };

			peer.Deleted.Add (1, 1);
			peer.Deleted.Add (2, 1);
			peer.Deleted.Add (4, 1);
			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 4);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();

				Assert.Throws<InvalidOperationException> (() => store.QueueImapExpunge (page, [keys[0], keys[1]]));
				var ids = store.QueueImapExpunge (page, [keys[0], keys[2]]);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				Assert.That ((await store.ReplayImapEditsAsync (peer.Account, peer.Source, inbox, client.Capabilities, token))?.Id, Is.EqualTo (ids[0]));
				peer.Reply = command => {
					Assert.That (command, Is.EqualTo ("UID EXPUNGE 2,4"));
					Assert.That (store.ReadPendingImapEdits ().All (e => e.State == ImapEditState.Uncertain), Is.True);
					peer.Removed.Add (4);
					return disconnect ? null : "NO partial";
				};
				if (disconnect)
					Assert.ThrowsAsync<ImapProtocolException> (() => store.ReplayImapFilingBatchAsync (peer.Account, client, token));
				else
					await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				await WithReplicaAsync (server, async (_, retry, source, destination, stop) => {
					store = new OfflineMailStore (path, peer.Account);
					var held = await store.ReplayImapFilingBatchAsync (peer.Account, retry, stop);

					Assert.That (held?.Id, Is.EqualTo (ids[1]));
					Assert.That (held?.State, Is.EqualTo (disconnect ? ImapEditState.Uncertain : ImapEditState.Conflict));
					Assert.That (store.ReadPendingImapEdits (), Has.Count.EqualTo (1));
					Assert.That (store.ReadImapPage ([peer.Source], 0, 4).Messages.Select (m => m.Memberships.Single ().Key), Is.EqualTo (keys.Skip (1)));
				});
				Assert.That (peer.Commands, Has.Count.EqualTo (1));
				Assert.That (server.Stores, Is.Zero);
			});
		}
	}
}
