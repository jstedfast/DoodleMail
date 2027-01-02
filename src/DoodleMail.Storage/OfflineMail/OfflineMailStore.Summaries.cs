// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MailKit;
using MailKit.Net.Imap;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Utils;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Describes one logical message without asserting that any MIME bytes have been downloaded.
	/// </summary>
	/// <param name="Envelope">Addresses, subject, sent date and identifiers supplied by IMAP.</param>
	/// <param name="Body">The MIME tree including transfer encodings and related resource metadata.</param>
	/// <param name="Size">The server's RFC822.SIZE in octets.</param>
	/// <param name="PreviewText">Server preview, or null when unavailable. This is not searchable body coverage.</param>
	/// <param name="FetchedHeaders">Names checked, including those absent from the message.</param>
	/// <param name="Headers">Returned occurrences in wire order, including repeated fields.</param>
	/// <param name="EmailId">Optional OBJECTID email identifier, not an occurrence key.</param>
	/// <param name="ThreadId">Optional OBJECTID thread identifier, distinct from X-GM-THRID.</param>
	public sealed record ImapReplicaSummary (Envelope Envelope, BodyPart Body, long Size, string? PreviewText,
		HeaderSet FetchedHeaders, HeaderList Headers, string? EmailId, string? ThreadId);

	public sealed partial class OfflineMailStore
	{
		static readonly string[] SummaryHeaders = [
			"Importance", "X-Priority", "X-MSMail-Priority", "Priority", "List-Id", "List-Post", "List-Unsubscribe", "Sender", "Reply-To", "References"
		];

		static FetchRequest SummaryRequest (MessageSummaryItems fields, ImapCapabilities capabilities)
		{
			fields |= MessageSummaryItems.Envelope | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure | MessageSummaryItems.Headers;

			if (capabilities.Contains (ImapCapability.ObjectID))
				fields |= MessageSummaryItems.EmailId | MessageSummaryItems.ThreadId;

			// Without PREVIEW, MailKit would fetch body prefixes during the inventory.
			if (capabilities.Contains (ImapCapability.Preview))
				fields |= MessageSummaryItems.PreviewText;

			return new FetchRequest (fields, SummaryHeaders);
		}

		static bool HasSummary (IMessageSummary row, FetchRequest request)
		{
			return (row.Fields & request.Items) == request.Items && row.Envelope != null && row.Body != null &&
				row.Size >= 0 && row.Headers != null && ((request.Items & MessageSummaryItems.EmailId) == 0 || row.EmailId != null);
		}

		sealed class SummaryWriter : IDisposable
		{
			readonly SqliteTransaction transaction;
			readonly SqliteCommand message;
			readonly SqliteCommand summary;
			readonly SqliteCommand search;
			readonly SqliteCommand reference;
			readonly SqliteCommand section;
			long? withReferences, withoutReferences;

			/// <summary>
			/// Reuses insert statements within one inventory batch. The caller owns the transaction.
			/// </summary>
			internal SummaryWriter (SqliteTransaction transaction)
			{
				this.transaction = transaction;
				message = Command (transaction, """
					INSERT INTO messages(stable,subject,mime_id,parent,refs,email_id,thread_id,attached,size,body_parts,opaque,
						sent_day,list_id,filenames,protection,sender,recipient,sort_subject,importance)
					VALUES($key,$subject,$mid,$parent,$refs,$email,$thread,$attached,$size,$parts,$opaque,
						$sent,$list,$names,$protection,$sender,$recipient,$base,$importance) RETURNING id
					""");
				summary = Command (transaction, """
					INSERT INTO message_summaries(message,envelope,structure,header_set,headers,preview)
					VALUES($message,$envelope,$body,$set,$headers,$preview)
					""");
				search = Command (transaction, """
					INSERT INTO imap_envelope_search(rowid,subject,author,recipients,filenames) VALUES($message,$subject,$author,$recipients,$names)
					""");
				reference = Command (transaction, """
					INSERT INTO imap_references(identifier,message,ordinal) VALUES($id,$message,$ordinal)
					""");
				section = Command (transaction, """
					INSERT INTO mime_sections(message,section,kind,expected,media_type) VALUES($message,$section,$kind,$expected,$type)
					""");
			}

			static string? ListId (HeaderList headers)
			{
				var fields = headers.Where (header => header.Id == HeaderId.ListId).Take (2).ToArray ();

				return fields.Length == 1 ? MailingListId.FromHeader (fields[0].Value) : null;
			}

			static string IndexText (string? value)
			{
				return value?.Normalize ().Replace ('\0', ' ').ToUpperInvariant () ?? string.Empty;
			}

			static string DisplayName (InternetAddressList addresses)
			{
				// DISPLAYFROM and DISPLAYTO use the first address structure, including a group.
				if (addresses.Count == 0)
					return string.Empty;
				var first = addresses[0];

				if (!string.IsNullOrEmpty (first.Name))
					return first.Name;

				return first is MailboxAddress mailbox ? mailbox.Address : string.Empty;
			}

			long HeaderSetId (bool references)
			{
				var names = new HeaderSet (SummaryHeaders);
				using var cmd = Command (transaction, """
					INSERT INTO header_sets(names) VALUES($names) ON CONFLICT DO NOTHING;
					SELECT id FROM header_sets WHERE names=$names
					""");

				if (!references)
					names.Remove ("References");

				cmd.Parameters.AddWithValue ("$names", JsonSerializer.Serialize (names.Order (StringComparer.Ordinal).ToArray (), StorageJson.Default.StringArray));

				return (long) cmd.ExecuteScalar ()!;
			}

			/// <summary>
			/// Records a new logical message's thread fields, detached summary and empty section inventory.
			/// </summary>
			internal long Insert (IMessageSummary row, CancellationToken cancellationToken)
			{
				var envelope = row.Envelope ?? throw new InvalidDataException ("Missing IMAP envelope.");
				var body = row.Body ?? throw new InvalidDataException ("Missing IMAP body structure.");
				var size = row.Size ?? throw new InvalidDataException ("Missing IMAP message size.");
				var headers = row.Headers ?? throw new InvalidDataException ("Missing IMAP headers.");
				var references = (row.Fields & MessageSummaryItems.References) != 0 ? row.References : null;
				var inventory = VisibleAttachments.BodyInventory (body, cancellationToken);
				var names = inventory.Attached ? VisibleAttachments.Names (body).OfType<string> ().ToArray () : [];
				long set = references != null ? withReferences ??= HeaderSetId (true) : withoutReferences ??= HeaderSetId (false);
				using var stream = new MemoryStream ();

				message.Parameters.Clear ();
				message.Parameters.AddWithValue ("$key", Guid.CreateVersion7 ());
				message.Parameters.AddWithValue ("$subject", (object?) envelope.Subject ?? DBNull.Value);
				message.Parameters.AddWithValue ("$mid", (object?) envelope.MessageId ?? DBNull.Value);
				message.Parameters.AddWithValue ("$parent", (object?) envelope.InReplyTo ?? DBNull.Value);
				message.Parameters.AddWithValue ("$refs", references == null ? DBNull.Value :
					JsonSerializer.Serialize (references.ToArray (), StorageJson.Default.StringArray));
				message.Parameters.AddWithValue ("$email", (object?) row.EmailId ?? DBNull.Value);
				message.Parameters.AddWithValue ("$thread", (object?) row.ThreadId ?? DBNull.Value);
				message.Parameters.AddWithValue ("$attached", inventory.Attached);
				message.Parameters.AddWithValue ("$size", size);
				message.Parameters.AddWithValue ("$parts", inventory.Count);
				message.Parameters.AddWithValue ("$opaque", inventory.Opaque);
				message.Parameters.AddWithValue ("$sent", envelope.Date is { } date ? DateOnly.FromDateTime (date.Date).DayNumber : DBNull.Value);
				message.Parameters.AddWithValue ("$list", (object?) ListId (headers) ?? DBNull.Value);
				message.Parameters.AddWithValue ("$names", names.Length == 0 ? DBNull.Value : JsonSerializer.Serialize (names, StorageJson.Default.StringArray));
				message.Parameters.AddWithValue ("$protection", MimeSearchQuery.GetProtection (body.ContentType));
				message.Parameters.AddWithValue ("$sender", DisplayName (envelope.From));
				message.Parameters.AddWithValue ("$recipient", DisplayName (envelope.To));
				message.Parameters.AddWithValue ("$base", row.NormalizedSubject);
				message.Parameters.AddWithValue ("$importance", MailImportance.Parse (headers));
				long id = (long) message.ExecuteScalar ()!;

				headers.WriteTo (stream, cancellationToken);
				summary.Parameters.Clear ();
				summary.Parameters.AddWithValue ("$message", id);
				summary.Parameters.AddWithValue ("$envelope", envelope.ToString ());
				summary.Parameters.AddWithValue ("$body", body.ToString ());
				summary.Parameters.AddWithValue ("$set", set);
				summary.Parameters.AddWithValue ("$headers", stream.ToArray ());
				summary.Parameters.AddWithValue ("$preview", (object?) row.PreviewText ?? DBNull.Value);
				summary.ExecuteNonQuery ();

				// One document per immutable envelope. Never include private list command URLs.
				search.Parameters.Clear ();
				search.Parameters.AddWithValue ("$message", id);
				search.Parameters.AddWithValue ("$subject", IndexText (envelope.Subject));
				search.Parameters.AddWithValue ("$author", IndexText (envelope.From.ToString ()));
				search.Parameters.AddWithValue ("$recipients", IndexText ($"{envelope.To}\n{envelope.Cc}\n{envelope.Bcc}"));
				search.Parameters.AddWithValue ("$names", IndexText (string.Join ('\n', names)));
				search.ExecuteNonQuery ();

				if (references != null)
					AddReferences (id, headers, cancellationToken);

				AddSection (id, string.Empty, ImapSectionKind.Original, size, null);

				foreach (var (part, kind) in VisibleAttachments.Sections (body, cancellationToken))
					AddSection (id, part.PartSpecifier.Length == 0 ? "1" : part.PartSpecifier, kind, part.Octets, part.ContentType.MimeType);

				return id;
			}

			void AddReferences (long messageId, HeaderList headers, CancellationToken cancellationToken)
			{
				int ordinal = 0;

				// Search every occurrence without splicing repeated fields into the thread's parent chain.
				foreach (var header in headers) {
					if (header.Id != HeaderId.References)
						continue;

					var raw = header.RawValue;

					foreach (var id in MimeUtils.EnumerateReferences (raw, 0, raw.Length)) {
						cancellationToken.ThrowIfCancellationRequested ();
						reference.Parameters.Clear ();
						reference.Parameters.AddWithValue ("$id", id);
						reference.Parameters.AddWithValue ("$message", messageId);
						reference.Parameters.AddWithValue ("$ordinal", ordinal++);
						reference.ExecuteNonQuery ();
					}
				}
			}

			void AddSection (long id, string name, ImapSectionKind kind, long expected, string? mediaType)
			{
				section.Parameters.Clear ();
				section.Parameters.AddWithValue ("$message", id);
				section.Parameters.AddWithValue ("$section", name);
				section.Parameters.AddWithValue ("$kind", (int) kind);
				section.Parameters.AddWithValue ("$expected", expected);
				section.Parameters.AddWithValue ("$type", (object?) mediaType ?? DBNull.Value);
				section.ExecuteNonQuery ();
			}

			/// <summary>
			/// Releases the statements without committing or closing the batch.
			/// </summary>
			public void Dispose ()
			{
				section.Dispose ();
				reference.Dispose ();
				search.Dispose ();
				summary.Dispose ();
				message.Dispose ();
			}
		}

		static Envelope ParseEnvelope (string value)
		{
			if (!Envelope.TryParse (value, out var envelope) || envelope == null)
				throw new InvalidDataException ("Invalid stored IMAP envelope.");

			return envelope;
		}

		// Inventories normally use only the two current header sets. Avoid visiting
		// every occurrence on a folder open unless an older set actually lacks a field.
		static bool HasListHeaders (SqliteTransaction tx, Guid folderKey)
		{
			using var cmd = Command (tx, """
				WITH missing AS MATERIALIZED (
					SELECT h.id FROM header_sets h WHERE (SELECT count(DISTINCT n.value COLLATE NOCASE)
						FROM json_each(h.names) n WHERE n.value COLLATE NOCASE IN ('List-Id','List-Unsubscribe'))<>2)
				SELECT CASE WHEN EXISTS (SELECT 1 FROM missing) THEN NOT EXISTS (
					SELECT 1 FROM imap_folders f JOIN imap_members p ON p.folder=f.id AND p.validity=f.validity
					JOIN message_summaries s ON s.message=p.message
					WHERE f.stable=$folder AND p.retired=0 AND s.header_set IN (SELECT id FROM missing))
					ELSE 1 END
				""");

			cmd.Parameters.AddWithValue ("$folder", folderKey);
			return (long) cmd.ExecuteScalar ()! != 0;
		}

		/// <summary>
		/// Checks whether the complete mailbox at this revision has both list fields
		/// inventoried, including messages on which the requested fields were absent.
		/// </summary>
		public bool HasImapListHeaders (Guid folderKey, long revision)
		{
			using var db = Open ();
			using var tx = db.BeginTransaction (deferred: true);
			var scope = ReadScope (tx, [folderKey]);

			return scope.Complete && scope.Revision == revision && HasListHeaders (tx, folderKey);
		}

		/// <summary>
		/// Captures undeleted occurrences matching one mailing list across the entire mailbox.
		/// </summary>
		/// <remarks>
		/// The indexed identifier only narrows the candidates. The caller checks the original
		/// fields, including duplicates, before confirmation. A null identifier selects candidates
		/// for exact URI comparison without storing or transmitting a personalized link.
		/// Commit the resulting page through the journal, which rechecks its revision.
		/// </remarks>
		public ImapReplicaPage CaptureImapList (Guid folderKey, string? listId, Func<HeaderList, bool> matches,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (matches);

			cancellationToken.ThrowIfCancellationRequested ();

			using var db = Open ();
			using var tx = db.BeginTransaction (deferred: true);
			var scope = ReadScope (tx, [folderKey]);

			if (!scope.Complete || !HasListHeaders (tx, folderKey))
				throw new InvalidOperationException ("Mailing list headers are incomplete. Refresh the folder and try again.");

			var members = new List<long> ();
			using var cmd = Command (tx, $"""
				SELECT p.id,s.headers FROM imap_folders f JOIN imap_members p ON p.folder=f.id AND p.validity=f.validity
				JOIN messages m ON m.id=p.message JOIN message_summaries s ON s.message=m.id LEFT JOIN gmail g ON g.message=m.id
				WHERE f.stable=$folder AND p.retired=0 AND m.list_id {(listId == null ? "IS NULL" : "=$list")}
					AND ({EffectiveFlags} & {(int) MessageFlags.Deleted})=0
				ORDER BY p.uid
				""");

			cmd.Parameters.AddWithValue ("$folder", folderKey);

			if (listId != null)
				cmd.Parameters.AddWithValue ("$list", listId);

			using (var reader = cmd.ExecuteReader ()) {
				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (matches (ParseHeaders ((byte[]) reader[1])))
						members.Add (reader.GetInt64 (0));
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();
			return new ImapReplicaPage (incarnation, scope.Revision, true, ReadSearchHits (tx, members.ToArray ()));
		}

		static HeaderList ParseHeaders (byte[] bytes)
		{
			using var stream = new MemoryStream (bytes, writable: false);

			return bytes.Length == 0 ? new HeaderList () : HeaderList.Load (stream);
		}

		/// <summary>
		/// Reads an immutable IMAP summary by logical message key, without opening any MIME payload.
		/// </summary>
		/// <remarks>
		/// The returned objects are detached. A Gmail message shares a summary across occurrences;
		/// its arrival time and effective flags belong to the individual memberships.
		/// </remarks>
		/// <param name="messageKey">The logical key returned by <see cref="ReadImapPage"/>.</param>
		/// <returns>The stored summary, or null for an unknown key.</returns>
		public ImapReplicaSummary? ReadImapSummary (Guid messageKey)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (messageKey, Guid.Empty);

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT s.envelope,s.structure,m.size,s.preview,h.names,s.headers,m.email_id,m.thread_id
				FROM messages m JOIN message_summaries s ON s.message=m.id JOIN header_sets h ON h.id=s.header_set
				WHERE m.stable=$key AND EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation)
				""";
			cmd.Parameters.AddWithValue ("$key", messageKey);
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);
			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				return null;

			if (!Envelope.TryParse (reader.GetString (0), out var envelope) || envelope == null ||
				!BodyPart.TryParse (reader.GetString (1), out var body) || body == null)
				throw new InvalidDataException ("Invalid stored IMAP envelope or MIME structure.");

			var names = new HeaderSet (JsonSerializer.Deserialize (reader.GetString (4), StorageJson.Default.StringArray)!);
			var headers = ParseHeaders ((byte[]) reader[5]);

			return new ImapReplicaSummary (envelope, body, reader.GetInt64 (2), reader.IsDBNull (3) ? null : reader.GetString (3),
				names, headers, reader.IsDBNull (6) ? null : reader.GetString (6), reader.IsDBNull (7) ? null : reader.GetString (7));
		}
	}
}
