// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.Json;
using MailKit;
using MailKit.Net.Imap;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	public sealed partial class OfflineMailStore
	{
		const MessageFlags GmailShared = MessageFlags.Seen | MessageFlags.Flagged;
		const int BatchSize = 2048;

		static MessageIdentityModel GetImapIdentityModel (ImapCapabilities capabilities)
		{
			return capabilities.Contains (ImapCapability.GMailExt1) ? MessageIdentityModel.GmailMessage : MessageIdentityModel.ImapMessage;
		}

		/// <summary>
		/// Looks up the stable key previously assigned to an exact IMAP mailbox name.
		/// </summary>
		/// <remarks>
		/// Includes listed folders and interrupted inventories so a restart can resume with the same key. A name
		/// alone does not prove continuity: synchronization still checks MAILBOXID and UIDVALIDITY.
		/// </remarks>
		/// <param name="name">The full server name, not a localized display name.</param>
		/// <returns>The saved key, or null if the mailbox has not been discovered.</returns>
		public Guid? FindImapFolderKey (string name)
		{
			ArgumentException.ThrowIfNullOrEmpty (name);

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT f.stable FROM replica r LEFT JOIN imap_folders f ON f.name=$name WHERE r.incarnation=$incarnation";
			cmd.Parameters.AddWithValue ("$name", name);
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);

			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The mail replica was replaced.");

			return reader.IsDBNull (0) ? null : reader.GetGuid (0);
		}

		// An expunge followed by an arrival can leave both Count and UIDVALIDITY unchanged.
		sealed class Selection : IDisposable
		{
			readonly IMailFolder folder;
			bool changed;

			/// <summary>
			/// Observes a borrowed folder for the lifetime of one inventory refresh.
			/// </summary>
			internal Selection (IMailFolder folder)
			{
				this.folder = folder;
				folder.CountChanged += Changed;
				folder.MessageExpunged += Changed;
				folder.MessagesVanished += Changed;
				folder.Closed += Changed;
				folder.UidValidityChanged += Changed;
			}

			void Changed (object? sender, EventArgs args)
			{
				changed = true;
			}

			/// <summary>
			/// Rejects responses that no longer describe the selected mailbox snapshot.
			/// </summary>
			internal void Check (uint validity, int count)
			{
				if (changed || !folder.IsOpen || folder.UidValidity != validity || folder.Count != count)
					throw new InvalidOperationException ("The selected IMAP inventory changed during synchronization.");
			}

			/// <summary>
			/// Stops observing the selection without closing the caller's folder.
			/// </summary>
			public void Dispose ()
			{
				folder.CountChanged -= Changed;
				folder.MessageExpunged -= Changed;
				folder.MessagesVanished -= Changed;
				folder.Closed -= Changed;
				folder.UidValidityChanged -= Changed;
			}
		}

		/// <summary>
		/// Refreshes one selected mailbox's UID inventory, summaries, flags, keywords and Gmail labels.
		/// </summary>
		/// <remarks>
		/// The caller owns the authenticated connection and serializes access to the selected folder.
		/// Enable <see cref="ImapFeatures.QuickResync"/> immediately after authentication to use QRESYNC.
		/// On servers with modification sequences, the store reselects with the current access mode
		/// to get a command-boundary checkpoint. A rejected QRESYNC selection is retried without
		/// QRESYNC. CONDSTORE alone needs a UID inventory to detect removals; without modification
		/// sequences the store also refreshes every occurrence's mutable state.
		/// Network requests run outside write transactions. Each verified batch survives interruption,
		/// but the folder remains incomplete until the last batch and its checkpoint commit together.
		/// Retry an incomplete refresh with a new UID SEARCH and unconditional mutable-state fetch.
		/// Gmail arrivals reuse summaries by verified X-GM-MSGID across mailboxes. Arrival dates,
		/// flags and modification sequences are always observed in the selected mailbox.
		/// This reads confirmed server state only and never sends local changes.
		/// </remarks>
		/// <param name="folderKey">The account's stable local key for this mailbox, not its current path.</param>
		/// <param name="folder">An open IMAP folder belonging to this account.</param>
		/// <param name="capabilities">The selected folder's authenticated IMAP server capabilities.</param>
		/// <param name="cancellationToken">Cancels network work or rolls back the current uncommitted batch.</param>
		/// <returns>A task that completes after the full inventory has been accounted for.</returns>
		public async Task SynchronizeImapFolderAsync (Guid folderKey, IMailFolder folder, ImapCapabilities capabilities,
			CancellationToken cancellationToken = default)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (folderKey, Guid.Empty);
			ArgumentNullException.ThrowIfNull (folder);
			ArgumentNullException.ThrowIfNull (capabilities);

			cancellationToken.ThrowIfCancellationRequested ();

			if (!folder.IsOpen || folder.UidValidity == 0)
				throw new InvalidOperationException ("Select the IMAP folder before synchronizing it.");

			var identityModel = GetImapIdentityModel (capabilities);
			using var db = Open ();
			var (revision, previous, filingCurrent) = ReadCheckpoint (db, folderKey, folder, capabilities);
			QuickChanges? quick = null;

			// HighestModSeq on a long-lived selection may just be the largest FETCH seen.
			// Only a fresh SELECT/EXAMINE boundary can certify the next checkpoint.
			if (previous.Validity == folder.UidValidity && previous.HighestModSeq != 0 && previous.UidNext.HasValue &&
				folder.Supports (FolderFeature.QuickResync)) {
				var access = folder.Access;

				quick = new QuickChanges ();

				try {
					await quick.SelectAsync (folder, previous, cancellationToken).ConfigureAwait (false);
				} catch (ImapCommandException) {
					// A tagged NO/BAD deselects the mailbox, including its previous access mode.
					quick = null;
					await folder.OpenAsync (access, cancellationToken).ConfigureAwait (false);
				}
			} else if (capabilities.Contains (ImapCapability.CondStore) || folder.Supports (FolderFeature.ModSequences)) {
				await folder.OpenAsync (folder.Access, cancellationToken).ConfigureAwait (false);
			}

			if (!folder.IsOpen || folder.UidValidity == 0)
				throw new InvalidOperationException ("The server did not confirm the selected IMAP generation.");

			var current = new FolderVersion (folder.UidValidity, folder.Supports (FolderFeature.ModSequences) ? folder.HighestModSeq : 0,
				folder.UidNext?.Id, folder.Count);

			if (current.Validity != previous.Validity || current.HighestModSeq == 0)
				quick = null;

			if (filingCurrent && quick is { IsEmpty: true } && current == previous && current.UidNext.HasValue) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (ReadCheckpoint (db, folderKey, folder, capabilities) != (revision, previous, true))
					throw new InvalidOperationException ("The replica changed during IMAP selection.");

				return;
			}

			using var selection = new Selection (folder);
			long mailbox = BeginInventory (db, folderKey, folder, identityModel, capabilities, revision);
			var changes = await GetChangesAsync (db, mailbox, folder, previous, current, quick, selection, cancellationToken).ConfigureAwait (false);
			var fields = MutableFields (identityModel, current);
			long remaining = (long) changes.Removed.Count + changes.Refresh.Count + changes.Arrivals.Count;

			revision++;

			if (remaining == 0)
				CommitPage (db, mailbox, revision, current, [], [], true, identityModel, cancellationToken);

			foreach (var removed in changes.Removed.Chunk (BatchSize)) {
				remaining -= removed.Length;
				CommitPage (db, mailbox, revision++, current, removed, [], remaining == 0, identityModel, cancellationToken);
			}

			bool reuse = identityModel == MessageIdentityModel.GmailMessage && changes.Arrivals.Count != 0 && HasGmailMessages (db);
			var refresh = new FetchRequest (fields) { ChangedSince = changes.ChangedSince };
			var arrival = reuse ? new FetchRequest (fields | MessageSummaryItems.InternalDate) :
				SummaryRequest (fields | MessageSummaryItems.InternalDate, capabilities);

			foreach (var (uids, request) in new[] { (changes.Refresh, refresh), (changes.Arrivals, arrival) }) {
				foreach (var batch in uids.Chunk (BatchSize)) {
					var fetched = await folder.FetchAsync (batch, request, cancellationToken).ConfigureAwait (false);
					var page = fetched.OrderBy (row => row.UniqueId.Id).ToArray ();

					selection.Check (current.Validity, current.Count);
					ValidatePage (current, batch, request, page, identityModel, quick);
					var summaries = reuse && request == arrival
						? await FetchGmailSummariesAsync (db, folder, capabilities, current, selection, page, cancellationToken).ConfigureAwait (false)
						: null;

					remaining -= batch.Length;

					if (page.Length != 0 || remaining == 0)
						CommitPage (db, mailbox, revision++, current, [], page, remaining == 0, identityModel, cancellationToken, summaries);
				}
			}
		}

		static MessageSummaryItems MutableFields (MessageIdentityModel identityModel, FolderVersion current)
		{
			var fields = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags;

			if (identityModel == MessageIdentityModel.GmailMessage)
				fields |= MessageSummaryItems.GMailMessageId | MessageSummaryItems.GMailThreadId | MessageSummaryItems.GMailLabels;

			if (current.HighestModSeq != 0)
				fields |= MessageSummaryItems.ModSeq;

			return fields;
		}

		static void ValidatePage (FolderVersion current, UniqueId[] batch, FetchRequest request, IMessageSummary[] page,
			MessageIdentityModel identityModel, QuickChanges? quick, bool allowMissing = false)
		{
			int index = 0;

			if (!allowMissing && request.ChangedSince == null && page.Length != batch.Length)
				throw new InvalidDataException ("Incomplete IMAP FETCH; refresh the UID inventory.");

			foreach (var row in page) {
				while (index < batch.Length && batch[index].Id < row.UniqueId.Id)
					index++;

				if (index == batch.Length || batch[index++].Id != row.UniqueId.Id || row.UniqueId.Validity != current.Validity ||
					row.Flags == null || (row.Fields & request.Items) != request.Items ||
					((request.Items & MessageSummaryItems.InternalDate) != 0 && row.InternalDate == null) ||
					((request.Items & MessageSummaryItems.Envelope) != 0 && !HasSummary (row, request)) ||
					(current.HighestModSeq != 0 && row.ModSeq is null or 0) ||
					(identityModel == MessageIdentityModel.GmailMessage &&
						(row.GMailMessageId == null || row.GMailThreadId == null || row.GMailLabels == null)))
					throw new InvalidDataException ("IMAP FETCH did not supply the requested UID and complete fields.");

				quick?.CheckVersion (row);
			}
		}

		long BeginInventory (SqliteConnection db, Guid key, IMailFolder folder, MessageIdentityModel identityModel,
			ImapCapabilities capabilities, long revision)
		{
			using var tx = db.BeginTransaction ();
			using var stamp = Command (tx, """
				UPDATE replica SET identity_model=$model,revision=revision+1,last_inventory=revision+1
				WHERE incarnation=$incarnation AND revision=$revision AND (identity_model IS NULL OR identity_model=$model)
				""");
			using var bind = Command (tx, """
				INSERT INTO imap_folders(stable,name,mailbox_id,validity,complete,gmail_label,drafts)
				VALUES ($key,$name,$id,$validity,0,$label,$drafts)
				ON CONFLICT(stable) DO UPDATE SET validity=excluded.validity,complete=0,gmail_label=excluded.gmail_label,drafts=excluded.drafts,
					highest_modseq=NULL,uidnext=NULL,synchronized_count=NULL,mailbox_id=coalesce(mailbox_id,excluded.mailbox_id)
				WHERE name=excluded.name AND validity<=excluded.validity
					AND (mailbox_id IS NULL OR excluded.mailbox_id IS NULL OR mailbox_id=excluded.mailbox_id)
				RETURNING id
				""");

			stamp.Parameters.AddWithValue ("$model", (int) identityModel);
			stamp.Parameters.AddWithValue ("$incarnation", incarnation);
			stamp.Parameters.AddWithValue ("$revision", revision);

			if (stamp.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The replica changed during IMAP selection.");

			bind.Parameters.AddWithValue ("$key", key);
			bind.Parameters.AddWithValue ("$name", folder.FullName);
			bind.Parameters.AddWithValue ("$id", (object?) folder.Id ?? DBNull.Value);
			bind.Parameters.AddWithValue ("$validity", folder.UidValidity);
			bind.Parameters.AddWithValue ("$drafts", (folder.Attributes & FolderAttributes.Drafts) != 0);
			bind.Parameters.AddWithValue ("$label", identityModel == MessageIdentityModel.GmailMessage ?
				(object?) GmailFolderLabel (folder) ?? DBNull.Value : DBNull.Value);

			if (bind.ExecuteScalar () is not long mailbox)
				throw new InvalidOperationException ("The IMAP mailbox or UIDVALIDITY binding is stale.");

			using var support = Command (tx, """
				INSERT INTO imap_filing_support(folder,attributes,uidplus,move) VALUES ($folder,$attributes,$uidplus,$move)
				ON CONFLICT(folder) DO UPDATE SET attributes=excluded.attributes,uidplus=excluded.uidplus,move=excluded.move
				""");

			support.Parameters.AddWithValue ("$folder", mailbox);
			BindFilingSupport (support, folder, capabilities);
			support.ExecuteNonQuery ();

			using var hierarchy = Command (tx, """
				INSERT INTO imap_hierarchy(folder,separator,attributes) VALUES ($folder,$separator,$attributes)
				ON CONFLICT(folder) DO UPDATE SET separator=excluded.separator,attributes=excluded.attributes
				WHERE separator<>excluded.separator OR attributes<>excluded.attributes
				""");

			hierarchy.Parameters.AddWithValue ("$folder", mailbox);
			hierarchy.Parameters.AddWithValue ("$separator", (int) folder.DirectorySeparator);
			hierarchy.Parameters.AddWithValue ("$attributes", (int) folder.Attributes);
			hierarchy.ExecuteNonQuery ();
			tx.Commit ();

			return mailbox;
		}

		void CommitPage (SqliteConnection db, long mailbox, long revision, FolderVersion current, uint[] removed,
			IMessageSummary[] page, bool last, MessageIdentityModel identityModel, CancellationToken cancellationToken,
			IReadOnlyDictionary<string, IMessageSummary>? summaries = null)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			using var tx = db.BeginTransaction ();

			// Another folder can change the same Gmail message. Reject the entire stale response.
			AdvanceRevision (tx, revision, inventory: true);

			if (removed.Length != 0) {
				using var retire = Command (tx, """
					UPDATE imap_members SET retired=1 WHERE folder=$folder AND validity=$validity AND retired=0
						AND uid IN (SELECT value FROM json_each($uids))
					""");

				retire.Parameters.AddWithValue ("$folder", mailbox);
				retire.Parameters.AddWithValue ("$validity", current.Validity);
				retire.Parameters.AddWithValue ("$uids", JsonSerializer.Serialize (Array.ConvertAll (removed, uid => (long) uid), StorageJson.Default.Int64Array));

				if (retire.ExecuteNonQuery () != removed.Length)
					throw new InvalidDataException ("The IMAP removal set no longer matches the replica.");
			}

			if (page.Length != 0)
				WriteSummaries (tx, mailbox, current, page, identityModel, cancellationToken, summaries);

			if (last) {
				using var complete = Command (tx, """
					UPDATE imap_folders SET complete=1,highest_modseq=$highest,uidnext=$next,synchronized_count=$count
					WHERE id=$folder AND validity=$validity
					""");

				complete.Parameters.AddWithValue ("$folder", mailbox);
				complete.Parameters.AddWithValue ("$validity", current.Validity);
				complete.Parameters.AddWithValue ("$highest", current.HighestModSeq == 0 ? DBNull.Value : current.HighestModSeq.ToString ("X16", CultureInfo.InvariantCulture));
				complete.Parameters.AddWithValue ("$next", (object?) current.UidNext ?? DBNull.Value);
				complete.Parameters.AddWithValue ("$count", current.Count);

				if (complete.ExecuteNonQuery () != 1)
					throw new InvalidOperationException ("The IMAP generation changed before completion.");
			}

			if (removed.Length != 0 || (last && identityModel == MessageIdentityModel.GmailMessage))
				ReconcileMemberships (tx, identityModel, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();
			tx.Commit ();
		}

		static int WriteSummaries (SqliteTransaction tx, long mailbox, FolderVersion current, IMessageSummary[] page,
			MessageIdentityModel identityModel, CancellationToken cancellationToken, IReadOnlyDictionary<string, IMessageSummary>? summaries = null)
		{
			using var find = Command (tx, """
				SELECT p.id,p.message,p.retired,g.remote,p.modseq FROM imap_members p LEFT JOIN gmail g ON g.message=p.message
				WHERE p.folder=$folder AND p.validity=$validity AND p.uid=$uid
				""");
			using var lookup = Command (tx, "SELECT message FROM gmail WHERE remote=$remote");
			using var create = new SummaryWriter (tx);
			using var share = Command (tx, """
				INSERT INTO gmail(message,remote,thread,flags) VALUES($message,$remote,$thread,$flags)
				ON CONFLICT(message) DO UPDATE SET thread=excluded.thread,flags=excluded.flags
				WHERE thread<>excluded.thread OR flags<>excluded.flags
				""");
			using var insert = Command (tx, """
				INSERT INTO imap_members(stable,folder,validity,uid,message,received,flags,modseq)
				VALUES(coalesce((SELECT result FROM imap_filings WHERE destination=$folder AND validity=$validity
					AND uid=$uid AND discarded=0),$key),$folder,$validity,$uid,$message,$received,$flags,$modseq) RETURNING id
				""");
			using var update = Command (tx, """
				UPDATE imap_members SET flags=$flags,modseq=$modseq WHERE id=$member AND (flags<>$flags OR modseq IS NOT $modseq)
				""");
			using var labels = Command (tx, """
				DELETE FROM gmail_labels WHERE message=$owner AND name NOT IN (SELECT value FROM json_each($names));
				INSERT INTO gmail_labels SELECT $owner,value FROM json_each($names) WHERE true ON CONFLICT DO NOTHING;
				""");
			using var keywords = Command (tx, """
				DELETE FROM imap_keywords WHERE member=$owner AND name NOT IN (SELECT value FROM json_each($names));
				INSERT INTO imap_keywords SELECT $owner,value FROM json_each($names) WHERE true ON CONFLICT DO NOTHING;
				""");

			find.Parameters.AddWithValue ("$folder", mailbox);
			find.Parameters.AddWithValue ("$validity", current.Validity);
			var uid = find.Parameters.Add ("$uid", SqliteType.Integer);
			var remote = lookup.Parameters.Add ("$remote", SqliteType.Text);
			int added = 0;

			foreach (var row in page) {
				cancellationToken.ThrowIfCancellationRequested ();

				string? id = identityModel == MessageIdentityModel.GmailMessage ? row.GMailMessageId?.ToString ("X16", CultureInfo.InvariantCulture) : null;
				string? modseq = current.HighestModSeq == 0 ? null : row.ModSeq?.ToString ("X16", CultureInfo.InvariantCulture);
				var flags = row.Flags!.Value;
				long member = 0, message = 0;

				uid.Value = row.UniqueId.Id;

				using (var reader = find.ExecuteReader ()) {
					if (reader.Read ()) {
						member = reader.GetInt64 (0);
						message = reader.GetInt64 (1);

						if (reader.GetBoolean (2) || (reader.IsDBNull (3) ? null : reader.GetString (3)) != id)
							throw new InvalidDataException ("A retired or conflicting IMAP UID was returned.");

						if (modseq != null && !reader.IsDBNull (4) && string.CompareOrdinal (modseq, reader.GetString (4)) < 0)
							throw new InvalidDataException ("An IMAP membership's MODSEQ regressed.");
					}
				}

				if (member == 0 && row.InternalDate == null)
					throw new InvalidDataException ("Cannot apply a flag refresh to an unknown IMAP occurrence.");

				if (message == 0 && id != null) {
					remote.Value = id;

					if (lookup.ExecuteScalar () is long shared)
						message = shared;
				}

				if (message == 0) {
					var summary = id != null && summaries != null ? summaries[id] : row;

					message = create.Insert (summary, cancellationToken);
				}

				if (id != null) {
					share.Parameters.Clear ();
					share.Parameters.AddWithValue ("$message", message);
					share.Parameters.AddWithValue ("$remote", id);
					share.Parameters.AddWithValue ("$thread", row.GMailThreadId!.Value.ToString ("X16", CultureInfo.InvariantCulture));
					share.Parameters.AddWithValue ("$flags", (int) (flags & GmailShared));
					share.ExecuteNonQuery ();
					ReplaceNames (labels, message, row.GMailLabels!);
					flags &= ~GmailShared;
				}

				if (member == 0) {
					insert.Parameters.Clear ();
					insert.Parameters.AddWithValue ("$folder", mailbox);
					insert.Parameters.AddWithValue ("$validity", current.Validity);
					insert.Parameters.AddWithValue ("$key", Guid.CreateVersion7 ());
					insert.Parameters.AddWithValue ("$uid", row.UniqueId.Id);
					insert.Parameters.AddWithValue ("$message", message);
					insert.Parameters.AddWithValue ("$received", row.InternalDate!.Value.UtcTicks);
					insert.Parameters.AddWithValue ("$flags", (int) flags);
					insert.Parameters.AddWithValue ("$modseq", (object?) modseq ?? DBNull.Value);
					member = (long) insert.ExecuteScalar ()!;
					added++;
				} else {
					update.Parameters.Clear ();
					update.Parameters.AddWithValue ("$member", member);
					update.Parameters.AddWithValue ("$flags", (int) flags);
					update.Parameters.AddWithValue ("$modseq", (object?) modseq ?? DBNull.Value);
					update.ExecuteNonQuery ();
				}

				ReplaceNames (keywords, member, row.Keywords);
			}

			return added;
		}

		static void ReplaceNames (SqliteCommand cmd, long owner, IEnumerable<string> names)
		{
			cmd.Parameters.Clear ();
			cmd.Parameters.AddWithValue ("$owner", owner);
			cmd.Parameters.AddWithValue ("$names", JsonSerializer.Serialize (names.ToArray (), StorageJson.Default.StringArray));
			cmd.ExecuteNonQuery ();
		}
	}
}
