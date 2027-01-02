// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;

namespace DoodleMail.Desktop
{
	public partial class MainWindow
	{
		FolderQuery WithSearchIdentities (FolderQuery query)
		{
			return query.Plan?.RequiresIdentities == true || query.ReplicaPlan?.Plan.RequiresIdentities == true ?
				query with { Identities = book.GetSendingIdentities (notificationAccounts) } : query;
		}

		/// <summary>
		/// Tracks the result and paging state of one folder search.
		/// </summary>
		/// <remarks>
		/// The state belongs to the folder and query that created it. Work completing after the user changes folders must not populate the new view with the old rows.
		/// </remarks>
		sealed class FolderSearch
		{
			/// <summary>
			/// The selected folder for which this result set was requested.
			/// </summary>
			public readonly Location Target;

			/// <summary>
			/// Provides cached and current results for the selected folder.
			/// </summary>
			public IFolderSource Folder => source ?? throw new InvalidOperationException ("A unified view has no single source mailbox.");

			readonly IFolderSource? source;

			/// <summary>
			/// Search text and sort order shared by the cache and server requests.
			/// </summary>
			public readonly FolderQuery Query;

			/// <summary>
			/// Gets the scope captured at submission, independent of later changes in the search bar.
			/// </summary>
			public SearchArea Area { get; init; }

			/// <summary>
			/// Gets whether results use folder-qualified hits. Ranked IMAP rows retain their
			/// cache identities without requiring a server snapshot for selection.
			/// </summary>
			public bool Combined {
				get {
					return Target.Kind == Destination.UnifiedInbox || Area.Scope != SearchScope.CurrentFolder ||
						Semantics != null && source is ImapFolderSource or ReplicaFolderSource;
				}
			}

			/// <summary>
			/// Records milestones from queueing the initial query through displaying its results.
			/// </summary>
			public readonly ActionTiming Timing;

			/// <summary>
			/// Tracks which missing message summaries to fetch for this sort order.
			/// </summary>
			public SummaryBackfill Backfill;

			/// <summary>
			/// Gets the filter applied to this folder listing.
			/// </summary>
			/// <remarks>
			/// The filter is taken from the captured query, even if the search box has since changed.
			/// </remarks>
			/// <value>The query text, or an empty string when only sorting.</value>
			public string Text { get { return Query.Description ?? Query.Text; } }

			/// <summary>
			/// Provisional or local results and the final IMAP snapshot, respectively. A verified cache can supply the latter.
			/// </summary>
			public FolderResult? Cached, Server;

			/// <summary>
			/// Keeps the last synchronization warning visible while filtering saved replica mail.
			/// </summary>
			public string? ReplicaWarning;

			/// <summary>
			/// Requests a live inventory before the replica watcher enters IDLE. A local sort
			/// or a foreground reader can take the connection before the refresh starts.
			/// </summary>
			public bool ReplicaRefreshPending;

			/// <summary>
			/// Keeps a delivery warning visible while the refreshed list finishes loading.
			/// </summary>
			public string? DeliveryWarning;

			/// <summary>
			/// Keeps the original single-folder snapshot available when filters replace the displayed result.
			/// </summary>
			public FolderResult? FullResult;

			/// <summary>
			/// Reuses embeddings across successive descriptions in this scope.
			/// </summary>
			public SemanticSearch? Semantics { get; init; }

			/// <summary>
			/// Gets the message used instead of a typed topic for this search and its refinements.
			/// </summary>
			public SimilarMessage? SimilarTo { get; init; }

			/// <summary>
			/// Gets whether the user explicitly sorted the ranked shortlist by a message column.
			/// </summary>
			public bool SortMatches { get; init; }

			/// <summary>
			/// Defers bulk selection until active refinements have been applied to the replacement snapshot.
			/// </summary>
			public bool AwaitingRefinedSelection;

			/// <summary>
			/// Holds all combined hits in display order, including those excluded by refinements.
			/// </summary>
			public SearchHit[]? AllHits;

			/// <summary>
			/// Captures the mailbox generations and merged positions backing the paged Unified Inbox.
			/// </summary>
			public InboxView? Unified;

			/// <summary>
			/// Binds each opted-in account's hits to its own snapshot, independently of combined list positions.
			/// </summary>
			public readonly Dictionary<Guid, ReplicaSearch> Replicas = [];

			/// <summary>
			/// Checks whether commands can use this account's captured positions. A complete
			/// cached Inbox does not make a failed account-wide discovery authoritative.
			/// </summary>
			public bool CanEditReplica (ReplicaSearch replica)
			{
				var id = replica.Owner.Account.Id;

				return !Busy && replica.Complete && Replicas.GetValueOrDefault (id) == replica && !IncompleteAccounts.Contains (id);
			}

			/// <summary>
			/// Stores compact refinement fields in the same order as the full result, never a filtered subset.
			/// </summary>
			public SearchRefinement.Row[]? Details;

			/// <summary>
			/// Indicates whether the displayed counts lack cached fields, or null before the first count.
			/// </summary>
			public bool? PartialDetails;

			/// <summary>
			/// Indicates whether the latest batch can narrow results, independently of any retained preview.
			/// </summary>
			public bool HasRefinementChoices;

			/// <summary>
			/// Shares the address book and identity snapshots between folders and progressive
			/// results. Only the serialized refinement worker accesses this dictionary.
			/// </summary>
			public readonly Dictionary<Guid, SearchRefinement.People> RefinementPeople = [];

			/// <summary>
			/// Sending aliases shared by the refinement worker across all accounts.
			/// </summary>
			public IReadOnlyList<SendingIdentity>? RefinementIdentities;

			/// <summary>
			/// Device contacts shared by all accounts for the duration of the search.
			/// </summary>
			public IReadOnlySet<string>? RefinementLocalContacts;

			/// <summary>
			/// Selected mailbox and last removal revision covered by the displayed server query.
			/// </summary>
			public (MailboxPositions.Epoch? Epoch, long Revision) Removals;

			/// <summary>
			/// Indicates that the currently displayed cache preview was bound successfully and can provide known offline identities.
			/// </summary>
			public bool CacheBound;

			/// <summary>
			/// The list still shows loaded rows in the previous order until a nonempty preview or the final result is ready.
			/// </summary>
			public bool ShowingSortPreview;

			/// <summary>
			/// Keeps the viewport when an automatic refresh replaces results for the same folder and query.
			/// </summary>
			public bool PreserveViewport;

			/// <summary>
			/// Index at which to start reading the next page of hits.
			/// </summary>
			public int Offset;

			/// <summary>
			/// Memberships displayed after the loaded conversation pages until paging reaches their result positions.
			/// </summary>
			public readonly HashSet<(Guid, long)> AheadOfPage = new HashSet<(Guid, long)> ();

			/// <summary>
			/// Indicates that the initial query or a subsequent page request is in progress.
			/// </summary>
			public bool Busy = true;

			/// <summary>
			/// A separate IMAP session is filling this view's summary cache.
			/// </summary>
			public bool FillingNewFolder;

			/// <summary>
			/// Tracks identity indexing separately from downloaded envelopes for this mailbox window.
			/// </summary>
			public (int Indexed, int Total)? Indexing;

			/// <summary>
			/// Identifies the mailbox window for which the dedicated worker was last started.
			/// </summary>
			public (uint Validity, int Count, UniqueId? Next)? DownloadWindow;

			/// <summary>
			/// Most recent mailbox window observed on the foreground connection, independent of the visible filter.
			/// </summary>
			public (uint Validity, int Count, UniqueId? Next)? ObservedWindow;

			/// <summary>
			/// Persistent list index covering every UID in the download window, including checked nonmatches.
			/// </summary>
			public (Guid Folder, Guid Token)? ListCache;

			/// <summary>
			/// Releases conversation layout when core summaries finish, without waiting for snippets.
			/// </summary>
			public TaskCompletionSource CoreReady = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			/// <summary>
			/// Indicates a retry after mailbox positions changed, to avoid retrying indefinitely.
			/// </summary>
			public bool RetriedMailboxWindow;

			/// <summary>
			/// Folder membership keys confirmed by the cache scan, in discovery order rather than server sort order.
			/// </summary>
			public readonly List<Guid> CachedKeys = new List<Guid> ();

			/// <summary>
			/// Last reported coverage of this query in the selected IMAP folder.
			/// </summary>
			public CachedSearchProgress? CacheProgress;

			/// <summary>
			/// Describes the current server text check once IMAP starts resolving undecided messages.
			/// </summary>
			public string? ServerProgress;

