// SPDX-License-Identifier: GPL-3.0-only

using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Net.NetworkInformation;
using DoodleMail.Storage;
using Avalonia.Threading;

namespace DoodleMail.Desktop {
	// Avalonia's ItemsSourceView uses this IList directly, without copying it. Indexing (including
	// the virtualizing panel probing realized or focused items) must never imply I/O or grow the resident window.
	/// <summary>
	/// Presents a mailbox as an indexed list while keeping only a window of rows resident.
	/// </summary>
	/// <remarks>
	/// The virtualizing panel indexes only realized slots, but it may probe an index merely to lay out the list. Indexing
	/// returns a placeholder for an unloaded row; viewport changes drive the actual I/O. Nothing in the list view enumerates
	/// a virtual source: text search is disabled for it and selection works with indices.
	/// </remarks>
	internal sealed class VirtualMessageList : IList, INotifyCollectionChanged, IDisposable
	{
		/// <summary>
		/// Supplies bindable display values for a message outside the loaded window.
		/// </summary>
		/// <remarks>
		/// The list control may probe arbitrary indices. Creating a placeholder does not start I/O;
		/// the viewport determines which rows the loader requests.
		/// </remarks>
		/// <param name="Owner">List whose unloaded slot this object represents.</param>
		/// <param name="Index">Zero-based slot in that list.</param>
		internal sealed record Placeholder (VirtualMessageList Owner, int Index) : IMessageListItem
		{
			/// <summary>
			/// Gets the subject label for an unloaded row.
			/// </summary>
			/// <value>Always empty. A loaded summary replaces this placeholder rather than changing its subject.</value>
			public string Subject {
				get {
					return string.Empty;
				}
			}

			/// <summary>
			/// Gets the sender label for an unloaded row.
			/// </summary>
			/// <value>Always empty because the placeholder does not hold sender information.</value>
			public string Sender {
				get {
					return string.Empty;
				}
			}

			/// <summary>
			/// Gets the preview text for the list template.
			/// </summary>
			/// <remarks>
			/// An unloaded slot provides no content for the preview line.
			/// </remarks>
			/// <value>Null because no snippet is available for an unloaded row.</value>
			public string? Preview {
				get {
					return null;
				}
			}

			/// <summary>
			/// Gets the receipt time for the date column.
			/// </summary>
			/// <remarks>
			/// No synthetic date is shown while the row is outside the loaded window.
			/// </remarks>
			/// <value>Null so the column remains empty until the row is loaded.</value>
			public DateTimeOffset? Received {
				get {
					return null;
				}
			}

			/// <summary>
			/// Gets the unread styling flag for the list template.
			/// </summary>
			/// <remarks>
			/// The neutral style avoids marking an unknown message as unread.
			/// </remarks>
			/// <value>False to suppress emphasis; the actual read state is not yet known.</value>
			public bool Unread {
				get {
					return false;
				}
			}
		}

		const int Block = 32;
		const int MaxVisible = 1024; // Guard against transient or unconstrained layout measurements.
		readonly Dictionary<int, object> rows;
		readonly List<int> evictions = new List<int> ();
		readonly ViewportDemand demand = new ViewportDemand ();
		readonly Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>>? readCached;
		readonly Dispatcher dispatcher;
		readonly Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> loadRange;
		readonly Action<Exception> reportError;
		readonly Func<HashSet<object>> selectedRows;
		Action? firstPage;
		CancellationTokenSource? active;
		CancellationTokenSource? retryWait;
		int retrySeconds = 2;
		int start, end;
		int visibleStart, visibleEnd;
		int loadingStart, loadingEnd;
		long viewportChanged;
		bool upwards;
		bool fastFetch;
		bool pending, pumping, disposed;

