// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Diagnostics;
using System.IO;
using System.Collections.ObjectModel;
using System.Collections;
using System.Collections.Specialized;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays folder results and raises selection and sorting notifications.
	/// </summary>
	/// <remarks>
	/// A flat result can supply placeholders outside the viewport. In threaded mode the
	/// selection represents the underlying message rather than its conversation wrapper.
	/// </remarks>
	public partial class MessageListView : UserControl
	{
		/// <summary>
		/// Identifies the full-date pattern observed by realized message rows.
		/// </summary>
		public static readonly DependencyProperty ReceivedDatePatternProperty = DependencyProperty.Register (
			nameof (ReceivedDatePattern), typeof (string), typeof (MessageListView),
			new PropertyMetadata (Preferences.ReceivedDatePatterns[0], OnTimestampFormatChanged));

		/// <summary>
		/// Gets the application-selected format for dates outside the recent window.
		/// </summary>
		public string ReceivedDatePattern => (string) GetValue (ReceivedDatePatternProperty);

		/// <summary>
		/// Identifies the clock format observed by realized message rows.
		/// </summary>
		public static readonly DependencyProperty ReceivedTimePatternProperty = DependencyProperty.Register (
			nameof (ReceivedTimePattern), typeof (string), typeof (MessageListView), new PropertyMetadata ("h:mm tt", OnTimestampFormatChanged));

		/// <summary>
		/// Gets the clock pattern used for recent receipt timestamps.
		/// </summary>
		public string ReceivedTimePattern => (string) GetValue (ReceivedTimePatternProperty);

		/// <summary>
		/// Identifies the indentation setting observed by grouped rows in both message list layouts.
		/// </summary>
		public static readonly DependencyProperty IndentConversationsProperty = DependencyProperty.Register (
			nameof (IndentConversations), typeof (bool), typeof (MessageListView), new PropertyMetadata (true));

		/// <summary>
		/// Gets whether grouped replies show their depth as a horizontal offset.
		/// </summary>
		public bool IndentConversations => (bool) GetValue (IndentConversationsProperty);

		/// <summary>
		/// Identifies the sender and subject display order observed by cards and table columns.
		/// </summary>
		public static readonly DependencyProperty SubjectFirstProperty = DependencyProperty.Register (
			nameof (SubjectFirst), typeof (bool), typeof (MessageListView), new PropertyMetadata (false, OnDisplayOrderChanged));

		/// <summary>
		/// Gets whether the subject precedes the sender without changing the order of the messages.
		/// </summary>
		public bool SubjectFirst => (bool) GetValue (SubjectFirstProperty);

		static void OnDisplayOrderChanged (DependencyObject sender, DependencyPropertyChangedEventArgs e)
		{
			var view = (MessageListView) sender;
			var columns = ((GridView) view.Resources["Table"]).Columns;
			var leading = columns.Single (column => Equals (column.Header, view.SubjectFirst ? "Subject" : "From"));

			if (columns[0] != leading)
				columns.Move (columns.IndexOf (leading), 0);
		}

		static void OnTimestampFormatChanged (DependencyObject sender, DependencyPropertyChangedEventArgs e)
		{
			var view = (MessageListView) sender;
			view.SizeColumns (FindScrollViewer (view.Messages)?.ViewportWidth ?? 0);
			view.QueueDateHeaders ();
		}

		readonly List<(uint Validity, uint Low, uint High)> filterIntervals = new List<(uint, uint, uint)> ();
		readonly HashSet<(Guid Id, long Uid)> collapsed = new HashSet<(Guid Id, long Uid)> ();
		FolderSortPreference sortFolder = FolderSortPreference.Local (LocalMailbox.Inbox);
		HashSet<(uint Generation, uint Uid)>? filterUids;
		HashSet<(Guid Id, long Uid)>? filterSelection;
		(double From, double Received)? proportions;
		bool threaded, belowLayout, rebuildPending;
		DispatcherOperation? pendingRestore;
		FolderResult? selectableResult;
		(int Start, int End)[] ranges = [];
		int pendingArrowIndex = -1;
		bool hasExplicitSort;
		bool updatingReadRow;
		bool bindingFilter;
		IEnumerable? source;
		int rangeEnd = -1;
		int anchor = -1;
		int unseenArrivals;
		FolderFilter queryFilter;
		string? filterQueryText;
		double? unfilteredOffset;
		bool userMovedViewport;
		

		/// <summary>
		/// Persists column proportions so the table can scale to a different viewport width.
		/// </summary>
		/// <remarks>
		/// Only the sender and receipt-time proportions are stored; the subject uses the remaining width after the view is resized.
		/// </remarks>
		/// <param name="From">Fraction of viewport width assigned to the sender.</param>
		/// <param name="Received">Fraction assigned to receipt time; the subject takes the remainder.</param>
		sealed record ColumnWidths (double From, double Received);

		/// <summary>
		/// Creates the message list with its initial sort direction and interactive column headers.
		/// </summary>
		/// <remarks>
		/// Column header clicks choose the sort order; divider drags update saved proportions.
		/// </remarks>
		public MessageListView ()
		{
			InitializeComponent ();

			SetResourceReference (ReceivedDatePatternProperty, "ReceivedDatePattern");
			SetResourceReference (ReceivedTimePatternProperty, "ReceivedTimePattern");
			SetResourceReference (IndentConversationsProperty, "IndentConversations");
			SetResourceReference (SubjectFirstProperty, "SubjectFirst");
			SetResourceReference (ShowDateHeadersProperty, "ShowDateHeaders");

			dateRollover.Tick += (_, _) => {
				dateRollover.Stop ();
				QueueDateHeaders ();
			};

			Unloaded += (_, _) => dateRollover.Stop ();
			Messages.ItemContainerGenerator.ItemsChanged += (_, _) => QueueDateHeaders ();
			Messages.ItemContainerGenerator.StatusChanged += (_, _) => QueueDateHeaders ();
			ApplySort (SortField, Descending);
			ResetFilter ();

			Messages.PreviewMouseLeftButtonDown += OnMessageClick;
			Messages.PreviewMouseWheel += (_, _) => TakeViewportControl ();
			Messages.PreviewTouchDown += (_, _) => TakeViewportControl ();
			Messages.PreviewMouseRightButtonDown += (_, e) => {
				// Select at menu opening so WPF doesn't collapse a multiple or full-result selection.
				if (e.OriginalSource is DependencyObject source && Messages.ContainerFromElement (source) is ListViewItem)
					e.Handled = true;
			};
			Messages.AddHandler (ButtonBase.ClickEvent, new RoutedEventHandler (OnColumnClick));
			Messages.AddHandler (Thumb.DragCompletedEvent, new DragCompletedEventHandler (OnColumnResized), true);
		}

		/// <summary>
		/// Reads the saved sender and receipt-time column proportions.
		/// </summary>
		/// <remarks>
		/// Only positive fractions that leave room for the subject are accepted.
		/// </remarks>
		internal void LoadColumnWidths ()
		{
			if (Preferences.User.Get<ColumnWidths> ("messageColumnWidths") is { } widths) {
				if (widths.From > 0 && widths.Received > 0 && widths.From + widths.Received < 1)
					proportions = (widths.From, widths.Received);
				else
					Trace.TraceWarning ("Invalid message column widths; using automatic widths.");
			}
		}

		void OnColumnResized (object sender, DragCompletedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageListView.ColumnResized");

			if (!belowLayout || e.Canceled || e.HorizontalChange == 0 || Messages.View is not GridView table ||
				e.OriginalSource is not Thumb { TemplatedParent: GridViewColumnHeader { Column: { } resized } } ||
				FindScrollViewer (Messages) is not { ViewportWidth: > 0 } viewer)
				return;

			double width = viewer.ViewportWidth, minimum = Math.Min (48, width / 3);

			// Move the divider between neighbors without changing the total width.
			int index = table.Columns.IndexOf (resized);

			if (index < 0)
				return;

			var neighbor = table.Columns[index == 2 ? 1 : index + 1];
			var fixedColumn = table.Columns.Single (c => c != resized && c != neighbor);
			double pair = Math.Max (2 * minimum, width - fixedColumn.ActualWidth);

			resized.Width = Math.Clamp (resized.ActualWidth, minimum, pair - minimum);
			neighbor.Width = pair - resized.Width;
			proportions = (table.Columns.Single (c => Equals (c.Header, "From")).Width / width,
				table.Columns.Single (c => Equals (c.Header, "Received")).Width / width);

			SaveColumnWidths ();
		}

		void SaveColumnWidths ()
		{
			try {
				Preferences.User.Set ("messageColumnWidths", proportions is { } p ? new ColumnWidths (p.From, p.Received) : null);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Cannot save message column widths: {0}", ex.Message);
			}
		}

		/// <summary>
		/// Signals a change in the selected message.
		/// </summary>
		/// <remarks>
		/// Replacing a read row or rejecting a placeholder selection does not trigger a reading action.
		/// </remarks>
		internal event Action? MessageSelected;

		/// <summary>
		/// Requests the selected message's default action on double-click or Enter.
		/// </summary>
		internal event RoutedEventHandler? MessageActivated;

		/// <summary>
		/// Targets a loaded row for its context menu, retaining an existing selection that includes it.
		/// </summary>
		internal IFolderEntry? SelectContextMessage (object source)
		{
			if (source is not DependencyObject element || Messages.ContainerFromElement (element) is not ListViewItem container)
				return null;

			var item = container.Content;
			var message = (item is ConversationRow thread ? thread.Message : item) as IFolderEntry;

			if (message != null && SelectedResult == null && !Messages.SelectedItems.Contains (item)) {
				ranges = [];
				anchor = Messages.ItemContainerGenerator.IndexFromContainer (container);
				Messages.SelectedIndex = anchor;
			}

			return message;
		}

		/// <summary>
		/// Requests more rows for an incremental result.
		/// </summary>
		/// <remarks>
		/// The notification is raised near the bottom of the list; virtual sources load by viewport instead.
		/// </remarks>
		internal event Action? MoreRequested;

		/// <summary>
		/// Signals that the user has changed the active sort preference.
		/// </summary>
		/// <remarks>
		/// The host can rerun the folder query using the updated field and direction.
		/// </remarks>
		internal event Action? SortChanged;

		/// <summary>
		/// Signals that the user chose a different membership filter for the current folder query.
		/// </summary>
		internal event Action? FilterChanged;

		/// <summary>
		/// Requests navigation to the latest visible-result membership received on or before a local calendar day.
		/// </summary>
		internal event Action<DateTime>? JumpRequested;

		/// <summary>
		/// Signals that manual navigation supersedes a pending date jump.
		/// </summary>
		internal event Action? JumpCanceled;

		void OnJumpMenu (object sender, RoutedEventArgs e)
		{
			JumpDate.SelectedDate ??= DateTime.Today;
			JumpPopup.IsOpen = true;
		}

		void OnJumpPreset (object sender, RoutedEventArgs e)
		{
			var today = DateTime.Today;
			var first = System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
			var day = ((Button) sender).Content switch {
				"Today" => today,
				"Yesterday" => today.AddDays (-1),
				"Last week" => today.AddDays (-1 - ((7 + (int) today.DayOfWeek - (int) first) % 7)),
				"Last month" => today.AddDays (-today.Day),
				"Last year" => new DateTime (today.Year, 1, 1).AddDays (-1),
				_ => throw new InvalidOperationException ("Unknown jump destination.")
			};

			JumpPopup.IsOpen = false;
			JumpRequested?.Invoke (day);
		}

		void OnJumpDate (object sender, RoutedEventArgs e)
		{
			if (JumpDate.SelectedDate is DateTime date) {
				JumpPopup.IsOpen = false;
				JumpRequested?.Invoke (date.Date);
			}
		}

		/// <summary>
		/// Scrolls to an absolute virtual result position without changing the selected message.
		/// </summary>
		/// <param name="index">Zero-based position in the currently bound result.</param>
		internal void JumpToPosition (int index)
		{
			TakeViewportControl (manual: false);
			if (FindScrollViewer (Messages) is { } scroll)
				scroll.ScrollToVerticalOffset (index);
			else
				Messages.ScrollIntoView (Messages.Items[index]);
		}

		/// <summary>
		/// Scrolls to a loaded message in conversation mode, expanding only ancestors that hide it.
		/// </summary>
		/// <param name="hit">Membership resolved from the current folder result.</param>
		internal void JumpToConversation (object hit)
		{
			var key = ConversationRow.Key (hit);
			var bound = source;
			var full = ConversationRow.Build (source!.Cast<object> ().ToArray (), []);
			int at = full.FindIndex (row => ConversationRow.Key (row.Message) == key);

			if (at < 0)
				return;

			int depth = full[at].Depth;

			for (int i = at - 1; depth > 0 && i >= 0; i--) {
				if (full[i].Depth < depth) {
					collapsed.Remove (ConversationRow.Key (full[i].Message));
					depth = full[i].Depth;
				}
			}

			Rebuild (SelectedItem);
			TakeViewportControl (manual: false);

			pendingRestore = Dispatcher.InvokeAsync (() => {
				if (source == bound && Messages.Items.OfType<ConversationRow> ().FirstOrDefault (row => ConversationRow.Key (row.Message) == key) is { } item)
					Messages.ScrollIntoView (item);
			}, DispatcherPriority.Loaded);
		}

		/// <summary>
		/// Gets the membership filter to apply alongside search text and sorting.
		/// </summary>
		/// <value>The membership filter selected for this folder, independent of search text.</value>
		internal FolderFilter Filter { get; private set; }

		/// <summary>
		/// Silently selects All and discards the previous folder's saved viewport.
		/// </summary>
		internal void ResetFilter ()
		{
			filterSelection = null;
			filterUids = null;
			ForgetFilterViewport ();
			filterQueryText = null;
			queryFilter = FolderFilter.All;
			ApplyFilter (FolderFilter.All);
		}

		void ApplyFilter (FolderFilter filter)
		{
			Filter = filter;
			FilterLabel.Text = filter == FolderFilter.All ? "Filter" : filter.ToString ();
			FilterButton.ToolTip = $"Filter messages: {filter}";
			AutomationProperties.SetName (FilterButton, $"Filter messages: {filter}");

			foreach (MenuItem item in FilterButton.ContextMenu.Items)
				item.IsChecked = Equals (item.CommandParameter, filter);
		}

		void OnFilterMenu (object sender, RoutedEventArgs e)
		{
			FilterButton.ContextMenu.PlacementTarget = FilterButton;
			FilterButton.ContextMenu.IsOpen = true;
		}

		void OnChooseFilter (object sender, RoutedEventArgs e)
		{
			if (sender is not MenuItem { CommandParameter: FolderFilter filter })
				return;

			bool changed = filter != Filter;

			ApplyFilter (filter);

			if (changed)
				FilterChanged?.Invoke ();
		}

		/// <summary>
		/// Starts tracking the viewport for a query, before its previous rows are cleared.
		/// </summary>
		/// <remarks>
		/// Returning to All can restore a logical row offset, not a message identity. Cache and
		/// server results may differ in size or order. Incremental lists restore only within the
		/// rows already available, without fetching earlier pages to recreate an offset.
		/// </remarks>
		/// <param name="text">The applied search text for this query, not unsubmitted edits.</param>
		internal void BeginFilterQuery (string text)
		{
			if ((filterQueryText == null || text == filterQueryText) && (queryFilter != Filter || Filter != FolderFilter.All)) {
				RememberFilterSelection ();
			} else {
				filterSelection = null;
				filterUids = null;
			}

			pendingRestore?.Abort ();

			if (text != filterQueryText || (Filter == FolderFilter.All && queryFilter == FolderFilter.All))
				unfilteredOffset = null;
			else if (queryFilter == FolderFilter.All && Messages.Items.Count > 0)
				unfilteredOffset = FindScrollViewer (Messages)?.VerticalOffset;

			filterQueryText = text;
			queryFilter = Filter;
			userMovedViewport = false;
		}

		/// <summary>
		/// Carries selected memberships, never old list positions, across a filter preview and its replacement.
		/// </summary>
		internal void RememberFilterSelection ()
		{
			var selected = CaptureSelectedMessages ();

			filterSelection = selected.Where (item => item is not InboxRow { Uid.Validity: not 0 }).Select (ConversationRow.Key).ToHashSet ();
			filterUids = selected.OfType<InboxRow> ().Where (row => row.Uid.Validity != 0)
				.Select (row => (row.Uid.Validity, row.Uid.Id)).ToHashSet ();
			filterIntervals.Clear ();

			foreach (var row in selected.OfType<ArchiveRow> ())
				filterUids.Add ((0, checked ((uint) row.Uid)));

			if (selectableResult == null)
				return;

			foreach (var (start, end) in SelectedResult != null ? new[] { (0, selectableResult.Count) } : ranges) {
				if (selectableResult.OrderedUids is { } ids) {
					for (int i = start; i < end; i++)
						filterUids.Add ((ids[i].Validity, ids[i].Id));
				} else if (selectableResult.LocalUids is { } local) {
					for (int i = start; i < end; i++)
						filterUids.Add ((0, checked ((uint) local[i])));
				} else if (selectableResult.MailboxOrder is { } order && source is VirtualMessageList list && end > start) {
					// In an unfiltered mailbox UIDs strictly increase. Only use proven endpoints;
					// new arrivals fall beyond the original UIDNEXT even after a filter change.
					var first = (list.ResidentPositions.GetValueOrDefault (start) as InboxRow)?.Uid;
					var last = (list.ResidentPositions.GetValueOrDefault (end - 1) as InboxRow)?.Uid;
					uint? low = order.Descending ? last?.Id : first?.Id;
					uint? high = order.Descending ? first?.Id : last?.Id;

					if (order.Descending ? end == list.Count : start == 0)
						low = 1;

					if (order.Descending ? start == 0 : end == list.Count)
						high = order.Next.Id - 1;

					if (low > 0 && high >= low && (!first.HasValue || first.Value.Validity == order.Next.Validity) &&
						(!last.HasValue || last.Value.Validity == order.Next.Validity))
						filterIntervals.Add ((order.Next.Validity, low.Value, high.Value));
				}
			}
		}

		bool MatchesFilterSelection (uint validity, uint uid)
		{
			return filterUids!.Contains ((validity, uid)) ||
				filterIntervals.Any (range => range.Validity == validity && uid >= range.Low && uid <= range.High);
		}

		void RestoreFilterSelection (IEnumerable items)
		{
			if (filterSelection == null || (filterSelection.Count == 0 && filterUids?.Count == 0 && filterIntervals.Count == 0))
				return;

			int before = Messages.SelectedItems.Count;
			bool previous = bindingFilter;

			bindingFilter = true;

			try {
				foreach (var item in items) {
					var message = item is ConversationRow thread ? thread.Message : item;

					if (message is IFolderEntry && (filterSelection.Contains (ConversationRow.Key (message)) ||
						(message is InboxRow row && MatchesFilterSelection (row.Uid.Validity, row.Uid.Id)) ||
						(message is ArchiveRow local && MatchesFilterSelection (0, checked ((uint) local.Uid)))) && !Messages.SelectedItems.Contains (item))
						Messages.SelectedItems.Add (item);
				}
			} finally {
				bindingFilter = previous;
			}

			if (Messages.SelectedItems.Count != before) {
				anchor = Messages.SelectedIndex;

				if (!bindingFilter && !updatingReadRow)
					MessageSelected?.Invoke ();
			}
		}

		void ForgetFilterViewport ()
		{
			pendingRestore?.Abort ();
			unfilteredOffset = null;
			userMovedViewport = false;
		}

		void TakeViewportControl (bool manual = true)
		{
			pendingRestore?.Abort ();
			if (manual)
				JumpCanceled?.Invoke ();

			if (Filter != FolderFilter.All)
				return;

			userMovedViewport = unfilteredOffset.HasValue;
		}

		/// <summary>
		/// Requests a change to the displayed folder's Favorites membership.
		/// </summary>
		internal event Action? FavoriteRequested;

		/// <summary>
		/// Requests moving the current selection to Trash when Delete is pressed in the message list.
		/// </summary>
		internal event Action? DeleteRequested;

		/// <summary>
		/// Requests a flag change for the clicked row without selecting or reading it.
		/// </summary>
		internal event Action<IFolderEntry>? FlagRequested;

		/// <summary>
		/// Requests toggling the clicked membership's read state without selecting it.
		/// </summary>
		internal event Action<IFolderEntry>? ReadToggleRequested;

		/// <summary>
		/// Requests a folder picker for the clicked membership without selecting it.
		/// </summary>
		internal event Action<IFolderEntry>? MoveRequested;

		/// <summary>
		/// Requests deletion of the clicked folder membership without selecting it.
		/// </summary>
		internal event Action<IFolderEntry>? RowDeleteRequested;

		/// <summary>
		/// Requests archiving the clicked folder membership without selecting it.
		/// </summary>
		internal event Action<IFolderEntry>? RowArchiveRequested;

		void OnArchiveQuickClick (object sender, RoutedEventArgs e)
		{
			e.Handled = true;

			if (sender is Button { Tag: IFolderEntry row })
				RowArchiveRequested?.Invoke (row);
		}

		void OnDeleteQuickClick (object sender, RoutedEventArgs e)
		{
			e.Handled = true;

			if (sender is Button { Tag: IFolderEntry row })
				RowDeleteRequested?.Invoke (row);
		}

		void OnMoveQuickClick (object sender, RoutedEventArgs e)
		{
			e.Handled = true;

			if (sender is Button { Tag: IFolderEntry row })
				MoveRequested?.Invoke (row);
		}

		void OnReadQuickClick (object sender, RoutedEventArgs e)
		{
			e.Handled = true;

			if (sender is Button { Tag: IFolderEntry row })
				ReadToggleRequested?.Invoke (row);
		}

		void OnFlagClick (object sender, RoutedEventArgs e)
		{
			e.Handled = true;

			if (sender is Button { Tag: IFolderEntry row })
				FlagRequested?.Invoke (row);
		}

		/// <summary>
		/// Gets the entire selected result, including off-screen and collapsed messages, without loading any rows.
		/// </summary>
		/// <value>The completed result while select-all is checked; otherwise null, even if an individual row is selected.</value>
		internal FolderResult? SelectedResult {
			get {
				return SelectAllMessages.IsChecked == true ? selectableResult : null;
			}
		}

		/// <summary>
		/// Gets the number of explicitly selected rows, excluding the whole-result selection.
		/// </summary>
		/// <value>The number of selected result positions, including unloaded positions in a range selection.</value>
		internal int SelectedCount {
			get {
				return ranges.Length == 0 ? Messages.SelectedItems.Count : ranges.Sum (r => r.End - r.Start);
			}
		}

		/// <summary>
		/// Gets the selected runs of virtual positions, with exclusive end offsets, for batched commands.
		/// </summary>
		/// <value>Zero-based, half-open intervals in the current result, or an empty array when no logical ranges are selected.</value>
		internal (int Start, int End)[] SelectedRanges {
			get {
				return ranges;
			}
		}

		/// <summary>
		/// Gets the result owning the current list positions. Provisional results cannot resolve unloaded slots.
		/// </summary>
		/// <value>The result bound for position-based selection, or null if none is available.</value>
		internal FolderResult? SelectableResult {
			get {
				return selectableResult;
			}
		}

		void OnRowCheckClick (object sender, RoutedEventArgs e)
		{
			e.Handled = true;

			var check = (CheckBox) sender;

			if (Messages.ContainerFromElement (check) is ListViewItem container)
				ToggleRowSelection (container);

			check.GetBindingExpression (CheckBox.IsCheckedProperty)?.UpdateTarget ();
		}

		void ToggleRowSelection (ListViewItem container)
		{
			if (SelectedResult != null || container.Tag is not IFolderEntry)
				return;

			if (source is VirtualMessageList list) {
				int index = Messages.ItemContainerGenerator.IndexFromContainer (container);

				if (index < 0 || SelectPosition (list, index, ModifierKeys.Control))
					return;
			}

			container.IsSelected = !container.IsSelected;
		}

		void OnMessageClick (object sender, MouseButtonEventArgs e)
		{
			TakeViewportControl ();

			if (e.OriginalSource is FrameworkElement { TemplatedParent: Button })
				return;

			if (e.OriginalSource is not DependencyObject element ||
				Messages.ContainerFromElement (element) is not ListViewItem container)
				return;

			for (var child = element; child is Visual && child != container; child = VisualTreeHelper.GetParent (child)) {
				if (child is CheckBox)
					return;
			}

			if (e.ClickCount == 2 && Keyboard.Modifiers == ModifierKeys.None &&
				ReferenceEquals (container.Content, Messages.SelectedItem) && SelectedItem is IFolderEntry) {
				MessageActivated?.Invoke (this, e);

				if (e.Handled)
					return;
			}

			if (source is not VirtualMessageList list)
				return;

			int index = Messages.ItemContainerGenerator.IndexFromContainer (container);

			if (index >= 0 && SelectPosition (list, index, Keyboard.Modifiers)) {
				e.Handled = true;
				container.Focus ();
			}
		}

		bool SelectPosition (VirtualMessageList list, int index, ModifierKeys modifiers)
		{
			bool extend = modifiers.HasFlag (ModifierKeys.Shift);
			bool toggle = modifiers.HasFlag (ModifierKeys.Control);
			int from = anchor >= 0 ? anchor : Messages.SelectedIndex;

			rangeEnd = index;

			if (extend && from >= 0) {
				var interval = (Start: Math.Min (from, index), End: Math.Max (from, index) + 1);
				var previous = ranges;

				if (toggle && previous.Length == 0)
					previous = Messages.SelectedItems.Cast<object> ().Select (list.IndexOf).Where (i => i >= 0).Select (i => (i, i + 1)).ToArray ();

				ranges = toggle ? MergeRanges (previous.Append (interval)) : [interval];
				anchor = from;
			} else if (toggle && ranges.Length > 0) {
				if (IncludesPosition (index)) {
					ranges = ranges.SelectMany (r => index < r.Start || index >= r.End ? new[] { r } :
						new[] { (r.Start, index), (index + 1, r.End) }).Where (r => r.Item1 < r.Item2).ToArray ();
				} else {
					ranges = MergeRanges (ranges.Append ((index, index + 1)));
				}

				anchor = index;
			} else {
				anchor = index;

				if (ranges.Length == 0)
					return false;

				ranges = [(index, index + 1)];
			}

			updatingReadRow = true;

			try {
				SelectAllMessages.IsChecked = false;
				Messages.UnselectAll ();

				foreach (var pair in list.ResidentPositions) {
					if (IncludesPosition (pair.Key))
						Messages.SelectedItems.Add (pair.Value);
				}
			} finally {
				updatingReadRow = false;
			}

			// A provisional result has no resolver, but fully resident selections still have real identities.
			if ((selectableResult == null || SelectedCount == 1) && SelectedCount == Messages.SelectedItems.Count)
				ranges = [];

			if (filterSelection != null)
				RememberFilterSelection ();

			MessageSelected?.Invoke ();

			return true;
		}

		static (int Start, int End)[] MergeRanges (IEnumerable<(int Start, int End)> intervals)
		{
			var merged = new List<(int Start, int End)> ();

			foreach (var interval in intervals.OrderBy (r => r.Start)) {
				if (merged.Count == 0 || merged[^1].End < interval.Start)
					merged.Add (interval);
				else
					merged[^1] = (merged[^1].Start, Math.Max (merged[^1].End, interval.End));
			}

			return merged.ToArray ();
		}

		bool IncludesPosition (int index)
		{
			return ranges.Any (r => index >= r.Start && index < r.End);
		}

		/// <summary>
		/// Captures explicitly selected message rows without walking the virtual list or expanding conversations.
		/// </summary>
		internal IFolderEntry[] CaptureSelectedMessages ()
		{
			return Messages.SelectedItems.Cast<object> ().Select (item => item is ConversationRow thread ? thread.Message : item)
				.OfType<IFolderEntry> ().ToArray ();
		}

		/// <summary>
		/// Gets the applicable read-state and follow-up commands without fetching any selected rows.
		/// </summary>
		/// <remarks>
		/// If part of a virtual selection is not resident, both actions in each pair might apply.
		/// </remarks>
		internal (bool MarkRead, bool MarkUnread, bool Flag, bool Clear) SelectedMarkActions ()
		{
			var total = SelectedResult?.Count ?? SelectedCount;
			IEnumerable<object> selected;

			if (SelectedResult != null)
				selected = source is VirtualMessageList all ? all.ResidentRows : source!.Cast<object> ();
			else if (ranges.Length != 0 && source is VirtualMessageList list)
				selected = list.ResidentPositions.Where (pair => IncludesPosition (pair.Key)).Select (pair => pair.Value);
			else
				selected = CaptureSelectedMessages ();

			bool markUnread = false;
			bool markRead = false;
			bool clear = false;
			bool flag = false;
			int known = 0;

			foreach (var item in selected.OfType<IFolderEntry> ()) {
				markRead |= item.Unread;
				markUnread |= !item.Unread;

				if (item is InboxRow { Flagged: true } or ArchiveRow { Flagged: true })
					clear = true;
				else
					flag = true;

				if (markRead && markUnread && flag && clear)
					return (true, true, true, true);

				known++;
			}

			return known < total ? (true, true, true, true) : (markRead, markUnread, flag, clear);
		}

		/// <summary>
		/// Captures selected IMAP rows already in memory without loading pages or expanding selection ranges.
		/// </summary>
		internal InboxRow[] CaptureDeletePreview ()
		{
			if (SelectedResult != null)
				return CaptureLoadedInboxRows ();

			if (ranges.Length != 0 && source is VirtualMessageList list)
				return list.ResidentPositions.Where (p => IncludesPosition (p.Key)).Select (p => p.Value).OfType<InboxRow> ().ToArray ();

			return CaptureSelectedMessages ().OfType<InboxRow> ().ToArray ();
		}

		/// <summary>
		/// Enables bulk selection for a completed result. Replacing that result invalidates its selection.
		/// </summary>
		/// <param name="result">The result to select as a whole. An empty result or null disables the checkbox.</param>
		internal void SetSelectableResult (FolderResult? result)
		{
			JumpButton.IsEnabled = result is { Count: > 0 } && (result.LocalUids != null || result.OrderedUids != null ||
				result.MailboxOrder != null || result.ArrivalIds != null);
			JumpButton.ToolTip = "Scroll to a received date without changing selection.";

			// A completed binding can finish its queued scroll, but later refreshes must not replay it.
			if (result != null && Filter == FolderFilter.All)
				unfilteredOffset = null;

			if (ReferenceEquals (selectableResult, result) && (result != null || ranges.Length == 0))
				return;

			bool wasSelected = SelectedResult != null || ranges.Length > 0;

			if (ranges.Length > 0) {
				ranges = [];
				Messages.UnselectAll ();
			}

			anchor = -1;

			SelectAllMessages.IsEnabled = result is { Count: > 0 };
			SelectAllMessages.IsChecked = false;
			selectableResult = result;			

			if (filterUids != null && (filterUids.Count > 0 || filterIntervals.Count > 0) && IsVirtual &&
				result != null && (result.OrderedUids != null || result.LocalUids != null)) {
				var matches = new List<(int, int)> ();
				int count = 0;

				for (int i = 0; i < result.Count; i++) {
					bool selected = result.OrderedUids is { } ids ? MatchesFilterSelection (ids[i].Validity, ids[i].Id) :
						MatchesFilterSelection (0, checked ((uint) result.LocalUids![i]));

					if (!selected)
						continue;

					count++;

					if (matches.Count > 0 && matches[^1].Item2 == i)
						matches[^1] = (matches[^1].Item1, i + 1);
					else
						matches.Add ((i, i + 1));
				}

				if (count > Messages.SelectedItems.Count)
					ranges = matches.ToArray ();
			}

			if ((wasSelected || ranges.Length != 0) && !updatingReadRow && !bindingFilter)
				MessageSelected?.Invoke ();
		}

		void OnSelectAllMessages (object sender, RoutedEventArgs e)
		{
			filterSelection = null;
			filterUids = null;
			ranges = [];
			anchor = -1;

			if (Messages.SelectedIndex != -1)
				Messages.UnselectAll ();
			else
				MessageSelected?.Invoke ();
		}

		void OnToggleFavorite (object sender, RoutedEventArgs e)
		{
			FavoriteRequested?.Invoke ();
		}

		/// <summary>
		/// Shows the mailbox name and its saved favorite state. A null state hides the star for folders without a stable key.
		/// </summary>
		/// <param name="name">The displayed leaf name, or null when no mailbox is selected.</param>
		/// <param name="favorite">True for a favorite, false for an eligible non-favorite, or null if unavailable.</param>
		internal void SetFolderHeader (string? name, bool? favorite)
		{
			string action = favorite == true ? $"Remove {name} from Favorites" : $"Add {name} to Favorites";

			FolderTitle.Text = name;
			FolderTitle.ToolTip = name;
			FavoriteButton.IsChecked = favorite == true;
			FavoriteButton.Visibility = favorite.HasValue ? Visibility.Visible : Visibility.Collapsed;
			FavoriteButton.ToolTip = action;
			AutomationProperties.SetName (FavoriteButton, action);
		}

		/// <summary>
		/// Displays search feedback alongside the results; null hides the notice without changing selection.
		/// </summary>
		/// <param name="text">The progress, completion, or error message, or null to hide it.</param>
		/// <param name="busy">Whether to show the indeterminate progress bar with the message.</param>
		internal void SetSearchFeedback (string? text, bool busy = false)
		{
			SearchFeedbackText.Text = text;
			SearchActivity.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
			SearchFeedback.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
		}

		/// <summary>
		/// Captures up to one page of loaded messages starting at the current viewport.
		/// </summary>
		/// <remarks>
		/// No rows are fetched. The preview carries message identities, not reusable mailbox positions.
		/// </remarks>
		/// <param name="pageSize">Maximum number of display slots to inspect.</param>
		/// <returns>Loaded messages in display order, with conversation wrappers removed and placeholders omitted.</returns>
		internal object[] CaptureLoadedPage (int pageSize)
		{
			int first = Math.Clamp ((int) (FindScrollViewer (Messages)?.VerticalOffset ?? 0), 0, Messages.Items.Count);
			int count = Math.Min (pageSize, Messages.Items.Count - first);
			var page = new List<object> (count);

			for (int i = 0; i < count; i++) {
				var item = Messages.Items[first + i];
				var message = item is ConversationRow thread ? thread.Message : item;

				if (message is InboxRow or ArchiveRow)
					page.Add (message);
			}

			return page.ToArray ();
		}

		/// <summary>
		/// Gets the field used to order the current folder.
		/// </summary>
		/// <remarks>
		/// The field follows the saved folder preference or the folder default.
		/// </remarks>
		/// <value>The active sort field, initially the receipt date.</value>
		internal MailSortField SortField { get; private set; } = MailSortField.Date;

		/// <summary>
		/// Gets the active sort direction.
		/// </summary>
		/// <remarks>
		/// Its meaning depends on the field: for example, descending by date puts newer messages first.
		/// </remarks>
		/// <value>True for descending order; false for ascending order.</value>
		internal bool Descending { get; private set; } = true;

		static bool DefaultDescending (MailSortField field)
		{
			return field is MailSortField.Index or MailSortField.Date or MailSortField.Size or MailSortField.Importance;
		}

		void OnColumnClick (object sender, RoutedEventArgs e)
		{
			if (e.OriginalSource is not GridViewColumnHeader { Role: GridViewColumnHeaderRole.Normal, Column: { } column })
				return;

			MailSortField field;

			switch (column.Header) {
			case "Received":
				field = MailSortField.Date;
				break;
			case "From":
				field = MailSortField.From;
				break;
			case "Subject":
				field = MailSortField.Subject;
				break;
			default:
				return;
			}

			SetSort (field, field == SortField ? !Descending : DefaultDescending (field));
		}

		void OnSortMenu (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageListView.SortMenu");
			var menu = new ContextMenu { PlacementTarget = SortButton, Placement = PlacementMode.Bottom };
			menu.Items.Add (new MenuItem { Header = "Sort by", IsEnabled = false });

			foreach (var field in Enum.GetValues<MailSortField> ()) {
				var item = new MenuItem { Header = field.ToString (), IsCheckable = true, IsChecked = field == SortField };

				item.Click += (_, _) => {
					if (field != SortField)
						SetSort (field, DefaultDescending (field));
				};

				menu.Items.Add (item);
			}

			menu.Items.Add (new Separator ());
			menu.Items.Add (new MenuItem { Header = "Sort order", IsEnabled = false });

			string asc, desc;

			switch (SortField) {
			case MailSortField.Index:
				(asc, desc) = ("First added on top", "Last added on top");
				break;
			case MailSortField.Date:
				(asc, desc) = ("Oldest on top", "Newest on top");
				break;
			case MailSortField.Size:
				(asc, desc) = ("Smallest on top", "Largest on top");
				break;
			case MailSortField.Importance:
				(asc, desc) = ("Lowest on top", "Highest on top");
				break;
			default:
				(asc, desc) = ("A-Z", "Z-A");
				break;
			}

			bool highestFirst = SortField == MailSortField.Importance;

			foreach (var reverse in new[] { highestFirst, !highestFirst }) {
				var item = new MenuItem { Header = reverse ? desc : asc, IsCheckable = true, IsChecked = reverse == Descending };

				item.Click += (_, _) => { if (reverse != Descending)
					SetSort (SortField, reverse); };
				menu.Items.Add (item);
			}

			menu.Items.Add (new Separator ());

			var useDefault = new MenuItem { Header = "Use folder default", IsEnabled = hasExplicitSort };
			useDefault.Click += (_, _) => SetSort (null, true);
			menu.Items.Add (useDefault);

			if (belowLayout && proportions.HasValue) {
				menu.Items.Add (new Separator ());

				var reset = new MenuItem { Header = "Reset column widths" };

				reset.Click += (_, _) => {
					using var action = ActionTiming.Begin ("list.reset-column-widths");

					proportions = null;
					SaveColumnWidths ();
					SizeColumns (FindScrollViewer (Messages)?.ViewportWidth ?? 0);
				};

				menu.Items.Add (reset);
			}

			SortButton.ContextMenu = menu;
			menu.IsOpen = true;
		}

		void SetSort (MailSortField? field, bool descending)
		{
			using var action = ActionTiming.Begin ("MessageListView.SetSort");

			try {
				sortFolder.Save (Preferences.User, field, descending);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Cannot save message sort preference: {0}", ex.Message);
			}

			hasExplicitSort = field.HasValue;
			ApplySort (field ?? sortFolder.DefaultField, descending);
			SortChanged?.Invoke ();
		}

		/// <summary>
		/// Applies the sorting preference for the selected folder.
		/// </summary>
		/// <remarks>
		/// If no preference is saved, the folder's default field is selected in descending order.
		/// </remarks>
		/// <param name="folder">Preference identity and defaults for the selected folder.</param>
		internal void SetSortFolder (FolderSortPreference folder)
		{
			sortFolder = folder;

			var sort = folder.Read (Preferences.User);

			hasExplicitSort = sort.HasValue;

			ApplySort (sort?.Field ?? folder.DefaultField, sort?.Descending ?? true);
		}

		void ApplySort (MailSortField field, bool descending)
		{
			if (field != SortField || descending != Descending)
				ForgetFilterViewport ();

			SortField = field;
			QueueDateHeaders ();
			Descending = descending;
			UpdateSortIndicator ();
			SortLabel.Text = $"By {field}";
			SortDirection.ScaleY = descending ? 1 : -1;

			var description = $"Sort messages by {field}, {(descending ? "descending" : "ascending")}";

			SortButton.ToolTip = description;
			AutomationProperties.SetName (SortButton, description);
		}

		void UpdateSortIndicator ()
		{
			string header = SortField == MailSortField.Date ? "Received" : SortField.ToString ();

			foreach (var column in ((GridView) Resources["Table"]).Columns)
				column.HeaderTemplate = Equals (column.Header, header) ? (DataTemplate) Resources[Descending ? "DescendingHeader" : "AscendingHeader"] : null;
		}

		/// <summary>
		/// Gets or replaces the backing folder result.
		/// </summary>
		/// <remarks>
		/// Replacing the source clears collapsed threads and disposes the previous virtual list; the getter returns the source, not its conversation projection.
		/// </remarks>
		/// <value>The backing row sequence, or null when the list is empty of sources.</value>
		internal IEnumerable? ItemsSource {
			get {
				return source;
			}
			set {
				var previous = source as VirtualMessageList;

				bindingFilter = filterSelection != null;
				pendingRestore?.Abort ();

				if (userMovedViewport && unfilteredOffset.HasValue && source != null)
					unfilteredOffset = FindScrollViewer (Messages)?.VerticalOffset;

				userMovedViewport = false;

				ShowArrivalCount (0);
				SetSelectableResult (null);

				ranges = [];
				anchor = -1;
				pendingArrowIndex = -1;

				if (previous != null)
					previous.CollectionChanged -= OnVirtualRowChanged;

				if (previous != null || value is VirtualMessageList)
					Messages.SelectedIndex = -1;

				if (source is INotifyCollectionChanged old)
					old.CollectionChanged -= OnRowsChanged;

				source = value;
				collapsed.Clear ();

				try {
					if (IsVirtual)
						Messages.IsTextSearchEnabled = false;
					else if (previous != null)
						Messages.ClearValue (ItemsControl.IsTextSearchEnabledProperty);

					if (!IsVirtual && source is INotifyCollectionChanged current)
						current.CollectionChanged += OnRowsChanged;

					Messages.ItemsSource = threaded && source != null && !IsVirtual ? ConversationRow.Build (source.Cast<object> ().ToArray (), collapsed) : source;

					if (source is VirtualMessageList list)
						list.CollectionChanged += OnVirtualRowChanged;

					RestoreFilterSelection (source is VirtualMessageList virtualList ? virtualList.ResidentRows : Messages.Items);

					if (Filter == FolderFilter.All && value != null && unfilteredOffset is double offset)
						pendingRestore = Dispatcher.InvokeAsync (() => FindScrollViewer (Messages)?.ScrollToVerticalOffset (offset), DispatcherPriority.Loaded);
				} finally {
					bindingFilter = false;
					previous?.Dispose ();
				}

				if (filterSelection != null && !updatingReadRow)
					MessageSelected?.Invoke ();
			}
		}

		/// <summary>
		/// Rebinds the completed search around the selected membership without reopening its reader.
		/// </summary>
		/// <remarks>
		/// A virtual result supplies the absolute position; conversation mode uses the new projection.
		/// A later selection or source change supersedes the deferred scroll.
		/// </remarks>
		/// <param name="selected">Membership selected in the provisional results.</param>
		/// <param name="bind">Installs the completed result synchronously before selection is restored.</param>
		/// <param name="index">Zero-based position in a virtual result, or null to locate the membership in the conversation projection.</param>
		internal void ReplaceSelectedSearchResults (InboxRow selected, Action bind, int? index = null)
		{
			bool previous = updatingReadRow;
			updatingReadRow = true;

			try {
				bind ();

				var item = index is int position ? Messages.Items[position] :
					Messages.Items.OfType<ConversationRow> ().FirstOrDefault (row => row.Message is InboxRow hit && hit.Key == selected.Key);
				var message = item is ConversationRow thread ? thread.Message : item;

				if (message is not InboxRow match || match.Key != selected.Key) {
					if (!previous)
						MessageSelected?.Invoke ();
					return;
				}

				Messages.SelectedItem = item;
				anchor = Messages.SelectedIndex;
				var bound = source;

				pendingRestore?.Abort ();
				pendingRestore = Dispatcher.InvokeAsync (() => {
					if (source == bound && SelectedItem is InboxRow current && current.Key == selected.Key)
						Messages.ScrollIntoView (Messages.SelectedItem);
				}, DispatcherPriority.Loaded);
			} finally {
				updatingReadRow = previous;
			}
		}

		/// <summary>
		/// Captures the adjacent visible membership before a move changes the list. An unloaded
		/// virtual neighbor is resolved against the original result, on the caller's folder queue.
		/// </summary>
		internal Func<IMailFolder, CancellationToken, Task<UniqueId?>>? CaptureMoveNeighbor (AfterMove action)
		{
			if (action == AfterMove.None || SelectedItem == null || SelectedResult != null)
				return null;

			int index = Messages.SelectedIndex + (action == AfterMove.Next ? 1 : -1);

			if ((uint) index >= (uint) Messages.Items.Count)
				return null;

			var item = source is VirtualMessageList list ? list.ResidentPositions.GetValueOrDefault (index) : Messages.Items[index];
			var row = item is ConversationRow thread ? thread.Message : item;
			UniqueId? uid = row switch {
				InboxRow remote => remote.Uid,
				ArchiveRow local => new UniqueId (checked ((uint) local.Uid)),
				_ => null
			};

			if (uid.HasValue)
				return (_, _) => Task.FromResult (uid);

			if (selectableResult?.ReadUidsAsync is not { } read)
				return null;

			return async (folder, cancellationToken) => {
				var ids = await read (folder, index, 1, cancellationToken);
				return ids.Length == 1 ? ids[0] : null;
			};
		}

		/// <summary>
		/// Clears the moved membership before a refreshed filter can remember it.
		/// </summary>
		internal void ClearMovedSelection ()
		{
			SetSelectableResult (null);
			Messages.UnselectAll ();
		}

		/// <summary>
		/// Selects and reveals a verified membership in the refreshed virtual or conversation view.
		/// </summary>
		internal void OpenMoveNeighbor (int index, object hit)
		{
			object? item;

			if (source is VirtualMessageList list) {
				list.Replace (index, hit);
				item = hit;
			} else {
				JumpToConversation (hit);
				item = Messages.Items.OfType<ConversationRow> ().FirstOrDefault (row => ConversationRow.Key (row.Message) == ConversationRow.Key (hit));
			}

			if (item != null) {
				Messages.SelectedItem = item;
				Messages.ScrollIntoView (item);
			}
		}

		void ShowArrivalCount (int count)
		{
			unseenArrivals = count;
			NewMessages.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
			NewMessages.Content = count == 1 ? "1 new message" : $"{count:N0} new messages";
		}

		void OnJumpToArrivals (object sender, RoutedEventArgs e)
		{
			var viewer = FindScrollViewer (Messages);

			TakeViewportControl ();

			if (Descending)
				viewer?.ScrollToTop ();
			else
				viewer?.ScrollToBottom ();

			ShowArrivalCount (0);
		}

		/// <summary>
		/// Installs a proven append-only successor with its newest summaries already loaded,
		/// retaining the same selected messages and viewport.
		/// </summary>
		internal void ShowAppendedResult (FolderResult result, bool descending, IReadOnlyDictionary<int, object> arrivals,
			Action<IReadOnlyDictionary<int, object>> install)
		{
			var old = (VirtualMessageList) source!;
			var viewer = FindScrollViewer (Messages);
			double top = viewer?.VerticalOffset ?? 0;
			bool atNewest = descending ? top == 0 : top >= (viewer?.ScrollableHeight ?? 0);
			int added = result.Count - old.Count;
			int shift = descending ? added : 0;
			int notice = atNewest ? 0 : unseenArrivals + added;
			int oldAnchor = anchor, oldEnd = rangeEnd, oldArrow = pendingArrowIndex;
			var explicitRows = Messages.SelectedItems.Cast<object> ().ToArray ();
			var selected = SelectedResult != null ? new[] { (Start: 0, End: old.Count) } : ranges;
			var seed = old.ResidentPositions.ToDictionary (p => p.Key + shift, p => p.Value);

			foreach (var (index, row) in arrivals)
				seed.Add (index, row);

			updatingReadRow = true;

			try {
				install (seed);
				SetSelectableResult (result);

				ranges = selected.Select (r => (r.Start + shift, r.End + shift)).ToArray ();

				if (ranges.Length == 0) {
					foreach (var item in explicitRows)
						Messages.SelectedItems.Add (item);
				} else {
					foreach (var pair in seed.Where (p => IncludesPosition (p.Key)))
						Messages.SelectedItems.Add (pair.Value);
				}

				anchor = oldAnchor < 0 ? -1 : oldAnchor + shift;
				rangeEnd = oldEnd < 0 ? -1 : oldEnd + shift;
				pendingArrowIndex = oldArrow < 0 ? -1 : oldArrow + shift;

				if (atNewest && !descending)
					viewer?.ScrollToBottom ();
				else
					viewer?.ScrollToVerticalOffset (atNewest ? 0 : top + shift);

				ShowArrivalCount (notice);
			} finally {
				updatingReadRow = false;
			}
		}

		/// <summary>
		/// Gets whether the conversation projection is enabled.
		/// </summary>
		/// <remarks>
		/// Threading uses message references from an incremental source rather than virtual placeholders.
		/// </remarks>
		/// <value>True in conversation mode.</value>
		internal bool IsThreaded {
			get {
				return threaded;
			}
		}

		/// <summary>
		/// Gets whether the current source loads rows by viewport.
		/// </summary>
		/// <remarks>
		/// This tests the source type, not whether WPF is recycling item containers.
		/// </remarks>
		/// <value>True for a virtual message list.</value>
		internal bool IsVirtual {
			get {
				return source is VirtualMessageList;
			}
		}

		/// <summary>
		/// Installs a viewport-driven source for a flat folder result.
		/// </summary>
		/// <remarks>
		/// An empty or seeded result is ready immediately; otherwise the first loaded row signals readiness.
		/// </remarks>
		/// <param name="count">Total result slots, including unloaded positions.</param>
		/// <param name="loadRange">Loads a start index and count into an index-keyed page, honoring cancellation.</param>
		/// <param name="reportError">Receives non-cancellation failures from the loader.</param>
		/// <param name="firstPage">Signals that the initial result is ready.</param>
		/// <param name="initialRows">Optional rows already available by absolute index.</param>
		/// <param name="readCached">Optional cache lookup used before loading gaps.</param>
		/// <exception cref="InvalidOperationException">
		/// Conversation mode is enabled.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The result count is negative.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The range loader or error callback is null.
		/// </exception>
		internal void SetVirtualSource (int count, Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> loadRange, Action<Exception> reportError, Action firstPage,
			IReadOnlyDictionary<int, object>? initialRows = null,
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>>? readCached = null)
		{
			if (threaded)
				throw new InvalidOperationException ("A threaded list requires an incremental source.");

			bool ready = count == 0 || initialRows is { Count: > 0 };
			var list = new VirtualMessageList (Dispatcher, count, loadRange, reportError,
				() => ranges.Length > 0 ? [] : Messages.SelectedItems.Cast<object> ().ToHashSet (ReferenceEqualityComparer.Instance), ready ? null : firstPage, initialRows, readCached);

			ItemsSource = list;

			if (ready)
				firstPage ();

			var viewer = FindScrollViewer (Messages);

			list.SetViewport ((int) (viewer?.VerticalOffset ?? 0), (int) Math.Ceiling (viewer?.ViewportHeight ?? 1));
		}

		/// <summary>
		/// Gets the actual message selected in the list.
		/// </summary>
		/// <remarks>
		/// Conversation nodes are unwrapped; unloaded slots cannot be treated as messages.
		/// </remarks>
		/// <value>The inbox or archive row, or null unless exactly one readable message is selected.</value>
		internal object? SelectedItem {
			get {
				if (SelectedCount != 1)
					return null;

				var row = Messages.SelectedItem;

				switch (row) {
				case ConversationRow thread:
					return thread.Message;
				case VirtualMessageList.Placeholder:
					return null;
				default:
					return row;
				}
			}
		}

		void OnRowsChanged (object? sender, NotifyCollectionChangedEventArgs e)
		{
			if (!threaded && e.NewItems != null)
				RestoreFilterSelection (e.NewItems);

			if (!threaded || rebuildPending)
				return;

			rebuildPending = true;
			Dispatcher.InvokeAsync (() => {
				rebuildPending = false;

				if (threaded)
					Rebuild (SelectedItem);
			});
		}

		void Rebuild (object? selected)
		{
			var scroll = FindScrollViewer (Messages);
			int top = (int) (scroll?.VerticalOffset ?? 0);
			(Guid Id, long Uid)? anchor = top > 0 && top < Messages.Items.Count && Messages.Items[top] is ConversationRow first ? ConversationRow.Key (first.Message) : null;

			updatingReadRow = true;

			try {
				if (threaded && source != null) {
					var selectedKeys = CaptureSelectedMessages ().Select (item => ConversationRow.Key (item)).ToHashSet ();
					var visible = ConversationRow.Build (source.Cast<object> ().ToArray (), collapsed);

					Messages.ItemsSource = visible;

					if (selected != null) {
						var key = ConversationRow.Key (selected);
						Messages.SelectedItem = visible.Find (row => ConversationRow.Key (row.Message) == key);
					}

					if (Messages.SelectionMode != SelectionMode.Single && selectedKeys.Count > 1) {
						foreach (var row in visible) {
							if (selectedKeys.Contains (ConversationRow.Key (row.Message)) && !Messages.SelectedItems.Contains (row))
								Messages.SelectedItems.Add (row);
						}
					}

					if (anchor.HasValue && visible.FindIndex (row => ConversationRow.Key (row.Message) == anchor) is int index && index >= 0)
						scroll?.ScrollToVerticalOffset (index);

					RestoreFilterSelection (visible);
				} else {
					Messages.ItemsSource = source;
					Messages.SelectedItem = selected;
				}
			} finally {
				updatingReadRow = false;
			}
		}

		/// <summary>
		/// Switches between the flat list and conversation presentation.
		/// </summary>
		/// <remarks>
		/// Enabling threading discards a virtual source so the host can supply an incremental result instead.
		/// </remarks>
		/// <param name="enabled">Whether to group messages into conversations.</param>
		internal void SetThreaded (bool enabled)
		{
			if (enabled != threaded)
				ForgetFilterViewport ();

			// Never project a virtual IList into a conversation array. The caller
			// reloads the incremental source after the mode switch.
			if (enabled && IsVirtual)
				ItemsSource = null;

			var selected = SelectedItem;
			threaded = enabled;
			QueueDateHeaders ();
			SetLayout (belowLayout);

			if (!IsVirtual)
				Rebuild (selected);
		}

		void OnDisclosure (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageListView.Disclosure");

			if (sender is not Button { DataContext: ConversationRow row })
				return;

			var selected = SelectedItem;
			var key = ConversationRow.Key (row.Message);

			if (!collapsed.Add (key))
				collapsed.Remove (key);

			Rebuild (selected);

			if (selected != null && SelectedItem == null)
				Messages.SelectedItem = Messages.Items.Cast<ConversationRow> ().First (r => ConversationRow.Key (r.Message) == key);
		}

		void OnMessageKeyDown (object sender, KeyEventArgs e)
		{
			if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && e.OriginalSource is ListViewItem container &&
				Equals (TryFindResource ("ListSenderDisplay"), SenderDisplay.Checkboxes)) {
				e.Handled = true;

				if (!e.IsRepeat)
					ToggleRowSelection (container);

				return;
			}

			if (e.Key == Key.Enter && !e.IsRepeat && Keyboard.Modifiers == ModifierKeys.None &&
				e.OriginalSource is ListViewItem && SelectedItem is IFolderEntry) {
				MessageActivated?.Invoke (this, e);

				if (e.Handled)
					return;
			}

			if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Space)
				TakeViewportControl ();

			if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None) {
				e.Handled = true;

				if (!e.IsRepeat)
					DeleteRequested?.Invoke ();

				return;
			}

			if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) {
				e.Handled = true;

				if (SelectAllMessages.IsEnabled) {
					SelectAllMessages.IsChecked = true;
					OnSelectAllMessages (sender, e);
				}

				return;
			}

			int previous = pendingArrowIndex;

			pendingArrowIndex = -1;

			if (source is VirtualMessageList virtualRows && (ranges.Length > 0 || Keyboard.Modifiers.HasFlag (ModifierKeys.Shift)) &&
				e.Key is Key.Up or Key.Down or Key.Home or Key.End) {
				int current = ranges.Length > 0 ? rangeEnd : Messages.SelectedIndex;

				if (current < 0 || virtualRows.Count == 0)
					return;

				int target = e.Key switch {
					Key.Home => 0,
					Key.End => virtualRows.Count - 1,
					Key.Up => Math.Max (0, current - 1),
					_ => Math.Min (virtualRows.Count - 1, current + 1)
				};

				if (SelectPosition (virtualRows, target, Keyboard.Modifiers)) {
					Messages.ScrollIntoView (virtualRows[target]);
					e.Handled = true;
					return;
				}
			}

			if (e.Key is Key.PageDown or Key.PageUp or Key.Space) {
				ranges = [];
				anchor = -1;
			}

			if (source is not VirtualMessageList list || Messages.SelectedIndex < 0 ||
				Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Up or Key.Down))
				return;

			int next = Messages.SelectedIndex + (e.Key == Key.Down ? 1 : -1);

			if ((uint) next >= (uint) list.Count || list[next] is not VirtualMessageList.Placeholder placeholder)
				return;

			// Don't let key repeat move focus through recycled placeholder containers.
			e.Handled = true;
			pendingArrowIndex = next;

			if (previous != next)
				Messages.ScrollIntoView (placeholder);
		}

		void OnVirtualRowChanged (object? sender, NotifyCollectionChangedEventArgs e)
		{
			if (e.NewItems != null)
				RestoreFilterSelection (e.NewItems);

			if (IncludesPosition (e.NewStartingIndex) && e.NewItems?[0] is IFolderEntry message && !Messages.SelectedItems.Contains (message))
				Messages.SelectedItems.Add (message);

			int index = pendingArrowIndex;

			if (index < 0 || e.NewStartingIndex != index || e.NewItems?[0] is VirtualMessageList.Placeholder)
				return;

			// Replace can invalidate the item container until WPF's next layout pass.
			Dispatcher.InvokeAsync (() => {
				if (source != sender || pendingArrowIndex != index)
					return;

				pendingArrowIndex = -1;

				if (Messages.IsKeyboardFocusWithin && Math.Abs (Messages.SelectedIndex - index) == 1 &&
					Messages.ItemContainerGenerator.ContainerFromIndex (index) is ListViewItem container) {
					Messages.SelectedIndex = index;
					container.Focus ();
				}
			}, DispatcherPriority.Loaded);
		}

		void OnSelect (object sender, SelectionChangedEventArgs e)
		{
			pendingArrowIndex = -1;

			if (updatingReadRow || bindingFilter || ranges.Length > 0)
				return;

			if (source is VirtualMessageList list && e.AddedItems.OfType<VirtualMessageList.Placeholder> ().Any ()) {
				// Native selection can open resident rows only. Logical ranges select by position instead.
				bool wasUpdating = updatingReadRow;
				updatingReadRow = true;

				try {
					foreach (var item in e.AddedItems)
						Messages.SelectedItems.Remove (item);

					foreach (var item in e.RemovedItems) {
						if (item is IFolderEntry && list.Contains (item))
							Messages.SelectedItems.Add (item);
					}
				} finally {
					updatingReadRow = wasUpdating;
				}

				return;
			}

			if (Messages.SelectedItems.Count == 1)
				anchor = Messages.SelectedIndex;

			if (Messages.SelectedIndex >= 0)
				SelectAllMessages.IsChecked = false;

			if (filterSelection != null)
				RememberFilterSelection ();

			MessageSelected?.Invoke ();
		}

		void OnMessageScroll (object sender, ScrollChangedEventArgs e)
		{
			if (e.OriginalSource != FindScrollViewer (Messages))
				return;

			if (belowLayout && e.ViewportWidthChange != 0)
				SizeColumns (e.ViewportWidth);

			if (source is VirtualMessageList list) {
				if (unseenArrivals > 0 && e.VerticalChange != 0 &&
					(Descending ? e.VerticalOffset == 0 : e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight))
					ShowArrivalCount (0);

				if (e.ViewportHeight > 0)
					list.SetViewport ((int) e.VerticalOffset, (int) Math.Ceiling (e.ViewportHeight));

				return;
			}

			if (e.ViewportHeight > 0 && e.VerticalOffset + e.ViewportHeight + 3 >= e.ExtentHeight)
				MoreRequested?.Invoke ();
		}

		void SizeColumns (double viewport)
		{
			if (Messages.View is not GridView table || viewport <= 0)
				return;

			if (proportions is { } p) {
				double min = Math.Min (48, viewport / 3);
				double senderWidth = Math.Clamp (viewport * p.From, min, Math.Max (min, viewport - 2 * min));
				double dateWidth = Math.Clamp (viewport * p.Received, min, Math.Max (min, viewport - senderWidth - min));

				SetColumnWidths (table, viewport, senderWidth, dateWidth);

				return;
			}

			// Reserve room for every weekday without measuring individual message rows.
			var sample = new TextBlock {
				FontFamily = Messages.FontFamily,
				FontSize = Messages.FontSize,
				FontWeight = FontWeights.Bold
			};
			var culture = Messages.Language.GetSpecificCulture ();
			var start = new DateTime (2026, 12, 1, 11, 58, 0);
			double widest = 0;

			for (int i = 0; i < 15; i++) {
				var stamp = start.AddHours (12 * i);

				sample.Text = ReceivedDateFormatter.Format (stamp, stamp.AddDays (i == 14 ? 7 : 1), culture, ReceivedDatePattern, ReceivedTimePattern);
				sample.Measure (new Size (double.PositiveInfinity, double.PositiveInfinity));
				widest = Math.Max (widest, sample.DesiredSize.Width);
			}

			double date = Math.Min (Math.Ceiling (widest) + 16, Math.Floor (viewport / 3));
			double from = Math.Min (300, Math.Floor ((viewport - date) / 3));

			SetColumnWidths (table, viewport, from, date);
		}

		static void SetColumnWidths (GridView table, double viewport, double from, double date)
		{
			foreach (var col in table.Columns) {
				switch (col.Header) {
				case "From":
					col.Width = from;
					break;
				case "Received":
					col.Width = date;
					break;
				default:
					col.Width = viewport - from - date;
					break;
				}
			}
		}

		/// <summary>
		/// Finds the resident copy of an IMAP membership even if paging replaced the original row.
		/// </summary>
		internal InboxRow? FindLoadedInboxRow (InboxRow remote)
		{
			var loaded = source is VirtualMessageList list ? list.ResidentRows : source;

			return loaded?.OfType<InboxRow> ().FirstOrDefault (item => item.Key == remote.Key &&
				item.Uid == remote.Uid && item.Uid.Validity == remote.Uid.Validity);
		}

		/// <summary>
		/// Captures displayed IMAP memberships without materializing any virtual pages.
		/// </summary>
		internal InboxRow[] CaptureLoadedInboxRows ()
		{
			var loaded = source is VirtualMessageList list ? list.ResidentRows : source;

			return loaded?.OfType<InboxRow> ().ToArray () ?? [];
		}

		/// <summary>
		/// Updates resident archive rows from a committed UID batch without replacing the result or its selection.
		/// </summary>
		internal void SetArchiveRowsUnread (UniqueId[] ids, bool unread)
		{
			var keys = ids.Select (uid => (long) uid.Id).ToHashSet ();
			var loaded = source is VirtualMessageList list ? list.ResidentRows : source;

			if (loaded != null) {
				foreach (var row in loaded.OfType<ArchiveRow> ().Where (row => keys.Contains (row.Uid)).ToArray ())
					SetRowUnread (row, unread);
			}
		}

		/// <summary>
		/// Updates the read state of a displayed folder membership without reopening its message.
		/// </summary>
		/// <remarks>
		/// Only resident rows are consulted. A stale row or an unchanged flag leaves the list alone.
		/// </remarks>
		/// <param name="row">The row captured before the flag update.</param>
		/// <param name="unread">The new membership read state.</param>
		internal void SetRowUnread (IFolderEntry row, bool unread)
		{
			if (row is InboxRow remote) {
				FindLoadedInboxRow (remote)?.SetUnread (unread);
				return;
			}

			if (row is ArchiveRow local && local.Unread != unread)
				ReplaceArchiveRow (local, local with { Unread = unread });
		}

		/// <summary>
		/// Applies committed follow-up flags only to resident local memberships.
		/// </summary>
		internal void SetArchiveRowsFlagged (UniqueId[] ids, bool flagged)
		{
			var keys = ids.Select (id => (long) id.Id).ToHashSet ();
			var loaded = source is VirtualMessageList list ? list.ResidentRows : source;

			if (loaded != null) {
				foreach (var row in loaded.OfType<ArchiveRow> ().Where (row => keys.Contains (row.Uid) && row.Flagged != flagged).ToArray ())
					ReplaceArchiveRow (row, row with { Flagged = flagged });
			}
		}

		/// <summary>
		/// Shows a committed reply flag if the original local membership is still displayed.
		/// </summary>
		/// <param name="uid">The UID in the displayed local folder.</param>
		internal void SetArchiveRowAnswered (uint uid)
		{
			var loaded = source is VirtualMessageList list ? list.ResidentRows : source;
			var row = loaded?.OfType<ArchiveRow> ().FirstOrDefault (entry => entry.Uid == uid);

			if (row is { Answered: false })
				ReplaceArchiveRow (row, row with { Answered = true });
		}

		void ReplaceArchiveRow (ArchiveRow row, ArchiveRow replacement)
		{
			if (source is not IList rows)
				return;

			int index = rows.IndexOf (row);

			if (index < 0)
				return;

			bool selected = !threaded && Messages.SelectedItems.Contains (row);
			updatingReadRow = true;

			try {
				if (source is VirtualMessageList list)
					list.Replace (index, replacement);
				else
					rows[index] = replacement;

				if (selected && !Messages.SelectedItems.Contains (replacement)) {
					if (Messages.SelectionMode == SelectionMode.Single)
						Messages.SelectedIndex = index;
					else
						Messages.SelectedItems.Add (replacement);
				}
			} finally {
				updatingReadRow = false;
			}
		}

		/// <summary>
		/// Chooses the message list presentation for the current reader position.
		/// </summary>
		/// <remarks>
		/// A reader below the list uses table columns; a reader beside it uses message cards.
		/// </remarks>
		/// <param name="below">Whether the reader is positioned below the list.</param>
		internal void SetLayout (bool below)
		{
			var offset = below != belowLayout && Messages.Items.Count > 0 ? FindScrollViewer (Messages)?.VerticalOffset : null;
			belowLayout = below;

			var table = (GridView) Resources["Table"];
			table.Columns.Single (column => Equals (column.Header, "From")).CellTemplate = (DataTemplate) Resources[threaded ? "ThreadSender" : "TableSender"];
			table.Columns.Single (column => Equals (column.Header, "Subject")).CellTemplate = (DataTemplate) Resources[threaded ? "ThreadSubject" : "TableSubject"];

			Messages.ItemTemplate = null;
			Messages.ItemContainerStyle = (Style) Resources[below ? (threaded ? "ThreadTableRow" : "TableRow") :
				(threaded ? "ThreadMessageRow" : "MessageRow")];
			Messages.View = below ? table : null;

			if (!below)
				Messages.ItemTemplate = (DataTemplate) Resources[threaded ? "ThreadCard" : "Card"];

			ScrollViewer.SetHorizontalScrollBarVisibility (Messages, ScrollBarVisibility.Disabled);

			if (below)
				Dispatcher.InvokeAsync (() => SizeColumns (FindScrollViewer (Messages)?.ViewportWidth ?? 0));

			if (offset > 0) {
				pendingRestore?.Abort ();
				pendingRestore = Dispatcher.InvokeAsync (() => FindScrollViewer (Messages)?.ScrollToVerticalOffset (offset.Value), DispatcherPriority.Loaded);
			}
		}

		/// <summary>
		/// Reconciles the displayed inbox collection with a newly ordered page.
		/// </summary>
		/// <remarks>
		/// Message keys identify surviving rows so selection and scroll position can be retained without opening another message.
		/// </remarks>
		/// <param name="rows">Observable inbox rows to update in place.</param>
		/// <param name="page">Replacement page in the requested sort order.</param>
		internal void UpdateVisibleRows (ObservableCollection<InboxRow> rows, InboxRow[] page)
		{
			var selected = Messages.SelectedItem as InboxRow;
			var selection = Messages.SelectedItems.OfType<InboxRow> ().Select (row => row.Key).ToHashSet ();
			var viewer = Messages.Template?.FindName ("PART_ScrollViewer", Messages) as ScrollViewer ??
				FindScrollViewer (Messages);
			int top = (int) (viewer?.VerticalOffset ?? 0);
			var anchor = top > 0 && top < rows.Count ? rows[top].Key : (Guid?) null;
			var existing = rows.Select (row => row.Key).ToHashSet ();
			var keep = page.Select (row => row.Key).ToHashSet ();
			
			updatingReadRow = true;

			try {
				for (int i = rows.Count - 1; i >= 0; i--) {
					if (!keep.Contains (rows[i].Key))
						rows.RemoveAt (i);
				}

				for (int i = 0; i < page.Length; i++) {
					var row = page[i];

					if (i >= rows.Count || rows[i].Key != row.Key) {
						// page is already in the requested sort order. Move surviving rows
						// rather than duplicating them if their relative order changes.
						if (existing.Contains (row.Key)) {
							int from = i + 1;

							while (rows[from].Key != row.Key)
								from++;

							rows.Move (from, i);
						} else {
							rows.Insert (i, row);
						}
					}

					if (rows[i] != row)
						rows[i] = row;
				}

				// A server change isn't a reading action: leave the document alone
				// even if WPF selects a neighbor when the selected row disappears.
				if (threaded)
					return; // The coalesced projection update restores selection and scroll by message key.

				var retained = selected == null ? null : rows.FirstOrDefault (row => row.Key == selected.Key);

				if (!ReferenceEquals (Messages.SelectedItem, retained))
					Messages.SelectedItem = retained;

				if (Messages.SelectionMode != SelectionMode.Single && selection.Count > 1) {
					foreach (var row in rows) {
						if (selection.Contains (row.Key) && !Messages.SelectedItems.Contains (row))
							Messages.SelectedItems.Add (row);
					}
				}

				if (anchor.HasValue) {
					int index = Array.FindIndex (page, row => row.Key == anchor.Value);

					if (index >= 0 && index != top)
						viewer?.ScrollToVerticalOffset (index);
				}
			} finally {
				updatingReadRow = false;
			}
		}

		/// <summary>
		/// Measures the stacked pane's headers and one and a half table rows without loading any messages.
		/// </summary>
		internal double GetMinimumTableHeight ()
		{
			var viewer = FindScrollViewer (Messages);
			var padding = (Thickness) FindResource ("TableRowPadding");
			double rowHeight = Math.Max (24, Messages.FontSize * Messages.FontFamily.LineSpacing) + padding.Top + padding.Bottom + 2;
			double headingHeight = 0;
			double viewportTop = Messages.TranslatePoint (new Point (), this).Y + 36 + Messages.BorderThickness.Top;

			if (viewer?.Template?.FindName ("PART_ScrollContentPresenter", viewer) is ScrollContentPresenter viewport)
				viewportTop = viewport.TranslatePoint (new Point (), this).Y;

			int index = (int) (viewer?.VerticalOffset ?? 0);
			if (Messages.ItemContainerGenerator.ContainerFromIndex (index) is ListViewItem row &&
				row.Template?.FindName ("RowBody", row) is Grid { ActualHeight: > 0 } body) {
				rowHeight = body.ActualHeight;
				headingHeight = row.ActualHeight - rowHeight;
			}

			return Math.Ceiling (Margin.Top + viewportTop + headingHeight + 1.5 * rowHeight + Margin.Bottom);
		}

		static ScrollViewer? FindScrollViewer (DependencyObject root)
		{
			for (int i = 0; i < VisualTreeHelper.GetChildrenCount (root); i++) {
				var child = VisualTreeHelper.GetChild (root, i);

				if (child is ScrollViewer viewer)
					return viewer;

				if (FindScrollViewer (child) is { } nested)
					return nested;
			}

			return null;
		}
	}
}