			/// <summary>
			/// Gets the provisional result count and the latest server or cache progress.
			/// </summary>
			public string CacheStatus {
				get {
					var matches = CachedKeys.Count == 0 ? Localization.Shell.NoConfirmedMatches :
						Plural.Format (nameof (Localization.Counts.CachedMatchesOther), CachedKeys.Count);

					if (ServerProgress != null && ServerError == null)
						return $"{matches} · {ServerProgress}";

					return CacheProgress is { } progress ? $"{matches} · {progress.Summary}" : matches;
				}
			}

			/// <summary>
			/// Folders with a definitive result and listed folders in scope, excluding accounts with no listing.
			/// </summary>
			public int CompletedFolders, ListedFolders;

			/// <summary>
			/// Captures the reader's scope before folder predicates narrow the list of matching messages.
			/// </summary>
			public (Location Target, string Path)[] ContextFolders = [];

			/// <summary>
			/// Accounts with unconfirmed matches cannot supply accurate conversation counts.
			/// </summary>
			public readonly HashSet<Guid?> IncompleteAccounts = [];

			/// <summary>
			/// Indicates that the number of listed folders understates the possible scope.
			/// </summary>
			public bool MissingAccounts;

			/// <summary>
			/// Gets the number of folders fully searched without counting provisional results twice.
			/// </summary>
			public string FolderCoverage {
				get {
					if (ListedFolders == 0)
						return MissingAccounts ? Localization.Shell.FolderListsUnavailable : Localization.Shell.NoFoldersInScope;

					return Plural.Format (MissingAccounts ? nameof (Localization.Counts.ListedFoldersOther) : nameof (Localization.Counts.FoldersOther),
						ListedFolders, CompletedFolders);
				}
			}

			/// <summary>
			/// Index of the next cached key to resolve. Includes keys already tried even if their memberships disappeared.
			/// </summary>
			public int CachedOffset;

			/// <summary>
			/// Exclusive upper bound on keys to resolve for requested pages. Missing rows extend this limit.
			/// </summary>
			public int CachedLimit = PageSize;

			/// <summary>
			/// Indicates that a page read is already advancing the cached offset for this search.
			/// </summary>
			public bool ReadingCachedPage;

			/// <summary>
			/// Failures reported by the local scan and the server query, respectively. Cached hits remain provisional if the server fails.
			/// </summary>
			public string? CacheError, ServerError;

			/// <summary>
			/// Unfiltered rows to show immediately if this search is cleared.
			/// </summary>
			public object[]? FolderPreview;

			/// <summary>
			/// Captures one folder query and initializes its summary-fetch state.
			/// </summary>
			/// <remarks>
			/// A descending index sort enables backfill for newest-first mailbox positions.
			/// </remarks>
			/// <param name="target">The destination selected in the folder tree.</param>
			/// <param name="folder">The data source, or null for the Unified Inbox.</param>
			/// <param name="query">The search text, sort field, and direction to apply.</param>
			/// <param name="timing">The timing context for the initial query.</param>
			public FolderSearch (Location target, IFolderSource? folder, FolderQuery query, ActionTiming timing)
			{
				Target = target;
				source = folder;
				Query = query;
				Timing = timing;
				Backfill = new SummaryBackfill (query.Field == MailSortField.Index && query.Descending);
			}

			/// <summary>
			/// Gets the result to use for range reads after the cache query completes.
			/// </summary>
			/// <remarks>
			/// Use this only after a result has arrived; the server snapshot takes precedence for paging.
			/// </remarks>
			/// <value>The server result when available, otherwise the cached result.</value>
			public FolderResult Result { get { return Server ?? Cached!; } }

			/// <summary>
			/// Gets the number of hits currently known.
			/// </summary>
			/// <remarks>
			/// Unlike range reads, the count can be queried before the cache lookup finishes.
			/// </remarks>
			/// <value>The server count, falling back to the cache count or zero before either query completes.</value>
			public int Count { get { return Server?.Count ?? Cached?.Count ?? 0; } }
		}

		readonly DispatcherTimer previewIdle = new DispatcherTimer { Interval = TimeSpan.FromSeconds (1) };
		CancellationTokenSource? searchRequest;
		CancellationTokenSource? loadingExtras;
		int foregroundRequests;
		FolderSearch? search;

		void OnSearchScope (object? sender, EventArgs e)
		{
			if (search is { Text.Length: > 0 } active && active.Area != ScopePicker.Area)
				StartSortedList (active.Text);

			SearchBox.Focus ();
		}

		void ResetSearch ()
		{
			BeginRefinements (false, false);
			CancelSearchContext ();
			LeaveSavedSearch ();
			prefetchStop?.Cancel ();
			summaryStop?.Cancel ();
			findingSimilar?.Cancel ();
			jumping?.Cancel ();
			loadingExtras?.Cancel ();
			Messages.SetSelectableResult (null);
			Messages.SetSearchFeedback (null);
			Messages.SetSearchHighlights (null, null);
			CoveragePanel.IsVisible = false;
			searchRequest?.Cancel ();
			search = null;
			Body.SetEmptyPrompt (ReaderPrompt.SelectMessage);
			ClearSearchText ();
		}

		void OnSearchKey (object? sender, KeyEventArgs e)
		{
			if (searchMode.HandleKey (e) || !searchMode.NaturalLanguage && OnSearchSuggestionKey (e))
				return;

			if (e.Key == Key.Enter)
				SubmitSearch ();
			else if (e.Key == Key.Escape)
				OnClearSearch (SearchBox, e);
			else
				return;

			e.Handled = true;
		}

		void OnClearSearch (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.ClearSearch");

			LeaveSmartFolder ();
			LeaveSavedSearch ();
			ClearSearchText ();

			if (search is { Text.Length: > 0 }) {
				reading?.Cancel ();
				StartSortedList (string.Empty);
			} else if (search is { Busy: false } state) {
				Messages.SetSearchFeedback (null);
				Status.Text = FolderListStatus (state);
			}
		}

		void OnSearchOptions (object? sender, RoutedEventArgs e)
		{
			OpenSearchOptions (SearchBox.Text ?? string.Empty);
		}

		async void OpenSearchOptions (string text, FolderSearchOptions? seed = null)
		{
			var target = location;
			var syntax = searchSyntax;
			var dialog = new SearchOptionsWindow (text, syntax, CanSearchImap, ScopePicker.Area, seed, CreateSearchLookup (), savedSearches,
				location.Kind == Destination.UnifiedInbox);

			dialog.SaveRequested += (query, area) => SaveSearch (dialog, target, query, area, syntax);

			if (archive is { } store && notificationAccounts.Any (account => account.Provider == MailHost.Pop3)) {
				dialog.EnableRuleCreation (Messages.Filter, condition =>
					CreateRuleAsync (dialog, store, _ => Task.FromResult (MailRuleWindow.FromSearch (store, book, condition))));
			}

			if (await dialog.ShowDialog<bool?> (this) != true || location != target)
				return;

			ScopePicker.Area = dialog.Area;
			SetSearchText (dialog.Query, false);
			SearchBox.Focus ();

			if (string.IsNullOrWhiteSpace (dialog.Query))
				OnClearSearch (this, new RoutedEventArgs ());
			else
				StartSortedList (dialog.Query.Trim (), submittedSyntax: syntax, byMeaning: false);
		}

		void OnSearchIcon (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.SearchIcon");

			SearchBox.Focus ();

			if (!string.IsNullOrWhiteSpace (SearchBox.Text)) {
				searchMode.Evaluate ();
				SubmitSearch ();
			}
		}

		void SubmitSearch ()
		{
			var text = (SearchBox.Text ?? string.Empty).Trim ();

			CloseSearchSuggestions ();

			if (text.Length == 0) {
				OnClearSearch (SearchBox, new RoutedEventArgs ());

				return;
			}

			bool semantic = searchMode.Semantic;

			StartSortedList (text, submittedSyntax: searchSyntax, byMeaning: semantic,
				similarTo: semantic && search?.Text == text ? search.SimilarTo : null);
		}

		/// <summary>
		/// Separates the resident rows previewing a pending move from the UIDs verified absent after it.
		/// </summary>
		sealed record MovePreview (InboxRow[] Rows, IReadOnlyList<UniqueId>? Removed);

