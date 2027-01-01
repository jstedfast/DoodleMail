// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		[Flags]
		enum PartUse { Text = 1, Render = 2, Attachment = 4, Original = 8 }

		readonly record struct BodyCoverage (long Complete, long Partial, long Missing, long Unknown, long NoText, long Renderable,
			long Attachments, long Originals, long Bytes);

		static BodyCoverage TextCoverage (int count)
		{
			return new BodyCoverage (count / 10, count / 10, count * 6 / 10, count / 10, count / 10, count / 10, 0, 0, count / 10 * 9024L);
		}

		/// <summary>
		/// Measures deduplicated content coverage, window changes and eviction across 300,000 placements.
		/// </summary>
		/// <remarks>
		/// Both candidate layouts use the same prefix-only SQLite chunk store. The large fixture seeds
		/// deterministic text locally. The multipart case fetches real encoded IMAP ranges over loopback.
		/// </remarks>
		[Test, Explicit ("Measures offline MIME inventory and retention on 250,000 messages for #67.")]
		public Task CandidateContent ()
		{
			return CompareContentAsync (250000);
		}

		/// <summary>
		/// Exercises partial transfer, coverage, retention and shared-byte accounting on small stores.
		/// </summary>
		[Test, Explicit ("Checks the MIME inventory workload without estimating performance.")]
		public Task SmokeContent ()
		{
			return CompareContentAsync (2000);
		}

		static string AvailabilitySql (string filter)
		{
			return $"""
				SELECT owner,sum(coalesce(available,0)) AS bytes,
					max(role={(int) PartUse.Original} AND complete) AS original,
					count(*) FILTER(WHERE role & {(int) PartUse.Text}) AS texts,
					count(*) FILTER(WHERE role & {(int) PartUse.Text} AND complete) AS ready,
					max((role & {(int) PartUse.Text})<>0 AND available IS NOT NULL) AS started,
					min(complete) FILTER(WHERE role & {(int) PartUse.Render}) AS render,
					min(complete) FILTER(WHERE role & {(int) PartUse.Attachment}) AS files
				FROM parts {filter} GROUP BY owner
				""";
		}

		static void CreateInventory (SqliteConnection db, PayloadStore store = PayloadStore.Keyed)
		{
			using var cmd = db.CreateCommand ();
			string payload = store == PayloadStore.Pack ? "offset INTEGER NOT NULL, size INTEGER NOT NULL" : "data BLOB NOT NULL";
			string pack = store == PayloadStore.Pack ? "CREATE TABLE active_pack (generation INTEGER NOT NULL); INSERT INTO active_pack VALUES(0);" : string.Empty;
			string length = store == PayloadStore.Pack ? "new.size" : "length(new.data)";
			string tail = store == PayloadStore.RowId ? string.Empty : "WITHOUT ROWID";

			// Only transfer-encoded BODY sections and byte-exact RFC822 originals are stored.
			// NULL means no bytes verified; a successfully fetched empty part has available=0.
			cmd.CommandText = $"""
				CREATE TABLE parts (id INTEGER PRIMARY KEY, owner INTEGER NOT NULL REFERENCES gmail,
					section TEXT NOT NULL, role INTEGER NOT NULL, expected INTEGER NOT NULL CHECK(expected>=0),
					available INTEGER CHECK(available BETWEEN 0 AND expected),
					complete INTEGER AS (available IS NOT NULL AND available=expected),
					CHECK ((section='')=(role={(int) PartUse.Original})), UNIQUE(owner,section));
				CREATE TABLE chunks (part INTEGER NOT NULL REFERENCES parts, position INTEGER NOT NULL, {payload},
					PRIMARY KEY(part,position)) {tail};
				{pack}
				CREATE TRIGGER append_chunk BEFORE INSERT ON chunks BEGIN
					SELECT raise(ABORT,'Invalid IMAP section prefix') WHERE NOT EXISTS (
						SELECT 1 FROM parts WHERE id=new.part AND complete=0 AND coalesce(available,0)=new.position
						AND ({length}>0 OR (expected=0 AND {length}=0)) AND new.position+{length}<=expected);
				END;
				CREATE TRIGGER publish_chunk AFTER INSERT ON chunks BEGIN
					UPDATE parts SET available=new.position+{length} WHERE id=new.part;
				END;
				CREATE TABLE pins (owner INTEGER NOT NULL REFERENCES gmail, reason TEXT NOT NULL,
					PRIMARY KEY(owner,reason)) WITHOUT ROWID;
				CREATE TABLE policy (folder INTEGER PRIMARY KEY REFERENCES folders, since INTEGER, attachments INTEGER NOT NULL);
				INSERT INTO policy VALUES(0,0,0),(1,0,0);
				CREATE VIEW wanted AS SELECT t.owner,max(p.attachments) AS attachments
					FROM policy p JOIN targets t ON t.folder=p.folder JOIN messages m ON t.message=m.id
					WHERE m.ticks>=p.since GROUP BY t.owner;
				CREATE VIEW availability AS {AvailabilitySql (string.Empty)};
				""";
			cmd.ExecuteNonQuery ();
		}

		static void SeedSections (SqliteConnection db, WalMeter meter)
		{
			using var cmd = db.CreateCommand ();

			// Ten consecutive UIDs per cohort so each has the same proportion of Projects placements.
			// All inventoried rows have a single part: plain text or a standalone attachment.
			// The multipart sample is in the not-yet-inventoried cohort.
			cmd.CommandText = $"""
				INSERT INTO parts(owner,section,role,expected)
					SELECT t.owner,'1',CASE WHEN m.attached THEN {(int) PartUse.Attachment}
						ELSE {(int) (PartUse.Text | PartUse.Render)} END,8000
					FROM targets t JOIN messages m ON m.id=t.message
					WHERE t.folder=0 AND (t.uid-1)%100 NOT BETWEEN 20 AND 29 ORDER BY t.uid
				""";
			meter.Start ();
			cmd.ExecuteNonQuery ();
			meter.Report ("Inventory text sections");
		}

		static readonly byte[] CompleteText = Encoding.ASCII.GetBytes ("alpha".PadRight (7995) + "omega");
		static readonly byte[] PartialText = CompleteText[..1024];

		static void SeedText (SqliteConnection db, WalMeter meter)
		{
			using var cmd = db.CreateCommand ();

			SeedSections (db, meter);
			cmd.CommandText = """
				INSERT INTO chunks(part,position,data)
					SELECT p.id,0,CASE WHEN (t.uid-1)%100<10 THEN $full ELSE $prefix END
					FROM targets t JOIN parts p ON p.owner=t.owner
					WHERE t.folder=0 AND (t.uid-1)%100<20 ORDER BY t.uid
				""";
			cmd.Parameters.AddWithValue ("$full", CompleteText);
			cmd.Parameters.AddWithValue ("$prefix", PartialText);
			meter.Start ();
			cmd.ExecuteNonQuery ();
			meter.Report ("Store complete text and prefixes");
		}

		static BodyCoverage ReadCoverage (SqliteConnection db, bool projectsOnly)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"""
				WITH scope AS (SELECT DISTINCT owner FROM targets WHERE folder {(projectsOnly ? "=1" : "IN (0,1)")})
				SELECT count(*) FILTER(WHERE texts>0 AND (original OR ready=texts)),
					count(*) FILTER(WHERE NOT original AND ready<texts AND started),
					count(*) FILTER(WHERE NOT original AND ready<texts AND NOT started),
					count(*) FILTER(WHERE a.owner IS NULL),count(*) FILTER(WHERE texts=0),
					count(*) FILTER(WHERE render IS NOT NULL AND (original OR render)),
					count(*) FILTER(WHERE files IS NOT NULL AND (original OR files)),
					count(*) FILTER(WHERE original),coalesce(sum(bytes),0)
				FROM scope s LEFT JOIN availability a ON a.owner=s.owner
				""";
			return ReadCounts (cmd);
		}

		static BodyCoverage ReadCounts (SqliteCommand cmd)
		{
			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidDataException ("Missing body coverage.");

			return new BodyCoverage (reader.GetInt64 (0), reader.GetInt64 (1), reader.GetInt64 (2), reader.GetInt64 (3),
				reader.GetInt64 (4), reader.GetInt64 (5), reader.GetInt64 (6), reader.GetInt64 (7), reader.GetInt64 (8));
		}

		static void MeasureCoverage (SqliteConnection db, WalMeter meter, bool projectsOnly, BodyCoverage expected,
			int repeats = 5, string method = "aggregate", Func<SqliteConnection, bool, BodyCoverage>? read = null)
		{
			string scope = projectsOnly ? "Projects" : "Combined";
			var samples = new List<double> ();

			read ??= ReadCoverage;
			meter.Start ();
			var coverage = read (db, projectsOnly);
			meter.Report ($"{scope} {method} coverage: {coverage}");
			Assert.That (coverage, Is.EqualTo (expected));

			for (int i = 0; i < repeats; i++) {
				long start = Stopwatch.GetTimestamp ();
				var result = read (db, projectsOnly);

				samples.Add (Stopwatch.GetElapsedTime (start).TotalMilliseconds);
				Assert.That (result, Is.EqualTo (expected));
			}
			ReportLatency ($"{scope} {method} repeat coverage", samples);
		}

		// Deliberately restricted to the single-chunk ASCII body fixture, not a MIME search engine.
		static void CheckBodyEvidence (SqliteConnection db, string term, long hits, long unknown, BodyCoverage expected)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = $"""
				WITH scope AS (SELECT DISTINCT owner FROM targets WHERE folder IN (0,1)),
					found AS (SELECT DISTINCT p.owner FROM chunks c JOIN parts p ON p.id=c.part
						WHERE p.role & {(int) PartUse.Text} AND instr(c.data,cast($term AS BLOB))>0)
				SELECT count(found.owner),count(*) FILTER(WHERE found.owner IS NULL AND (a.owner IS NULL OR ready<texts))
				FROM scope LEFT JOIN availability a USING(owner) LEFT JOIN found USING(owner)
				""";
			cmd.Parameters.AddWithValue ("$term", term);
			using (var reader = cmd.ExecuteReader ()) {
				Assert.That (reader.Read (), Is.True);
				Assert.That ((reader.GetInt64 (0), reader.GetInt64 (1)), Is.EqualTo ((hits, unknown)));
			}
			Assert.That (ReadCoverage (db, false), Is.EqualTo (expected));
		}

		static void NarrowWindow (SqliteConnection db, long latest, int count, BodyCoverage expected)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "UPDATE policy SET since=$cutoff WHERE folder=0";
			cmd.Parameters.AddWithValue ("$cutoff", latest - TimeSpan.FromDays (7).Ticks);
			cmd.ExecuteNonQuery ();
			int older = Math.Max (0, count - 7 * 24 * 60 - 1);

			Assert.That (Scalar (db, "SELECT count(*) FROM wanted"), Is.EqualTo (count - older + older / 5));
			cmd.CommandText = """
				UPDATE policy SET since=NULL WHERE folder=0;
				INSERT INTO pins SELECT owner,CASE uid WHEN 1 THEN 'pending' WHEN 2 THEN 'reader'
					WHEN 3 THEN 'sole copy' ELSE 'conflict' END FROM targets WHERE folder=0 AND uid<=4;
				""";
			cmd.Parameters.Clear ();
			cmd.ExecuteNonQuery ();
			Assert.That (ReadCoverage (db, false), Is.EqualTo (expected));
		}

		static long EvictUnwanted (SqliteConnection db, long? part = null)
		{
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = $"""
				CREATE TEMP TABLE reclaim (part INTEGER PRIMARY KEY);
				INSERT INTO reclaim SELECT id FROM parts p WHERE available IS NOT NULL
					AND ($part IS NULL OR id=$part)
					AND NOT EXISTS (SELECT 1 FROM pins WHERE owner=p.owner)
					AND NOT EXISTS (SELECT 1 FROM wanted w WHERE w.owner=p.owner
						AND (w.attachments OR (p.role & {(int) PartUse.Attachment})=0));
				DELETE FROM chunks WHERE part IN reclaim;
				UPDATE parts SET available=NULL WHERE id IN reclaim;
				SELECT changes();
				""";
			cmd.Parameters.AddWithValue ("$part", (object?) part ?? DBNull.Value);
			long removed = (long) (cmd.ExecuteScalar () ?? throw new InvalidDataException ("No eviction count."));

			cmd.CommandText = "DROP TABLE reclaim";
			cmd.ExecuteNonQuery ();
			tx.Commit ();
			return removed;
		}

		static BodyCoverage MeasureEviction (SqliteConnection db, WalMeter meter, int count, BodyCoverage projects, bool packed = false)
		{
			Assert.That (Scalar (db, "SELECT count(*) FROM wanted"), Is.EqualTo (count / 5));
			long kept = projects.Complete + 4;
			var remaining = projects with {
				Complete = kept,
				Renderable = kept,
				Missing = count - kept - projects.Partial - count / 5,
				Unknown = count / 10,
				NoText = count / 10,
				Bytes = projects.Bytes + 4 * 8000
			};

			meter.Start ();
			long removed = EvictUnwanted (db);
			meter.Report ($"Evict {removed} unpinned sections");
			Assert.That (removed, Is.EqualTo (count / 5 - kept - projects.Partial));
			Assert.That (Scalar (db, packed ? "SELECT sum(size) FROM chunks" : "SELECT sum(length(data)) FROM chunks"), Is.EqualTo (remaining.Bytes));
			Assert.That (Scalar (db, "SELECT count(*) FROM pins JOIN parts USING(owner) WHERE complete"), Is.EqualTo (4));
			Assert.That (Scalar (db, "SELECT count(*) FROM members"), Is.EqualTo (count + count / 5));
			Assert.That (ReadCoverage (db, true), Is.EqualTo (projects));
			if (packed)
				Assert.That (ReadCoverage (db, false), Is.EqualTo (remaining));
			else
				CheckBodyEvidence (db, "alpha", kept + projects.Partial, remaining.Unknown + remaining.Missing, remaining);
			meter.Start ();
			long repeated = EvictUnwanted (db);
			meter.Report ("Repeat eviction");
			Assert.That (repeated, Is.Zero);
			return remaining;
		}

		static async Task CompareContentAsync (int count)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (1));
			var token = stop.Token;
			var multipart = new MultipartPeer ();
			var (rows, _) = await CaptureLabelsAsync (count, token, multipart);
			var directory = Directory.CreateTempSubdirectory ("doodlemail-content-");
			Guid[] folders = [Guid.NewGuid (), Guid.NewGuid (), Guid.NewGuid ()];
			var combined = TextCoverage (count);
			var projects = TextCoverage (count / 5);

			try {
				foreach (var layout in new[] { Layout.Selective, Layout.Split }) {
					var path = directory.CreateSubdirectory (layout.ToString ()).FullName;
					using var meter = new WalMeter (path);

					TestContext.Progress.WriteLine ($"{layout}: {count} messages, {rows.Length} memberships, WAL/FULL");
					using (var db = OpenCandidate (path)) {
						SeedLabelStore (db, layout, folders, meter, rows, count, token);
						CreateInventory (db);
						SeedText (db, meter);
						MeasureCoverage (db, meter, false, combined);
						MeasureCoverage (db, meter, true, projects);
						CheckBodyEvidence (db, "alpha", count / 5, count * 7 / 10, combined);
						CheckBodyEvidence (db, "omega", count / 10, count * 8 / 10, combined);
						NarrowWindow (db, rows[count - 1].Item.Row.Ticks, count, combined);
					}

					await ReportIndexSizesAsync (path);
					using (var db = OpenCandidate (path)) {
						Assert.That (ReadCoverage (db, false), Is.EqualTo (combined));
						MeasureEviction (db, meter, count, projects);
					}
					await ExerciseMultipartAsync (path, multipart, rows[MultipartPeer.Uid - 1].Item.Row, count, token);
				}
			} finally {
				directory.Delete (true);
			}
		}
	}
}
