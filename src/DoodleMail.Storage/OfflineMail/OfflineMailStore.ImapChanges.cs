// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	public sealed partial class OfflineMailStore
	{
		readonly record struct FolderVersion (uint Validity, ulong HighestModSeq, uint? UidNext, int Count);

		(long Revision, FolderVersion Version, bool FilingCurrent) ReadCheckpoint (SqliteConnection db, Guid key, IMailFolder folder, ImapCapabilities capabilities)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				SELECT r.revision,f.validity,f.highest_modseq,f.uidnext,f.synchronized_count,s.folder IS NOT NULL FROM replica r
				LEFT JOIN imap_folders f ON f.stable=$key AND f.complete=1 AND f.name=$name
					AND f.mailbox_id IS $id
				LEFT JOIN imap_filing_support s ON s.folder=f.id AND s.attributes=$attributes AND s.uidplus=$uidplus AND s.move=$move
				WHERE r.incarnation=$incarnation AND (r.identity_model IS NULL OR r.identity_model=$model)
				""";
			cmd.Parameters.AddWithValue ("$key", key);
			cmd.Parameters.AddWithValue ("$name", folder.FullName);
			cmd.Parameters.AddWithValue ("$id", (object?) folder.Id ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);
			cmd.Parameters.AddWithValue ("$model", (int) GetImapIdentityModel (capabilities));
			BindFilingSupport (cmd, folder, capabilities);
			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The replica or its IMAP identity model changed.");

			if (reader.IsDBNull (1) || reader.IsDBNull (4))
				return (reader.GetInt64 (0), default, false);

			var version = new FolderVersion ((uint) reader.GetInt64 (1), ReadUnsigned (reader, 2) ?? 0,
				reader.IsDBNull (3) ? null : (uint) reader.GetInt64 (3), reader.GetInt32 (4));

			return (reader.GetInt64 (0), version, reader.GetBoolean (5));
		}

		static HashSet<uint> ReadKnownUids (SqliteConnection db, long mailbox, uint validity, CancellationToken cancellationToken, IEnumerable<long>? subset = null)
		{
			using var cmd = db.CreateCommand ();
			var known = new HashSet<uint> ();

			cmd.CommandText = "SELECT uid FROM imap_members WHERE folder=$folder AND validity=$validity AND retired=0";
			cmd.Parameters.AddWithValue ("$folder", mailbox);
			cmd.Parameters.AddWithValue ("$validity", validity);

			if (subset == null) {
				ReadUids (cmd, known, cancellationToken);
			} else {
				cmd.CommandText += " AND uid IN (SELECT value FROM json_each($uids))";
				var ids = cmd.Parameters.Add ("$uids", SqliteType.Text);

				foreach (var batch in subset.Chunk (BatchSize)) {
					cancellationToken.ThrowIfCancellationRequested ();
					ids.Value = JsonSerializer.Serialize (batch, StorageJson.Default.Int64Array);
					ReadUids (cmd, known, cancellationToken);
				}
			}

			return known;
		}

		static void ReadUids (SqliteCommand cmd, HashSet<uint> known, CancellationToken cancellationToken)
		{
			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();
				known.Add ((uint) reader.GetInt64 (0));
			}
		}

		// QRESYNC reports flags but not necessarily Gmail fields. The complete follow-up
		// observation for the same UID must be at least as recent as the change notification.
		sealed class QuickChanges
		{
			readonly List<IList<UniqueId>> vanished = new List<IList<UniqueId>> ();
			readonly Dictionary<uint, ulong> reported = new Dictionary<uint, ulong> ();
			bool invalid;

			/// <summary>
			/// Gets whether the reselect reported neither changed UIDs nor removals.
			/// </summary>
			internal bool IsEmpty {
				get { return !invalid && vanished.Count == 0 && reported.Count == 0; }
			}

			void OnVanished (object? sender, MessagesVanishedEventArgs args)
			{
				if (!args.Earlier)
					invalid = true;

				vanished.Add (args.UniqueIds);
			}

			void OnFetched (object? sender, MessageSummaryFetchedEventArgs args)
			{
				var uid = args.Message.UniqueId;

				if (uid.IsValid && args.Message.ModSeq is > 0)
					reported[uid.Id] = Math.Max (reported.GetValueOrDefault (uid.Id), args.Message.ModSeq.Value);
				else
					invalid = true;
			}

			/// <summary>
			/// Rejects older observations of a reported UID even if the inventory needed a new SEARCH.
			/// </summary>
			internal void CheckVersion (IMessageSummary row)
			{
				if (reported.TryGetValue (row.UniqueId.Id, out ulong version) && row.ModSeq < version)
					throw new InvalidDataException ("IMAP FETCH returned older state than the QRESYNC notification.");
			}

			/// <summary>
			/// Reselects the caller's mailbox with its committed version, omitting the potentially huge known-UID list.
			/// </summary>
			internal async Task SelectAsync (IMailFolder folder, FolderVersion version, CancellationToken cancellationToken)
			{
				folder.MessagesVanished += OnVanished;
				folder.MessageSummaryFetched += OnFetched;

				try {
					await folder.OpenAsync (folder.Access, version.Validity, version.HighestModSeq, Array.Empty<UniqueId> (), cancellationToken).ConfigureAwait (false);
				} finally {
					folder.MessagesVanished -= OnVanished;
					folder.MessageSummaryFetched -= OnFetched;
				}
			}

			/// <summary>
			/// Accepts only a delta that accounts for the selected UID window. Otherwise the caller reconciles from SEARCH.
			/// </summary>
			internal ImapChanges? Reconcile (SqliteConnection db, long mailbox, FolderVersion previous, FolderVersion current, CancellationToken cancellationToken)
			{
				if (invalid || IsEmpty || current.HighestModSeq <= previous.HighestModSeq ||
					previous.UidNext is not uint start || current.UidNext is not uint end || end < start)
					return null;

				// Look up just the delta for small changes. A compressed VANISHED set can span
				// the entire UID space; intersect large ranges with our rows instead of expanding them.
				long size = reported.Count + vanished.Sum (set => (long) set.Count);
				var subset = size < previous.Count
					? reported.Keys.Select (uid => (long) uid).Concat (vanished.SelectMany (set => set).Select (uid => (long) uid.Id))
					: null;
				var known = ReadKnownUids (db, mailbox, current.Validity, cancellationToken, subset);
				var changes = new ImapChanges ();

				if (subset == null && known.Count != previous.Count)
					return null;

				if (vanished.Count != 0) {
					foreach (uint uid in known) {
						cancellationToken.ThrowIfCancellationRequested ();

						if (vanished.Any (set => set.Contains (new UniqueId (uid))))
							changes.Removed.Add (uid);
					}
				}

				foreach (uint uid in reported.Keys.Order ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (uid >= end || vanished.Any (set => set.Contains (new UniqueId (uid))))
						return null;

					var id = new UniqueId (current.Validity, uid);

					if (known.Contains (uid))
						changes.Refresh.Add (id);
					else if (uid >= start)
						changes.Arrivals.Add (id);
					else
						return null;
				}

				if ((long) previous.Count - changes.Removed.Count + changes.Arrivals.Count != current.Count ||
					(start != end && changes.Arrivals.Count == 0))
					return null;

				return changes;
			}
		}

		sealed class ImapChanges
		{
			internal readonly List<UniqueId> Arrivals = new List<UniqueId> ();
			internal readonly List<UniqueId> Refresh = new List<UniqueId> ();
			internal readonly List<uint> Removed = new List<uint> ();
			internal ulong? ChangedSince;
		}

		static async Task<ImapChanges> GetChangesAsync (SqliteConnection db, long mailbox, IMailFolder folder, FolderVersion previous,
			FolderVersion current, QuickChanges? quick, Selection selection, CancellationToken cancellationToken)
		{
			bool incremental = previous.Validity == current.Validity && previous.HighestModSeq != 0 &&
				current.HighestModSeq >= previous.HighestModSeq;

			if (incremental && quick?.Reconcile (db, mailbox, previous, current, cancellationToken) is ImapChanges delta)
				return delta;

			// CONDSTORE alone does not report expunges. Reconcile the full UID inventory,
			// even when the count is unchanged. Never derive removals from a sparse FETCH.
			var changes = new ImapChanges ();
			var known = ReadKnownUids (db, mailbox, current.Validity, cancellationToken);
			var inventory = await folder.SearchAsync (SearchQuery.All, cancellationToken).ConfigureAwait (false);
			uint last = 0;

			incremental &= known.Count == previous.Count;
			selection.Check (current.Validity, inventory.Count);

			foreach (var uid in inventory.OrderBy (uid => uid.Id)) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (uid.Id <= last || uid.Validity != current.Validity)
					throw new InvalidDataException ("Invalid UID inventory for the selected IMAP generation.");

				last = uid.Id;

				if (known.Remove (uid.Id))
					changes.Refresh.Add (uid);
				else
					changes.Arrivals.Add (uid);
			}

			changes.Removed.AddRange (known);

			if (incremental && quick == null) {
				if (current.HighestModSeq > previous.HighestModSeq)
					changes.ChangedSince = previous.HighestModSeq;
				else if (current == previous && current.UidNext.HasValue && changes.Arrivals.Count == 0 && changes.Removed.Count == 0)
					changes.Refresh.Clear ();
			}

			return changes;
		}
	}
}