		/// <summary>
		/// Refreshes the list affected by a move or expunge without replacing a newer folder or search.
		/// </summary>
		/// <remarks>
		/// A move preview stays visible until fresh server results replace it. If the user has left the
		/// original view, release its preview instead of starting another query.
		/// </remarks>
		void RefreshChangedFolder (Location target, FolderSearch? original, MovePreview? movePreview = null, object? moved = null, UniqueId? neighbor = null)
		{
			if (location != target || search != original) {
				if (movePreview != null)
					SetMovePreview (movePreview.Rows, null);
			} else if (original != null && moved != null && ReferenceEquals (Messages.SelectedItem, moved)) {
				Messages.ClearMovedSelection ();
				StartSortedList (original.Text, movePreview: movePreview, neighbor: neighbor, preserveViewport: true);
			} else if (IsRemote) {
				StartSortedList (original!.Text, movePreview: movePreview, preserveViewport: true);
			} else {
				OnRefreshFolder (this, new RoutedEventArgs ());
			}
		}

		void StartSortedList (string text, ActionTiming? timing = null, bool retryingMailboxWindow = false, MovePreview? movePreview = null,
			bool retainDraftRows = false, UniqueId? neighbor = null, SearchSyntax? submittedSyntax = null, object[]? sortPreview = null,
			bool preserveViewport = false, IReadOnlySet<Location>? changedFolders = null, bool? byMeaning = null, IEnumerable<string>? followUps = null,
			SimilarMessage? similarTo = null)
		{
			findingSimilar?.Cancel ();
			jumping?.Cancel ();

			if (location == emptyingFolder) {
				ShowEmptyingFolder (location);
				return;
			}

			var syntax = submittedSyntax ?? (search?.Text == text ? search.Query.Syntax : Preferences.User.SearchSyntax);
			var area = text.Length == 0 ? default : ScopePicker.Area;
			var replica = ReplicaFor (location, area);
			bool unified = location.Kind == Destination.UnifiedInbox;
			bool semantic = byMeaning ?? (search?.Query.Description == text);
			bool sameTextAndMode = search?.Text == text && semantic == (search.Query.Description != null);
			bool refiningSearch = followUps != null;
			bool sameSearch = (refiningSearch || sameTextAndMode && byMeaning != true) &&
				search?.Area == area && search.Target == location && search.Query.Syntax == syntax;
			FolderQuery query;

			// Refreshes, sorting and scope changes keep the active turns. Submitting the
			// main search box starts over even when its description hasn't changed.
			if (sameTextAndMode && byMeaning == null && search?.Target == location && search.Query.Natural is { } previousQuery) {
				followUps = previousQuery.FollowUps.Select (filter => filter.Phrase);
				similarTo = search.SimilarTo;
			}

			try {
				query = ParseListQuery (location, area, text, Messages.SortField, Messages.Descending, Messages.Filter, syntax,
					area.CanSearchRemote (CanSearchImap), semantic, followUps);
				semantic = query.Natural != null;

				if (semantic && !SemanticModel.SearchEnabled)
					throw new FormatException (Localization.Shell.EnableSemanticSearchInSettingsMailSearch);

				query = WithSearchIdentities (query);

				if (!unified && area.Scope == SearchScope.CurrentFolder)
					query = FolderTree.QueryForFolder (location, query);
			} catch (Exception ex) when (IsMailError (ex)) {
				if (refiningSearch) {
					Messages.FollowUpError.Text = string.Format (Localization.Shell.FilterNotApplied, ex.Message);
					return;
				}

				Status.Text = string.Format (Localization.Shell.SearchNotApplied, ex.Message);
				Messages.SetSearchFeedback (Status.Text);
				return;
			}

			// Keep the displayed dialect and scope while editing, but don't carry the saved
			// list overrides into a different query. A rejected edit leaves the results intact.
			if (search != null && (!sameTextAndMode || search.Area != area))
				LeaveSmartFolder ();

			if (areaBeforeSavedSearch.HasValue && search != null && !sameTextAndMode) {
				Messages.RestoreFolderView ();
				query = query with { Field = Messages.SortField, Descending = Messages.Descending, Filter = Messages.Filter };
			}

			loadingExtras?.Cancel ();
			searchRequest?.Cancel ();
			summaryStop?.Cancel ();
			CancelSearchContext ();

			if (searchRoot != null)
				preserveViewport = false;

			if (submittedSyntax.HasValue)
				reading?.Cancel ();

			retainDraftRows &= IsRemote && IsDraftFolder (location) && search?.Target == location && search.Text == text && search.Query.Syntax == syntax &&
				search.Query.Filter == query.Filter && search.Query.Field == query.Field && search.Query.Descending == query.Descending && Messages.ItemsSource != null;

			Messages.BeginFilterQuery (text);
			Messages.SetSearchHighlights (location.Account, !semantic && !unified && area.Scope == SearchScope.CurrentFolder && text.Length != 0 &&
				query.Plan != null ? new MailSearchHighlights (query.Plan) : null);
			Messages.SetSearchFeedback (query.IsFiltered ? Localization.Shell.SearchingThisFolder : null, query.IsFiltered);
			CoveragePanel.IsVisible = false;
			timing ??= ActionTiming.Start (query.IsFiltered ? "folder.search" : "folder.open");

			object[]? preview = null;

			if (search is { } previous && previous.Target == location && previous.Query.Field == query.Field && previous.Query.Descending == query.Descending) {
				if (previous.Query.IsFiltered)
					preview = previous.FolderPreview;
				else if (query.IsFiltered)
					preview = Messages.CaptureLoadedPage (PageSize);
			}

			bool flagPreview = !semantic && movePreview == null && IsRemote && query is { Filter: FolderFilter.Flagged, Text.Length: 0 };
			var flagged = flagPreview && search?.Target == location ? Messages.CaptureLoadedPage (PageSize).OfType<InboxRow> ()
				.Where (row => row.Flagged && row.PendingMove != true && (!hideDeleted || (!row.Deleted && row.PendingMove == null))).ToArray () : [];

			var folder = unified ? null : GetListSource (location, area.Scope == SearchScope.CurrentFolder ? replica : null);
			bool wasReplica = search is { Combined: false, Folder: ReplicaFolderSource };
			bool refresh = changedFolders?.Contains (location) == true;
			bool sortMatches = semantic && (sortPreview != null || sameSearch && search?.SortMatches == true);

			if (folder is ReplicaFolderSource || wasReplica) {
				// Legacy previews cannot supply replica membership identities, or vice versa.
				preview = sortPreview = null;
				flagPreview = false;
				preserveViewport &= wasReplica && folder is ReplicaFolderSource;
			}

			// A folder open resets search. Re-sorting or filtering a complete inventory needs no IMAP grant.
			if (!semantic && folder is ReplicaFolderSource)
				refresh |= !wasReplica || search?.Target != location || search.ReplicaRefreshPending || search.Cached?.Replica?.IsComplete != true;

			var state = search = new FolderSearch (location, folder, query, timing) {
				Area = area,
				ReplicaRefreshPending = !semantic && folder is ReplicaFolderSource && refresh,
				ReplicaWarning = folder is ReplicaFolderSource && !refresh ? search?.ReplicaWarning : null,
				Semantics = semantic ? (search?.Target == location && search.Area == area ? search.Semantics : null) ?? new SemanticSearch () : null,
				SimilarTo = similarTo,
				SortMatches = sortMatches,
				FolderPreview = query.IsFiltered ? preview : null,
				RetriedMailboxWindow = retryingMailboxWindow,
				ShowingSortPreview = sortPreview is { Length: > 0 } || preserveViewport,
				PreserveViewport = preserveViewport
			};

			BeginRefinements (text.Length != 0 && (query.CanMatch || semantic), sameSearch, area.Scope);
			ShowModeRecovery (state);
			UpdateSearchActivity ();
			Body.SetEmptyPrompt (state.Text.Length == 0 ? ReaderPrompt.SelectMessage : ReaderPrompt.Searching);

			if (!query.CanMatch) {
				reading?.Cancel ();
				Messages.ItemsSource = null;
				Messages.SetSelectableResult (null);
				Body.SetEmptyPrompt (ReaderPrompt.NoMatches);
				Body.ShowEmpty ();
				state.Busy = false;
				UpdateSearchActivity ();
				Status.Text = state.Combined ? Localization.Shell.NoMatchesInThisScope : Localization.Shell.NoMatchesInThisFolder;
				Messages.SetSearchFeedback (Status.Text);
				UpdateFilingButtons ();
				timing.Mark ("query-complete", returned: 0);
				timing.Dispose ();
				return;
			}

			if (unified && text.Length == 0) {
				QueueUnifiedInbox (state);
				return;
			}

			if (state.Combined || semantic) {
				if (!preserveViewport) {
					reading?.Cancel ();
					Messages.ItemsSource = null;
					Body.ShowEmpty ();
				}

				Messages.SetSelectableResult (null);
				QueueCombinedSearch (state, changedFolders);
				return;
			}

			if (movePreview != null || retainDraftRows || preserveViewport) {
				reading?.Cancel ();
				Messages.SetSelectableResult (null);
				UpdateFilingButtons ();
			} else if (state.ShowingSortPreview) {
				// Bind only identified rows. Old virtual indexes cannot address the new sort result.
				Messages.ItemsSource = new ObservableCollection<object> (sortPreview!);
			} else if (flagPreview) {
				Messages.ItemsSource = new ObservableCollection<InboxRow> (flagged);
				Messages.SetSearchFeedback (flagged.Length > 0 ? string.Format (Localization.Shell.ShowingLoadedFlaggedMessagesCheckingIMAP, flagged.Length) : Localization.Shell.CheckingIMAPForFlaggedMessages, true);
				timing.Mark ("loaded-flag-preview", returned: flagged.Length);
			} else {
				Messages.ItemsSource = !query.IsFiltered && preview is { Length: > 0 } ? new ObservableCollection<object> (preview) : null;
			}

			if (!preserveViewport || neighbor.HasValue || !Body.IsDocumentVisible)
				Body.ShowEmpty ();

			Status.Text = state.ShowingSortPreview && movePreview == null && !neighbor.HasValue ? string.Format (Localization.Shell.SortingByShowingMessagesInTheirPreviousOrder, query.Field) :
				flagPreview ? Localization.Shell.CheckingFlaggedMessages : query.IsFiltered ? Localization.Shell.SearchingCachedMail : Messages.ItemsSource != null ? Localization.Shell.RefreshingFolder : Localization.Shell.SortingCachedMail;
			QueueSearch (state, first: true, movePreview: movePreview, retainDraftRows: retainDraftRows, neighbor: neighbor, refresh: refresh);
		}