		/// <summary>
		/// Creates a fixed-size mailbox view with optional resident rows.
		/// </summary>
		/// <remarks>
		/// Construction copies the initial index mapping without fetching rows. Viewport requests
		/// consult the cache before asking the range loader for gaps. The caller owns the readers
		/// and must keep them available until outstanding viewport work finishes.
		/// </remarks>
		/// <param name="dispatcher">UI dispatcher used to schedule viewport work.</param>
		/// <param name="count">Number of logical result slots.</param>
		/// <param name="loadRange">Loads missing rows by start index and count with cancellation.</param>
		/// <param name="reportError">Receives failures from a non-canceled request.</param>
		/// <param name="selectedRows">Captures the selected messages to keep resident during eviction.</param>
		/// <param name="firstPage">Optional callback invoked when the first missing row is filled.</param>
		/// <param name="initialRows">Optional resident rows keyed by absolute index.</param>
		/// <param name="readCached">Optional cache lookup performed before loading missing ranges.</param>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The count is negative.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The range loader or error callback is null.
		/// </exception>
		internal VirtualMessageList (Dispatcher dispatcher, int count,
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> loadRange,
			Action<Exception> reportError, Func<HashSet<object>> selectedRows, Action? firstPage,
			IReadOnlyDictionary<int, object>? initialRows,
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>>? readCached)
		{
			ArgumentOutOfRangeException.ThrowIfNegative (count);
			ArgumentNullException.ThrowIfNull (loadRange);
			ArgumentNullException.ThrowIfNull (reportError);

			this.dispatcher = dispatcher;
			this.loadRange = loadRange;
			this.reportError = reportError;
			this.selectedRows = selectedRows;
			this.firstPage = firstPage;
			this.readCached = readCached;

			Count = count;
			rows = initialRows == null ? new Dictionary<int, object> () : new Dictionary<int, object> (initialRows);
		}

		/// <summary>
		/// Schedules loading around the visible portion of the list.
		/// </summary>
		/// <remarks>
		/// Cache-backed lists finish an active network fetch while probing the latest visible range locally.
		/// </remarks>
		/// <param name="first">Index of the first visible slot.</param>
		/// <param name="visible">Estimated number of visible slots.</param>
		internal void SetViewport (int first, int visible)
		{
			if (disposed || Count == 0)
				return;

			first = Math.Clamp (first, 0, Count - 1);

			int from = Math.Max (0, first / Block * Block - Block);
			long after = (long) first + Math.Clamp (visible, 1, MaxVisible);
			int to = (int) Math.Min (Count, ((after + Block - 1) / Block + 1) * Block);
			bool moved = visibleStart != first || visibleEnd != Math.Min (Count, after);

			if (first != visibleStart)
				upwards = first < visibleStart;

			visibleStart = first;
			visibleEnd = (int) Math.Min (Count, after);

			if (readCached != null) {
				if (!moved)
					return;

				viewportChanged = Stopwatch.GetTimestamp ();

				// Reuse the prefetched window until its forward margin is nearly exhausted.
				if (first >= start && visibleEnd <= end &&
					(upwards ? start == 0 || first - start >= Block : end == Count || end - visibleEnd >= Block)) {
					(from, to) = (start, end);
				} else {
					(from, to) = ViewportDemand.Window (first, visibleEnd, Count, upwards);
				}

				demand.Move ();
			}

			bool offscreen = loadingEnd > loadingStart && (visibleEnd <= loadingStart || visibleStart >= loadingEnd);

			if (from == start && to == end && !(moved && (offscreen || readCached != null)))
				return;

			(start, end) = (from, to);

			if (offscreen && readCached == null)
				active?.Cancel ();

			QueueViewport ();
		}

		void QueueViewport ()
		{
			pending = true;

			if (pumping)
				return;

			pumping = true;
			ViewportWork = dispatcher.InvokeAsync (new Func<Task> (PumpAsync), DispatcherPriority.Background);
		}

		async Task RetryViewportAsync (TimeSpan delay)
		{
			using var stop = new CancellationTokenSource ();
			var online = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			NetworkAvailabilityChangedEventHandler changed = (_, e) => {
				if (e.IsAvailable)
					online.TrySetResult ();
			};

			retryWait = stop;
			NetworkChange.NetworkAvailabilityChanged += changed;

			try {
				await ViewportDemand.WaitForNetworkRetryAsync (online.Task, delay, NetworkInterface.GetIsNetworkAvailable, stop.Token);

				if (!stop.IsCancellationRequested && !disposed)
					QueueViewport ();
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			} finally {
				NetworkChange.NetworkAvailabilityChanged -= changed;

				if (retryWait == stop)
					retryWait = null;
			}
		}

