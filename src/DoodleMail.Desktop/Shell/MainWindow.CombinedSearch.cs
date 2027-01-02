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

			/// <summary>
			/// Gets the replica snapshot captured before queueing, including for unloaded Inbox ranges.
			/// </summary>
			internal ReplicaSearch? Replica { get; init; }

			/// <summary>
			/// Supplies the original displayed rows or the exact UIDs from the captured Inbox generation.
			/// </summary>
			internal IEnumerable<(Location Folder, UniqueId Uid, InboxRow? Row)> ReplicaSelection ()
			{
				if (Uids != null) {
					foreach (var uid in Uids)
						yield return (Folder, uid, null);
				} else {
					foreach (var hit in Hits) {
						if (hit.Replica?.Search != Replica || hit.Entry is not InboxRow { ReplicaPosition: not null } row || hit.Folder != Folder)
							throw new MailboxPositionsChangedException ();

						yield return (Folder, row.Uid, row);
					}
				}
			}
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

					groups.Add (new HitGroup (source.Target, [], ids) { Replica = source.Replica });
				}

				return groups.ToArray ();
			} else if (Messages.ItemsSource is SearchHit[] hits && SelectedHitRanges () is { Length: > 0 } selectedRanges) {
				selected = selectedRanges.SelectMany (range => hits[range.Start..range.End]);
			} else {
				selected = Messages.CaptureSelectedMessages ().OfType<SearchHit> ();
			}

			return selected.GroupBy (hit => hit.Folder).Select (group => new HitGroup (group.Key, group.ToArray ()) {
				Replica = group.First ().Replica?.Search
			}).ToArray ();
		}

		// Exhaust each snapshot before borrowing the reader connection for a different account.
		static async Task<SearchHit[]> ReadMatchesAsync (Location target, string path, FolderQuery query, FolderResult result, CancellationToken cancellationToken)
		{
			var hits = new SearchHit[result.Count];
			var highlights = query.Plan == null ? null : new MailSearchHighlights (query.Plan);

			for (int start = 0; start < hits.Length; start += PageSize) {
				int length = Math.Min (PageSize, hits.Length - start);
				var page = await result.ReadRangeAsync (start, length, cancellationToken).ConfigureAwait (false);

				for (int i = start; i < start + length; i++) {
					if (!page.TryGetValue (i, out var item) || item is not IFolderEntry row)
						throw new MailboxPositionsChangedException ();

					hits[i] = new SearchHit (target, path, row, highlights);
				}
			}

			return hits;
		}

		bool CanPreviewCombined => refinements.Count == 0 || refining == null;

		async Task ShowCombinedAsync (FolderSearch state, IEnumerable<IReadOnlyList<SearchHit>> folders, CancellationToken cancellationToken, bool replacing = false)
		{
			var matches = await Task.Run (() => SearchHit.Sort (folders.SelectMany (batch => batch), state.Query), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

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
				Messages.RefinedCount.Text = Plural.Format (nameof (Localization.Counts.MatchesOther), matches.Length);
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
			Dictionary<Location, IReadOnlyList<SearchHit>> results, Stopwatch interval, CancellationToken cancellationToken)
		{
			var batches = new ConcurrentQueue<(CachedSearchProgress Coverage, InboxRow[] Rows)> ();
			var hits = new List<SearchHit> ();
			var highlights = query.Plan == null ? null : new MailSearchHighlights (query.Plan);
			CachedSearchProgress? coverage = null;

			results[target] = hits;

			var scan = remote.SearchCachedAsync (query, (progress, rows) => batches.Enqueue ((progress, rows)), cancellationToken);

			// Coalesce progress even when a single folder takes several seconds to scan.
			do {
				if (!scan.IsCompleted)
					await Task.WhenAny (scan, Task.Delay (250, cancellationToken));

				while (batches.TryDequeue (out var batch)) {
					coverage = batch.Coverage;
					foreach (var row in batch.Rows)
						hits.Add (new SearchHit (target, path, row, highlights));
				}

				if (cancellationToken.IsCancellationRequested || search != state)
					break;

				if (!interval.IsRunning || interval.ElapsedMilliseconds >= 250) {
					if (CanPreviewCombined && results.Values.Sum (rows => rows.Count) > (state.AllHits?.Length ?? 0)) {
						await ShowCombinedAsync (state, results.Values, cancellationToken);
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
			FolderSearch? state, IReadOnlySet<Location>? changedFolders, CancellationToken cancellationToken)
		{
			var query = folders[0].Query;
			var plan = query.Plan ?? throw new InvalidOperationException (query.Unsupported);
			var filter = new MailSearchPlan.ConversationFilter (plan, query.Filter);
			var highlights = new MailSearchHighlights (plan);
			var conditions = folders.Select (folder => filter.Conditions.Select (folder.Query.ForThread).ToArray ()).ToArray ();
			var evidence = new List<ConversationFolder> (folders.Length);
			bool connected = false;

			for (int i = 0; i < folders.Length; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				var (target, path, _) = folders[i];
				var source = await Task.Run (() => GetFolderSource (target), cancellationToken);

				if (state != null)
					Messages.SetSearchFeedback ($"{state.FolderCoverage} · Searching {path}", true);

				if (source is LocalFolderSource local) {
					evidence.Add (await local.ReadConversationAsync (conditions[i], highlights, cancellationToken));
					continue;
				}

				var remote = (ImapFolderSource) source;

				if (changedFolders?.Contains (target) != true) {
					try {
						if (await remote.CachedConversationAsync (conditions[i], plan, cancellationToken) is { } cached) {
							evidence.Add (cached);
							continue;
						}
					} catch (Exception ex) when (state != null && !cancellationToken.IsCancellationRequested && IsConnectionError (ex)) {
						state.Timing.Mark ("cache-search-failed");
					}
				}

				// Smart-folder badges never connect. A missing folder can change every
				// conversation, so don't count even the other folders of this account.
				if (state == null)
					return ([], false);

				Messages.SetSearchFeedback ($"{state.FolderCoverage} · Checking IMAP: {path}", true);

				if (!connected) {
					var client = await Task.Run (() => SearchClientAsync (target, cancellationToken), cancellationToken);

					await SynchronizeFlagChangesAsync (target, client, cancellationToken);
					connected = true;
				}

				evidence.Add (await remote.SearchConversationAsync (conditions[i], plan, cancellationToken));
			}

			int unknown = 0;
			var results = await Task.Run (() => {
				var matches = ConversationFolder.Select (filter, evidence, cancellationToken, count => unknown = count);

				return matches.Select (match => new SearchHit (folders[match.Folder].Target, folders[match.Folder].Path,
					evidence[match.Folder].Rows[match.Row], highlights)).ToArray ();
			}, cancellationToken);

			return (results, unknown == 0);
		}

		Task<CachedBody> ReadCachedBodiesAsync (MailAccount? account, IReadOnlyDictionary<int, object> page, CancellationToken cancellationToken)
		{
			return CachedBody.ReadAsync (archive!, account, page, cancellationToken);
		}

		async Task<IEnumerable<(int Position, string Text)>> ReadPassagesAsync (MailAccount? account, ISemanticEncoder model,
			IReadOnlyDictionary<int, object> page, CancellationToken cancellationToken, bool forSimilarity)
		{
			var bodies = await ReadCachedBodiesAsync (account, page, cancellationToken).ConfigureAwait (false);

			return forSimilarity ? bodies.SimilarityCandidates (model.Passages, cancellationToken) : bodies.Passages (model.Passages, cancellationToken);
		}

		IProgress<int> SemanticProgress (FolderSearch state, string path, int count, CancellationToken cancellationToken)
		{
			return new Progress<int> (position => {
				if (search == state && state.Busy && !cancellationToken.IsCancellationRequested && state.CompletedFolders < state.ListedFolders)
					Messages.SetSearchFeedback ($"Semantic search in {path}: {position:N0} of {count:N0} cached messages", true);
			});
		}

		sealed record ReplicaScope (ReplicaAccount Owner, (Location Target, string Path, FolderQuery Query)[] Folders, bool Discover);

		async Task SearchByMeaningAsync (FolderSearch state, SemanticSearch ranking, string topic, (Location Target, string Path, FolderQuery Query)[] folders,
			ReplicaScope[] scopes, string[] missing, CancellationToken cancellationToken)
		{
			var example = state.SimilarTo;
			using var encoder = topic.Length == 0 && example == null ? null :
				await Task.Run (() => SemanticModel.OpenAsync (SemanticModel.FilePath, cancellationToken), cancellationToken);
			SemanticPrompt? prompt = null;
			var failures = new List<string> (missing);
			var best = new List<(SearchHit Hit, float Score, string? Excerpt)> ();
			var exact = new List<SearchHit> ();
			SemanticMatch[] localMatches = [];
			FolderResult? local = null;
			int scored = 0;

			if (encoder != null) {
				prompt = example == null ?
					await Task.Run (() => new SemanticPrompt (topic, encoder, cancellationToken), cancellationToken) :
					await Task.Run (() => CreateMessagePromptAsync (example, ranking, encoder, cancellationToken), cancellationToken);
			}

			foreach (var (target, path, query) in folders) {
				cancellationToken.ThrowIfCancellationRequested ();

				try {
					var source = state.Combined ? GetFolderSource (target) : state.Folder;
					var result = await source.QueryCachedAsync (query, cancellationToken);

					// A description made entirely of filters has no topic to rank or limit.
					if (encoder == null || prompt == null) {
						if (state.Combined)
							exact.AddRange (await ReadMatchesAsync (target, path, query, result, cancellationToken));
						else
							local = result;

						state.CompletedFolders++;
						continue;
					}

					var progress = SemanticProgress (state, path, result.Count, cancellationToken);
					var account = source is ImapFolderSource ? target.Account : null;
					var index = SemanticIndex.ForAccount (account?.Id, encoder.Profile);
					var (matches, count) = await Task.Run (() => ranking.RankAsync (prompt, result.Count, result.ReadRangeAsync,
						encoder.Encode, progress, cancellationToken, index.Enabled ? index : null,
						(page, stop) => ReadPassagesAsync (account, encoder, page, stop, example != null), example == null ? null : example.IsSource), cancellationToken);

					if (!state.Combined) {
						// Preserve the local UID snapshot and normal Drafts and Outbox actions.
						var positions = matches.Select (match => match.Position).ToList ();

						if (state.SortMatches)
							positions.Sort ();

						local = result.SelectPositions?.Invoke (positions, cancellationToken) ??
							throw new InvalidOperationException ("The folder has no stable membership list.");
						localMatches = matches;
					} else {
						foreach (var match in matches)
							best.Add ((new SearchHit (target, path, match.Row, null), match.Score, match.Excerpt));

						best = best.OrderByDescending (item => item.Score).Take (SemanticSearch.Limit).ToList ();
					}

					scored += count;
					state.CompletedFolders++;
				} catch (Exception ex) when (state.ListedFolders > 1 && !cancellationToken.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
					state.IncompleteAccounts.Add (target.Account?.Id);
					failures.Add ($"{path}: {ex.Message}");
				}
			}

			foreach (var (owner, replica, discover) in scopes) {
				if (discover && owner.PublishedFolders.FirstOrDefault ()?.HasListing != true) {
					state.MissingAccounts = true;
					state.IncompleteAccounts.Add (owner.Account.Id);
					failures.Add ($"{owner.Account.Label}: {Localization.Shell.FolderListsUnavailable}");
				}

				if (replica.Length == 0)
					continue;

				if (replica.Any (item => !item.Query.CanSearchReplica)) {
					state.IncompleteAccounts.Add (owner.Account.Id);
					failures.Add ($"{owner.Account.Label}: {Localization.Shell.ReplicaSearchUnsupported}");
					continue;
				}

				bool hide = hideDeleted;

				try {
					var captured = await Task.Run (() => new ReplicaSearch (owner, replica, hide, cancellationToken), cancellationToken);

					if (encoder == null || prompt == null) {
						exact.AddRange (await Task.Run (() => captured.ReadHits (cancellationToken), cancellationToken));
					} else {
						var progress = SemanticProgress (state, owner.Account.Label, captured.Snapshot.Count, cancellationToken);
						var index = SemanticIndex.ForAccount (owner.Account.Id, encoder.Profile);
						var (matches, count) = await Task.Run (() => captured.RankAsync (ranking, prompt, encoder, progress, cancellationToken,
							index.Enabled ? index : null, example == null ? null : example.IsSource), cancellationToken);

						foreach (var match in matches)
							best.Add (((SearchHit) match.Row, match.Score, match.Excerpt));

						best = best.OrderByDescending (item => item.Score).Take (SemanticSearch.Limit).ToList ();
						scored += count;
					}

					state.Replicas[owner.Account.Id] = captured;
					RecordReplicaCoverage (state, captured, replica.Length, failures);
				} catch (Exception ex) when ((folders.Length > 0 || scopes.Length > 1) && !cancellationToken.IsCancellationRequested && IsConnectionError (ex)) {
					state.IncompleteAccounts.Add (owner.Account.Id);
					failures.Add ($"{owner.Account.Label}: {ex.Message}");
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();
			if (search != state)
				return;

			if (local != null) {
				// Bind through RefreshRefinements so a follow-up never exposes rows
				// excluded by a filter that is still selected in the side pane.
				state.FullResult = local;
				Messages.SetSemanticExcerpts (localMatches.Select (match => (match.Row, match.Excerpt)));
			} else if (encoder == null) {
				state.AllHits = await Task.Run (() => SearchHit.Sort (exact, state.Query), cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				if (search != state)
					return;
			} else {
				var hits = best.Select (item => item.Hit).ToArray ();

				state.AllHits = state.SortMatches ? SearchHit.Sort (hits, state.Query) : hits;
				Messages.SetSemanticExcerpts (best.Select (item => ((IFolderEntry) item.Hit, item.Excerpt)));
			}

			RefreshRefinements (state);
			Messages.SetSelectableResult (state.Cached);
			Status.Text = FolderListStatus (state);

			int total = local?.Count ?? (encoder == null ? exact.Count : best.Count);
			if (total == 0 && failures.Count == 0 && Messages.ModeRecovery.IsVisible)
				Messages.RecoveryText.Text = Localization.Shell.CouldntSniffThatOneOutTryDifferentWords;

			var summary = encoder == null ? $"{total:N0} cached messages match the filters." :
				scored == 0 && example != null ? "No other cached messages to compare in this scope." :
				scored == 0 ? "No cached message text in this scope." :
				total == 0 ? $"No close matches in {scored:N0} cached messages." :
				$"Closest matches by meaning: {total:N0} of {scored:N0} cached messages.";

			Messages.SetSearchFeedback (failures.Count == 0 ? summary : $"Partial results. {summary} {state.FolderCoverage}",
				details: failures.Count == 0 ? null : string.Join (Environment.NewLine, failures));
			state.Timing.Mark ("query-complete", returned: total);
		}

		(Location Target, string Path, FolderQuery Query)[] ListSearchFolders (FolderSearch state)
		{
			var folders = FolderTree.SearchFolders (state.Target, state.Area, state.Query).ToArray ();

			state.ContextFolders = FolderTree.SearchFolders (state.Target, state.Area).ToArray ();
			state.ListedFolders = folders.Length;
			Messages.SetSearchFolders (folders.Select (folder => folder.Target).ToArray (), FolderTree.FolderLabel);
			return folders;
		}

		static void RecordReplicaCoverage (FolderSearch state, ReplicaSearch search, int folders, List<string> failures)
		{
			var account = search.Owner.Account;

			if (search.Complete && !state.IncompleteAccounts.Contains (account.Id)) {
				state.CompletedFolders += folders;
				return;
			}

			state.IncompleteAccounts.Add (account.Id);

			if (!search.Snapshot.IsComplete)
				failures.Add ($"{account.Label}: {Localization.Shell.ReplicaInventoryIncomplete}");
			else if (search.Snapshot.Unconfirmed > 0)
				failures.Add ($"{account.Label}: {string.Format (Localization.Shell.ReplicaUnconfirmed, search.Snapshot.Unconfirmed)}");
		}

		async Task SearchReplicaAsync (FolderSearch state, ReplicaAccount owner, (Location Target, string Path, FolderQuery Query)[] scope,
			Dictionary<Location, IReadOnlyList<SearchHit>> results, List<string> failures, IReadOnlySet<Location>? changedFolders,
			bool refresh, bool discover, CancellationToken cancellationToken)
		{
			bool hide = hideDeleted;
			int failed = 0;

			try {
				if (refresh && discover) {
					var listing = await Task.Run (async () => {
						var client = await owner.ClientAsync (cancellationToken);

						return await owner.DiscoverAsync (client, null, cancellationToken);
					}, cancellationToken);

					PublishReplicaFolders (owner, listing, cancellationToken);

					if (search != state)
						return;

					if (scope.Length != 0)
						results.Remove (scope[0].Target);

					state.Replicas.Remove (owner.Account.Id);
					scope = ListSearchFolders (state).Where (item => item.Target.Account == owner.Account).ToArray ();
				}

				if (scope.Length == 0)
					return;

				if (!refresh && scope.Any (item => !item.Query.CanSearchReplica))
					return;

				var capabilities = connection.For (owner.Account.Id)?.Capabilities;
				var previous = state.Replicas.GetValueOrDefault (owner.Account.Id);
				bool live = refresh && scope.Any (item => item.Query.NeedsReplicaServer (capabilities, previous?.Complete != true));

				// An unlisted mailbox can disprove a negated thread condition in any listed one.
				if (!refresh && discover && scope[0].Query.SearchesThreads && owner.PublishedFolders.FirstOrDefault ()?.HasListing != true)
					return;

				if (refresh && !live) {
					var saved = await Task.Run (() => owner.ReadFolders (cancellationToken), cancellationToken);
					var complete = saved.Where (folder => folder.Count.HasValue).Select (folder => folder.FullName).ToHashSet (StringComparer.Ordinal);

					foreach (var (target, path, _) in scope) {
						cancellationToken.ThrowIfCancellationRequested ();

						if (complete.Contains (target.Folder) && changedFolders?.Contains (target) != true)
							continue;

						Messages.SetSearchFeedback ($"{state.FolderCoverage} · Checking IMAP: {path}", true);

						try {
							await Task.Run (() => owner.SynchronizeAsync (target.Folder, cancellationToken), cancellationToken);
						} catch (Exception ex) when (!cancellationToken.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
							failures.Add ($"{path}: {ex.Message}");
							failed++;

							if (ImapWatchRecovery.IsTransportFailure (ex))
								break;
						}

						await ServicePendingReadAsync (state.Target);
					}

					await RefreshReplicaFoldersAsync (owner, cancellationToken);
				}

				var (snapshot, hits) = await Task.Run (async () => {
					var captured = live ? await ReplicaSearch.QueryServerAsync (owner, scope, hide, cancellationToken) :
						new ReplicaSearch (owner, scope, hide, cancellationToken);

					return (captured, captured.ReadHits (cancellationToken));
				}, cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				if (search != state)
					return;

				state.Replicas[owner.Account.Id] = snapshot;
				results[scope[0].Target] = hits;

				if (!refresh && (discover || !snapshot.Snapshot.IsComplete || scope.Any (item =>
					item.Query.NeedsReplicaServer (capabilities, !snapshot.Complete) || changedFolders?.Contains (item.Target) == true)))
					return;

				if (live)
					await RefreshReplicaFoldersAsync (owner, cancellationToken);

				if (failed != 0)
					state.IncompleteAccounts.Add (owner.Account.Id);

				RecordReplicaCoverage (state, snapshot, scope.Length, failures);
			} catch (Exception ex) when (!cancellationToken.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
				state.MissingAccounts |= discover && owner.PublishedFolders.FirstOrDefault ()?.HasListing != true;
				state.IncompleteAccounts.Add (owner.Account.Id);
				failures.Add ($"{owner.Account.Label}: {ex.Message}");
			}
		}

		void QueueCombinedSearch (FolderSearch state, IReadOnlySet<Location>? changedFolders)
		{
			var folders = ListSearchFolders (state);
			var scopes = replicas.Values.Select (owner => new ReplicaScope (owner,
				folders.Where (folder => folder.Target.Account == owner.Account).ToArray (),
				ReplicaSearch.NeedsListing (owner.Account, owner.PublishedFolders, state.Target, state.Area, state.Query,
					changedFolders?.Any (target => target.Account == owner.Account) == true)))
				.Where (scope => scope.Folders.Length > 0 || scope.Discover).ToArray ();

			// Replica scopes can discover folders, but must never fall through to the legacy cache.
			if (scopes.Length != 0)
				folders = folders.Where (item => ReplicaFor (item.Target.Account) == null).ToArray ();

			var missing = state.Area.Scope == SearchScope.AllAccounts ?
				FolderTree.UnlistedAccounts (notificationAccounts, state.Query).Where (account => ReplicaFor (account) == null)
					.Select (account => $"{account.Label}: Reconnect to load folders.").ToArray () : [];
			var request = searchRequest = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var token = request.Token;

			state.MissingAccounts = missing.Length > 0;
			Messages.SetSearchFeedback ($"Searching {state.ListedFolders:N0} folders...", true);
			Status.Text = Localization.Shell.SearchingCachedMail;
			UpdateFilingButtons ();

			QueueFolderWork (async previous => {
				using var context = state.Timing.Activate ();
				var results = new Dictionary<Location, IReadOnlyList<SearchHit>> ();
				var interval = new Stopwatch ();
				var pending = new List<(Location Target, string Path, FolderQuery Query, ImapFolderSource Source, CachedSearchProgress? Coverage)> ();
				var failures = new List<string> ();

				try {
					await previous;

					token.ThrowIfCancellationRequested ();

					// A local description must never enter the IMAP search or server retry paths.
					if (state.Query.Natural is { } natural && state.Semantics is { } ranking) {
						try {
							await SearchByMeaningAsync (state, ranking, natural.Topic, folders, scopes, missing, token);
						} catch (Exception ex) when (ex is not OperationCanceledException && (IsConnectionError (ex) || ex is FolderNotFoundException || SemanticModel.IsRuntimeError (ex))) {
							state.Timing.Mark ("failed");

							if (search == state && !token.IsCancellationRequested) {
								Status.Text = string.Format (Localization.Shell.SemanticSearchFailed, ex.Message);
								Messages.SetSearchFeedback (Status.Text);
							}
						}

						return;
					}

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

					foreach (var (owner, replica, discover) in scopes)
						await SearchReplicaAsync (state, owner, replica, results, failures, changedFolders, false, discover, token);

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

					foreach (var (owner, replica, discover) in scopes) {
						var cached = state.Replicas.GetValueOrDefault (owner.Account.Id);

						if (!discover && cached is not { Snapshot.IsComplete: false } && !replica.Any (item =>
							item.Query.NeedsReplicaServer (connection.For (owner.Account.Id)?.Capabilities, cached?.Complete != true) ||
							changedFolders?.Contains (item.Target) == true))
							continue;

						await SearchReplicaAsync (state, owner, replica, results, failures, changedFolders, true, discover, token);
						await ShowCombinedAsync (state, results.Values, token, replacing: true);
					}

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
						Messages.SetSearchFeedback (total == 0 ? Localization.Shell.NoMatchesInThisScope : null);
					}

					state.Timing.Mark ("query-complete", returned: total);
				} catch (OperationCanceledException) when (token.IsCancellationRequested) {
					foreach (var id in state.Replicas.Keys)
						state.IncompleteAccounts.Add (id);

					state.Timing.Mark ("canceled");
				} finally {
					state.Busy = false;
					if (state == search) {
						bool empty = !token.IsCancellationRequested && !state.MissingAccounts && state.CompletedFolders == state.ListedFolders &&
							(state.AllHits?.Length ?? state.FullResult?.Count) == 0;

						Body.SetEmptyPrompt (empty ? ReaderPrompt.NoMatches : ReaderPrompt.SelectMessage);
						UpdateSearchActivity ();
					}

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
