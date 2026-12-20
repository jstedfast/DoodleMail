// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	public partial class MessageListView
	{
		sealed class ConversationView
		{
			internal readonly CancellationTokenSource Stop = new CancellationTokenSource ();
			internal HashSet<int> Collapsed = [];

			internal Task PreviousViewport = Task.CompletedTask;
			internal ConversationLayout.Node[]? Visible;
			internal required Action<Exception> Error;
			internal Task Build = Task.CompletedTask;
			internal VirtualMessageList List = null!;
			internal required FolderResult Result;
			internal required ConversationLayout.StatusIndex Status;
			internal ConversationLayout? Layout;
			internal bool Indented;
			internal required Action Shown;
			internal (UniqueId Uid, double HiddenFraction)? UnresolvedTop;
			internal bool RevealMoveNeighbor;

			/// <summary>
			/// Resolves a visible slot to the backing result position.
			/// </summary>
			internal int Position (int index) => NodeAt (index).Position;

			/// <summary>
			/// Resolves a row in either the threaded portion or the still-unscanned tail.
			/// </summary>
			internal ConversationLayout.Node NodeAt (int index) => Visible == null ? new ConversationLayout.Node (index, 0, false) : Layout!.NodeAt (Visible, index);

			/// <summary>
			/// Locates a result position, or returns -1 when hidden under a collapsed ancestor.
			/// </summary>
			internal int Index (int position) => Visible == null ? position : Layout!.VisibleIndex (Visible, position, Indented);

			/// <summary>
			/// Adds the current indentation and disclosure state to a loaded message.
			/// </summary>
			internal ConversationRow Wrap (int index, object row)
			{
				var node = NodeAt (index);
				var wrapped = new ConversationRow (row, node.Depth, node.HasReplies, !Collapsed.Contains (node.Position));

				if (wrapped.Expanded || !node.HasReplies)
					return wrapped;

				var layout = Layout!;
				var flags = Status;
				bool indented = Indented;

				return wrapped with { ReplyStatus = () => flags.Replies (layout, node.Position, indented) };
			}

			/// <summary>
			/// Captures only the flags needed to display hidden replies when these rows leave the viewport.
			/// </summary>
			internal void Observe (IReadOnlyDictionary<int, object> rows)
			{
				foreach (var (position, row) in rows)
					Status.Observe (position, ConversationUid (row), ConversationRow.StatusOf (row));
			}

			/// <summary>
			/// Loads a display window, combining adjacent backing positions into one range read.
			/// </summary>
			internal async Task<IReadOnlyDictionary<int, object>> ReadAsync (int start, int count, CancellationToken cancellationToken,
				Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read)
			{
				var positions = Enumerable.Range (start, count).OrderBy (Position).ToArray ();
				var rows = new Dictionary<int, object> ();

				for (int i = 0; i < positions.Length;) {
					cancellationToken.ThrowIfCancellationRequested ();

					int first = i++, pos = Position (positions[first]);

					while (i < positions.Length && Position (positions[i]) == pos + i - first)
						i++;

					var page = await read (pos, i - first, cancellationToken);

					cancellationToken.ThrowIfCancellationRequested ();
					Observe (page);

					for (int j = first; j < i; j++) {
						if (page.TryGetValue (pos + j - first, out var row))
							rows.Add (positions[j], Wrap (positions[j], row));
					}
				}

				return rows;
			}

			/// <summary>
			/// Reads a result range from cache first, requesting only missing memberships from the source.
			/// </summary>
			internal async Task<IReadOnlyDictionary<int, object>> ReadRawAsync (int start, int count, CancellationToken cancellationToken)
			{
				if (Result.ReadCachedRangeAsync == null)
					return await Result.ReadRangeAsync (start, count, cancellationToken);

				var cached = await Result.ReadCachedRangeAsync (start, count, cancellationToken);

				if (cached.Count == count)
					return cached;

				var merged = new Dictionary<int, object> (cached);

				for (int i = start; i < start + count;) {
					if (cached.ContainsKey (i)) {
						i++;
						continue;
					}

					int from = i++;

					while (i < start + count && !cached.ContainsKey (i))
						i++;

					cancellationToken.ThrowIfCancellationRequested ();

					foreach (var pair in await Result.ReadRangeAsync (from, i - from, cancellationToken))
						merged[pair.Key] = pair.Value;
				}

				return merged;
			}
		}

		Task conversationDrain = Task.CompletedTask;
		ConversationView? conversation;
		bool statusRefreshPending;

		/// <summary>
		/// Refreshes collapsed indicators after a membership edit without reopening the reader or rebuilding the tree.
		/// Archive UIDs have validity zero here; IMAP updates retain their mailbox generation.
		/// </summary>
		internal void UpdateConversationStatus (UniqueId uid, bool? unread = null, bool? flagged = null, bool? answered = null, Guid? journalKey = null)
		{
			if (!threaded || !uid.IsValid)
				return;

			if (conversation != null) {
				var mask = (unread.HasValue ? ConversationStatus.Unread : 0) | (flagged.HasValue ? ConversationStatus.Flagged : 0) |
					(answered.HasValue ? ConversationStatus.Answered : 0);
				var value = (unread == true ? ConversationStatus.Unread : 0) | (flagged == true ? ConversationStatus.Flagged : 0) |
					(answered == true ? ConversationStatus.Answered : 0);

				conversation.Status.Update (uid, mask, value, journalKey);
			}

			if (statusRefreshPending)
				return;

			statusRefreshPending = true;
			Dispatcher.UIThread.Post (() => {
				statusRefreshPending = false;

				foreach (var container in Messages.GetRealizedContainers ()) {
					if (container is ListBoxItem { Content: ConversationRow { Expanded: false } } row)
						UpdateRowState (row);
				}
			});
		}

		/// <summary>
		/// Gets journaled memberships tracked by this virtual result, including collapsed replies.
		/// </summary>
		internal IEnumerable<(Guid Key, UniqueId Uid)> JournaledConversationMembers => conversation?.Status.Journaled ?? [];

		/// <summary>
		/// Signals that a layout refresh restored or regrouped the selection without a user selection change.
		/// </summary>
		internal event Action? ConversationMembersChanged;

		/// <summary>
		/// Gets whether more summaries can still change the selected message's conversation.
		/// </summary>
		internal bool ConversationIncomplete => conversation is { } view && (view.Layout?.Nodes.Length ?? 0) < view.Result.Count;

		/// <summary>
		/// Gets the selected collapsed branch, without walking ancestors of an explicitly selected reply.
		/// </summary>
		internal ConversationRow? CollapsedSelection => SelectedCount == 1 && Messages.SelectedItem is ConversationRow { Expanded: false, HasReplies: true } row ? row : null;

		static UniqueId ConversationUid (object row)
		{
			return row is InboxRow remote ? remote.Uid : new UniqueId (checked ((uint) ((ArchiveRow) row).Uid));
		}

		/// <summary>
		/// Captures the hidden replies represented by explicitly selected rows or by a single row's Delete or Archive button.
		/// </summary>
		/// <remarks>
		/// The caller already has the visible memberships. Resolve replies from the same projection before
		/// queueing the move, without reading any pages. Null means the conversation isn't fully identified.
		/// </remarks>
		internal List<UniqueId>? CaptureCollapsedReplies (IFolderEntry? clicked)
		{
			var replies = new List<UniqueId> ();
			IEnumerable<int> indexes = Messages.Selection.SelectedIndexes;

			if (!threaded)
				return replies;

			if (clicked != null) {
				var container = preparedRows.FirstOrDefault (row => ReferenceEquals (row.Tag, clicked));
				int index = container == null ? -1 : Messages.IndexFromContainer (container);

				if (index < 0 || Messages.Items[index] is not ConversationRow thread || !ReferenceEquals (thread.Message, clicked))
					return null;

				indexes = [index];
			}

			foreach (int index in indexes) {
				if (Messages.Items[index] is not ConversationRow { HasReplies: true, Expanded: false } branch)
					continue;

				if (branch.Members != null) {
					replies.AddRange (branch.Members.Skip (1).Select (ConversationUid));
				} else if (conversation is { Layout: { } layout } view &&
					view.Status.CaptureReplyUids (layout, view.Position (index), view.Indented, ConversationUid (branch.Message)) is { } uids) {
					replies.AddRange (uids);
				} else {
					return null;
				}
			}

			return replies;
		}

		/// <summary>
		/// Resolves only this branch's summaries, newest first, without requesting any message bodies.
		/// </summary>
		internal async Task<IFolderEntry[]> ReadConversationAsync (ConversationRow row, CancellationToken cancellationToken)
		{
			IEnumerable<IFolderEntry> members;

			if (row.Members != null) {
				members = row.Members;
			} else {
				var view = conversation!;
				using var stop = CancellationTokenSource.CreateLinkedTokenSource (view.Stop.Token, cancellationToken);
				var finished = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

				// Folder shutdown must drain card summary reads before disposing the same backing store.
				view.PreviousViewport = view.PreviousViewport.IsCompletedSuccessfully ? finished.Task : Task.WhenAll (view.PreviousViewport, finished.Task);

				try {
					var rows = await view.Layout!.ReadMembersAsync (view.Position (Messages.SelectedIndex), view.Indented, view.ReadRawAsync, stop.Token);
					var root = (IFolderEntry) row.Message;
					int index = rows.FindIndex (member => ConversationRow.Key (member) == ConversationRow.Key (root));

					if (index < 0)
						throw new InvalidOperationException ("The conversation changed. Refresh the folder to read it.");

					rows[index] = root;
					members = rows;
				} finally {
					finished.SetResult ();
				}
			}

			return members.OrderByDescending (entry => ((IMessageListItem) entry).Received).ToArray ();
		}

		/// <summary>
		/// Gets the current foreground page request in either display mode, independent of the thread metadata scan.
		/// </summary>
		internal Task ViewportWork => (conversation?.List ?? source as VirtualMessageList)?.ViewportWork ?? Task.CompletedTask;

		/// <summary>
		/// Gets the current conversation layout scan so optional background preview work can yield to it.
		/// </summary>
		internal Task ConversationWork => conversation?.Build ?? Task.CompletedTask;

		/// <summary>
		/// Cancels conversation metadata and viewport work before the backing store is released.
		/// </summary>
		internal Task StopConversationView ()
		{
			if (conversation is { } view) {
				conversation = null;
				view.Stop.Cancel ();
				view.List.CollectionChanged -= OnVirtualRowChanged;
				view.List.Dispose ();

				var work = Task.WhenAll (view.PreviousViewport, view.List.ViewportWork, view.Build);
				conversationDrain = conversationDrain.IsCompleted ? work : Task.WhenAll (conversationDrain, work);
				view.Stop.Dispose ();
			}

			return conversationDrain;
		}

		/// <summary>
		/// Publishes all result slots immediately, then replaces provisional sort positions with a folder-wide thread layout.
		/// </summary>
		internal void SetConversationSource (FolderResult result, IReadOnlyDictionary<int, object> seed, Action<Exception> error,
			Action shown, Task? backfill = null)
		{
			ItemsSource = null;

			var view = conversation = new ConversationView { Result = result, Status = new ConversationLayout.StatusIndex (result.Count),
				Error = error, Shown = shown, Indented = IndentConversations };
			int prefix = 0;

			view.Observe (seed);

			while (seed.ContainsKey (prefix))
				prefix++;

			var summaries = Enumerable.Range (0, prefix).Select (i => ConversationLayout.Summary ((IFolderEntry) seed[i], i)).ToArray ();

			if (prefix > 0) {
				view.Layout = ConversationLayout.Build (summaries, prefix, CancellationToken.None, NewestRepliesFirst);
				view.Collapsed = view.Layout.UpdatedFolds (null, view.Collapsed, view.Indented);
				view.Visible = view.Layout.Visible (view.Collapsed, view.Indented);
			}

			BindConversation (view, seed, [], Filter == FolderFilter.All ? (int?) unfilteredOffset : null);

			if (prefix < result.Count)
				view.Build = BuildConversationsAsync (view, backfill, summaries);
		}

		async Task BuildConversationsAsync (ConversationView view, Task? backfill, MessageSummary[] initial)
		{
			var stop = view.Stop.Token;

			try {
				// The provisional list already has the full extent. Let the dedicated
				// downloader fill the cache instead of fetching it again on the viewport connection.
				if (backfill != null)
					await backfill.WaitAsync (stop);

				using var timing = ActionTiming.Begin ("conversation.layout");

				var layout = await ConversationLayout.ReadAsync (view.Result.Count, async (start, count, cancellationToken) => {
					await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);

					cancellationToken.ThrowIfCancellationRequested ();

					await view.List.ViewportWork.WaitAsync (cancellationToken);

					var page = await view.ReadRawAsync (start, count, cancellationToken);

					view.Observe (page);
					return page;
				}, stop, NewestRepliesFirst, prefix => PublishLayoutAsync (view, prefix, stop), initial);

				stop.ThrowIfCancellationRequested ();

				await PublishLayoutAsync (view, layout, stop);
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// The folder, sort, or result snapshot was replaced.
			} catch (Exception ex) {
				if (!stop.IsCancellationRequested) {
					if (view.RevealMoveNeighbor && view.UnresolvedTop.HasValue)
						QueueViewportRestore (null, Messages.SelectedIndex);

					view.Error (ex);
				}
			} finally {
				view.UnresolvedTop = null;
				view.RevealMoveNeighbor = false;
			}

			async Task PublishLayoutAsync (ConversationView view, ConversationLayout layout, CancellationToken stop)
			{
				var roots = new Dictionary<int, object> ();

				// A newly discovered root can be outside the viewport. Load its summary before
				// rebinding so restoring the selection never depends on selecting a placeholder.
				HashSet<int> folds;

				while (true) {
					folds = layout.UpdatedFolds (view.Layout, view.Collapsed, view.Indented);

					if (view.RevealMoveNeighbor && Messages.SelectedIndex >= 0)
						layout.Reveal (folds, view.Position (Messages.SelectedIndex), view.Indented);

					var missing = Messages.Selection.SelectedIndexes.Select (view.Position)
						.Select (pos => layout.VisibleRepresentative (folds, pos, view.Indented)).Where (pos => !roots.ContainsKey (pos) &&
							!view.List.ResidentPositions.ContainsKey (view.Index (pos))).Distinct ().ToArray ();

					if (missing.Length == 0)
						break;

					foreach (int pos in missing) {
						var page = await view.ReadRawAsync (pos, 1, stop);

						stop.ThrowIfCancellationRequested ();

						roots.Add (pos, page[pos]);
					}
				}

				ReprojectConversation (view, replacement: layout, roots: roots, folds: folds);
			}
		}

		int RevealConversationPosition (ConversationView view, int position)
		{
			int index = view.Index (position);

			if (index >= 0 || view.Layout == null)
				return index;

			view.Layout.Reveal (view.Collapsed, position, view.Indented);
			ReprojectConversation (view);

			return view.Index (position);
		}

		void ReprojectConversation (ConversationView view, int? select = null, ConversationLayout? replacement = null, Dictionary<int, object>? roots = null,
			HashSet<int>? folds = null)
		{
			var seed = view.List.ResidentPositions.ToDictionary (p => view.Position (p.Key), p => ((ConversationRow) p.Value).Message);
			var selected = Messages.Selection.SelectedIndexes.Select (view.Position).ToArray ();
			var anchor = restorePending && pendingAnchor.HasValue ? pendingAnchor : CaptureLayoutAnchor ();
			int index = Math.Clamp (anchor?.Index ?? TopIndex (), 0, Math.Max (0, view.List.Count - 1));
			int? top = index == 0 && anchor is not { HiddenFraction: > 0 } ? null : view.Position (index);
			double hiddenFraction = anchor?.HiddenFraction ?? 0;
			bool readingThread = replacement != null && CollapsedSelection != null;
			bool membersChanged = false;

			if (replacement != null) {
				view.Collapsed = folds!;

				// A mailbox-order result may not know the old top UID until the
				// scan reaches it. A provisional visible index is not a mailbox position.
				if (view.UnresolvedTop is { } original) {
					int position = view.Status.IndexOfUid (original.Uid, replacement.Nodes.Length);

					if (position >= 0) {
						top = position;
						hiddenFraction = original.HiddenFraction;
						view.UnresolvedTop = null;
					}
				}

				int previous = readingThread ? selected[0] : -1;

				for (int i = 0; i < selected.Length; i++)
					selected[i] = replacement.VisibleRepresentative (view.Collapsed, selected[i], view.Indented);

				if (readingThread)
					membersChanged = previous != selected[0] || !view.Layout!.Members (previous, view.Indented).SequenceEqual (replacement.Members (selected[0], view.Indented));

				foreach (var pair in roots!)
					seed[pair.Key] = pair.Value;
			}

			view.List.CollectionChanged -= OnVirtualRowChanged;
			view.List.Dispose ();

			view.PreviousViewport = view.PreviousViewport.IsCompleted ? view.List.ViewportWork : Task.WhenAll (view.PreviousViewport, view.List.ViewportWork);
			view.Layout = replacement ?? view.Layout;
			view.Indented = IndentConversations;

			view.Visible = view.Layout!.Visible (view.Collapsed, view.Indented);
			BindConversation (view, seed, select.HasValue ? [select.Value] : selected, top, hiddenFraction);

			if (replacement != null) {
				if (selected.Length != Messages.Selection.SelectedIndexes.Count)
					MessageSelected?.Invoke ();
				else if (selected.Length == 1 && (membersChanged || readingThread != (CollapsedSelection != null) || !ConversationIncomplete))
					ConversationMembersChanged?.Invoke ();
			}
		}

		void BindConversation (ConversationView view, IReadOnlyDictionary<int, object> seed, int[] selected, int? top, double hiddenFraction = 0)
		{
			var initial = new Dictionary<int, object> ();
			var restore = selected.ToHashSet ();
			int topIndex = 0;

			// Remap resident rows in one pass, not one whole-folder search per row.
			if (view.Visible is { } visible && visible.Length != view.Layout!.Nodes.Length) {
				int anchor = top is >= 0 && top < view.Layout.Nodes.Length ? view.Layout.Index (top.Value, view.Indented) : -1;

				for (int i = 0; i < visible.Length; i++) {
					int pos = visible[i].Position;

					if (seed.TryGetValue (pos, out var row))
						initial.Add (i, view.Wrap (i, row));

					if (anchor >= 0 && view.Layout.Index (pos, view.Indented) <= anchor)
						topIndex = i;
				}

				foreach (var pair in seed) {
					if (pair.Key >= view.Layout.Nodes.Length) {
						int index = view.Index (pair.Key);

						initial.Add (index, view.Wrap (index, pair.Value));
					}
				}

				if (top >= view.Layout.Nodes.Length)
					topIndex = view.Index (top.Value);
			} else {
				foreach (var pair in seed) {
					int index = view.Index (pair.Key);

					initial.Add (index, view.Wrap (index, pair.Value));
				}

				if (top is int position && (uint) position < (uint) view.Result.Count)
					topIndex = view.Index (position);
			}

			var cached = view.Result.ReadCachedRangeAsync;
			int hidden = (view.Layout?.Nodes.Length ?? 0) - (view.Visible?.Length ?? 0);
			var list = view.List = new VirtualMessageList (Dispatcher.UIThread, view.Result.Count - hidden,
				(start, count, cancellationToken) => view.ReadAsync (start, count, cancellationToken, view.Result.ReadRangeAsync),
				view.Error, () => Messages.Selection.SelectedItems.OfType<object> ().ToHashSet (ReferenceEqualityComparer.Instance), null, initial,
				cached == null ? null : (start, count, cancellationToken) => view.ReadAsync (start, count, cancellationToken, cached));

			list.RowsShown = view.Shown;
			list.CollectionChanged += OnVirtualRowChanged;

			// Commands enumerate message identities; display indexes belong only to this projection.
			source = list.ResidentRows.Cast<ConversationRow> ().Select (row => row.Message);

			bool previous = updatingReadRow;

			updatingReadRow = true;

			try {
				Messages.ItemsSource = list;

				foreach (int i in initial.Keys) {
					if (restore.Contains (view.Position (i)))
						Messages.Selection.Select (i);
				}

				RestoreFilterSelection (initial.Values);
			} finally {
				updatingReadRow = previous;
			}

			topIndex = Math.Clamp (topIndex, 0, Math.Max (0, list.Count - 1));
			list.SetViewport (topIndex, ViewportRows ().Count);

			int? reveal = view.RevealMoveNeighbor && Messages.SelectedIndex >= 0 ? Messages.SelectedIndex : null;

			if (topIndex > 0 || hiddenFraction > 0 || reveal.HasValue)
				QueueViewportRestore ((topIndex, hiddenFraction), reveal);
		}
	}
}
