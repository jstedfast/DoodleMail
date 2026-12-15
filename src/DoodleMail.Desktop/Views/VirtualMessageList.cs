// SPDX-License-Identifier: GPL-3.0-only

using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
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
			/// <remarks>
			/// The label distinguishes a missing row from a loaded message with an empty subject.
			/// </remarks>
			/// <value>“Message not loaded”, rather than a fabricated subject.</value>
			public string Subject {
				get {
					return "Message not loaded";
				}
			}

			/// <summary>
			/// Gets the temporary sender badge.
			/// </summary>
			/// <remarks>
			/// The placeholder badge does not expose an address until the real row arrives.
			/// </remarks>
			/// <value>An ellipsis until the real sender becomes available.</value>
			public string Sender {
				get {
					return "…";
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
		readonly Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>>? readCached;
		readonly Dispatcher dispatcher;
		readonly Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> loadRange;
		readonly Action<Exception> reportError;
		readonly Func<HashSet<object>> selectedRows;
		Action? firstPage;
		CancellationTokenSource? active;
		int start, end;
		int visibleStart, visibleEnd;
		int loadingStart, loadingEnd;
		bool pending, pumping, disposed;

		/// <summary>
		/// Creates a fixed-size mailbox view with optional resident rows.
		/// </summary>
		/// <remarks>
		/// Construction does not fetch anything; viewport requests determine when loading begins.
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
		/// The window includes neighboring blocks; scrolling away from an active range can cancel its request.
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

			visibleStart = first;
			visibleEnd = (int) Math.Min (Count, after);

			if (from == start && to == end)
				return;

			(start, end) = (from, to);
			pending = true;

			if (loadingEnd > loadingStart && (to <= loadingStart || from >= loadingEnd))
				active?.Cancel ();

			if (pumping)
				return;

			pumping = true;
			ViewportWork = dispatcher.InvokeAsync (new Func<Task> (PumpAsync), DispatcherPriority.Background);
		}

		/// <summary>
		/// Gets the task for the scheduled viewport load, including newer requests coalesced into the same load.
		/// </summary>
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
		/// Gets or sets the callback for a settled viewport request.
		/// </summary>
		/// <remarks>
		/// The callback receives resident rows after the current request finishes without cancellation or a newer pending viewport.
		/// </remarks>
		/// <value>An optional observer of the resident row collection.</value>
		internal Action<IReadOnlyCollection<object>>? RowsShown { get; set; }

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

						if (from == to || request.IsCancellationRequested)
							continue;

						loadingStart = from;
						loadingEnd = to;

						int first = Math.Clamp (visibleStart, from, to);
						int last = Math.Clamp (visibleEnd, first, to);

						await LoadWindowAsync (first, last, timing, request.Token);

						if (!pending) {
							await LoadWindowAsync (last, to, timing, request.Token);
							await LoadWindowAsync (from, first, timing, request.Token);
						}
					} catch (Exception ex) {
						timing.Mark (request.IsCancellationRequested ? "canceled" : "failed");

						if (!request.IsCancellationRequested)
							reportError (ex);
					} finally {
						active = null;
						loadingStart = loadingEnd = 0;
						if (!disposed && !pending && !request.IsCancellationRequested)
							RowsShown?.Invoke (rows.Values);
					}
				}
			} finally {
				pumping = false;
			}
		}

		async Task LoadWindowAsync (int from, int to, ActionTiming timing, CancellationToken cancellationToken)
		{
			while (from < to && rows.ContainsKey (from))
				from++;

			if (from == to || cancellationToken.IsCancellationRequested || pending)
				return;

			if (readCached != null) {
				var cached = await readCached (from, to - from, cancellationToken);

				ShowRange (cached, from, to, cancellationToken);
				timing.Mark ("cache-rows-shown", requested: to - from, returned: cached.Count);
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

				var page = await loadRange (gap, pos - gap, cancellationToken);

				ShowRange (page, gap, pos, cancellationToken);
				timing.Mark ("rows-shown", requested: pos - gap, returned: page.Count);
			}
		}

		void ShowRange (IReadOnlyDictionary<int, object> page, int from, int to, CancellationToken cancellationToken)
		{
			for (int index = Math.Max (from, start); index < Math.Min (to, end) && !cancellationToken.IsCancellationRequested; index++) {
				if (!rows.ContainsKey (index) && page.TryGetValue (index, out var row)) {
					Replace (index, row);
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
		/// Cancels outstanding viewport work and releases resident rows.
		/// </remarks>
		public void Dispose ()
		{
			disposed = true;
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
