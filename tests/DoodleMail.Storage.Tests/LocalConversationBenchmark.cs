// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using DoodleMail.Desktop;
using DoodleMail.Storage;
using MailKit;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Utils;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	/// <summary>
	/// Measures local conversation reads and grouping separately on a disposable archive index.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class LocalConversationBenchmark
	{
		readonly record struct Member (long Folder, long Uid, Guid EmailId, ConversationStatus Status);

		sealed class ArchiveSnapshot : SqliteThreadSnapshot<(long Folder, long Uid, Guid EmailId)>
		{
			readonly long folder;

			/// <summary>
			/// Binds the ordered archive result to its original mailbox generation.
			/// </summary>
			internal ArchiveSnapshot (SqliteTransaction transaction, LocalFolder folder, long[] uids)
				: base (transaction, folder.Id, folder.UidValidity, uids)
			{
				this.folder = folder.Id;
			}

			/// <summary>
			/// Looks up only thread fields in the captured archive mailbox generation, driven by page UIDs.
			/// </summary>
			protected override string Query => """
				SELECT page.key, e.id, e.subject, e.message_id, e.thread_refs, e.in_reply_to_headers,
					e.internal_ticks, m.unread, m.flagged, m.answered, e.has_attachments
				FROM json_each($uids) AS page
				CROSS JOIN memberships m ON m.mailbox=$folder AND m.uid=page.value
				JOIN mailboxes f ON f.id=m.mailbox AND f.uid_validity=$validity
				JOIN emails e ON e.id=m.email ORDER BY page.key
				""";

			/// <summary>
			/// Keeps the archive email ID separate from the folder and UID used for actions.
			/// </summary>
			protected override ThreadRow<(long Folder, long Uid, Guid EmailId)> Project (SqliteDataReader reader, int position, UniqueId uid)
			{
				var key = (folder, (long) uid.Id, Guid.ParseExact (reader.GetString (1), "N"));
				var subject = reader.GetString (2);
				var references = reader.IsDBNull (4) ? [] : DecodeChain (reader.GetString (4));
				var parent = reader.IsDBNull (5) ? null : MimeUtils.EnumerateReferences (reader.GetString (5)).FirstOrDefault ();
				var status = Status (reader.GetBoolean (7), reader.GetBoolean (8), reader.GetBoolean (9), !reader.IsDBNull (10) && reader.GetBoolean (10));

				return new ThreadRow<(long, long, Guid)> (position, key, uid, status, reader.IsDBNull (3) ? null : reader.GetString (3),
					subject == "(no subject)" ? null : subject, references, parent, new DateTimeOffset (reader.GetInt64 (6), TimeSpan.Zero), null);
			}
		}

		/// <summary>
		/// Compares full archive rows and a thread-only projection on the same 250,000-message Inbox.
		/// </summary>
		[Test, Explicit ("Builds a large synthetic local archive index for #69.")]
		public void LocalInbox ()
		{
			Run (250000);
		}

		/// <summary>
		/// Checks the local workload and its membership and ordering assertions on a small index.
		/// </summary>
		[Test, Explicit ("Checks the local conversation benchmark without estimating performance.")]
		public void Smoke ()
		{
			Run (2000);
		}

		static void Run (int count)
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-threads-");

			try {
				using var store = new LocalStore (directory.FullName);
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var projects = store.CreateFolder ("Projects");
				var sent = store.GetFolder (LocalMailbox.Sent);
				var database = new SqliteConnectionStringBuilder {
					DataSource = Path.Combine (directory.FullName, "archive.db"),
					ForeignKeys = true,
					Pooling = false
				};

				store.Connect ("localhost");
				Seed (database.ToString (), inbox, projects, sent, count);
				Directory.Move (Path.Combine (directory.FullName, "messages"), Path.Combine (directory.FullName, "offline"));
				database.Mode = SqliteOpenMode.ReadOnly;

				TestContext.Progress.WriteLine ($"{count} messages, {RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}, " +
					$"SQLite {SQLitePCL.raw.sqlite3_libversion ().utf8_to_string ()}, archive.db={new FileInfo (database.DataSource).Length} bytes");

				var layout = MeasureDisplay (inbox, count);
				var plan = MailSearchPlan.Parse ("thread:(is:starred)", SearchSyntax.Gmail);
				var timer = Stopwatch.StartNew ();
				var matches = inbox.Query (plan, MailSortField.Index, false, FolderFilter.All, default);

				Report (timer, "Single-folder thread search including predicates");
				Assert.That (matches, Is.EqualTo (new long[] { 1, 2, 3, 4 }));

				LocalFolder[] folders = [inbox, projects, sent];
				string projection = database.ToString ();
				List<Member> expected = [];

				// Reverse the order on the second pair so one reader is not always first.
				foreach (bool fullFirst in new[] { true, false }) {
					var first = MeasureAccount (folders, layout, fullFirst ? null : projection);
					var second = MeasureAccount (folders, layout, fullFirst ? projection : null);

					Assert.That (first.SequenceEqual (second), Is.True, "Membership identities and collapsed indicators must agree.");
					expected = fullFirst ? first : second;
				}

				MeasureSnapshot (projection, folders, layout, expected);
			} finally {
				directory.Delete (true);
			}
		}

		static void MeasureSnapshot (string connectionString, LocalFolder[] folders, ConversationLayout expected, List<Member> members)
		{
			using var db = new SqliteConnection (connectionString);

			db.Open ();
			using var transaction = db.BeginTransaction (deferred: true);
			var timer = Stopwatch.StartNew ();
			var snapshots = folders.Select (folder => new ArchiveSnapshot (transaction, folder,
				folder.Query (string.Empty, MailSortField.Index, false, default))).ToArray ();

			Report (timer, "Capture archive snapshot orders");
			var result = ThreadSnapshotBenchmark.Measure<(long Folder, long Uid, Guid EmailId)> ("Archive snapshot", snapshots, ConversationStatus.All, default);

			Assert.That (result.Rows.Select (r => new Member (r.Key.Folder, r.Key.Uid, r.Key.EmailId, r.Status)).SequenceEqual (members), Is.True);
			Assert.That (result.Rows[^1].InReplyTo, Is.EqualTo ("m1@example.test"));
			Assert.That (result.Layout.Nodes.SequenceEqual (expected.Nodes), Is.True);
			Assert.That (result.Layout.FlatNodes.SequenceEqual (expected.FlatNodes), Is.True);
		}

		static void Seed (string connectionString, LocalFolder inbox, LocalFolder projects, LocalFolder sent, int count)
		{
			var start = new DateTimeOffset (2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
			using var root = new MimeMessage {
				MessageId = "m1@example.test",
				Subject = "Project 1 update 1",
				Body = new TextPart ("plain") { Text = "Root" }
			};
			using var reply = new MimeMessage {
				MessageId = "reply@example.test",
				InReplyTo = root.MessageId,
				Subject = "Re: Project 1 update 1",
				Body = new TextPart ("plain") { Text = "Reply" }
			};

			inbox.Append (root, MessageFlags.None, start.AddMinutes (1));
			projects.SetUnread (inbox.CopyTo (1, projects), false);
			sent.Append (reply, MessageFlags.Seen, start.AddMinutes (5));

			// Only the root and Sent reply need real MIME files. Bulk-load the remaining index
			// rows outside the timings, with four messages per thread as in the IMAP corpus.
			using var db = new SqliteConnection (connectionString);
			using var cmd = db.CreateCommand ();

			db.Open ();
			db.CreateCollation ("BIRCH_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
			using var transaction = db.BeginTransaction ();

			cmd.Transaction = transaction;
			cmd.CommandText = """
				CREATE TEMP TABLE seed (uid INTEGER PRIMARY KEY, id TEXT NOT NULL);
				WITH RECURSIVE ids(n) AS (VALUES(2) UNION ALL SELECT n+1 FROM ids WHERE n<$count)
				INSERT INTO seed SELECT n,printf('%012x%020x',$epoch+n*60000,n) FROM ids;
				INSERT INTO emails (id,subject,sender,message_id,thread_refs,internal_ticks,has_attachments,size,to_headers,cc_headers,list_id_headers)
				SELECT id,CASE WHEN uid%100=0 THEN 'Invoice '||uid ELSE printf('Project %d update %d',uid%97,(uid-1)/4+1) END,
					printf('Author %d <user%d@example.test>',uid%701,uid%701),printf('m%d@example.test',uid),
					CASE WHEN uid%4!=1 THEN json_array(printf('m%d@example.test',uid-(uid-1)%4)) END,
					$ticks+uid*600000000,uid%20=4,8192,'Reader <reader@example.test>','',
					CASE WHEN uid%20=0 THEN 'Updates <updates.example.test>' ELSE '' END FROM seed;
				INSERT INTO memberships (mailbox,uid,email,unread,flagged,answered,recipients)
				SELECT $inbox,uid,id,uid%3=0,uid=2,uid%13=3,'Reader <reader@example.test>' FROM seed;
				UPDATE mailboxes SET next_uid=$count+1 WHERE id=$inbox;
				""";
			cmd.Parameters.AddWithValue ("$count", count);
			cmd.Parameters.AddWithValue ("$inbox", inbox.Id);
			cmd.Parameters.AddWithValue ("$epoch", start.ToUnixTimeMilliseconds ());
			cmd.Parameters.AddWithValue ("$ticks", start.UtcTicks);
			cmd.ExecuteNonQuery ();
			transaction.Commit ();
		}

		static void Report (Stopwatch timer, string label)
		{
			timer.Stop ();
			TestContext.Progress.WriteLine ($"{label}: {timer.Elapsed.TotalMilliseconds:F2} ms");
		}

		static ConversationLayout MeasureDisplay (LocalFolder inbox, int count)
		{
			var timer = Stopwatch.StartNew ();
			var ids = inbox.Query (string.Empty, MailSortField.Index, false, default);
			Report (timer, "Capture ordered Inbox UIDs");
			Assert.That (ids, Has.Length.EqualTo (count));

			var summaries = new List<MessageSummary> (count);

			timer.Restart ();
			foreach (var batch in ids.Chunk (200)) {
				var rows = inbox.ReadRows (batch).ToDictionary (row => row.Uid);

				foreach (var uid in batch)
					summaries.Add (ConversationLayout.Summary (rows[uid], summaries.Count));

				if (summaries.Count == 200) {
					var prefix = ConversationLayout.Build (summaries, summaries.Count, default, newestFirst: true);
					var visible = prefix.Visible (prefix.UpdatedFolds (null, [], true));

					Report (timer, "First 50 folded roots from 200 display rows");
					Assert.That (visible, Has.Length.EqualTo (50));
					timer.Restart ();
				}
			}
			Report (timer, "Read and project remaining display rows in UID batches");

			timer.Restart ();
			var layout = ConversationLayout.Build (summaries, count, default, newestFirst: true);
			Report (timer, "Build complete Inbox layout");
			Assert.That (layout.FlatNodes.Take (4).Select (node => node.Position), Is.EqualTo (new[] { 0, 3, 2, 1 }));
			Assert.That (layout.Nodes.Count (node => node.Depth == 0), Is.EqualTo (count / 4));
			return layout;
		}

		static List<Member> MeasureAccount (LocalFolder[] folders, ConversationLayout expected, string? connectionString)
		{
			string label = connectionString == null ? "Full rows" : "Thread fields";
			var members = new List<Member> (expected.Nodes.Length + 2);
			var summaries = new List<List<MessageSummary>> ();
			var timer = Stopwatch.StartNew ();

			foreach (var folder in folders) {
				var rows = new List<MessageSummary> ();

				if (connectionString == null) {
					foreach (var row in folder.QueryConversation ([], null, default).Rows) {
						var status = Status (row.Unread, row.Flagged, row.Answered, row.HasAttachments);

						rows.Add (ConversationLayout.Summary (row, members.Count));
						members.Add (new Member (folder.Id, row.Uid, row.EmailId, status));
					}
				} else {
					ReadThreadFields (connectionString, folder.Id, members, rows);
				}

				summaries.Add (rows);
			}
			Report (timer, $"{label}: read and project Inbox, Projects and Sent");
			Assert.That (members, Has.Count.EqualTo (expected.Nodes.Length + 2));

			timer.Restart ();
			var keys = members.Select (member => (member.Folder, member.Uid)).ToArray ();
			var threads = ConversationLayout.AccountThreads (summaries, default);
			var index = new MailThreadIndex<(long Folder, long Uid)> (keys, threads, default);
			Report (timer, $"{label}: build account index");
			timer.Restart ();
			var hits = index.Expand ([(folders[2].Id, 1L)], default);
			Report (timer, $"{label}: expand Sent reply");

			Assert.That (hits, Is.EquivalentTo (new[] { (folders[0].Id, 1L), (folders[0].Id, 2L), (folders[0].Id, 3L),
				(folders[0].Id, 4L), (folders[1].Id, 1L), (folders[2].Id, 1L) }));
			Assert.That (members[0].EmailId, Is.EqualTo (members[^2].EmailId));
			Assert.That (members[0].Status, Is.EqualTo (ConversationStatus.Unread));
			Assert.That (members[^2].Status, Is.EqualTo (ConversationStatus.None));

			var layout = ConversationLayout.Build (summaries[0], expected.Nodes.Length, default, newestFirst: true);
			Assert.That (layout.Nodes.SequenceEqual (expected.Nodes), Is.True);
			Assert.That (layout.FlatNodes.SequenceEqual (expected.FlatNodes), Is.True);
			return members;
		}

		static ConversationStatus Status (bool unread, bool flagged, bool answered, bool attached)
		{
			return (unread ? ConversationStatus.Unread : 0) | (flagged ? ConversationStatus.Flagged : 0) |
				(answered ? ConversationStatus.Answered : 0) | (attached ? ConversationStatus.Attached : 0);
		}

		static void ReadThreadFields (string connectionString, long folder, List<Member> members, List<MessageSummary> summaries)
		{
			using var db = new SqliteConnection (connectionString);
			using var cmd = db.CreateCommand ();

			db.Open ();
			// Extend LocalStore.ReadThreads with the identity, date and indicators needed for display.
			cmd.CommandText = """
				SELECT uid,subject,message_id,thread_refs,id,internal_ticks,unread,flagged,answered,has_attachments
				FROM memberships JOIN emails ON email=id WHERE mailbox=$folder ORDER BY uid
				""";
			cmd.Parameters.AddWithValue ("$folder", folder);

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				var subject = reader.GetString (1);
				var references = new MessageIdList ();
				var status = Status (reader.GetBoolean (6), reader.GetBoolean (7), reader.GetBoolean (8), !reader.IsDBNull (9) && reader.GetBoolean (9));

				if (!reader.IsDBNull (3))
					references.AddRange (JsonSerializer.Deserialize<string[]> (reader.GetString (3)) ?? throw new InvalidDataException ("Invalid thread references."));

				summaries.Add (new MessageSummary (members.Count) {
					Envelope = new Envelope { MessageId = reader.IsDBNull (2) ? null : reader.GetString (2), Subject = subject == "(no subject)" ? null : subject },
					InternalDate = new DateTimeOffset (reader.GetInt64 (5), TimeSpan.Zero),
					References = references
				});
				members.Add (new Member (folder, reader.GetInt64 (0), Guid.ParseExact (reader.GetString (4), "N"), status));
			}
		}
	}
}