		/// <summary>
		/// Gets the task for the scheduled viewport load, including newer requests coalesced into the same load.
		/// </summary>
		/// <remarks>
		/// Wait for this task before releasing resources used by the page readers. Canceling a
		/// viewport does not mean a request already sent to the server has finished.
		/// </remarks>
		/// <value>The current or most recently scheduled load, initially a completed task.</value>
		internal Task ViewportWork { get; private set; } = Task.CompletedTask;

		/// <summary>
		/// Yields an outstanding page load to foreground navigation and retries the latest viewport.
		/// </summary>
		internal void YieldViewport ()
		{
			if (active != null && !disposed) {
				pending = true;
				active.Cancel ();
			}
		}

		/// <summary>
		/// Gets or sets the callback for a populated viewport, independent of offscreen lookahead.
		/// </summary>
		/// <remarks>
		/// A newer scroll request takes precedence over notifying observers of the previous viewport.
		/// </remarks>
		/// <value>An optional callback invoked once every visible position has a resident row, before offscreen prefetch.</value>
		internal Action? RowsShown { get; set; }

		/// <summary>
		/// Gets the currently loaded rows without visiting unloaded slots or requesting pages.
		/// </summary>
		/// <value>The currently cached row objects, excluding unloaded positions.</value>
		internal IReadOnlyCollection<object> ResidentRows {
			get {
				return rows.Values;
			}
		}

		/// <summary>
		/// Gets the loaded rows keyed by their positions in this result.
		/// </summary>
		/// <remarks>
		/// Keys are indexes in this list, not UIDs. In a conversation view the indexes reflect
		/// the current folds. Copy any needed entries before yielding to another viewport update.
		/// </remarks>
		/// <value>A live mapping from zero-based result positions to resident rows.</value>
		internal IReadOnlyDictionary<int, object> ResidentPositions {
			get {
				return rows;
			}
		}

		async Task PumpAsync ()
		{
			try {
				// A slow loader that ignores cancellation must not start a backlog of
				// concurrent queries. After it returns, service only the latest demand.
				while (!disposed && pending) {
					pending = false;
					retryWait?.Cancel ();

					using var request = new CancellationTokenSource ();
					active = request;

					using var timing = ActionTiming.Begin ("list.viewport");

					try {
						int from = start, to = end;
						var pinned = selectedRows ();

						evictions.Clear ();

						foreach (var (index, row) in rows) {
							if ((index < from || index >= to) && !pinned.Contains (row))
								evictions.Add (index);
						}

						foreach (int index in evictions) {
							if (request.IsCancellationRequested)
								break;

							Replace (index, null);
						}

						while (from < to && rows.ContainsKey (from))
							from++;

						while (to > from && rows.ContainsKey (to - 1))
							to--;

						if (request.IsCancellationRequested)
							continue;

						int first = Math.Clamp (visibleStart, from, to);
						int last = Math.Clamp (visibleEnd, first, to);

						await LoadWindowAsync (first, last, timing, request.Token, visible: true);

						if (!pending && !request.IsCancellationRequested)
							retrySeconds = 2;

						if (RowsShown != null && !disposed && !pending && !request.IsCancellationRequested &&
							Enumerable.Range (visibleStart, visibleEnd - visibleStart).All (rows.ContainsKey)) {
							RowsShown ();
						}

						if (upwards && readCached != null) {
							await LoadWindowAsync (from, first, timing, request.Token);
							await LoadWindowAsync (last, to, timing, request.Token);
						} else if (!pending) {
							await LoadWindowAsync (last, to, timing, request.Token);
							await LoadWindowAsync (from, first, timing, request.Token);
						}
					} catch (Exception ex) {
						timing.Mark (request.IsCancellationRequested ? "canceled" : "failed");

						if (!request.IsCancellationRequested) {
							reportError (ex);

							if (!disposed && !pending && ImapWatchRecovery.IsTransportFailure (ex) &&
								Enumerable.Range (visibleStart, visibleEnd - visibleStart).Any (i => !rows.ContainsKey (i))) {
								timing.Mark ("waiting-for-network-retry");
								_ = RetryViewportAsync (TimeSpan.FromSeconds (retrySeconds));
								retrySeconds = Math.Min (retrySeconds * 2, 60);
							}
						}
					} finally {
						active = null;
						loadingStart = loadingEnd = 0;
					}
				}
			} finally {
				pumping = false;
			}
		}

