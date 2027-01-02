// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop
{
	public partial class MainWindow
	{
		Dictionary<Guid, ReplicaAccount> replicas = [];
		bool savingContentPin;
		int pinRequest;

		ReplicaAccount? ReplicaFor (MailAccount? account)
		{
			return account != null && replicas.TryGetValue (account.Id, out var owner) && owner.Account == account ? owner : null;
		}

		Task SyncReplicaEditsAsync (OfflineMailStore store, CancellationToken cancellationToken)
		{
			return QueueReaderWorkAsync (stop => {
				if (!replicas.TryGetValue (store.AccountId, out var owner))
					throw new InvalidOperationException (Localization.Shell.ReplicaSelectionChanged);

				return Task.Run (() => owner.ReplayCombinedAsync (stop, store), stop);
			}, cancellationToken);
		}

		void RefreshRecoveredAccount (Guid id)
		{
			if (!replicas.TryGetValue (id, out var owner))
				return;

			var stop = deliveryStop.Token;

			QueueFolderWork (async previous => {
				await previous;
				await RefreshReplicaFoldersAsync (owner, stop);
				ScheduleSmartFolderCounts ();

				if (search is { } state && (state.Target.Account?.Id == id || state.Replicas.ContainsKey (id)))
					StartSortedList (state.Text, preserveViewport: true);
			});
		}

		ImapFolderInfo? DownloadFolder (Location target)
		{
			if (target.Kind != Destination.Account || ReplicaFor (target.Account) is not { } owner)
				return null;

			return owner.PublishedFolders.FirstOrDefault (folder => folder.FullName == target.Folder && (folder.Attributes & FolderAttributes.NoSelect) == 0);
		}

		async void OnOfflineCoverage (object? sender, EventArgs e)
		{
			var area = ScopePicker.Area;
			var folders = FolderTree.SearchFolders (location, area).Select (item => item.Target).ToArray ();
			var owners = replicas.Values.Where (owner => area.Scope == SearchScope.AllAccounts ||
				location.Kind == Destination.UnifiedInbox || owner.Account == location.Account).ToArray ();
			var dialog = new OfflineCoverageWindow (ScopePicker.ScopeLabel.Text, area, folders, owners);

			await dialog.ShowDialog (this);
		}

		async Task ConfigureDownloadsAsync (Location target)
		{
			if (ReplicaFor (target.Account) is not { } owner || DownloadFolder (target) is not { } folder)
				return;

			var stop = deliveryStop.Token;
			var settings = await Task.Run (() => {
				var (store, key) = owner.Bind (target.Folder);

				if (key != folder.Key)
					throw new InvalidOperationException (Localization.Folders.DownloadFolderChanged);

				return (Account: store.ReadImapDownloadPolicy () ?? throw new InvalidOperationException ("Missing account download policy."),
					Folder: store.ReadImapDownloadPolicy (key),
					Coverage: store.ReadImapBodyCoverage ([key], stop));
			}, stop);

			if (stop.IsCancellationRequested || owner != ReplicaFor (target.Account))
				return;

			var dialog = new OfflineDownloadsWindow (owner.Account.Login, target.Folder, settings.Account, settings.Folder, settings.Coverage);

			if (await dialog.ShowDialog<bool?> (this) != true)
				return;

			var policy = dialog.Policy;
			Guid? key = dialog.AccountDefault ? null : folder.Key;

			QueueFolderWork (async previous => {
				await previous;

				if (stop.IsCancellationRequested || owner != ReplicaFor (target.Account))
					return;

				if (key.HasValue && DownloadFolder (target)?.Key != key)
					throw new InvalidOperationException (Localization.Folders.DownloadFolderChanged);

				var folders = await Task.Run (() => owner.SetDownloadPolicy (key, policy), stop);

				PublishReplicaFolders (owner, folders, stop);
			});
		}

		async Task RefreshReplicaFoldersAsync (ReplicaAccount owner, CancellationToken cancellationToken)
		{
			var folders = await Task.Run (() => owner.ReadFolders (cancellationToken), cancellationToken);

			PublishReplicaFolders (owner, folders, cancellationToken);
		}

		void PublishReplicaFolders (ReplicaAccount owner, IReadOnlyList<ImapFolderInfo> folders, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (owner != ReplicaFor (owner.Account))
				return;

			owner.PublishedFolders = folders;
			UpdateBranches (owner.Account);
		}

		void ShowReplicaTotals (Location target)
		{
			if (ReplicaFor (target.Account)?.PublishedFolders.FirstOrDefault (folder => folder.FullName == target.Folder) is { } current)
				SetFolderTotals (target, current.Count, current.Unread);
		}

		ReplicaAccount? ReplicaFor (Location target, SearchArea area)
		{
			return target.Kind == Destination.Account && area.Scope != SearchScope.AllAccounts ? ReplicaFor (target.Account) : null;
		}

		FolderQuery ParseListQuery (Location target, SearchArea area, string text, MailSortField field, bool descending,
			FolderFilter filter, SearchSyntax syntax, bool remote, bool semantic = false, IEnumerable<string>? followUps = null)
		{
			bool mixed = area.Scope == SearchScope.AllAccounts || target.Kind == Destination.UnifiedInbox;

			if (!semantic && replicas.Count > 0) {
				var gmail = replicas.Values.Where (owner => owner.Account.Provider == MailHost.Gmail && (mixed || owner.Account == target.Account))
					.Select (owner => owner.Account.Id).ToHashSet ();

				if (gmail.Count != 0 && MailSearchPlan.ParseGmailReplica (text, syntax, savedSearches, mixed) is { } plan)
					return FolderQuery.ForGmailReplica (gmail, plan, mixed, text, field, descending, filter, syntax, savedSearches);
			}

			return FolderQuery.FromInput (text, field, descending, filter, syntax, remote, semantic, savedSearches, followUps);
		}

		IFolderSource GetListSource (Location target, ReplicaAccount? account)
		{
			if (account == null)
				return GetFolderSource (target);

			return new ReplicaFolderSource (account, target.Folder, hideDeleted);
		}

		IFolderSource GetCachedFolderSource (Location target)
		{
			if (target.Kind == Destination.Account && ReplicaFor (target.Account) is { } owner)
				return new ReplicaFolderSource (owner, target.Folder, hideDeleted);

			return GetFolderSource (target);
		}

		async Task<PendingImapEdit?> WaitForReplicaUpdateAsync (FolderSearch state, ReplicaFolderSource source, ReplicaAccount owner,
			CancellationToken yieldToken, CancellationToken cancellationToken)
		{
			bool active = true, visible = false;
			var progress = new Progress<(string Folder, int Complete, ImapMimeSection Part)> (update => {
				if (!active || yieldToken.IsCancellationRequested || search != state || location != state.Target)
					return;

				visible = CoveragePanel.IsVisible = true;
				CoverageLabel.Text = string.Format (Localization.Shell.ReplicaDownloadProgress, update.Complete);
				ToolTip.SetTip (CoveragePanel, update.Folder);
				CoverageBar.IsVisible = CoveragePercent.IsVisible = !update.Part.IsComplete && update.Part.Expected > 0;
				if (CoverageBar.IsVisible) {
					CoverageBar.Value = 100d * update.Part.Available / update.Part.Expected;
					CoveragePercent.Text = $"{CoverageBar.Value:F0}%";
				}
			});

			try {
				return await Task.Run (() => owner.WaitForUpdateAsync (source.Name, yieldToken, cancellationToken, progress), cancellationToken);
			} finally {
				active = false;
				if (visible && search == state)
					CoveragePanel.IsVisible = false;
			}
		}

		async Task WatchReplicaAsync (FolderSearch state, ReplicaFolderSource source, ReplicaAccount owner,
			CancellationToken yieldToken, CancellationToken cancellationToken)
		{
			using var timing = ActionTiming.Begin ("replica.watch");

			await Messages.ViewportWork.WaitAsync (yieldToken);

			while (!yieldToken.IsCancellationRequested && search == state && location == state.Target) {
				bool refresh = state.ReplicaRefreshPending || owner.NeedsDiscovery;
				PendingImapEdit? pending;

				try {
					pending = refresh ? await Task.Run (() => owner.SynchronizeAsync (source.Name, cancellationToken), cancellationToken) :
						await WaitForReplicaUpdateAsync (state, source, owner, yieldToken, cancellationToken);
				} catch (Exception ex) when (!yieldToken.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
					// An interrupted inventory may have committed pages or invalidated the old generation.
					state.ReplicaRefreshPending = true;
					if (state.Query.CanSearchReplica)
						await ShowReplicaAsync (state, source, string.Format (Localization.Shell.ReplicaSyncFailed, ex.Message), yieldToken, cacheOnly: true);
					else {
						Messages.SetSelectableResult (null);
						UpdateFilingButtons ();
						Status.Text = string.Format (Localization.Shell.ReplicaSyncFailed, ex.Message);
					}

					if (ImapWatchRecovery.IsTransportFailure (ex))
						throw;

					return;
				}

				// Publish the selected list before account-wide counts. A handoff during either
				// publication must not leave the next owner waiting in IDLE with a stale view.
				state.ReplicaRefreshPending = true;
				var warning = pending == null ? null : pending.Problem ?? Localization.Shell.ReplicaChangesQueued;

				if (owner.BackgroundProblem is { } problem)
					warning = $"{warning} {string.Format (Localization.Shell.ReplicaBackgroundFailed, problem)}".TrimStart ();

				await ShowReplicaAsync (state, source, warning, yieldToken);
				yieldToken.ThrowIfCancellationRequested ();

				if (owner.NeedsDiscovery) {
					var folders = await Task.Run (() => owner.DiscoverAfterSelectionAsync (cancellationToken), cancellationToken);

					PublishReplicaFolders (owner, folders, yieldToken);

					if (owner.BackgroundProblem is { } failure)
						warning = $"{warning} {string.Format (Localization.Shell.ReplicaBackgroundFailed, failure)}".TrimStart ();

					await ShowReplicaAsync (state, source, warning, yieldToken);
				} else {
					await RefreshReplicaFoldersAsync (owner, yieldToken);
				}

				yieldToken.ThrowIfCancellationRequested ();
				state.ReplicaRefreshPending = false;
			}
		}

		async Task ShowReplicaAsync (FolderSearch state, ReplicaFolderSource source, string? warning, CancellationToken cancellationToken,
			(InboxRow Selected, int Position)? neighbor = null, bool cacheOnly = false)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (search != state || location != state.Target)
				return;

			var query = state.Query;
			var capabilities = cacheOnly ? null : connection.For (state.Target.Account!.Id)?.Capabilities;

			if (!query.PrefersServer (capabilities) &&
				state.Cached is { Replica: { } snapshot } cached && ReferenceEquals (Messages.SelectableResult, cached) &&
				await Task.Run (() => snapshot.Read (0, 1, cancellationToken).IsCurrent, cancellationToken)) {

				if (!cancellationToken.IsCancellationRequested && search == state && location == state.Target && state.Cached is { } displayed)
					UpdateReplicaStatus (state, displayed, warning);

				return;
			}

			var result = query.CanSearchReplica ? await source.QueryCachedAsync (query, cancellationToken) : null;

			if (!cacheOnly && query.NeedsReplicaServer (capabilities, result?.UnknownCount > 0)) {
				try {
					result = await Task.Run (() => source.QueryServerAsync (query, cancellationToken), cancellationToken);
				} catch (Exception ex) when (result != null && !cancellationToken.IsCancellationRequested &&
					(IsConnectionError (ex) || ex is FolderNotFoundException)) {
					warning = string.Format (Localization.Shell.ReplicaSyncFailed, ex.Message);
					result = await source.QueryCachedAsync (query, cancellationToken);
				}
			}

			if (result == null || cancellationToken.IsCancellationRequested || search != state || location != state.Target)
				return;

			if (state.Text.Length > 0 && refinements.Count > 0)
				RefineReplicaSnapshot (state, result, warning, neighbor);
			else
				await ShowReplicaResultAsync (state, result, warning, cancellationToken, neighbor, refined: false);
		}

		void RefineReplicaSnapshot (FolderSearch state, FolderResult result, string? warning, (InboxRow Selected, int Position)? neighbor)
		{
			// A refresh can change every backing position, even when the count is unchanged.
			// Keep the previous view read-only until the new snapshot has been narrowed.
			state.FullResult = result;
			state.Details = null;
			state.ReplicaWarning = warning;
			state.AwaitingRefinedSelection = true;
			appliedRefinements.Clear ();
			Messages.SetSelectableResult (null);
			UpdateFilingButtons ();
			RefreshRefinements (state, neighbor);
		}

		async Task ShowReplicaResultAsync (FolderSearch state, FolderResult result, string? warning, CancellationToken cancellationToken,
			(InboxRow Selected, int Position)? neighbor, bool refined)
		{
			var first = await result.ReadRangeAsync (0, Math.Min (PageSize, result.Count), cancellationToken);
			var selected = Messages.SelectedItem as InboxRow;
			var seed = new Dictionary<int, object> (first);
			int slot = selected?.ReplicaPosition ?? -1;
			int next = -1;

			if (selected?.ReplicaPosition is int original && state.Cached?.Replica is { } previous && result.Replica is { } current) {
				slot = await Task.Run (() => current.FindPosition (previous, original), cancellationToken);

				if (slot < 0 && current is { IsComplete: true, Unconfirmed: 0 } &&
					neighbor is { } move && ReferenceEquals (move.Selected, selected))
					next = slot = await Task.Run (() => current.FindPosition (previous, move.Position), cancellationToken);
			}

			if ((uint) slot < (uint) result.Count && !seed.ContainsKey (slot)) {
				var extra = await result.ReadRangeAsync (slot, 1, cancellationToken);

				if (extra.TryGetValue (slot, out var item))
					seed.Add (slot, item);
			}

			cancellationToken.ThrowIfCancellationRequested ();

			if (search != state || location != state.Target)
				return;

			if (!refined && state.Text.Length > 0) {
				// A choice may have been made while the first page was loading.
				if (refinements.Count > 0) {
					RefineReplicaSnapshot (state, result, warning, neighbor);
					return;
				}

				state.FullResult = result;
				state.Details = null;
				appliedRefinements.Clear ();
			}

			var viewport = state.PreserveViewport || state.Cached != null ? Messages.CaptureSyncViewport () : null;
			bool unchanged = ReferenceEquals (Messages.SelectedItem, selected);

			state.AwaitingRefinedSelection = false;
			state.Cached = result;
			state.Offset = result.Count;

			if (selected != null && unchanged && seed.GetValueOrDefault (slot) is InboxRow row && row.Key == selected.Key)
				Messages.ReplaceSelectedSearchResults (selected, () => ShowVirtualResults (state, seed), slot);
			else
				ShowVirtualResults (state, seed);

			Messages.RestoreSyncViewport (viewport, result);
			Messages.SetSelectableResult (result.CoverageWarning == null ? result : null);

			if (next >= 0 && unchanged && seed.GetValueOrDefault (next) is InboxRow adjacent)
				Messages.OpenResultRow (next, adjacent);

			if (refined)
				return;

			UpdateReplicaStatus (state, result, warning);
			UpdateFilingButtons ();

			if (state.Text.Length > 0)
				RefreshRefinements (state);
		}

		void UpdateReplicaStatus (FolderSearch state, FolderResult result, string? warning)
		{
			var status = result.CoverageWarning ?? FolderListStatus (state);
			bool empty = result.Count == 0 && result.CoverageWarning == null;

			state.ReplicaWarning = warning;
			Status.Text = warning == null ? status : $"{warning} {status}".TrimEnd ();

			if (state.Query.IsFiltered) {
				Messages.SetSearchFeedback (result.CoverageWarning ?? (empty ? Localization.Shell.NoMatchesInThisFolder : null));
				Body.SetEmptyPrompt (empty ? ReaderPrompt.NoMatches : ReaderPrompt.SelectMessage);
			}
		}

		ReplicaFilingTargets? ReplicaTargets => search is {
			Combined: false, Folder: ReplicaFolderSource { Account: not null },
			Cached: { Replica: { IsComplete: true, Unconfirmed: 0 } } result
		} state && state.Target == location &&
			ReferenceEquals (result, Messages.SelectableResult) ? result.FilingTargets : null;

		void FileReplica (FolderSearch state, FilingSelection selection, ReplicaFiling? filing,
			(int Position, UniqueId Uid)[] replies, string? recent = null, ImapReplicaPage? cleanup = null)
		{
			if (filing == null || search != state || selection.Source != location || ReplicaTargets == null ||
				state.Folder is not ReplicaFolderSource { Account: { } owner } source ||
				selection.View is not { } result || !ReferenceEquals (result, state.Cached) ||
				selection.Count == 0 || selection.Rows.Any (row => row is not InboxRow { ReplicaPosition: not null })) {
				Status.Text = Localization.Shell.ReplicaSelectionChanged;
				return;
			}

			var token = deliveryStop.Token;
			int count = cleanup?.Messages.Count ?? selection.Count + replies.Length;
			var rows = selection.Rows.Cast<InboxRow> ().ToArray ();
			(InboxRow, int)? neighbor = cleanup == null && filing.Move && rows is [var selected] && ReferenceEquals (Messages.SelectedItem, selected) &&
				Messages.CaptureMoveNeighborSlot (Preferences.User.AfterMovingMessage) is { } slot ? (selected, slot.Position) : null;

			CancelAutoRead ();
			movingSelection = true;
			UpdateFilingButtons ();
			Status.Text = Localization.Shell.SavingFilingLocally;

			QueueFolderWork (async previous => {
				string? warning = null;
				bool saved = false;
				bool verified = false;

				try {
					await previous;

					var operation = cleanup != null ?
						await Task.Run (() => source.QueueListCleanup (result, cleanup, filing, token), token) :
						await Task.Run (() => source.QueueFilingAsync (result, selection.Ranges, rows, replies, filing, token), token);

					saved = true;

					if (recent != null)
						RememberFilingFolder (recent);

					if (search == state && ReferenceEquals (Messages.SelectableResult, result)) {
						Messages.SetSelectableResult (null);
						Status.Text = Localization.Shell.ReplicaFilingQueued;
						UpdateFilingButtons ();
					}

					var pending = await Task.Run (() => owner.ReplayAsync (token), token);

					if (operation.HasValue) {
						warning = await Task.Run (() => source.FilingWarning (filing, operation.Value, count), token);
						verified = warning == null;
					}

					if (pending != null)
						warning ??= pending.Problem ?? Localization.Shell.ReplicaChangesQueued;
				} catch (OperationCanceledException) when (token.IsCancellationRequested) {
					return;
				} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or FolderNotFoundException) {
					warning = string.Format (saved ? Localization.Shell.ReplicaFilingSyncFailed : Localization.Shell.ReplicaFilingFailed, ex.Message);
				} finally {
					movingSelection = false;
					UpdateFilingButtons ();
				}

				if (saved && !token.IsCancellationRequested)
					await RefreshReplicaFoldersAsync (owner, token);

				if (token.IsCancellationRequested || search != state || location != state.Target || !ReferenceEquals (state.Cached, result))
					return;

				await ShowReplicaAsync (state, source, warning, token, verified ? neighbor : null);

				if (search == state && verified)
					ShowActionConfirmation (string.Format (Localization.Shell.ReplicaFilingVerified, count));
			});
		}

		(ReplicaFolderSource Source, InboxRow Row)? ReplicaContentTarget (IFolderEntry clicked)
		{
			if (ReplicaFor (((clicked as SearchHit)?.Folder ?? location).Account) is not { } owner || search is not { } state || state.Target != location ||
				!ReferenceEquals (contextMessage, clicked) || !ReferenceEquals (Messages.SelectedItem, clicked) ||
				Messages.SelectedResult != null || Membership (clicked) is not InboxRow { ReplicaMessageKey: not null } row)
				return null;

			if (clicked is SearchHit hit) {
				if (hit.Replica is not { } binding || binding.Search != state.Replicas.GetValueOrDefault (owner.Account.Id) || binding.Search.Owner != owner ||
					binding.Message != row.ReplicaMessageKey || hit.Folder.Account != owner.Account)
					return null;

				return (new ReplicaFolderSource (owner, hit.Folder.Folder, hideDeleted), row);
			}

			return !state.Combined && state.Folder is ReplicaFolderSource source && source.Account == owner ? (source, row) : null;
		}

		async void PopulateReplicaPin (IFolderEntry clicked)
		{
			int request = ++pinRequest;

			ContextPinContent.IsVisible = false;
			ContextPinContent.IsEnabled = false;
			ContextPinContent.IsChecked = false;

			if (!singleContextMessage || savingContentPin || ReplicaContentTarget (clicked) is not { } target)
				return;

			var cancellationToken = deliveryStop.Token;

			ContextPinContent.IsVisible = true;

			try {
				var pinned = await Task.Run (() => target.Source.IsContentPinned (target.Row), cancellationToken);

				if (request == pinRequest && !cancellationToken.IsCancellationRequested && ReferenceEquals (Messages.SelectedItem, clicked)) {
					ContextPinContent.IsChecked = pinned;
					ContextPinContent.IsEnabled = true;
				}
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				return;
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				if (request == pinRequest && ReferenceEquals (contextMessage, clicked))
					Status.Text = string.Format (Localization.Shell.CannotReadContentPin, ex.Message);
			}
		}

		async void OnPinContent (object? sender, RoutedEventArgs e)
		{
			if (!ContextPinContent.IsEnabled || savingContentPin || contextMessage is not { } clicked || ReplicaContentTarget (clicked) is not { } target) {
				Status.Text = Localization.Shell.ReplicaSelectionChanged;
				return;
			}

			var cancellationToken = deliveryStop.Token;
			bool pinned = ContextPinContent.IsChecked;

			savingContentPin = true;

			try {
				await Task.Run (() => target.Source.SetContentPinned (target.Row, pinned), cancellationToken);

				if (!cancellationToken.IsCancellationRequested)
					ShowActionConfirmation (pinned ? Localization.Shell.CachedContentPinned : Localization.Shell.CachedContentUnpinned);
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				return;
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				Status.Text = string.Format (Localization.Shell.CannotSaveContentPin, ex.Message);
			} finally {
				savingContentPin = false;
			}
		}

		async void PopulateReplicaLabels (IFolderEntry clicked)
		{
			ContextApplyLabel.Items.Clear ();
			ContextRemoveLabel.Items.Clear ();
			ContextApplyLabel.IsVisible = ContextRemoveLabel.IsVisible = false;

			if (ReplicaFor (((clicked as SearchHit)?.Folder ?? location).Account) is not { Account: { Provider: MailHost.Gmail } account } owner || search is not { } state ||
				Membership (clicked) is not InboxRow { ReplicaPosition: not null } row || !CanMarkSelection ||
				Messages.SelectableResult is not { } result || !ReferenceEquals (state.Cached, result))
				return;

			var token = deliveryStop.Token;
			bool single = singleContextMessage;
			var whole = Messages.SelectedResult;
			var ranges = Messages.SelectedRanges;
			var rows = whole == null && ranges.Length == 0 ? Messages.CaptureSelectedMessages () : [];
			IReadOnlyList<string>? applied;

			try {
				if (state.Combined) {
					if (!state.Replicas.TryGetValue (account.Id, out var replica) || !state.CanEditReplica (replica) || replica.Owner != owner ||
						clicked is not SearchHit hit || SelectedHitFolders ().Any (folder => folder.Account != account))
						return;

					applied = await Task.Run (() => replica.ReadGmailLabels (hit, token), token);
				} else if (state.Folder is ReplicaFolderSource source && source.Account == owner && result.Replica != null) {
					applied = await source.ReadGmailLabelsAsync (result, row, token);
				} else {
					return;
				}
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
				return;
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				if (search == state && ReferenceEquals (contextMessage, clicked))
					Status.Text = string.Format (Localization.Shell.CannotListLabels, ex.Message);

				return;
			}

			if (applied == null || search != state || !ReferenceEquals (contextMessage, clicked) ||
				!ReferenceEquals (Messages.SelectableResult, result) || !CanMarkSelection)
				return;

			var current = applied.Where (OfflineMailStore.IsGmailUserLabel).ToHashSet (StringComparer.Ordinal);
			var available = FolderTree.FilingDestinations ().Select (item => item.Target)
				.Where (target => target.Account?.Id == account.Id &&
					FolderActions.CanChangeHierarchy (FolderTree.AccountFolderAttributes (target)))
				.Select (target => target.Folder).Where (OfflineMailStore.IsGmailUserLabel);
			Action<string, bool> edit = (label, present) => {
				if (search != state || !CanMarkSelection || !ReferenceEquals (Messages.SelectableResult, result) ||
					!ReferenceEquals (Messages.SelectedResult, whole) || !Messages.SelectedRanges.SequenceEqual (ranges) ||
					(whole == null && ranges.Length == 0 && !Messages.CaptureSelectedMessages ().SequenceEqual (rows, ReferenceEqualityComparer.Instance))) {
					Status.Text = Localization.Shell.ReplicaSelectionChanged;
					return;
				}

				if (state.Combined)
					MarkSearchHits (SelectedHits (), MessageFlags.None, present, false, label: label);
				else
					MarkReplica (MessageFlags.None, present, null, false, label);
			};

			foreach (var label in available.Union (current, StringComparer.Ordinal).Order (StringComparer.CurrentCulture)) {
				if (!single || !current.Contains (label))
					AddLabelAction (ContextApplyLabel, label, () => edit (label, true));

				if (!single || current.Contains (label))
					AddLabelAction (ContextRemoveLabel, label, () => edit (label, false));
			}

			ContextApplyLabel.IsVisible = ContextApplyLabel.ItemCount > 0;
			ContextRemoveLabel.IsVisible = ContextRemoveLabel.ItemCount > 0;
		}

		static void AddLabelAction (MenuItem menu, string label, Action edit)
		{
			var item = new MenuItem { Header = new TextBlock { Text = label } };

			item.Click += (_, _) => edit ();
			menu.Items.Add (item);
		}

		void MarkReplica (MessageFlags flag, bool present, IFolderEntry[]? explicitRows, bool automatic, string? label = null)
		{
			if (search is not { Combined: false, Folder: ReplicaFolderSource { Account: { } owner } source } state ||
				Messages.SelectableResult is not { Replica: not null } result ||
				!ReferenceEquals (state.Cached, result) || state.Target != location) {
				Status.Text = "Select messages from a complete replica result.";
				return;
			}

			var ranges = explicitRows != null ? [] : Messages.SelectedResult != null ? new[] { (0, result.Count) } : Messages.SelectedRanges;
			var rows = ranges.Length == 0 ? explicitRows ?? Messages.CaptureSelectedMessages () : [];

			if (rows.Any (row => row is not InboxRow { ReplicaPosition: not null }) ||
				(explicitRows == null && ranges.Length == 0 && rows.Length != Messages.SelectedCount)) {
				Status.Text = Localization.Shell.ReplicaSelectionChanged;
				return;
			}

			var request = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var stop = request.Token;
			bool background = automatic || explicitRows != null;

			manualMarks.Add (request);
			UpdateFilingButtons ();

			if (!background) {
				marking = request;
				MarkPanel.IsVisible = true;
				MarkProgress.Text = label != null ? Localization.Shell.SavingLabelsLocally :
					flag == MessageFlags.Flagged ? Localization.Shell.SavingFollowUpFlagsLocally :
					string.Format (Localization.Shell.WaitingToMarkSelected, Messages.SelectedResult?.Count ?? Messages.SelectedCount);
				StopMark.Content = Localization.Common.Cancel;
				StopMark.IsEnabled = true;
			}

			QueueFolderWork (async previous => {
				int saved = 0;
				string? warning = null;

				try {
					await previous;

					var selected = rows.Cast<InboxRow> ().ToArray ();
					var edits = await Task.Run (() => label != null ?
						source.QueueGmailLabelAsync (result, ranges, selected, label, present, stop) :
						source.QueueFlagsAsync (result, ranges, selected, flag, present, stop), stop);

					saved = edits.Count;

					if (search == state && ReferenceEquals (Messages.SelectableResult, result)) {
						// The commit invalidated the selection revision, even if replay is interrupted.
						Messages.SetSelectableResult (null);
						UpdateFilingButtons ();

						if (marking == request)
							MarkProgress.Text = $"{saved:N0} saved locally. Queued for synchronization.";
					}

					var pending = await Task.Run (() => owner.ReplayAsync (stop), stop);

					if (pending != null)
						warning = pending.Problem ?? "Queued for synchronization.";
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
					warning = saved == 0 ? "Canceled." : "Saved changes will synchronize later.";
				} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or FolderNotFoundException) {
					warning = saved == 0 ? $"Could not save changes: {ex.Message}" : $"Could not finish synchronization: {ex.Message}";
				} finally {
					EndMark (request);
				}

				if (deliveryStop.IsCancellationRequested)
					return;

				if (saved != 0)
					await RefreshReplicaFoldersAsync (owner, deliveryStop.Token);

				FinishMark ($"{saved:N0} saved locally. {warning}".TrimEnd (), background, warning == null);

				if (search == state && location == state.Target && ReferenceEquals (state.Cached, result))
					await ShowReplicaAsync (state, source, warning, deliveryStop.Token);
			});
		}
	}
}
