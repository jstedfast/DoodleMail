// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Compares the two production stores on the plain IMAP Inbox from #67.
		/// </summary>
		/// <remarks>
		/// Both stores fetch the same headers, previews and newest 2,048 originals. The remaining
		/// bodies are unknown, not misses. Run alone in Release. First means after sync, not a cold
		/// OS cache. WAL estimates cover the main databases, not sidecars or external MIME files.
		/// </remarks>
		[Test, Explicit ("Creates two 250,000-message caches and generates substantial WAL traffic.")]
		public Task CompareInboxWorkloads ()
		{
			return CompareInboxWorkloadsAsync (250000, 2048, 7);
		}

		/// <summary>
		/// Runs the same paired comparison with one tenth the inventory and the same MIME working set.
		/// </summary>
		[Test, Explicit ("Bounds the schema 1 synchronization cost on a shared machine.")]
		public Task CompareInboxSample ()
		{
			return CompareInboxWorkloadsAsync (25000, 2048, 7);
		}

		/// <summary>
		/// Measures the desktop's policy-driven prefetch pass with the same foreground reads as the
		/// paired sample, which explicitly requests each original instead.
		/// </summary>
		[Test, Explicit ("Measures foreground latency during an uninterrupted background download pass.")]
		public Task ReplicaPrefetchSample ()
		{
			const int count = 25000, originals = 2048;
			var server = new Server (count, objectId: false);
			var key = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, _, token) => {
				using var meter = new WalMeter (path, "replica.db");
				var store = new OfflineMailStore (path, Guid.NewGuid ());

				await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
				store.SetImapDownloadPolicy (new ImapDownloadPolicy (ImapDownloadWindow.All, ImapDownloadLevel.Original));
				var snapshot = store.CaptureImapResults ([key], MailSortField.Index, true, cancellationToken: token);
				var members = snapshot.ReadRows (0, originals, token);

				Assert.That (members.Count, Is.EqualTo (originals));
				await MeasureOriginalSyncAsync ("Replica prefetch", meter, count, originals,
					i => DownloadOriginalAsync (store, inbox, members[i].Thread.MembershipKey, token),
					offset => CheckReplicaPage (snapshot, count, offset, token),
					i => OpenReplicaOriginal (store, key, members[i].Thread.MembershipKey, members[i].Thread.UniqueId, token), token,
					async start => {
						await foreach (var item in store.PrefetchImapFolderAsync (store.AccountId, key, inbox, DateTimeOffset.UtcNow, token)) {
							if (item.MembershipKey != members[start].Thread.MembershipKey || item.Section.Kind != ImapSectionKind.Original || !item.Section.IsComplete)
								throw new InvalidDataException ("Wrong or incomplete prefetched original.");
							if (++start == originals)
								return;
						}
						throw new InvalidDataException ("The prefetch pass ended early.");
					});
			}, TimeSpan.FromMinutes (15), allowRanges: true, workDirectory: TestContext.CurrentContext.TestDirectory);
		}

		/// <summary>
		/// Checks order, flag replay, foreground reads and partial body coverage on small caches.
		/// </summary>
		[Test, Explicit ("Checks comparison parity without estimating performance.")]
		public Task SmokeInboxWorkloads ()
		{
			return CompareInboxWorkloadsAsync (2000, 200, 2);
		}

		static Task CompareInboxWorkloadsAsync (int count, int originals, int repeats)
		{
			var server = new Server (count, objectId: false);

			return WithReplicaAsync (server, async (path, client, inbox, _, token) => {
				var legacy = Directory.CreateDirectory (Path.Combine (path, "schema1")).FullName;
				var replica = Directory.CreateDirectory (Path.Combine (path, "replica")).FullName;

				try {
					using var oldMeter = new WalMeter (legacy);
					var key = await SynchronizeAsync (legacy, oldMeter, client, count, token);
					using var cache = new OfflineImapAccount (legacy, AccountId, true);
					var ids = cache.GetCachedServerUids (key, Validity, token);

					await SynchronizeInboxExtrasAsync (oldMeter, cache, client, key, ids, token);

					using var newMeter = new WalMeter (replica, "replica.db");
					var store = new OfflineMailStore (replica, Guid.NewGuid ());

					newMeter.Start ();
					await store.SynchronizeImapFolderAsync (key, inbox, client.Capabilities, token);
					newMeter.Report ("Replica inventory including headers and previews");

					var queries = new InboxQueries (cache, store, key, oldMeter, newMeter, token, legacy, count, originals);

					var subjects = queries.Compare (MailSortField.Subject, repeats);
					queries.Compare (MailSortField.Importance, repeats);
					await queries.ReplayAsync (client, inbox, ids.Take (count / 100).ToArray (), subjects);

					var map = new MailboxPositions (legacy, key, Validity, count, (uint) count + 1);
					var recent = map.ReadSnapshot (0, originals, true) ?? throw new InvalidDataException ("Missing cached UIDs.");
					var rows = cache.CreateQuerySnapshot (key, Validity, recent).GetCachedPage (cache, 0, originals, token).Rows;
					var snapshot = store.CaptureImapResults ([key], MailSortField.Index, true, cancellationToken: token);
					var members = snapshot.ReadRows (0, originals, token);

					Assert.That (rows.Select (row => row.Summary.UniqueId.Id), Is.EqualTo (recent.Select (uid => uid.Id)));
					Assert.That (members.Select (row => row.Thread.UniqueId.Id), Is.EqualTo (recent.Select (uid => uid.Id)));
					await MeasureOriginalSyncAsync ("Schema 1", oldMeter, count, originals,
						i => cache.DownloadMessageAsync (client, rows[i].Summary.Key, token),
						offset => VisiblePage (cache, map, key, offset, token),
						i => {
							var member = cache.GetCachedMembership (rows[i].Summary.Key);
							using var stream = cache.OpenRetainedContent (rows[i].Summary.Key, token);
							using var message = MimeMessage.Load (stream, token);

							if (member?.Uid != recent[i].Id || message.MessageId != $"m{recent[i].Id}@example.test")
								throw new InvalidDataException ("Wrong cached original.");
						}, token);

					await inbox.OpenAsync (FolderAccess.ReadOnly, token);
					await MeasureOriginalSyncAsync ("Replica", newMeter, count, originals,
						i => DownloadOriginalAsync (store, inbox, members[i].Thread.MembershipKey, token),
						offset => CheckReplicaPage (snapshot, count, offset, token),
						i => OpenReplicaOriginal (store, key, members[i].Thread.MembershipKey, recent[i], token), token);

					oldMeter.Start ();
					using var indexer = new OfflineImapAccount.ContentIndexer ();

					indexer.Attach (cache);
					while (indexer.HasPendingWork)
						indexer.ProcessBatch (cache, token);
					oldMeter.Report ("Schema 1 index retained bodies");

					int indexed = 0, batch;

					newMeter.Start ();
					while ((batch = store.UpdateImapBodyIndex (32, token)) > 0)
						indexed += batch;
					newMeter.Report ("Replica index retained bodies");
					Assert.That (indexed, Is.EqualTo (originals));
					queries.Compare (MailSortField.Index, repeats);
				} finally {
					MailboxPositions.ReleasePool (legacy);
				}

				await ReportFootprintAsync (legacy, "account.db");
				await ReportFootprintAsync (replica, "replica.db");
			}, TimeSpan.FromHours (2), allowRanges: true, workDirectory: TestContext.CurrentContext.TestDirectory);
		}

		static async Task ReportFootprintAsync (string path, string database)
		{
			var files = new DirectoryInfo (path).EnumerateFiles ("*", SearchOption.AllDirectories).ToArray ();
			long main = files.Single (f => f.Name == database).Length;
			long total = files.Sum (f => f.Length);

			TestContext.Progress.WriteLine ($"Closed {database}: {main} bytes, other files {total - main}, total {total} bytes");
			await ReportIndexSizesAsync (path, database);
		}

		static async Task DownloadOriginalAsync (OfflineMailStore store, IMailFolder inbox, Guid member, CancellationToken token)
		{
			var part = await store.DownloadImapSectionAsync (store.AccountId, member, inbox, string.Empty, int.MaxValue, token);

			if (!part.IsComplete)
				throw new InvalidDataException ("Incomplete original.");
		}

		static void CheckReplicaPage (OfflineMailStore.ImapResultSnapshot snapshot, int count, int offset, CancellationToken token)
		{
			var page = snapshot.ReadRows (offset, PageSize, token);

			if (page.Count != PageSize || page.Any (row => row.Thread.UniqueId.Id != count - row.Thread.Position))
				throw new InvalidDataException ("Wrong visible page.");
		}

		static void OpenReplicaOriginal (OfflineMailStore store, Guid key, Guid member, UniqueId uid, CancellationToken token)
		{
			using var stream = new MemoryStream ();

			store.CopyImapOriginalTo (key, member, uid, stream, token);
			stream.Position = 0;
			using var message = MimeMessage.Load (stream, token);

			if (message.MessageId != $"m{uid.Id}@example.test")
				throw new InvalidDataException ("Wrong cached original.");
		}

		static async Task DownloadOriginalsAsync (int start, int end, Func<int, Task> download)
		{
			for (int i = start; i < end; i++)
				await download (i);
		}

		static async Task MeasureOriginalSyncAsync (string label, WalMeter meter, int count, int originals, Func<int, Task> download,
			Action<int> page, Action<int> open, CancellationToken token, Func<int, Task>? prefetch = null)
		{
			const int retained = 8;
			var pages = new List<double> ();
			var opens = new List<double> ();

			meter.Start ();
			await DownloadOriginalsAsync (0, retained, download);
			meter.Report ($"{label} retain {retained} originals");
			page (0);
			open (0);

			// Only the writer uses IMAP. Alternate independent cached reads as in the preview benchmark.
			meter.Start ();
			var sync = prefetch != null ? prefetch (retained) : DownloadOriginalsAsync (retained, originals, download);

			try {
				while (!sync.IsCompleted) {
					bool visible = pages.Count == opens.Count;
					int index = visible ? pages.Count * 7919 % (count / PageSize) * PageSize : opens.Count % retained;
					long start = Stopwatch.GetTimestamp ();

					(visible ? page : open) (index);
					(visible ? pages : opens).Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
					await Task.WhenAny (sync, Task.Delay (10, token));
				}
			} finally {
				await sync;
			}
			meter.Report ($"{label} sync {originals - retained} more originals with foreground reads");
			ReportLatency ($"{label} 50-row page during sync", pages);
			ReportLatency ($"{label} cached open + parse during sync", opens);
		}

		sealed class InboxQueries
		{
			readonly OfflineImapAccount cache;
			readonly OfflineMailStore store;
			readonly Guid key;
			readonly WalMeter oldMeter, newMeter;
			readonly CancellationToken token;
			readonly int originals;
			readonly Dictionary<Guid, uint> uids = new Dictionary<Guid, uint> ();

			/// <summary>
			/// Records schema 1's membership-to-UID mapping for untimed verification only.
			/// Flag edits and original downloads do not change this mailbox generation.
			/// </summary>
			internal InboxQueries (OfflineImapAccount cache, OfflineMailStore store, Guid key, WalMeter oldMeter, WalMeter newMeter,
				CancellationToken token, string legacy, int count, int originals)
			{
				this.cache = cache;
				this.store = store;
				this.key = key;
				this.oldMeter = oldMeter;
				this.newMeter = newMeter;
				this.token = token;
				this.originals = originals;

				using var db = new SqliteConnection (new SqliteConnectionStringBuilder {
					DataSource = Path.Combine (legacy, "account.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
				}.ToString ());
				using var cmd = db.CreateCommand ();

				db.Open ();
				cmd.CommandText = "SELECT key,uid FROM page_members WHERE folder=$folder";
				cmd.Parameters.AddWithValue ("$folder", key.ToString ("D"));
				using var reader = cmd.ExecuteReader ();

				while (reader.Read ())
					uids.Add (reader.GetGuid (0), (uint) reader.GetInt64 (1));
				Assert.That (uids.Count, Is.EqualTo (count));
			}

			/// <summary>
			/// Replays and reverses the same unread prefix on the shared peer, charging deferred
			/// index maintenance to the first subject sort after each change.
			/// </summary>
			internal async Task ReplayAsync (ImapClient client, IMailFolder inbox, UniqueId[] prefix, uint[] subjects)
			{
				var rows = cache.CreateQuerySnapshot (key, Validity, prefix).GetCachedPage (cache, 0, prefix.Length, token).Rows;
				var keys = rows.Select (row => row.Summary.Key).ToArray ();

				Assert.That (keys.Length, Is.EqualTo (prefix.Length));
				foreach (bool read in new[] { true, false }) {
					oldMeter.Start ();
					cache.QueueFlagDelta (keys, read ? StoreAction.Add : StoreAction.Remove, MessageFlags.Seen);
					await cache.ReplayFlagChangesAsync (client, token);
					oldMeter.Report ($"Schema 1 queue + replay {prefix.Length} Seen={read}");
					MeasureSchema1 (MailSortField.Subject, null, $"after Seen={read}", out var sorted);
					Assert.That (sorted.Select (id => uids[id]).SequenceEqual (subjects), Is.True);
					Assert.That (cache.HasJournalEntries, Is.False);
					Assert.That (keys.All (id => cache.GetCachedMembership (id)?.IsSeen == read), Is.True);
				}

				await inbox.OpenAsync (FolderAccess.ReadWrite, token);
				foreach (bool read in new[] { true, false }) {
					int offset = uids.Count - prefix.Length;
					var page = store.ReadImapPage ([key], offset, prefix.Length);
					var members = page.Messages.Select (item => item.Memberships.Single ().Key).ToArray ();

					Assert.That (ResultUids (page), Is.EqualTo (prefix.Reverse ().Select (id => id.Id)));
					newMeter.Start ();
					store.QueueImapFlagBatch (page, members, MessageFlags.Seen, read, token);
					var held = await store.ReplayImapEditsAsync (store.AccountId, key, inbox, client.Capabilities, token);
					newMeter.Report ($"Replica queue + replay {prefix.Length} Seen={read}");
					MeasureReplica (MailSortField.Subject, null, $"after Seen={read}", out var sorted);
					Assert.That (sorted.ReadMergeKeys (token).Select (item => item.Uid.Id).SequenceEqual (subjects), Is.True);
					Assert.That (held, Is.Null);
					var confirmed = store.ReadImapPage ([key], offset, prefix.Length);

					Assert.That (confirmed.Messages.All (item => item.Memberships.Single ().Flags.HasFlag (MessageFlags.Seen) == read), Is.True);
				}
			}

			/// <summary>
			/// Measures full ordered results through the first page. Alternates warm execution
			/// order, checking every result against the first pass outside the timed interval.
			/// </summary>
			/// <returns>The verified result UIDs in display order.</returns>
			internal uint[] Compare (MailSortField field, int repeats)
			{
				var plan = field == MailSortField.Index ? MailSearchPlan.Parse ($"body:\"Message {uids.Count / 100 - 1}\"", SearchSyntax.Gmail) : null;
				var label = plan == null ? field.ToString () : $"body ({originals} originals, {uids.Count - originals} unknown)";
				var oldSamples = new List<double> ();
				var newSamples = new List<double> ();

				MeasureSchema1 (field, plan, "first", out var keys);
				MeasureReplica (field, plan, "first", out var snapshot);
				var expected = keys.Select (id => uids[id]).ToArray ();

				if (plan != null) {
					Assert.That (expected, Is.EqualTo (Enumerable.Range (uids.Count - 100, 100).Reverse ().Select (id => (uint) id)));
					Assert.That (snapshot.Coverage?.Complete, Is.EqualTo (originals));
					Assert.That (snapshot.Coverage?.Missing, Is.EqualTo (uids.Count - originals));
				}
				Assert.That (snapshot.ReadMergeKeys (token).Select (item => item.Uid.Id), Is.EqualTo (expected));

				for (int i = 0; i < repeats; i++) {
					Guid[] warm;

					if (i % 2 == 0) {
						newSamples.Add (MeasureReplica (field, plan, null, out snapshot));
						oldSamples.Add (MeasureSchema1 (field, plan, null, out warm));
					} else {
						oldSamples.Add (MeasureSchema1 (field, plan, null, out warm));
						newSamples.Add (MeasureReplica (field, plan, null, out snapshot));
					}

					Assert.That (keys.SequenceEqual (warm), Is.True);
					Assert.That (snapshot.ReadMergeKeys (token).Select (item => item.Uid.Id).SequenceEqual (expected), Is.True);
				}
				ReportLatency ($"Schema 1 warm {label} + page", oldSamples);
				ReportLatency ($"Replica warm {label} + page", newSamples);
				return expected;
			}

			double MeasureSchema1 (MailSortField field, MailSearchPlan? plan, string? phase, out Guid[] keys)
			{
				bool descending = field != MailSortField.Subject;
				var order = descending ? SortOrder.Descending : SortOrder.Ascending;
				var column = descending ? OfflineImapSummaryOrder.Importance : OfflineImapSummaryOrder.Subject;
				int examined = 0, unknown = 0;

				oldMeter.Start ();
				long start = Stopwatch.GetTimestamp ();
				if (plan != null) {
					var query = plan.WithoutAttachments ?? throw new InvalidDataException ("Missing body predicate.");
					var result = cache.SearchIndex (key, query, cancellationToken: token);

					examined = result.Examined;
					unknown = result.UnknownCount;
					keys = result.Matches.OrderByDescending (id => cache.GetCachedMembership (id)!.Uid).ToArray ();
				} else if (!cache.TryGetCachedSummaryKeys (key, column, order, false, "DoodleMail.Importance.v1", MailImportance.Parse, out keys, token)) {
					throw new InvalidDataException ("Missing schema 1 order.");
				}

				var page = keys.Take (PageSize).Select (id => {
					var row = cache.GetCachedMembership (id);

					if (row?.Envelope == null || !Envelope.TryParse (row.Envelope, out var envelope) || envelope == null)
						throw new InvalidDataException ("Missing cached envelope.");
					return (row.Uid, envelope.MessageId);
				}).ToArray ();
				double elapsed = Stopwatch.GetElapsedTime (start).TotalMilliseconds;

				if (phase != null)
					oldMeter.Report ($"Schema 1 {phase} {(plan == null ? field.ToString () : "body")} + page");
				if (plan != null)
					Assert.That ((examined, unknown), Is.EqualTo ((uids.Count, uids.Count - originals)));
				Assert.That (keys.Length, Is.EqualTo (plan == null ? uids.Count : 100));
				Assert.That (page.Select (m => m.Uid), Is.EqualTo (keys.Take (PageSize).Select (id => uids[id])));
				Assert.That (page.All (m => m.MessageId == $"m{m.Uid}@example.test"), Is.True);
				return elapsed;
			}

			double MeasureReplica (MailSortField field, MailSearchPlan? plan, string? phase, out OfflineMailStore.ImapResultSnapshot snapshot)
			{
				newMeter.Start ();
				long start = Stopwatch.GetTimestamp ();
				snapshot = store.CaptureImapResults ([key], field, field != MailSortField.Subject, plan, token);
				var page = snapshot.ReadRows (0, PageSize, token);
				double elapsed = Stopwatch.GetElapsedTime (start).TotalMilliseconds;

				if (phase != null)
					newMeter.Report ($"Replica {phase} {(plan == null ? field.ToString () : "body")} + page");
				Assert.That (snapshot.IsComplete, Is.True);
				Assert.That (snapshot.Count, Is.EqualTo (plan == null ? uids.Count : 100));
				Assert.That (snapshot.Unconfirmed, Is.EqualTo (plan == null ? 0 : uids.Count - originals));
				Assert.That (page, Has.Count.EqualTo (PageSize));
				Assert.That (page.All (row => row.Thread.UniqueId.Validity == Validity && row.Envelope.MessageId == $"m{row.Thread.UniqueId.Id}@example.test"), Is.True);
				return elapsed;
			}
		}
	}
}
