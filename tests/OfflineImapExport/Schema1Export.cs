// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace MailKit.Net.Imap.Offline
{
	// Compiled only into the isolated benchmark build of the pinned schema 1 reader.
	public sealed partial class OfflineImapAccount
	{
		/// <summary>
		/// Decodes a detached membership using the same summary reader as a schema 1 page.
		/// </summary>
		/// <param name="message">A persisted membership, not an optimistic result.</param>
		/// <param name="validity">The generation of the persisted mailbox.</param>
		/// <param name="index">Zero-based position in the exported mailbox, not the UID.</param>
		/// <returns>The decoded summary without journal edits.</returns>
		public static OfflineImapMessageSummary ExportSchema1Summary (OfflineImapMessage message, uint validity, int index)
		{
			return new OfflineImapMessageSummary (message, validity, index);
		}

		/// <summary>
		/// Reads the committed SQLite memberships, folders and ordered journal without applying local intent.
		/// </summary>
		/// <remarks>
		/// Use a dedicated offline account on a frozen copy. The owner must keep it open and
		/// quiescent while copying MIME by key. This materializes metadata, not content or policies.
		/// </remarks>
		/// <param name="cancellationToken">Cancels waiting for the account writer, not the SQLite load.</param>
		/// <returns>Detached persisted metadata, including any operations recovered as uncertain on open.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The account does not use the built-in SQLite store.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested while waiting for the account writer.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The persisted metadata is invalid.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The store could not read the committed state.
		/// </exception>
		/// <exception cref="System.Text.Json.JsonException">
		/// A cached row could not be deserialized.
		/// </exception>
		public OfflineImapState ExportSchema1Baseline (CancellationToken cancellationToken)
		{
			return ReadExport (store => store.Load (), cancellationToken);
		}

		/// <summary>
		/// Reads the persisted folders and ordered journal without loading mailbox contents.
		/// </summary>
		/// <remarks>
		/// The caller must exclusively own the frozen copy for this and all subsequent page reads.
		/// An empty message list here does not mean the account has no memberships.
		/// </remarks>
		/// <param name="cancellationToken">Cancels waiting for the account writer.</param>
		/// <returns>Detached folders and intent, without applying optimistic changes.</returns>
		public OfflineImapState ExportSchema1Manifest (CancellationToken cancellationToken)
		{
			return ReadExport (store => new OfflineImapState {
				Folders = new List<OfflineImapFolder> (store.GetFolders ()),
				Operations = store.ReadOperations ()
			}, cancellationToken);
		}

		/// <summary>
		/// Reads a bounded page of persisted memberships in UID order, without projecting pending edits.
		/// </summary>
		/// <remarks>
		/// Only continue a cursor against the same frozen copy, mailbox and UIDVALIDITY.
		/// </remarks>
		/// <param name="folder">Stable mailbox key from the manifest.</param>
		/// <param name="after">Last committed UID in this mailbox, or zero at the start.</param>
		/// <param name="limit">Maximum number of memberships.</param>
		/// <param name="cancellationToken">Cancels waiting for the writer or reading rows.</param>
		/// <returns>Detached memberships, or an empty page at the end of the mailbox.</returns>
		public List<OfflineImapMessage> ExportSchema1Page (Guid folder, uint after, int limit, CancellationToken cancellationToken)
		{
			if (limit < 1)
				throw new ArgumentOutOfRangeException (nameof (limit));

			return ReadExport (store => store.ReadExportPage (folder, after, limit, cancellationToken), cancellationToken);
		}

		T ReadExport<T> (Func<OfflineImapDatabase, T> read, CancellationToken cancellationToken)
		{
			gate.Wait (cancellationToken);

			try {
				lock (loadLock) {
					ThrowIfDisposed ();
					if (database is not OfflineImapDatabase sqlite)
						throw new NotSupportedException ("This probe requires the built-in schema 1 reader.");

					return read (sqlite);
				}
			} finally {
				gate.Release ();
			}
		}
	}

	sealed partial class OfflineImapDatabase
	{
		/// <summary>
		/// Seeks past a committed UID, checking the schema 1 membership index against each stored payload.
		/// </summary>
		/// <remarks>
		/// A duplicate UID must not be skipped across a batch boundary. Read one extra index key
		/// and reject a tie. UID-less journal results belong to the manifest, not this stream.
		/// </remarks>
		internal List<OfflineImapMessage> ReadExportPage (Guid folder, uint after, int limit, CancellationToken token)
		{
			using var command = connection.CreateCommand ();
			var messages = new List<OfflineImapMessage> (limit);

			command.CommandText = "SELECT uid,key,(SELECT payload FROM entries WHERE kind=1 AND entries.key=page_members.key)" +
				Members + " AND uid>$after ORDER BY uid,key LIMIT $limit";
			command.Parameters.AddWithValue ("$folder", folder.ToString ("D"));
			command.Parameters.AddWithValue ("$after", (long) after);
			command.Parameters.AddWithValue ("$limit", (long) limit + 1);
			using var reader = command.ExecuteReader ();

			while (reader.Read ()) {
				token.ThrowIfCancellationRequested ();
				long uid = reader.GetInt64 (0);

				if (uid <= after || uid > uint.MaxValue || reader.IsDBNull (2))
					throw new InvalidDataException ("Missing or ambiguous persisted UID in the export fixture.");
				if (messages.Count == limit)
					break;

				var message = Read (reader.GetString (2), OfflineImapJsonContext.Default.OfflineImapMessage);

				if (message.FolderKey != folder || message.Uid != uid || message.Key != Guid.ParseExact (reader.GetString (1), "N"))
					throw new InvalidDataException ("Membership index and payload disagree.");
				messages.Add (message);
				after = message.Uid;
			}

			return messages;
		}
	}
}
