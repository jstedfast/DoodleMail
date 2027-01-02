// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		static async Task ReportIndexSizesAsync (string directory, string database = "account.db")
		{
			var sizes = await ReadDbStatAsync (directory, "SELECT name, pgsize FROM dbstat WHERE aggregate=1 ORDER BY pgsize DESC", database);

			if (sizes != null)
				TestContext.Progress.WriteLine ($"Final {database} B-tree sizes (bytes):\n{sizes}");
		}

		static async Task<string?> ReadDbStatAsync (string directory, string sql, string database = "account.db")
		{
			// The bundled SQLite does not ship dbstat. Inspect the closed database only.
			var sqlite = Environment.GetEnvironmentVariable ("DOODLEMAIL_BENCHMARK_SQLITE");

			if (string.IsNullOrEmpty (sqlite))
				return null;

			var info = new ProcessStartInfo (sqlite) {
				UseShellExecute = false,
				RedirectStandardOutput = true,
				ArgumentList = { "-batch", "-readonly", Path.Combine (directory, database), sql }
			};
			using var process = Process.Start (info) ?? throw new InvalidOperationException ("Could not run sqlite3.");
			string result = await process.StandardOutput.ReadToEndAsync ();

			await process.WaitForExitAsync ();
			if (process.ExitCode != 0 || string.IsNullOrWhiteSpace (result))
				throw new InvalidOperationException ("The requested sqlite3 must support dbstat.");

			return result;
		}

		// One committed transaction since a clean reopen, with the sole connection still open.
		// Frame page numbers identify writes even if an index's final contents are unchanged.
		static HashSet<int> WrittenPages (SqliteConnection db)
		{
			var pages = new HashSet<int> ();
			long frameSize = Scalar (db, "PRAGMA page_size") + 24;
			using var wal = new FileStream (db.DataSource + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			Span<byte> number = stackalloc byte[4];

			if (wal.Length == 0)
				return pages;
			if (wal.Length < 32 || (wal.Length - 32) % frameSize != 0)
				throw new InvalidDataException ("Incomplete SQLite WAL in the index maintenance benchmark.");

			for (long offset = 32; offset < wal.Length; offset += frameSize) {
				wal.Position = offset;
				wal.ReadExactly (number);
				pages.Add (BinaryPrimitives.ReadInt32BigEndian (number));
			}
			return pages;
		}

		// File length misses writes after WAL reuse. Count SQLite pager writes instead,
		// including short-lived search writers, without replacing the auto-checkpoint hook.
		sealed class WalMeter : IDisposable
		{
			const int CacheWrite = 9; // SQLITE_DBSTATUS_CACHE_WRITE
			const int CacheMiss = 8; // SQLITE_DBSTATUS_CACHE_MISS
			const int TraceClose = 8; // SQLITE_TRACE_CLOSE
			readonly HashSet<nint> connections = new HashSet<nint> ();
			readonly string path;
			readonly Extension opened;
			readonly Trace closed;
			readonly Stopwatch timer = new Stopwatch ();
			long startPages;
			long closedPages;
			int error;

			[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
			delegate int Extension (nint db, nint message, nint api);

			[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
			delegate int Trace (uint code, nint context, nint db, nint data);

			[DllImport ("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
			static extern int sqlite3_auto_extension (Extension callback);

			[DllImport ("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
			static extern int sqlite3_cancel_auto_extension (Extension callback);

			[DllImport ("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
			static extern nint sqlite3_db_filename (nint db, nint schema);

			[DllImport ("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
			static extern int sqlite3_trace_v2 (nint db, uint mask, Trace callback, nint context);

			[DllImport ("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
			static extern int sqlite3_db_status (nint db, int op, out int current, out int high, int reset);

			/// <summary>
			/// Observes only connections opened for this run's temporary account database.
			/// </summary>
			internal WalMeter (string directory, string database = "account.db")
			{
				path = Path.Combine (directory, database);
				opened = OnOpen;
				closed = OnClose;

				SqliteException.ThrowExceptionForRC (sqlite3_auto_extension (opened), null);
			}

			int OnOpen (nint db, nint message, nint api)
			{
				if (Marshal.PtrToStringUTF8 (sqlite3_db_filename (db, 0)) != path)
					return 0;

				int rc = sqlite3_trace_v2 (db, TraceClose, closed, 0);

				if (rc == 0) {
					lock (connections)
						connections.Add (db);
				}

				return rc;
			}

			int ReadPages (nint db, int counter = CacheWrite)
			{
				int rc = sqlite3_db_status (db, counter, out int count, out _, 0);

				if (rc != 0)
					error = rc;

				return count;
			}

			/// <summary>
			/// Counts pager misses on the sole open benchmark connection, not physical disk reads.
			/// </summary>
			internal int CacheMisses ()
			{
				int misses = ReadPages (connections.Single (), CacheMiss);

				SqliteException.ThrowExceptionForRC (error, null);
				return misses;
			}

			int OnClose (uint code, nint context, nint db, nint data)
			{
				int pages = ReadPages (db);

				lock (connections) {
					closedPages += pages;
					connections.Remove (db);
				}
				return 0;
			}

			/// <summary>
			/// Gets the cumulative SQLite pager writes since the observer was installed, including closed connections.
			/// </summary>
			internal long Pages ()
			{
				long pages = closedPages;

				foreach (var db in connections)
					pages += ReadPages (db);

				SqliteException.ThrowExceptionForRC (error, null);
				return pages;
			}

			/// <summary>
			/// Starts a measurement at a quiescent boundary, excluding setup and previous reporting.
			/// </summary>
			internal void Start ()
			{
				startPages = Pages ();
				timer.Restart ();
			}

			/// <summary>
			/// Reports frame bytes written and logical database sizes, including pages still in the WAL.
			/// </summary>
			internal void Report (string label)
			{
				timer.Stop ();
				long pages = Pages () - startPages;
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder {
					DataSource = path,
					Mode = SqliteOpenMode.ReadOnly,
					Pooling = false
				}.ToString ());
				using var cmd = db.CreateCommand ();

				db.Open ();
				cmd.CommandText = "SELECT page_size, page_count, freelist_count, journal_mode FROM pragma_page_size, pragma_page_count, pragma_freelist_count, pragma_journal_mode";
				using var row = cmd.ExecuteReader ();

				if (!row.Read () || row.GetString (3) != "wal" || Pages () == 0)
					throw new InvalidOperationException ("Expected an observable WAL-mode SQLite cache.");

				long size = row.GetInt64 (0);
				long bytes = row.GetInt64 (1) * size;
				long used = bytes - row.GetInt64 (2) * size;
				var sidecars = Directory.EnumerateFiles (Path.GetDirectoryName (path)!, "*.db").Where (file => file != path)
					.Select (file => $"{Path.GetFileName (file)}={new FileInfo (file).Length}");

				TestContext.Progress.WriteLine ($"{label}: {timer.Elapsed.TotalMilliseconds:F2} ms, WAL frames={pages * (size + 24)} bytes, " +
					$"{Path.GetFileName (path)}={bytes} ({used} used), {string.Join (", ", sidecars)}");
			}

			/// <summary>
			/// Unregisters the observer after the cache and its independent readers and writers close.
			/// </summary>
			public void Dispose ()
			{
				if (sqlite3_cancel_auto_extension (opened) != 1 || connections.Count != 0)
					throw new InvalidOperationException ("The benchmark did not release its SQLite observer or account connections.");
			}
		}
	}
}