		/// <summary>
		/// Schedules the initial folder query or the next page of an existing result.
		/// </summary>
		/// <remarks>
		/// Cached rows can appear while the previous IMAP operation finishes. After a foreground move,
		/// skip that preview so it cannot put the moved rows back before the server answers.
		/// </remarks>
		void QueueSearch (FolderSearch state, bool first, MovePreview? movePreview = null, bool retainDraftRows = false, UniqueId? neighbor = null, bool refresh = false)
		{
			state.Busy = true;

			var timing = first ? state.Timing : ActionTiming.Start ("list.next-page");
			var request = searchRequest = new CancellationTokenSource ();
			var remote = first ? state.Folder as ImapFolderSource : null;
			bool useCache = remote != null && state.Query.CanSearchCache && movePreview == null && !retainDraftRows &&
				!(state.PreserveViewport && state.Query.IsFiltered);
			bool deferDraftCache = (useCache || state.ReplicaRefreshPending) && !state.Query.IsFiltered && IsDraftFolder (state.Target) &&
				connection.For (state.Target.Account!.Id) != null;
			bool progressive = useCache && state.Query.IsFiltered;
			bool deferScan = progressive && state.Query is { Filter: FolderFilter.Flagged, Text.Length: 0 };
			var scan = progressive ? CancellationTokenSource.CreateLinkedTokenSource (request.Token) : null;
			var decision = progressive && !deferScan && !refresh && !IsDraftFolder (state.Target) ?
				new TaskCompletionSource<(MailboxPositions Window, FolderResult Result)?> (TaskCreationOptions.RunContinuationsAsynchronously) : null;
			var cached = scan != null && !deferScan ? ScanWhileSearchingAsync (state, remote!, scan.Token, decision) : Task.CompletedTask;
			Action? selectionChanged = null;

			if (neighbor.HasValue) {
				selectionChanged = () => {
					if (Messages.SelectedCount != 0 || Messages.SelectedResult != null)
						neighbor = null;
				};

				Messages.MessageSelected += selectionChanged;
			}

			timing.Mark ("queued");

			QueueFolderWork (async previous => {
				IReadOnlyDictionary<int, object>? firstPage = null;
				using var context = timing.Activate ();
				var stop = request.Token;

				try {
					if (state.ReplicaRefreshPending && state.Query.CanSearchReplica && !deferDraftCache && state.Folder is ReplicaFolderSource saved) {
						try {
							await ShowReplicaAsync (state, saved, Localization.Shell.RefreshingFolder, stop, cacheOnly: true);
						} finally {
							await previous;
						}
					} else if (useCache && !progressive && !deferDraftCache) {
						// Local rows don't need the IMAP connection. Still drain the previous owner
						// before releasing this queue slot, even if the preview fails or is canceled.
						try {
							await ShowCachedFolderAsync (state, stop);
						} finally {
							await previous;
						}
					} else {
						await previous;
					}

					stop.ThrowIfCancellationRequested ();
					timing.Mark ("dequeued");

					if (state.Folder is ReplicaFolderSource replica) {
						if (!state.ReplicaRefreshPending || !state.Query.CanSearchReplica)
							await ShowReplicaAsync (state, replica, state.ReplicaWarning, stop);
					} else if (remote != null) {
						if (decision != null && await decision.Task.WaitAsync (stop) is { } verified) {
							if (await TryShowCachedSnapshotAsync (state, verified.Window, verified.Result, stop)) {
								timing.Mark ("query-complete");
								return;
							}

							stop.ThrowIfCancellationRequested ();
							Messages.SetSearchFeedback (string.Format (Localization.Shell.SearchingIMAP, state.CacheStatus), true);
							ReadCachedSearchPage (state);
						}

						try {
							firstPage = await SearchServerAsync (state, remote, stop, movePreview);
						} catch (Exception ex) when (deferDraftCache && !stop.IsCancellationRequested && IsConnectionError (ex)) {
							// Don't flash an obsolete revision on an online open. Still show saved mail if the connection fails.
							await ShowCachedFolderAsync (state, stop);
							throw;
						}
					} else if (first) {
						await ShowCachedFolderAsync (state, stop);
					} else {
						await ShowHitPageAsync (state, false, stop);
						state.RetriedMailboxWindow = false;
					}

					if (neighbor is { } uid)
						await OpenMoveNeighborAsync (state, uid, firstPage, () => neighbor.HasValue, stop);

					timing.Mark ("query-complete");
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
					timing.Mark ("canceled");
				} catch (MailboxPositionsChangedException ex) {
					timing.Mark ("mailbox-window-invalidated");

					if (!stop.IsCancellationRequested) {
						state.ServerError = Localization.Shell.TheMailboxChangedDuringTheSearch;
						HandleMailboxChange (state, ex);
					}
				} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException) {
					timing.Mark ("failed");

					if (!stop.IsCancellationRequested && search == state) {
						Status.Text = !state.Query.IsFiltered ? string.Format (Localization.Shell.CouldntFinishLoadingTheSortedList, ex.Message) : string.Format (Localization.Shell.CouldntFinishSearching, state.Folder.Name, ex.Message);
						state.ServerError = Localization.Shell.ServerSearchFailed;

						if (state.Query.IsFiltered) {
							Messages.SetSearchFeedback (progressive ? string.Format (Localization.Shell.ServerSearchFailedShowingAvailableCachedMatches, ex.Message) : Status.Text);
						} else if (first && state.CacheBound && state.Server == null && state.Cached?.ReadKnownUidsAsync != null) {
							Messages.SetSelectableResult (state.Cached);
							Status.Text += " Offline selection includes only identified cached rows, not the whole server mailbox.";
						}
					}
				} finally {
					if (selectionChanged != null)
						Messages.MessageSelected -= selectionChanged;

					if (movePreview != null)
						SetMovePreview (movePreview.Rows, null);

					if (state.Server != null) {
						scan?.Cancel ();

						if (first && search == state && !stop.IsCancellationRequested && state.Query.IsFiltered)
							Messages.SetSearchFeedback (state.Server.CoverageWarning ?? (state.Count == 0 ? Localization.Shell.NoMatchesInThisFolder : null));
					}

					state.Busy = false;

					if (deferScan && state.Server == null && state.ServerError != null && search == state && !stop.IsCancellationRequested)
						cached = ScanWhileSearchingAsync (state, remote!, scan!.Token);

					FinishSearchAsync (state, first, request, scan, cached);
				}
			});
		}

