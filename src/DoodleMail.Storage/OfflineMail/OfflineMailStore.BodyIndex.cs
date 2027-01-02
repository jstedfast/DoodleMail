// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Text;
using MailKit;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.IO;
using MimeKit.Utils;

namespace DoodleMail.Storage
{
	public sealed partial class OfflineMailStore
	{
		// Bump when extraction, visible HTML conversion or trigram normalization changes.
		const int BodyTextVersion = 1;

		readonly record struct BodyDocument (long Section, long Generation, int Decoded, string Text);

		/// <summary>
		/// Indexes one batch of complete IMAP body sections and originals in this account.
		/// </summary>
		/// <remarks>
		/// Call off the UI thread until no work remains. Decode outside the writer transaction;
		/// publish only against the same replica, section generation and extraction policy.
		/// Cancellation rolls back the current batch. A restart resumes from the committed inventory.
		/// This never promotes prefetched content, fetches missing bytes or indexes attachments.
		/// </remarks>
		/// <param name="maxSections">Maximum number of representations to process in this batch.</param>
		/// <param name="cancellationToken">Cancels reading or publishing the batch.</param>
		/// <returns>The number processed, including unavailable text and work superseded during decoding.</returns>
		public int UpdateImapBodyIndex (int maxSections, CancellationToken cancellationToken = default)
		{
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero (maxSections);

			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			var batch = new List<BodyDocument> ();
			int characters = 0;

			using (var snapshot = db.BeginTransaction (deferred: true)) {
				using var pending = Command (snapshot, $"""
					SELECT s.id,s.generation,m.body_parts FROM mime_sections s JOIN messages m ON m.id=s.message
					WHERE s.complete AND s.kind IN ({(int) ImapSectionKind.Original},{(int) ImapSectionKind.BodyText})
						AND s.text_version<$version AND m.body_parts>0
					ORDER BY s.text_version,s.id LIMIT $limit
					""");

				using var stamp = Command (snapshot, "SELECT 1 FROM replica WHERE incarnation=$incarnation");

				stamp.Parameters.AddWithValue ("$incarnation", incarnation);
				if (stamp.ExecuteScalar () == null)
					throw new InvalidOperationException ("The mail replica was replaced.");

				pending.Parameters.AddWithValue ("$version", BodyTextVersion);
				pending.Parameters.AddWithValue ("$limit", maxSections);
				using var reader = pending.ExecuteReader ();

				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					long id = reader.GetInt64 (0);
					var parts = ReadBodyText (snapshot, id, reader.GetInt32 (2), true, cancellationToken);
					var text = string.Join ('\n', parts).Replace ('\0', ' ').ToUpperInvariant ();

					batch.Add (new BodyDocument (id, reader.GetInt64 (1), parts.Count, text));
					characters += text.Length;

					if (characters >= 1024 * 1024)
						break;
				}
			}

			if (batch.Count == 0)
				return 0;

			using var tx = db.BeginTransaction ();
			using var update = Command (tx, """
				UPDATE mime_sections SET text_version=$version,decoded=$decoded
				WHERE id=$id AND generation=$generation AND complete AND text_version<$version
					AND EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation)
				""");
			using var insert = Command (tx, "INSERT OR REPLACE INTO imap_body_search(rowid,body) VALUES($id,$body)");

			update.Parameters.AddWithValue ("$incarnation", incarnation);
			update.Parameters.AddWithValue ("$version", BodyTextVersion);
			var section = update.Parameters.Add ("$id", SqliteType.Integer);
			var generation = update.Parameters.Add ("$generation", SqliteType.Integer);
			var decoded = update.Parameters.Add ("$decoded", SqliteType.Integer);
			var row = insert.Parameters.Add ("$id", SqliteType.Integer);
			var body = insert.Parameters.Add ("$body", SqliteType.Text);

			foreach (var document in batch) {
				cancellationToken.ThrowIfCancellationRequested ();

				section.Value = document.Section;
				generation.Value = document.Generation;
				decoded.Value = document.Decoded;

				if (update.ExecuteNonQuery () == 0)
					continue;

				row.Value = document.Section;
				body.Value = document.Text;
				insert.ExecuteNonQuery ();
			}

			cancellationToken.ThrowIfCancellationRequested ();

			tx.Commit ();

			return batch.Count;
		}

