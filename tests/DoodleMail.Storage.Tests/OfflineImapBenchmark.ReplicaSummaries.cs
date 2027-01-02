// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Checks summary persistence, header coverage and date separation with and without server extensions.
		/// Mutable refreshes must not request immutable fields or download preview bytes.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaPersistsImapSummaries (bool extensions)
		{
			var server = new Server (20, extensions) { DisablePreview = !extensions };
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				var commands = new List<string> ();

				server.BeforeReply = (command, response) => commands.Add (command);
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var fetch = commands.Single (line => line.StartsWith ("UID FETCH "));

				Assert.That (fetch, Does.Contain ("BODYSTRUCTURE").And.Contain ("RFC822.SIZE").And.Contain ("REFERENCES"));
				Assert.That (fetch.Contains ("PREVIEW"), Is.EqualTo (extensions));
				Assert.That (fetch.Contains ("EMAILID"), Is.EqualTo (extensions));
				Assert.That (fetch.Contains ("THREADID"), Is.EqualTo (extensions));
				var page = store.ReadImapPage ([folder], 0, 20);
				var newest = page.Messages[0];

				store = new OfflineMailStore (path, account);
				var summary = store.ReadImapSummary (newest.Key)!;

				Assert.That (summary.Envelope.From.Mailboxes.Single ().Address, Is.EqualTo ("user20@example.test"));
				Assert.That (summary.Envelope.To.Mailboxes.Single ().Address, Is.EqualTo ("reader@example.test"));
				Assert.That (summary.Envelope.Date, Is.EqualTo (newest.Memberships.Single ().Received.AddSeconds (-30)));
				Assert.That (summary.EmailId, Is.EqualTo (extensions ? "m20" : null));
				Assert.That (summary.ThreadId, Is.EqualTo (extensions ? "t5" : null));
				Assert.That (summary.Size, Is.EqualTo (8192));
				Assert.That (summary.PreviewText, Is.EqualTo (extensions ? "Summary of message 20 in project thread 5." : null));
				Assert.That (summary.Headers[HeaderId.ListId], Is.EqualTo ("Updates <updates.example.test>"));
				Assert.That (summary.FetchedHeaders.Contains ("Importance"), Is.True);
				Assert.That (summary.Headers.Contains (HeaderId.Importance), Is.False);
				Assert.That (summary.FetchedHeaders.Contains ("X-Unrequested"), Is.False);
				Assert.That (store.ReadImapSummary (page.Messages[^1].Key)!.Headers, Is.Empty);
				Assert.That (store.ReadImapSections (newest.Key).Select (s => s.Section), Is.EqualTo (new[] { string.Empty, "1" }));
				Assert.That (store.ReadImapSections (newest.Key).All (s => s.Available == 0 && !s.IsComplete), Is.True);

				var member = newest.Memberships.Single ();

				Assert.That (store.ReadImapSections (newest.Key, folder, member.Key, member.UniqueId), Is.EqualTo (store.ReadImapSections (newest.Key)));
				Assert.That (store.ReadImapSections (page.Messages[^1].Key, folder, member.Key, member.UniqueId), Is.Empty);
				Assert.That (store.ReadImapSections (newest.Key, folder, member.Key, page.Messages[^1].Memberships.Single ().UniqueId), Is.Empty);

				commands.Clear ();
				server.Flagged[20] = 2;
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				Assert.That (commands.Single (line => line.StartsWith ("UID FETCH ")), Does.Not.Contain ("BODY").And.Not.Contain ("ENVELOPE"));
				Assert.That (store.ReadImapSummary (newest.Key)!.Headers[HeaderId.ListId], Is.EqualTo (summary.Headers[HeaderId.ListId]));
				using var snapshot = store.OpenImapThreadSnapshot (folder, cancellationToken: token);

				Assert.That (snapshot.Read (19, 1, token).Single ().Flags, Is.EqualTo (MessageFlags.Flagged));
			});
		}

		/// <summary>
		/// An omitted BODYSTRUCTURE fails the entire batch rather than marking the mailbox complete.
		/// </summary>
		[Test]
		public Task ReplicaRejectsIncompleteSummary ()
		{
			var server = new Server (2, objectId: false);
			var folder = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				server.BeforeReply = (command, response) => response.Replace (" BODYSTRUCTURE (\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 8000 1)", string.Empty);
				Assert.ThrowsAsync<InvalidDataException> (() => store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token));
				var page = store.ReadImapPage ([folder], 0, 2);

				Assert.That (page.IsComplete, Is.False);
				Assert.That (page.Messages, Is.Empty);
				server.BeforeReply = null;
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				Assert.That (store.ReadImapPage ([folder], 0, 2).Messages, Has.Count.EqualTo (2));
			});
		}

		/// <summary>
		/// Captured positions survive expunge gaps. Later edits do not leak into a pinned read, and
		/// fallback grouping does not overwrite a checked References chain or unknown coverage.
		/// </summary>
		[Test]
		public Task ReplicaThreadPagesPreserveOrderCoverageAndGeneration ()
		{
			var server = new Server (4, objectId: true) { Gmail = true };
			var folder = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				server.BeforeReply = (command, response) => {
					if (!command.Contains ("ENVELOPE"))
						return;
					response.Replace ("NIL NIL NIL \"<m2@example.test>\"", "NIL NIL \"<fallback@example.test>\" \"<m2@example.test>\"");
					response.Replace ("NIL NIL NIL \"<m3@example.test>\"", "NIL NIL \"<fallback@example.test>\" \"<m3@example.test>\"");
					var text = response.ToString ();
					int start = text.IndexOf ("* 3 FETCH", StringComparison.Ordinal);
					int end = text.IndexOf ("* 4 FETCH", StringComparison.Ordinal);

					response.Replace (" REFERENCES)]", ")]", start, end - start);
				};
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				server.BeforeReply = null;
				var page = store.ReadImapPage ([folder], 0, 4);
				var ids = page.Messages.Select (m => m.Memberships.Single ().UniqueId).ToArray ();
				UniqueId[] order = [ids[0], ids[1], ids[3], ids[2]];

				using (var initial = store.OpenImapThreadSnapshot (folder, order, token)) {
					Assert.That (initial.Revision, Is.EqualTo (page.Revision));
					Assert.That (initial.Read (2, 1, token).Single ().References, Is.Empty);
					store.QueueImapFlag (page, page.Messages[2].Memberships.Single ().Key, MessageFlags.Flagged, true);
					Assert.That (initial.Read (3, 1, token).Single ().Flags.HasFlag (MessageFlags.Flagged), Is.False);
				}

				server.Expunges = 1;
				await client.NoOpAsync (token);
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				using (var snapshot = store.OpenImapThreadSnapshot (folder, order, token)) {
					order[1] = ids[0];
					var rows = snapshot.Read (1, 3, token);

					Assert.That (snapshot.Count, Is.EqualTo (4));
					Assert.That (rows.Select (r => r.Position), Is.EqualTo (new[] { 1, 3 }));
					Assert.That (rows[0].References, Is.Null);
					Assert.That (rows[0].ParentChain, Is.EqualTo (new[] { "fallback@example.test" }));
					Assert.That (rows[1].ParentChain, Is.EqualTo (new[] { "m1@example.test" }));
					Assert.That (rows[1].MembershipKey, Is.EqualTo (page.Messages[2].Memberships.Single ().Key));
					Assert.That (rows[1].Flags.HasFlag (MessageFlags.Flagged), Is.True);
					Assert.That (rows[1].ThreadId, Is.EqualTo ("t1"));
					Assert.That (rows[1].GmailThreadId, Is.EqualTo (1UL));
					Assert.Throws<OperationCanceledException> (() => snapshot.Read (0, 4, new CancellationToken (true)));
				}
				server.BeforeReply = (command, response) => response.Replace ($"UIDVALIDITY {Validity}", "UIDVALIDITY 42");
				await inbox.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				Assert.Throws<ArgumentException> (() => store.OpenImapThreadSnapshot (folder, ids, token));
			});
		}

		/// <summary>
		/// Downloads from two Gmail occurrences across restart and keeps resources, attachment bytes
		/// and the byte-exact original independent, including a multi-chunk transfer.
		/// </summary>
		[Test]
		public Task ReplicaResumesMimeSectionsAcrossGmailOccurrences ()
		{
			var multipart = new MultipartPeer ();
			var server = new Server (21, objectId: false) { Gmail = true, Archived = 2, Multipart = multipart };
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();
			var all = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				using var output = new MemoryStream ();

				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var message = store.ReadImapPage ([folder], 0, 1).Messages.Single ();
				var member = message.Memberships.Single ().Key;
				var summary = store.ReadImapSummary (message.Key)!;
				var parts = store.ReadImapSections (message.Key);
				var mixed = (BodyPartMultipart) summary.Body;
				var related = (BodyPartMultipart) ((BodyPartMultipart) mixed.BodyParts[0]).BodyParts[1];

				Assert.That (related.ContentType.Parameters["start"], Is.EqualTo ("<root@example.test>"));
				Assert.That (((BodyPartBasic) related.BodyParts[0]).ContentLocation!.OriginalString, Is.EqualTo ("logo.gif"));
				Assert.That (parts.Select (part => part.Kind), Is.EqualTo (new[] { ImapSectionKind.Original, ImapSectionKind.BodyText,
					ImapSectionKind.RelatedResource, ImapSectionKind.BodyText, ImapSectionKind.Attachment }));
				Assert.That (parts.All (part => !part.IsComplete && part.Available == 0), Is.True);
				using (var snapshot = store.OpenImapThreadSnapshot (folder))
					Assert.That (snapshot.Read (20, 1).Single ().HasAttachments, Is.True);

				var prefix = await store.DownloadImapSectionAsync (account, member, inbox, "1.1", 1024, token);

				Assert.That (prefix.IsComplete, Is.False);
				Assert.Throws<InvalidDataException> (() => store.CopyImapSectionTo (message.Key, "1.1", output, token));
				Assert.That (output.Length, Is.Zero);

				store = new OfflineMailStore (path, account);
				var archive = await client.GetFolderAsync ("Tous", token);

				await archive.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (all, archive, client.Capabilities, token);
				var shared = store.ReadImapPage ([all], 2, 1).Messages.Single ();

				Assert.That (shared.Key, Is.EqualTo (message.Key));
				Assert.ThrowsAsync<InvalidOperationException> (() => store.DownloadImapSectionAsync (account, member, archive, "1.1", 1024, token));
				member = shared.Memberships.Single ().Key;
				foreach (string name in new[] { "1.1", "1.2.2", "1.2.1", "2", string.Empty }) {
					if (name.Length == 0) {
						Assert.That (store.ReadImapSections (message.Key).Where (s => s.IsComplete).Count (), Is.EqualTo (4));
						Assert.Throws<InvalidDataException> (() => store.CopyImapSectionTo (message.Key, string.Empty, output, token));
					}
					while (!(await store.DownloadImapSectionAsync (account, member, archive, name, int.MaxValue, token)).IsComplete)
						token.ThrowIfCancellationRequested ();
					output.SetLength (0);
					store.CopyImapSectionTo (message.Key, name, output, token);
					Assert.That (output.ToArray ().AsSpan ().SequenceEqual (Encoding.ASCII.GetBytes (multipart.Sections[name])), Is.True);
				}
				Assert.That (multipart.Requests.Where (r => r.Section == "1.1").Select (r => r.Offset), Is.EqualTo (new[] { 0, 1024 }));
				Assert.That (multipart.Requests.Count (r => r.Section == "2"), Is.GreaterThan (1));
				var original = message.Memberships.Single ();

				output.SetLength (0);
				Assert.Throws<FileNotFoundException> (() => store.CopyImapOriginalTo (folder, member, original.UniqueId, output, token));
				Assert.That (output.Length, Is.Zero);
				store.CopyImapOriginalTo (folder, original.Key, original.UniqueId, output, token);
				Assert.That (output.ToArray (), Is.EqualTo (Encoding.ASCII.GetBytes (multipart.Original)));
				int requests = multipart.Requests.Count;

				await store.DownloadImapSectionAsync (account, member, archive, "2", 1024, token);
				Assert.That (multipart.Requests, Has.Count.EqualTo (requests));
			});
		}

		/// <summary>
		/// An empty section needs a successful fetch. A longer or shorter response than declared
		/// cannot publish complete bytes, even if the caller asks for the entire section.
		/// </summary>
		[TestCase (0, 0), TestCase (0, 1), TestCase (2, 1), TestCase (2, 3)]
		public Task ReplicaChecksSectionEnd (int declared, int returned)
		{
			var server = new Server (1, objectId: false) { Multipart = new MultipartPeer () };
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				using var output = new MemoryStream ();

				server.BeforeReply = (command, response) => {
					if (command.Contains ("BODYSTRUCTURE"))
						response.Replace ("\"7BIT\" 8000 1)", $"\"7BIT\" {declared} 1)");
					if (command.Contains ($"BODY.PEEK[1]<0.{declared + 1}>"))
						response.Replace ("UID 1)", $"UID 1 BODY[1]<0> {{{returned}}}\r\n{new string ('a', returned)})");
				};
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var message = store.ReadImapPage ([folder], 0, 1).Messages.Single ();
				var member = message.Memberships.Single ().Key;

				Assert.That (store.ReadImapSections (message.Key).Single (s => s.Section == "1").IsComplete, Is.False);
				if (declared == returned) {
					var part = await store.DownloadImapSectionAsync (account, member, inbox, "1", 1024, token);

					Assert.That (part.IsComplete, Is.True);
					store.CopyImapSectionTo (message.Key, "1", output, token);
					Assert.That (output.Length, Is.EqualTo (declared));
				} else {
					Assert.ThrowsAsync<InvalidDataException> (() => store.DownloadImapSectionAsync (account, member, inbox, "1", 1024, token));
					Assert.That (store.ReadImapSections (message.Key).All (s => !s.IsComplete && s.Available == 0), Is.True);
				}
			});
		}

		/// <summary>
		/// Wrong origins, interrupted literals and stale selections must not advance a durable prefix.
		/// </summary>
		[Test]
		public Task ReplicaRejectsUnverifiedMimeRanges ()
		{
			var multipart = new MultipartPeer ();
			var server = new Server (21, objectId: true) { Multipart = multipart };
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var message = store.ReadImapPage ([folder], 0, 1).Messages.Single ();
				var member = message.Memberships.Single ().Key;

				Assert.ThrowsAsync<InvalidOperationException> (() => store.DownloadImapSectionAsync (Guid.NewGuid (), member, inbox, "2", 1024, token));
				Assert.ThrowsAsync<InvalidOperationException> (() => store.DownloadImapSectionAsync (account, member, inbox, "3", 1024, token));
				Assert.That (multipart.Requests, Is.Empty);
				await store.DownloadImapSectionAsync (account, member, inbox, "2", 1024, token);
				server.BeforeReply = (command, response) => response.Replace ("BODY[2]<1024>", "BODY[2]<0>");
				Assert.ThrowsAsync<InvalidDataException> (() => store.DownloadImapSectionAsync (account, member, inbox, "2", 1024, token));
				server.BeforeReply = (command, response) => response.Replace ($"UIDVALIDITY {Validity}", "UIDVALIDITY 42");
				await inbox.OpenAsync (FolderAccess.ReadOnly, token);
				Assert.ThrowsAsync<InvalidOperationException> (() => store.DownloadImapSectionAsync (account, member, inbox, "2", 1024, token));
				server.BeforeReply = null;
				await inbox.OpenAsync (FolderAccess.ReadOnly, token);
				multipart.Interrupt = true;
				Assert.ThrowsAsync<ImapProtocolException> (() => store.DownloadImapSectionAsync (account, member, inbox, "2", 1024, token));

				store = new OfflineMailStore (path, account);
				var part = store.ReadImapSections (message.Key).Single (s => s.Section == "2");

				Assert.That (part.Available, Is.EqualTo (1024));
				Assert.That (part.IsComplete, Is.False);
				Assert.That (multipart.Requests.Select (r => r.Offset), Is.EqualTo (new[] { 0, 1024, 1024 }));
			});
		}
	}
}
