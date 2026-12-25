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

		sealed record HitGroup (Location Folder, SearchHit[] Hits, UniqueId[]? Uids = null)
		{
			/// <summary>
			/// Gets the number of selected memberships, including unloaded Unified Inbox positions.
			/// </summary>
			internal int Count => Uids?.Length ?? Hits.Length;
		}

		IEnumerable<SearchHit> ResidentHits ()
		{
			return Messages.ItemsSource is VirtualMessageList list ? list.ResidentRows.OfType<SearchHit> () :
				Messages.ItemsSource as SearchHit[] ?? [];
		}

		(int Start, int End)[] SelectedHitRanges ()
		{
			return Messages.SelectedResult is { } all ? [(0, all.Count)] : Messages.SelectedRanges;
		}

		IEnumerable<Location> SelectedHitFolders ()
		{
			if (search?.Unified is { } view && SelectedHitRanges () is { Length: > 0 } ranges) {
				var seen = new HashSet<int> ();

				foreach (var (start, end) in ranges) {
					for (int i = start; i < end; i++) {
						int source = view.Index[i].Source;

						if (seen.Add (source))
							yield return view.Sources[source].Target;

						if (seen.Count == view.Sources.Length)
							yield break;
					}
				}
			} else {
				foreach (var group in SelectedHits ())
					yield return group.Folder;
			}
		}

		HitGroup[] SelectedHits (SearchHit[]? explicitHits = null)
		{
			IEnumerable<SearchHit> selected;

			if (explicitHits != null) {
				selected = explicitHits;
			} else if (search?.Unified is { } view && SelectedHitRanges () is { Length: > 0 } ranges) {
				var groups = new List<HitGroup> ();

				foreach (var (index, uids) in view.Index.SelectedUids (ranges)) {
					var source = view.Sources[index];
					var ids = uids.Select (uid => new UniqueId (source.Validity, checked ((uint) uid))).ToArray ();

					groups.Add (new HitGroup (source.Target, [], ids));
				}

				return groups.ToArray ();
			} else if (Messages.ItemsSource is SearchHit[] hits && SelectedHitRanges () is { Length: > 0 } selectedRanges) {
				selected = selectedRanges.SelectMany (range => hits[range.Start..range.End]);
			} else {
				selected = Messages.CaptureSelectedMessages ().OfType<SearchHit> ();
			}

			return selected.GroupBy (hit => hit.Folder).Select (group => new HitGroup (group.Key, group.ToArray ())).ToArray ();
		}

		// Exhaust each snapshot before borrowing the reader connection for a different account.
		static async Task<SearchHit[]> ReadMatchesAsync (Location target, string path, FolderQuery query, FolderResult result, CancellationToken token)
		{
			var hits = new SearchHit[result.Count];
			var highlights = query.Plan == null ? null : new MailSearchHighlights (query.Plan);

			for (int start = 0; start < hits.Length; start += PageSize) {
				int length = Math.Min (PageSize, hits.Length - start);
				var page = await result.ReadRangeAsync (start, length, token).ConfigureAwait (false);

				for (int i = start; i < start + length; i++) {
					if (!page.TryGetValue (i, out var item) || item is not IFolderEntry row)
						throw new MailboxPositionsChangedException ();

					hits[i] = new SearchHit (target, path, row, highlights);
				}
			}

			return hits;
		}

		bool CanPreviewCombined => refinements.Count == 0 || refining == null;

		async Task ShowCombinedAsync (FolderSearch state, IEnumerable<IReadOnlyList<SearchHit>> folders, CancellationToken token, bool replacing = false)
		{
			var matches = await Task.Run (() => SearchHit.Sort (folders.SelectMany (batch => batch), state.Query), token);

			token.ThrowIfCancellationRequested ();

			if (search != state)
				return;

			if (state.AllHits is not { Length: > 0 } && matches.Length > 0)
				state.Timing.Mark ("first-results", returned: matches.Length);

			state.AllHits = matches;
			state.Details = null;
			state.Cached = null;

			if (!replacing && refinements.Count == 0 && refining is { IsCancellationRequested: false }) {
				// Keep the list live. The running count will pick up the latest batch when it finishes.
				BindCombined (state, matches);
				Messages.RefinedCount.Text = $"{matches.Length:N0} matches";
			} else {
				RefreshRefinements (state);
			}
		}

		void BindCombined (FolderSearch state, SearchHit[] matches)
		{
			state.Cached = new FolderResult (matches.Length, (start, count, stop) => {
				stop.ThrowIfCancellationRequested ();
				return Task.FromResult<IReadOnlyDictionary<int, object>> (Enumerable.Range (start, count).ToDictionary (i => i, i => (object) matches[i]));
			});

			Messages.ShowSearchHits (matches);

			if (!state.Busy)
				Messages.SetSelectableResult (state.Cached);

			Status.Text = FolderListStatus (state);
		}

		async Task<(bool Complete, CachedSearchProgress? Coverage)> SearchCombinedCacheAsync (FolderSearch state, Location target, string path, FolderQuery query, ImapFolderSource remote,
			Dictionary<Location, IReadOnlyList<SearchHit>> results, Stopwatch interval, CancellationToken token)
		{
			var batches = new ConcurrentQueue<(CachedSearchProgress Coverage, InboxRow[] Rows)> ();
			var hits = new List<SearchHit> ();
			var highlights = query.Plan == null ? null : new MailSearchHighlights (query.Plan);
			CachedSearchProgress? coverage = null;

			results[target] = hits;

			var scan = remote.SearchCachedAsync (query, (progress, rows) => batches.Enqueue ((progress, rows)), token);

			// Coalesce progress even when a single folder takes several seconds to scan.
			do {
				if (!scan.IsCompleted)
					await Task.WhenAny (scan, Task.Delay (250, token));

				while (batches.TryDequeue (out var batch)) {
					coverage = batch.Coverage;
					foreach (var row in batch.Rows)
						hits.Add (new SearchHit (target, path, row, highlights));
				}

				if (token.IsCancellationRequested || search != state)
					break;

				if (!interval.IsRunning || interval.ElapsedMilliseconds >= 250) {
					if (CanPreviewCombined && results.Values.Sum (rows => rows.Count) > (state.AllHits?.Length ?? 0)) {
						await ShowCombinedAsync (state, results.Values, token);
						interval.Restart ();
					}

					if (!scan.IsCompleted) {
						var status = coverage is { } progress ? $" · {progress.Summary}" : string.Empty;

						Messages.SetSearchFeedback ($"{state.FolderCoverage} · Searching {path}{status}", true);
					}
				}
			} while (!scan.IsCompleted || !batches.IsEmpty);

			return (await scan, coverage);
		}

		static string IncompleteFolder (string path, CachedSearchProgress? coverage, Exception error)
		{
			return coverage is { } progress ? $"{path} · {progress.Summary}. {error.Message}" : $"{path}: {error.Message}";
		}

		async Task<(SearchHit[] Matches, bool Complete)> SearchAccountConversationsAsync ((Location Target, string Path, FolderQuery Query)[] folders,
			FolderSearch? state, IReadOnlySet<Location>? changedFolders, CancellationToken token)
		{
			var query = folders[0].Query;
			var plan = query.Plan ?? throw new InvalidOperationException (query.Unsupported);
			var filter = new MailSearchPlan.ConversationFilter (plan, query.Filter);
			var highlights = new MailSearchHighlights (plan);
			var conditions = folders.Select (folder => filter.Conditions.Select (condition =>
				FolderTree.QueryForFolder (folder.Target, query.ForThread (condition))).ToArray ()).ToArray ();
			var evidence = new List<ConversationFolder> (folders.Length);
			bool connected = false;

			for (int i = 0; i < folders.Length; i++) {
				token.ThrowIfCancellationRequested ();

				var (target, path, _) = folders[i];
				var source = await Task.Run (() => GetFolderSource (target), token);

				if (state != null)
					Messages.SetSearchFeedback ($"{state.FolderCoverage} · Searching {path}", true);

				if (source is LocalFolderSource local) {
					evidence.Add (await local.ReadConversationAsync (conditions[i], highlights, token));
					continue;
				}

				var remote = (ImapFolderSource) source;

				if (changedFolders?.Contains (target) != true) {
					try {
						if (await remote.CachedConversationAsync (conditions[i], plan, token) is { } cached) {
							evidence.Add (cached);
							continue;
						}
					} catch (Exception ex) when (state != null && !token.IsCancellationRequested && IsConnectionError (ex)) {
						state.Timing.Mark ("cache-search-failed");
					}
				}

				// Smart-folder badges never connect. A missing folder can change every
				// conversation, so don't count even the other folders of this account.
				if (state == null)
					return ([], false);

				Messages.SetSearchFeedback ($"{state.FolderCoverage} · Checking IMAP: {path}", true);

				if (!connected) {
					var client = await Task.Run (() => SearchClientAsync (target, token), token);

					await SynchronizeFlagChangesAsync (target, client, token);
					connected = true;
				}

				evidence.Add (await remote.SearchConversationAsync (conditions[i], plan, token));
			}

			int unknown = 0;
			var results = await Task.Run (() => {
				var matches = ConversationFolder.Select (filter, evidence, token, count => unknown = count);

				return matches.Select (match => new SearchHit (folders[match.Folder].Target, folders[match.Folder].Path,
					evidence[match.Folder].Rows[match.Row], highlights)).ToArray ();
			}, token);

			return (results, unknown == 0);
		}

		void QueueCombinedSearch (FolderSearch state, IReadOnlySet<Location>? changedFolders)
		{
			var folders = FolderTree.SearchFolders (state.Target, state.Area, state.Query).ToArray ();
			var missing = state.Area.Scope == SearchScope.AllAccounts ?
				FolderTree.UnlistedAccounts (notificationAccounts, state.Query).Select (account => $"{account.Label}: Reconnect to load folders.").ToArray () : [];
			var request = searchRequest = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var token = request.Token;

			state.ContextFolders = FolderTree.SearchFolders (state.Target, state.Area).ToArray ();
			state.ListedFolders = folders.Length;
			state.MissingAccounts = missing.Length > 0;
			Messages.SetSearchFeedback ($"Searching {folders.Length:N0} folders...", true);
			Status.Text = "Searching cached mail...";
			UpdateFilingButtons ();

			QueueFolderWork (async previous => {
				using var context = state.Timing.Activate ();
				var results = new Dictionary<Location, IReadOnlyList<SearchHit>> ();
				var interval = new Stopwatch ();
				var pending = new List<(Location Target, string Path, FolderQuery Query, ImapFolderSource Source, CachedSearchProgress? Coverage)> ();
				var failures = new List<string> ();

				try {
					await previous;

					foreach (var group in folders.Where (folder => folder.Query.SearchesThreads).GroupBy (folder => folder.Target.Account?.Id)) {
						var account = group.ToArray ();
						var first = account[0].Target;

						try {
							var (matches, complete) = await SearchAccountConversationsAsync (account, state, changedFolders, token);

							results[first] = matches;

							if (complete) {
								state.CompletedFolders += account.Length;
							} else {
								state.IncompleteAccounts.Add (group.Key);
								failures.Add ($"{first.Account?.Label}: Some conversations depend on uncached message bodies.");
							}

							if (CanPreviewCombined && matches.Length > 0)
								await ShowCombinedAsync (state, results.Values, token);
						} catch (Exception ex) when (!token.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
							state.IncompleteAccounts.Add (group.Key);
							failures.Add ($"{first.Account?.Label ?? "Local Folders"}: Conversation search incomplete. {ex.Message}");
						}
					}

					foreach (var (target, path, query) in folders.Where (folder => !folder.Query.SearchesThreads)) {
						token.ThrowIfCancellationRequested ();

						IFolderSource? source = null;

						if (!interval.IsRunning || interval.ElapsedMilliseconds >= 250)
							Messages.SetSearchFeedback ($"{state.FolderCoverage} · Searching {path}", true);

						try {
							source = GetFolderSource (target);

							if (source is ImapFolderSource remote) {
								CachedSearchProgress? coverage = null;

								if (query.CanSearchCache) {
									var cached = await SearchCombinedCacheAsync (state, target, path, query, remote, results, interval, token);

									if (cached.Complete && changedFolders?.Contains (target) != true &&
										!query.PrefersServer (connection.For (target.Account!.Id)?.Capabilities)) {
										state.CompletedFolders++;
										continue;
									}

									coverage = cached.Coverage;
								}

								pending.Add ((target, path, query, remote, coverage));
							} else {
								if (!query.CanSearchCache)
									throw new NotSupportedException (query.Unsupported ?? "Fuzzy search requires an IMAP server.");

								var result = await source.QueryCachedAsync (query, token);

								results[target] = await ReadMatchesAsync (target, path, query, result, token);
								state.CompletedFolders++;

								if (CanPreviewCombined && results[target].Count > 0 && (!interval.IsRunning || interval.ElapsedMilliseconds >= 250)) {
									await ShowCombinedAsync (state, results.Values, token);
									interval.Restart ();
								}
							}
						} catch (Exception ex) when (!token.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
							if (source is ImapFolderSource remote) {
								state.Timing.Mark ("cache-search-failed");
								pending.Add ((target, path, query, remote, null));
							} else {
								state.IncompleteAccounts.Add (target.Account?.Id);
								failures.Add ($"{path}: {ex.Message}");
							}
						}
					}

					if (state.AllHits == null || results.Values.Sum (rows => rows.Count) != state.AllHits.Length)
						await ShowCombinedAsync (state, results.Values, token);

					state.Timing.Mark ("cached-results", returned: state.AllHits?.Length);

					bool changed = false;

					foreach (var account in pending.GroupBy (item => item.Target.Account!.Id)) {
						token.ThrowIfCancellationRequested ();

						try {
							var first = account.First ().Target;
							Messages.SetSearchFeedback ($"{state.FolderCoverage} · Connecting to {first.Account!.Label}", true);
							var client = await Task.Run (() => SearchClientAsync (first, token), token);

							await SynchronizeFlagChangesAsync (first, client, token);
						} catch (Exception ex) when (!token.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
							state.IncompleteAccounts.Add (account.Key);
							failures.AddRange (account.Select (item => IncompleteFolder (item.Path, item.Coverage, ex)));
							continue;
						}

						foreach (var (target, path, query, remote, coverage) in account) {
							token.ThrowIfCancellationRequested ();

							var status = coverage is { } progress ? $" · {progress.Summary}" : string.Empty;

							Messages.SetSearchFeedback ($"{state.FolderCoverage} · Checking IMAP: {path}{status}", true);

							try {
								var result = await remote.QueryServerAsync (query with { Field = MailSortField.Index }, token);
								bool hadMatches = results.TryGetValue (target, out var preview) && preview.Count > 0;

								results[target] = await ReadMatchesAsync (target, path, query, result, token);

								if (result.CoverageWarning is { } warning) {
									state.IncompleteAccounts.Add (account.Key);
									failures.Add ($"{path}: {warning}");
								} else {
									state.CompletedFolders++;
								}

								changed |= hadMatches || result.Count > 0;
							} catch (Exception ex) when (!token.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
								state.IncompleteAccounts.Add (account.Key);
								failures.Add (IncompleteFolder (path, coverage, ex));
							}

							if (changed && refining == null && (!interval.IsRunning || interval.ElapsedMilliseconds >= 250)) {
								await ShowCombinedAsync (state, results.Values, token, replacing: true);
								interval.Restart ();
								changed = false;
							}
						}
					}

					if (changed)
						await ShowCombinedAsync (state, results.Values, token, replacing: true);

					token.ThrowIfCancellationRequested ();

					if (search != state)
						return;

					Messages.SetSelectableResult (state.Cached);
					Status.Text = FolderListStatus (state);

					int total = state.AllHits?.Length ?? 0;

					if (failures.Count > 0 || state.MissingAccounts) {
						var reason = state.MissingAccounts ? "Some accounts have no folder listing." : state.FolderCoverage + ".";
						var matches = total == 0 ? "No confirmed matches." : $"{total:N0} matches so far.";

						Messages.SetSearchFeedback ($"Partial results. {matches} {reason}", details: string.Join (Environment.NewLine, missing.Concat (failures)));
					} else {
						Messages.SetSearchFeedback (total == 0 ? "No matches in this scope." : null);
					}

					state.Timing.Mark ("query-complete", returned: total);
				} catch (OperationCanceledException) when (token.IsCancellationRequested) {
					state.Timing.Mark ("canceled");
				} finally {
					state.Busy = false;

					if (searchRequest == request) {
						searchRequest = null;

						// The last folders may complete without adding any hits to recount.
						if (refining == null && !token.IsCancellationRequested)
							UpdateRefinementFeedback (state);
					}

					request.Dispose ();
					state.Timing.Dispose ();
					UpdateFilingButtons ();
				}
			});
		}
	}
}
