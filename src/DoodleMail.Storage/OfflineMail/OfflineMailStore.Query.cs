// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.Json;
using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Identifies one matching IMAP occurrence and its effective state at the page revision.
	/// </summary>
	/// <param name="Key">The permanent key of this occurrence, not a sequence number.</param>
	/// <param name="FolderKey">The mailbox containing the occurrence.</param>
	/// <param name="UniqueId">The UID qualified by this mailbox's UIDVALIDITY.</param>
	/// <param name="Flags">Membership flags combined with shared Gmail state and outstanding flag edits.</param>
	/// <param name="ModSeq">The observed version in this mailbox only, or null without MODSEQ.</param>
	/// <param name="Keywords">IMAP keywords on this occurrence, independent of Gmail labels.</param>
	public sealed record ImapReplicaMembership (Guid Key, Guid FolderKey, UniqueId UniqueId, MessageFlags Flags,
		ulong? ModSeq, IReadOnlyList<string> Keywords)
	{
		/// <summary>
		/// Gets whether this occurrence or its shared Gmail state has an unresolved edit, including conflicts.
		/// </summary>
		public bool HasPendingEdits { get; init; }

		/// <summary>
		/// Gets the occurrence's INTERNALDATE in UTC, independent of the message's sent date.
		/// </summary>
		public DateTimeOffset Received { get; init; }
	}

	/// <summary>
	/// Groups matching occurrences by proven message identity, never by MIME Message-Id or thread.
	/// </summary>
	/// <param name="Key">The stable logical message key within this account.</param>
	/// <param name="Subject">The observed subject, if present.</param>
	/// <param name="MessageId">The MIME Message-Id, if present.</param>
	/// <param name="GmailMessageId">The unsigned X-GM-MSGID, or null on ordinary IMAP.</param>
	/// <param name="GmailThreadId">The unsigned X-GM-THRID, or null on ordinary IMAP.</param>
	/// <param name="GmailLabels">Effective labels, including pending changes, or null on ordinary IMAP.</param>
	/// <param name="Memberships">Only occurrences that matched the requested mailbox scope and filters.</param>
	public sealed record ImapReplicaMessage (Guid Key, string? Subject, string? MessageId, ulong? GmailMessageId,
		ulong? GmailThreadId, IReadOnlyList<string>? GmailLabels, IReadOnlyList<ImapReplicaMembership> Memberships)
	{
		/// <summary>
		/// Gets the original zero-based slot in an ordered result snapshot, or null for a one-shot query.
		/// Missing messages leave gaps rather than shifting later results.
		/// </summary>
		public int? Position { get; init; }
	}

	/// <summary>
	/// Describes a consistent page of the account's IMAP inventory with pending edits applied.
	/// </summary>
	/// <param name="Incarnation">The identity of the database that produced the page.</param>
	/// <param name="Revision">The local commit revision, not a server synchronization watermark.</param>
	/// <param name="IsComplete">Whether every requested mailbox has finished its inventory refresh.</param>
	/// <param name="Messages">Logical results in the requested order, newest matching arrival first by default.</param>
	public sealed record ImapReplicaPage (Guid Incarnation, long Revision, bool IsComplete, IReadOnlyList<ImapReplicaMessage> Messages)
	{
		/// <summary>
		/// Gets whether the result order and any search evidence were current at the page revision.
		/// Refresh stale results before selecting targets for an edit.
		/// </summary>
		public bool IsCurrent { get; init; } = true;

		/// <summary>
		/// Gets the content revision to revalidate when selection depended on cached body evidence.
		/// Metadata-only selections are independent of downloads and eviction.
		/// </summary>
		internal long? ContentRevision { get; init; }
	}

	public sealed partial class OfflineMailStore
	{
		static readonly string EffectiveFlags = $"""
			(SELECT ((p.flags | coalesce(g.flags,0)) & ~coalesce(sum(flag),0)) | coalesce(sum(flag*present),0)
				FROM imap_edits WHERE id IN (
					SELECT max(id) FROM imap_edits WHERE (member=p.id OR shared=m.id)
						AND label IS NULL AND state<>{(int) ImapEditState.Conflict} GROUP BY flag))
			""";

		readonly record struct ImapScope (string Keys, string? SingleFolder, long Revision, long ContentRevision, bool Complete, bool Repeated);

		ImapScope ReadScope (SqliteTransaction tx, IReadOnlyCollection<Guid> folders)
		{
			ArgumentNullException.ThrowIfNull (folders);

			if (folders.Count == 0 || folders.Contains (Guid.Empty))
				throw new ArgumentException ("Specify at least one valid mailbox key.", nameof (folders));

			var scope = folders.Distinct ().Select (key => key.ToString ("D").ToUpperInvariant ()).ToArray ();
			string keys = JsonSerializer.Serialize (scope, StorageJson.Default.StringArray);
			using var stamp = Command (tx, """
				SELECT r.revision,r.content_revision,count(f.id) FILTER (WHERE f.complete),coalesce(max(f.repeated),0)
				FROM replica r LEFT JOIN imap_folders f ON f.stable IN (SELECT value FROM json_each($keys))
				WHERE r.incarnation=$incarnation GROUP BY r.incarnation
				""");

			stamp.Parameters.AddWithValue ("$keys", keys);
			stamp.Parameters.AddWithValue ("$incarnation", incarnation);
			using var reader = stamp.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The mail replica was replaced.");

			return new ImapScope (keys, scope.Length == 1 ? scope[0] : null, reader.GetInt64 (0), reader.GetInt64 (1),
				reader.GetInt64 (2) == scope.Length, reader.GetBoolean (3));
		}

		/// <summary>
		/// Reads a page of logical messages, retaining every matching IMAP action target for each result.
		/// </summary>
		/// <remarks>
		/// Queued and uncertain edits project over confirmed state; conflicts are held for review.
		/// Scope, label and keyword filtering precede grouping and paging. A Gmail label never
		/// invents another mailbox occurrence. Do not combine pages from different incarnations or
		/// revisions, or treat a missing match in an incomplete inventory as evidence of absence.
		/// </remarks>
		/// <param name="folders">The local mailbox keys to include.</param>
		/// <param name="offset">The number of logical messages to skip.</param>
		/// <param name="count">The maximum number of logical messages, not occurrences.</param>
		/// <param name="gmailLabel">An optional exact Gmail label name.</param>
		/// <param name="keyword">An optional case-insensitive IMAP keyword.</param>
		/// <returns>The scoped results, coverage and local snapshot identity.</returns>
		public ImapReplicaPage ReadImapPage (IReadOnlyCollection<Guid> folders, int offset, int count,
			string? gmailLabel = null, string? keyword = null)
		{
			ArgumentOutOfRangeException.ThrowIfNegative (offset);
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero (count);

			using var db = Open ();
			using var tx = db.BeginTransaction (deferred: true);
			var scope = ReadScope (tx, folders);

			// Walk the arrival index for the common Inbox view rather than grouping the
			// entire mailbox for every foreground read. Keep all occurrences of each hit.
			bool arrival = scope.SingleFolder != null && gmailLabel == null && keyword == null;
			string selection = arrival ? """
				WITH page AS MATERIALIZED (
					SELECT p.message,p.received AS newest FROM imap_folders f JOIN imap_members p
						ON p.folder=f.id AND p.validity=f.validity AND p.retired=0
					WHERE f.stable=$folder AND NOT EXISTS (
						SELECT 1 FROM imap_members other INDEXED BY by_message WHERE other.message=p.message AND other.folder=p.folder
							AND other.validity=p.validity AND other.retired=0 AND (other.received,other.id)>(p.received,p.id))
					ORDER BY p.received DESC,p.message LIMIT $count OFFSET $offset
				), matches AS (
					SELECT p.id,p.message FROM imap_members p INDEXED BY by_message JOIN imap_folders f ON f.id=p.folder
					WHERE f.stable=$folder AND p.validity=f.validity AND p.retired=0
						AND p.message IN (SELECT message FROM page)
				)
				""" : $"""
				WITH matches AS MATERIALIZED (
					SELECT p.id,p.message,p.received FROM imap_folders f JOIN imap_members p
						ON p.folder=f.id AND p.validity=f.validity AND p.retired=0
					WHERE f.stable IN (SELECT value FROM json_each($keys))
						{(gmailLabel == null ? string.Empty : "AND p.message IN (SELECT message FROM effective_gmail_labels WHERE name=$label)")}
						{(keyword == null ? string.Empty : "AND p.id IN (SELECT member FROM imap_keywords WHERE name=$keyword)")}
				), page AS (
					SELECT message,max(received) AS newest FROM matches GROUP BY message
					ORDER BY newest DESC,message LIMIT $count OFFSET $offset
				)
				""";

			using var cmd = PageCommand (tx, selection);

			if (arrival)
				cmd.Parameters.AddWithValue ("$folder", scope.SingleFolder);
			else
				cmd.Parameters.AddWithValue ("$keys", scope.Keys);

			cmd.Parameters.AddWithValue ("$count", count);
			cmd.Parameters.AddWithValue ("$offset", offset);

			if (gmailLabel != null)
				cmd.Parameters.AddWithValue ("$label", gmailLabel);

			if (keyword != null)
				cmd.Parameters.AddWithValue ("$keyword", keyword);

			return new ImapReplicaPage (incarnation, scope.Revision, scope.Complete, ReadMessages (cmd));
		}

		static SqliteCommand PageCommand (SqliteTransaction tx, string selection, bool positioned = false)
		{
			// Push the page keys into both branches of the label view. The correlated
			// message test alone makes SQLite index every label in the account per page.
			return Command (tx, $"""
				{selection}
				SELECT m.stable,m.subject,m.mime_id,g.remote,g.thread,
					(SELECT json_group_array(name) FROM effective_gmail_labels
						WHERE message=m.id AND message IN (SELECT message FROM page)),
					p.stable,f.stable,p.validity,p.uid,{EffectiveFlags},p.modseq,
					(SELECT json_group_array(name) FROM imap_keywords WHERE member=p.id),
					EXISTS (SELECT 1 FROM imap_edits WHERE member=p.id OR shared=m.id),p.received{(positioned ? ",page.position" : string.Empty)}
				FROM page JOIN matches x ON x.message=page.message JOIN messages m ON m.id=x.message
					JOIN imap_members p ON p.id=x.id JOIN imap_folders f ON f.id=p.folder
					LEFT JOIN gmail g ON g.message=m.id
				ORDER BY {(positioned ? "page.position" : "page.newest DESC,page.message")},p.folder,p.uid
				""");
		}

		static ulong? ReadUnsigned (SqliteDataReader reader, int index)
		{
			return reader.IsDBNull (index) ? null : ulong.Parse (reader.GetString (index), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
		}

		static List<ImapReplicaMessage> ReadMessages (SqliteCommand cmd, int[]? positions = null)
		{
			using var reader = cmd.ExecuteReader ();
			var results = new List<ImapReplicaMessage> ();
			List<ImapReplicaMembership>? members = null;

			while (reader.Read ()) {
				var key = reader.GetGuid (0);

				if (members == null || results[^1].Key != key) {
					var remote = ReadUnsigned (reader, 3);
					var labels = remote == null ? null : JsonSerializer.Deserialize (reader.GetString (5), StorageJson.Default.StringArray);

					members = new List<ImapReplicaMembership> ();
					results.Add (new ImapReplicaMessage (key, reader.IsDBNull (1) ? null : reader.GetString (1),
						reader.IsDBNull (2) ? null : reader.GetString (2), remote, ReadUnsigned (reader, 4), labels, members) {
						Position = positions?[reader.GetInt32 (15)]
					});
				}

				var uid = new UniqueId ((uint) reader.GetInt64 (8), (uint) reader.GetInt64 (9));
				var keywords = JsonSerializer.Deserialize (reader.GetString (12), StorageJson.Default.StringArray)!;

				members.Add (new ImapReplicaMembership (reader.GetGuid (6), reader.GetGuid (7), uid,
					(MessageFlags) reader.GetInt32 (10), ReadUnsigned (reader, 11), keywords) {
					HasPendingEdits = reader.GetBoolean (13),
					Received = new DateTimeOffset (reader.GetInt64 (14), TimeSpan.Zero)
				});
			}

			return results;
		}
	}
}
