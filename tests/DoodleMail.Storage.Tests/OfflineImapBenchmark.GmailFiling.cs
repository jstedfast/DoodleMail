// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Imap;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Copy and move add a label without inventing a UID. Only a verified move can remove Inbox.
		/// </summary>
		[TestCase (GmailFilingAction.Copy), TestCase (GmailFilingAction.Move)]
		public Task ReplicaGmailFilingVerifiesDestinationBeforeRemovingSource (GmailFilingAction action)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer, HighestModSeq = 10 };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var message = page.Messages.Single ();
				var source = message.Memberships.Single ().Key;
				var operation = store.QueueGmailFiling (page, [source], action, peer.Destination, token);
				var pending = store.ReadGmailFiling (operation).Single ();
				var queued = store.ReadImapPage ([peer.Source], 0, 1);
				var dependent = store.QueueImapFlag (queued, source, MessageFlags.Flagged, true);

				Assert.That (pending.ResultKey, Is.Null);
				Assert.That (queued.Messages.Single ().GmailLabels, Is.EquivalentTo (new[] { "\\Inbox", "Keep", "Projects" }));
				Assert.That (store.ReadImapPage ([peer.Destination], 0, 3).Messages, Has.Count.EqualTo (1));
				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				Assert.That ((await store.ReplayImapEditsAsync (peer.Account, peer.Source, inbox, client.Capabilities, token))?.GmailFiling,
					Is.EqualTo (pending));
				Assert.That (server.Stores, Is.Zero);
				server.StoreReply = command => {
					peer.Commands.Add (command);
					Assert.That (store.ReadGmailFiling (operation).Single ().State, Is.EqualTo (ImapEditState.Uncertain));
					if (peer.Commands.Count == 1)
						peer.Projects.Add (37, 3);
					else
						peer.Removed.Add (3);
					return "OK stored";
				};
				var next = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				var receipt = store.ReadGmailFiling (operation).Single ();
				var result = store.ReadImapPage ([peer.Destination], 0, 1).Messages.Single ();

				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID STORE 3 (UNCHANGEDSINCE 1) +X-GM-LABELS.SILENT (Projects)" }));
				Assert.That (receipt.Added, Is.EqualTo (GmailLabelEffect.Applied));
				Assert.That (receipt.Removed, Is.Null);
				Assert.That (receipt.ResultKey, Is.EqualTo (result.Memberships.Single ().Key));
				Assert.That (receipt.ResultUid, Is.EqualTo (result.Memberships.Single ().UniqueId));
				Assert.That (receipt.ResultUid?.Validity, Is.EqualTo (Validity + 1));
				Assert.That (result.Key, Is.EqualTo (message.Key));
				Assert.That (result.Memberships.Single ().UniqueId.Id, Is.EqualTo (37));
				Assert.That (result.Memberships.Single ().UniqueId.Validity, Is.EqualTo (Validity + 1));
				Assert.That (result.GmailLabels, Does.Contain ("Projects"));
				Assert.That (result.GmailLabels, Does.Contain ("Keep"));
				if (action == GmailFilingAction.Move) {
					Assert.That (result.GmailLabels, Does.Not.Contain ("\\Inbox"));
					Assert.That (next?.Id, Is.EqualTo (pending.EditId));
					Assert.That (next?.GmailLabel, Is.EqualTo ("\\Inbox"));
					store = new OfflineMailStore (path, peer.Account);
					next = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
					Assert.That (peer.Commands.Last (), Is.EqualTo ("UID STORE 3 (UNCHANGEDSINCE 1) -X-GM-LABELS.SILENT (\\Inbox)"));
					Assert.That (store.ReadGmailFiling (operation).Single ().Removed, Is.EqualTo (GmailLabelEffect.Applied));
					Assert.That (next?.MembershipKey, Is.EqualTo (receipt.ResultKey));
				} else {
					Assert.That (result.GmailLabels, Does.Contain ("\\Inbox"));
					Assert.That (next?.MembershipKey, Is.EqualTo (source));
				}
				Assert.That (next?.Id, Is.EqualTo (dependent));
				Assert.That (store.ReadGmailFiling (operation).Single ().State, Is.Null);
				Assert.That (store.ReadImapPage ([peer.Source], 0, 3).Messages, Has.Count.EqualTo (action == GmailFilingAction.Move ? 2 : 3));
			});
		}

		/// <summary>
		/// Copying from a user label preserves all three occurrences of the one logical message.
		/// A selection that includes that same message twice is rejected atomically.
		/// </summary>
		[Test]
		public Task ReplicaGmailFilingCopiesBetweenUserLabels ()
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer };
			var keep = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var folder = await client.GetFolderAsync ("Keep", token);

				await folder.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (keep, folder, client.Capabilities, token);
				var page = store.ReadImapPage ([peer.Source, keep], 0, 1);
				var placements = page.Messages.Single ().Memberships;
				var source = placements.Single (m => m.FolderKey == keep);

				Assert.Throws<InvalidOperationException> (() => store.QueueGmailFiling (page, placements.Select (m => m.Key).ToArray (),
					GmailFilingAction.Copy, peer.Destination));
				Assert.That (store.ReadPendingImapEdits (), Is.Empty);
				var operation = store.QueueGmailFiling (page, [source.Key], GmailFilingAction.Copy, peer.Destination);

				server.StoreReply = command => {
					peer.Commands.Add (command);
					peer.Projects.Add (37, 3);
					return "OK stored";
				};
				Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.Null);
				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID STORE 3 +X-GM-LABELS.SILENT (Projects)" }));
				var receipt = store.ReadGmailFiling (operation).Single ();
				var result = store.ReadImapPage ([peer.Source, keep, peer.Destination], 0, 1, gmailLabel: "Projects").Messages.Single ();

				Assert.That (receipt.SourceFolderKey, Is.EqualTo (keep));
				Assert.That (result.Memberships.Select (m => m.Key), Is.EquivalentTo (placements.Select (m => m.Key).Append (receipt.ResultKey!.Value)));
				Assert.That (result.GmailLabels, Is.EquivalentTo (new[] { "\\Inbox", "Keep", "Projects" }));
			});
		}

		/// <summary>
		/// Filing into an existing destination reuses its occurrence and removes only the selected user label.
		/// </summary>
		[Test]
		public Task ReplicaGmailFilingReusesExistingInbox ()
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer };

			peer.Projects.Add (37, 3);
			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Destination, peer.Source], 0, 1);
				var placements = page.Messages.Single ().Memberships;
				var source = placements.Single (m => m.FolderKey == peer.Destination).Key;
				var existing = placements.Single (m => m.FolderKey == peer.Source).Key;
				var operation = store.QueueGmailFiling (page, [source], GmailFilingAction.Move, peer.Source);
				var next = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				Assert.That (server.Stores, Is.Zero);
				Assert.That (next?.GmailFiling?.Added, Is.EqualTo (GmailLabelEffect.Unchanged));
				Assert.That (next?.GmailFiling?.ResultKey, Is.EqualTo (existing));
				server.StoreReply = command => {
					peer.Commands.Add (command);
					peer.Projects.Remove (37);
					return "OK stored";
				};
				Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.Null);
				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID STORE 37 -X-GM-LABELS.SILENT (Projects)" }));
				Assert.That (store.ReadGmailFiling (operation).Single ().Removed, Is.EqualTo (GmailLabelEffect.Applied));
				var result = store.ReadImapPage ([peer.Source, peer.Destination], 0, 1).Messages.Single ();

				Assert.That (result.Memberships.Single ().Key, Is.EqualTo (existing));
				Assert.That (result.GmailLabels, Is.EquivalentTo (new[] { "\\Inbox", "Keep" }));
			});
		}

		/// <summary>
		/// Archive removes Inbox, never files into All Mail, and retains other labels and the All Mail occurrence.
		/// </summary>
		[Test]
		public Task ReplicaGmailFilingArchivesWithoutEditingAllMail ()
		{
			var peer = new FilingPeer { SpecialUse = "\\All" };
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer };

			peer.Projects.Add (37, 3);
			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var source = page.Messages.Single ().Memberships.Single ().Key;

				Assert.Throws<InvalidOperationException> (() => store.QueueGmailFiling (page, [source], GmailFilingAction.Move, peer.Destination));
				Assert.Throws<InvalidOperationException> (() => store.QueueGmailFiling (page, [source], GmailFilingAction.Trash, peer.Destination));
				var operation = store.QueueGmailFiling (page, [source], GmailFilingAction.Archive);

				server.StoreReply = command => {
					peer.Commands.Add (command);
					peer.Removed.Add (3);
					return "OK archived";
				};
				Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.Null);
				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID STORE 3 -X-GM-LABELS.SILENT (\\Inbox)" }));
				Assert.That (store.ReadGmailFiling (operation).Single ().Removed, Is.EqualTo (GmailLabelEffect.Applied));
				var result = store.ReadImapPage ([peer.Source, peer.Destination], 0, 1);

				Assert.That (result.IsComplete, Is.True);
				Assert.That (result.Messages.Single ().GmailLabels, Is.EquivalentTo (new[] { "Keep" }));
				Assert.That (result.Messages.Single ().Memberships.Single ().FolderKey, Is.EqualTo (peer.Destination));
			});
		}

		/// <summary>
		/// Trash is a whole-message action against a captured special-use folder, not COPY, MOVE or expunge.
		/// </summary>
		[Test]
		public Task ReplicaGmailFilingTrashesWithoutExpunging ()
		{
			var peer = new FilingPeer { SpecialUse = "\\Trash" };
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var source = page.Messages.Single ().Memberships.Single ().Key;

				Assert.Throws<InvalidOperationException> (() => store.QueueGmailFiling (page, [source], GmailFilingAction.Copy, peer.Destination));
				var operation = store.QueueGmailFiling (page, [source], GmailFilingAction.Trash, peer.Destination);

				server.StoreReply = command => {
					peer.Commands.Add (command);
					peer.Removed.Add (3);
					peer.Projects.Add (37, 3);
					return "OK trashed";
				};
				Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.Null);
				Assert.That (peer.Commands, Is.EqualTo (new[] { "UID STORE 3 +X-GM-LABELS.SILENT (\\Trash)" }));
				var receipt = store.ReadGmailFiling (operation).Single ();
				var result = store.ReadImapPage ([peer.Source, peer.Destination], 0, 1).Messages.Single ();

				Assert.That (receipt.Added, Is.EqualTo (GmailLabelEffect.Applied));
				Assert.That (result.Key, Is.EqualTo (page.Messages.Single ().Key));
				Assert.That (result.Memberships.Single ().Key, Is.EqualTo (receipt.ResultKey));
				Assert.That (result.GmailLabels, Does.Contain ("\\Trash"));
			});
		}

		/// <summary>
		/// A lost reply in either phase permits verification only, even after inventory has retired the source.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaGmailFilingRecoversAnInterruptedMove (bool interruptAddition)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var source = page.Messages.Single ().Memberships.Single ().Key;
				var operation = store.QueueGmailFiling (page, [source], GmailFilingAction.Move, peer.Destination);

				server.StoreReply = command => {
					peer.Commands.Add (command);
					if (command.Contains ("+X-GM-LABELS"))
						peer.Projects.Add (37, 3);
					else
						peer.Removed.Add (3);
					return "OK stored";
				};
				if (!interruptAddition)
					await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				server.InterruptStore = true;
				Assert.ThrowsAsync<ImapProtocolException> (() => store.ReplayImapFilingBatchAsync (peer.Account, client, token));
				Assert.That (store.ReadGmailFiling (operation).Single ().State, Is.EqualTo (ImapEditState.Uncertain));
				server.InterruptStore = false;
				await WithReplicaAsync (server, async (_, retry, folder, destination, stop) => {
					var reopened = new OfflineMailStore (path, peer.Account);

					await reopened.SynchronizeImapFolderAsync (peer.Source, folder, retry.Capabilities, stop);
					await destination.OpenAsync (FolderAccess.ReadOnly, stop);
					await reopened.SynchronizeImapFolderAsync (peer.Destination, destination, retry.Capabilities, stop);
					var result = reopened.ReadImapPage ([peer.Destination], 0, 1).Messages.Single ().Memberships.Single ().Key;

					if (interruptAddition) {
						var removal = await reopened.ReplayImapFilingBatchAsync (peer.Account, retry, stop);

						Assert.That (removal?.GmailFiling?.ResultKey, Is.EqualTo (result));
						Assert.That (server.Stores, Is.EqualTo (1));
					}
					Assert.That (await reopened.ReplayImapFilingBatchAsync (peer.Account, retry, stop), Is.Null);
					var receipt = reopened.ReadGmailFiling (operation).Single ();

					Assert.That (receipt.ResultKey, Is.EqualTo (result));
					Assert.That (receipt.Added, Is.EqualTo (interruptAddition ? GmailLabelEffect.Reconciled : GmailLabelEffect.Applied));
					Assert.That (receipt.Removed, Is.EqualTo (interruptAddition ? GmailLabelEffect.Applied : GmailLabelEffect.Reconciled));
					Assert.That (reopened.ReadImapPage ([peer.Source], 0, 3).Messages, Has.Count.EqualTo (2));
				});
				Assert.That (peer.Commands, Is.EqualTo (new[] {
					"UID STORE 3 +X-GM-LABELS.SILENT (Projects)", "UID STORE 3 -X-GM-LABELS.SILENT (\\Inbox)"
				}));
			});
		}

		/// <summary>
		/// A vanished source makes an unsent move obsolete. Once added, the verified destination can
		/// establish whether the original label still needs removing, without ever re-adding the destination.
		/// </summary>
		[TestCase (false, false), TestCase (true, false), TestCase (true, true)]
		public Task ReplicaGmailFilingHandlesSourceLossBetweenPhases (bool added, bool stillLabeled)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var source = page.Messages.Single ().Memberships.Single ().Key;
				var operation = store.QueueGmailFiling (page, [source], GmailFilingAction.Move, peer.Destination);

				server.StoreReply = command => {
					peer.Commands.Add (command);
					if (command.Contains ("+X-GM-LABELS"))
						peer.Projects.Add (37, 3);
					else
						server.BeforeReply = null;
					return "OK stored";
				};
				if (added)
					await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				peer.Removed.Add (3);
				if (stillLabeled)
					server.BeforeReply = (command, response) => response.Replace ("X-GM-LABELS ( \"Keep\" \"Projects\")", "X-GM-LABELS (\\Inbox \"Keep\" \"Projects\")");
				var next = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				store = new OfflineMailStore (path, peer.Account);
				if (added) {
					Assert.That (next?.MembershipKey, Is.EqualTo (next?.GmailFiling?.ResultKey));
					Assert.That (next?.UniqueId.Id, Is.EqualTo (37));
					Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.Null);
					if (stillLabeled)
						Assert.That (peer.Commands.Last (), Is.EqualTo ("UID STORE 37 -X-GM-LABELS.SILENT (\\Inbox)"));
				} else {
					Assert.That (next, Is.Null);
				}
				var receipt = store.ReadGmailFiling (operation).Single ();

				Assert.That (receipt.SourceKey, Is.EqualTo (source));
				Assert.That (receipt.Discarded, Is.EqualTo (!added));
				Assert.That (receipt.State, Is.Null);
				if (added)
					Assert.That (receipt.Removed, Is.EqualTo (stillLabeled ? GmailLabelEffect.Applied : GmailLabelEffect.Unchanged));
				Assert.That (server.Stores, Is.EqualTo (!added ? 0 : stillLabeled ? 2 : 1));
			});
		}

		/// <summary>
		/// Neither a label nor SEARCH alone binds a result. A mismatched FETCH leaves the inventory
		/// incomplete. After resync, an unrelated message can proceed without repeating the first STORE.
		/// </summary>
		[Test]
		public Task ReplicaGmailFilingWaitsForTheVerifiedDestination ()
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 2);
				var keys = page.Messages.Select (m => m.Memberships.Single ().Key).ToArray ();
				var operation = store.QueueGmailFiling (page, keys, GmailFilingAction.Move, peer.Destination);

				server.StoreReply = command => {
					peer.Commands.Add (command);
					if (server.Stores == 1)
						peer.Projects.Add (37, 3);
					else
						peer.Projects.Add (38, 2);
					return "OK stored";
				};
				server.BeforeReply = (command, response) => {
					if (command.StartsWith ("UID FETCH 37 ", StringComparison.Ordinal))
						response.Replace ($"X-GM-MSGID {page.Messages[0].GmailMessageId}", "X-GM-MSGID 42");
				};
				var next = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				var items = store.ReadGmailFiling (operation);

				Assert.That (items[0].ResultKey, Is.Null);
				Assert.That (items[0].State, Is.EqualTo (ImapEditState.Uncertain));
				Assert.That (next?.Id, Is.EqualTo (items[0].EditId));
				var incomplete = store.ReadImapPage ([peer.Destination], 0, 3);

				Assert.That (incomplete.Messages, Has.Count.EqualTo (1));
				Assert.That (incomplete.IsComplete, Is.False);
				await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				Assert.That (server.Stores, Is.EqualTo (1));
				server.BeforeReply = null;
				await projects.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (peer.Destination, projects, client.Capabilities, token);
				await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				var second = store.ReadGmailFiling (operation)[1];

				Assert.That (second.Added, Is.EqualTo (GmailLabelEffect.Applied));
				store.DiscardImapEdit (items[0].EditId, ImapEditState.Uncertain);
				store.DiscardImapEdit (second.EditId, ImapEditState.Queued);
				Assert.That (store.ReadGmailFiling (operation).All (i => i.Discarded), Is.True);
				Assert.That (peer.Commands, Is.EqualTo (new[] {
					"UID STORE 3 +X-GM-LABELS.SILENT (Projects)", "UID STORE 2 +X-GM-LABELS.SILENT (Projects)"
				}));
			});
		}

		/// <summary>
		/// A temporary rejection can retry after a fresh read; a permission failure cannot.
		/// </summary>
		[TestCase ("NO [UNAVAILABLE] busy"), TestCase ("OK [MODIFIED 3] changed"), TestCase ("NO [NOPERM] denied")]
		public Task ReplicaGmailFilingRevalidatesRejectedLabels (string reply)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer, HighestModSeq = 10 };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var operation = store.QueueGmailFiling (page, [page.Messages.Single ().Memberships.Single ().Key], GmailFilingAction.Copy, peer.Destination);

				server.StoreReply = command => {
					peer.Commands.Add (command);
					if (server.Stores == 1) {
						server.HighestModSeq = 11;
						server.BeforeReply = (line, response) => response.Replace ("UID 3 MODSEQ (1)", "UID 3 MODSEQ (11)");
						return reply;
					}
					peer.Projects.Add (37, 3);
					return "OK stored";
				};
				var next = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				Assert.That (server.Stores, Is.EqualTo (1));
				Assert.That (store.ReadGmailFiling (operation).Single ().Added, Is.Null);
				store = new OfflineMailStore (path, peer.Account);
				if (reply.Contains ("NOPERM")) {
					Assert.That (next?.State, Is.EqualTo (ImapEditState.Conflict));
					Assert.That (store.ReadImapPage ([peer.Source], 0, 1).Messages.Single ().GmailLabels, Does.Not.Contain ("Projects"));
					Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.EqualTo (next));
					Assert.That (server.Stores, Is.EqualTo (1));
				} else {
					Assert.That (next?.State, Is.EqualTo (ImapEditState.Queued));
					Assert.That (await store.ReplayImapFilingBatchAsync (peer.Account, client, token), Is.Null);
					Assert.That (peer.Commands.Last (), Is.EqualTo ("UID STORE 3 (UNCHANGEDSINCE 11) +X-GM-LABELS.SILENT (Projects)"));
					Assert.That (store.ReadGmailFiling (operation).Single ().Added, Is.EqualTo (GmailLabelEffect.Applied));
				}
			});
		}

		/// <summary>
		/// A deleted destination cancels an unsent filing, but cannot authorize source removal after delivery.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaGmailFilingChecksDestinationOnBothSteps (bool delivered)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var source = page.Messages.Single ().Memberships.Single ().Key;
				var operation = store.QueueGmailFiling (page, [source], GmailFilingAction.Move, peer.Destination);

				server.StoreReply = command => {
					peer.Projects.Add (37, 3);
					return "OK stored";
				};
				if (delivered)
					await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				peer.MissingDestination = true;
				await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				var receipt = store.ReadGmailFiling (operation).Single ();

				Assert.That (receipt.Discarded, Is.EqualTo (!delivered));
				Assert.That (receipt.State, Is.EqualTo (delivered ? ImapEditState.Conflict : (ImapEditState?) null));
				Assert.That (receipt.ResultKey.HasValue, Is.EqualTo (delivered));
				Assert.That (store.ReadImapPage ([peer.Source], 0, 1).Messages.Single ().GmailLabels, Does.Contain ("\\Inbox"));
				Assert.That (server.Stores, Is.EqualTo (delivered ? 1 : 0));
			});
		}

		/// <summary>
		/// A recycled source UID is unusable until inventory and a new FETCH both establish the Gmail identity.
		/// </summary>
		[TestCase (true), TestCase (false)]
		public Task ReplicaGmailFilingRechecksIdentityAfterGenerationChange (bool replaced)
		{
			var peer = new FilingPeer ();
			var server = new Server (3, objectId: false) { Gmail = true, Filing = peer };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = await peer.SeedAsync (path, client, inbox, projects, token);
				var page = store.ReadImapPage ([peer.Source], 0, 1);
				var message = page.Messages.Single ();
				var source = message.Memberships.Single ();
				var operation = store.QueueGmailFiling (page, [source.Key], GmailFilingAction.Move, peer.Destination);

				server.BeforeReply = (command, response) => response.Replace ($"UIDVALIDITY {Validity}", "UIDVALIDITY 42");
				var waiting = await store.ReplayImapFilingBatchAsync (peer.Account, client, token);

				Assert.That (waiting?.State, Is.EqualTo (ImapEditState.Queued));
				Assert.That (server.Stores, Is.Zero);
				await store.SynchronizeImapFolderAsync (peer.Source, inbox, client.Capabilities, token);
				var rebound = store.ReadPendingImapEdits ().Single ();

				Assert.That (rebound.UniqueId.Validity, Is.EqualTo (42));
				Assert.That (rebound.MembershipKey, Is.Not.EqualTo (source.Key));
				Assert.That (rebound.GmailFiling?.SourceUid.Validity, Is.EqualTo (Validity));
				if (replaced)
					server.BeforeReply += (command, response) => response.Replace ($"X-GM-MSGID {message.GmailMessageId}", "X-GM-MSGID 42");
				server.StoreReply = command => {
					peer.Projects.Add (37, 3);
					return "OK stored";
				};
				await store.ReplayImapFilingBatchAsync (peer.Account, client, token);
				var receipt = store.ReadGmailFiling (operation).Single ();

				Assert.That (receipt.SourceKey, Is.EqualTo (source.Key));
				Assert.That (receipt.State, Is.EqualTo (replaced ? ImapEditState.Conflict : ImapEditState.Queued));
				Assert.That (receipt.ResultKey.HasValue, Is.EqualTo (!replaced));
				Assert.That (server.Stores, Is.EqualTo (replaced ? 0 : 1));
			});
		}
	}
}