		async Task LoadWindowAsync (int from, int to, ActionTiming timing, CancellationToken cancellationToken, bool visible = false)
		{
			while (from < to && rows.ContainsKey (from))
				from++;

			if (from == to || cancellationToken.IsCancellationRequested || pending)
				return;

			(loadingStart, loadingEnd) = (from, to);

			if (readCached != null) {
				var cached = await readCached (from, to - from, cancellationToken);

				ShowRange (cached, from, to, cancellationToken);
				timing.Mark ("cache-rows-shown", requested: to - from, returned: cached.Count);

				// Do not put a speculative remote page ahead of the next visible
				// miss until the foreground connection has demonstrated low latency.
				if (!visible) {
					if (!fastFetch || pending)
						return;

					(from, to) = ViewportDemand.NetworkLookahead (from, to, visibleStart, visibleEnd);
				}
			}

			int pos = from;

			while (pos < to && !cancellationToken.IsCancellationRequested && !pending) {
				if (rows.ContainsKey (pos)) {
					pos++;
					continue;
				}

				int gap = pos++;

				while (pos < to && !rows.ContainsKey (pos))
					pos++;

				(loadingStart, loadingEnd) = (gap, pos);

				if (readCached != null && visible && viewportChanged != 0 &&
					!await demand.WaitForScrollPauseAsync (Stopwatch.GetElapsedTime (viewportChanged), cancellationToken)) {
					return;
				}

				if (pending || cancellationToken.IsCancellationRequested)
					return;

				long started = Stopwatch.GetTimestamp ();
				var page = readCached == null ? await loadRange (gap, pos - gap, cancellationToken) :
					await demand.FetchAsync (() => loadRange (gap, pos - gap, cancellationToken),
						() => ProbeVisibleAsync (timing, cancellationToken));

				fastFetch = Stopwatch.GetElapsedTime (started) < TimeSpan.FromMilliseconds (250);
				ShowRange (page, gap, pos, cancellationToken, timing);
				timing.Mark ("rows-shown", requested: pos - gap, returned: page.Count);

				if (readCached != null && !visible && !fastFetch)
					return;
			}
		}

		async Task ProbeVisibleAsync (ActionTiming timing, CancellationToken cancellationToken)
		{
			int from = visibleStart, to = visibleEnd;

			while (from < to && rows.ContainsKey (from))
				from++;

			if (from == to || cancellationToken.IsCancellationRequested)
				return;

			var cached = await readCached! (from, to - from, cancellationToken);

			ShowRange (cached, from, to, cancellationToken);
			timing.Mark ("cache-rows-shown", requested: to - from, returned: cached.Count);
		}

		void ShowRange (IReadOnlyDictionary<int, object> page, int from, int to, CancellationToken cancellationToken, ActionTiming? fetched = null)
		{
			for (int index = Math.Max (from, start); index < Math.Min (to, end) && !cancellationToken.IsCancellationRequested; index++) {
				if (!rows.ContainsKey (index) && page.TryGetValue (index, out var row)) {
					Replace (index, row);

					if (fetched != null && viewportChanged != 0 && index >= visibleStart && index < visibleEnd) {
						fetched.MarkSince ("first-visible-miss-filled", viewportChanged);
						viewportChanged = 0;
					}

					firstPage?.Invoke ();
					firstPage = null;
				}
			}
		}

