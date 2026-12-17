// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage {
	public sealed partial class LocalStore
	{
		/// <summary>
		/// Captures the metadata of a selected folder membership for MailKit operations.
		/// </summary>
		/// <remarks>
		/// Index and flags describe the membership, not the shared MIME file. An expunge can change the index without changing the UID.
		/// </remarks>
		/// <param name="Index">The zero-based index in ascending folder UID order.</param>
		/// <param name="Uid">The folder-local UID.</param>
		/// <param name="Email">The archive-wide ID of the original MIME message.</param>
		/// <param name="Flags">The membership's Seen, Deleted, Flagged and Answered flags.</param>
		/// <param name="Size">The stored MIME file size in bytes.</param>
		/// <param name="InternalTicks">The internal message date in UTC ticks.</param>
		internal readonly record struct Member (int Index, long Uid, Guid Email, MessageFlags Flags, long Size, long InternalTicks);

		static MessageFlags MemberFlags (bool unread, bool deleted, bool flagged, bool answered)
		{
			return (unread ? MessageFlags.None : MessageFlags.Seen) | (deleted ? MessageFlags.Deleted : MessageFlags.None) |
				(flagged ? MessageFlags.Flagged : MessageFlags.None) | (answered ? MessageFlags.Answered : MessageFlags.None);
		}

		/// <summary>
		/// Opens the original MIME bytes at a folder position.
		/// </summary>
		/// <remarks>
		/// Resolves the current index in ascending UID order and does not change membership flags.
		/// </remarks>
		/// <param name="folder">The persistent mailbox ID.</param>
		/// <param name="index">The zero-based position in ascending UID order.</param>
		/// <returns>A read-only file stream owned by the caller.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The index is negative or no longer identifies a membership.
		/// </exception>
		internal FileStream OpenAtIndex (long folder, int index)
		{
			ArgumentOutOfRangeException.ThrowIfNegative (index);

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT email FROM memberships WHERE mailbox=$folder ORDER BY uid LIMIT 1 OFFSET $index";
			cmd.Parameters.AddWithValue ("$folder", folder);
			cmd.Parameters.AddWithValue ("$index", index);

			if (cmd.ExecuteScalar () is not string email)
				throw new ArgumentOutOfRangeException (nameof (index));

			return OpenMessage (Guid.ParseExact (email, "N"));
		}

		/// <summary>
		/// Reads selected membership metadata in ascending UID order.
		/// </summary>
		/// <remarks>
		/// The UID bounds constrain the scan before its offset and limit are applied. Results retain their indexes in the full folder.
		/// </remarks>
		/// <param name="folder">The persistent mailbox ID.</param>
		/// <param name="uidFilter">An additional UID predicate, or null to accept every scanned UID.</param>
		/// <param name="indexes">Requested indexes, or null to accept every index in the window.</param>
		/// <param name="first">The zero-based offset in the bounded UID scan.</param>
		/// <param name="last">The inclusive last scan index, or -1 for no upper limit.</param>
		/// <param name="cancellationToken">A token checked while reading rows.</param>
		/// <param name="transaction">An existing transaction, or null to open a separate read connection.</param>
		/// <param name="minUid">The inclusive lower bound for folder UIDs.</param>
		/// <param name="maxUid">The inclusive upper bound for folder UIDs.</param>
		/// <returns>Matching memberships, including their current indexes and flags.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// Not all explicitly requested indexes were selected.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal List<Member> SelectMembers (long folder, Func<long, bool>? uidFilter, HashSet<int>? indexes,
			int first, int last, CancellationToken cancellationToken, SqliteTransaction? transaction = null, long minUid = 1, long maxUid = uint.MaxValue)
		{
			var rows = new List<Member> ();

			if (indexes?.Count == 0)
				return rows;

			using var connection = transaction == null ? OpenDatabase () : null;
			using var cmd = (connection ?? transaction!.Connection!).CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = """
				SELECT uid,email,unread,size,deleted,(SELECT COUNT(*) FROM memberships WHERE mailbox=$folder AND uid<$min),internal_ticks,flagged,answered
				FROM memberships JOIN emails ON id=email WHERE mailbox=$folder AND uid BETWEEN $min AND $max
				ORDER BY uid LIMIT $limit OFFSET $offset
				""";
			cmd.Parameters.AddWithValue ("$folder", folder);
			cmd.Parameters.AddWithValue ("$min", minUid);
			cmd.Parameters.AddWithValue ("$max", maxUid);
			cmd.Parameters.AddWithValue ("$limit", last == -1 ? -1 : (long) last - first + 1);
			cmd.Parameters.AddWithValue ("$offset", first);

			using var reader = cmd.ExecuteReader ();

			for (int index = first; reader.Read (); index++) {
				cancellationToken.ThrowIfCancellationRequested ();

				var uid = reader.GetInt64 (0);

				if ((indexes == null || indexes.Contains (index)) && (uidFilter == null || uidFilter (uid))) {
					rows.Add (new Member (checked (index + reader.GetInt32 (5)), uid, Guid.ParseExact (reader.GetString (1), "N"),
						MemberFlags (reader.GetBoolean (2), reader.GetBoolean (4), reader.GetBoolean (7), reader.GetBoolean (8)), reader.GetInt64 (3), reader.GetInt64 (6)));
				}
			}

			if (indexes != null && rows.Count != indexes.Count)
				throw new ArgumentOutOfRangeException (nameof (indexes));

			return rows;
		}

		/// <summary>
		/// Changes membership flags in one transaction.
		/// </summary>
		/// <remarks>
		/// Reads the selection in the same transaction; unchanged memberships are omitted from the result.
		/// </remarks>
		/// <param name="folder">The persistent mailbox ID.</param>
		/// <param name="select">Selects source memberships inside the write transaction.</param>
		/// <param name="action">Whether to add, remove or replace flags.</param>
		/// <param name="flags">The Seen, Deleted, Flagged and Answered flags to apply.</param>
		/// <param name="cancellationToken">Checks for cancellation before the operation commits.</param>
		/// <returns>Changed memberships carrying the updated flags.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested flag action is unknown.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal List<Member> UpdateFlags (long folder, Func<SqliteTransaction, List<Member>> select, StoreAction action, MessageFlags flags, CancellationToken cancellationToken)
		{
			using var db = OpenDatabase ();
			using var tx = db.BeginTransaction ();
			var selected = select (tx);
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = "UPDATE memberships SET unread=$unread, deleted=$deleted, flagged=$flagged, answered=$answered WHERE mailbox=$folder AND uid=$uid";

			var unread = cmd.Parameters.Add ("$unread", SqliteType.Integer);
			var deleted = cmd.Parameters.Add ("$deleted", SqliteType.Integer);
			var flagged = cmd.Parameters.Add ("$flagged", SqliteType.Integer);
			var answered = cmd.Parameters.Add ("$answered", SqliteType.Integer);

			cmd.Parameters.AddWithValue ("$folder", folder);

			var uid = cmd.Parameters.Add ("$uid", SqliteType.Integer);
			var changes = new List<Member> ();

			foreach (var member in selected) {
				cancellationToken.ThrowIfCancellationRequested ();

				MessageFlags updated;

				switch (action) {
				case StoreAction.Set:
					updated = flags;
					break;
				case StoreAction.Add:
					updated = member.Flags | flags;
					break;
				case StoreAction.Remove:
					updated = member.Flags & ~flags;
					break;
				default:
					throw new ArgumentOutOfRangeException (nameof (action));
				}

				if (member.Flags == updated)
					continue;

				unread.Value = !updated.HasFlag (MessageFlags.Seen);
				deleted.Value = updated.HasFlag (MessageFlags.Deleted);
				flagged.Value = updated.HasFlag (MessageFlags.Flagged);
				answered.Value = updated.HasFlag (MessageFlags.Answered);
				uid.Value = member.Uid;
				cmd.ExecuteNonQuery ();
				changes.Add (member with { Flags = updated });
			}

			cancellationToken.ThrowIfCancellationRequested ();

			tx.Commit ();

			return changes;
		}

		/// <summary>
		/// Copies or moves selected memberships as one transaction.
		/// </summary>
		/// <remarks>
		/// Reserves consecutive destination UIDs in selection order and copies flags without duplicating MIME files.
		/// </remarks>
		/// <param name="folder">The source mailbox ID.</param>
		/// <param name="destination">The destination mailbox ID.</param>
		/// <param name="move">True to remove source memberships; false to keep them.</param>
		/// <param name="select">Selects source memberships inside the filing transaction.</param>
		/// <param name="cancellationToken">A token checked before committing the transaction.</param>
		/// <returns>Source memberships paired with their newly assigned destination UIDs.</returns>
		/// <exception cref="InvalidOperationException">
		/// The operation files into the Outbox, moves from the Outbox or into the source folder, or exhausts the destination UID range.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The destination mailbox does not exist.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal List<(Member Source, long Destination)> FileMembers (long folder, long destination, bool move,
			Func<SqliteTransaction, List<Member>> select, CancellationToken cancellationToken)
		{
			if (destination == LocalMailbox.Outbox || move && folder == LocalMailbox.Outbox)
				throw new InvalidOperationException ("Use the submission queue for Outbox operations.");

			if (move && destination == folder)
				throw new InvalidOperationException ("The messages already belong to that folder.");

			using var db = OpenDatabase ();
			using var tx = db.BeginTransaction ();
			var selected = select (tx);
			var result = new List<(Member, long)> (selected.Count);
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = "UPDATE mailboxes SET next_uid=next_uid+$count WHERE id=$dest RETURNING next_uid-$count";
			cmd.Parameters.AddWithValue ("$count", selected.Count);
			cmd.Parameters.AddWithValue ("$dest", destination);

			var assigned = (long) (cmd.ExecuteScalar () ?? throw new KeyNotFoundException ("Unknown destination folder."));

			if (selected.Count > 0 && (assigned < 1 || assigned > (long) uint.MaxValue - selected.Count + 1))
				throw new InvalidOperationException ("The destination has exhausted its UID space.");

			cmd.CommandText = """
				INSERT INTO memberships(mailbox,uid,email,unread,deleted,flagged,answered,recipients)
				SELECT $dest,$new,email,unread,deleted,flagged,answered,recipients FROM memberships WHERE mailbox=$src AND uid=$uid;
				""" + (move ? "DELETE FROM memberships WHERE mailbox=$src AND uid=$uid;" : "");
			cmd.Parameters.AddWithValue ("$src", folder);
			var uid = cmd.Parameters.Add ("$uid", SqliteType.Integer);
			var next = cmd.Parameters.Add ("$new", SqliteType.Integer);

			foreach (var member in selected) {
				cancellationToken.ThrowIfCancellationRequested ();

				uid.Value = member.Uid;
				next.Value = assigned;
				cmd.ExecuteNonQuery ();
				result.Add ((member, assigned++));
			}

			cancellationToken.ThrowIfCancellationRequested ();

			tx.Commit ();

			return result;
		}

		/// <summary>
		/// Streams matching UIDs from the local metadata index.
		/// </summary>
		/// <remarks>
		/// The query runs during enumeration and keeps its reader open until enumeration ends or the enumerator is disposed.
		/// </remarks>
		/// <param name="folder">The persistent mailbox ID.</param>
		/// <param name="order">An ORDER BY expression supplied by the archive sort implementation; never raw user input.</param>
		/// <param name="matches">Tests the UID, flags, subject and sender of each candidate.</param>
		/// <param name="cancellationToken">A token checked while scanning memberships.</param>
		/// <returns>Matching folder UIDs in the requested order.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal IEnumerable<long> SearchMembers (long folder, string order, Func<long, MessageFlags, string, string, bool> matches, CancellationToken cancellationToken)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT uid,unread,subject,sender,deleted,flagged,answered FROM memberships JOIN emails ON id=email WHERE mailbox=$folder ORDER BY " + order;
			cmd.Parameters.AddWithValue ("$folder", folder);
			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var uid = reader.GetInt64 (0);

				if (matches (uid, MemberFlags (reader.GetBoolean (1), reader.GetBoolean (4), reader.GetBoolean (5), reader.GetBoolean (6)), reader.GetString (2), reader.GetString (3)))
					yield return uid;
			}
		}
	}
}
