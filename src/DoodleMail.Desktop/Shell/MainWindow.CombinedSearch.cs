// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using System.Diagnostics;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		Location MessageFolder {
			get { return (Messages.SelectedItem as SearchHit)?.Folder ?? location; }
		}

		static IFolderEntry Membership (IFolderEntry row)
		{
			return row is SearchHit hit ? hit.Entry : row;
		}

		SearchHit[] SelectedHits ()
		{
			if (Messages.ItemsSource is not SearchHit[] hits)
				return [];

			if (Messages.SelectedResult != null)
				return hits;

			if (Messages.SelectedRanges is { Length: > 0 } ranges)
				return ranges.SelectMany (range => hits[range.Start..range.End]).ToArray ();

			return Messages.CaptureSelectedMessages ().Cast<SearchHit> ().ToArray ();
		}

		// Exhaust each snapshot before borrowing the reader connection for a different account.
		static async Task<SearchHit[]> ReadMatchesAsync (Location target, string path, FolderResult result, CancellationToken token)
		{
			var hits = new SearchHit[result.Count];

			for (int start = 0; start < hits.Length; start += PageSize) {
				int length = Math.Min (PageSize, hits.Length - start);
				var page = await result.ReadRangeAsync (start, length, token).ConfigureAwait (false);

				for (int i = start; i < start + length; i++) {
					if (!page.TryGetValue (i, out var item) || item is not IFolderEntry row)
						throw new MailboxPositionsChangedException ();

					hits[i] = new SearchHit (target, path, row);
				}
			}

			return hits;
		}

		async Task ShowCombinedAsync (FolderSearch state, IEnumerable<IReadOnlyList<SearchHit>> folders, CancellationToken token)
		{
			var matches = await Task.Run (() => SearchHit.Sort (folders.SelectMany (batch => batch), state.Query), token);

			token.ThrowIfCancellationRequested ();
			if (search != state)
				return;

			if (state.Count == 0 && matches.Length > 0)
				state.Timing.Mark ("first-results", returned: matches.Length);

			state.Cached = new FolderResult (matches.Length, (start, count, stop) => {
				stop.ThrowIfCancellationRequested ();
				return Task.FromResult<IReadOnlyDictionary<int, object>> (Enumerable.Range (start, count).ToDictionary (i => i, i => (object) matches[i]));
			});

			Messages.ShowSearchHits (matches);
			Status.Text = FolderListStatus (state);
		}

		async Task<bool> SearchCombinedCacheAsync (FolderSearch state, Location target, string path, FolderQuery query, ImapFolderSource remote,
			Dictionary<Location, IReadOnlyList<SearchHit>> results, Stopwatch interval, CancellationToken token)
		{
			var batches = new ConcurrentQueue<InboxRow[]> ();
			var hits = new List<SearchHit> ();
			int examined = 0;

			results[target] = hits;

			var scan = remote.SearchCachedAsync (query, (count, rows) => {
				if (rows.Length != 0)
					batches.Enqueue (rows);

				Volatile.Write (ref examined, count);
			}, token);

			// Coalesce progress even when a single folder takes several seconds to scan.
			do {
				if (!scan.IsCompleted)
					await Task.WhenAny (scan, Task.Delay (250, token));

				while (batches.TryDequeue (out var batch)) {
					foreach (var row in batch)
						hits.Add (new SearchHit (target, path, row));
				}

				if (token.IsCancellationRequested || search != state)
					break;

				if (!interval.IsRunning || interval.ElapsedMilliseconds >= 250) {
					if (results.Values.Sum (rows => rows.Count) > state.Count) {
						await ShowCombinedAsync (state, results.Values, token);
						interval.Restart ();
					}

					if (!scan.IsCompleted)
						Messages.SetSearchFeedback ($"Searching cached mail · {state.Count:N0} matches · {Volatile.Read (ref examined):N0} checked in this folder", true);
				}
			} while (!scan.IsCompleted || !batches.IsEmpty);

			return await scan;
		}

		void QueueCombinedSearch (FolderSearch state, IReadOnlySet<Location>? changedFolders)
		{
			var folders = FolderTree.SearchFolders (state.Target, state.Area, state.Query).ToArray ();
			bool missingAccounts = state.Area.Scope == SearchScope.AllAccounts && FolderTree.HasUnlistedAccounts (notificationAccounts, state.Query);
			var request = searchRequest = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var token = request.Token;

			Messages.SetSearchFeedback ($"Searching {folders.Length:N0} folders...", true);
			Status.Text = "Searching cached mail...";
			UpdateFilingButtons ();

			QueueFolderWork (async previous => {
				using var context = state.Timing.Activate ();
				var results = new Dictionary<Location, IReadOnlyList<SearchHit>> ();
				var interval = new Stopwatch ();
				var pending = new List<(Location Target, string Path, FolderQuery Query, ImapFolderSource Source)> ();
				var failures = new List<string> ();

				try {
					await previous;

					foreach (var (target, path, query) in folders) {
						token.ThrowIfCancellationRequested ();

						IFolderSource? source = null;

						try {
							source = GetFolderSource (target);

							if (source is ImapFolderSource remote) {
								if (query.CanSearchCache) {
									bool complete = await SearchCombinedCacheAsync (state, target, path, query, remote, results, interval, token);

									if (complete && changedFolders?.Contains (target) != true)
										continue;
								}

								pending.Add ((target, path, query, remote));
							} else {
								if (!query.CanSearchCache)
									throw new NotSupportedException (query.Unsupported ?? "Fuzzy search requires an IMAP server.");

								var result = await source.QueryCachedAsync (query, token);

								results[target] = await ReadMatchesAsync (target, path, result, token);

								if (results[target].Count > 0 && (!interval.IsRunning || interval.ElapsedMilliseconds >= 250)) {
									await ShowCombinedAsync (state, results.Values, token);
									interval.Restart ();
								}
							}
						} catch (Exception ex) when (!token.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
							if (source is ImapFolderSource remote) {
								state.Timing.Mark ("cache-search-failed");
								pending.Add ((target, path, query, remote));
							} else {
								failures.Add ($"{path}: {ex.Message}");
							}
						}
					}

					if (state.Cached == null || results.Values.Sum (rows => rows.Count) != state.Count)
						await ShowCombinedAsync (state, results.Values, token);

					state.Timing.Mark ("cached-results", returned: state.Count);

					int remaining = pending.Count;
					bool changed = false;

					foreach (var account in pending.GroupBy (item => item.Target.Account!.Id)) {
						token.ThrowIfCancellationRequested ();

						try {
							var first = account.First ().Target;
							var client = await Task.Run (() => SearchClientAsync (first, token), token);

							await SynchronizeFlagChangesAsync (first, client, token);
						} catch (Exception ex) when (!token.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
							failures.AddRange (account.Select (item => $"{item.Path}: {ex.Message}"));
							remaining -= account.Count ();
							continue;
						}

						foreach (var (target, path, query, remote) in account) {
							token.ThrowIfCancellationRequested ();
							Messages.SetSearchFeedback ($"Checking IMAP: {remaining--:N0} folders remaining...", true);

							try {
								var result = await remote.QueryServerAsync (query with { Field = MailSortField.Index }, token);

								results[target] = await ReadMatchesAsync (target, path, result, token);
								changed = true;
							} catch (Exception ex) when (!token.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
								failures.Add ($"{path}: {ex.Message}");
							}
						}
					}

					if (changed)
						await ShowCombinedAsync (state, results.Values, token);

					token.ThrowIfCancellationRequested ();

					if (search != state)
						return;

					Messages.SetSelectableResult (state.Cached);

					if (failures.Count > 0 || missingAccounts) {
						var reason = missingAccounts ? "Some accounts have no folder listing. Reconnect to load their folders." : failures[0];

						Messages.SetSearchFeedback ($"Partial results. {reason}");
					} else {
						Messages.SetSearchFeedback (state.Count == 0 ? "No matches in this scope." : null);
					}

					state.Timing.Mark ("query-complete", returned: state.Count);
				} catch (OperationCanceledException) when (token.IsCancellationRequested) {
					state.Timing.Mark ("canceled");
				} finally {
					state.Busy = false;

					if (searchRequest == request)
						searchRequest = null;

					request.Dispose ();
					state.Timing.Dispose ();
					UpdateFilingButtons ();
				}
			});
		}
	}
}
