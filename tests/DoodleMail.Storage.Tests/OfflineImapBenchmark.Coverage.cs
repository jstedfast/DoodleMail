// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		// Fixed scopes for this experiment: the union of Inbox and Projects, and Projects alone.
		// Filter inside both aggregates when refreshing one owner, not after materializing the views.
		static string CoverageFactsSql (string? owner = null)
		{
			string parts = owner == null ? string.Empty : $"WHERE owner={owner}";
			string members = owner == null ? string.Empty : $"AND d.owner={owner}";

			return $"""
				SELECT s.owner,s.projects,
					CASE WHEN a.owner IS NULL THEN 3 WHEN texts=0 THEN 4
						WHEN original OR ready=texts THEN 0 WHEN started THEN 1 ELSE 2 END,
					render IS NOT NULL AND (original OR render),files IS NOT NULL AND (original OR files),
					coalesce(original,0),coalesce(bytes,0)
				FROM (SELECT d.owner,max(m.folder=1) AS projects FROM documents d
					JOIN members m ON m.message=d.message WHERE m.folder IN (0,1) {members} GROUP BY d.owner) s
				LEFT JOIN ({AvailabilitySql (parts)}) a ON a.owner=s.owner
				""";
		}

		static string RefreshFactsSql (string name, string change, string owner)
		{
			return $"""
				CREATE TRIGGER {name} AFTER {change} BEGIN
					DELETE FROM facts WHERE owner={owner};
					INSERT INTO facts {CoverageFactsSql (owner)};
				END;
				""";
		}

		static string AdjustTotalsSql (string change, string row, string sign)
		{
			return $"""
				CREATE TRIGGER count_{row} AFTER {change} ON facts BEGIN
					UPDATE totals SET complete=complete{sign}({row}.state=0),partial=partial{sign}({row}.state=1),
						missing=missing{sign}({row}.state=2),unknown=unknown{sign}({row}.state=3),
						no_text=no_text{sign}({row}.state=4),render=render{sign}{row}.render,
						files=files{sign}{row}.files,original=original{sign}{row}.original,bytes=bytes{sign}{row}.bytes
					WHERE scope=0 OR {row}.projects;
				END;
				""";
		}

		static void BuildCoverage (SqliteConnection db, WalMeter meter)
		{
			using var cmd = db.CreateCommand ();

			// Section and placement identities are immutable here. Rebinding is a delete and insert.
			cmd.CommandText = $"""
				CREATE TABLE facts (owner INTEGER PRIMARY KEY, projects INTEGER NOT NULL, state INTEGER NOT NULL,
					render INTEGER NOT NULL,files INTEGER NOT NULL,original INTEGER NOT NULL,bytes INTEGER NOT NULL);
				CREATE TABLE totals (scope INTEGER PRIMARY KEY,complete INTEGER,partial INTEGER,missing INTEGER,
					unknown INTEGER,no_text INTEGER,render INTEGER,files INTEGER,original INTEGER,bytes INTEGER);
				INSERT INTO totals VALUES(0,0,0,0,0,0,0,0,0,0),(1,0,0,0,0,0,0,0,0,0);
				{AdjustTotalsSql ("INSERT", "new", "+")}
				{AdjustTotalsSql ("DELETE", "old", "-")}
				INSERT INTO facts {CoverageFactsSql ()};
				{RefreshFactsSql ("add_section", "INSERT ON parts", "new.owner")}
				{RefreshFactsSql ("drop_section", "DELETE ON parts", "old.owner")}
				{RefreshFactsSql ("publish_bytes", "UPDATE OF available ON parts", "new.owner")}
				{RefreshFactsSql ("link_owner", "INSERT ON documents", "new.owner")}
				{RefreshFactsSql ("unlink_owner", "DELETE ON documents", "old.owner")}
				{RefreshFactsSql ("add_member", "INSERT ON members", "(SELECT owner FROM documents WHERE message=new.message)")}
				{RefreshFactsSql ("drop_member", "DELETE ON members", "(SELECT owner FROM documents WHERE message=old.message)")}
				""";
			meter.Start ();
			using var tx = db.BeginTransaction ();

			cmd.Transaction = tx;
			cmd.ExecuteNonQuery ();
			tx.Commit ();
			meter.Report ("Build owner facts and two scope totals");
		}

		static BodyCoverage ScanFacts (SqliteConnection db, bool projectsOnly)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT count(*) FILTER(WHERE state=0),count(*) FILTER(WHERE state=1),count(*) FILTER(WHERE state=2),
					count(*) FILTER(WHERE state=3),count(*) FILTER(WHERE state=4),coalesce(sum(render),0),
					coalesce(sum(files),0),coalesce(sum(original),0),coalesce(sum(bytes),0)
				FROM facts WHERE projects >= $scope
				""";
			cmd.Parameters.AddWithValue ("$scope", projectsOnly);
			return ReadCounts (cmd);
		}

		static BodyCoverage ReadTotals (SqliteConnection db, bool projectsOnly)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT complete,partial,missing,unknown,no_text,render,files,original,bytes FROM totals WHERE scope=$scope";
			cmd.Parameters.AddWithValue ("$scope", projectsOnly);
			return ReadCounts (cmd);
		}

		static void CheckTotals (SqliteConnection db, BodyCoverage? combined = null, BodyCoverage? projects = null)
		{
			foreach (bool projectsOnly in new[] { false, true }) {
				var expected = (projectsOnly ? projects : combined) ?? ReadCoverage (db, projectsOnly);

				Assert.That (ScanFacts (db, projectsOnly), Is.EqualTo (expected));
				Assert.That (ReadTotals (db, projectsOnly), Is.EqualTo (expected));
			}
		}

		static void MeasureScopeChanges (SqliteConnection db, WalMeter meter, LabelInput[] rows, int count, bool projected)
		{
			int size = Math.Min (count / 10, 2500);
			var removed = new LabelTarget[size];
			var added = new LabelInput[size];

			for (int i = 0; i < size; i++) {
				var project = rows[count + i];
				var row = project.Item.Row;
				var inbox = rows[5 * (i + 1) - 1].Item.Row;

				removed[i] = new LabelTarget (inbox.LogicalId, row.Key, 1, Validity + 1, row.Uid, row.Flags);
				row = row with { Key = Guid.NewGuid (), Uid = (uint) (count / 5 + i + 1) };
				added[i] = project with { Item = project.Item with { Row = row } };
			}

			meter.Start ();
			RemoveProjects (db, Layout.Split, removed);
			meter.Report ($"Remove {size} Projects placements");
			var combined = ReadCoverage (db, false);
			var reduced = ReadCoverage (db, true);

			Assert.That (combined, Is.EqualTo (TextCoverage (count)));
			Assert.That (reduced, Is.EqualTo (TextCoverage (count / 5 - size)));
			if (projected)
				CheckTotals (db, combined, reduced);

			meter.Start ();
			InsertLabels (db, Layout.Split, new ArraySegment<LabelInput> (added));
			meter.Report ($"Restore {size} Projects placements with new UIDs");
			var restored = ReadCoverage (db, true);

			Assert.That (restored, Is.EqualTo (TextCoverage (count / 5)));
			if (projected)
				CheckTotals (db, combined, restored);
		}
	}
}