		async Task OpenMoveNeighborAsync (FolderSearch state, UniqueId uid, IReadOnlyDictionary<int, object>? firstPage,
			Func<bool> stillWanted, CancellationToken cancellationToken)
		{
			var result = state.Result;

			if (!stillWanted () || cancellationToken.IsCancellationRequested || search != state || !ReferenceEquals (Messages.SelectableResult, result))
				return;

			// Use the new backing positions, including messages hidden by a conversation fold.
			if (firstPage != null && uid.Validity != 0 && uid.IsValid) {
				foreach (var pair in firstPage) {
					if (pair.Value is InboxRow row && row.Uid.Validity == uid.Validity && row.Uid == uid) {
						Messages.OpenResultRow (pair.Key, row);
						return;
					}
				}
			}

			int index = await FindMembershipPositionAsync (state, result, uid, cancellationToken);

			if ((uint) index >= (uint) result.Count || !stillWanted ())
				return;

			var page = await result.ReadRangeAsync (index, 1, cancellationToken);

			if (!stillWanted () || cancellationToken.IsCancellationRequested || search != state || !ReferenceEquals (Messages.SelectableResult, result) ||
				!page.TryGetValue (index, out var hit))
				return;

			if (hit is InboxRow remote) {
				if (remote.Uid.Validity != uid.Validity || remote.Uid != uid)
					return;

				if (Messages.ItemsSource is ObservableCollection<InboxRow> rows)
					AddThreadJump (state, rows, remote);
			} else if (hit is ArchiveRow archived && archived.Uid == uid.Id) {
				if (Messages.ItemsSource is ObservableCollection<ArchiveRow> rows)
					AddThreadJump (state, rows, archived);
			} else {
				return;
			}

			Messages.OpenResultRow (index, hit);
		}

		async Task<int> FindMembershipPositionAsync (FolderSearch state, FolderResult result, UniqueId uid, CancellationToken cancellationToken)
		{
			if (result.LocalUids is { } local) {
				for (int i = 0; i < local.Count; i++) {
					if (local[i] == uid.Id)
						return i;
				}

				return -1;
			}

			if (result.OrderedUids != null)
				return result.IndexOfUid (uid);

			if (state.Server == null || connection.For (state.Target.Account!.Id) is not { } client)
				return -1;

			var folder = await client.GetFolderAsync (state.Target.Folder, cancellationToken);

			if (!folder.IsOpen || folder.UidValidity != uid.Validity)
				return -1;

			var summaries = await folder.FetchAsync (new[] { uid }, MessageSummaryItems.UniqueId, cancellationToken);
			var match = summaries.FirstOrDefault (row => row.UniqueId == uid);

			return match == null ? -1 : state.Query.Descending ? result.Count - 1 - match.Index : match.Index;
		}

		/// <summary>
		/// Releases the request and cache-scan cancellation sources after pending cache work finishes.
		/// </summary>
		/// <remarks>
		/// Cleanup does not hold the IMAP queue. Only the current initial request may publish final feedback.
		/// </remarks>
		async void FinishSearchAsync (FolderSearch state, bool first, CancellationTokenSource request, CancellationTokenSource? scan, Task cached)
		{
			// A failed server search must release the IMAP queue even if the cache scan is still running.
			try {
				await cached;

				if (!first || search != state || searchRequest != request || request.IsCancellationRequested || !state.Query.IsFiltered)
					return;

				if (state.ServerError != null && scan != null) {
					Messages.SetSearchFeedback (string.Format (Localization.Shell.PartialResultsSelectIndividualRowsOnly, state.ServerError, state.CacheStatus, state.CacheError).TrimEnd ());
					ReadCachedSearchPage (state);
				} else if (state.Folder is LocalFolderSource && state.ServerError == null) {
					Messages.SetSearchFeedback (state.Count == 0 ? Localization.Shell.NoMatchesInThisFolder : null);
				}
			} finally {
				if (first && search == state && state.Text.Length > 0) {
					var result = state.Server ?? (state.Folder is LocalFolderSource or ReplicaFolderSource ? state.Cached : null);
					bool empty = !request.IsCancellationRequested && state.ServerError == null && result is { Count: 0, CoverageWarning: null };

					Body.SetEmptyPrompt (empty ? ReaderPrompt.NoMatches : ReaderPrompt.SelectMessage);
				}

				if (searchRequest == request)
					searchRequest = null;

				scan?.Dispose ();
				request.Dispose ();
			}

			if (state.Folder is ReplicaFolderSource) {
				UpdateRefinementFeedback (state);
			} else if (state.Text.Length > 0) {
				// A failed IMAP search leaves the append-only cache preview in discovery
				// order. Its displayed subset must not replace the unfiltered keys.
				if (state.Server != null || state.Folder is LocalFolderSource) {
					state.FullResult = state.Result;
					state.Details = null;
					appliedRefinements.Clear ();
				}

				RefreshRefinements (state);
			}
		}

		/// <summary>
		/// Publishes provisional matches and releases the server query as soon as the cache is known to be incomplete.
		/// </summary>
		/// <remarks>
		/// Dispatcher callbacks check the request before publishing so a canceled scan cannot overwrite a newer view.
		/// </remarks>
		async Task ScanWhileSearchingAsync (FolderSearch state, ImapFolderSource remote, CancellationToken cancellationToken,
			TaskCompletionSource<(MailboxPositions Window, FolderResult Result)?>? decision = null)
		{
			var pending = new List<Guid> ();
			var interval = new Stopwatch ();
			CachedSearchProgress? latest = null;
			Task published = Task.CompletedTask;
			Action? incomplete = decision == null ? null : () => decision.TrySetResult (null);

			if (!state.ShowingSortPreview)
				Messages.ItemsSource = new ObservableCollection<InboxRow> ();

			try {
				var result = await remote.ScanCachedAsync (state.Query, (coverage, keys) => {
					cancellationToken.ThrowIfCancellationRequested ();

					latest = coverage;
					pending.AddRange (keys);

					if (interval.IsRunning && interval.ElapsedMilliseconds < 100)
						return;

					var batch = pending.ToArray ();

					pending.Clear ();
					interval.Restart ();

					published = Dispatcher.UIThread.InvokeAsync ((Action) (() => {
						if (search != state || cancellationToken.IsCancellationRequested)
							return;

						var status = decision is { Task.IsCompleted: false } ? Localization.Shell.SearchingCachedMailLabel : state.ServerError ?? Localization.Shell.SearchingIMAPLabel;

						state.CacheProgress = coverage;
						state.CachedKeys.AddRange (batch);
						Messages.SetSearchFeedback ($"{status} · {state.CacheStatus}", true);
						ReadCachedSearchPage (state);
						RefreshCachedRefinements (state);
					}), DispatcherPriority.Normal, cancellationToken).GetTask ();
				}, incomplete, cancellationToken);

				await published;

				if (search == state && !cancellationToken.IsCancellationRequested) {
					state.CacheProgress = latest;
					state.CachedKeys.AddRange (pending);
					RefreshCachedRefinements (state);

					if (result != null) {
						decision?.TrySetResult (result);
						return;
					}

					ReadCachedSearchPage (state);

					if (state.ServerError == null)
						Messages.SetSearchFeedback (string.Format (Localization.Shell.SearchingIMAP, state.CacheStatus), true);
				}
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				// The server snapshot or another query superseded the partial results.
			} catch (Exception ex) when (IsConnectionError (ex)) {
				state.CacheError = string.Format (Localization.Shell.CacheSearchFailed, ex.Message);

				if (search == state && state.Server == null && !cancellationToken.IsCancellationRequested)
					Messages.SetSearchFeedback ($"{state.CacheError} · {state.ServerError ?? Localization.Shell.SearchingIMAPLabel}", true);
			} finally {
				decision?.TrySetResult (null);
			}
		}

		/// <summary>
		/// Resolves requested provisional rows by membership key and discards the page if the displayed result changes.
		/// </summary>
		async void ReadCachedSearchPage (FolderSearch state)
		{
			if (state.Server != null || state.ReadingCachedPage || state.CachedOffset >= Math.Min (state.CachedLimit, state.CachedKeys.Count) || state.Target.Account == null)
				return;

			var source = Messages.ItemsSource;
			var rows = source as ObservableCollection<InboxRow>;

			if (rows == null && !state.ShowingSortPreview)
				return;

			state.ReadingCachedPage = true;

			var stop = searchRequest?.Token ?? CancellationToken.None;
			var attachments = ImapAttachmentMatches.Create (state.Query.Plan);

			try {
				while (state.CachedOffset < Math.Min (state.CachedLimit, state.CachedKeys.Count)) {
					var keys = state.CachedKeys.GetRange (state.CachedOffset, Math.Min (PageSize, Math.Min (state.CachedLimit, state.CachedKeys.Count) - state.CachedOffset));
					var page = await Task.Run (() => ImapInbox.CachedHits (state.Target.Account, state.Target.Folder, keys, stop, attachments), stop);

					if (stop.IsCancellationRequested || search != state || state.Server != null || Messages.ItemsSource != source)
						return;

					state.CachedOffset += keys.Count;
					state.CachedLimit += keys.Count - page.Length;

					if (rows == null && page.Length > 0) {
						rows = new ObservableCollection<InboxRow> (page);
						state.ShowingSortPreview = false;
						Messages.ItemsSource = source = rows;
					} else if (rows != null) {
						foreach (var row in page)
							rows.Add (row);
					}
				}
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// A new query replaced this page.
			} catch (Exception ex) when (IsConnectionError (ex)) {
				if (search == state && state.Server == null)
					ReportRangeError (ex);
			} finally {
				state.ReadingCachedPage = false;
			}
		}

