// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MailKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		static uint[] ResultUids (ImapReplicaPage page)
		{
			return page.Messages.Select (message => message.Memberships.Single ().UniqueId.Id).ToArray ();
		}

		/// <summary>
		/// Compare indexed mailbox orders and scoped search orders against the same fixture.
		/// Reverse only the primary key, even for equal display names or normalized subjects.
		/// </summary>
		[Test]
		public Task ReplicaOrdersAllFieldsInBothDirections ()
		{
			var server = new Server (AddressExampleCount, objectId: false);
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();
			(MailSortField Field, uint[] Ascending, uint[] Descending)[] orders = [
				(MailSortField.Index, [1, 2, 3, 4, 5, 6, 7, 8], [8, 7, 6, 5, 4, 3, 2, 1]),
				(MailSortField.Date, [1, 2, 3, 4, 8, 5, 6, 7], [7, 6, 5, 4, 8, 3, 2, 1]),
				(MailSortField.From, [7, 8, 1, 3, 4, 2, 5, 6], [5, 6, 2, 4, 3, 1, 8, 7]),
				(MailSortField.To, [2, 1, 3, 8, 4, 7, 5, 6], [6, 5, 7, 4, 8, 1, 3, 2]),
				(MailSortField.Size, [8, 1, 2, 3, 4, 5, 6, 7], [1, 2, 3, 4, 5, 6, 7, 8]),
				(MailSortField.Importance, [2, 3, 4, 6, 7, 8, 1, 5], [1, 5, 2, 3, 4, 6, 7, 8]),
				(MailSortField.Subject, [1, 8, 2, 3, 4, 5, 6, 7], [7, 6, 5, 4, 3, 2, 1, 8])
			];

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				var query = MailSearchPlan.Parse ("larger:1", SearchSyntax.Gmail);

				server.BeforeReply = (command, response) => {
					if (!command.Contains ("ENVELOPE"))
						return;
					for (uint id = 1; id <= AddressExampleCount; id++) {
						var (from, to) = AddressPeer.Addresses (id);

						response.Replace ($"((\"Author {id}\" NIL \"user{id}\" \"example.test\")) NIL NIL ((\"Reader\" NIL \"reader\" \"example.test\"))",
							$"{from} NIL NIL {to}");
					}
					response.Replace ("00:08:30 +0000\" RFC822.SIZE 8192", "00:04:30 +0000\" RFC822.SIZE 1234");
					response.Replace ("Project 8 update 2", "Re: Project 1 update 1");
					const string high = "X-Priority: 1\r\n\r\n";

					response.Replace (")] {2}\r\n\r\n", $")] {{{high.Length}}}\r\n{high}");
				};
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				store = new OfflineMailStore (path, account);
				foreach (var (field, ascending, descending) in orders) {
					foreach (var reverse in new[] { false, true }) {
						var expected = reverse ? descending : ascending;
						var snapshot = store.CaptureImapResults ([folder], field, reverse, cancellationToken: token);
						var filtered = store.CaptureImapResults ([folder], field, reverse, query, token);
						var last = snapshot.Read (5, 10, token);
						var first = snapshot.Read (0, 5, token);

						Assert.That (snapshot.Count, Is.EqualTo (AddressExampleCount));
						Assert.That (ResultUids (first).Concat (ResultUids (last)), Is.EqualTo (expected), $"{field} reverse={reverse}");
						Assert.That (ResultUids (filtered.Read (0, int.MaxValue, token)), Is.EqualTo (expected), $"Filtered {field} reverse={reverse}");
						Assert.That (last.Messages.Select (row => row.Position), Is.EqualTo (new[] { 5, 6, 7 }));
						Assert.That (last.IsCurrent && last.IsComplete, Is.True);
					}
				}
			});
		}

		/// <summary>
		/// Same-count churn, queued edits and a UIDVALIDITY reset cannot reassign any old slot.
		/// Surviving members show current flags but stale pages cannot authorize new operations.
		/// </summary>
		[Test]
		public Task ReplicaOrderedSlotsSurviveMailboxChanges ()
		{
			var server = new Server (4, objectId: false);
			var folder = Guid.NewGuid ();
			Guid[] scope = [folder];

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var snapshot = store.CaptureImapResults (scope, MailSortField.Subject, false, cancellationToken: token);
				scope[0] = Guid.NewGuid ();
				var first = snapshot.Read (1, 1, token);
				var target = first.Messages.Single ().Memberships.Single ().Key;
				var selected = snapshot.SelectPositions ([0, 2], token);

				Assert.That (ResultUids (selected.Read (0, 2, token)), Is.EqualTo (new uint[] { 1, 3 }));
				Assert.Throws<ArgumentException> (() => snapshot.SelectPositions ([1, 1], token));
				Assert.Throws<ArgumentException> (() => snapshot.SelectPositions ([1, 0], token));
				Assert.Throws<ArgumentException> (() => snapshot.SelectPositions ([0, snapshot.Count], token));
				Assert.Throws<OperationCanceledException> (() => snapshot.SelectPositions ([], new CancellationToken (true)));

				store.QueueImapFlag (first, target, MessageFlags.Flagged, true);
				var changed = snapshot.Read (1, 1, token);

				Assert.That (changed.IsCurrent, Is.False);
				Assert.That (changed.Messages.Single ().Memberships.Single ().Flags.HasFlag (MessageFlags.Flagged), Is.True);
				Assert.Throws<InvalidOperationException> (() => store.QueueImapFlag (changed, target, MessageFlags.Flagged, false));
				server.Expunges = server.Arrivals = 1;
				await client.NoOpAsync (token);
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var sparse = snapshot.Read (0, 3, token);
				var rows = snapshot.ReadRows (0, 3, token);
				var threads = snapshot.ReadThreads (0, 3, token);
				var next = store.CaptureImapResults ([folder], MailSortField.Subject, false, cancellationToken: token);

				Assert.That (snapshot.Count, Is.EqualTo (4));
				Assert.That (sparse.Messages.Select (m => m.Position), Is.EqualTo (new[] { 1, 2 }));
				Assert.That (rows.Select (row => row.Thread.Position), Is.EqualTo (new[] { 1, 2 }));
				Assert.That (threads.Select (row => row.Position), Is.EqualTo (new[] { 1, 2 }));
				Assert.That (rows.Select (row => row.MessageKey), Is.EqualTo (sparse.Messages.Select (message => message.Key)));
				Assert.That (threads[0].MembershipKey, Is.EqualTo (target));
				Assert.That (threads[0].Flags.HasFlag (MessageFlags.Flagged), Is.True);
				Assert.That (rows[0].Thread.Flags, Is.EqualTo (threads[0].Flags));
				Assert.That (ResultUids (sparse), Is.EqualTo (new uint[] { 2, 3 }));
				var survivor = selected.Read (0, 2, token);

				Assert.That (survivor.IsCurrent, Is.False);
				Assert.That (survivor.Messages.Single ().Position, Is.EqualTo (1));
				Assert.That (ResultUids (survivor), Is.EqualTo (new uint[] { 3 }));
				Assert.That (ResultUids (next.Read (0, 4, token)), Is.EqualTo (new uint[] { 2, 3, 4, 5 }));
				Assert.That (next.FindPosition (snapshot, 0), Is.EqualTo (-1));
				Assert.That (next.FindPosition (snapshot, 1), Is.Zero);
				Assert.That (next.Read (4, 1, token).Messages, Is.Empty);
				Assert.Throws<OperationCanceledException> (() => next.Read (0, 1, new CancellationToken (true)));

				server.BeforeReply = (command, response) => response.Replace ($"UIDVALIDITY {Validity}", "UIDVALIDITY 42");
				await inbox.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				Assert.That (next.Read (0, 4, token).Messages, Is.Empty);
				Assert.That (next.ReadRows (0, 4, token), Is.Empty);
				Assert.That (next.ReadThreads (0, 4, token), Is.Empty);
				var reset = store.CaptureImapResults ([folder], MailSortField.Subject, false, cancellationToken: token);

				Assert.That (reset.Count, Is.EqualTo (4));
				Assert.That (reset.FindPosition (next, 0), Is.EqualTo (-1));
				Assert.That (reset.Read (0, 1, token).Messages.Single ().Memberships.Single ().UniqueId.Validity, Is.EqualTo (42));
			});
		}

		/// <summary>
		/// Expansion runs outside the read transaction. A flag edit or eviction of searched body
		/// text must prevent the earlier evidence from authorizing a result at the new revision.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public Task ReplicaConversationRejectsChangesDuringExpansion (bool body)
		{
			var server = new Server (21, objectId: false) { Multipart = new MultipartPeer () };
			var folder = Guid.NewGuid ();
			var plan = MailSearchPlan.Parse (body ? "thread:(body:plain)" : "thread:(is:starred)", SearchSyntax.Gmail);
			var filter = new MailSearchPlan.ConversationFilter (plan, FolderFilter.All);
			var scope = new Dictionary<Guid, (MailSearchPlan[], bool)> { [folder] = (filter.Conditions.ToArray (), false) };

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var page = store.ReadImapPage ([folder], 0, 1);
				var member = page.Messages.Single ().Memberships.Single ();

				if (body)
					await store.DownloadImapSectionAsync (store.AccountId, member.Key, inbox, "1.1", int.MaxValue, token);

				var error = Assert.Throws<InvalidOperationException> (() => store.CaptureImapConversation (filter, scope, (rows, cancellationToken) => {
					var threads = ConversationLayout.Threads (rows.Select (ConversationLayout.Summary), cancellationToken);
					var index = new MailThreadIndex<int> (rows.Select (row => row.Position).ToArray (), threads, cancellationToken);

					if (body)
						Assert.That (store.TrimImapContent (0, DateTimeOffset.UtcNow).RemovedSections, Is.EqualTo (1));
					else
						store.QueueImapFlag (page, member.Key, MessageFlags.Flagged, !member.Flags.HasFlag (MessageFlags.Flagged));

					return index;
				}, MailSortField.Date, true, token));

				Assert.That (error!.Message, Does.Contain ("changed during conversation search"));
			});
		}

		/// <summary>
		/// Group only confirmed placements and retain the evidence at capture. A new body can
		/// settle a search, but cannot splice another match into an earlier result.
		/// </summary>
		[Test]
		public Task ReplicaOrderedSearchKeepsMatchingGmailPlacementsAndCoverage ()
		{
			var server = new Server (21, objectId: false) { Gmail = true, Multipart = new MultipartPeer () };
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();
			var label = Guid.NewGuid ();
			Guid[] scope = [folder, label, label];

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				var query = MailSearchPlan.Parse ("is:answered OR messageid:m10@example.test OR body:plain", SearchSyntax.Gmail);

				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var partial = store.CaptureImapResults (scope, MailSortField.Date, true, cancellationToken: token);

				Assert.That (partial.IsComplete, Is.False);
				var member = partial.Read (0, 1, token).Messages.Single ().Memberships.Single ().Key;

				await projects.OpenAsync (FolderAccess.ReadOnly, token);
				server.BeforeReply = (command, response) => response.Replace (" FLAGS (\\Seen)", " FLAGS (\\Seen \\Answered)")
					.Replace (" FLAGS ()", " FLAGS (\\Answered)");
				await store.SynchronizeImapFolderAsync (label, projects, client.Capabilities, token);
				server.BeforeReply = null;
				var results = store.CaptureImapResults (scope, MailSortField.Date, true, query, token);
				var inboxResults = store.CaptureImapResults ([folder], MailSortField.Subject, false, query, token);
				var byLabel = store.CaptureImapResults ([label], MailSortField.Subject, false, cancellationToken: token);
				var page = results.Read (1, 2, token);
				var display = results.ReadRows (1, 2, token);
				var threads = results.ReadThreads (1, 2, token);

				Assert.That (inboxResults.Count, Is.EqualTo (1));
				Assert.That (inboxResults.Unconfirmed, Is.EqualTo (20));
				Assert.That (ResultUids (byLabel.Read (0, 4, token)), Is.EqualTo (new uint[] { 2, 3, 4, 1 }));
				Assert.That (results.Count, Is.EqualTo (4));
				Assert.That (results.Unconfirmed, Is.EqualTo (17));
				Assert.That (results.Coverage!.Missing, Is.EqualTo (21));
				Assert.That (page.Messages.Select (row => row.MessageId), Is.EqualTo (new[] { "m15@example.test", "m10@example.test" }));
				Assert.That (page.Messages[0].Memberships.Single ().FolderKey, Is.EqualTo (label));
				Assert.That (page.Messages[1].Memberships, Has.Count.EqualTo (2));
				Assert.That (page.Messages.Select (row => row.Position), Is.EqualTo (new[] { 1, 2 }));
				Assert.That (display.Select (row => row.MessageKey), Is.EqualTo (page.Messages.Select (message => message.Key)));
				Assert.That (display[0].FolderKey, Is.EqualTo (label));
				Assert.That (threads.Select (row => row.MembershipKey), Is.EqualTo (display.Select (row => row.Thread.MembershipKey)));
				Assert.That (threads.Select (row => row.Position), Is.EqualTo (new[] { 1, 2 }));

				var subset = results.SelectPositions ([0, 2], token);
				var grouped = subset.Read (1, 1, token).Messages.Single ();

				Assert.That (subset.Unconfirmed, Is.EqualTo (17));
				Assert.That (subset.Coverage, Is.EqualTo (results.Coverage));
				Assert.That (subset.FindPosition (results, 2), Is.EqualTo (1));
				Assert.That (subset.FindPosition (results, 1), Is.EqualTo (-1));
				Assert.That (grouped.Position, Is.EqualTo (1));
				Assert.That (grouped.Memberships.Select (m => m.Key), Is.EqualTo (page.Messages[1].Memberships.Select (m => m.Key)));
				var representative = subset.ReadThreads (1, 1, token).Single ();

				Assert.That (representative.Position, Is.EqualTo (1));
				Assert.That (representative.MembershipKey, Is.EqualTo (threads[1].MembershipKey));

				await inbox.OpenAsync (FolderAccess.ReadOnly, token);
				await store.DownloadImapSectionAsync (account, member, inbox, "1.1", int.MaxValue, token);
				var original = results.Read (0, 1, token);
				var updated = store.CaptureImapResults (scope, MailSortField.Date, true, query, token);

				Assert.That (original.IsCurrent, Is.False);
				Assert.That (subset.Read (0, 1, token).IsCurrent, Is.False);
				Assert.That (byLabel.Read (0, 1, token).IsCurrent, Is.True);
				Assert.Throws<InvalidOperationException> (() => store.QueueImapFlag (page, page.Messages[0].Memberships.Single ().Key, MessageFlags.Flagged, true));
				Assert.That (original.Messages.Single ().MessageId, Is.EqualTo ("m20@example.test"));
				Assert.That (updated.Count, Is.EqualTo (5));
				Assert.That (updated.Unconfirmed, Is.EqualTo (16));
				Assert.That (updated.Read (0, 1, token).Messages.Single ().Memberships.Single ().Key, Is.EqualTo (member));
			});
		}
	}
}
