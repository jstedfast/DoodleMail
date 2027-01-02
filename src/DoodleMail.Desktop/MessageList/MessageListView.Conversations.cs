// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	public partial class MessageListView
	{
		/// <summary>
		/// Maintains one folder snapshot while its conversation layout and visible rows change.
		/// </summary>
		/// <remarks>
		/// Each projection owns a virtual list. Selections and folds use backing positions so
		/// replacing that list does not confuse a visible index with a different membership.
		/// </remarks>
		sealed class ConversationView
		{
			/// <summary>
			/// Cancels the layout scan and linked branch reads when this result is retired.
			/// </summary>
			internal readonly CancellationTokenSource Stop = new CancellationTokenSource ();
			/// <summary>
			/// Backing positions of messages whose descendants are hidden.
			/// </summary>
			internal HashSet<int> Collapsed = [];

			/// <summary>
			/// Tracks outstanding loads from earlier projections and branch reads that still use the backing store.
			/// </summary>
			internal Task PreviousViewport = Task.CompletedTask;
			/// <summary>
			/// Visible nodes in the scanned prefix, or null while all rows still use backing order.
			/// </summary>
			internal ConversationLayout.Node[]? Visible;
			/// <summary>
			/// Reports failures from the virtual list and the conversation scan to the folder owner.
			/// </summary>
			internal required Action<Exception> Error;
			/// <summary>
			/// Tracks the metadata scan through publication of the final conversation layout.
			/// </summary>
			internal Task Build = Task.CompletedTask;
			/// <summary>
			/// The virtual list serving the current projection, replaced when folds or threading change.
			/// </summary>
			internal VirtualMessageList List = null!;
			/// <summary>
			/// The original folder result whose positions remain stable across projections.
			/// </summary>
			internal required FolderResult Result;
			/// <summary>
			/// Retains membership identities and flags even after the corresponding summaries leave the viewport.
			/// </summary>
			internal required ConversationLayout.StatusIndex Status;
			/// <summary>
			/// The most recently published layout, or null before the first prefix is threaded.
			/// </summary>
			internal ConversationLayout? Layout;
			/// <summary>
			/// Whether the current projection uses nested branches instead of flat chronological replies.
			/// </summary>
			internal bool Indented;
			/// <summary>
			/// Notifies the owner when all rows in the current viewport have been loaded.
			/// </summary>
			internal required Action Shown;
			/// <summary>
			/// The previous top membership and clipped fraction awaiting a match in a later scanned prefix.
			/// </summary>
			internal (UniqueId Uid, double HiddenFraction)? UnresolvedTop;
			/// <summary>
			/// Whether subsequent layouts should reopen ancestors of the neighbor selected after a move.
			/// </summary>
			internal bool RevealMoveNeighbor;

			/// <summary>
			/// Resolves a visible slot to the backing result position.
			/// </summary>
			/// <param name="index">Zero-based display index in the current projection.</param>
			/// <returns>The zero-based position in the original folder result.</returns>
			internal int Position (int index) => NodeAt (index).Position;

			/// <summary>
			/// Resolves a row in either the threaded portion or the still-unscanned tail.
			/// </summary>
			/// <param name="index">Zero-based display index after folding.</param>
			/// <returns>The visible node, or a provisional root until its backing position has been scanned.</returns>
			internal ConversationLayout.Node NodeAt (int index) => Visible == null ? new ConversationLayout.Node (index, 0, false) : Layout!.NodeAt (Visible, index);

			/// <summary>
			/// Locates a result position, or returns -1 when hidden under a collapsed ancestor.
			/// </summary>
			/// <param name="position">Zero-based position in the original folder result.</param>
			/// <returns>The current display index, or -1 for a folded-away reply.</returns>
			internal int Index (int position) => Visible == null ? position : Layout!.VisibleIndex (Visible, position, Indented);

			/// <summary>
			/// Adds the current indentation and disclosure state to a loaded message.
			/// </summary>
			/// <param name="index">Display index of the loaded row.</param>
			/// <param name="row">Unwrapped summary at the corresponding backing position.</param>
			/// <returns>A conversation row that consults the in-memory status index if it represents hidden replies.</returns>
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
			/// Records membership identities and flags for hidden replies without retaining the rows.
			/// </summary>
			/// <param name="rows">Unwrapped summaries keyed by absolute backing position.</param>
			internal void Observe (IReadOnlyDictionary<int, object> rows)
			{
				foreach (var (position, row) in rows)
					Status.Observe (position, ConversationUid (row), ConversationRow.StatusOf (row));
			}

			/// <summary>
			/// Gives foreground viewport requests priority over the next background thread page.
			/// </summary>
			internal async Task WaitForViewportAsync (CancellationToken cancellationToken)
			{
				await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);

				cancellationToken.ThrowIfCancellationRequested ();

				await List.ViewportWork.WaitAsync (cancellationToken);
			}

			/// <summary>
			/// Reads only conversation fields from the ordered replica snapshot, then records
			/// hidden-reply indicators on the UI thread without retaining full display rows.
			/// </summary>
			internal async Task AppendReplicaThreadsAsync (int start, int count, List<MessageSummary> summaries, CancellationToken cancellationToken)
			{
				await WaitForViewportAsync (cancellationToken);

				var rows = await Task.Run (() => {
					var page = Result.Replica!.ReadThreads (start, count, cancellationToken);

					foreach (var row in page) {
						cancellationToken.ThrowIfCancellationRequested ();
						summaries.Add (ConversationLayout.Summary (row));
					}

					return page;
				}, cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				foreach (var row in rows) {
					var status = ((row.Flags & MessageFlags.Seen) == 0 ? ConversationStatus.Unread : 0) |
						((row.Flags & MessageFlags.Flagged) != 0 ? ConversationStatus.Flagged : 0) |
						((row.Flags & MessageFlags.Answered) != 0 ? ConversationStatus.Answered : 0) |
						(row.HasAttachments ? ConversationStatus.Attached : 0);

					Status.Observe (row.Position, row.UniqueId, status);
				}
			}

			/// <summary>
			/// Loads a display window, combining adjacent backing positions into one range read.
			/// </summary>
			/// <param name="start">Zero-based index of the first visible slot to load.</param>
			/// <param name="count">Number of display slots to request.</param>
			/// <param name="cancellationToken">Cancellation for the range reads and projection checks.</param>
			/// <param name="read">Reads a backing start and length, returning unwrapped summaries by backing position.</param>
			/// <returns>Available conversation rows keyed by absolute display index, omitting missing summaries.</returns>
			/// <exception cref="OperationCanceledException">
			/// The display window read was canceled.
			/// </exception>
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
			/// <remarks>
			/// The range is independent of the current folds. Without a cache-only reader, the entire
			/// range goes to the source, which may need the network.
			/// </remarks>
			/// <param name="start">First zero-based backing position to read.</param>
			/// <param name="count">Number of consecutive backing positions to request.</param>
			/// <param name="cancellationToken">Cancellation for cache and source reads.</param>
			/// <returns>Available unwrapped summaries keyed by absolute backing position.</returns>
			/// <exception cref="OperationCanceledException">
			/// The result read was canceled.
			/// </exception>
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
		/// </summary>
		/// <remarks>
		/// Unspecified indicators retain their current values. A virtual result remembers edits
		/// even if the affected membership has not yet been reached by the scan.
		/// </remarks>
		/// <param name="uid">Local membership UID with validity zero, or IMAP UID qualified by the mailbox generation.</param>
		/// <param name="unread">New unread state, or null to leave it unchanged.</param>
		/// <param name="flagged">New follow-up flag, or null to leave it unchanged.</param>
		/// <param name="answered">New answered state, or null to leave it unchanged.</param>
		/// <param name="journalKey">Optional IMAP cache key for subsequent flag reconciliation.</param>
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
		/// <value>Cache keys paired with generation-qualified UIDs, or an empty sequence outside a virtual conversation view.</value>
		internal IEnumerable<(Guid Key, UniqueId Uid)> JournaledConversationMembers => conversation?.Status.Journaled ?? [];

		/// <summary>
		/// Signals that a layout refresh restored or regrouped the selection without a user selection change.
		/// </summary>
		internal event Action? ConversationMembersChanged;

		/// <summary>
		/// Gets whether more summaries can still change the selected message's conversation.
		/// </summary>
		/// <value>True when the published layout covers fewer positions than the virtual folder result.</value>
		internal bool ConversationIncomplete => conversation is { } view && (view.Layout?.Nodes.Length ?? 0) < view.Result.Count;

		/// <summary>
		/// Gets the selected collapsed branch, without walking ancestors of an explicitly selected reply.
		/// </summary>
		/// <value>The folded parent if it is the sole selection, or null otherwise.</value>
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
		/// <param name="clicked">The message whose row command was invoked, or null to use all explicitly selected rows.</param>
		/// <returns>The hidden membership UIDs, an empty list for no hidden replies, or null if the target or replies cannot be verified.</returns>
		internal List<UniqueId>? CaptureCollapsedReplies (IFolderEntry? clicked)
		{
			return CaptureCollapsedReplies (clicked, null);
		}

		/// <summary>
		/// Captures hidden reply UIDs and, for replica actions, their exact backing result positions.
		/// A materialized branch without snapshot positions cannot authorize a replica edit.
		/// </summary>
		/// <returns>The hidden UIDs, or null if the branch cannot be verified as a whole.</returns>
		internal List<UniqueId>? CaptureCollapsedReplies (IFolderEntry? clicked, List<(int Position, UniqueId Uid)>? positions)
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
					if (positions != null)
						return null;

					replies.AddRange (branch.Members.Skip (1).Select (ConversationUid));
				} else if (conversation is { Layout: { } layout } view &&
					view.Status.CaptureReplyUids (layout, view.Position (index), view.Indented, ConversationUid (branch.Message)) is { } uids) {

					if (positions != null)
						positions.AddRange (layout.Members (view.Position (index), view.Indented).Skip (1).Zip (uids));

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
		/// <remarks>
		/// Materialized branches reuse their entries. A virtual branch reads its backing positions,
		/// checks that the selected membership still belongs to the branch and keeps its live row.
		/// Folder shutdown waits for those reads before releasing the store.
		/// </remarks>
		/// <param name="row">The currently selected collapsed branch.</param>
		/// <param name="cancellationToken">Cancellation for virtual reads, linked to the lifetime of the conversation view.</param>
		/// <returns>The root and its descendants sorted by descending receipt time.</returns>
		/// <exception cref="InvalidOperationException">
		/// A branch member is missing or the returned summaries no longer include the selected root.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The virtual read was canceled by the caller or by replacement of the view.
		/// </exception>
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
		/// <value>The active virtual list's viewport task, or a completed task for a materialized list.</value>
		internal Task ViewportWork => (conversation?.List ?? source as VirtualMessageList)?.ViewportWork ?? Task.CompletedTask;

		/// <summary>
		/// Gets the current conversation layout scan so optional background preview work can yield to it.
		/// </summary>
		/// <value>The scan and layout publication task, or a completed task when no scan is needed.</value>
		internal Task ConversationWork => conversation?.Build ?? Task.CompletedTask;

		/// <summary>
		/// Cancels conversation metadata and viewport work before the backing store is released.
		/// </summary>
		/// <remarks>
		/// Detaching the list does not immediately release the underlying readers. Await the returned
		/// task before disposing the store shared by current and retired projections.
		/// </remarks>
		/// <returns>A task covering outstanding scans, branch reads and viewport loads, including earlier shutdowns still in progress.</returns>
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
		/// <remarks>
		/// Only a contiguous prefix of the seed can be threaded immediately. Other seeded rows
		/// still populate the list while the scan waits for any dedicated summary download.
		/// </remarks>
		/// <param name="result">The snapshot defining the backing positions and range readers.</param>
		/// <param name="seed">Already loaded, unwrapped rows keyed by zero-based backing position.</param>
		/// <param name="error">Reports failures during page loading or background threading.</param>
		/// <param name="shown">Notifies the owner when the current visible range is populated.</param>
		/// <param name="backfill">Optional summary download to await before scanning the remaining positions.</param>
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

				Func<ConversationLayout, Task> publish = prefix => PublishLayoutAsync (view, prefix, stop);
				var layout = view.Result.Replica != null
					? await ConversationLayout.ReadSummariesAsync (view.Result.Count, view.AppendReplicaThreadsAsync, stop, NewestRepliesFirst, publish, initial)
					: await ConversationLayout.ReadAsync (view.Result.Count, async (start, count, cancellationToken) => {
						await view.WaitForViewportAsync (cancellationToken);

						var page = await view.ReadRawAsync (start, count, cancellationToken);

						view.Observe (page);
						return page;
					}, stop, NewestRepliesFirst, publish, initial);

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

				if (roots.Count == 0 && !view.UnresolvedTop.HasValue && !view.RevealMoveNeighbor &&
					view.Indented == IndentConversations && view.Collapsed.SetEquals (folds) && SameConversationOrder (view, layout)) {
					view.Layout = layout;
					view.Visible = layout.Visible (folds, view.Indented);

					if (!ConversationIncomplete && Messages.Selection.Count == 1)
						ConversationMembersChanged?.Invoke ();

					return;
				}

				ReprojectConversation (view, replacement: layout, roots: roots, folds: folds);
			}
		}

		static bool SameConversationOrder (ConversationView view, ConversationLayout layout)
		{
			var previous = view.Indented ? view.Layout?.Nodes : view.Layout?.FlatNodes;
			var nodes = view.Indented ? layout.Nodes : layout.FlatNodes;
			int prefix = previous?.Length ?? 0;

			// Compare hidden replies too: collapsed rows retain their branch's status lookup.
			if (!nodes.AsSpan (0, prefix).SequenceEqual (previous))
				return false;

			for (int i = prefix; i < nodes.Length; i++) {
				if (nodes[i] != new ConversationLayout.Node (i, 0, false))
					return false;
			}

			return true;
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