		/// <summary>
		/// Replaces a resident row or returns its slot to placeholder state.
		/// </summary>
		/// <remarks>
		/// A replacement notification keeps the list control's item index stable during loading and eviction.
		/// </remarks>
		/// <param name="index">Zero-based result slot to update.</param>
		/// <param name="row">New resident row, or null to evict it.</param>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The index is outside the result set.
		/// </exception>
		internal void Replace (int index, object? row)
		{
			object old = this[index];

			if (row == null)
				rows.Remove (index);
			else
				rows[index] = row;

			CollectionChanged?.Invoke (this, new NotifyCollectionChangedEventArgs (NotifyCollectionChangedAction.Replace, this[index], old, index));
		}

		/// <summary>
		/// Stops the list from servicing further viewport requests.
		/// </summary>
		/// <remarks>
		/// Releases resident rows and requests cancellation of any load and retry wait. Disposal
		/// does not block on the loader. Await <see cref="ViewportWork"/> before closing the store.
		/// </remarks>
		public void Dispose ()
		{
			disposed = true;
			retryWait?.Cancel ();
			active?.Cancel ();
			rows.Clear ();
		}

		/// <summary>
		/// Notifies listeners when the item displayed at a result index changes.
		/// </summary>
		/// <remarks>
		/// Replacement notifications preserve the slot index when a row is loaded or evicted.
		/// </remarks>
		public event NotifyCollectionChangedEventHandler? CollectionChanged;

		/// <summary>
		/// Gets the number of slots in the complete result set.
		/// </summary>
		/// <remarks>
		/// Evicting a row does not change the number of logical result slots.
		/// </remarks>
		/// <value>The full result count, including unloaded slots.</value>
		public int Count { get; }

		/// <summary>
		/// Gets the item currently representing a mailbox result at the given index.
		/// </summary>
		/// <remarks>
		/// Use viewport requests to load missing data rather than probing successive indices.
		/// </remarks>
		/// <param name="index">Zero-based position in the complete result set.</param>
		/// <value>The resident row or a placeholder; reading a slot does not initiate a fetch.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested position is outside the list.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// An attempt was made to assign a row.
		/// </exception>
		[AllowNull]
		public object this[int index] {
			get {
				if ((uint) index >= (uint) Count)
					throw new ArgumentOutOfRangeException (nameof (index));

				return rows.TryGetValue (index, out var row) ? row : new Placeholder (this, index);
			}
			set {
				throw new NotSupportedException ();
			}
		}

		/// <summary>
		/// Finds the result slot represented by a row or placeholder.
		/// </summary>
		/// <remarks>
		/// Matches resident rows by reference and placeholders by owner and still-unloaded index.
		/// </remarks>
		/// <param name="value">The row or placeholder to locate.</param>
		/// <returns>The zero-based result index, or -1 if no slot matches.</returns>
		public int IndexOf (object? value)
		{
			if (value is Placeholder p)
				return p.Owner == this && (uint) p.Index < (uint) Count && !rows.ContainsKey (p.Index) ? p.Index : -1;

			foreach (var pair in rows)
				if (ReferenceEquals (value, pair.Value))
					return pair.Key;

			return -1;
		}

		/// <summary>
		/// Checks whether a row or placeholder currently represents a slot in this list.
		/// </summary>
		/// <remarks>
		/// A placeholder stops matching once its slot is filled; resident rows match by reference.
		/// </remarks>
		/// <param name="value">The row or placeholder to check.</param>
		/// <returns>True if the item matches a slot in this list; otherwise false.</returns>
		public bool Contains (object? value)
		{
			return IndexOf (value) >= 0;
		}

		/// <summary>
		/// Enumerates mailbox results in index order.
		/// </summary>
		/// <remarks>
		/// Enumeration visits all slots without loading missing rows.
		/// </remarks>
		/// <returns>An enumerator yielding resident rows or placeholders.</returns>
		public IEnumerator GetEnumerator ()
		{
			for (int i = 0; i < Count; i++)
				yield return this[i];
		}

