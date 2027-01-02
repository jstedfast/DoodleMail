// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using MailKit;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Literal hits can use a verified prefix, but neither NOT nor an end anchor can turn
		/// missing text into proof. Count the same Gmail message once, before filtering or paging.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "-body:html")]
		[TestCase (SearchSyntax.Outlook, "NOT content:html")]
		public Task ReplicaBodyCoverageIsIndependentOfTheQuery (SearchSyntax syntax, string negated)
		{
			var peer = new MultipartPeer ();
			var server = new Server (31, objectId: false) { Gmail = true, Archived = 0, Multipart = peer };
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();
			var all = Guid.NewGuid ();
			Guid[] scope = [all, folder, folder];

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);
				var archive = await client.GetFolderAsync ("Tous", token);

				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var message = store.ReadImapPage ([folder], 10, 1).Messages.Single ();
				var member = message.Memberships.Single ().Key;
				var before = store.ReadImapBodyCoverage (scope, token);

				Assert.That (before.IsInventoryComplete, Is.False);
				Assert.That (before.Missing, Is.EqualTo (30));
				Assert.That (before.NoText, Is.EqualTo (1));
				await store.DownloadImapSectionAsync (account, member, inbox, "1.1", 5, token);
				await archive.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (all, archive, client.Capabilities, token);
				Assert.That (store.UpdateImapBodyIndex (10, token), Is.Zero);
				var coverage = store.ReadImapBodyCoverage (scope, token);
				var plain = MailSearchPlan.Parse ("body:PLAIN", syntax);
				var hit = store.SearchImapBodies (scope, plain, 0, 1, token);
				var miss = store.SearchImapBodies (scope, MailSearchPlan.Parse (negated, syntax), 0, 1, token);
				var end = store.SearchImapBodies (scope, MailSearchPlan.Parse ("regex:(body:\"Plain$\")", syntax), 0, 1, token);

				Assert.That (coverage.IsInventoryComplete, Is.True);
				Assert.That (coverage.Missing, Is.EqualTo (29));
				Assert.That (coverage.Partial, Is.EqualTo (1));
				Assert.That (coverage.NoText, Is.EqualTo (1));
				Assert.That (coverage.Complete, Is.Zero);
				Assert.That (hit.Coverage, Is.EqualTo (coverage));
				Assert.That (miss.Coverage, Is.EqualTo (coverage));
				Assert.That (end.Coverage, Is.EqualTo (coverage));
				Assert.That (hit.Unconfirmed, Is.EqualTo (29));
				Assert.That (hit.TotalMatches, Is.EqualTo (1));
				Assert.That (hit.Page.Messages.Single ().Key, Is.EqualTo (message.Key));
				Assert.That (hit.Page.Messages.Single ().Memberships.Select (m => m.FolderKey), Is.EquivalentTo (new[] { all, folder }));
				Assert.That (miss.Unconfirmed, Is.EqualTo (30));
				Assert.That (miss.Page.Messages.Single ().Memberships, Has.Count.EqualTo (2));
				Assert.That (miss.Page.Messages.Single ().Memberships[0].UniqueId.Id, Is.EqualTo (31));
				Assert.That (end.TotalMatches, Is.Zero);
				Assert.That (end.Unconfirmed, Is.EqualTo (30));

				var one = store.SearchImapBodies ([folder], plain, 0, 1, token);
				var paged = store.SearchImapBodies (scope, plain, 1, 1, token);

				Assert.That (one.Page.Messages.Single ().Memberships.Single ().Key, Is.EqualTo (member));
				Assert.That (paged.Page.Messages, Is.Empty);
				Assert.That (paged.TotalMatches, Is.EqualTo (1));
				Assert.That (paged.Coverage, Is.EqualTo (coverage));
				Assert.That (peer.Requests, Has.Count.EqualTo (1));
			});
		}

		/// <summary>
		/// A batch can lag a download or resume after a restart without losing matches.
		/// Terms can match distinct alternatives but not markup or a wildcard's false candidate.
		/// </summary>
		[Test]
		public Task ReplicaBodyIndexVerifiesAlternativesAcrossRestart ()
		{
			var peer = new MultipartPeer ();
			var server = new Server (21, objectId: true) { Multipart = peer };
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();
			var both = MailSearchPlan.Parse ("body:plain body:HTML", SearchSyntax.Gmail);
			var absent = MailSearchPlan.Parse ("NOT body:logo", SearchSyntax.Outlook);
			var plan = MailSearchPlan.Parse ("body:lain*", SearchSyntax.Gmail);

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var message = store.ReadImapPage ([folder], 0, 1).Messages.Single ();
				var member = message.Memberships.Single ().Key;

				await store.DownloadImapSectionAsync (account, member, inbox, "1.1", int.MaxValue, token);
				var partial = store.SearchImapBodies ([folder], both, 0, 1, token);

				Assert.That (partial.Coverage.Partial, Is.EqualTo (1));
				Assert.That (partial.Unconfirmed, Is.EqualTo (21));
				Assert.That (partial.TotalMatches, Is.Zero);
				await store.DownloadImapSectionAsync (account, member, inbox, "1.2.2", int.MaxValue, token);
				var pending = store.SearchImapBodies ([folder], both, 0, 1, token);

				Assert.That (pending.Coverage.ContentRevision, Is.GreaterThan (partial.Coverage.ContentRevision));
				Assert.That (pending.Coverage.Complete, Is.EqualTo (1));
				Assert.That (pending.Page.Messages.Single ().Key, Is.EqualTo (message.Key));
				Assert.That (store.UpdateImapBodyIndex (1, token), Is.EqualTo (1));
				store = new OfflineMailStore (path, account);
				Assert.That (store.SearchImapBodies ([folder], both, 0, 1, token).TotalMatches, Is.EqualTo (1));
				Assert.That (store.UpdateImapBodyIndex (10, token), Is.EqualTo (1));
				Assert.That (store.UpdateImapBodyIndex (10, token), Is.Zero);
				var indexed = store.SearchImapBodies ([folder], both, 0, 1, token);
				var negative = store.SearchImapBodies ([folder], absent, 0, 1, token);
				var filtered = store.SearchImapBodies ([folder], MailSearchPlan.Parse ("has:attachment body:html", SearchSyntax.Gmail), 0, 1, token);

				Assert.That (indexed.Coverage, Is.EqualTo (pending.Coverage));
				Assert.That (indexed.TotalMatches, Is.EqualTo (1));
				Assert.That (negative.Coverage, Is.EqualTo (indexed.Coverage));
				Assert.That (negative.Page.Messages.Single ().Key, Is.EqualTo (message.Key));
				Assert.That (negative.Unconfirmed, Is.EqualTo (20));
				Assert.That (filtered.Coverage, Is.EqualTo (indexed.Coverage));
				Assert.That (filtered.Unconfirmed, Is.Zero);
				Assert.That (filtered.TotalMatches, Is.EqualTo (1));
				Assert.That (store.SearchImapBodies ([folder], plan, 0, 1, token).TotalMatches, Is.Zero);
				store.QueueImapFlag (indexed.Page, member, MessageFlags.Seen, true);
				Assert.That (store.UpdateImapBodyIndex (10, token), Is.Zero);
				var flagged = store.SearchImapBodies ([folder], both, 0, 1, token);

				Assert.That (flagged.Page.Messages.Single ().Memberships.Single ().Flags.HasFlag (MessageFlags.Seen), Is.True);
			});
		}

		/// <summary>
		/// An original supplies visible alternatives, not attachment metadata. Trimming it leaves a
		/// separately retained section intact and drops the original's index in the same transaction.
		/// </summary>
		[Test]
		public Task ReplicaBodySearchFallsBackAfterTrimmingAnOriginal ()
		{
			var peer = new MultipartPeer ();
			var server = new Server (21, objectId: false) { Multipart = peer };
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();
			var html = MailSearchPlan.Parse ("body:html", SearchSyntax.Gmail);
			var plain = MailSearchPlan.Parse ("body:plain", SearchSyntax.Gmail);

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				var member = store.ReadImapPage ([folder], 0, 1).Messages.Single ().Memberships.Single ();
				var snapshot = store.CaptureImapResults ([folder], MailSortField.Index, false, cancellationToken: token);

				while (!(await store.DownloadImapSectionAsync (account, member.Key, inbox, string.Empty, int.MaxValue, token)).IsComplete)
					token.ThrowIfCancellationRequested ();
				Assert.That (store.UpdateImapBodyIndex (10, token), Is.EqualTo (1));
				var original = store.SearchImapBodies ([folder], html, 0, 1, token);
				var cached = snapshot.ReadCachedOriginals (0, snapshot.Count, token).Single ();

				Assert.That (cached.Row.Thread.MembershipKey, Is.EqualTo (member.Key));
				Assert.That (snapshot.ReadRows (cached.Row.Thread.Position, 1, token).Single ().MessageKey, Is.EqualTo (cached.Row.MessageKey));
				Assert.That (original.Coverage.Complete, Is.EqualTo (1));
				Assert.That (original.TotalMatches, Is.EqualTo (1));
				Assert.That (store.SearchImapBodies ([folder], MailSearchPlan.Parse ("body:large.bin", SearchSyntax.Gmail), 0, 1, token).TotalMatches, Is.Zero);
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (path, "replica.db"), Pooling = false }.ToString ());

				db.Open ();
				Assert.That (Scalar (db, "SELECT count(*) FROM imap_body_search WHERE imap_body_search MATCH 'HTML'"), Is.EqualTo (1));
				await store.DownloadImapSectionAsync (account, member.Key, inbox, "1.1", int.MaxValue, token);
				Assert.That (store.UpdateImapBodyIndex (10, token), Is.EqualTo (1));
				Assert.That (store.TrimImapContent (peer.Sections["1.1"].Length, DateTimeOffset.UtcNow, token).RemovedSections, Is.EqualTo (1));
				Assert.That (snapshot.ReadCachedOriginals (0, snapshot.Count, token), Is.Empty);
				store = new OfflineMailStore (path, account);
				var trimmed = store.SearchImapBodies ([folder], html, 0, 1, token);

				Assert.That (trimmed.Coverage.Partial, Is.EqualTo (1));
				Assert.That (trimmed.TotalMatches, Is.Zero);
				Assert.That (trimmed.Unconfirmed, Is.EqualTo (21));
				Assert.That (store.SearchImapBodies ([folder], plain, 0, 1, token).TotalMatches, Is.EqualTo (1));
				Assert.That (Scalar (db, "SELECT count(*) FROM imap_body_search WHERE imap_body_search MATCH 'HTML'"), Is.Zero);
				store.TrimImapContent (0, DateTimeOffset.UtcNow, token);
				Assert.That (Scalar (db, "SELECT count(*) FROM imap_body_search"), Is.Zero);
				await store.DownloadImapSectionAsync (account, member.Key, inbox, "1.1", int.MaxValue, token);
				Assert.That (store.UpdateImapBodyIndex (1, token), Is.EqualTo (1));
				Assert.That (store.SearchImapBodies ([folder], plain, 0, 1, token).TotalMatches, Is.EqualTo (1));

				while (!(await store.DownloadImapSectionAsync (account, member.Key, inbox, string.Empty, int.MaxValue, token)).IsComplete)
					token.ThrowIfCancellationRequested ();

				var restored = snapshot.ReadCachedOriginals (cached.Row.Thread.Position, 1, token).Single ();

				Assert.That (restored.Row.MessageKey, Is.EqualTo (cached.Row.MessageKey));
				Assert.That (restored.Generation, Is.GreaterThan (cached.Generation));
			});
		}

		/// <summary>
		/// Decode transfer encoding and charset before matching. An unsupported encoding or a
		/// protected wrapper is not a body known to contain no text, even under negation.
		/// </summary>
		[Test]
		public Task ReplicaBodySearchDistinguishesUnavailableTextFromAbsence ()
		{
			var server = new Server (3, objectId: false) { Multipart = new MultipartPeer () };
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();
			string encoded = Convert.ToBase64String (Encoding.UTF8.GetBytes ("caf\u00e9 invoice"));

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, account);

				server.BeforeReply = (command, response) => {
					if (command.Contains ("BODYSTRUCTURE")) {
						const string plain = "(\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 8000 1)";
						string text = response.ToString ();
						int second = text.IndexOf ("* 2 FETCH", StringComparison.Ordinal);
						int third = text.IndexOf ("* 3 FETCH", StringComparison.Ordinal);

						response.Replace (plain, "(\"APPLICATION\" \"PKCS7-MIME\" NIL NIL NIL \"BASE64\" 100 NIL (\"ATTACHMENT\" NIL))", third, text.Length - third);
						response.Replace (plain, $"(\"TEXT\" \"PLAIN\" NIL NIL NIL \"UNKNOWN\" {encoded.Length} 1)", second, third - second);
						response.Replace (plain, $"(\"TEXT\" \"PLAIN\" (\"CHARSET\" \"UTF-8\") NIL NIL \"BASE64\" {encoded.Length} 1)");
					} else if (command.Contains ("BODY.PEEK[1]")) {
						response.Replace (")\r\n", $" BODY[1]<0> {{{encoded.Length}}}\r\n{encoded})\r\n");
					}
				};
				await store.SynchronizeImapFolderAsync (folder, inbox, client.Capabilities, token);
				foreach (var message in store.ReadImapPage ([folder], 1, 2).Messages)
					await store.DownloadImapSectionAsync (account, message.Memberships.Single ().Key, inbox, "1", 100, token);
				var coverage = store.ReadImapBodyCoverage ([folder], token);

				Assert.That (coverage.Unavailable, Is.EqualTo (2));
				Assert.That (coverage.NoText, Is.Zero);
				Assert.That (coverage.Complete, Is.EqualTo (1));
				Assert.That (store.UpdateImapBodyIndex (10, token), Is.EqualTo (2));
				foreach (string term in new[] { "invoice", "caf\u00e9", "vo" }) {
					var match = store.SearchImapBodies ([folder], MailSearchPlan.Parse ("body:" + term, SearchSyntax.Outlook), 0, 1, token);

					Assert.That (match.Coverage, Is.EqualTo (coverage));
					Assert.That (match.Page.Messages.Single ().Memberships.Single ().UniqueId.Id, Is.EqualTo (1));
					Assert.That (match.Unconfirmed, Is.EqualTo (2));
				}
				var negative = store.SearchImapBodies ([folder], MailSearchPlan.Parse ("-body:invoice", SearchSyntax.Gmail), 0, 3, token);

				Assert.That (negative.TotalMatches, Is.Zero);
				Assert.That (negative.Unconfirmed, Is.EqualTo (2));
			});
		}
	}
}
