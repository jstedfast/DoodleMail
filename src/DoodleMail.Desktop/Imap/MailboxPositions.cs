// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using MailKit;
using MailKit.Net.Imap;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Desktop {
	// Positions are ascending server sequence indexes, never offsets into the sparse local cache.
	/// <summary>
	/// Persists server sequence positions and UID snapshots for a particular mailbox window.
	/// </summary>
	/// <remarks>
	/// An index into a sparse local cache is not an IMAP sequence position. Saved positions are reused only for the same UIDVALIDITY, count, and known UIDNEXT.
	/// </remarks>
	internal sealed class MailboxPositions
	{
		/// <summary>
		/// Checks whether an open mailbox still has the membership of a captured sequence window.
		/// </summary>
		/// <remarks>
		/// UIDNEXT rules out arrivals, including an arrival offset by an expunge. With no arrivals,
		/// an unchanged count rules out removals. This does not establish that flags are unchanged.
		/// </remarks>
		/// <param name="folder">The selected mailbox whose live state is being checked.</param>
		/// <param name="validity">The UIDVALIDITY captured with the sequence positions.</param>
		/// <param name="total">The number of messages at capture time.</param>
		/// <param name="next">The captured UIDNEXT, or null when the server omitted it.</param>
		/// <returns>True only for an open, reusable selection matching all three known window values.</returns>
		internal static bool MatchesWindow (IMailFolder folder, uint validity, int total, UniqueId? next)
		{
			return validity != 0 && next is { IsValid: true } && folder.IsOpen && folder.UidValidity == validity &&
				folder.Count == total && folder.UidNext == next && Epoch.Observe (folder).CanReuse;
		}

		/// <summary>
		/// Tracks membership changes even when an expunge and arrival leave the count unchanged.
		/// </summary>
		/// <remarks>
		/// Revisions belong to a live folder object, not to persistent storage. Opening or closing the folder
		/// changes its selection revision without implying a removal or an arrival.
		/// </remarks>
		internal sealed class Epoch
		{
			static readonly ConditionalWeakTable<IMailFolder, Epoch> epochs = new ConditionalWeakTable<IMailFolder, Epoch> ();
			long revision;
			long membershipRevision;
			long removalRevision;
			bool changedSinceOpen;

			Epoch (IMailFolder folder)
			{
				folder.CountChanged += Changed;
				folder.MessageExpunged += Removed;
				folder.MessagesVanished += Removed;
				folder.Closed += (_, _) => {
					Volatile.Write (ref changedSinceOpen, true);
					Interlocked.Increment (ref revision);
				};
				folder.Opened += (_, _) => {
					Volatile.Write (ref changedSinceOpen, false);
					Interlocked.Increment (ref revision);
				};
			}

			void Changed (object? sender, EventArgs args)
			{
				Volatile.Write (ref changedSinceOpen, true);
				Interlocked.Increment (ref revision);
				Interlocked.Increment (ref membershipRevision);
			}

			void Removed (object? sender, EventArgs args)
			{
				Interlocked.Increment (ref removalRevision);
				Changed (sender, args);
			}

			/// <summary>
			/// Tracks removals even when a foreground FETCH, rather than IDLE, consumed the notification.
			/// </summary>
			/// <value>A counter incremented per expunge or VANISHED notification, not per removed UID.</value>
			internal long RemovalRevision {
				get { return Interlocked.Read (ref removalRevision); }
			}

			/// <summary>
			/// Gets the live revision of this folder object, which changes even on same-count churn.
			/// </summary>
			/// <value>The counter of observed opens, closes, count changes and removals.</value>
			internal long Revision {
				get { return Interlocked.Read (ref revision); }
			}

			/// <summary>
			/// Tracks actual membership notifications, separately from closing the network connection.
			/// </summary>
			/// <value>The revision incremented by count changes and removals, but not by opening or closing the folder.</value>
			internal long MembershipRevision {
				get { return Interlocked.Read (ref membershipRevision); }
			}

			/// <summary>
			/// Captures whether this selected window can still supply cached positions after a disconnect.
			/// </summary>
			/// <remarks>
			/// A canceled viewport fetch may close the transport without changing membership. Previously
			/// mapped rows remain usable in that snapshot; an observed arrival or expunge invalidates it.
			/// </remarks>
			/// <param name="client">The caller-owned client on which the mailbox was selected.</param>
			/// <param name="next">The UIDNEXT captured at selection, or null if unknown.</param>
			/// <returns>A predicate that requires a known UIDNEXT, a disconnected client and no intervening membership notifications.</returns>
			internal Func<bool> ObserveDisconnect (ImapClient client, UniqueId? next)
			{
				long original = MembershipRevision;

				return () => next.HasValue && !client.IsConnected && MembershipRevision == original;
			}

			/// <summary>
			/// Indicates whether the SELECT-time UIDNEXT can still identify a persistent position window.
			/// </summary>
			/// <value>False after a membership change or close until the next open; otherwise true.</value>
			internal bool CanReuse {
				get { return !Volatile.Read (ref changedSinceOpen); }
			}

			/// <summary>
			/// Observes one folder object's selection and membership events without extending its lifetime.
			/// </summary>
			/// <param name="folder">The folder instance whose events define the revision counters.</param>
			/// <returns>The tracker shared by all observers of that folder object.</returns>
			internal static Epoch Observe (IMailFolder folder)
			{
				return epochs.GetValue (folder, static selected => new Epoch (selected));
			}
		}

		/// <summary>
		/// Associates a mailbox position with its remote UID and local membership key.
		/// </summary>
		/// <remarks>
		/// An index is a position in one mailbox snapshot, not a durable message identifier. The UID maps that position to the message within the current UID validity epoch.
		/// </remarks>
		/// <param name="Index">Zero-based ascending server position when saving; display position when reading.</param>
		/// <param name="Uid">The numeric UID in the captured mailbox generation.</param>
		/// <param name="Key">The offline membership key.</param>
		internal readonly record struct Entry (int Index, uint Uid, Guid Key);

		readonly string directory;
		readonly Guid folder;
		readonly uint validity;
		readonly int total;
		readonly uint next;

		/// <summary>
		/// Selects a mailbox window for subsequent position reads and writes.
		/// </summary>
		/// <remarks>
		/// Construct a new window after mailbox changes. Sequence positions are not durable identifiers and can shift after expunges.
		/// </remarks>
		/// <param name="directory">Account cache directory containing the positions database.</param>
		/// <param name="folder">The cached folder key.</param>
		/// <param name="validity">The selected mailbox's UIDVALIDITY.</param>
		/// <param name="total">Number of messages in the selected mailbox.</param>
		/// <param name="next">Advertised UIDNEXT, or zero to disable position reuse.</param>
		public MailboxPositions (string directory, Guid folder, uint validity, int total, uint next)
		{
			this.directory = directory;
			this.folder = folder;
			this.validity = validity;
			this.total = total;
			this.next = next;
		}

		static SqliteConnection CreateConnection (string directory)
		{
			return new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = Path.Combine (directory, "positions.db")
			}.ToString ());
		}

		/// <summary>
		/// Releases idle SQLite handles before renaming an account's cache directory.
		/// </summary>
		/// <remarks>
		/// Stop and await the account's readers and writers first. Other accounts keep their connection pools.
		/// </remarks>
		/// <param name="directory">The account cache directory identifying the positions database pool.</param>
		internal static void ReleasePool (string directory)
		{
			using var connection = CreateConnection (directory);

			SqliteConnection.ClearPool (connection);
		}

		SqliteConnection Open ()
		{
			var db = CreateConnection (directory);

			db.Open ();

			try {
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('positions','uid_snapshots','uid_seed_progress')";
				if ((long) cmd.ExecuteScalar ()! == 3)
					return db;

				using var transaction = db.BeginTransaction ();
				cmd.Transaction = transaction;

				if ((long) cmd.ExecuteScalar ()! == 3) {
					transaction.Commit ();
					return db;
				}

				cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' LIMIT 1";
				if (cmd.ExecuteScalar () != null)
					throw new InvalidDataException ("Unrecognized mailbox positions schema; preserve the cache for recovery.");

				cmd.CommandText = """
					CREATE TABLE positions (
					    folder TEXT NOT NULL, pos INTEGER NOT NULL, validity INTEGER NOT NULL, total INTEGER NOT NULL,
					    next INTEGER NOT NULL, uid INTEGER NOT NULL, member TEXT NOT NULL, PRIMARY KEY(folder,pos)
					) WITHOUT ROWID;
					CREATE TABLE uid_snapshots (
					    folder TEXT NOT NULL UNIQUE, validity INTEGER NOT NULL, total INTEGER NOT NULL, next INTEGER NOT NULL, uids BLOB NOT NULL
					);
					CREATE TABLE uid_seed_progress (
					    folder TEXT PRIMARY KEY, validity INTEGER NOT NULL, total INTEGER NOT NULL, next INTEGER NOT NULL, seeded INTEGER NOT NULL
					) WITHOUT ROWID;
					""";

				cmd.ExecuteNonQuery ();
				transaction.Commit ();

				return db;
			} catch {
				db.Dispose ();
				throw;
			}
		}

		void BindWindow (SqliteCommand cmd)
		{
			cmd.Parameters.AddWithValue ("$folder", folder.ToString ("D"));
			cmd.Parameters.AddWithValue ("$validity", (long) validity);
			cmd.Parameters.AddWithValue ("$total", total);
			cmd.Parameters.AddWithValue ("$next", (long) next);
		}

		/// <summary>
		/// Opens the last fully seeded historical snapshot for an offline preview, never as proof of current server positions.
		/// </summary>
		/// <remarks>
		/// Readers must resolve the captured UIDs against current local memberships and omit missing rows.
		/// A different cached count, generation, or highest UID leaves the existing sparse-cache view in place.
		/// </remarks>
		/// <param name="directory">The account's offline cache directory.</param>
		/// <param name="folder">The persistent key of the cached mailbox.</param>
		/// <param name="validity">The UIDVALIDITY recorded in the local mailbox.</param>
		/// <param name="count">The cached membership count to match against the saved inventory.</param>
		/// <param name="latest">The highest cached UID qualified by the same generation.</param>
		/// <returns>The matching fully seeded historical window, or null if no suitable snapshot is available.</returns>
		/// <exception cref="InvalidDataException">
		/// The existing positions database has an unrecognized schema.
		/// </exception>
		internal static MailboxPositions? FindSeededPreview (string directory, Guid folder, uint validity, int count, UniqueId latest)
		{
			if (validity == 0 || count == 0 || !latest.IsValid || latest.Validity != validity || !File.Exists (Path.Combine (directory, "positions.db")))
				return null;

			var probe = new MailboxPositions (directory, folder, validity, count, 0);
			using var db = probe.Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT s.next FROM uid_snapshots s JOIN uid_seed_progress p USING(folder,validity,total,next)
				WHERE s.folder=$folder AND s.validity=$validity AND s.total=$total AND s.next>$next AND p.seeded=s.total
				""";
			probe.BindWindow (cmd);

			if (cmd.ExecuteScalar () is not long next)
				return null;

			var map = new MailboxPositions (directory, folder, validity, count, checked ((uint) next));

			return map.ReadSnapshot (0, 1, true) is { Length: 1 } last && last[0] == latest ? map : null;
		}

		/// <summary>
		/// Checks that all cached UIDs match the last fully seeded mailbox inventory, including gaps.
		/// </summary>
		/// <remarks>
		/// Matching counts or highest UIDs alone do not rule out a stale membership replacing a missing one.
		/// This verifies the last synchronized snapshot, not changes that have not yet reached the client.
		/// </remarks>
		/// <returns>True only for an exact match in the supplied mailbox generation.</returns>
		internal static bool HasCompleteInventory (string directory, Guid folder, uint validity, IList<UniqueId> cached)
		{
			return FindCompleteInventory (directory, folder, validity, cached) != null;
		}

		/// <summary>
		/// Finds the last fully seeded window whose entire UID sequence matches the cached inventory.
		/// </summary>
		/// <returns>The verified historical window, or null if any position is unknown or differs.</returns>
		internal static MailboxPositions? FindCompleteInventory (string directory, Guid folder, uint validity, IList<UniqueId> cached)
		{
			if (validity == 0 || !File.Exists (Path.Combine (directory, "positions.db")))
				return null;

			if (cached.Count == 0) {
				var probe = new MailboxPositions (directory, folder, validity, 0, 0);
				using var db = probe.Open ();
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "SELECT next FROM uid_snapshots WHERE folder=$folder AND validity=$validity AND total=$total AND next>$next AND length(uids)=0";
				probe.BindWindow (cmd);

				return cmd.ExecuteScalar () is long next ? new MailboxPositions (directory, folder, validity, 0, checked ((uint) next)) : null;
			}

			var map = FindSeededPreview (directory, folder, validity, cached.Count, cached[^1]);
			var snapshot = map?.ReadSnapshot (0, cached.Count, false);

			if (snapshot == null)
				return null;

			// SequenceEqual indexes both lists. Each UniqueIdSet index walks the preceding UID ranges.
			int index = 0;

			foreach (var uid in cached) {
				if (uid.Validity != validity || uid != snapshot[index++])
					return null;
			}

			return map;
		}

		/// <summary>
		/// Checks whether the selected mailbox still matches this window without issuing an IMAP command.
		/// </summary>
		/// <returns>False after a membership notification or a change in UIDVALIDITY, count or UIDNEXT.</returns>
		internal bool MatchesWindow (IMailFolder selected)
		{
			return next != 0 && MatchesWindow (selected, validity, total, new UniqueId (validity, next));
		}

		/// <summary>
		/// Reads how many ascending snapshot positions have durable membership keys for this exact window.
		/// </summary>
		/// <returns>The length of the committed prefix, or zero if no matching checkpoint can be used.</returns>
		internal int ReadSeedProgress ()
		{
			if (validity == 0 || next == 0)
				return 0;

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT seeded FROM uid_seed_progress WHERE folder=$folder AND validity=$validity AND total=$total AND next=$next";
			BindWindow (cmd);

			return cmd.ExecuteScalar () is long seeded ? checked ((int) seeded) : 0;
		}

		/// <summary>
		/// Reads a verified summary prefix only for the same cached coverage, direction and mailbox window.
		/// </summary>
		/// <param name="descending">True to read progress starting at the highest UID.</param>
		/// <param name="token">The offline cache token identifying the current envelope coverage.</param>
		/// <returns>The count of contiguous verified positions in that direction, or zero without a matching checkpoint.</returns>
		internal int ReadSummaryProgress (bool descending, Guid token)
		{
			if (next == 0 || validity == 0)
				return 0;

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				CREATE TABLE IF NOT EXISTS summary_progress (
				    folder TEXT NOT NULL, descending INTEGER NOT NULL, validity INTEGER NOT NULL, total INTEGER NOT NULL,
				    next INTEGER NOT NULL, token TEXT NOT NULL, verified INTEGER NOT NULL, PRIMARY KEY(folder,descending)
				) WITHOUT ROWID
				""";
			cmd.ExecuteNonQuery ();
			cmd.CommandText = """
				SELECT verified FROM summary_progress WHERE folder=$folder AND descending=$descending AND validity=$validity
				    AND total=$total AND next=$next AND token=$token AND verified BETWEEN 0 AND $total
				""";
			BindWindow (cmd);
			cmd.Parameters.AddWithValue ("$descending", descending);
			cmd.Parameters.AddWithValue ("$token", token.ToString ("N"));

			return cmd.ExecuteScalar () is long verified ? checked ((int) verified) : 0;
		}

		/// <summary>
		/// Saves a contiguous prefix proven against the coverage token obtained before scanning.
		/// </summary>
		/// <remarks>
		/// Initialize the progress table by reading the checkpoint before saving. An unknown UIDVALIDITY or UIDNEXT disables persistence.
		/// </remarks>
		/// <param name="descending">True if verification started at the highest UID.</param>
		/// <param name="token">The envelope coverage token captured before the first probe.</param>
		/// <param name="verified">The number of consecutive positions with complete envelope coverage.</param>
		internal void SaveSummaryProgress (bool descending, Guid token, int verified)
		{
			if (next == 0 || validity == 0)
				return;

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "INSERT OR REPLACE INTO summary_progress VALUES ($folder,$descending,$validity,$total,$next,$token,$verified)";
			BindWindow (cmd);

			cmd.Parameters.AddWithValue ("$descending", descending);
			cmd.Parameters.AddWithValue ("$token", token.ToString ("N"));
			cmd.Parameters.AddWithValue ("$verified", verified);
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Checkpoints the contiguous prefix only after its membership transaction has committed.
		/// </summary>
		/// <param name="seeded">The total number of ascending positions with committed local keys, not the size of the last batch.</param>
		internal void SaveSeedProgress (int seeded)
		{
			if (validity == 0 || next == 0)
				return;

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "INSERT OR REPLACE INTO uid_seed_progress(folder,validity,total,next,seeded) VALUES($folder,$validity,$total,$next,$seeded)";
			BindWindow (cmd);
			cmd.Parameters.AddWithValue ("$seeded", seeded);

			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Replaces the folder's stored UID snapshot with one for the current window.
		/// </summary>
		/// <remarks>
		/// Saving is skipped when UIDNEXT is unknown because the window cannot later be verified.
		/// </remarks>
		/// <param name="uids">One little-endian 32-bit UID per position in ascending mailbox order.</param>
		/// <exception cref="InvalidDataException">
		/// The snapshot size or its final ascending UID contradicts the selected window.
		/// </exception>
		internal void SaveSnapshot (byte[] uids)
		{
			if (validity == 0 || next == 0)
				return;

			if (uids.LongLength != (long) total * sizeof (uint))
				throw new InvalidDataException ("Incomplete mailbox UID snapshot.");

			if (total > 0 && BinaryPrimitives.ReadUInt32LittleEndian (uids.AsSpan (uids.Length - sizeof (uint))) >= next)
				throw new InvalidDataException ("A mailbox UID is outside the advertised UIDNEXT window.");

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "INSERT OR REPLACE INTO uid_snapshots(folder,validity,total,next,uids) VALUES ($folder,$validity,$total,$next,$uids)";

			BindWindow (cmd);

			cmd.Parameters.AddWithValue ("$uids", uids);
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Reads a display range from the saved mailbox UID snapshot.
		/// </summary>
		/// <remarks>
		/// Reads only the requested slice of the stored bytes. A change to UIDVALIDITY, count, or UIDNEXT prevents reuse.
		/// </remarks>
		/// <param name="start">Zero-based display position within this window.</param>
		/// <param name="count">Number of positions to read, within the window.</param>
		/// <param name="descending">Whether display position zero is the last mailbox position.</param>
		/// <returns>UIDs in display order, or null if no verifiable matching snapshot exists.</returns>
		internal UniqueId[]? ReadSnapshot (int start, int count, bool descending)
		{
			if (validity == 0 || next == 0)
				return null;

			using var db = Open ();
			using var tx = db.BeginTransaction (deferred: true);
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = "SELECT rowid FROM uid_snapshots WHERE folder=$folder AND validity=$validity AND total=$total AND next=$next";

			BindWindow (cmd);

			if (cmd.ExecuteScalar () is not long row)
				return null;

			using var blob = new SqliteBlob (db, "uid_snapshots", "uids", row, readOnly: true);

			blob.Position = (long) (descending ? total - start - count : start) * sizeof (uint);

			var bytes = new byte[checked (count * sizeof (uint))];

			blob.ReadExactly (bytes);

			return SummaryBackfill.Decode (bytes, validity, descending);
		}

		/// <summary>
		/// Derives the leading page after confirmed removals, or returns null when the old window cannot prove its order.
		/// </summary>
		/// <remarks>
		/// The caller has reselected the mailbox and verified the moved UIDs before and after MOVE.
		/// An unchanged UIDNEXT rules out arrivals. The exact count drop then rules out other expunges.
		/// Read at most one page plus the moved memberships, never the entire inventory of a large folder.
		/// </remarks>
		/// <param name="removed">The distinct source UIDs confirmed removed in this mailbox generation.</param>
		/// <param name="count">The number of surviving positions requested from the start of the new view.</param>
		/// <param name="descending">True to begin with the highest surviving UID.</param>
		/// <returns>The surviving UIDs in display order, or null if the removals or previous mappings cannot establish the page.</returns>
		internal UniqueId[]? ReadAfterMove (IReadOnlyList<UniqueId> removed, int count, bool descending)
		{
			if (validity == 0 || next == 0 || removed.Count == 0 || removed.Count > int.MaxValue - total ||
				removed.Any (uid => !uid.IsValid || uid.Validity != validity || uid.Id >= next))
				return null;

			var moved = removed.ToHashSet ();

			if (moved.Count != removed.Count)
				return null;

			var previous = new MailboxPositions (directory, folder, validity, total + moved.Count, next);
			int length = count + moved.Count;
			var page = previous.ReadSnapshot (0, length, descending);

			if (page == null) {
				var entries = previous.Read (0, length, descending);

				if (entries.Count != length)
					return null;

				page = entries.OrderBy (entry => entry.Index).Select (entry => new UniqueId (validity, entry.Uid)).ToArray ();
			}

			var remaining = page.Where (uid => !moved.Contains (uid)).ToArray ();

			if (remaining.Length < count || count == total && remaining.Length != total)
				return null;

			return remaining.Length == count ? remaining : remaining[..count];
		}

		/// <summary>
		/// Reads known position-to-membership mappings for a display range.
		/// </summary>
		/// <remarks>
		/// Mappings may be sparse. Use each entry's display index rather than its position in the returned list.
		/// </remarks>
		/// <param name="start">Zero-based display position at which to begin.</param>
		/// <param name="count">Number of display positions to inspect.</param>
		/// <param name="descending">Whether display order reverses mailbox order.</param>
		/// <returns>Available mappings from the matching window; empty when UIDNEXT is unknown.</returns>
		internal List<Entry> Read (int start, int count, bool descending)
		{
			var rows = new List<Entry> ();

			if (validity == 0 || next == 0 || count == 0)
				return rows;

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT pos,uid,member FROM positions WHERE folder=$folder AND pos >= $start AND pos < $end
				AND validity=$validity AND total=$total AND next=$next
				""";

			BindWindow (cmd);

			int first = descending ? total - start - count : start;

			cmd.Parameters.AddWithValue ("$start", first);
			cmd.Parameters.AddWithValue ("$end", first + count);

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				int index = reader.GetInt32 (0);
				rows.Add (new Entry (descending ? total - index - 1 : index, (uint) reader.GetInt64 (1), reader.GetGuid (2)));
			}

			return rows;
		}

		/// <summary>
		/// Stores fetched position mappings for reuse in this mailbox window.
		/// </summary>
		/// <remarks>
		/// Writes the batch in one transaction and skips it if UIDNEXT is unknown. Supply ascending mailbox indexes even for a descending view.
		/// </remarks>
		/// <param name="rows">Mailbox indexes paired with UIDs and offline membership keys.</param>
		/// <exception cref="InvalidDataException">
		/// A row to be saved has an index outside the window or a zero UID.
		/// </exception>
		internal void Save (IEnumerable<Entry> rows)
		{
			if (validity == 0 || next == 0)
				return;

			using var db = Open ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "INSERT OR REPLACE INTO positions (folder,pos,validity,total,next,uid,member) VALUES ($folder,$pos,$validity,$total,$next,$uid,$member)";

			BindWindow (cmd);

			var pos = cmd.Parameters.Add ("$pos", SqliteType.Integer);
			var uid = cmd.Parameters.Add ("$uid", SqliteType.Integer);
			var key = cmd.Parameters.Add ("$member", SqliteType.Text);

			foreach (var row in rows) {
				if ((uint) row.Index >= total || row.Uid == 0)
					throw new InvalidDataException ("Invalid IMAP mailbox position.");

				pos.Value = row.Index;
				uid.Value = (long) row.Uid;
				key.Value = row.Key.ToString ("D");
				cmd.ExecuteNonQuery ();
			}

			transaction.Commit ();
		}
	}
}