		static List<string> ReadBodyText (SqliteTransaction tx, long id, int expectedParts, bool complete, CancellationToken cancellationToken)
		{
			using var cmd = Command (tx, """
				SELECT s.section,m.structure FROM mime_sections s JOIN message_summaries m ON m.message=s.message WHERE s.id=$id
				""");
			BodyPartText part;

			cmd.Parameters.AddWithValue ("$id", id);

			using (var reader = cmd.ExecuteReader ()) {
				if (!reader.Read ())
					throw new InvalidDataException ("Missing IMAP body inventory.");

				string section = reader.GetString (0);

				if (section.Length == 0)
					return ReadOriginalText (tx, id, expectedParts, cancellationToken);

				if (!BodyPart.TryParse (reader.GetString (1), out var root) || root == null)
					throw new InvalidDataException ("Invalid stored IMAP body structure.");

				part = VisibleAttachments.BodyText (root, cancellationToken).FirstOrDefault (p =>
					(p.PartSpecifier.Length == 0 ? "1" : p.PartSpecifier) == section)
					?? throw new InvalidDataException ("Missing IMAP body text section.");
			}

			if (!MimeUtils.TryParse (part.ContentTransferEncoding, out ContentEncoding encoding))
				return [];

			// Only an unencoded plain ASCII prefix has stable literal evidence. A partial
			// HTML tag, transfer unit or character can change when the next range arrives.
			if (!complete && (!part.ContentType.IsMimeType ("text", "plain") || encoding != ContentEncoding.SevenBit ||
				(part.ContentType.Charset != null && part.ContentType.CharsetEncoding?.CodePage is not (20127 or 65001))))
				return [];

			using var stream = new MemoryBlockStream ();

			cmd.CommandText = """
				SELECT s.available,c.position,c.data FROM mime_sections s JOIN mime_chunks c ON c.section=s.id
				WHERE s.id=$id ORDER BY c.position
				""";

			using (var reader = cmd.ExecuteReader ()) {
				if (!reader.Read ())
					throw new InvalidDataException ("Missing IMAP body bytes.");

				CopyChunks (reader, stream, cancellationToken);
			}

			stream.Position = 0;

			if (!complete && !Ascii.IsValid (stream.ToArray ()))
				return [];

			using var text = new TextPart (part.ContentType.MediaSubtype) { Content = new MimeContent (stream, encoding) };

			text.ContentType.Charset = part.ContentType.Charset;

			if (DecodeText (text) is not string value)
				return [];

			return [complete ? value : value.TrimEnd ('\r', '\n')];
		}

		static List<string> ReadOriginalText (SqliteTransaction tx, long id, int expectedParts, CancellationToken cancellationToken)
		{
			// Keep attachments in SQLite. MimeKit can seek back to just the selected text
			// after parsing the MIME tree, while the read transaction pins all blob handles.
			using var stream = new ChainedStream ();
			using var cmd = Command (tx, """
				SELECT s.expected,c.position,c.rowid FROM mime_sections s JOIN mime_chunks c ON c.section=s.id
				WHERE s.id=$id AND s.complete ORDER BY c.position
				""");
			long offset = 0, expected = -1;

			cmd.Parameters.AddWithValue ("$id", id);

			using (var reader = cmd.ExecuteReader ()) {
				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					expected = reader.GetInt64 (0);

					if (reader.GetInt64 (1) != offset)
						throw new InvalidDataException ("Non-contiguous IMAP original.");

					var chunk = new SqliteBlob (tx.Connection!, "mime_chunks", "data", reader.GetInt64 (2), readOnly: true);

					stream.Add (chunk);
					offset += chunk.Length;
				}
			}

			if (offset != expected)
				throw new InvalidDataException ("Missing IMAP original bytes.");

			try {
				using var message = MimeMessage.Load (stream, MimeContentStorage.Source, cancellationToken);
				var parts = new List<string> ();
				int count = 0;

				foreach (var part in VisibleAttachments.BodyText (message, cancellationToken)) {
					count++;

					if (DecodeText (part) is string text)
						parts.Add (text);
				}

				// An incomplete MIME tree must not turn a missing alternative into a negative.
				return count == expectedParts ? parts : [];
			} catch (FormatException) {
				Trace.TraceWarning ("Cannot parse an IMAP original for body search.");
				return [];
			}
		}

		static string? DecodeText (TextPart part)
		{
			if (part.Content == null || (part.ContentType.Charset != null && part.ContentType.CharsetEncoding == null) ||
				(part.Headers[HeaderId.ContentTransferEncoding] is string transfer && !MimeUtils.TryParse (transfer, out ContentEncoding _)))
				return null;

			return FieldSearchQuery.BodyText (part);
		}
	}
}
