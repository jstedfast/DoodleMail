// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Threading;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class MessageListView
	{
		sealed class ConversationView
		{
			internal readonly CancellationTokenSource Stop = new CancellationTokenSource ();
			internal readonly HashSet<int> Collapsed = [];

			internal Task PreviousViewport = Task.CompletedTask;
			internal ConversationLayout.Node[]? Visible;
			internal required Action<Exception> Error;
			internal Task Build = Task.CompletedTask;
			internal VirtualMessageList List = null!;
			internal required FolderResult Result;
			internal ConversationLayout? Layout;
			internal bool Indented;
			internal required Action Shown;

			/// <summary>
			/// Resolves a visible slot to the backing result position.
			/// </summary>
			internal int Position (int index) => Visible == null ? index : Visible[index].Position;

			/// <summary>
			/// Locates a result position, or returns -1 when hidden under a collapsed ancestor.
			/// </summary>
			internal int Index (int position) => Visible == null ? position : Visible.Length == Result.Count ?
				Layout!.Index (position, Indented) : Array.FindIndex (Visible, n => n.Position == position);

			/// <summary>
			/// Adds the current indentation and disclosure state to a loaded message.
			/// </summary>
			internal ConversationRow Wrap (int index, object row)
			{
				var node = Visible == null ? new ConversationLayout.Node (index, 0, false) : Visible[index];
				return new ConversationRow (row, node.Depth, node.HasReplies, !Collapsed.Contains (node.Position));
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

			var view = conversation = new ConversationView { Result = result, Error = error, Shown = shown };

			BindConversation (view, seed, [], Filter == FolderFilter.All ? (int?) unfilteredOffset : null);
			view.Build = BuildConversationsAsync (view, backfill);
		}

		async Task BuildConversationsAsync (ConversationView view, Task? backfill)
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

					return await view.ReadRawAsync (start, count, cancellationToken);
				}, stop, NewestRepliesFirst);

				stop.ThrowIfCancellationRequested ();

				view.Layout = layout;
				ReprojectConversation (view);
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// The folder, sort, or result snapshot was replaced.
			} catch (Exception ex) {
				if (!stop.IsCancellationRequested)
					view.Error (ex);
			}
		}

		int RevealConversationPosition (ConversationView view, int position)
		{
			int index = view.Index (position);

			if (index >= 0 || view.Layout == null)
				return index;

			var full = view.Indented ? view.Layout.Nodes : view.Layout.FlatNodes;
			int at = view.Layout.Index (position, view.Indented);
			int depth = full[at].Depth;

			for (int i = at - 1; depth > 0 && i >= 0; i--) {
				if (full[i].Depth < depth) {
					view.Collapsed.Remove (full[i].Position);
					depth = full[i].Depth;
				}
			}

			ReprojectConversation (view);

			return view.Index (position);
		}

		void ReprojectConversation (ConversationView view, int? select = null)
		{
			var seed = view.List.ResidentPositions.ToDictionary (p => view.Position (p.Key), p => ((ConversationRow) p.Value).Message);
			var selected = Messages.Selection.SelectedIndexes.Select (view.Position).ToArray ();
			int index = Math.Clamp (TopIndex (), 0, Math.Max (0, view.List.Count - 1));
			int? top = index == 0 ? null : view.Position (index);

			view.List.CollectionChanged -= OnVirtualRowChanged;
			view.List.Dispose ();

			view.PreviousViewport = view.PreviousViewport.IsCompleted ? view.List.ViewportWork : Task.WhenAll (view.PreviousViewport, view.List.ViewportWork);
			view.Indented = IndentConversations;
			view.Visible = view.Layout!.Visible (view.Collapsed, view.Indented);
			BindConversation (view, seed, select.HasValue ? [select.Value] : selected, top);
		}

		void BindConversation (ConversationView view, IReadOnlyDictionary<int, object> seed, int[] selected, int? top)
		{
			var initial = new Dictionary<int, object> ();
			var restore = selected.ToHashSet ();
			int topIndex = 0;

			// Remap resident rows in one pass, not one whole-folder search per row.
			if (view.Visible is { } visible && view.Collapsed.Count > 0) {
				for (int i = 0; i < visible.Length; i++) {
					int pos = visible[i].Position;

					if (seed.TryGetValue (pos, out var row))
						initial.Add (i, view.Wrap (i, row));

					if (pos == top)
						topIndex = i;
				}
			} else {
				foreach (var pair in seed) {
					int index = view.Index (pair.Key);
					initial.Add (index, view.Wrap (index, pair.Value));
				}

				if (top is int position && (uint) position < (uint) view.Result.Count)
					topIndex = view.Index (position);
			}

			var cached = view.Result.ReadCachedRangeAsync;
			var list = view.List = new VirtualMessageList (Dispatcher.UIThread, view.Visible?.Length ?? view.Result.Count,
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

			if (topIndex > 0)
				QueueRestore (() => ScrollToIndex (topIndex));
		}
	}
}
