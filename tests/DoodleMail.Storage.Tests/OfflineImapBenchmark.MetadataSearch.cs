// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using MailKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Both dialects use the same envelope and list indexes. A recipient trigram in To
		/// must not satisfy Cc, and an unfetched literal header is not checked ENVELOPE data.
		/// </summary>
		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public Task ReplicaMetadataSearchVerifiesIndexedFields (SearchSyntax syntax)
		{
			var peer = new MultipartPeer ();
			var server = new Server (21, objectId: false) { Multipart = peer, VarySortFields = true };
			var account = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				server.BeforeReply = (command, response) => response.Replace ("\"IMAGE\" \"GIF\" NIL", "\"IMAGE\" \"GIF\" (\"NAME\" \"logo.gif\")");
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				store = new OfflineMailStore (path, account);
				var query = MailSearchPlan.Parse ("listid:UPDATES.example.test from:USER20@example.test to:reader -cc:reader -bcc:reader -sender:user20", syntax);
				var result = store.SearchImapMessages ([key], query, 0, 5, token);
				var message = result.Page.Messages.Single ();

				Assert.That (message.MessageId, Is.EqualTo ("m20@example.test"));
				Assert.That (result.Coverage, Is.Null);
				Assert.That (result.Unconfirmed, Is.Zero);
				Assert.That (store.ReadImapSummary (message.Key)!.FetchedHeaders.Contains ("List-Post"), Is.True);
				var unknown = MailSearchPlan.Parse ("subject:\"project 20\" -header:Subject:other", syntax);
				var missing = store.SearchImapMessages ([key], unknown, 0, 10, token);

				Assert.That (missing.TotalMatches, Is.Zero);
				Assert.That (missing.Unconfirmed, Is.EqualTo (1));
				var references = MailSearchPlan.Parse ("references:m17@example.test messageid:M20@example.test", syntax);
				var same = store.SearchImapMessages ([key], references, 0, 10, token);

				Assert.That (same.Page.Messages.Single ().Key, Is.EqualTo (message.Key));
				Assert.That (same.Unconfirmed, Is.Zero);
				var pattern = MailSearchPlan.Parse ("from:*@example.test subject:Proj* filename:large.bin ext:bin mimetype:image/* -filename:logo.gif", syntax);
				var attachment = store.SearchImapMessages ([key], pattern, 0, 10, token);

				Assert.That (attachment.Page.Messages.Single ().MessageId, Is.EqualTo ("m21@example.test"));
				var hasAttachment = syntax == SearchSyntax.Gmail ? "has:attachment" : "hasattachment:yes";
				var branches = MailSearchPlan.Parse ($"{hasAttachment} OR messageid:m20@example.test", syntax);

				Assert.That (store.SearchImapMessages ([key], branches, 0, 10, token).TotalMatches, Is.EqualTo (2));
				Assert.That (peer.Requests, Is.Empty);
			});
		}

		/// <summary>
		/// A reverse lookup can match a second References field or a known parent independently.
		/// An unchecked chain cannot prove a negative and ENVELOPE does not cover literal headers.
		/// </summary>
		[Test]
		public Task ReplicaMetadataSearchDistinguishesIdentifierEvidence ()
		{
			var server = new Server (3, objectId: false);
			var key = Guid.NewGuid ();
			const string fields = "References: <first@example.test>\r\nReferences: <second@example.test>\r\n\r\n";

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				server.BeforeReply = (command, response) => {
					if (!command.Contains ("ENVELOPE"))
						return;
					response.Replace (")] {2}\r\n\r\n", $")] {{{fields.Length}}}\r\n{fields}");
					response.Replace ("NIL NIL NIL \"<m3@example.test>\"", "NIL NIL \"<parent@example.test>\" \"<m3@example.test>\"");
					int start = response.ToString ().IndexOf ("* 3 FETCH", StringComparison.Ordinal);

					response.Replace (" REFERENCES)]", ")]", start, response.Length - start);
				};
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var second = MailSearchPlan.Parse ("references:SECOND@example.test", SearchSyntax.Gmail);
				var parent = MailSearchPlan.Parse ("references:parent@example.test", SearchSyntax.Gmail);
				var absent = MailSearchPlan.Parse ("NOT references:other@example.test", SearchSyntax.Outlook);
				var literal = MailSearchPlan.Parse ("messageid:m3@example.test -header:In-Reply-To:<parent@example.test>", SearchSyntax.Gmail);
				var found = store.SearchImapMessages ([key], second, 0, 3, token);
				var direct = store.SearchImapMessages ([key], parent, 0, 3, token);
				var negative = store.SearchImapMessages ([key], absent, 0, 3, token);
				var unknown = store.SearchImapMessages ([key], literal, 0, 3, token);

				Assert.That (found.Page.Messages.Single ().MessageId, Is.EqualTo ("m1@example.test"));
				Assert.That (found.Unconfirmed, Is.EqualTo (1));
				Assert.That (direct.Page.Messages.Single ().MessageId, Is.EqualTo ("m3@example.test"));
				Assert.That (direct.Unconfirmed, Is.Zero);
				Assert.That (negative.TotalMatches, Is.EqualTo (2));
				Assert.That (negative.Unconfirmed, Is.EqualTo (1));
				Assert.That (unknown.TotalMatches, Is.Zero);
				Assert.That (unknown.Unconfirmed, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// An unresolved scope or unsupported server predicate must not widen the offline result.
		/// Resolving a folder to a non-match leaves both attachment branches empty.
		/// </summary>
		[Test]
		public Task ReplicaMetadataSearchRequiresResolvedScope ()
		{
			var server = new Server (1, objectId: false);
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				foreach (string text in new[] { "folder:Projects", "account:work", "from:me", "fuzzy:project", "thread:(subject:project)" }) {
					var query = MailSearchPlan.Parse (text, SearchSyntax.Gmail);

					Assert.Throws<NotSupportedException> (() => store.SearchImapMessages ([key], query, 0, 1, token), text);
				}

				var native = MailSearchPlan.Parse ("messageid:m1@example.test", SearchSyntax.Gmail).ForGmail ();
				var plan = MailSearchPlan.Parse ("folder:Projects", SearchSyntax.Gmail).ForFolder ("Inbox", "Inbox", "INBOX");
				var empty = store.SearchImapMessages ([key], plan, 0, 1, token);

				Assert.Throws<NotSupportedException> (() => store.SearchImapMessages ([key], native, 0, 1, token));
				Assert.That (empty.TotalMatches, Is.Zero);
				Assert.That (empty.Unconfirmed, Is.Zero);
				Assert.That (empty.Page.Messages, Is.Empty);
			});
		}

		/// <summary>
		/// Apply flags and keywords to the same occurrence, but share Gmail Seen. A second
		/// undecided placement cannot duplicate a hit, change its order or become an action target.
		/// </summary>
		[Test]
		public Task ReplicaMetadataSearchFiltersBeforeGroupingGmailPlacements ()
		{
			var server = new Server (20, objectId: false) { Gmail = true };
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();
			var label = Guid.NewGuid ();
			Guid[] scope = [folder, label];

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				server.BeforeReply = (command, response) => response.Replace (" FLAGS (\\Seen)", " FLAGS ()");
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				await projects.OpenAsync (FolderAccess.ReadOnly, token);
				server.BeforeReply = (command, response) => response.Replace (" FLAGS (\\Seen)", " FLAGS ()")
					.Replace (" FLAGS ()", " FLAGS (\\Answered $forwarded)");
				await store.SynchronizeImapFolderAsync (label, projects, client.Capabilities, token);
				server.BeforeReply = null;
				var page = store.ReadImapPage (scope, 0, 1);
				var first = page.Messages.Single ();
				var target = first.Memberships.Single (member => member.FolderKey == folder);

				store.QueueImapFlag (page, target.Key, MessageFlags.Seen, true);
				var read = store.SearchImapMessages (scope, MailSearchPlan.Parse ("is:read", SearchSyntax.Gmail), 0, 1, token);
				var forwarded = store.SearchImapMessages (scope, MailSearchPlan.Parse ("read:yes answered:yes forwarded:yes", SearchSyntax.Outlook), 0, 1, token);
				var other = store.SearchImapMessages (scope, MailSearchPlan.Parse ("is:read -is:forwarded", SearchSyntax.Gmail), 0, 1, token);

				Assert.That (read.TotalMatches, Is.EqualTo (1));
				Assert.That (read.Page.Messages.Single ().Memberships, Has.Count.EqualTo (2));
				Assert.That (forwarded.Page.Messages.Single ().Memberships.Single ().FolderKey, Is.EqualTo (label));
				Assert.That (other.Page.Messages.Single ().Memberships.Single ().Key, Is.EqualTo (target.Key));
				var query = MailSearchPlan.Parse ("is:forwarded OR header:X-Unchecked:x", SearchSyntax.Gmail);
				var results = store.SearchImapMessages (scope, query, 1, 2, token);

				Assert.That (results.TotalMatches, Is.EqualTo (4));
				Assert.That (results.Unconfirmed, Is.EqualTo (16));
				Assert.That (results.Page.Messages.Select (m => m.Memberships.Single ().UniqueId.Id), Is.EqualTo (new uint[] { 3, 2 }));
				Assert.That (results.Page.Messages.All (m => m.Memberships.Single ().FolderKey == label), Is.True);
				var past = store.SearchImapMessages (scope, query, 4, 2, token);

				Assert.That (past.Page.Messages, Is.Empty);
				Assert.That (past.TotalMatches, Is.EqualTo (4));
				Assert.That (past.Unconfirmed, Is.EqualTo (16));
			});
		}

		/// <summary>
		/// The sender's calendar day differs from its UTC date. Repeated fields remain
		/// independently searchable but do not establish a unique list identity.
		/// </summary>
		[Test]
		public Task ReplicaMetadataSearchSeparatesHeaderEvidenceAndDates ()
		{
			var server = new Server (1, objectId: false);
			var key = Guid.NewGuid ();
			const string headers = "List-Id: Updates <updates.example.test>\r\nList-Id: Other <other.example.test>\r\n" +
				"Sender: Relay <relay@example.test>\r\nReply-To: Support <support@example.test>\r\n\r\n";

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				server.BeforeReply = (command, response) => {
					if (!command.Contains ("ENVELOPE"))
						return;
					response.Replace ("01 Jan 2024 00:01:00 +0000", "31 Dec 2023 23:30:00 -0600");
					response.Replace (")] {2}\r\n\r\n", $")] {{{headers.Length}}}\r\n{headers}");
				};
				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var member = store.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ();
				string arrival = member.Received.ToLocalTime ().ToString ("yyyy-MM-dd", CultureInfo.InvariantCulture);
				var dates = MailSearchPlan.Parse ($"sent:2023-12-31 received:{arrival} messagesize:>8191", SearchSyntax.Outlook);
				var identity = MailSearchPlan.Parse ("listid:updates.example.test", SearchSyntax.Gmail);
				var fields = MailSearchPlan.Parse ("header:List-Id:other header:list-id:Updates sender:relay replyto:support -header:Priority:high", SearchSyntax.Gmail);

				Assert.That (store.SearchImapMessages ([key], dates, 0, 1, token).TotalMatches, Is.EqualTo (1));
				Assert.That (store.SearchImapMessages ([key], identity, 0, 1, token).TotalMatches, Is.Zero);
				Assert.That (store.SearchImapMessages ([key], fields, 0, 1, token).TotalMatches, Is.EqualTo (1));
			});
		}

		/// <summary>
		/// Metadata may confirm a hit or rule out a missing body. Neither changes coverage
		/// or makes an unconfirmed body match actionable.
		/// </summary>
		[Test]
		public Task ReplicaMetadataSearchCombinesPartialBodyEvidence ()
		{
			var server = new Server (21, objectId: true) { Multipart = new MultipartPeer () };
			var key = Guid.NewGuid ();
			var account = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				var member = store.ReadImapPage ([key], 0, 1).Messages.Single ().Memberships.Single ();

				await store.DownloadImapSectionAsync (account, member.Key, inbox, "1.1", int.MaxValue, token);
				store.UpdateImapBodyIndex (10, token);
				var either = MailSearchPlan.Parse ("from:user20@example.test OR body:plain", SearchSyntax.Gmail);
				var both = MailSearchPlan.Parse ("from:user20@example.test AND NOT body:plain", SearchSyntax.Outlook);
				var hits = store.SearchImapMessages ([key], either, 0, 5, token);
				var uncertain = store.SearchImapMessages ([key], both, 0, 5, token);

				Assert.That (hits.Page.Messages.Select (m => m.MessageId), Is.EqualTo (new[] { "m21@example.test", "m20@example.test" }));
				Assert.That (hits.Unconfirmed, Is.EqualTo (19));
				Assert.That (uncertain.TotalMatches, Is.Zero);
				Assert.That (uncertain.Unconfirmed, Is.EqualTo (1));
				Assert.That (hits.Coverage, Is.EqualTo (store.ReadImapBodyCoverage ([key], token)));
				Assert.That (uncertain.Coverage, Is.EqualTo (hits.Coverage));
			});
		}
	}
}
