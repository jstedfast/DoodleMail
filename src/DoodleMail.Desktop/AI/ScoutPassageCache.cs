// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Reuses extracted passages across serialized Scout searches in one window.
	/// </summary>
	/// <remarks>
	/// Never store queries, rankings, folder positions or message text on disk. The
	/// caller rechecks current membership and verifies evidence against the original.
	/// </remarks>
	internal sealed class ScoutPassageCache
	{
		const int Budget = 32 * 1024 * 1024;
		readonly Dictionary<Key, string[]> entries = [];
		readonly Queue<(Key Key, int Size)> order = [];
		int size;

		readonly record struct Key (Guid? Account, Guid Id, Stamp Version, EmbeddingProfile? Profile,
			Guid Incarnation = default, long Generation = 0);

		/// <summary>
		/// Identifies the current IMAP original or reference. Archive bytes are immutable
		/// for an email ID and use the default stamp.
		/// </summary>
		internal readonly record struct Stamp (DateTime Modified, long Length, bool Prefetched);

		/// <summary>
		/// Inventories the pinned offline cache's original references and automatic
		/// downloads once per account per search, without opening any MIME files.
		/// </summary>
		/// <remarks>
		/// A section or preview alone cannot pass Scout's reader verification.
		/// Only MailKit opens the content, including resolving shared blobs.
		/// </remarks>
		internal static Dictionary<Guid, Stamp> Originals (MailAccount account, CancellationToken cancellationToken)
		{
			var directory = new DirectoryInfo (Path.Combine (ImapInbox.DirectoryFor (account), "messages"));
			var originals = new Dictionary<Guid, Stamp> ();

			foreach (var file in directory.EnumerateFiles ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (file.Extension is not (".ref" or ".auto") || !file.Exists ||
					!Guid.TryParseExact (Path.GetFileNameWithoutExtension (file.Name), "N", out var key))
					continue;

				var stamp = new Stamp (file.LastWriteTimeUtc, file.Length, file.Extension == ".auto");

				if (stamp.Prefetched || !originals.ContainsKey (key))
					originals[key] = stamp;
			}

			return originals;
		}

		IEnumerable<(int Position, string Text)> Extract (Key key, CachedBody body,
			Func<string, CancellationToken, IEnumerable<string>> split, CancellationToken cancellationToken)
		{
			var passages = new List<string> ();
			long bytes = 256;

			foreach (var passage in body.Passages (split, cancellationToken)) {
				// Stream unusually large messages without letting one evict the entire cache.
				bytes += 32L + sizeof (char) * (long) passage.Text.Length;
				if (bytes <= Budget / 8)
					passages.Add (passage.Text);

				yield return passage;
			}

			if (bytes > Budget / 8 || passages.Count == 0 || body.MissingImapText || entries.ContainsKey (key))
				yield break;

			while (size + bytes > Budget) {
				var oldest = order.Dequeue ();

				entries.Remove (oldest.Key);
				size -= oldest.Size;
			}

			entries.Add (key, passages.ToArray ());
			order.Enqueue ((key, (int) bytes));
			size += (int) bytes;
		}

		/// <summary>
		/// Reuses passages from the same complete replica original across Gmail placements.
		/// Read misses in one transaction, then split after releasing the database.
		/// </summary>
		/// <remarks>
		/// The returned positions are relative to the sparse original inventory, not the
		/// mailbox. The caller must still verify each shortlisted passage in the reader.
		/// </remarks>
		internal (IEnumerable<(int Position, string Text)> Passages, int Reused) ReadReplica (ReplicaSearch search,
			IReadOnlyList<(ImapListRow Row, long Generation)> originals, EmbeddingProfile? profile,
			Func<string, CancellationToken, IEnumerable<string>> split, CancellationToken cancellationToken)
		{
			var rows = new IEnumerable<(int Position, string Text)>[originals.Count];
			var misses = new List<(int Position, Key Key)> ();
			var items = new List<(Guid, Guid, Guid, UniqueId)> ();

			for (int i = 0; i < originals.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				var (row, generation) = originals[i];
				var key = new Key (search.Store.AccountId, row.MessageKey, default, profile, search.Snapshot.Incarnation, generation);

				if (entries.TryGetValue (key, out var cached)) {
					int position = i;

					rows[i] = cached.Select (text => (position, text));
				} else {
					misses.Add ((i, key));
					items.Add ((row.MessageKey, row.FolderKey, row.Thread.MembershipKey, row.Thread.UniqueId));
				}
			}

			if (items.Count > 0) {
				var page = search.Store.ReadImapText (items, cancellationToken);

				for (int i = 0; i < page.Count; i++) {
					var (position, key) = misses[i];
					var body = new CachedBody ();

					body.AddReplica (position, page[i]);
					rows[position] = Extract (key, body, split, cancellationToken);
				}
			}

			return (rows.SelectMany (row => row), rows.Length - items.Count);
		}

		/// <summary>
		/// Reads only missing bodies under the borrowed lease. Enumerate the returned
		/// passages after releasing it so tokenization and inference cannot block refreshes.
		/// </summary>
		/// <remarks>
		/// Archive copies share an email ID. IMAP keys are account-specific and only
		/// reusable while the original is present in this search's inventory.
		/// </remarks>
		internal async Task<(IEnumerable<(int Position, string Text)> Passages, int Reused)> ReadAsync (
			LocalStore archive, Guid? account, OfflineImapAccount? cache, Dictionary<Guid, Stamp>? originals,
			IReadOnlyList<SearchMembership> page, EmbeddingProfile? profile,
			Func<string, CancellationToken, IEnumerable<string>> split, CancellationToken cancellationToken)
		{
			var rows = new List<IEnumerable<(int Position, string Text)>> (page.Count);
			int reused = 0;

			for (int position = 0; position < page.Count; position++) {
				cancellationToken.ThrowIfCancellationRequested ();

				var id = page[position].Id;
				var key = new Key (account, id, originals == null ? default : originals[id], profile);

				if (entries.TryGetValue (key, out var cached)) {
					int index = position;

					rows.Add (cached.Select (text => (index, text)));
					reused++;
					continue;
				}

				var body = new CachedBody ();

				if (cache == null)
					body.AddLocal (archive, position, key.Id, cancellationToken);
				else
					await body.AddImapAsync (cache, position, key.Id, cancellationToken).ConfigureAwait (false);

				rows.Add (Extract (key, body, split, cancellationToken));
			}

			return (rows.SelectMany (row => row), reused);
		}
	}
}