		/// <summary>
		/// Copies every slot into a destination array in result order.
		/// </summary>
		/// <remarks>
		/// Unloaded slots are copied as placeholders.
		/// </remarks>
		/// <param name="array">A one-dimensional, zero-based array that can hold the rows and placeholders.</param>
		/// <param name="index">Index in the destination at which to write the first slot.</param>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The destination offset is negative or leaves insufficient space.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination has more than one dimension and a slot is copied.
		/// </exception>
		/// <exception cref="InvalidCastException">
		/// A row or placeholder cannot be stored in the destination element type.
		/// </exception>
		public void CopyTo (Array array, int index)
		{
			if (index < 0 || (long) index + Count > array.Length)
				throw new ArgumentOutOfRangeException (nameof (index));

			for (int i = 0; i < Count; i++)
				array.SetValue (this[i], index + i);
		}

		/// <summary>
		/// Gets whether callers are prevented from modifying the result list.
		/// </summary>
		/// <remarks>
		/// The loader can replace the contents of a slot even though IList callers cannot assign it.
		/// </remarks>
		/// <value>True; viewport loading, rather than callers, replaces rows.</value>
		public bool IsReadOnly {
			get {
				return true;
			}
		}

		/// <summary>
		/// Gets whether the number of result slots is fixed.
		/// </summary>
		/// <remarks>
		/// A new result set requires a new list rather than an insertion or removal.
		/// </remarks>
		/// <value>True; the result count is fixed when the list is created.</value>
		public bool IsFixedSize {
			get {
				return true;
			}
		}

		/// <summary>
		/// Gets whether access to the virtual list is synchronized across threads.
		/// </summary>
		/// <remarks>
		/// Viewport changes and collection notifications are designed for the UI dispatcher.
		/// </remarks>
		/// <value>False; collection access is not synchronized.</value>
		public bool IsSynchronized {
			get {
				return false;
			}
		}

		/// <summary>
		/// Gets the object exposed for callers to coordinate collection access.
		/// </summary>
		/// <remarks>
		/// The collection does not take locks on this object when loading viewport rows.
		/// </remarks>
		/// <value>The list instance itself.</value>
		public object SyncRoot {
			get {
				return this;
			}
		}

		/// <summary>
		/// Rejects attempts to append a row to the fixed result set.
		/// </summary>
		/// <remarks>
		/// Additional mailbox hits require a result with a new logical count.
		/// </remarks>
		/// <param name="value">The row requested for addition.</param>
		/// <returns>No index is returned because this operation always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The result set cannot grow.
		/// </exception>
		public int Add (object? value)
		{
			throw new NotSupportedException ();
		}

		/// <summary>
		/// Rejects attempts to clear the mailbox result set.
		/// </summary>
		/// <remarks>
		/// Disposal releases resident rows without clearing the list's logical slots.
		/// </remarks>
		/// <exception cref="NotSupportedException">
		/// Callers cannot clear the result set.
		/// </exception>
		public void Clear ()
		{
			throw new NotSupportedException ();
		}

		/// <summary>
		/// Rejects attempts to insert a row between result slots.
		/// </summary>
		/// <remarks>
		/// Inserting a slot would invalidate the absolute indices used by range loaders.
		/// </remarks>
		/// <param name="index">The requested insertion index.</param>
		/// <param name="value">The row requested for insertion.</param>
		/// <exception cref="NotSupportedException">
		/// The result set cannot grow.
		/// </exception>
		public void Insert (int index, object? value)
		{
			throw new NotSupportedException ();
		}

		/// <summary>
		/// Rejects attempts to remove a row by value.
		/// </summary>
		/// <remarks>
		/// Eviction replaces a resident row with a placeholder instead of removing the slot.
		/// </remarks>
		/// <param name="value">The row requested for removal.</param>
		/// <exception cref="NotSupportedException">
		/// The result set cannot shrink.
		/// </exception>
		public void Remove (object? value)
		{
			throw new NotSupportedException ();
		}

		/// <summary>
		/// Rejects attempts to delete a result slot by index.
		/// </summary>
		/// <remarks>
		/// Slots keep their absolute result indices for the lifetime of the list.
		/// </remarks>
		/// <param name="index">The requested removal index.</param>
		/// <exception cref="NotSupportedException">
		/// The result set cannot shrink.
		/// </exception>
		public void RemoveAt (int index)
		{
			throw new NotSupportedException ();
		}
	}
}
