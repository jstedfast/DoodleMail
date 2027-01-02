// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		sealed record InboxSource (Location Target, string Path, Guid FolderKey, uint Validity, bool Online, uint? Next = null,
			ReplicaSearch? Replica = null);
		sealed record InboxView (UnifiedInboxIndex Index, InboxSource[] Sources);

		async Task<IReadOnlyDictionary<long, object>> ReadInboxRowsAsync (InboxSource source, long[] uids, bool cached, CancellationToken cancellationToken)
		{
			var target = source.Target;
			var rows = new Dictionary<long, object> (uids.Length);

			if (source.Replica is { } replica) {
				var page = replica.ReadInboxRows (uids, cancellationToken);

				if (!cached && page.Count != uids.Length)
					throw new MailboxPositionsChangedException ();

				return page;
			}

			if (target.Account is not { } account) {
				var folder = GetLocalFolder (target);

				foreach (var batch in uids.Chunk (200)) {
					cancellationToken.ThrowIfCancellationRequested ();

					foreach (var row in folder.ReadRows (batch))
						rows.Add (row.Uid, new SearchHit (target, source.Path, row, null));
				}
			} else {
				var ids = Array.ConvertAll (uids, uid => new UniqueId (source.Validity, checked ((uint) uid)));
				OfflineImapQuerySnapshot snapshot;

				using (var lease = ImapInbox.OpenFlagJournal (account, cancellationToken))
					snapshot = lease.Account.CreateQuerySnapshot (source.FolderKey, source.Validity, ids);

				var page = cached || !source.Online
					? ImapInbox.ReadCachedSnapshot (account, snapshot, 0, ids.Length, cancellationToken, null)
					: await ImapInbox.ReadSnapshotAsync (account, await ImapInbox.GetReaderAsync (book, account, connection, cancellationToken), snapshot, 0, ids.Length, cancellationToken, null);

				foreach (var row in page.Values.Cast<InboxRow> ())
					rows.Add (row.Uid.Id, new SearchHit (target, source.Path, row, null));
			}

			if (!cached && rows.Count != uids.Length)
				throw new MailboxPositionsChangedException ();

			return rows;
		}

		Task<IReadOnlyDictionary<int, object>> ReadInboxRangeAsync (InboxView view, int start, int count, bool cached, CancellationToken cancellationToken)
		{
			return Task.Run (() => view.Index.ReadPageAsync (start, count, (source, ids, stop) =>
				ReadInboxRowsAsync (view.Sources[source], ids, cached, stop), cancellationToken), cancellationToken);
		}

		async Task BindInboxAsync (FolderSearch state, InboxSource[] sources, List<(long Uid, long Number, string? Text)>[] keys,
			bool preview, CancellationToken cancellationToken)
		{
			var index = await Task.Run (() => new UnifiedInboxIndex (keys, state.Query.Descending, cancellationToken), cancellationToken);
			var view = new InboxView (index, sources.ToArray ());
			var result = new FolderResult (index.Count,
				(start, count, stop) => ReadInboxRangeAsync (view, start, count, false, stop),
				(start, count, stop) => ReadInboxRangeAsync (view, start, count, true, stop));

			cancellationToken.ThrowIfCancellationRequested ();

			if (search != state)
				return;

			var viewport = state.PreserveViewport || state.Unified != null ? Messages.CaptureSyncViewport () : null;

			if (Messages.SelectedItem is SearchHit)
				Messages.RememberFilterSelection ();

			state.Unified = view;
			state.Replicas.Clear ();

			foreach (var source in sources) {
				if (source.Replica is { } replica)
					state.Replicas.Add (replica.Owner.Account.Id, replica);
			}

			state.Cached = result;

			if (preview) {
				Messages.SetVirtualSource (result.Count, result.ReadCachedRangeAsync!, ReportRangeError,
					() => state.Timing.Mark ("cached-page-shown"), combined: true);
			} else {
				ShowVirtualResults (state, new Dictionary<int, object> ());
				Messages.RestoreSyncViewport (viewport, result);
				Messages.SetSelectableResult (result);
			}

			Status.Text = FolderListStatus (state);
		}

		static (InboxSource Source, List<(long Uid, long Number, string? Text)> Keys) ReplicaInbox (
			ReplicaAccount owner, InboxSource source, FolderQuery query, bool hide, CancellationToken cancellationToken)
		{
			var replica = new ReplicaSearch (owner, [(source.Target, source.Path, query)], hide, cancellationToken);
			var (validity, keys) = replica.ReadInboxKeys (cancellationToken);

			return (source with { FolderKey = owner.Bind (source.Target.Folder).Key, Validity = validity, Replica = replica }, keys);
		}

		async Task<(InboxSource Source, List<(long Uid, long Number, string? Text)> Keys)> RefreshInboxSourceAsync (
			InboxSource source, FolderQuery query, bool hide, CancellationToken cancellationToken)
		{
			var target = source.Target;
			var account = target.Account!;
			using var independent = new ReaderConnection ();

			// Only one Inbox belongs to the retained session. Other accounts must not replace it.
			var client = connection.For (account.Id) ?? await Task.Run (() => SearchClientAsync (target, cancellationToken, independent), cancellationToken);

			await SynchronizeFlagChangesAsync (target, client, cancellationToken, dedicated: true);

			var values = new List<(long Uid, long Number, string? Text)> ();
			bool excludeDeleted = hide && !FolderActions.MarksDeletedInPlace (client);
			var (snapshot, _, _) = await Task.Run (() => ImapInbox.OpenSnapshotAsync (account, client, target.Folder, query,
				excludeDeleted, () => Task.CompletedTask, cancellationToken, null, null, null, values), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			return (new InboxSource (target, source.Path, snapshot.FolderKey, snapshot.UidValidity, true, client.Inbox.UidNext?.Id), values);
		}

		void QueueUnifiedInbox (FolderSearch state)
		{
			var folders = FolderTree.SearchFolders (state.Target, state.Area).ToArray ();
			var query = state.Query;
			bool hide = hideDeleted;
			var owners = Array.ConvertAll (folders, item => ReplicaFor (item.Target.Account));
			var request = searchRequest = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var token = request.Token;

			state.ListedFolders = folders.Length;
			Messages.SetSearchFolders (folders.Select (folder => folder.Target).ToArray (), FolderTree.FolderLabel);
			Messages.SetSelectableResult (null);

			if (!state.PreserveViewport) {
				reading?.Cancel ();
				Messages.ItemsSource = null;
				Body.ShowEmpty ();
			}

			Messages.SetSearchFeedback (null);
			Status.Text = Localization.Shell.LoadingUnifiedInbox;
			UpdateFilingButtons ();

			QueueFolderWork (async previous => {
				using var context = state.Timing.Activate ();
				var sources = new InboxSource[folders.Length];
				var keys = new List<(long Uid, long Number, string? Text)>[folders.Length];
				var failures = new string?[folders.Length];
				var indices = Enumerable.Range (0, folders.Length);

				try {
					await previous;

					using (ActionTiming.Measure ("unified.cache", folders.Length)) {
						await UnifiedInboxIndex.LoadSourcesAsync (indices, async i => {
							var (target, path) = folders[i];

							sources[i] = new InboxSource (target, path, Guid.Empty, 0, false);

							try {
								if (target.Account == null) {
									sources[i] = sources[i] with { Validity = GetLocalFolder (target).UidValidity };
									keys[i] = await Task.Run (() => archive!.GetFolderSortKeys (target.LocalId, query.Field, query.Filter, token), token);
									state.CompletedFolders++;
								} else if (owners[i] is { } owner) {
									(sources[i], keys[i]) = await Task.Run (() => ReplicaInbox (owner, sources[i], query, hide, token), token);
								} else {
									var cached = await Task.Run (() => ImapInbox.CachedInboxKeys (target.Account, query, hide, token), token);

									sources[i] = sources[i] with { FolderKey = cached.Folder, Validity = cached.Validity };
									keys[i] = cached.Keys;
								}
							} catch (Exception ex) when (!token.IsCancellationRequested && IsConnectionError (ex)) {
								keys[i] = [];

								if (target.Account == null)
									failures[i] = $"{path}: {ex.Message}";
								else
									state.Timing.Mark ("cache-search-failed");
							}
						}, token);
					}

					token.ThrowIfCancellationRequested ();

					if (!state.PreserveViewport && (folders.Length > 1 || owners.Any (owner => owner != null)) && keys.Any (batch => batch.Count != 0))
						await BindInboxAsync (state, sources, keys, true, token);

					var remote = indices.Where (i => folders[i].Target.Account != null).ToArray ();
					int checkedInboxes = 0;

					if (remote.Length != 0)
						Messages.SetSearchFeedback ($"Checking Inboxes... 0 of {remote.Length}", true);

					using (ActionTiming.Measure ("unified.imap", remote.Length)) {
						await UnifiedInboxIndex.LoadSourcesAsync (remote.Where (i => owners[i] == null), async i => {
							try {
								(sources[i], keys[i]) = await RefreshInboxSourceAsync (sources[i], query, hide, token);
								state.CompletedFolders++;
								UpdateBranches (sources[i].Target.Account!);
							} catch (Exception ex) when (!token.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
								failures[i] = $"{sources[i].Path}: {ex.Message}";
							}

							token.ThrowIfCancellationRequested ();
							Messages.SetSearchFeedback ($"Checking Inboxes... {++checkedInboxes} of {remote.Length}", true);
						}, token);

						// Acquiring the replica client can replace the retained legacy reader. Wait until
						// every other Inbox has released it, including on a cache-only preview.
						foreach (int i in remote.Where (i => owners[i] != null)) {
							var owner = owners[i]!;

							try {
								await Task.Run (() => owner.SynchronizeAsync (sources[i].Target.Folder, token), token);
								var client = await owner.ClientAsync (token);
								var inbox = client.Inbox;

								var current = await Task.Run (() => ReplicaInbox (owner, sources[i], query, hide, token), token);

								if (current.Source.Validity != 0 && current.Source.Validity != inbox.UidValidity) {
									keys[i] = [];
									throw new MailboxPositionsChangedException ();
								}

								keys[i] = current.Keys;
								sources[i] = current.Source with { Validity = inbox.UidValidity, Next = inbox.UidNext?.Id, Online = true };

								if (sources[i].Replica?.Complete != true)
									throw new InvalidOperationException (Localization.Shell.ReplicaInventoryIncomplete);

								state.CompletedFolders++;
								await RefreshReplicaFoldersAsync (owner, token);
							} catch (Exception ex) when (!token.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
								state.IncompleteAccounts.Add (owner.Account.Id);
								failures[i] = $"{sources[i].Path}: {ex.Message}";
							}

							token.ThrowIfCancellationRequested ();
							Messages.SetSearchFeedback ($"Checking Inboxes... {++checkedInboxes} of {remote.Length}", true);
						}
					}

					await BindInboxAsync (state, sources, keys, false, token);

					token.ThrowIfCancellationRequested ();

					var errors = failures.OfType<string> ().ToArray ();

					Messages.SetSearchFeedback (errors.Length == 0 ? null : "Partial Unified Inbox. Some mailboxes could not be refreshed.",
						details: string.Join (Environment.NewLine, errors));
					state.Timing.Mark ("query-complete", returned: state.Count);
				} catch (OperationCanceledException) when (token.IsCancellationRequested) {
					foreach (var id in state.Replicas.Keys)
						state.IncompleteAccounts.Add (id);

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
