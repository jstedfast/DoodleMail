// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		readonly record struct Membership (Guid Folder, Guid LocalKey);

		sealed class ReplicaSnapshot : IThreadSnapshot<Membership>
		{
			readonly OfflineMailStore.ImapThreadSnapshot snapshot;

			/// <summary>
			/// Adapts one borrowed replica snapshot to the shared archive and IMAP workload.
			/// </summary>
			internal ReplicaSnapshot (OfflineMailStore.ImapThreadSnapshot snapshot)
			{
				this.snapshot = snapshot;
			}

			/// <summary>
			/// Gets the number of captured positions, including missing UIDs.
			/// </summary>
			public int Count => snapshot.Count;

			/// <summary>
			/// Projects the captured membership metadata without consulting a full summary or MIME payload.
			/// </summary>
			public IEnumerable<ThreadRow<Membership>> Read (int start, int length, CancellationToken cancellationToken)
			{
				foreach (var row in snapshot.Read (start, length, cancellationToken)) {
					var status = ((row.Flags & MessageFlags.Seen) == 0 ? ConversationStatus.Unread : 0) |
						((row.Flags & MessageFlags.Flagged) != 0 ? ConversationStatus.Flagged : 0) |
						((row.Flags & MessageFlags.Answered) != 0 ? ConversationStatus.Answered : 0) |
						(row.HasAttachments ? ConversationStatus.Attached : 0);
					var key = new Membership (snapshot.FolderKey, row.MembershipKey);

					yield return new ThreadRow<Membership> (row.Position, key, row.UniqueId, status, row.MessageId, row.Subject,
						row.References?.ToArray (), row.InReplyTo, row.Received, row.ThreadId);
				}
			}
		}

		/// <summary>
		/// Checks cross-folder conversation membership and independent copy flags without OBJECTID.
		/// </summary>
		[Test]
		public Task ReplicaGroupsInboxCopyAndSentReply ()
		{
			return MeasureReplicaThreadsAsync (2000);
		}

		/// <summary>
		/// Measures the replica with the same order, grouping and expansion as the plain IMAP baseline.
		/// </summary>
		[Test, Explicit ("Measures the replica conversation workload for #67 on 250,000 messages.")]
		public Task CandidateReplicaThreads ()
		{
			return MeasureReplicaThreadsAsync (250000);
		}

		static Task MeasureReplicaThreadsAsync (int count)
		{
			var server = new Server (count, objectId: false);
			var inboxKey = Guid.NewGuid ();
			var projectsKey = Guid.NewGuid ();
			var sentKey = Guid.NewGuid ();

			return WithReplicaAsync (server, async (path, client, inbox, projects, token) => {
				var store = new OfflineMailStore (path, Guid.NewGuid ());
				var sent = await client.GetFolderAsync ("Sent", token);
				using var meter = new WalMeter (path, "replica.db");

				meter.Start ();
				await store.SynchronizeImapFolderAsync (inboxKey, inbox, client.Capabilities, token);
				await projects.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (projectsKey, projects, client.Capabilities, token);
				await sent.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (sentKey, sent, client.Capabilities, token);
				meter.Report ("Replica three-folder summary and MIME inventory");

				var timer = Stopwatch.StartNew ();
				using var incoming = store.OpenImapThreadSnapshot (inboxKey, cancellationToken: token);
				using var copies = store.OpenImapThreadSnapshot (projectsKey, cancellationToken: token);
				using var replies = store.OpenImapThreadSnapshot (sentKey, cancellationToken: token);

				timer.Stop ();
				TestContext.Progress.WriteLine ($"Capture replica UID orders: {timer.Elapsed.TotalMilliseconds:F2} ms");
				Assert.That (incoming.Count, Is.EqualTo (count));
				Assert.That (copies.Revision, Is.EqualTo (incoming.Revision));
				Assert.That (replies.Revision, Is.EqualTo (incoming.Revision));
				var result = ThreadSnapshotBenchmark.Measure<Membership> ("Replica thread fields",
					[new ReplicaSnapshot (incoming), new ReplicaSnapshot (copies), new ReplicaSnapshot (replies)], ConversationStatus.Unread, token);

				Assert.That (result.Rows[0].Key.LocalKey, Is.Not.EqualTo (result.Rows[^2].Key.LocalKey));
				Assert.That (result.Rows[0].ThreadId, Is.Null);
			}, TimeSpan.FromHours (1));
		}

		sealed class CachedSnapshot : IThreadSnapshot<Membership>
		{
			readonly OfflineImapAccount cache;
			readonly OfflineImapQuerySnapshot snapshot;

			/// <summary>
			/// Captures the same ordered UIDs as the projection, using MailKit's public cache API.
			/// </summary>
			internal CachedSnapshot (OfflineImapAccount cache, Guid folder, UniqueId[] uids)
			{
				this.cache = cache;
				snapshot = cache.CreateQuerySnapshot (folder, Validity, uids);
			}

			/// <summary>
			/// Gets the original result length for this folder generation.
			/// </summary>
			public int Count => snapshot.Count;

			/// <summary>
			/// Reads full cached summaries, retaining the original positions of surviving memberships.
			/// </summary>
			public IEnumerable<ThreadRow<Membership>> Read (int start, int length, CancellationToken token)
			{
				foreach (var row in snapshot.GetCachedPage (cache, start, length, token).Rows)
					yield return ThreadFields (snapshot.FolderKey, row.Summary, row.ResultIndex);
			}
		}

		sealed class ProjectedSnapshot : SqliteThreadSnapshot<Membership>
		{
			readonly Guid folder;

			/// <summary>
			/// Captures UIDs for one mailbox generation in the disposable projection.
			/// </summary>
			internal ProjectedSnapshot (SqliteTransaction transaction, Guid folder, uint validity, UniqueId[] uids)
				: base (transaction, folder, validity, uids.Select (uid => (long) uid.Id))
			{
				if (validity == 0 || uids.Any (uid => !uid.IsValid || uid.Validity != validity))
					throw new ArgumentException ("Expected UIDs from the captured mailbox generation.", nameof (uids));

				this.folder = folder;
			}

			/// <summary>
			/// Looks up only the captured generation's inputs, driven by page UIDs rather than a folder scan.
			/// </summary>
			protected override string Query => """
				SELECT page.key, t.membership, t.status, t.message_id, t.subject, t.refs, t.parent, t.ticks, t.thread
				FROM json_each($uids) AS page
				CROSS JOIN inputs t ON t.folder=$folder AND t.validity=$validity AND t.uid=page.value
				ORDER BY page.key
				""";

			/// <summary>
			/// Restores the membership key and threading evidence without parsing the cached envelope or MIME tree.
			/// </summary>
			protected override ThreadRow<Membership> Project (SqliteDataReader reader, int position, UniqueId uid)
			{
				var key = new Membership (folder, reader.GetGuid (1));

				return new ThreadRow<Membership> (position, key, uid, (ConversationStatus) reader.GetInt32 (2),
					reader.IsDBNull (3) ? null : reader.GetString (3), reader.IsDBNull (4) ? null : reader.GetString (4),
					reader.IsDBNull (5) ? null : DecodeChain (reader.GetString (5)), reader.IsDBNull (6) ? null : reader.GetString (6),
					reader.IsDBNull (7) ? null : new DateTimeOffset (reader.GetInt64 (7), TimeSpan.Zero), reader.IsDBNull (8) ? null : reader.GetString (8));
			}
		}

		/// <summary>
		/// Compares a narrow projection with cached summary reads on a 250,000-message plain IMAP Inbox.
		/// </summary>
		[Test, Explicit ("Creates a large disposable IMAP cache and thread projection for #69.")]
		public Task PlainThreads ()
		{
			return ThreadWorkloadAsync (250000, false);
		}

		/// <summary>
		/// Checks the same snapshot reads with and without server thread IDs on a small cache.
		/// </summary>
		[TestCase (false), TestCase (true), Explicit ("Checks the IMAP conversation benchmark without estimating performance.")]
		public Task SmokeThreads (bool objectId)
		{
			return ThreadWorkloadAsync (2000, objectId);
		}

		/// <summary>
		/// A missing UID leaves a hole, even when reused in another generation. A fallback parent does not
		/// turn unknown References into checked absence or override a known chain.
		/// </summary>
		[Test]
		public void ThreadPagePreservesPositionsAndReferenceCoverage ()
		{
			using var db = new SqliteConnection ("Data Source=:memory:");
			var folder = Guid.NewGuid ();
			var root = new ThreadRow<Membership> (0, new Membership (folder, Guid.NewGuid ()), new UniqueId (Validity, 5),
				ConversationStatus.None, "parent@example.test", "Subject", [], null, null, null);
			var reply = root with {
				Key = new Membership (folder, Guid.NewGuid ()),
				Uid = new UniqueId (Validity, 3),
				MessageId = "reply@example.test",
				InReplyTo = root.MessageId,
				Status = ConversationStatus.All
			};
			var unknown = reply with {
				Key = new Membership (folder, Guid.NewGuid ()),
				Uid = new UniqueId (Validity, 9),
				MessageId = "unknown@example.test",
				References = null
			};
			var child = reply with {
				Key = new Membership (folder, Guid.NewGuid ()),
				Uid = new UniqueId (Validity, 2),
				MessageId = "child@example.test",
				References = ["parent@example.test", "reply@example.test"]
			};
			UniqueId[] order = [root.Uid, unknown.Uid, new UniqueId (Validity, 4), reply.Uid, child.Uid];

			db.Open ();
			CreateProjection (db);
			WritePage (db, [root, reply, unknown, child, root with { Uid = new UniqueId (Validity + 1, 4) }]);
			using var transaction = db.BeginTransaction (deferred: true);
			var snapshot = new ProjectedSnapshot (transaction, folder, Validity, order);

			order[1] = child.Uid;
			var page = snapshot.Read (1, 4, default).ToArray ();

			Assert.That (page.Select (row => row.Position), Is.EqualTo (new[] { 1, 3, 4 }));
			Assert.That (page.Select (row => row.Key), Is.EqualTo (new[] { unknown.Key, reply.Key, child.Key }));
			Assert.That (page[0].References, Is.Null);
			Assert.That (page[1].References, Is.Empty);
			Assert.That (page[1].Status, Is.EqualTo (ConversationStatus.All));
			Assert.That (page[1].Summary (0).References, Is.EqualTo (new[] { root.MessageId }));
			Assert.That (page[2].Summary (0).References, Is.EqualTo (child.References));
			Assert.Throws<ArgumentException> (() => new ProjectedSnapshot (transaction, folder, Validity + 1, order));
			Assert.Throws<OperationCanceledException> (() => snapshot.Read (0, snapshot.Count, new CancellationToken (true)).ToArray ());
		}

		static ThreadRow<Membership> ThreadFields (Guid folder, OfflineImapMessageSummary row, int position)
		{
			if (row.Envelope == null || row.Flags == null || row.IsSeen == null || row.Body == null)
				throw new InvalidDataException ("Missing base summary in the IMAP thread benchmark.");

			var status = (row.IsSeen == false ? ConversationStatus.Unread : 0) |
				((row.Flags & MessageFlags.Flagged) != 0 ? ConversationStatus.Flagged : 0) |
				((row.Flags & MessageFlags.Answered) != 0 ? ConversationStatus.Answered : 0) |
				(VisibleAttachments.Names (row.Body).Any () ? ConversationStatus.Attached : 0);

			return new ThreadRow<Membership> (position, new Membership (folder, row.Key), row.UniqueId, status,
				row.Envelope.MessageId, row.Envelope.Subject, row.References?.ToArray (), row.Envelope.InReplyTo, row.InternalDate, row.ThreadId);
		}

		static void CreateProjection (SqliteConnection db)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				PRAGMA journal_mode=WAL;
				PRAGMA synchronous=FULL;
				CREATE TABLE inputs (folder TEXT NOT NULL, validity INTEGER NOT NULL, uid INTEGER NOT NULL,
					membership TEXT NOT NULL, status INTEGER NOT NULL, message_id TEXT, subject TEXT, refs TEXT,
					parent TEXT, ticks INTEGER, thread TEXT, PRIMARY KEY(folder,validity,uid)) WITHOUT ROWID;
				""";
			cmd.ExecuteNonQuery ();
		}

		static void WritePage (SqliteConnection db, IEnumerable<ThreadRow<Membership>> rows)
		{
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "INSERT INTO inputs VALUES ($folder,$validity,$uid,$key,$status,$mid,$subject,$refs,$parent,$ticks,$thread)";
			foreach (var name in new[] { "$folder", "$validity", "$uid", "$key", "$status", "$mid", "$subject", "$refs", "$parent", "$ticks", "$thread" })
				cmd.Parameters.AddWithValue (name, DBNull.Value);

			foreach (var row in rows) {
				cmd.Parameters["$folder"].Value = row.Key.Folder;
				cmd.Parameters["$validity"].Value = row.Uid.Validity;
				cmd.Parameters["$uid"].Value = row.Uid.Id;
				cmd.Parameters["$key"].Value = row.Key.LocalKey;
				cmd.Parameters["$status"].Value = (int) row.Status;
				cmd.Parameters["$mid"].Value = (object?) row.MessageId ?? DBNull.Value;
				cmd.Parameters["$subject"].Value = (object?) row.Subject ?? DBNull.Value;
				cmd.Parameters["$refs"].Value = row.References == null ? DBNull.Value : JsonSerializer.Serialize (row.References);
				cmd.Parameters["$parent"].Value = (object?) row.InReplyTo ?? DBNull.Value;
				cmd.Parameters["$ticks"].Value = (object?) row.Received?.UtcTicks ?? DBNull.Value;
				cmd.Parameters["$thread"].Value = (object?) row.ThreadId ?? DBNull.Value;
				cmd.ExecuteNonQuery ();
			}
			transaction.Commit ();
		}

		static async Task SeedThreadsAsync (string directory, string projection, int count, bool objectId, CancellationToken token)
		{
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var server = new Server (count, objectId);
			using var db = new SqliteConnection (projection);
			using var cache = new OfflineImapAccount (directory, AccountId, true);

			listener.Start ();
			var peer = server.ServeAsync (listener, token);
			try {
				using var client = new ImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await cache.DiscoverFoldersAsync (client, token);
				db.Open ();
				var build = Stopwatch.StartNew ();

				CreateProjection (db);
				build.Stop ();
				foreach (string name in new[] { "INBOX", "Projects", "Sent" }) {
					var folder = cache.GetFolders ().Single (f => f.FullName == name).Key;
					var ids = Enumerable.Range (1, name == "INBOX" ? count : 1).Select (id => new UniqueId (Validity, (uint) id));

					foreach (var batch in ids.Chunk (1024)) {
						var rows = await cache.RefreshUidPageAsync (client, folder, batch, token);

						if (rows.Count != batch.Length)
							throw new InvalidDataException ("Incomplete IMAP projection input.");

						// Charge extraction and durable writes separately from MailKit's own FETCH and cache update.
						build.Start ();
						WritePage (db, rows.Select ((row, index) => ThreadFields (folder, row, index)));
						build.Stop ();
					}
				}
				TestContext.Progress.WriteLine ($"Build IMAP projection from incoming pages: {build.Elapsed.TotalMilliseconds:F2} ms");
				await client.DisconnectAsync (true, token);
			} finally {
				await peer;
			}
		}

		static async Task ThreadWorkloadAsync (int count, bool objectId)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (1));
			var token = stop.Token;
			var directory = Directory.CreateTempSubdirectory ("doodlemail-thread-inputs-");
			var projection = new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory.FullName, "threads.db"), Pooling = false };

			try {
				await SeedThreadsAsync (directory.FullName, projection.ToString (), count, objectId, token);
				TestContext.Progress.WriteLine ($"{count} messages, OBJECTID={objectId}, threads.db={new FileInfo (projection.DataSource).Length} bytes");

				projection.Mode = SqliteOpenMode.ReadOnly;
				using var db = new SqliteConnection (projection.ToString ());
				using var cache = new OfflineImapAccount (directory.FullName, AccountId, true);

				db.Open ();
				using var transaction = db.BeginTransaction (deferred: true);
				var timer = Stopwatch.StartNew ();
				var folders = cache.GetFolders ();
				var full = new List<IThreadSnapshot<Membership>> ();
				var narrow = new List<IThreadSnapshot<Membership>> ();

				foreach (string name in new[] { "INBOX", "Projects", "Sent" }) {
					var folder = folders.Single (f => f.FullName == name).Key;
					var ids = cache.GetCachedServerUids (folder, Validity, token).ToArray ();

					full.Add (new CachedSnapshot (cache, folder, ids));
					narrow.Add (new ProjectedSnapshot (transaction, folder, Validity, ids));
				}
				timer.Stop ();
				TestContext.Progress.WriteLine ($"Capture both IMAP snapshot orders: {timer.Elapsed.TotalMilliseconds:F2} ms");
				Assert.That (full.Select (s => s.Count), Is.EqualTo (new[] { count, 1, 1 }));

				foreach (bool fullFirst in new[] { true, false }) {
					var first = ThreadSnapshotBenchmark.Measure (fullFirst ? "Full summaries" : "Thread fields",
						fullFirst ? full : narrow, ConversationStatus.Unread, token);
					var second = ThreadSnapshotBenchmark.Measure (fullFirst ? "Thread fields" : "Full summaries",
						fullFirst ? narrow : full, ConversationStatus.Unread, token);

					Assert.That (first.Layout.Nodes.SequenceEqual (second.Layout.Nodes), Is.True);
					Assert.That (first.Layout.FlatNodes.SequenceEqual (second.Layout.FlatNodes), Is.True);
					Assert.That (first.Rows[0].ThreadId, Is.EqualTo (objectId ? "t1" : null));
					Assert.That (first.Rows[0].Key.LocalKey, Is.Not.EqualTo (first.Rows[^2].Key.LocalKey));
					for (int i = 0; i < first.Rows.Length; i++) {
						var a = first.Rows[i];
						var b = second.Rows[i];

						if (a.Uid.Validity != b.Uid.Validity || a with { References = b.References } != b || !a.References!.SequenceEqual (b.References!))
							Assert.Fail ($"Thread fields differ at position {i}.");
					}
				}
			} finally {
				directory.Delete (true);
			}
		}
	}
}
