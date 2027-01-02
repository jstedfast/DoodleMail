// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Identifies the use of an IMAP section independently of its local availability.
	/// </summary>
	public enum ImapSectionKind
	{
		/// <summary>
		/// Byte-exact original message including headers and MIME boundaries.
		/// </summary>
		Original = 0,

		/// <summary>
		/// Searchable body text, including alternate representations.
		/// </summary>
		BodyText = 1,

		/// <summary>
		/// Resource belonging to a multipart/related body, not a visible attachment.
		/// </summary>
		RelatedResource = 2,

		/// <summary>
		/// A visible file or a component of an attached multipart.
		/// </summary>
		Attachment = 3,

		/// <summary>
		/// Other MIME content, such as a detached signature.
		/// </summary>
		Other = 4
	}

	/// <summary>
	/// Describes the durable transfer-encoded BODY prefix for a single logical message and section.
	/// </summary>
	/// <param name="Section">Numeric MIME path, or the empty string only for the original message.</param>
	/// <param name="Kind">How the MIME tree uses this section.</param>
	/// <param name="Expected">Declared size in octets, before transfer decoding.</param>
	/// <param name="Available">Contiguous committed octets from offset zero.</param>
	/// <param name="IsComplete">Whether the entire section was verified, including a fetched empty literal.</param>
	public sealed record ImapMimeSection (string Section, ImapSectionKind Kind, long Expected, long Available, bool IsComplete);

	public sealed partial class OfflineMailStore
	{
		// A reader recording last use competes with each downloaded range for SQLite's
		// writer lock. Let it wait for the current commit rather than poll between commits.
		readonly Lock contentWriter = new Lock ();

		static ImapMimeSection ReadSection (SqliteDataReader reader)
		{
			return new ImapMimeSection (reader.GetString (0), (ImapSectionKind) reader.GetInt32 (1), reader.GetInt64 (2),
				reader.IsDBNull (3) ? 0 : reader.GetInt64 (3), reader.GetBoolean (4));
		}

		/// <summary>
		/// Reads a logical message's section inventory without parsing its MIME tree or opening payloads.
		/// </summary>
		/// <remarks>
		/// A preview does not satisfy any section. Downloading all body sections does not supply
		/// the original. Gmail occurrences of the same logical message share this inventory.
		/// </remarks>
		/// <param name="messageKey">The stable logical message key, not a membership or MIME Message-Id.</param>
		/// <returns>Section coverage, or an empty list for an unknown message.</returns>
		public IReadOnlyList<ImapMimeSection> ReadImapSections (Guid messageKey)
		{
			return ReadSections (messageKey, null);
		}

		/// <summary>
		/// Gets the section inventory only while the specified occurrence still identifies the logical message.
		/// </summary>
		/// <remarks>
		/// The check and inventory share a snapshot. Subsequent downloads and reads must still
		/// validate the occurrence; the same Gmail message can outlive this mailbox membership.
		/// </remarks>
		/// <param name="messageKey">The logical message key.</param>
		/// <param name="folderKey">The stable mailbox key.</param>
		/// <param name="membershipKey">The selected occurrence key.</param>
		/// <param name="uid">The UID including its mailbox's UIDVALIDITY.</param>
		/// <returns>The current sections, or an empty list if the binding is no longer valid.</returns>
		public IReadOnlyList<ImapMimeSection> ReadImapSections (Guid messageKey, Guid folderKey, Guid membershipKey, UniqueId uid)
		{
			return ReadSections (messageKey, ContentMembership (folderKey, membershipKey, uid));
		}

		static (Guid Folder, Guid Key, UniqueId Uid) ContentMembership (Guid folderKey, Guid membershipKey, UniqueId uid)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (folderKey, Guid.Empty);
			ArgumentOutOfRangeException.ThrowIfEqual (membershipKey, Guid.Empty);

			if (!uid.IsValid || uid.Validity == 0)
				throw new ArgumentException ("Specify a generation-qualified IMAP UID.", nameof (uid));

			return (folderKey, membershipKey, uid);
		}

		string BindContentTarget (SqliteCommand cmd, Guid messageKey, (Guid Folder, Guid Key, UniqueId Uid)? membership)
		{
			const string target = "m.stable=$key AND EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation)";

			cmd.Parameters.AddWithValue ("$key", messageKey);
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);

			if (membership is not { } member)
				return target;

			cmd.Parameters.AddWithValue ("$member", member.Key);
			cmd.Parameters.AddWithValue ("$folder", member.Folder);
			cmd.Parameters.AddWithValue ("$validity", member.Uid.Validity);
			cmd.Parameters.AddWithValue ("$uid", member.Uid.Id);

			return $"""
				{target} AND EXISTS (SELECT 1 FROM imap_members p JOIN imap_folders f ON f.id=p.folder AND f.validity=p.validity
					WHERE p.message=m.id AND p.stable=$member AND f.stable=$folder AND p.retired=0 AND p.validity=$validity AND p.uid=$uid)
				""";
		}

		IReadOnlyList<ImapMimeSection> ReadSections (Guid messageKey, (Guid Folder, Guid Key, UniqueId Uid)? membership)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (messageKey, Guid.Empty);

			using var db = Open ();
			using var cmd = db.CreateCommand ();
			var parts = new List<ImapMimeSection> ();

			cmd.CommandText = $"""
				SELECT s.section,s.kind,s.expected,s.available,s.complete FROM messages m JOIN mime_sections s ON s.message=m.id
				WHERE {BindContentTarget (cmd, messageKey, membership)} ORDER BY s.id
				""";

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ())
				parts.Add (ReadSection (reader));

			return parts;
		}

		/// <summary>
		/// Appends one verified BODY range to a logical message's durable section prefix.
		/// </summary>
		/// <remarks>
		/// Borrow an open folder from a <see cref="ReplicaImapClient"/> authenticated to this account.
		/// Serialize access to it until the task finishes. No write transaction spans network work.
		/// Repeat until complete; cancellation or a lost reply leaves earlier committed ranges intact.
		/// A different Gmail occurrence can resume the same logical message. A retired or rebound UID cannot.
		/// An explicit request promotes even a prefetched section to reader-retained content, not a permanent pin.
		/// </remarks>
		/// <param name="authenticatedAccount">The local account identity of the borrowed connection.</param>
		/// <param name="membershipKey">A live occurrence in the selected mailbox.</param>
		/// <param name="folder">The selected mailbox, which remains open and owned by the caller.</param>
		/// <param name="section">An inventory section name, or the empty string for the original.</param>
		/// <param name="maxBytes">Maximum new bytes to commit this turn, capped at 256 KiB.</param>
		/// <param name="cancellationToken">Cancels the request or rolls back its uncommitted range.</param>
		/// <returns>Coverage after this turn. Already complete sections require no network request.</returns>
		public async Task<ImapMimeSection> DownloadImapSectionAsync (Guid authenticatedAccount, Guid membershipKey, IMailFolder folder,
			string section, int maxBytes, CancellationToken cancellationToken = default)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (membershipKey, Guid.Empty);
			ArgumentNullException.ThrowIfNull (folder);
			ArgumentNullException.ThrowIfNull (section);
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero (maxBytes);

			cancellationToken.ThrowIfCancellationRequested ();

			if (authenticatedAccount != accountId)
				throw new InvalidOperationException ("The authenticated account does not own this replica.");

			if (folder is not ReplicaImapClient.ReplicaFolder selected || !folder.IsOpen)
				throw new InvalidOperationException ("Select a mailbox on a ReplicaImapClient before downloading content.");

			using var db = Open ();

			return await DownloadRangeAsync (db, membershipKey, selected, section, maxBytes, null, cancellationToken).ConfigureAwait (false)
				?? throw new InvalidOperationException ("The requested section was not downloaded.");
		}

		async Task<ImapMimeSection?> DownloadRangeAsync (SqliteConnection db, Guid membershipKey, ReplicaImapClient.ReplicaFolder folder,
			string section, int maxBytes, DateTimeOffset? automatic, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (!folder.IsOpen)
				throw new InvalidOperationException ("The IMAP selection changed before the download.");

			using var selection = new Selection (folder);
			using var cmd = db.CreateCommand ();
			int count = folder.Count;
			ImapMimeSection part;
			long id, generation;
			UniqueId uid;

			const string binding = """
				FROM imap_members p JOIN imap_download_folders f ON f.id=p.folder AND f.validity=p.validity
				JOIN mime_sections s ON s.message=p.message
				WHERE p.stable=$key AND p.retired=0 AND f.name=$name AND f.validity=$validity
					AND f.mailbox_id IS $mailbox AND s.section=$section
					AND EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation)
				""";
			string wanted = automatic.HasValue ? $"f.complete AND {WantsSection}" : "1";

			cmd.CommandText = $"SELECT s.section,s.kind,s.expected,s.available,s.complete,s.id,p.uid,s.generation,{wanted} {binding}";
			cmd.Parameters.AddWithValue ("$key", membershipKey);
			cmd.Parameters.AddWithValue ("$name", folder.FullName);
			cmd.Parameters.AddWithValue ("$validity", folder.UidValidity);
			cmd.Parameters.AddWithValue ("$mailbox", (object?) folder.Id ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$section", section);
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);

			if (automatic.HasValue)
				BindWindow (cmd, automatic.Value);

			using (var reader = cmd.ExecuteReader ()) {
				if (!reader.Read ())
					throw new InvalidOperationException ("The IMAP section or membership does not match the selection.");

				part = ReadSection (reader);

				if (automatic.HasValue && (part.IsComplete || !reader.GetBoolean (8)))
					return null;

				id = reader.GetInt64 (5);
				uid = new UniqueId (folder.UidValidity, (uint) reader.GetInt64 (6));
				generation = reader.GetInt64 (7);
			}

			if (part.IsComplete) {
				if (!RetainSection (db, id, generation))
					throw new InvalidOperationException ("The requested IMAP content was evicted during download.");

				return part;
			}

			var bytes = await folder.FetchRangeAsync (uid, part, maxBytes, cancellationToken).ConfigureAwait (false);
			using var writer = contentWriter.EnterScope ();

			cancellationToken.ThrowIfCancellationRequested ();
			selection.Check (uid.Validity, count);

			using var tx = db.BeginTransaction ();
			cmd.Transaction = tx;
			cmd.CommandText = $"""
				INSERT INTO mime_chunks(section,position,data)
				SELECT s.id,$offset,$data {binding}
					AND s.id=$id AND p.uid=$uid AND s.expected=$expected AND s.generation=$generation
					AND coalesce(s.available,0)=$offset AND NOT s.complete AND {wanted}
				""";
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$generation", generation);
			cmd.Parameters.AddWithValue ("$uid", uid.Id);
			cmd.Parameters.AddWithValue ("$offset", part.Available);
			cmd.Parameters.AddWithValue ("$expected", part.Expected);
			cmd.Parameters.AddWithValue ("$data", bytes);

			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The IMAP membership, download policy or stored prefix changed during download.");

			long available = part.Available + bytes.Length;

			cmd.CommandText = """
				UPDATE mime_sections SET available=$available,retained=retained OR $reader,last_used=$time WHERE id=$id
				""";
			cmd.Parameters.Clear ();
			cmd.Parameters.AddWithValue ("$id", id);
			cmd.Parameters.AddWithValue ("$available", available);
			cmd.Parameters.AddWithValue ("$reader", !automatic.HasValue);
			cmd.Parameters.AddWithValue ("$time", DateTimeOffset.UtcNow.UtcTicks);
			cmd.ExecuteNonQuery ();

			cancellationToken.ThrowIfCancellationRequested ();

			tx.Commit ();

			return part with { Available = available, IsComplete = available == part.Expected };
		}

		/// <summary>
		/// Copies a complete transfer-encoded section or the byte-exact original from a single offline snapshot.
		/// </summary>
		/// <remarks>
		/// The destination stays open. SQLite holds the bytes for the duration of the read. A successful
		/// copy promotes this section to reader-retained content unless a concurrent trim already retired
		/// that version. Missing or partial sections fail before writing. Discard any output
		/// on cancellation, corruption or I/O failure; it may contain a prefix.
		/// </remarks>
		/// <param name="messageKey">The stable logical message key.</param>
		/// <param name="section">The MIME section name, or the empty string for the original.</param>
		/// <param name="destination">Caller-owned writable stream positioned at the desired output offset.</param>
		/// <param name="cancellationToken">Cancels between chunks.</param>
		public void CopyImapSectionTo (Guid messageKey, string section, Stream destination, CancellationToken cancellationToken = default)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (messageKey, Guid.Empty);
			ArgumentNullException.ThrowIfNull (section);

			CopySectionTo (messageKey, section, null, destination, cancellationToken);
		}

		/// <summary>
		/// Copies the cached original only if the selected occurrence still belongs to this mailbox generation.
		/// </summary>
		/// <remarks>
		/// The membership check and the byte read use one SQLite snapshot. A surviving Gmail copy
		/// elsewhere cannot authorize a read through a retired membership. The caller owns the
		/// destination and must discard any partial output on failure or cancellation.
		/// </remarks>
		/// <param name="folderKey">Stable key of the originating mailbox.</param>
		/// <param name="membershipKey">Stable occurrence key from the displayed row.</param>
		/// <param name="uid">UID including the selected mailbox's UIDVALIDITY.</param>
		/// <param name="destination">Writable stream left open after the copy.</param>
		/// <param name="cancellationToken">Cancels between stored chunks.</param>
		/// <exception cref="FileNotFoundException">
		/// The membership is no longer current or the complete original is not cached.
		/// </exception>
		public void CopyImapOriginalTo (Guid folderKey, Guid membershipKey, UniqueId uid, Stream destination, CancellationToken cancellationToken = default)
		{
			CopyImapSectionTo (folderKey, membershipKey, uid, string.Empty, destination, cancellationToken);
		}

		/// <summary>
		/// Copies a complete transfer-encoded section through the exact displayed IMAP occurrence.
		/// </summary>
		/// <remarks>
		/// The mailbox, membership and generation-qualified UID must still match in the same
		/// snapshot as the bytes. The caller owns the destination and discards it on failure.
		/// </remarks>
		/// <param name="folderKey">Stable mailbox key.</param>
		/// <param name="membershipKey">Stable occurrence key, not a shared Gmail message key.</param>
		/// <param name="uid">UID including the selected mailbox's UIDVALIDITY.</param>
		/// <param name="section">Numeric MIME path, or the empty string for the original.</param>
		/// <param name="destination">Writable stream left open after the copy.</param>
		/// <param name="cancellationToken">Cancels between stored chunks.</param>
		/// <exception cref="FileNotFoundException">
		/// The occurrence is no longer current or the section is not completely cached.
		/// </exception>
		public void CopyImapSectionTo (Guid folderKey, Guid membershipKey, UniqueId uid, string section, Stream destination,
			CancellationToken cancellationToken = default)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (folderKey, Guid.Empty);
			ArgumentOutOfRangeException.ThrowIfEqual (membershipKey, Guid.Empty);
			ArgumentNullException.ThrowIfNull (section);

			if (!uid.IsValid || uid.Validity == 0)
				throw new ArgumentException ("Specify a generation-qualified IMAP UID.", nameof (uid));

			CopySectionTo (membershipKey, section, (folderKey, uid), destination, cancellationToken);
		}

		void CopySectionTo (Guid key, string section, (Guid Folder, UniqueId Uid)? membership, Stream destination, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (destination);

			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			using var cmd = db.CreateCommand ();
			string target = membership == null ? "m.stable=$key" : """
				m.id=(SELECT p.message FROM imap_members p JOIN imap_folders f ON f.id=p.folder AND f.validity=p.validity
					WHERE p.stable=$key AND f.stable=$folder AND p.retired=0 AND p.validity=$validity AND p.uid=$uid)
				""";

			cmd.CommandText = $"""
				SELECT s.expected,c.position,c.data,s.id,s.generation FROM messages m JOIN mime_sections s ON s.message=m.id
				JOIN mime_chunks c ON c.section=s.id
				WHERE {target} AND s.section=$section AND s.complete
					AND EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation) ORDER BY c.position
				""";
			cmd.Parameters.AddWithValue ("$key", key);
			cmd.Parameters.AddWithValue ("$section", section);
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);

			if (membership is { } member) {
				cmd.Parameters.AddWithValue ("$folder", member.Folder);
				cmd.Parameters.AddWithValue ("$validity", member.Uid.Validity);
				cmd.Parameters.AddWithValue ("$uid", member.Uid.Id);
			}

			long id, generation;

			using (var reader = cmd.ExecuteReader ()) {
				if (!reader.Read ()) {
					if (membership != null)
						throw new FileNotFoundException ("The selected message is no longer available offline.");

					throw new InvalidDataException ("The requested IMAP section is not complete.");
				}

				id = reader.GetInt64 (3);
				generation = reader.GetInt64 (4);
				CopyChunks (reader, destination, cancellationToken);
			}

			// The snapshot was copied successfully even if a trim has since retired it.
			_ = RetainSection (db, id, generation);
		}

		static void CopyChunks (SqliteDataReader reader, Stream destination, CancellationToken cancellationToken)
		{
			long offset = 0, expected = reader.GetInt64 (0);

			do {
				cancellationToken.ThrowIfCancellationRequested ();

				var data = (byte[]) reader[2];

				if (reader.GetInt64 (1) != offset || data.Length > expected - offset)
					throw new InvalidDataException ("Non-contiguous IMAP section data.");

				destination.Write (data, 0, data.Length);
				offset += data.Length;
			} while (reader.Read ());

			if (expected != offset)
				throw new InvalidDataException ("The requested IMAP section is not complete.");
		}
	}
}
