// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;
using MailKit.Search;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Warms one account's semantic index from local storage alone.
	/// </summary>
	/// <remarks>
	/// The cursors only avoid redundant scans during this run. After a restart the
	/// committed text digests, not the cursors, determine which inputs need inference.
	/// Recreate the worker when changing storage modes.
	/// </remarks>
	internal sealed class SemanticIndexer
	{
		const int PageSize = 32;
		readonly Dictionary<(long Folder, uint Validity), long> newest = [];
		readonly Func<string, CancellationToken, IEnumerable<string>> split;
		readonly Func<string, float[]> encode;
		readonly SemanticIndex summaries;
		readonly SemanticIndex? passages;
		readonly Action<int> progress;
		(long Changes, DateTime Bodies)? scanned;
		(Guid Incarnation, long Inventory, long Content)? replicaScanned;

		/// <summary>
		/// Borrows the encoder for this account and reports the number of cached
		/// memberships checked so far in each pass.
		/// </summary>
		internal SemanticIndexer (SemanticIndex index, Func<string, float[]> encode,
			Func<string, CancellationToken, IEnumerable<string>> split, Action<int> progress)
		{
			summaries = index;
			passages = index.Storage == SemanticStorage.Passages ? index.Bodies : null;
			this.encode = encode;
			this.split = split;
			this.progress = progress;
		}

		/// <summary>
		/// Borrows an offline handle for a single read, accepting the active preview
		/// policy. Release the lease before inference to let refreshes change policy.
		/// </summary>
		internal static ImapCacheLease OpenCache (string directory, Guid id, CancellationToken cancellationToken)
		{
			return ImapCacheLease.Acquire (directory, id.ToString ("N"), new OfflineImapSummaryPolicy (), false, cancellationToken);
		}

		/// <summary>
		/// Indexes the page's summaries and any enabled body passages before reporting
		/// progress and pausing briefly for foreground work.
		/// </summary>
		async Task SavePageAsync (IEnumerable<(int Position, string Text)> rows, CachedBody bodies, int count, CancellationToken cancellationToken)
		{
			SemanticSearch.Process (rows, summaries, encode, cancellationToken);

			if (passages != null)
				SemanticSearch.Process (bodies.Passages (split, cancellationToken), passages, encode, cancellationToken);

			progress (count);

			await Task.Delay (20, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Reads immutable archive messages in descending UID order. Advance a folder's
		/// high-water mark only after all of its new pages have committed.
		/// </summary>
		internal async Task UpdateLocalAsync (LocalStore store, CancellationToken cancellationToken)
		{
			int count = 0;

			cancellationToken.ThrowIfCancellationRequested ();

			foreach (var folder in store.GetFolders ()) {
				var key = (folder.Id, folder.UidValidity);
				long previous = newest.GetValueOrDefault (key);
				long first = previous, before = long.MaxValue;

				while (true) {
					cancellationToken.ThrowIfCancellationRequested ();

					var page = store.ReadPage (before, PageSize, folder.Id).TakeWhile (row => row.Uid > previous).ToArray ();

					if (page.Length == 0)
						break;

					var bodies = new CachedBody ();
					var rows = page.Select ((row, i) => (i, SemanticSearch.Summary (row.Subject, row.Preview)));

					if (passages != null) {
						for (int i = 0; i < page.Length; i++)
							bodies.AddLocal (store, i, page[i].EmailId, cancellationToken);
					}

					count += page.Length;
					await SavePageAsync (rows, bodies, count, cancellationToken).ConfigureAwait (false);
					first = Math.Max (first, page[0].Uid);
					before = page[^1].Uid;

					if (page.Length < PageSize)
						break;
				}

				newest[key] = first;
			}
		}

		/// <summary>
		/// Warms the selected replica's index once per logical message, even when multiple
		/// Gmail placements share the same text. Never opens the MailKit cache.
		/// </summary>
		/// <remarks>
		/// The caller owns the store. Each read ends before inference. Only a completed pass
		/// advances the cursor; later inventory or payload changes schedule another pass.
		/// A summary-only index ignores payload changes and never reads MIME content.
		/// </remarks>
		internal async Task UpdateReplicaAsync (OfflineMailStore store, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var stamp = store.ReadImapIndexStamp ();

			if (passages == null)
				stamp.Content = 0;

			if (replicaScanned == stamp)
				return;

			var folders = store.ReadImapHierarchy (cancellationToken)
				.Where (folder => folder.HasInventory && (folder.Attributes & FolderAttributes.NoSelect) == 0)
				.Select (folder => folder.Key).ToArray ();

			if (folders.Length != 0) {
				var snapshot = store.CaptureImapResults (folders, MailSortField.Date, true, cancellationToken: cancellationToken);
				int count = 0;

				for (int start = 0; start < snapshot.Count; start += PageSize) {
					var page = snapshot.ReadRows (start, PageSize, cancellationToken);
					var rows = page.Select (row => (row.Thread.Position, SemanticSearch.Summary (row.Envelope.Subject ?? "(no subject)", row.PreviewText)));
					var bodies = passages == null ? new CachedBody () : CachedBody.ReadReplica (store,
						page.Select (row => (row.Thread.Position, row.MessageKey, row.FolderKey, row.Thread.MembershipKey, row.Thread.UniqueId)).ToArray (), cancellationToken);

					count += page.Count;
					await SavePageAsync (rows, bodies, count, cancellationToken).ConfigureAwait (false);
				}
			}

			replicaScanned = stamp;
		}

		/// <summary>
		/// Checks for new summaries, previews or cached MIME content without creating a
		/// cache for an unsynchronized account. A concurrent update schedules another
		/// pass because only the change stamp from before the scan is remembered.
		/// </summary>
		internal async Task UpdateImapAsync (string directory, Guid id, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (!File.Exists (Path.Combine (directory, "account.db")))
				return;

			var stamp = (ImapCacheLease.Changes (directory), passages == null ? default : Directory.GetLastWriteTimeUtc (Path.Combine (directory, "messages")));
			Guid[] folders;
			int count = 0;

			if (scanned == stamp)
				return;

			using (var lease = OpenCache (directory, id, cancellationToken))
				folders = lease.Account.GetFolders ().Select (folder => folder.Key).ToArray ();

			foreach (var folder in folders) {
				for (int offset = 0; ; offset += PageSize) {
					var bodies = new CachedBody ();
					var rows = new List<(int, string)> ();
					int length;

					using (var lease = OpenCache (directory, id, cancellationToken)) {
						IList<OfflineImapMessageSummary> page;
						var cache = lease.Account;

						try {
							page = cache.GetSummaries (folder, offset, PageSize, SortOrder.Descending);
						} catch (KeyNotFoundException) {
							// The folder was removed between leases.
							break;
						}

						length = page.Count;

						for (int i = 0; i < length; i++) {
							var row = page[i];

							if (row.Envelope == null)
								continue;

							rows.Add ((i, SemanticSearch.Summary (row.Envelope.Subject ?? "(no subject)", row.PreviewText)));

							if (passages != null)
								await bodies.AddImapAsync (cache, i, row.Key, cancellationToken).ConfigureAwait (false);
						}
					}

					if (rows.Count > 0) {
						count += rows.Count;
						await SavePageAsync (rows, bodies, count, cancellationToken).ConfigureAwait (false);
					}

					if (length < PageSize)
						break;
				}
			}

			scanned = stamp;
		}
	}
}
