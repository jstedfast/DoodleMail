// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MailKit.Search;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace DoodleMail.Storage {
	public sealed partial class LocalStore
	{
		readonly Channel<bool> indexRequests = Channel.CreateBounded<bool> (1);

		static void CreateSearchIndex (SqliteCommand cmd)
		{
			// An implicit emails.rowid can change under VACUUM. Keep the FTS document ID on the immutable email instead.
			cmd.CommandText = """
				ALTER TABLE emails ADD COLUMN search_rowid INTEGER;
				CREATE INDEX emails_search ON emails(search_rowid,id);
				CREATE VIRTUAL TABLE email_search USING fts5(subject,author,headers,filenames,body,
					tokenize='trigram case_sensitive 1',content='',contentless_delete=1);
				CREATE TRIGGER delete_email_search AFTER DELETE ON emails WHEN OLD.search_rowid IS NOT NULL BEGIN
					DELETE FROM email_search WHERE rowid=OLD.search_rowid;
				END;
				PRAGMA user_version=10;
				""";
			cmd.ExecuteNonQuery ();
		}

		static void ResetSearchIndex (SqliteCommand cmd)
		{
			cmd.CommandText = """
				INSERT INTO email_search(email_search) VALUES('delete-all');
				UPDATE emails SET search_rowid=NULL WHERE search_rowid IS NOT NULL;
				""";
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Indexes pending messages at startup and after each group of imports committed through this store.
		/// </summary>
		/// <remarks>
		/// Run one worker off the UI thread. Cancel and await it before disposing the store.
		/// The database, not the wake-up signal, records which messages still need indexing.
		/// </remarks>
		/// <param name="cancellationToken">Stops the worker without losing completed batches.</param>
		/// <returns>A task that runs until canceled or a storage error occurs.</returns>
		public async Task RunSearchIndexerAsync (CancellationToken cancellationToken)
		{
			indexRequests.Writer.TryWrite (true);

			while (await indexRequests.Reader.ReadAsync (cancellationToken).ConfigureAwait (false))
				UpdateSearchIndex (false, cancellationToken);
		}

		/// <summary>
		/// Builds a substring index shared by every folder copy of an archived message.
		/// </summary>
		/// <remarks>
		/// Searches still examine messages not yet indexed. An unreadable file stays pending for a later pass.
		/// Only the original MIME file is read; no decryption or attachment text extraction is performed.
		/// </remarks>
		/// <param name="rebuild">Clear the index first instead of resuming from the last committed batch.</param>
		/// <param name="cancellationToken">Cancels reading or publishing a batch.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested. A committed reset or completed batch survives cancellation.
		/// </exception>
		public void UpdateSearchIndex (bool rebuild, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();
			var batch = new List<SearchDocument> ();
			var backfill = new Dictionary<Guid, SearchMetadata> ();
			var after = string.Empty;

			if (rebuild) {
				using var transaction = db.BeginTransaction ();

				cmd.Transaction = transaction;
				ResetSearchIndex (cmd);
				cancellationToken.ThrowIfCancellationRequested ();
				transaction.Commit ();
				cmd.Transaction = null;
			}

			cmd.CommandText = """
				SELECT id,subject,sender,list_id_headers,to_headers,cc_headers,bcc_headers,sender_headers,
					reply_to_headers,in_reply_to_headers,attachment_names
				FROM emails WHERE search_rowid IS NULL AND id>$after ORDER BY id LIMIT 64
				""";
			var cursor = cmd.Parameters.Add ("$after", SqliteType.Text);

			while (true) {
				var previous = after;
				int characters = 0;

				cancellationToken.ThrowIfCancellationRequested ();
				cursor.Value = after;

				// Decode outside the write transaction. Advance past unreadable files so they cannot block later mail.
				using (var reader = cmd.ExecuteReader ()) {
					while (reader.Read ()) {
						cancellationToken.ThrowIfCancellationRequested ();
						after = reader.GetString (0);

						try {
							var document = ReadSearchDocument (reader, after, backfill, cancellationToken);

							batch.Add (document);
							characters += document.Body.Length;

							if (characters >= 1024 * 1024)
								break;
						} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) {
							Trace.TraceWarning ("Local message not indexed ({0}); leaving it pending.", ex.GetType ().Name);
						}
					}
				}

				if (after == previous)
					return;

				if (backfill.Count != 0)
					SaveSearchMetadata (backfill, cancellationToken);

				if (batch.Count != 0) {
					SaveSearchDocuments (db, batch, cancellationToken);
					batch.Clear ();
				}
			}
		}

		/// <summary>
		/// Holds one email's candidate text until its batch commits. Joined fields and parts are verified separately on a hit.
		/// </summary>
		readonly record struct SearchDocument (string Id, string Subject, string Author, string Headers, string Filenames, string Body);

		SearchDocument ReadSearchDocument (SqliteDataReader reader, string id, Dictionary<Guid, SearchMetadata> backfill,
			CancellationToken cancellationToken)
		{
			var email = Guid.ParseExact (id, "N");
			using var file = OpenMessage (email);
			using var message = MimeMessage.Load (file, MimeContentStorage.Source, cancellationToken);
			string headers, names;

			if (reader.IsDBNull (9) || reader.IsDBNull (10)) {
				var metadata = ReadSearchMetadata (message.Headers, message, cancellationToken);

				backfill[email] = metadata;
				headers = string.Join ('\n', metadata.ListIds, metadata.To, metadata.Cc, metadata.Bcc, metadata.Sender, metadata.ReplyTo, metadata.InReplyTo);
				names = metadata.AttachmentNames!;
			} else {
				headers = string.Join ('\n', reader.GetString (3), reader.GetString (4), reader.GetString (5), reader.GetString (6),
					reader.GetString (7), reader.GetString (8), reader.GetString (9));
				names = reader.GetString (10);
			}

			var filenames = JsonSerializer.Deserialize (names, StorageJson.Default.StringArray)!;
			var author = new StringBuilder (reader.GetString (2).Normalize ());
			var recipients = new StringBuilder (headers);
			var body = new StringBuilder ();

			foreach (var header in message.Headers) {
				if (header.Id is not (HeaderId.From or HeaderId.To or HeaderId.Cc or HeaderId.Bcc or HeaderId.Sender or HeaderId.ReplyTo))
					continue;

				var target = header.Id == HeaderId.From ? author : recipients;

				foreach (var value in FieldSearchQuery.AddressValues (header))
					target.Append ('\n').Append (value);
			}

			foreach (var part in SearchableBodyParts (message, cancellationToken)) {
				var text = part.Text;

				body.Append (text).Append ('\n');
				if (part.IsHtml)
					body.Append (FieldSearchQuery.VisibleHtml (text)).Append ('\n');
			}

			return new SearchDocument (id, reader.GetString (1).Normalize ().ToUpperInvariant (), author.ToString ().ToUpperInvariant (),
				recipients.ToString ().ToUpperInvariant (), string.Join ('\n', filenames).ToUpperInvariant (), body.ToString ().ToUpperInvariant ());
		}

		static void SaveSearchDocuments (SqliteConnection db, List<SearchDocument> batch, CancellationToken cancellationToken)
		{
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			// The last membership may have disappeared, or another worker may have indexed this email while we read it.
			cmd.Transaction = transaction;
			cmd.CommandText = """
				INSERT INTO email_search(subject,author,headers,filenames,body)
					SELECT $subject,$author,$headers,$filenames,$body FROM emails WHERE id=$id AND search_rowid IS NULL;
				UPDATE emails SET search_rowid=last_insert_rowid() WHERE id=$id AND search_rowid IS NULL;
				""";

			foreach (var document in batch) {
				cancellationToken.ThrowIfCancellationRequested ();
				cmd.Parameters.Clear ();
				cmd.Parameters.AddWithValue ("$id", document.Id);
				cmd.Parameters.AddWithValue ("$subject", document.Subject);
				cmd.Parameters.AddWithValue ("$author", document.Author);
				cmd.Parameters.AddWithValue ("$headers", document.Headers);
				cmd.Parameters.AddWithValue ("$filenames", document.Filenames);
				cmd.Parameters.AddWithValue ("$body", document.Body);
				cmd.ExecuteNonQuery ();
			}

			cancellationToken.ThrowIfCancellationRequested ();
			transaction.Commit ();
		}

		static string? IndexPhrase (string columns, string? text)
		{
			// SQLite folds Unicode differently from OrdinalIgnoreCase. Only use literal ASCII trigrams as proof of absence.
			if (text == null || text.Length < 3 || !Ascii.IsValid (text) || text.Contains ('\0'))
				return null;

			var literal = text.ToUpperInvariant ().Replace ("\"", "\"\"");

			return $"{columns} : \"{literal}\"";
		}

		static string? IndexExpression (SearchQuery? with, SearchQuery? without)
		{
			if (with == null || without == null || with == without)
				return IndexExpression (with ?? without, 0);

			var left = IndexExpression (with, 0);
			var right = IndexExpression (without, 0);

			return left != null && right != null ? $"({left} OR {right})" : null;
		}

		static string? IndexExpression (SearchQuery? query, int depth)
		{
			// A null expression admits every document. Never negate an approximate match or exceed FTS parser limits.
			if (depth >= 32)
				return null;

			if (query is BinarySearchQuery binary) {
				var left = IndexExpression (binary.Left, depth + 1);
				var right = IndexExpression (binary.Right, depth + 1);

				if (binary.Term == SearchTerm.And)
					return left == null || right == null ? left ?? right : $"({left} AND {right})";

				return left != null && right != null ? $"({left} OR {right})" : null;
			}

			if (query is MimeSearchQuery mime)
				return IndexPhrase ("filenames", mime.FilenameLiteral);

			if (query is ProximitySearchQuery proximity) {
				var column = proximity.Name switch {
					"subject" => "subject",
					"from" => "author",
					"body" => "body",
					_ => "headers"
				};
				var words = proximity.Words.Select (word => IndexPhrase (column, word)).OfType<string> ().Distinct ().Take (2).ToArray ();

				return words.Length == 2 ? $"({words[0]} AND {words[1]})" : words.FirstOrDefault ();
			}

			if (query is HeaderSearchQuery header && indexedHeaders.TryGetValue (header.Field, out var id)) {
				var column = id == HeaderId.Subject ? "subject" : id == HeaderId.From ? "author" : "headers";

				return IndexPhrase (column, header.Value);
			}

			if (query is not TextSearchQuery text)
				return null;

			return text.Term switch {
				SearchTerm.SubjectContains => IndexPhrase ("subject", text.Text),
				SearchTerm.FromContains => IndexPhrase ("author", text.Text),
				SearchTerm.ToContains or SearchTerm.CcContains or SearchTerm.BccContains => IndexPhrase ("headers", text.Text),
				SearchTerm.BodyContains => IndexPhrase ("body", text.Text),
				_ => null
			};
		}

		static string SearchIndexPredicate (SqliteCommand cmd, string? expression)
		{
			if (expression == null)
				return string.Empty;

			cmd.Parameters.AddWithValue ("$match", expression);

			return " AND (search_rowid IS NULL OR search_rowid IN (SELECT rowid FROM email_search WHERE email_search MATCH $match))";
		}
	}
}
