// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using MailKit;
using MailKit.Net.Imap;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		static async Task<List<ImapDownloadProgress>> PrefetchAsync (OfflineMailStore store, Guid account, Guid key,
			IMailFolder folder, DateTimeOffset asOf, CancellationToken cancellationToken)
		{
			var progress = new List<ImapDownloadProgress> ();

			await foreach (var item in store.PrefetchImapFolderAsync (account, key, folder, asOf, cancellationToken))
				progress.Add (item);
			return progress;
		}

		sealed class TrimOnWriteStream : MemoryStream
		{
			readonly OfflineMailStore store;

			/// <summary>
			/// Runs a second SQLite writer between chunks of a borrowed reader snapshot.
			/// </summary>
			internal TrimOnWriteStream (OfflineMailStore store)
			{
				this.store = store;
			}

			/// <summary>
			/// Trims during the first write, before the reader advances to its next chunk.
			/// </summary>
			public override void Write (byte[] buffer, int offset, int count)
			{
				if (Length == 0)
					Assert.That (store.TrimImapContent (0, DateTimeOffset.UtcNow).RemovedSections, Is.EqualTo (1));
				base.Write (buffer, offset, count);
			}
		}

		/// <summary>
		/// A trim racing a range invalidates publication. A reader already copying a complete
		/// version can finish without reviving that version or publishing a stale usage record.
		/// </summary>
		[Test]
		public Task ReplicaTrimSeparatesInflightWritesFromActiveReaders ()
		{
			var peer = new MultipartPeer ();
			var server = new Server (21, objectId: false) { Multipart = peer };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var asOf = DateTimeOffset.UtcNow;

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var message = store.ReadImapPage ([key], 0, 1).Messages.Single ();
				var member = message.Memberships.Single ().Key;

				await store.DownloadImapSectionAsync (account, member, inbox, "1.1", 1024, token);
				server.BeforeReply = (command, response) => {
					if (command.Contains ("BODY.PEEK[1.1]"))
						Assert.That (store.TrimImapContent (0, asOf).RemovedBytes, Is.EqualTo (1024));
				};
				Assert.ThrowsAsync<InvalidOperationException> (() => store.DownloadImapSectionAsync (account, member, inbox, "1.1", 1024, token));
				server.BeforeReply = null;
				Assert.That (store.ReadImapCacheUsage (asOf).StoredBytes, Is.Zero);
				await store.DownloadImapSectionAsync (account, member, inbox, "1.1", 1024, token);
				await store.DownloadImapSectionAsync (account, member, inbox, "1.1", int.MaxValue, token);
				using var output = new TrimOnWriteStream (new OfflineMailStore (path, account));

				store.CopyImapSectionTo (message.Key, "1.1", output, token);
				Assert.That (Encoding.ASCII.GetString (output.ToArray ()), Is.EqualTo (peer.Sections["1.1"]));
				Assert.That (store.ReadImapCacheUsage (asOf).StoredBytes, Is.Zero);
				Assert.Throws<InvalidDataException> (() => store.CopyImapSectionTo (message.Key, "1.1", Stream.Null, token));
			});
		}

		/// <summary>
		/// Folder windows use INTERNALDATE, not Date, and persist independently of other accounts.
		/// A shared Gmail section remains wanted until its last placement opts out.
		/// </summary>
		[Test]
		public Task ReplicaDownloadWindowsKeepSharedContentAcrossRestart ()
		{
			var peer = new MultipartPeer ();
			var server = new Server (21, objectId: false) { Gmail = true, Archived = 0, Multipart = peer };
			var account = Guid.NewGuid ();
			var other = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var all = Guid.NewGuid ();
			var text = new ImapDownloadPolicy (ImapDownloadWindow.SevenDays);
			var related = text with { Level = ImapDownloadLevel.TextAndRelated };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				var second = new OfflineMailStore (Path.Combine (path, "other"), other);
				var archive = await client.GetFolderAsync ("Tous", token);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var message = store.ReadImapPage ([key], 0, 1).Messages.Single ();
				var asOf = message.Memberships.Single ().Received.AddDays (7);

				Assert.That (await PrefetchAsync (store, account, key, inbox, asOf, token), Is.Empty);
				store.SetImapDownloadPolicy (text);
				store = new OfflineMailStore (path, account);
				Assert.That (store.ReadImapDownloadPolicy (), Is.EqualTo (text));
				Assert.That (store.ReadImapDownloadPolicy (key), Is.Null);
				Assert.That (second.ReadImapDownloadPolicy ()!.Window, Is.EqualTo (ImapDownloadWindow.OnDemand));
				Assert.That (await PrefetchAsync (store, account, key, inbox, asOf.AddTicks (1), token), Is.Empty);
				var progress = await PrefetchAsync (store, account, key, inbox, asOf, token);
				long textBytes = peer.Sections["1.1"].Length + peer.Sections["1.2.2"].Length;
				long resource = peer.Sections["1.2.1"].Length;

				Assert.That (progress.Select (p => p.Section.Section), Is.EqualTo (new[] { "1.1", "1.2.2" }));
				Assert.That (progress.All (p => p.MessageKey == message.Key && p.Section.IsComplete), Is.True);
				await archive.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (all, archive, client.Capabilities, token);
				store.SetImapDownloadPolicy (related, all);
				store = new OfflineMailStore (path, account);
				Assert.That (store.ReadImapDownloadPolicy (all), Is.EqualTo (related));
				progress = await PrefetchAsync (store, account, all, archive, asOf, token);
				Assert.That (progress.Single ().Section.Section, Is.EqualTo ("1.2.1"));
				Assert.That (peer.Requests, Has.Count.EqualTo (3));
				Assert.That (second.ReadImapCacheUsage (asOf).StoredBytes, Is.Zero);

				store.SetImapDownloadPolicy (new ImapDownloadPolicy (ImapDownloadWindow.OnDemand), all);
				var usage = store.ReadImapCacheUsage (asOf);

				Assert.That (usage.StoredBytes, Is.EqualTo (textBytes + resource));
				Assert.That (usage.AutomaticBytes, Is.EqualTo (usage.StoredBytes));
				Assert.That (usage.PolicyBytes, Is.EqualTo (textBytes));
				Assert.That (usage.ReclaimableBytes, Is.EqualTo (resource));
				Assert.That (store.TrimImapContent (0, asOf, token), Is.EqualTo (new ImapTrimResult (1, resource, textBytes, textBytes)));
				Assert.That (store.ReadImapSections (message.Key).Where (p => p.IsComplete).Select (p => p.Section),
					Is.EqualTo (new[] { "1.1", "1.2.2" }));
				Assert.That (await PrefetchAsync (store, account, all, archive, asOf, token), Is.Empty);
				store.SetImapDownloadPolicy (null, all);
				store.SetImapDownloadPolicy (null);
				Assert.That (store.ReadImapCacheUsage (asOf).ReclaimableBytes, Is.EqualTo (textBytes));
				Assert.That (store.TrimImapContent (0, asOf).RemainingBytes, Is.Zero);
				Assert.That (store.TrimImapContent (0, asOf).RemovedSections, Is.Zero);
				Assert.That (store.ReadImapPage ([key, all], 0, 1).Messages.Single ().Memberships, Has.Count.EqualTo (2));
				Assert.That (store.ReadImapSummary (message.Key), Is.Not.Null);
				Assert.That (server.Stores + server.Moves, Is.Zero);
			});
		}

		/// <summary>
		/// Background work yields between ranges, honors attachment opt-out even mid-pass,
		/// and resumes the same prefix after restart rather than charging it twice.
		/// </summary>
		[Test]
		public Task ReplicaPrefetchResumesOptionalAttachmentAndHonorsPolicyChanges ()
		{
			var peer = new MultipartPeer ();
			var server = new Server (21, objectId: true) { Multipart = peer };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var policy = new ImapDownloadPolicy (ImapDownloadWindow.OneYear, IncludeAttachments: true);

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var message = store.ReadImapPage ([key], 0, 1).Messages.Single ();
				var asOf = message.Memberships.Single ().Received.AddYears (1);
				long prefix;

				store.SetImapDownloadPolicy (policy, key);
				await using (var pass = store.PrefetchImapFolderAsync (account, key, inbox, asOf, token).GetAsyncEnumerator ()) {
					Assert.That (await pass.MoveNextAsync (), Is.True);
					Assert.That (await pass.MoveNextAsync (), Is.True);
					Assert.That (await pass.MoveNextAsync (), Is.True);
					Assert.That (pass.Current.Section.Kind, Is.EqualTo (ImapSectionKind.Attachment));
					Assert.That (pass.Current.Section.IsComplete, Is.False);
					prefix = pass.Current.Section.Available;
					store.SetImapDownloadPolicy (policy with { IncludeAttachments = false }, key);
					Assert.That (await pass.MoveNextAsync (), Is.False);
				}

				store = new OfflineMailStore (path, account);
				var usage = store.ReadImapCacheUsage (asOf);

				Assert.That (usage.PartialBytes, Is.EqualTo (prefix).And.Positive);
				Assert.That (usage.ReclaimableBytes, Is.EqualTo (prefix));
				Assert.That (await PrefetchAsync (store, account, key, inbox, asOf, token), Is.Empty);
				store.SetImapDownloadPolicy (policy, key);
				var resumed = await PrefetchAsync (store, account, key, inbox, asOf, token);

				Assert.That (resumed[^1].Section.IsComplete, Is.True);
				Assert.That (peer.Requests.Where (r => r.Section == "2").Skip (1).First ().Offset, Is.EqualTo (prefix));
				Assert.That (peer.Requests.Any (r => r.Section is "" or "1.2.1"), Is.False);
				Assert.That (store.ReadImapCacheUsage (asOf).PartialBytes, Is.Zero);
				using var output = new MemoryStream ();

				store.CopyImapSectionTo (message.Key, "2", output, token);
				Assert.That (output.ToArray ().AsSpan ().SequenceEqual (Encoding.ASCII.GetBytes (peer.Sections["2"])), Is.True);
				Assert.That (store.ReadImapCacheUsage (asOf).ReaderBytes, Is.EqualTo (output.Length));
			});
		}

		/// <summary>
		/// A full batch boundary must not lose a UID. Speculative originals expire before an older
		/// reader-retained original, and a user pin survives a zero-byte target and reopening.
		/// </summary>
		[Test]
		public Task ReplicaTrimsSpeculativeOriginalsBeforeReaderContent ()
		{
			var server = new Server (130, objectId: false) { Multipart = new MultipartPeer () };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var asOf = DateTimeOffset.UtcNow;

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var messages = store.ReadImapPage ([key], 0, 130).Messages;
				var reader = messages[0];
				var pinned = messages[1];

				await store.DownloadImapSectionAsync (account, reader.Memberships.Single ().Key, inbox, string.Empty, int.MaxValue, token);
				store.SetImapContentPinned (pinned.Key, true);
				store.SetImapDownloadPolicy (new ImapDownloadPolicy (ImapDownloadWindow.All, ImapDownloadLevel.Original));
				var progress = await PrefetchAsync (store, account, key, inbox, asOf, token);

				Assert.That (progress.Where (p => p.Section.IsComplete).Select (p => p.MessageKey),
					Is.EquivalentTo (messages.Skip (1).Select (m => m.Key)));
				store.SetImapDownloadPolicy (null);
				store = new OfflineMailStore (path, account);
				var usage = store.ReadImapCacheUsage (asOf);

				Assert.That (usage.ReaderBytes, Is.EqualTo (8192));
				Assert.That (usage.PinnedBytes, Is.EqualTo (8192));
				Assert.Throws<OperationCanceledException> (() => store.TrimImapContent (0, asOf, new CancellationToken (true)));
				var trim = store.TrimImapContent (16384, asOf, token);

				Assert.That (trim.RemovedSections, Is.EqualTo (128));
				Assert.That (trim.RemainingBytes, Is.EqualTo (16384));
				Assert.That (store.ReadImapSections (reader.Key).Single (s => s.IsComplete).Kind, Is.EqualTo (ImapSectionKind.Original));
				Assert.That (store.TrimImapContent (0, asOf), Is.EqualTo (new ImapTrimResult (1, 8192, 8192, 8192)));
				Assert.That (store.ReadImapSections (pinned.Key).Any (s => s.IsComplete), Is.True);
				store.SetImapContentPinned (pinned.Key, false);
				Assert.That (store.TrimImapContent (0, asOf).RemainingBytes, Is.Zero);
				Assert.That (store.ReadImapPage ([key], 0, 130).Messages, Has.Count.EqualTo (130));
			});
		}

		/// <summary>
		/// A queued or held edit pins all the message's bytes. Clearing the independent user pin
		/// cannot release them, including after the tagged STORE reply is lost.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaJournalPinsSurviveCacheTrim (bool disconnect)
		{
			var server = new Server (21, objectId: false) { Multipart = new MultipartPeer (), Replay = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var asOf = DateTimeOffset.UtcNow;

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([key], 0, 1);
				var message = page.Messages.Single ();
				var member = message.Memberships.Single ().Key;

				await store.DownloadImapSectionAsync (account, member, inbox, "2", 1024, token);
				store.SetImapContentPinned (message.Key, true);
				var edit = store.QueueImapFlag (page, member, MessageFlags.Seen, true);

				store.SetImapContentPinned (message.Key, false);
				Assert.That (store.TrimImapContent (0, asOf).UnmetBytes, Is.EqualTo (1024));
				server.StoreReply = command => "NO [NOPERM] denied";
				server.InterruptStore = disconnect;
				if (disconnect)
					Assert.ThrowsAsync<ImapProtocolException> (() => store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token));
				else
					await store.ReplayImapEditsAsync (account, key, inbox, client.Capabilities, token);

				store = new OfflineMailStore (path, account);
				var state = store.ReadPendingImapEdits ().Single ().State;

				Assert.That (state, Is.EqualTo (disconnect ? ImapEditState.Uncertain : ImapEditState.Conflict));
				Assert.That (store.IsImapContentPinned (message.Key, key, member, message.Memberships.Single ().UniqueId), Is.False);
				Assert.That (store.TrimImapContent (0, asOf).UnmetBytes, Is.EqualTo (1024));
				Assert.That (store.ReadImapCacheUsage (asOf).PinnedBytes, Is.EqualTo (1024));
				store.DiscardImapEdit (edit, state);
				Assert.That (store.TrimImapContent (0, asOf).RemovedBytes, Is.EqualTo (1024));
				Assert.That (store.ReadImapSections (message.Key).All (p => p.Available == 0 && !p.IsComplete), Is.True);
				Assert.That (server.Stores, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// A draft and a former occurrence with no remaining live UID cannot be treated as recoverable.
		/// </summary>
		[Test]
		public Task ReplicaTrimProtectsDraftsAndSoleCopies ()
		{
			var server = new Server (3, objectId: false) { Multipart = new MultipartPeer () };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();
			var asOf = DateTimeOffset.UtcNow;

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				server.BeforeReply = (command, response) => response.Replace ("UID 3 FLAGS ()", "UID 3 FLAGS (\\Draft)");
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var messages = store.ReadImapPage ([key], 0, 3).Messages;

				foreach (var message in messages)
					await store.DownloadImapSectionAsync (account, message.Memberships.Single ().Key, inbox, string.Empty, int.MaxValue, token);
				server.Expunges = 1;
				await client.NoOpAsync (token);
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				Assert.That (store.ReadImapCacheUsage (asOf).PinnedBytes, Is.EqualTo (16384));
				Assert.That (store.TrimImapContent (0, asOf), Is.EqualTo (new ImapTrimResult (1, 8192, 16384, 16384)));
				Assert.That (store.ReadImapSections (messages[1].Key).Any (s => s.IsComplete), Is.False);
				store.CopyImapSectionTo (messages[0].Key, string.Empty, Stream.Null, token);
				store.CopyImapSectionTo (messages[2].Key, string.Empty, Stream.Null, token);
			});
		}
	}
}
