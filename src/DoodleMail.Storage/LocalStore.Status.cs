// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	public sealed partial class LocalStore
	{
		/// <summary>
		/// Finds the memberships currently marked for expunge.
		/// </summary>
		/// <remarks>
		/// Indexes are calculated against all folder memberships before filtering, so removing later indexes first preserves earlier positions.
		/// </remarks>
		/// <param name="folder">The persistent mailbox ID.</param>
		/// <returns>UID and zero-based index pairs in descending UID order.</returns>
		internal List<(long Uid, int Index)> DeletedMemberships (long folder)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT uid,idx FROM (SELECT uid,deleted,row_number() OVER (ORDER BY uid)-1 AS idx
					FROM memberships WHERE mailbox=$folder) WHERE deleted=1 ORDER BY uid DESC
				""";
			cmd.Parameters.AddWithValue ("$folder", folder);
			using var reader = cmd.ExecuteReader ();
			var result = new List<(long, int)> ();

			while (reader.Read ())
				result.Add ((reader.GetInt64 (0), reader.GetInt32 (1)));

			return result;
		}

		/// <summary>
		/// Reads a folder's UID allocation and message counts.
		/// </summary>
		/// <remarks>
		/// The first unread position uses ascending UID order. Messages marked Deleted still count until expunged.
		/// </remarks>
		/// <param name="folder">The persistent mailbox ID.</param>
		/// <returns>Next UID, total count, unread count and the first unread index (-1 when none).</returns>
		/// <exception cref="KeyNotFoundException">
		/// No stored mailbox has this ID.
		/// </exception>
		internal (long Next, int Count, int Unread, int FirstUnread) ReadStatus (long folder)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT next_uid, (SELECT count(*) FROM memberships WHERE mailbox=$id),
					(SELECT count(*) FROM memberships WHERE mailbox=$id AND unread=1),
					(SELECT count(*) FROM memberships WHERE mailbox=$id AND uid <
						(SELECT min(uid) FROM memberships WHERE mailbox=$id AND unread=1))
				FROM mailboxes WHERE id=$id
				""";
			cmd.Parameters.AddWithValue ("$id", folder);
			using var r = cmd.ExecuteReader ();

			if (!r.Read ())
				throw new KeyNotFoundException ("Unknown local folder.");

			return (r.GetInt64 (0), r.GetInt32 (1), r.GetInt32 (2), r.GetInt32 (2) == 0 ? -1 : r.GetInt32 (3));
		}
	}
}