		async Task<ImapClient> SearchClientAsync (Location target, CancellationToken cancellationToken, ReaderConnection? reader = null)
		{
			var account = target.Account!;
			var owner = reader ?? connection;

			if (owner.For (account.Id) is { } client)
				return client;

			await AccountSignIn.ConnectAsync (book, account, null, true, null, null, cancellationToken,
				interactive: false, folderName: target.Folder, connection: owner).ConfigureAwait (false);

			return owner.For (account.Id) ?? throw new InvalidOperationException ("Cannot connect to IMAP.");
		}

		async Task ShowCachedFolderAsync (FolderSearch state, CancellationToken cancellationToken)
		{
			var target = state.Target;

			cancellationToken.ThrowIfCancellationRequested ();

			using (ActionTiming.Measure ("cache.query"))
				state.Cached = await state.Folder.QueryCachedAsync (state.Query, cancellationToken);

			state.Timing.Mark ("cached-results", returned: state.Cached.Count);

			cancellationToken.ThrowIfCancellationRequested ();

			// A partial cache page can truncate a deep viewport or omit the selected
			// message. Keep the current view until the server can reconcile both.
			if (state.PreserveViewport && state.Folder is ImapFolderSource && (Messages.IsVirtual || Messages.SelectedItem is InboxRow))
				return;

			if (Messages.IsThreaded && state.Count <= PageSize) {
				await ShowHitPageAsync (state, true, cancellationToken);
			} else if (!Messages.IsThreaded && state.Folder is LocalFolderSource && Messages.ItemsSource == null) {
				// Local reads need no connection queue. Re-read evicted rows to pick up local flag changes.
				Messages.SetVirtualSource (state.Count, state.Result.ReadRangeAsync, ReportRangeError, () => state.Timing.Mark ("local-page-shown"));
			} else {
				// Prime the first cached window before server sorting occupies the shared IMAP queue.
				var seed = await state.Result.ReadRangeAsync (0, Math.Min (PageSize, state.Count), cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				if (seed.Count == 0 && state.ShowingSortPreview && state.Folder is ImapFolderSource)
					return;

				var viewport = state.PreserveViewport ? Messages.CaptureSyncViewport () : null;
				ShowVirtualResults (state, seed);
				Messages.RestoreSyncViewport (viewport, state.Result);
			}

			if (state.Folder is not ImapFolderSource) {
				Messages.SetSelectableResult (state.Result);
				Status.Text = FolderListStatus (state);

				return;
			}

			if (state.ShowingSortPreview)
				return;

			state.CacheBound = true;
			Status.Text = !state.Query.IsFiltered && state.Query.Field == MailSortField.Index ?
				string.Format (Localization.Shell.LoadingAPageFrom, target.Folder) : string.Format (Localization.Shell.CachedMessagesSortingAllOf, state.Cached.Count, target.Folder);

		}

		async Task<bool> TryShowCachedSnapshotAsync (FolderSearch state, MailboxPositions window, FolderResult hits, CancellationToken cancellationToken)
		{
			var client = connection.For (state.Target.Account!.Id);

			if (state.Query.PrefersServer (client?.Capabilities))
				return false;

			var folder = client == null ? null : await client.GetFolderAsync (state.Target.Folder, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			// The last synchronized inventory is usable offline, but must not override newer live evidence.
			if (folder != null) {
				if (!window.MatchesWindow (folder))
					return false;

				var epoch = MailboxPositions.Epoch.Observe (folder);
				state.Removals = (epoch, epoch.RemovalRevision);
			}

			try {
				await ShowSnapshotAsync (state, hits, folder, false, cancellationToken);
				state.Timing.Mark ("cache-complete", returned: hits.Count);
				return true;
			} catch (Exception ex) when (state.Server == null && !cancellationToken.IsCancellationRequested && IsConnectionError (ex)) {
				state.CacheError = string.Format (Localization.Shell.CacheSearchFailed, ex.Message);
				state.Timing.Mark ("cache-search-failed");
				return false;
			}
		}

		/// <summary>
		/// Replaces provisional rows with the ordered IMAP result and enables selection of the complete result set.
		/// </summary>
		/// <returns>The first page keyed by position in the new result, before conversation grouping.</returns>
		async Task<IReadOnlyDictionary<int, object>?> SearchServerAsync (FolderSearch state, ImapFolderSource remote, CancellationToken cancellationToken, MovePreview? movePreview)
		{
			var target = state.Target;
			bool drafts = IsDraftFolder (target);
			bool refreshFirstPage = drafts || movePreview != null;
			var removed = !drafts && movePreview?.Removed is { Count: <= FirstSummaryWindow } ids ? ids : null;
			var client = await Task.Run (() => SearchClientAsync (target, cancellationToken), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			UpdateDeletedVisibilityOption ();

			if (state.Query.Filter != FolderFilter.All)
				client = await SynchronizeFlagChangesAsync (target, client, cancellationToken);

			var folder = await client.GetFolderAsync (target.Folder, cancellationToken);
			var epoch = MailboxPositions.Epoch.Observe (folder);
			state.Removals = (epoch, epoch.RemovalRevision);

			bool cold = !state.PreserveViewport && !state.Query.IsFiltered && state.Cached is { Count: 0 };

			if (cold && (state.Query.Field != MailSortField.Index || hideDeleted)) {
				// SORT can take much longer than a bounded mailbox-order FETCH. These
				// rows carry identities, not positions in the as-yet unknown sort order.
				var preview = await Task.Run (() => ImapInbox.RefreshVisibleAsync (target.Account!, client, target.Folder, FirstSummaryWindow, cancellationToken), cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				SetRemotePage (hideDeleted ? preview.Where (row => !row.Deleted).ToArray () : preview);
				Status.Text = string.Format (Localization.Shell.ShowingRecentMessagesWhileSorting, target.Folder);
			}

			var hits = await remote.QueryServerAsync (state.Query, cancellationToken, refreshFirstPage, removed, (completed, total) => {
				Dispatcher.UIThread.Post (() => {
					if (search != state || cancellationToken.IsCancellationRequested || !state.Busy || state.Server != null || state.ServerError != null)
						return;

					if (completed == 0) {
						state.Timing.Mark ("imap.text-check", requested: total);
						state.ServerProgress = Plural.Format (nameof (Localization.Counts.ServerCheckOther), total);
					} else if (completed == total) {
						state.Timing.Mark ("imap.text-checked", returned: completed);
						state.ServerProgress = Localization.Shell.PreparingResults;
					} else {
						state.ServerProgress = string.Format (Localization.Shell.OfCheckedByServer, completed, total);
					}

					Messages.SetSearchFeedback (string.Format (Localization.Shell.SearchingIMAP, state.CacheStatus), true);
				});
			});
			state.Timing.Mark ("server-results", returned: hits.Count);

			cancellationToken.ThrowIfCancellationRequested ();

			if (drafts)
				await Task.Run (() => ImapInbox.ReconcileRemovalsAsync (target.Account!, folder, cancellationToken), cancellationToken);

			await ServicePendingReadAsync (target);

			cancellationToken.ThrowIfCancellationRequested ();

			return await ShowSnapshotAsync (state, hits, folder, refreshFirstPage, cancellationToken);
		}

		async Task<IReadOnlyDictionary<int, object>?> ShowSnapshotAsync (FolderSearch state, FolderResult hits, IMailFolder? folder,
			bool refreshFirstPage, CancellationToken cancellationToken)
		{
			var target = state.Target;
			var cachedOffset = state.Offset;
			bool partiallyCached = !state.Query.IsFiltered && state.Cached is { } cached && cached.Count < hits.Count;
			IReadOnlyDictionary<int, object>? seed;

			// A preview position cannot be applied to the incoming sorted UID snapshot,
			// even when both searches returned the same number of messages.
			if (search == state && state.Text.Length > 0) {
				refining?.Cancel ();
				state.FullResult = null;
				state.Details = null;
			}

			state.Server = hits;
			state.Offset = 0;

			try {
				if (Messages.IsThreaded && state.Count <= PageSize) {
					seed = await ShowHitPageAsync (state, true, cancellationToken);
				} else {
					// If the refreshed conversations fit in one window, don't briefly show
					// ungrouped positions and then move the selection a second time.
					bool completeThreads = refreshFirstPage && state.PreserveViewport && Messages.IsThreaded && state.Count <= FirstSummaryWindow;
					int count = Math.Min (completeThreads || partiallyCached && state.Cached!.Count < FirstSummaryWindow ? FirstSummaryWindow : PageSize, state.Count);

					seed = refreshFirstPage || hits.ReadCachedRangeAsync == null ? null : await hits.ReadCachedRangeAsync (0, count, cancellationToken);
					if (seed == null || seed.Count == 0 || (count > PageSize && seed.Count < count))
						seed = await hits.ReadRangeAsync (0, count, cancellationToken);

					cancellationToken.ThrowIfCancellationRequested ();

					await ServicePendingReadAsync (target);

					cancellationToken.ThrowIfCancellationRequested ();

					// Otherwise the conversation scan and the watcher's UID SEARCH compete
					// with visible pages for the same connection, even with all envelopes cached.
					if ((partiallyCached || hits.NeedsUidInventory) && folder != null && folder.Count > FirstSummaryWindow)
						StartSummaryDownload (state, (folder.UidValidity, folder.Count, folder.UidNext));

					var selection = await ResolveRefreshAnchorAsync (state, folder, seed, cancellationToken);

					cancellationToken.ThrowIfCancellationRequested ();

					// Replacing the list may move the open message outside the new viewport.
					keepReader = Messages.SelectedItem is InboxRow && Messages.CollapsedSelection == null;
					var viewport = state.CacheBound || state.PreserveViewport ? Messages.CaptureSyncViewport () : null;

					try {
						if (selection is { } anchor) {
							var anchored = new Dictionary<int, object> (seed);

							anchored.TryAdd (anchor.Index, anchor.Row);
							Messages.ReplaceSelectedSearchResults (anchor.Row, () => ShowVirtualResults (state, anchored), anchor.Index);
						} else {
							ShowVirtualResults (state, seed);
						}

						Messages.RestoreSyncViewport (viewport, hits);
					} finally {
						keepReader = false;
					}

					Status.Text = FolderListStatus (state);
				}
			} catch {
				state.Server = null;
				state.Offset = cachedOffset;

				throw;
			}

			state.Cached = null;
			state.CachedKeys.Clear ();
			state.CachedKeys.TrimExcess ();

			if (!state.Query.IsFiltered && !hideDeleted)
				SetFolderTotals (target, total: hits.Count);

			state.AwaitingRefinedSelection = refinements.Count > 0;
			Messages.SetSelectableResult (state.AwaitingRefinedSelection ? null : hits);
			UpdateFilingButtons ();
			UpdateBranches (target.Account!);

			return seed;
		}

		void ReportRangeError (Exception error)
		{
			Status.Text = string.Format (Localization.Shell.CannotLoadMessageRows, error.Message);
		}

		void HandleMailboxChange (FolderSearch state, MailboxPositionsChangedException error)
		{
			if (state != search || !Equals (state.Target, location))
				return;

			// A viewport FETCH can receive EXISTS before the watcher does. Let the watcher
			// verify the boundary before discarding selections anchored to the old result.
			if (state.Server is { AppendAsync: not null } previous && Messages.SelectableResult == previous &&
				connection.For (state.Target.Account!.Id)?.Inbox is { IsOpen: true } inbox && inbox.Count > previous.Count)
				return;

			Messages.SetSelectableResult (null);

			// ResolveRefreshAnchorAsync verifies the selected UID in the replacement
			// window. Don't loop if the mailbox changes again during the retry.
			if (state.RetriedMailboxWindow) {
				ReportRangeError (error);
				return;
			}

			searchRequest?.Cancel ();
			StartSortedList (state.Text, retryingMailboxWindow: true, retainDraftRows: IsDraftFolder (state.Target), preserveViewport: true);
		}

		/// <summary>
		/// Locates the selected search hit in the completed result without loading additional summaries.
		/// </summary>
		/// <param name="state">Search whose ordered UID snapshot will replace the preview.</param>
		/// <param name="seed">Known positions in the new snapshot, including for mailbox-order results without an ordered UID list.</param>
		/// <returns>The selected membership and its zero-based position, or null if its UID and generation cannot be matched.</returns>
		(InboxRow Row, int Index)? SelectedSearchAnchor (FolderSearch state, IReadOnlyDictionary<int, object>? seed = null)
		{
			if (Messages.SelectedItem is InboxRow selected && state.Server != null) {
				if (seed != null) {
					foreach (var pair in seed) {
						if (pair.Value is InboxRow row && row.Key == selected.Key)
							return (row, pair.Key);
					}
				}

				int index = state.Server.IndexOfUid (selected.Uid);

				if (index >= 0)
					return (selected, index);
			}

			return null;
		}

		async Task<(InboxRow Row, int Index)?> ResolveRefreshAnchorAsync (FolderSearch state, IMailFolder? folder,
			IReadOnlyDictionary<int, object> seed, CancellationToken cancellationToken)
		{
			var result = state.Result;

			while (Messages.SelectedItem is InboxRow selected) {
				if (SelectedSearchAnchor (state, seed) is { } anchor)
					return anchor;

				if (result.MailboxOrder is not { } order || folder == null || folder.UidValidity != selected.Uid.Validity ||
					order.Next.Validity != selected.Uid.Validity || !folder.IsOpen)
					return null;

				var rows = await folder.FetchAsync (new[] { selected.Uid }, MessageSummaryItems.UniqueId, cancellationToken);
				var match = rows.FirstOrDefault (row => row.UniqueId == selected.Uid);
				int index = match == null ? -1 : order.Descending ? result.Count - 1 - match.Index : match.Index;
				InboxRow? verified = null;

				if ((uint) index < (uint) result.Count) {
					var page = await result.ReadRangeAsync (index, 1, cancellationToken);
					verified = page.GetValueOrDefault (index) as InboxRow;
				}

				cancellationToken.ThrowIfCancellationRequested ();

				if (Messages.SelectedItem is InboxRow current && current.Key == selected.Key)
					return verified?.Key == selected.Key ? (verified, index) : null;
			}

			return null;
		}

		void ShowVirtualResults (FolderSearch state, IReadOnlyDictionary<int, object> seed)
		{
			state.ShowingSortPreview = false;

			var snapshot = state.Server;
			var result = state.Result;

			if (snapshot == null && state.Unified == null) {
				if (Messages.IsThreaded) {
					Messages.SetConversationSource (result, seed, ReportRangeError, SchedulePreviews);
					state.Timing.Mark ("cached-page-shown");
				} else {
					Messages.SetVirtualSource (state.Count, result.ReadRangeAsync, ReportRangeError,
						() => state.Timing.Mark ("cached-page-shown"), seed);
				}

				return;
			}

			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read = async (start, count, cancellationToken) => {
				var loaded = new TaskCompletionSource<IReadOnlyDictionary<int, object>> (TaskCreationOptions.RunContinuationsAsynchronously);
				using var registration = cancellationToken.Register (() => loaded.TrySetCanceled (cancellationToken));

				QueueFolderWork (async previous => {
					try {
						await previous;

						cancellationToken.ThrowIfCancellationRequested ();

						await ServicePendingReadAsync (state.Target);

						cancellationToken.ThrowIfCancellationRequested ();

						if (state != search || state.Server != snapshot) {
							loaded.TrySetCanceled ();
							return;
						}

						loaded.TrySetResult (await result.ReadRangeAsync (start, count, cancellationToken));
					} catch (OperationCanceledException) {
						loaded.TrySetCanceled ();
					} catch (Exception ex) {
						loaded.TrySetException (ex);
					}
				});

				var rows = await loaded.Task;

				// Re-arm only after paging past the seed; reseeding alone could loop.
				if (!cancellationToken.IsCancellationRequested)
					state.RetriedMailboxWindow = false;

				return rows;
			};

			Action<Exception> report = error => {
				if (state != search || state.Server != snapshot)
					return;

				if (error is MailboxPositionsChangedException changed)
					HandleMailboxChange (state, changed);
				else
					ReportRangeError (error);
			};

			if (Messages.IsThreaded && state.Unified == null) {
				Messages.SetConversationSource (result with { ReadRangeAsync = read }, seed, report, SchedulePreviews,
					state.FillingNewFolder ? state.CoreReady.Task : null);
				state.Timing.Mark ("server-page-shown");
				return;
			}

			if (state.Unified == null && (state.CacheBound || state.PreserveViewport) && Messages.SelectableResult == null &&
				(Messages.SelectedCount == 0 || Messages.SelectedItem is InboxRow) && Messages.ItemsSource is VirtualMessageList current &&
				current.TryRefreshInbox (result with { ReadRangeAsync = read }, seed, report)) {
				current.RowsShown = SchedulePreviews;
				state.Timing.Mark ("server-page-shown");
				return;
			}

			Messages.SetVirtualSource (state.Count, read, report, () => state.Timing.Mark ("server-page-shown"), seed, result.ReadCachedRangeAsync,
				combined: state.Unified != null);

			if (Messages.ItemsSource is VirtualMessageList list)
				list.RowsShown = SchedulePreviews;
		}

		void DeferPreviews ()
		{
			loadingExtras?.Cancel ();
			SchedulePreviews ();
		}

		void SchedulePreviews ()
		{
			previewIdle.Stop ();

			if (!deliveryStop.IsCancellationRequested && search?.Server != null && IsActive && MailWorkspace.IsVisible)
				previewIdle.Start ();
		}

		bool CanFetchPreviews (FolderSearch state)
		{
			return search == state && !state.Busy && foregroundRequests == 0 &&
				reading == null && pendingRead == null && queryReaderWork.IsCompleted &&
				IsActive && MailWorkspace.IsVisible && !deliveryStop.IsCancellationRequested;
		}

		void OnPreviewIdle (object? sender, EventArgs e)
		{
			if (search is not { Server: not null, Target.Account: { } account } state || !IsActive || !MailWorkspace.IsVisible || deliveryStop.IsCancellationRequested) {
				previewIdle.Stop ();
				return;
			}

			if (loadingExtras != null || !CanFetchPreviews (state))
				return;

			previewIdle.Stop ();
			var rows = Messages.CaptureVisiblePage ().OfType<InboxRow> ()
				.Where (row => !row.ExtrasLoaded && row.Uid.IsValid && row.Uid.Validity != 0).ToArray ();

			if (rows.Length == 0)
				return;

			var request = loadingExtras = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);

			QueueFolderWork (async previous => {
				var stop = request.Token;

				try {
					await previous;

					foreach (var batch in rows.Chunk (8)) {
						stop.ThrowIfCancellationRequested ();

						if (!CanFetchPreviews (state) || !batch.All (Messages.CaptureVisiblePage ().Contains))
							break;

						var client = await SearchClientAsync (state.Target, stop);
						var extras = await Task.Run (() => ImapInbox.LoadExtrasAsync (account, client, state.Target.Folder, batch, stop), stop);

						if (search != state || stop.IsCancellationRequested)
							break;

						foreach (var row in batch) {
							if (extras.TryGetValue (row.Key, out var preview))
								row.ApplyExtras (preview);
						}
					}
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
					// Foreground work takes precedence over optional previews.
				} catch (Exception ex) when (IsConnectionError (ex)) {
					if (search == state && !stop.IsCancellationRequested)
						Status.Text = string.Format (Localization.Shell.CannotLoadAdditionalMessageDetails, ex.Message);
				} finally {
					if (loadingExtras == request)
						loadingExtras = null;

					request.Dispose ();
				}
			}, preview: true);
		}

		async void ReadCachedThreadPage (FolderSearch state, CancellationToken cancellationToken)
		{
			state.ReadingCachedPage = true;

			try {
				await ShowHitPageAsync (state, false, cancellationToken);
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				// The folder or sort order changed.
			} catch (Exception ex) when (IsConnectionError (ex)) {
				if (search == state && state.Server == null)
					ReportRangeError (ex);
			} finally {
				state.ReadingCachedPage = false;
			}
		}

		async Task<IReadOnlyDictionary<int, object>?> ShowHitPageAsync (FolderSearch state, bool replace, CancellationToken cancellationToken)
		{
			IReadOnlyDictionary<int, object>? loaded = null;
			var snapshot = state.Result;
			int offset = state.Offset;
			object[] page = [];

			while (offset < snapshot.Count && page.Length == 0) {
				int start = offset;

				offset += Math.Min (PageSize, snapshot.Count - offset);

				loaded = await snapshot.ReadRangeAsync (start, offset - start, cancellationToken);

				// IMAP reconciliation can replace the cached snapshot during a scroll read.
				if (search != state || !ReferenceEquals (state.Result, snapshot))
					return null;

				page = loaded.OrderBy (p => p.Key).Select (p => p.Value).ToArray ();

				// A provisional threaded preview must not walk a sparse mailbox before asking for the server's first page.
				if (replace && state.Server == null && state.Folder is ImapFolderSource)
					break;
			}

			cancellationToken.ThrowIfCancellationRequested ();

			if (state.ShowingSortPreview && page.Length == 0 && state.Server == null && state.Folder is ImapFolderSource)
				return null;

			state.ShowingSortPreview = false;
			state.Offset = offset;

			if (state.Folder is LocalFolderSource) {
				if (replace) {
					var viewport = state.PreserveViewport ? Messages.CaptureSyncViewport () : null;

					Messages.ItemsSource = new ObservableCollection<ArchiveRow> (page.Cast<ArchiveRow> ());
					Messages.RestoreSyncViewport (viewport, snapshot);
				} else if (Messages.ItemsSource is ObservableCollection<ArchiveRow> local) {
					AppendThreadPage (state, local, page.Cast<ArchiveRow> ());
				}
			} else if (replace) {
				var viewport = state.CacheBound || state.PreserveViewport ? Messages.CaptureSyncViewport () : null;

				if (Messages.SelectedItem is InboxRow selected && page.OfType<InboxRow> ().Any (row => row.Key == selected.Key)) {
					Messages.ReplaceSelectedSearchResults (selected, () => Messages.ItemsSource = new ObservableCollection<InboxRow> (page.Cast<InboxRow> ()));
				} else if (SelectedSearchAnchor (state) is { } anchor) {
					var result = new ObservableCollection<InboxRow> (page.Cast<InboxRow> ());

					if (anchor.Index >= offset) {
						result.Add (anchor.Row);
						state.AheadOfPage.Add (ConversationRow.Key (anchor.Row));
					}

					Messages.ReplaceSelectedSearchResults (anchor.Row, () => Messages.ItemsSource = result);
				} else {
					SetRemotePage (page.Cast<InboxRow> ().ToArray ());
				}

				Messages.RestoreSyncViewport (viewport, snapshot);
			} else if (Messages.ItemsSource is ObservableCollection<InboxRow> rows) {
				AppendThreadPage (state, rows, page.Cast<InboxRow> ());
			}

			if (state.Folder is ImapFolderSource)
				SchedulePreviews ();

			if (replace && (page.Length != 0 || state.Server != null || state.Folder is LocalFolderSource))
				state.Timing.Mark (state.Server != null ? "server-page-shown" : state.Folder is LocalFolderSource ? "local-page-shown" : "cached-page-shown");

			Status.Text = FolderListStatus (state);

			return loaded;
		}

		/// <summary>
		/// Formats partial results, search matches, or Outbox status without repeating ordinary folder totals.
		/// </summary>
		static string FolderListStatus (FolderSearch state)
		{
			if (state.DeliveryWarning != null)
				return state.DeliveryWarning;

			if (state.Combined) {
				bool partial = state.CompletedFolders < state.ListedFolders || state.MissingAccounts;

				if (state.Unified != null)
					return Plural.Format (partial ? nameof (Localization.Counts.PartialInboxOther) : nameof (Localization.Counts.InboxOther), state.Count);

				var matches = partial && state.Count == 0 ? Localization.Shell.NoConfirmedMatches :
					Plural.Format (nameof (Localization.Counts.MatchesOther), state.Count);

				return string.Format (partial ? Localization.Shell.PartialCoverage : Localization.Shell.FullCoverage, matches, state.FolderCoverage);
			}

			if (state.Server == null && state.Folder is ImapFolderSource)
				return Plural.Format (state.Query.IsFiltered ? nameof (Localization.Counts.PartialMatchesOther) : nameof (Localization.Counts.PartialMessagesOther),
					state.Count, state.Folder.Name);

			if (state.Server?.CoverageWarning is { } warning)
				return warning;

			if (state.Query.IsFiltered)
				return Plural.Format (nameof (Localization.Counts.FolderMatchesOther), state.Count, state.Folder.Name);

			if (state.Target.Kind == Destination.Outbox)
				return string.Format (Localization.Shell.OutboxPendingSelectAMessageToSeeIts, state.Count);

			return string.Empty;
		}
	}
}
