// SPDX-License-Identifier: GPL-3.0-only

using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays folder results and raises selection and sorting notifications.
	/// </summary>
	/// <remarks>
	/// A flat result can supply placeholders outside the viewport. In threaded mode the
	/// selection represents the underlying message rather than its conversation wrapper.
	/// The list is an Avalonia <see cref="ListBox"/> over a <see cref="VirtualizingStackPanel"/>, which scrolls by pixels;
	/// the view loads the rows intersecting the viewport and estimates positions only for navigation or before layout.
	/// </remarks>
	public partial class MessageListView : UserControl
	{
		/// <summary>
		/// Replaces hard line breaks with spaces so only the preview layout controls wrapping.
		/// </summary>
		public static readonly IValueConverter ListText = new FuncValueConverter<string, string?> (FormatListText);

		/// <summary>
		/// Flattens line breaks consistently for list bindings and cached search excerpts.
		/// </summary>
		internal static string? FormatListText (string? text)
		{
			return text?.ReplaceLineEndings (" ").Replace ('\v', ' ');
		}

		/// <summary>
		/// Supplies the full account and folder path for a search result's tooltip.
		/// </summary>
		public static readonly IValueConverter SearchPath = new FuncValueConverter<object, string?> (
			static item => (item as SearchHit)?.Path);

		/// <summary>
		/// Identifies the full-date pattern observed by realized message rows.
		/// </summary>
		public static readonly StyledProperty<string> ReceivedDatePatternProperty =
			AvaloniaProperty.Register<MessageListView, string> (nameof (ReceivedDatePattern), Preferences.ReceivedDatePatterns[0]);

		/// <summary>
		/// Gets the application-selected format for dates outside the recent window.
		/// </summary>
		/// <value>The full-date pattern for future messages and those received at least seven calendar days ago.</value>
		public string ReceivedDatePattern => GetValue (ReceivedDatePatternProperty);

		/// <summary>
		/// Identifies the clock format observed by realized message rows.
		/// </summary>
		public static readonly StyledProperty<string> ReceivedTimePatternProperty =
			AvaloniaProperty.Register<MessageListView, string> (nameof (ReceivedTimePattern), "h:mm tt");

		/// <summary>
		/// Gets the clock pattern used for recent receipt timestamps.
		/// </summary>
		/// <value>The time format shown alone today and alongside a weekday for the preceding six dates.</value>
		public string ReceivedTimePattern => GetValue (ReceivedTimePatternProperty);

		/// <summary>
		/// Identifies the indentation setting observed by grouped rows in both message list layouts.
		/// </summary>
		public static readonly StyledProperty<bool> IndentConversationsProperty =
			AvaloniaProperty.Register<MessageListView, bool> (nameof (IndentConversations), true);

		/// <summary>
		/// Gets whether conversations show nested reply branches instead of a single level of chronological replies.
		/// </summary>
		/// <value>True to show reply ancestry, false to group all replies directly beneath the conversation root.</value>
		public bool IndentConversations => GetValue (IndentConversationsProperty);

		/// <summary>
		/// Identifies the sender and subject display order observed by cards and table columns.
		/// </summary>
		public static readonly StyledProperty<bool> SubjectFirstProperty =
			AvaloniaProperty.Register<MessageListView, bool> (nameof (SubjectFirst));

		/// <summary>
		/// Gets whether the subject precedes the sender without changing the order of the messages.
		/// </summary>
		/// <value>True for subject first, false for sender or recipient first, in both cards and table rows.</value>
		public bool SubjectFirst => GetValue (SubjectFirstProperty);

		static readonly StyledProperty<object?> ListSenderDisplayProperty =
			AvaloniaProperty.Register<MessageListView, object?> ("ListSenderDisplay");

		static readonly StyledProperty<object?> CardPreviewLayoutProperty =
			AvaloniaProperty.Register<MessageListView, object?> ("CardPreviewLayout");

		static readonly StyledProperty<object?> TablePreviewLayoutProperty =
			AvaloniaProperty.Register<MessageListView, object?> ("TablePreviewLayout");

		/// <summary>
		/// Reacts to the display preferences that the view mirrors from application resources.
		/// </summary>
		/// <remarks>
		/// Row templates observe the preferences through style classes on the view, so changing one restyles realized
		/// rows without rebuilding them. Timestamp patterns also resize the table's date column and refresh date headings.
		/// </remarks>
		/// <param name="change">The property that changed, with its old and new values.</param>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);

			if (change.Property == ReceivedDatePatternProperty || change.Property == ReceivedTimePatternProperty) {
				SizeColumns (FindScrollViewer ()?.Viewport.Width ?? 0);
				QueueDateHeaders ();
			} else if (change.Property == SubjectFirstProperty) {
				Classes.Set ("subjectFirst", SubjectFirst);
				ColumnsChanged?.Invoke ();
			} else if (change.Property == IndentConversationsProperty) {
				if (conversation is { Layout: not null } view)
					ReprojectConversation (view);
				else if (threaded && source != null && !IsVirtual)
					Rebuild (SelectedItem);
			} else if (change.Property == ListSenderDisplayProperty) {
				Classes.Set ("checkboxes", change.NewValue is SenderDisplay.Checkboxes);
				Classes.Set ("nameOnly", change.NewValue is SenderDisplay.NameOnly);
			} else if (change.Property == CardPreviewLayoutProperty || change.Property == TablePreviewLayoutProperty) {
				UpdatePreviewClasses ();
			} else if (change.Property == ShowDateHeadersProperty) {
				QueueDateHeaders (true);
			}
		}

		void UpdatePreviewClasses ()
		{
			var layout = GetValue (belowLayout ? TablePreviewLayoutProperty : CardPreviewLayoutProperty);

			Classes.Set ("previewInline", layout is PreviewLayout.Inline);
			Classes.Set ("previewTwoLines", layout is PreviewLayout.TwoLines);
			Classes.Set ("previewOff", layout is PreviewLayout.Off);

			if (layout is PreviewLayout.Off) {
				CancelExcerpts ();
			} else {
				foreach (var row in preparedRows)
					QueueExcerpt (row);
			}
		}

		readonly List<(uint Validity, uint Low, uint High)> filterIntervals = new List<(uint, uint, uint)> ();
		readonly HashSet<(Guid Id, long Uid)> collapsed = new HashSet<(Guid Id, long Uid)> ();
		readonly HashSet<ListBoxItem> preparedRows = new HashSet<ListBoxItem> ();
		readonly Dictionary<ListBoxItem, INotifyPropertyChanged> watchedRows = new Dictionary<ListBoxItem, INotifyPropertyChanged> ();
		readonly double[] columnWidths = new double[3];
		FolderSortPreference sortFolder = FolderSortPreference.Local (LocalMailbox.Inbox);
		HashSet<(uint Generation, uint Uid)>? filterUids;
		HashSet<(Guid Id, long Uid)>? filterSelection;
		HashSet<(Location Folder, (Guid Id, long Uid) Key)>? filterHits;
		(double From, double Received)? proportions;
		bool threaded, belowLayout, rebuildPending;
		bool previewingMove;
		int restoreGeneration;
		bool restorePending;
		(int Index, double HiddenFraction)? pendingAnchor;
		FolderResult? selectableResult;
		int resizingColumn = -1;
		double resizeStart;
		double[] resizeWidths = new double[3];
		Key? heldKey;
		(int Start, int End)[] ranges = [];
		int pendingArrowIndex = -1;
		int selectionVersion;
		bool hasExplicitSort;
		bool updatingReadRow;
		bool bindingFilter;
		IEnumerable? source;
		int rangeEnd = -1;
		int anchor = -1;
		int unseenArrivals;
		FolderFilter queryFilter;
		FolderFilter? filterBeforeSavedSearch;
		string? filterQueryText;
		double? unfilteredOffset;
		bool userMovedViewport;
		

		/// <summary>
		/// Creates the message list with its initial sort direction and interactive column headers.
		/// </summary>
		/// <remarks>
		/// Column header clicks choose the sort order; divider drags update saved proportions.
		/// Row buttons (quick actions, checkboxes and disclosure toggles) are handled here by style class
		/// rather than by handlers inside the row templates.
		/// </remarks>
		public MessageListView ()
		{
			InitializeComponent ();

			Bind (ReceivedDatePatternProperty, this.GetResourceObservable ("ReceivedDatePattern"));
			Bind (ReceivedTimePatternProperty, this.GetResourceObservable ("ReceivedTimePattern"));
			Bind (IndentConversationsProperty, this.GetResourceObservable ("IndentConversations"));
			Bind (SubjectFirstProperty, this.GetResourceObservable ("SubjectFirst"));
			Bind (ShowDateHeadersProperty, this.GetResourceObservable ("ShowDateHeaders"));
			Bind (ListSenderDisplayProperty, this.GetResourceObservable ("ListSenderDisplay"));
			Bind (CardPreviewLayoutProperty, this.GetResourceObservable ("CardPreviewLayout"));
			Bind (TablePreviewLayoutProperty, this.GetResourceObservable ("TablePreviewLayout"));

			dateRollover.Tick += (_, _) => {
				dateRollover.Stop ();
				QueueDateHeaders ();
			};

			Unloaded += (_, _) => dateRollover.Stop ();
			Unloaded += (_, _) => CancelExcerpts ();
			Messages.Items.CollectionChanged += (_, _) => QueueDateHeaders ();
			Messages.ContainerPrepared += OnContainerPrepared;
			Messages.ContainerClearing += OnContainerClearing;
			SelectAllMessages.IsCheckedChanged += (_, _) => Messages.Classes.Set ("allSelected", SelectAllMessages.IsChecked == true);
			ApplySort (SortField, Descending);
			ResetFilter ();
			SetLayout (false);

			Messages.AddHandler (PointerPressedEvent, OnMessagePointerPressed, RoutingStrategies.Tunnel);
			Messages.AddHandler (PointerMovedEvent, OnMessageDragMotion, RoutingStrategies.Tunnel);
			Messages.AddHandler (PointerReleasedEvent, OnMessageDragRelease, RoutingStrategies.Tunnel);
			Messages.AddHandler (PointerWheelChangedEvent, (_, _) => TakeViewportControl (), RoutingStrategies.Tunnel);
			Messages.AddHandler (KeyDownEvent, OnMessageKeyDown, RoutingStrategies.Tunnel);
			Messages.AddHandler (KeyUpEvent, (_, e) => {
				if (e.Key == heldKey)
					heldKey = null;
			}, RoutingStrategies.Tunnel);
			Messages.AddHandler (Button.ClickEvent, OnRowButtonClick);
			Messages.AddHandler (ScrollViewer.ScrollChangedEvent, OnMessageScroll);
			Messages.LayoutUpdated += OnMessageLayoutUpdated;

			TableHeader.AddHandler (PointerPressedEvent, OnGripPressed);
			TableHeader.AddHandler (PointerMovedEvent, OnGripMoved);
			TableHeader.AddHandler (PointerReleasedEvent, OnGripReleased);
			TableHeader.AddHandler (PointerCaptureLostEvent, (_, _) => resizingColumn = -1);
		}

		/// <summary>
		/// Signals that the table column widths or their display order changed.
		/// </summary>
		/// <remarks>
		/// <see cref="MessageTableRow"/> panels in the header and in realized rows subscribe while attached and re-arrange their cells.
		/// </remarks>
		internal event Action? ColumnsChanged;

		/// <summary>
		/// Gets the width of a table column.
		/// </summary>
		/// <remarks>
		/// Widths are zero until the table layout has measured its viewport.
		/// </remarks>
		/// <param name="column">The logical column: 0 for From, 1 for Subject, 2 for Received.</param>
		/// <returns>The column width in device-independent pixels, or zero when not yet sized.</returns>
		internal double ColumnWidth (int column)
		{
			return columnWidths[column];
		}

		/// <summary>
		/// Gets the logical columns in their left-to-right display order.
		/// </summary>
		/// <remarks>
		/// The subject precedes the sender when the SubjectFirst preference is set; the receipt time is always last.
		/// </remarks>
		/// <returns>A new array of logical column indices (0 From, 1 Subject, 2 Received).</returns>
		internal int[] DisplayOrder ()
		{
			return SubjectFirst ? [1, 0, 2] : [0, 1, 2];
		}

		void OnContainerPrepared (object? sender, ContainerPreparedEventArgs e)
		{
			if (e.Container is not ListBoxItem row)
				return;

			// A virtualizing panel can prepare the content before it publishes the container-to-index mapping.
			var item = row.Content;

			WatchRow (row, item is ConversationRow thread ? thread.Message : item);
			previewingMove |= row.Tag is InboxRow { PendingMove: true };
			preparedRows.Add (row);
			QueueExcerpt (row);
			QueueDateHeaders ();
		}

		void OnContainerClearing (object? sender, ContainerClearingEventArgs e)
		{
			if (e.Container is not ListBoxItem row)
				return;

			WatchRow (row, null);
			pendingExcerpts.Remove (row);
			row.ClearValue (SearchTextBlock.ExcerptProperty);
			row.Classes.Remove ("compacted");
			row.ClearValue (RenderTransformProperty);
			preparedRows.Remove (row);
			SetDayHeading (row, null);
		}

		void WatchRow (ListBoxItem row, object? message)
		{
			if (watchedRows.Remove (row, out var old))
				old.PropertyChanged -= OnRowPropertyChanged;

			row.Tag = message;

			if (message is SearchHit hit) {
				row.SetValue (SearchTextBlock.HighlightsProperty, hit.Highlights);
				row.SetValue (MessageSubjectPanel.LabelProperty, searchFolders.GetValueOrDefault (hit.Folder));
			} else {
				row.ClearValue (SearchTextBlock.HighlightsProperty);
				row.ClearValue (MessageSubjectPanel.LabelProperty);
			}

			if (message is INotifyPropertyChanged notify) {
				watchedRows[row] = notify;
				notify.PropertyChanged += OnRowPropertyChanged;
			}

			UpdateRowState (row);
		}

		void OnRowPropertyChanged (object? sender, PropertyChangedEventArgs e)
		{
			foreach (var (row, message) in watchedRows) {
				if (ReferenceEquals (message, sender))
					UpdateRowState (row);
			}

			if (e.PropertyName == nameof (InboxRow.PendingMove)) {
				previewingMove = true;
				Messages.InvalidateArrange ();
			}
		}

		// Close the gap visually without changing the virtualizer's height estimate or
		// the backing positions used by the in-flight move. Recycling clears the offset.
		void UpdateMovePreview ()
		{
			if (Messages.ItemsPanelRoot is not VirtualizingStackPanel panel || FindScrollViewer () is not { } viewer)
				return;

			// The panel can retain a focused row outside its realized range and bring
			// it back without preparing it again. Include it when clearing the preview.
			var pending = preparedRows.Where (row => row.Tag is InboxRow { PendingMove: true }).ToArray ();
			double height = pending.Sum (row => row.Bounds.Height);
			double top = viewer.Offset.Y;
			double bottom = top + viewer.Viewport.Height;

			// At the bottom of the folder, fill from above instead of leaving a trailing gap.
			double shift = Math.Clamp (height - Math.Max (0, viewer.Extent.Height - bottom), 0, top);

			// Keep a subdued row for a shared heading, a folded branch whose replies
			// may take its place, or a move larger than the realized buffer.
			bool compact = height > 0 && pending.All (row => row.Bounds.Bottom > top && row.Bounds.Y < bottom &&
				!row.IsSet (AutomationProperties.ItemStatusProperty) && row.Content is not ConversationRow { HasReplies: true, Expanded: false }) &&
				Messages.ContainerFromIndex (panel.FirstRealizedIndex)?.Bounds.Y <= top - shift &&
				Messages.ContainerFromIndex (panel.LastRealizedIndex)?.Bounds.Bottom >= Math.Min (bottom + height - shift, viewer.Extent.Height);

			previewingMove = pending.Length != 0;

			if (!compact)
				shift = 0;

			foreach (var row in preparedRows.OrderBy (row => row.Bounds.Y)) {
				bool hide = compact && row.Tag is InboxRow { PendingMove: true };

				row.Classes.Set ("compacted", hide);

				if (hide)
					shift -= row.Bounds.Height;

				if (hide || Math.Abs (shift) < 0.5) {
					row.ClearValue (RenderTransformProperty);
				} else if (row.RenderTransform is TranslateTransform translation) {
					translation.Y = shift;
				} else {
					row.RenderTransform = new TranslateTransform (0, shift);
				}
			}
		}

		static void UpdateRowState (ListBoxItem row)
		{
			var message = row.Tag;
			var own = ConversationRow.StatusOf (message);
			var display = row.Content is ConversationRow { Expanded: false } thread && message != null ? thread.DisplayStatus : own;

			row.Classes.Set ("real", message is IFolderEntry);
			row.Classes.Set ("unread", (display & ConversationStatus.Unread) != 0);
			row.Classes.Set ("flagged", (display & ConversationStatus.Flagged) != 0);
			row.Classes.Set ("answered", (display & ConversationStatus.Answered) != 0);
			row.Classes.Set ("attached", (display & ConversationStatus.Attached) != 0);
			row.Classes.Set ("messageUnread", (own & ConversationStatus.Unread) != 0);
			row.Classes.Set ("messageFlagged", (own & ConversationStatus.Flagged) != 0);
			row.Classes.Set ("struck", message is InboxRow { Deleted: true } or InboxRow { PendingMove: false } or SearchHit { Entry: InboxRow { Deleted: true } });
			// Collapsing a pending row changes the virtualizing panel's height estimate
			// and shifts the viewport before the refreshed result can capture it.
			row.Classes.Set ("pendingMove", message is InboxRow { PendingMove: true });
		}

		void OnRowButtonClick (object? sender, RoutedEventArgs e)
		{
			if (e.Source is not Button button)
				return;

			if (button is CheckBox check) {
				if (!check.Classes.Contains ("rowCheck"))
					return;

				e.Handled = true;

				var container = ContainerFromElement (check);

				if (container != null)
					ToggleRowSelection (container);

				// Restore the selection-driven state without replacing the style binding.
				check.SetCurrentValue (ToggleButton.IsCheckedProperty, container?.IsSelected ?? false);
				return;
			}

			if (button.Classes.Contains ("disclosure")) {
				e.Handled = true;
				OnDisclosure (button);
				return;
			}

			Action<IFolderEntry>? request;

			if (button.Classes.Contains ("delete"))
				request = RowDeleteRequested;
			else if (button.Classes.Contains ("archive"))
				request = RowArchiveRequested;
			else if (button.Classes.Contains ("move"))
				request = MoveRequested;
			else if (button.Classes.Contains ("read"))
				request = ReadToggleRequested;
			else if (button.Classes.Contains ("flag"))
				request = FlagRequested;
			else
				return;

			e.Handled = true;

			if (button.DataContext is IFolderEntry row)
				request?.Invoke (row);
		}

		ListBoxItem? ContainerFromElement (object? element)
		{
			for (var visual = element as Visual; visual != null && visual != Messages; visual = visual.GetVisualParent ()) {
				if (visual is ListBoxItem container && Messages.IndexFromContainer (container) >= 0)
					return container;
			}

			return null;
		}

		/// <summary>
		/// Reads the saved sender and receipt-time column proportions.
		/// </summary>
		/// <remarks>
		/// Only positive fractions that leave room for the subject are accepted.
		/// </remarks>
		internal void LoadColumnWidths ()
		{
			if (Preferences.User.Get<MessageColumnWidths> ("messageColumnWidths") is { } widths) {
				if (widths.From > 0 && widths.Received > 0 && widths.From + widths.Received < 1)
					proportions = (widths.From, widths.Received);
				else
					Trace.TraceWarning ("Invalid message column widths; using automatic widths.");
			}
		}

		void OnGripPressed (object? sender, PointerPressedEventArgs e)
		{
			if (!belowLayout || !e.GetCurrentPoint (TableHeader).Properties.IsLeftButtonPressed)
				return;

			for (var visual = e.Source as Visual; visual != null && visual != TableHeader; visual = visual.GetVisualParent ()) {
				if (visual is Border { Tag: string tag } grip && grip.Classes.Contains ("gripper") && int.TryParse (tag, out int column)) {
					resizingColumn = column;
					resizeStart = e.GetPosition (TableHeader).X;
					resizeWidths = (double[]) columnWidths.Clone ();
					e.Pointer.Capture (grip);
					e.Handled = true;
					return;
				}
			}
		}

		void OnGripMoved (object? sender, PointerEventArgs e)
		{
			if (resizingColumn >= 0)
				ResizeColumn (resizingColumn, e.GetPosition (TableHeader).X - resizeStart);
		}

		void OnGripReleased (object? sender, PointerReleasedEventArgs e)
		{
			if (resizingColumn < 0)
				return;

			using var action = ActionTiming.Begin ("MessageListView.ColumnResized");
			double change = e.GetPosition (TableHeader).X - resizeStart;
			int column = resizingColumn;

			resizingColumn = -1;
			e.Pointer.Capture (null);
			e.Handled = true;

			if (change == 0 || FindScrollViewer () is not { Viewport.Width: > 0 } viewer)
				return;

			ResizeColumn (column, change);
			proportions = (columnWidths[0] / viewer.Viewport.Width, columnWidths[2] / viewer.Viewport.Width);

			SaveColumnWidths ();
		}

		void ResizeColumn (int column, double change)
		{
			if (!belowLayout || FindScrollViewer () is not { Viewport.Width: > 0 } viewer)
				return;

			double width = viewer.Viewport.Width, minimum = Math.Min (48, width / 3);

			// Move the divider between display neighbors without changing the total width.
			var order = DisplayOrder ();
			int position = Array.IndexOf (order, column);
			int neighbor = order[position == 2 ? 1 : position + 1];
			int fixedColumn = 3 - column - neighbor;
			double pair = Math.Max (2 * minimum, width - resizeWidths[fixedColumn]);

			columnWidths[column] = Math.Clamp (resizeWidths[column] + change, minimum, pair - minimum);
			columnWidths[neighbor] = pair - columnWidths[column];
			columnWidths[fixedColumn] = resizeWidths[fixedColumn];
			ColumnsChanged?.Invoke ();
		}

		void SaveColumnWidths ()
		{
			try {
				Preferences.User.Set ("messageColumnWidths", proportions is { } p ? new MessageColumnWidths (p.From, p.Received) : null);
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
		/// <remarks>
		/// The event arguments are the pointer or key event that activated the row; a handler can set
		/// <see cref="RoutedEventArgs.Handled"/> to suppress the list's own handling of it.
		/// </remarks>
		internal event EventHandler<RoutedEventArgs>? MessageActivated;

		/// <summary>
		/// Targets a loaded row for its context menu, retaining an existing selection that includes it.
		/// </summary>
		/// <remarks>
		/// Right-clicking a row does not select it, so a multiple or whole-result selection survives until the menu opens.
		/// </remarks>
		/// <param name="source">The element under the pointer, typically the source of the context request.</param>
		/// <returns>The message on the targeted row, or null for a placeholder or an element outside the rows.</returns>
		internal IFolderEntry? SelectContextMessage (object source)
		{
			if (ContainerFromElement (source) is not ListBoxItem container)
				return null;

			var item = Messages.ItemFromContainer (container);
			var message = (item is ConversationRow thread ? thread.Message : item) as IFolderEntry;

			if (message != null && SelectedResult == null && !container.IsSelected) {
				ranges = [];
				anchor = Messages.IndexFromContainer (container);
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

		void OnJumpMenu (object? sender, RoutedEventArgs e)
		{
			JumpDate.SelectedDate ??= DateTime.Today;
			JumpPopup.IsOpen = true;
		}

		void OnJumpPreset (object? sender, RoutedEventArgs e)
		{
			var today = DateTime.Today;
			var first = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
			var day = ((Button) sender!).Tag switch {
				"Today" => today,
				"Yesterday" => today.AddDays (-1),
				"LastWeek" => today.AddDays (-1 - ((7 + (int) today.DayOfWeek - (int) first) % 7)),
				"LastMonth" => today.AddDays (-today.Day),
				"LastYear" => new DateTime (today.Year, 1, 1).AddDays (-1),
				_ => throw new InvalidOperationException ("Unknown jump destination.")
			};

			JumpPopup.IsOpen = false;
			JumpRequested?.Invoke (day);
		}

		void OnJumpDate (object? sender, RoutedEventArgs e)
		{
			if (JumpDate.SelectedDate is DateTime date) {
				JumpPopup.IsOpen = false;
				JumpRequested?.Invoke (date.Date);
			}
		}

		/// <summary>
		/// Scrolls to an absolute virtual result position without changing the selected message.
		/// </summary>
		/// <remarks>
		/// The row is placed at the top of the viewport using the panel's average row height.
		/// </remarks>
		/// <param name="index">Zero-based position in the currently bound result.</param>
		internal void JumpToPosition (int index)
		{
			TakeViewportControl (manual: false);
			if (FindScrollViewer () != null)
				ScrollToIndex (index);
			else
				Messages.ScrollIntoView (index);
		}

		/// <summary>
		/// Scrolls to a loaded message in conversation mode, expanding only ancestors that hide it.
		/// </summary>
		/// <param name="hit">Membership resolved from the current folder result.</param>
		/// <param name="position">Absolute position in that result before grouping.</param>
		internal void JumpToConversation (object hit, int position)
		{
			if (conversation is { } view) {
				int index = RevealConversationPosition (view, position);

				if (index >= 0) {
					view.List.Replace (index, view.Wrap (index, hit));
					JumpToPosition (index);
				}

				return;
			}

			var bound = source;
			var key = ConversationRow.Key (hit);

			if (RevealConversation (key) == null)
				return;

			TakeViewportControl (manual: false);
			QueueRestore (() => {
				if (source == bound && FindConversationRow (key) is { } item)
					Messages.ScrollIntoView (item);
			});
		}

		ConversationRow? FindConversationRow ((Guid Id, long Uid) key) =>
			Messages.Items.OfType<ConversationRow> ().FirstOrDefault (row => ConversationRow.Key (row.Message) == key);

		ConversationRow? RevealConversation ((Guid Id, long Uid) key)
		{
			if (!rebuildPending && FindConversationRow (key) is { } visible)
				return visible;

			var full = ConversationRow.Build (source!.Cast<object> ().ToArray (), [], IndentConversations, NewestRepliesFirst);
			int at = full.FindIndex (row => ConversationRow.Key (row.Message) == key);

			if (at < 0)
				return null;

			int depth = full[at].Depth;

			for (int i = at - 1; depth > 0 && i >= 0; i--) {
				if (full[i].Depth < depth) {
					collapsed.Remove (ConversationRow.Key (full[i].Message));
					depth = full[i].Depth;
				}
			}

			// This rebuild includes any queued collection changes. A second rebuild would
			// replace the selected container before the refreshed viewport is restored.
			rebuildPending = false;
			Rebuild (SelectedItem);
			return FindConversationRow (key);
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
			filterHits = null;
			ForgetFilterViewport ();
			filterQueryText = null;
			queryFilter = FolderFilter.All;
			ApplyFilter (FolderFilter.All);
		}

		void ApplyFilter (FolderFilter filter)
		{
			var label = filter switch {
				FolderFilter.All => Localization.MessageList.All,
				FolderFilter.Unread => Localization.MessageList.Unread,
				FolderFilter.Flagged => Localization.MessageList.Flagged,
				_ => throw new ArgumentOutOfRangeException (nameof (filter))
			};
			var description = string.Format (Localization.MessageList.FilterMessages, label);

			Filter = filter;
			FilterLabel.Text = filter == FolderFilter.All ? Localization.MessageList.Filter : label;
			ToolTip.SetTip (FilterButton, description);
			AutomationProperties.SetName (FilterButton, description);

			foreach (var item in FilterButton.ContextMenu!.Items.OfType<MenuItem> ())
				item.IsChecked = Equals (item.CommandParameter, filter);
		}

		void OnFilterMenu (object? sender, RoutedEventArgs e)
		{
			FilterButton.ContextMenu?.Open (FilterButton);
		}

		void OnChooseFilter (object? sender, RoutedEventArgs e)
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
				filterHits = null;
			}

			AbortRestore ();

			if (text != filterQueryText || (Filter == FolderFilter.All && queryFilter == FolderFilter.All))
				unfilteredOffset = null;
			else if (queryFilter == FolderFilter.All && Messages.ItemCount > 0)
				unfilteredOffset = TopIndex ();

			filterQueryText = text;
			queryFilter = Filter;
			userMovedViewport = false;
		}

		/// <summary>
		/// Carries selected memberships, never old list positions, across a filter preview and its replacement.
		/// </summary>
		/// <remarks>
		/// A numeric IMAP UID is meaningful only with its mailbox generation. For archive entries
		/// the folder UID distinguishes copies that share the same underlying message.
		/// </remarks>
		internal void RememberFilterSelection ()
		{
			var selected = CaptureSelectedMessages ();

			filterHits = selected.OfType<SearchHit> ().Select (hit => hit.Identity).ToHashSet ();
			filterSelection = selected.Where (item => item is not SearchHit and not InboxRow { Uid.Validity: not 0 }).Select (ConversationRow.Key).ToHashSet ();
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
			if (filterSelection == null || (filterSelection.Count == 0 && filterUids?.Count == 0 && filterIntervals.Count == 0 && filterHits is not { Count: > 0 }))
				return;

			int before = Messages.Selection.Count;
			bool previous = bindingFilter;

			bindingFilter = true;

			try {
				foreach (var item in items) {
					var message = item is ConversationRow thread ? thread.Message : item;

					if (message is IFolderEntry && (filterSelection.Contains (ConversationRow.Key (message)) ||
						(message is SearchHit hit && filterHits?.Contains (hit.Identity) == true) ||
						(message is InboxRow row && MatchesFilterSelection (row.Uid.Validity, row.Uid.Id)) ||
						(message is ArchiveRow local && MatchesFilterSelection (0, checked ((uint) local.Uid)))))
						SelectPresentRow (item);
				}
			} finally {
				bindingFilter = previous;
			}

			if (Messages.Selection.Count != before) {
				anchor = Messages.SelectedIndex;

				if (!bindingFilter && !updatingReadRow)
					MessageSelected?.Invoke ();
			}
		}

		void ForgetFilterViewport ()
		{
			AbortRestore ();
			unfilteredOffset = null;
			userMovedViewport = false;
		}

		void TakeViewportControl (bool manual = true)
		{
			AbortRestore ();

			if (conversation is { } view) {
				view.UnresolvedTop = null;
				view.RevealMoveNeighbor = false;
			}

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
		/// Requests deletion of the clicked message and its folded replies without selecting it.
		/// </summary>
		internal event Action<IFolderEntry>? RowDeleteRequested;

		/// <summary>
		/// Requests archiving the clicked message and its folded replies without selecting it.
		/// </summary>
		internal event Action<IFolderEntry>? RowArchiveRequested;

		/// <summary>
		/// Gets the entire selected result, including off-screen and collapsed messages, without loading any rows.
		/// </summary>
		/// <remarks>
		/// Use the result's readers to resolve the selection. Enumerating the list control's
		/// selected items would omit unloaded memberships and replies hidden by folds.
		/// </remarks>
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
				return ranges.Length == 0 ? Messages.Selection.Count : ranges.Sum (r => r.End - r.Start);
			}
		}

		/// <summary>
		/// Gets the selected runs of virtual positions, with exclusive end offsets, for batched commands.
		/// </summary>
		/// <remarks>
		/// Treat the array as read-only and pair it with the current <see cref="SelectableResult"/>.
		/// The same positions can identify different messages after a refresh or a change of sort order.
		/// </remarks>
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

		void SelectPresentRow (object? item)
		{
			int index = Messages.Items.IndexOf (item);

			if (index >= 0)
				Messages.Selection.Select (index);
		}

		void ToggleRowSelection (ListBoxItem container)
		{
			if (SelectedResult != null || container.Tag is not IFolderEntry)
				return;

			int index = Messages.IndexFromContainer (container);

			if (index < 0 || (source is VirtualMessageList list && SelectPosition (list, index, KeyModifiers.Control)))
				return;

			if (Messages.Selection.IsSelected (index))
				Messages.Selection.Deselect (index);
			else
				Messages.Selection.Select (index);
		}

		void OnMessagePointerPressed (object? sender, PointerPressedEventArgs e)
		{
			dragCandidate = null;

			var point = e.GetCurrentPoint (Messages);

			if (point.Properties.IsRightButtonPressed) {
				// Select at menu opening so the list doesn't collapse a multiple or full-result selection.
				if (ContainerFromElement (e.Source) != null)
					e.Handled = true;

				return;
			}

			if (point.Properties.IsLeftButtonPressed)
				OnMessageClick (e);
		}

		void OnMessageClick (PointerPressedEventArgs e)
		{
			TakeViewportControl ();

			if (ContainerFromElement (e.Source) is not ListBoxItem container)
				return;

			if (container.Content is VirtualMessageList.Placeholder slot) {
				// A placeholder can end a logical range, but is never a native selection or focus target.
				e.Handled = true;

				if (source == slot.Owner && e.KeyModifiers.HasFlag (KeyModifiers.Shift) &&
					(anchor >= 0 || Messages.SelectedIndex >= 0))
					SelectPosition (slot.Owner, slot.Index, e.KeyModifiers);

				return;
			}

			// Buttons and checkboxes on the row act without selecting it.
			for (var child = e.Source as Visual; child != null && child != container; child = child.GetVisualParent ()) {
				if (child is Button)
					return;
			}

			if (e.ClickCount == 2 && e.KeyModifiers == KeyModifiers.None &&
				ReferenceEquals (Messages.ItemFromContainer (container), Messages.SelectedItem) && SelectedItem is IFolderEntry) {
				MessageActivated?.Invoke (this, e);

				if (e.Handled)
					return;
			}

			if (e.ClickCount == 1 && e.Pointer.Type == PointerType.Mouse && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Control &&
				container.Tag is IFolderEntry message && MessageDragRequested != null) {
				dragCandidate = (container, message, e.GetPosition (Messages), e);
				deferDragClick = e.KeyModifiers == KeyModifiers.Control || SelectedResult != null || (container.IsSelected && SelectedCount > 1);

				if (deferDragClick) {
					e.Handled = true;
					container.Focus ();
					e.Pointer.Capture (container);
					return;
				}
			}

			if (source is not VirtualMessageList list)
				return;

			int index = Messages.IndexFromContainer (container);

			if (index >= 0 && SelectPosition (list, index, e.KeyModifiers)) {
				e.Handled = true;
				container.Focus ();
			}
		}

		(ListBoxItem Container, IFolderEntry Message, Point Point, PointerPressedEventArgs Press)? dragCandidate;
		bool deferDragClick;

		/// <summary>
		/// Requests an in-window filing drag once a loaded message row crosses the platform drag threshold.
		/// </summary>
		internal event Action<PointerPressedEventArgs>? MessageDragRequested;

		void SelectDragRow (ListBoxItem container)
		{
			int index = Messages.IndexFromContainer (container);

			SelectAllMessages.IsChecked = false;
			ranges = [];
			anchor = index;
			Messages.UnselectAll ();
			Messages.SelectedIndex = index;
		}

		void OnMessageDragMotion (object? sender, PointerEventArgs e)
		{
			if (dragCandidate is not { } drag || !e.GetCurrentPoint (Messages).Properties.IsLeftButtonPressed)
				return;

			var delta = e.GetPosition (Messages) - drag.Point;
			var size = this.GetPlatformSettings ()!.GetTapSize (PointerType.Mouse);

			if (Math.Abs (delta.X) < size.Width && Math.Abs (delta.Y) < size.Height)
				return;

			dragCandidate = null;

			if (deferDragClick)
				e.Pointer.Capture (null);

			if (!ReferenceEquals (drag.Container.Tag, drag.Message) || Messages.IndexFromContainer (drag.Container) < 0)
				return;

			if (!drag.Container.IsSelected && SelectedResult == null)
				SelectDragRow (drag.Container);

			e.Handled = true;
			// Avalonia 12 starts a drag from the press that began the gesture.
			MessageDragRequested?.Invoke (drag.Press);
		}

		void OnMessageDragRelease (object? sender, PointerReleasedEventArgs e)
		{
			var candidate = dragCandidate;

			dragCandidate = null;

			if (candidate is not { } drag || !deferDragClick)
				return;

			e.Pointer.Capture (null);
			e.Handled = true;

			if (!ReferenceEquals (drag.Container.Tag, drag.Message) ||
				ContainerFromElement (Messages.InputHitTest (e.GetPosition (Messages))) != drag.Container)
				return;

			if (e.KeyModifiers.HasFlag (KeyModifiers.Control))
				ToggleRowSelection (drag.Container);
			else
				SelectDragRow (drag.Container);
		}

		bool SelectPosition (VirtualMessageList list, int index, KeyModifiers modifiers)
		{
			bool extend = modifiers.HasFlag (KeyModifiers.Shift);
			bool toggle = modifiers.HasFlag (KeyModifiers.Control);
			int from = anchor >= 0 ? anchor : Messages.SelectedIndex;

			rangeEnd = index;

			if (extend && from >= 0) {
				var interval = (Start: Math.Min (from, index), End: Math.Max (from, index) + 1);
				var previous = ranges;

				if (toggle && previous.Length == 0)
					previous = Messages.Selection.SelectedIndexes.Select (i => (i, i + 1)).ToArray ();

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
						Messages.Selection.Select (pair.Key);
				}
			} finally {
				updatingReadRow = false;
			}

			// A provisional result has no resolver, but fully resident selections still have real identities.
			if ((selectableResult == null || SelectedCount == 1) && SelectedCount == Messages.Selection.Count)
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
		/// <remarks>
		/// For commands that apply to unloaded memberships, also check <see cref="SelectedResult"/>
		/// and <see cref="SelectedRanges"/> rather than inferring the selection size from the returned rows.
		/// </remarks>
		/// <returns>The underlying entries of selected, loaded rows, excluding placeholders and hidden replies.</returns>
		internal IFolderEntry[] CaptureSelectedMessages ()
		{
			return Messages.Selection.SelectedItems.Select (item => item is ConversationRow thread ? thread.Message : item)
				.OfType<IFolderEntry> ().ToArray ();
		}

		/// <summary>
		/// Gets the applicable read-state and follow-up commands without fetching any selected rows.
		/// </summary>
		/// <remarks>
		/// If part of a virtual selection is not resident, both actions in each pair might apply.
		/// </remarks>
		/// <returns>Whether marking read, marking unread, setting a flag and clearing a flag could each change the selection.</returns>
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

				if ((ConversationRow.StatusOf (item) & ConversationStatus.Flagged) != 0)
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
		/// <remarks>
		/// A bulk selection can include unloaded messages. Use this preview for display only,
		/// not as the complete list of memberships to delete.
		/// </remarks>
		/// <returns>The resident IMAP entries covered by the whole-result, range or explicit selection.</returns>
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
			ToolTip.SetTip (JumpButton, Localization.MessageList.ScrollToAReceivedDateWithoutChangingSelection);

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

			if (filterUids != null && (filterUids.Count > 0 || filterIntervals.Count > 0) && source is VirtualMessageList &&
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

				if (count > Messages.Selection.Count)
					ranges = matches.ToArray ();
			}

			if ((wasSelected || ranges.Length != 0) && !updatingReadRow && !bindingFilter)
				MessageSelected?.Invoke ();
		}

		void OnSelectAllMessages (object? sender, RoutedEventArgs e)
		{
			filterSelection = null;
			filterUids = null;
			filterHits = null;
			ranges = [];
			anchor = -1;

			if (Messages.SelectedIndex != -1)
				Messages.UnselectAll ();
			else
				MessageSelected?.Invoke ();
		}

		void OnToggleFavorite (object? sender, RoutedEventArgs e)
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
			string action = favorite == true ? string.Format (Localization.MessageList.RemoveFromFavorites, name) : string.Format (Localization.MessageList.AddToFavorites, name);

			FolderTitle.Text = name;
			ToolTip.SetTip (FolderTitle, name);
			FavoriteButton.IsChecked = favorite == true;
			FavoriteButton.IsVisible = favorite.HasValue;
			ToolTip.SetTip (FavoriteButton, action);
			AutomationProperties.SetName (FavoriteButton, action);
		}

		/// <summary>
		/// Displays search feedback alongside the results; null hides the notice without changing selection.
		/// </summary>
		/// <param name="text">The progress, completion, or error message, or null to hide it.</param>
		/// <param name="busy">Whether to show the indeterminate progress bar with the message.</param>
		/// <param name="details">Folder and account errors for a partial search, or null to clear the details.</param>
		internal void SetSearchFeedback (string? text, bool busy = false, string? details = null)
		{
			SearchFeedbackText.Text = text;
			SearchDetails.IsExpanded = false;
			SearchDetails.IsVisible = details != null;
			SearchDetailsText.Text = details;
			SearchActivity.IsVisible = busy;
			SearchFeedback.IsVisible = text != null;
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
			return CaptureLoadedPage (TopIndex (), pageSize);
		}

		object[] CaptureLoadedPage (int first, int pageSize)
		{
			int count = Math.Min (pageSize, Messages.ItemCount - first);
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

		/// <summary>
		/// Identifies whether message rows show the To addresses instead of the sender.
		/// </summary>
		public static readonly StyledProperty<bool> ShowRecipientsProperty =
			AvaloniaProperty.Register<MessageListView, bool> (nameof (ShowRecipients));

		/// <summary>
		/// Gets whether the active folder displays recipients.
		/// </summary>
		/// <value>True to display and sort the address column by To rather than From.</value>
		public bool ShowRecipients => GetValue (ShowRecipientsProperty);

		bool NewestRepliesFirst => Descending && SortField is MailSortField.Date or MailSortField.Index;

		static bool DefaultDescending (MailSortField field)
		{
			return field is MailSortField.Index or MailSortField.Date or MailSortField.Size or MailSortField.Importance;
		}

		static string SortFieldLabel (MailSortField field)
		{
			return field switch {
				MailSortField.Date => Localization.MessageList.Date,
				MailSortField.From => Localization.MessageList.From,
				MailSortField.To => Localization.MessageList.To,
				MailSortField.Subject => Localization.MessageList.Subject,
				MailSortField.Index => Localization.MessageList.Index,
				MailSortField.Size => Localization.MessageList.Size,
				MailSortField.Importance => Localization.MessageList.Importance,
				_ => throw new ArgumentOutOfRangeException (nameof (field))
			};
		}

		MailSortField ColumnField (Button column)
		{
			return column.Tag switch {
				"Received" => MailSortField.Date,
				"Subject" => MailSortField.Subject,
				"From" => ShowRecipients ? MailSortField.To : MailSortField.From,
				_ => throw new InvalidOperationException ("Unknown message column.")
			};
		}

		void OnColumnClick (object? sender, RoutedEventArgs e)
		{
			var field = ColumnField ((Button) sender!);

			SetSort (field, field == SortField ? !Descending : DefaultDescending (field));
		}

		void OnSortMenu (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageListView.SortMenu");
			var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
			menu.Items.Add (new MenuItem { Header = Localization.MessageList.SortBy, IsEnabled = false });

			foreach (var field in Enum.GetValues<MailSortField> ()) {
				if (field == MailSortField.Index && sortFolder == FolderSortPreference.UnifiedInbox)
					continue;

				if (field == (ShowRecipients ? MailSortField.From : MailSortField.To))
					continue;

				var item = new MenuItem { Header = SortFieldLabel (field), ToggleType = MenuItemToggleType.CheckBox, IsChecked = field == SortField };

				item.Click += (_, _) => {
					if (field != SortField)
						SetSort (field, DefaultDescending (field));
				};

				menu.Items.Add (item);
			}

			menu.Items.Add (new Separator ());
			menu.Items.Add (new MenuItem { Header = Localization.MessageList.SortOrder, IsEnabled = false });

			string asc, desc;

			switch (SortField) {
			case MailSortField.Index:
				(asc, desc) = (Localization.MessageList.FirstAddedOnTop, Localization.MessageList.LastAddedOnTop);
				break;
			case MailSortField.Date:
				(asc, desc) = (Localization.MessageList.OldestOnTop, Localization.MessageList.NewestOnTop);
				break;
			case MailSortField.Size:
				(asc, desc) = (Localization.MessageList.SmallestOnTop, Localization.MessageList.LargestOnTop);
				break;
			case MailSortField.Importance:
				(asc, desc) = (Localization.MessageList.LowestOnTop, Localization.MessageList.HighestOnTop);
				break;
			default:
				(asc, desc) = (Localization.MessageList.AZ, Localization.MessageList.ZA);
				break;
			}

			bool highestFirst = SortField == MailSortField.Importance;

			foreach (var reverse in new[] { highestFirst, !highestFirst }) {
				var item = new MenuItem { Header = reverse ? desc : asc, ToggleType = MenuItemToggleType.CheckBox, IsChecked = reverse == Descending };

				item.Click += (_, _) => { if (reverse != Descending)
					SetSort (SortField, reverse); };
				menu.Items.Add (item);
			}

			menu.Items.Add (new Separator ());

			var useDefault = new MenuItem { Header = Localization.MessageList.UseFolderDefault, IsEnabled = hasExplicitSort };
			useDefault.Click += (_, _) => SetSort (null, true);
			menu.Items.Add (useDefault);

			if (belowLayout && proportions.HasValue) {
				menu.Items.Add (new Separator ());

				var reset = new MenuItem { Header = Localization.MessageList.ResetColumnWidths };

				reset.Click += (_, _) => {
					using var action = ActionTiming.Begin ("list.reset-column-widths");

					proportions = null;
					SaveColumnWidths ();
					SizeColumns (FindScrollViewer ()?.Viewport.Width ?? 0);
				};

				menu.Items.Add (reset);
			}

			SortButton.ContextMenu = menu;
			menu.Open (SortButton);
		}

		void SetSort (MailSortField? field, bool descending)
		{
			using var action = ActionTiming.Begin ("MessageListView.SetSort");

			if (!filterBeforeSavedSearch.HasValue) {
				try {
					sortFolder.Save (Preferences.User, field, descending);
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
					Trace.TraceWarning ("Cannot save message sort preference: {0}", ex.Message);
				}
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
		/// <param name="showRecipients">Show and sort by To rather than From in outgoing folders.</param>
		internal void SetSortFolder (FolderSortPreference folder, bool showRecipients = false)
		{
			sortFolder = folder;

			SetValue (ShowRecipientsProperty, showRecipients);

			var sort = folder.Read (Preferences.User);

			hasExplicitSort = sort.HasValue;

			var field = sort?.Field ?? folder.DefaultField;

			if (field is MailSortField.From or MailSortField.To)
				field = showRecipients ? MailSortField.To : MailSortField.From;

			ApplySort (field, sort?.Descending ?? true);
		}

		/// <summary>
		/// Applies a saved filter and ordering without writing them to the source folder's preferences or starting a query.
		/// </summary>
		internal void ApplySavedSearch (SavedSearch saved)
		{
			filterBeforeSavedSearch = Filter;
			ResetFilter ();
			ApplyFilter (saved.Filter);
			hasExplicitSort = true;
			ApplySort (saved.Field, saved.Descending);
		}

		/// <summary>
		/// Restores the folder's previous filter and ordering if a saved search temporarily replaced them.
		/// </summary>
		internal void RestoreFolderView ()
		{
			if (filterBeforeSavedSearch is not { } filter)
				return;

			filterBeforeSavedSearch = null;
			ResetFilter ();
			ApplyFilter (filter);
			SetSortFolder (sortFolder, ShowRecipients);
		}

		void ApplySort (MailSortField field, bool descending)
		{
			if (field == MailSortField.Index && sortFolder == FolderSortPreference.UnifiedInbox)
				field = MailSortField.Date;

			if (field != SortField || descending != Descending)
				ForgetFilterViewport ();

			SortField = field;
			QueueDateHeaders ();
			Descending = descending;
			UpdateSortIndicator ();
			SortLabel.Text = string.Format (Localization.MessageList.By, SortFieldLabel (field));
			SortGlyph.RenderTransform = new ScaleTransform (1, descending ? 1 : -1);

			var description = string.Format (descending ? Localization.MessageList.SortDescending : Localization.MessageList.SortAscending, SortFieldLabel (field));

			ToolTip.SetTip (SortButton, description);
			AutomationProperties.SetName (SortButton, description);
		}

		void UpdateSortIndicator ()
		{
			foreach (var column in new[] { FromHeader, SubjectHeader, ReceivedHeader }) {
				var field = ColumnField (column);
				var header = field == MailSortField.Date ? Localization.MessageList.Received : SortFieldLabel (field);

				column.Content = field != SortField ? header : Descending ? header + " ▾" : header + " ▴";
			}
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
				_ = StopConversationView ();

				bindingFilter = filterSelection != null;
				AbortRestore ();

				if (userMovedViewport && unfilteredOffset.HasValue && source != null)
					unfilteredOffset = TopIndex ();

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
					if (!IsVirtual && source is INotifyCollectionChanged current)
						current.CollectionChanged += OnRowsChanged;

					// A collapsed thread must never turn a single-folder UID action into a multi-folder edit.
					Messages.ItemsSource = threaded && source != null && source is not SearchHit[] && !IsVirtual ? ConversationRow.Build (source.Cast<object> ().ToArray (), collapsed, IndentConversations, NewestRepliesFirst, openRoots: []) : source;

					if (source is VirtualMessageList list)
						list.CollectionChanged += OnVirtualRowChanged;

					RestoreFilterSelection (source is VirtualMessageList virtualList ? virtualList.ResidentRows : (IEnumerable) Messages.Items);

					if (Filter == FolderFilter.All && value != null && unfilteredOffset is double offset)
						QueueRestore (() => ScrollToIndex ((int) offset));
				} finally {
					bindingFilter = false;
					previous?.Dispose ();
				}

				if (filterSelection != null && !updatingReadRow)
					MessageSelected?.Invoke ();
			}
		}

		/// <summary>
		/// Replaces cached cross-folder hits with the merged result, retaining selected copies by source and membership.
		/// </summary>
		internal void ShowSearchHits (SearchHit[] matches)
		{
			if (source is SearchHit[] && filterSelection == null && Messages.Selection.Count > 0)
				RememberFilterSelection ();

			ItemsSource = matches;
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
			var oldBranch = CollapsedSelection;
			updatingReadRow = true;

			try {
				object? item;

				bind ();

				if (index is int position && conversation is { } view) {
					int representative = view.Layout?.VisibleRepresentative (view.Collapsed, position, view.Indented) ?? position;

					item = view.List.ResidentPositions.GetValueOrDefault (view.Index (representative));

					if (representative != position && item is ConversationRow { Expanded: false, Message: InboxRow root })
						selected = root;
				} else {
					item = index is int slot ? Messages.Items[slot] :
						Messages.Items.OfType<ConversationRow> ().FirstOrDefault (row => row.Message is InboxRow hit &&
							(hit.Key == selected.Key || row.Members?.OfType<InboxRow> ().Any (member => member.Key == selected.Key) == true));

					if (item is ConversationRow { Members: not null, Message: InboxRow parent })
						selected = parent;
				}

				var message = item is ConversationRow thread ? thread.Message : item;

				if (message is not InboxRow match || match.Key != selected.Key) {
					if (!previous)
						MessageSelected?.Invoke ();
					return;
				}

				Messages.SelectedItem = item;
				anchor = Messages.SelectedIndex;
				var bound = source;

				if (!previous && (oldBranch != null || CollapsedSelection != null))
					ConversationMembersChanged?.Invoke ();

				QueueRestore (() => {
					if (source == bound && SelectedItem is InboxRow current && current.Key == selected.Key && Messages.SelectedItem is { } row)
						Messages.ScrollIntoView (row);
				});
			} finally {
				updatingReadRow = previous;
			}
		}

		/// <summary>
		/// Captures the adjacent visible row's backing position before a move changes the projection.
		/// </summary>
		/// <returns>The visible index and original result position, or null if there is no neighbor.</returns>
		internal (int Index, int Position)? CaptureMoveNeighborSlot (AfterMove action)
		{
			if (action == AfterMove.None || SelectedItem == null || SelectedResult != null)
				return null;

			int index = Messages.SelectedIndex + (action == AfterMove.Next ? 1 : -1);

			return (uint) index < (uint) Messages.ItemCount ? (index, conversation?.Position (index) ?? index) : null;
		}

		/// <summary>
		/// Captures the adjacent visible membership before a move changes the list.
		/// </summary>
		/// <remarks>
		/// Capture does not load pages. Invoke the returned reader on the caller's folder queue
		/// before the move so an unloaded neighbor can be resolved against the original snapshot.
		/// </remarks>
		/// <param name="action">Whether to open the next or previous visible message, or neither.</param>
		/// <returns>A reader for the neighbor's UID, or null when there is no applicable neighbor or reader. The reader returns null if it cannot resolve exactly one UID.</returns>
		internal Func<IMailFolder, CancellationToken, Task<UniqueId?>>? CaptureMoveNeighbor (AfterMove action)
		{
			if (CaptureMoveNeighborSlot (action) is not { } slot)
				return null;

			var item = source is VirtualMessageList list ? list.ResidentPositions.GetValueOrDefault (slot.Index) : Messages.Items[slot.Index];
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
				var ids = await read (folder, slot.Position, 1, cancellationToken);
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
		/// Selects and scrolls to a verified membership in the current result.
		/// </summary>
		/// <remarks>
		/// A conversation projection may need to unfold ancestors before selecting the message.
		/// Its display index need not match its position in the folder snapshot.
		/// </remarks>
		/// <param name="index">Zero-based backing position before grouping.</param>
		/// <param name="hit">Verified summary or folder-qualified hit at that position.</param>
		/// <param name="expand">Expand the target itself so the reader opens that message rather than the newest reply.</param>
		/// <returns>True if the row became the sole selection.</returns>
		internal bool OpenResultRow (int index, object hit, bool expand = false)
		{
			object? item;

			if (expand)
				TakeViewportControl ();

			SelectAllMessages.IsChecked = false;
			ranges = [];

			if (Messages.Selection.Count > 1)
				Messages.UnselectAll ();

			if (conversation is { } view) {
				int visible = RevealConversationPosition (view, index);

				if (visible < 0)
					return false;

				item = view.Wrap (visible, hit);
				view.List.Replace (visible, item);
				view.RevealMoveNeighbor = ConversationIncomplete;
			} else if (source is VirtualMessageList list) {
				list.Replace (index, hit);
				item = hit;
			} else if (threaded && source is not SearchHit[]) {
				item = RevealConversation (ConversationRow.Key (hit));
			} else {
				item = (uint) index < (uint) Messages.ItemCount ? Messages.Items[index] : null;

				if (item == null || ConversationRow.Key (item) != ConversationRow.Key (hit))
					return false;
			}

			if (expand && item is ConversationRow { Expanded: false, HasReplies: true } branch) {
				ToggleReplies (branch);
				item = conversation is { } projection ? projection.List.ResidentPositions.GetValueOrDefault (projection.Index (index)) :
					FindConversationRow (ConversationRow.Key (hit));
			}

			if (item != null) {
				Messages.SelectedItem = item;

				// A provisional, unthreaded position can be several screens away
				// from the same message in the conversation view.
				if (conversation is not { RevealMoveNeighbor: true, UnresolvedTop: not null })
					QueueViewportRestore (restorePending ? pendingAnchor : null, Messages.SelectedIndex);
			}

			return item != null && ReferenceEquals (Messages.SelectedItem, item);
		}

		void ShowArrivalCount (int count)
		{
			unseenArrivals = count;
			NewMessages.IsVisible = count != 0;
			NewMessages.Content = Plural.Format (nameof (Localization.Counts.NewMessagesOther), count);
		}

		void OnJumpToArrivals (object? sender, RoutedEventArgs e)
		{
			var viewer = FindScrollViewer ();

			TakeViewportControl ();

			if (viewer == null)
				return;

			if (Descending)
				viewer.Offset = new Vector (viewer.Offset.X, 0);
			else
				viewer.ScrollToEnd ();

			ShowArrivalCount (0);
		}

		/// <summary>
		/// Installs a proven append-only successor with its newest summaries already loaded,
		/// retaining the same selected messages and viewport.
		/// </summary>
		/// <remarks>
		/// The existing virtual list must describe the unchanged UID prefix. Descending order shifts
		/// old indexes by the arrival count. A previous select-all covers only the original messages.
		/// </remarks>
		/// <param name="result">The extended mailbox-order snapshot.</param>
		/// <param name="descending">True when the new messages precede the old rows in display order.</param>
		/// <param name="arrivals">New summaries keyed by their zero-based positions in the extended result.</param>
		/// <param name="install">Binds the replacement list using the combined, repositioned resident rows before selection is restored.</param>
		internal void ShowAppendedResult (FolderResult result, bool descending, IReadOnlyDictionary<int, object> arrivals,
			Action<IReadOnlyDictionary<int, object>> install)
		{
			var old = (VirtualMessageList) source!;
			var viewer = FindScrollViewer ();
			double estimate = RowEstimate ();
			double top = viewer?.Offset.Y ?? 0;
			bool atNewest = descending ? top <= 0 : top >= (viewer?.ScrollBarMaximum.Y ?? 0) - 1;
			int added = result.Count - old.Count;
			int shift = descending ? added : 0;
			int notice = atNewest ? 0 : unseenArrivals + added;
			int oldAnchor = anchor, oldEnd = rangeEnd, oldArrow = pendingArrowIndex;
			var explicitRows = Messages.Selection.SelectedIndexes.ToArray ();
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
					foreach (var index in explicitRows)
						Messages.Selection.Select (index + shift);
				} else {
					foreach (var pair in seed.Where (p => IncludesPosition (p.Key)))
						Messages.Selection.Select (pair.Key);
				}

				anchor = oldAnchor < 0 ? -1 : oldAnchor + shift;
				rangeEnd = oldEnd < 0 ? -1 : oldEnd + shift;
				pendingArrowIndex = oldArrow < 0 ? -1 : oldArrow + shift;

				// Shift by the arrivals' estimated height so the same messages stay in view.
				if (atNewest && !descending)
					viewer?.ScrollToEnd ();
				else if (viewer != null)
					viewer.Offset = new Vector (viewer.Offset.X, atNewest ? 0 : top + shift * estimate);

				ShowArrivalCount (notice);
			} finally {
				updatingReadRow = false;
			}
		}

		/// <summary>
		/// Gets whether the conversation projection is enabled.
		/// </summary>
		/// <remarks>
		/// Large results initially use sort order until a background pass groups their references.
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
		/// This tests the source type, not whether the panel is recycling item containers.
		/// </remarks>
		/// <value>True for a virtual message list.</value>
		internal bool IsVirtual {
			get {
				return source is VirtualMessageList || conversation != null;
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
		/// <param name="combined">Keep cross-mailbox rows flat even when conversation grouping is enabled.</param>
		/// <exception cref="InvalidOperationException">
		/// Conversation mode is enabled for a single mailbox.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The result count is negative.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The range loader or error callback is null.
		/// </exception>
		internal void SetVirtualSource (int count, Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> loadRange, Action<Exception> reportError, Action firstPage,
			IReadOnlyDictionary<int, object>? initialRows = null,
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>>? readCached = null, bool combined = false)
		{
			if (threaded && !combined)
				throw new InvalidOperationException ("A threaded list requires an incremental source.");

			bool ready = count == 0 || initialRows is { Count: > 0 };
			var list = new VirtualMessageList (Dispatcher.UIThread, count, loadRange, reportError,
				() => ranges.Length > 0 ? [] : Messages.Selection.SelectedItems.OfType<object> ().ToHashSet (ReferenceEqualityComparer.Instance), ready ? null : firstPage, initialRows, readCached);

			ItemsSource = list;

			if (ready)
				firstPage ();

			var (first, visible) = ViewportRows ();
			list.SetViewport (first, visible);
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
			Dispatcher.UIThread.Post (() => {
				if (!rebuildPending)
					return;

				rebuildPending = false;

				if (threaded)
					Rebuild (SelectedItem, summariesChanged: true);
			});
		}

		void Rebuild (object? selected, bool summariesChanged = false)
		{
			if (conversation != null)
				return;

			double estimate = RowEstimate ();
			int top = TopIndex ();
			var previousBranch = summariesChanged ? CollapsedSelection : null;

			(Guid Id, long Uid)? anchor = top > 0 && top < Messages.ItemCount && Messages.Items[top] is ConversationRow first ? ConversationRow.Key (first.Message) : null;

			updatingReadRow = true;

			try {
				if (threaded && source != null && source is not SearchHit[]) {
					var selectedKeys = CaptureSelectedMessages ().Select (item => ConversationRow.Key (item)).ToHashSet ();
					var roots = summariesChanged && collapsed.Count > 0 ? Messages.Items.OfType<ConversationRow> ()
						.Where (row => row.Depth == 0 && !row.Expanded).Select (row => ConversationRow.Key (row.Message)).ToHashSet () : null;
					var openRoots = Messages.Items.OfType<ConversationRow> ().Where (row => row.Depth == 0 && row.HasReplies &&
						!collapsed.Contains (ConversationRow.Key (row.Message))).Select (row => ConversationRow.Key (row.Message)).ToHashSet ();
					var visible = ConversationRow.Build (source.Cast<object> ().ToArray (), collapsed, IndentConversations, NewestRepliesFirst, roots, openRoots);

					Messages.ItemsSource = visible;

					if (selected != null) {
						var key = ConversationRow.Key (selected);

						Messages.SelectedItem = visible.Find (row => ConversationRow.Key (row.Message) == key) ??
							(!summariesChanged ? null : visible.Find (row => row.Members?.Any (m => ConversationRow.Key (m) == key) == true));
					}

					if (Messages.SelectionMode != SelectionMode.Single && selectedKeys.Count > 1) {
						for (int i = 0; i < visible.Count; i++) {
							if (selectedKeys.Contains (ConversationRow.Key (visible[i].Message)))
								Messages.Selection.Select (i);
						}
					}

					if (restorePending && pendingAnchor.HasValue)
						QueueViewportRestore (pendingAnchor);
					else if (anchor.HasValue && visible.FindIndex (row => ConversationRow.Key (row.Message) == anchor) is int index && index >= 0)
						ScrollToIndex (index, estimate);

					RestoreFilterSelection (visible);
				} else {
					Messages.ItemsSource = source;
					Messages.SelectedItem = selected;
				}
			} finally {
				updatingReadRow = false;
			}

			if (previousBranch?.Members is { } before && CollapsedSelection?.Members is { } after &&
				!before.Select (ConversationRow.Key).SequenceEqual (after.Select (ConversationRow.Key)))
				ConversationMembersChanged?.Invoke ();
			else if (summariesChanged && previousBranch == null && CollapsedSelection != null)
				ConversationMembersChanged?.Invoke ();
		}

		/// <summary>
		/// Switches between the flat list and conversation presentation.
		/// </summary>
		/// <remarks>
		/// Changing modes discards a virtual source so the host can supply the appropriate projection.
		/// </remarks>
		/// <param name="enabled">Whether to group messages into conversations.</param>
		internal void SetThreaded (bool enabled)
		{
			if (enabled != threaded)
				ForgetFilterViewport ();

			if (enabled != threaded && IsVirtual)
				ItemsSource = null;

			var selected = SelectedItem;
			threaded = enabled;
			QueueDateHeaders ();
			SetLayout (belowLayout);

			if (!IsVirtual)
				Rebuild (selected);
		}

		/// <summary>
		/// Gets the root of the single selected conversation if it has replies, without loading any messages.
		/// </summary>
		/// <value>The loaded root with replies, or null if the selection is not a single threaded row or the path to its root is unavailable.</value>
		internal ConversationRow? SelectedConversationRoot {
			get {
				if (!threaded || SelectedCount != 1 || Messages.SelectedItem is not ConversationRow row)
					return null;

				for (int index = Messages.SelectedIndex; row.Depth > 0 && index > 0;)
					if (Messages.Items[--index] is ConversationRow ancestor)
						row = ancestor;
					else
						return null;

				return row.HasReplies ? row : null;
			}
		}

		/// <summary>
		/// Expands or collapses the selected conversation, selecting its root if the selected reply becomes hidden.
		/// </summary>
		internal void ToggleSelectedConversation ()
		{
			if (SelectedConversationRoot is { } row)
				ToggleReplies (row);
		}

		void OnDisclosure (Button button)
		{
			using var action = ActionTiming.Begin ("MessageListView.Disclosure");

			if (button.DataContext is ConversationRow row)
				ToggleReplies (row);
		}

		void ToggleReplies (ConversationRow row)
		{
			if (conversation is { Layout: not null } view) {
				int index = view.List.IndexOf (row);

				if (index < 0)
					return;

				int position = view.Position (index);
				bool hidesSelected = false;

				if (!view.Collapsed.Remove (position)) {
					view.Collapsed.Add (position);

					int selectedIndex = Messages.SelectedIndex;

					if (selectedIndex > index) {
						int i = index + 1;

						while (i <= selectedIndex && view.NodeAt (i).Depth > row.Depth)
							i++;

						hidesSelected = i > selectedIndex;
					}
				}

				ReprojectConversation (view, hidesSelected ? position : null);

				if (hidesSelected || SelectedItem is IFolderEntry selectedRow && ConversationRow.Key (selectedRow) == ConversationRow.Key (row.Message))
					MessageSelected?.Invoke ();

				return;
			}

			var selected = SelectedItem;
			var key = ConversationRow.Key (row.Message);

			if (!collapsed.Add (key))
				collapsed.Remove (key);

			Rebuild (selected);

			if (selected != null && SelectedItem == null)
				Messages.SelectedItem = Messages.Items.Cast<ConversationRow> ().First (r => ConversationRow.Key (r.Message) == key);
			else if (selected is IFolderEntry entry && ConversationRow.Key (entry) == key)
				MessageSelected?.Invoke ();
		}

		void OnMessageKeyDown (object? sender, KeyEventArgs e)
		{
			// Avalonia doesn't flag auto-repeat, so a second key-down before the key-up counts as a repeat.
			bool repeat = e.Key == heldKey;
			var modifiers = e.KeyModifiers;

			heldKey = e.Key;

			if (e.Key == Key.Space && modifiers == KeyModifiers.None && e.Source is ListBoxItem container &&
				GetValue (ListSenderDisplayProperty) is SenderDisplay.Checkboxes) {
				e.Handled = true;

				if (!repeat)
					ToggleRowSelection (container);

				return;
			}

			if (e.Key == Key.Enter && !repeat && modifiers == KeyModifiers.None &&
				e.Source is ListBoxItem && SelectedItem is IFolderEntry) {
				MessageActivated?.Invoke (this, e);

				if (e.Handled)
					return;
			}

			if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Space)
				TakeViewportControl ();

			if (e.Key == Key.Delete && modifiers == KeyModifiers.None) {
				e.Handled = true;

				if (!repeat)
					DeleteRequested?.Invoke ();

				return;
			}

			if (e.Key == Key.A && modifiers == KeyModifiers.Control) {
				e.Handled = true;

				if (SelectAllMessages.IsEnabled) {
					SelectAllMessages.IsChecked = true;
					OnSelectAllMessages (sender, e);
				}

				return;
			}

			int previous = pendingArrowIndex;

			pendingArrowIndex = -1;

			if (source is VirtualMessageList virtualRows && (ranges.Length > 0 || modifiers.HasFlag (KeyModifiers.Shift)) &&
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

				if (SelectPosition (virtualRows, target, modifiers)) {
					Messages.ScrollIntoView (target);
					e.Handled = true;
					return;
				}
			}

			if (e.Key is Key.PageDown or Key.PageUp or Key.Space) {
				ranges = [];
				anchor = -1;
			}

			if (source is not VirtualMessageList list || Messages.SelectedIndex < 0 ||
				modifiers != KeyModifiers.None || e.Key is not (Key.Up or Key.Down))
				return;

			int next = Messages.SelectedIndex + (e.Key == Key.Down ? 1 : -1);

			if ((uint) next >= (uint) list.Count || list[next] is not VirtualMessageList.Placeholder)
				return;

			// Don't let key repeat move focus through recycled placeholder containers.
			e.Handled = true;
			pendingArrowIndex = next;

			if (previous != next)
				Messages.ScrollIntoView (next);
		}

		void OnVirtualRowChanged (object? sender, NotifyCollectionChangedEventArgs e)
		{
			if (e.NewItems != null)
				RestoreFilterSelection (e.NewItems);

			if (IncludesPosition (e.NewStartingIndex) && e.NewItems?[0] is IFolderEntry)
				Messages.Selection.Select (e.NewStartingIndex);

			int index = pendingArrowIndex;

			if (index < 0 || e.NewStartingIndex != index || e.NewItems?[0] is VirtualMessageList.Placeholder)
				return;

			// Replace can invalidate the item container until the panel's next layout pass.
			Dispatcher.UIThread.Post (() => {
				if (source != sender || pendingArrowIndex != index)
					return;

				pendingArrowIndex = -1;

				if (Messages.IsKeyboardFocusWithin && Math.Abs (Messages.SelectedIndex - index) == 1 &&
					Messages.ContainerFromIndex (index) is ListBoxItem container) {
					Messages.SelectedIndex = index;
					container.Focus ();
				}
			}, DispatcherPriority.Loaded);
		}

		void OnSelect (object? sender, SelectionChangedEventArgs e)
		{
			int version = ++selectionVersion;
			pendingArrowIndex = -1;

			if (updatingReadRow || bindingFilter || ranges.Length > 0)
				return;

			if ((conversation?.List ?? source as VirtualMessageList) is { } list && e.AddedItems.OfType<VirtualMessageList.Placeholder> ().Any ()) {
				// SelectionChanged can expose live collections. Undo this native selection only
				// after Avalonia finishes notifying its listeners, unless a newer selection wins.
				var added = e.AddedItems.Cast<object> ().Select (list.IndexOf).Where (i => i >= 0).ToArray ();
				var removed = e.RemovedItems.Cast<object> ().Where (item => item is IFolderEntry or ConversationRow).ToArray ();

				Dispatcher.UIThread.Post (() => {
					if (version != selectionVersion || (source != list && conversation?.List != list) || ranges.Length != 0)
						return;

					updatingReadRow = true;

					try {
						foreach (int index in added)
							Messages.Selection.Deselect (index);

						foreach (var item in removed)
							SelectPresentRow (item);
					} finally {
						updatingReadRow = false;
					}
				});

				return;
			}

			if (Messages.Selection.Count == 1)
				anchor = Messages.SelectedIndex;

			if (Messages.SelectedIndex >= 0)
				SelectAllMessages.IsChecked = false;

			if (filterSelection != null)
				RememberFilterSelection ();

			MessageSelected?.Invoke ();
		}

		void OnMessageScroll (object? sender, ScrollChangedEventArgs e)
		{
			var viewer = FindScrollViewer ();

			if (viewer == null || e.Source != viewer)
				return;

			if (belowLayout && e.ViewportDelta.X != 0)
				SizeColumns (viewer.Viewport.Width);

			if (Messages.ItemsSource is VirtualMessageList) {
				if (unseenArrivals > 0 && e.OffsetDelta.Y != 0 &&
					(Descending ? viewer.Offset.Y <= 0 : viewer.Offset.Y + viewer.Viewport.Height >= viewer.Extent.Height - 1))
					ShowArrivalCount (0);

				return;
			}

			if (viewer.Viewport.Height > 0 && viewer.Offset.Y + viewer.Viewport.Height + 3 * RowEstimate () >= viewer.Extent.Height)
				MoreRequested?.Invoke ();
		}

		void SizeColumns (double viewport)
		{
			if (!belowLayout || viewport <= 0)
				return;

			if (proportions is { } p) {
				double min = Math.Min (48, viewport / 3);
				double senderWidth = Math.Clamp (viewport * p.From, min, Math.Max (min, viewport - 2 * min));
				double dateWidth = Math.Clamp (viewport * p.Received, min, Math.Max (min, viewport - senderWidth - min));

				SetColumnWidths (viewport, senderWidth, dateWidth);

				return;
			}

			// Reserve room for every weekday without measuring individual message rows.
			var typeface = new Typeface (Messages.FontFamily, FontStyle.Normal, FontWeight.Bold);
			var culture = CultureInfo.CurrentCulture;
			var start = new DateTime (2026, 12, 1, 11, 58, 0);
			double widest = 0;

			for (int i = 0; i < 15; i++) {
				var stamp = start.AddHours (12 * i);
				var text = ReceivedDateFormatter.Format (stamp, stamp.AddDays (i == 14 ? 7 : 1), culture, ReceivedDatePattern, ReceivedTimePattern);
				var sample = new FormattedText (text, culture, FlowDirection.LeftToRight, typeface, Messages.FontSize, null);

				widest = Math.Max (widest, sample.WidthIncludingTrailingWhitespace);
			}

			// The cell margins match the 6-unit padding on each side of a table cell.
			double date = Math.Min (Math.Ceiling (widest) + 16, Math.Floor (viewport / 3));
			double from = Math.Min (300, Math.Floor ((viewport - date) / 3));

			SetColumnWidths (viewport, from, date);
		}

		void SetColumnWidths (double viewport, double from, double date)
		{
			columnWidths[0] = from;
			columnWidths[1] = viewport - from - date;
			columnWidths[2] = date;
			ColumnsChanged?.Invoke ();
		}

		/// <summary>
		/// Finds the resident copy of an IMAP membership even if paging replaced the original row.
		/// </summary>
		/// <param name="remote">The previously captured summary whose membership to locate.</param>
		/// <returns>The loaded row matching the cache key, UID and UIDVALIDITY, or null if no such row is resident.</returns>
		internal InboxRow? FindLoadedInboxRow (InboxRow remote)
		{
			var loaded = source is VirtualMessageList list ? list.ResidentRows : source;

			return loaded?.OfType<InboxRow> ().FirstOrDefault (item => item.Key == remote.Key &&
				item.Uid == remote.Uid && item.Uid.Validity == remote.Uid.Validity);
		}

		/// <summary>
		/// Captures displayed IMAP memberships without materializing any virtual pages.
		/// </summary>
		/// <returns>A snapshot of the loaded IMAP row references, including any resident offscreen rows.</returns>
		internal InboxRow[] CaptureLoadedInboxRows ()
		{
			var loaded = source is VirtualMessageList list ? list.ResidentRows : source;

			return loaded?.OfType<InboxRow> ().ToArray () ?? [];
		}

		/// <summary>
		/// Updates resident archive rows from a committed UID batch without replacing the result or its selection.
		/// </summary>
		/// <remarks>
		/// Only the numeric UID is used for local matching. The caller must supply memberships
		/// from the displayed folder, not archive-wide message IDs or UIDs from another folder.
		/// </remarks>
		/// <param name="ids">Local folder membership UIDs whose read-state changes were committed.</param>
		/// <param name="unread">True to show the messages as unread, false to show them as read.</param>
		internal void SetArchiveRowsUnread (UniqueId[] ids, bool unread)
		{
			var keys = ids.Select (uid => (long) uid.Id).ToHashSet ();
			var loaded = source is VirtualMessageList list ? list.ResidentRows : source;

			foreach (var id in ids)
				UpdateConversationStatus (new UniqueId (id.Id), unread: unread);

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
		/// Applies committed follow-up flags to resident archive rows and the conversation status index.
		/// </summary>
		/// <param name="ids">Membership UIDs from the displayed local folder, including any hidden replies.</param>
		/// <param name="flagged">True to show the follow-up flag, false to clear it.</param>
		internal void SetArchiveRowsFlagged (UniqueId[] ids, bool flagged)
		{
			var keys = ids.Select (id => (long) id.Id).ToHashSet ();
			var loaded = source is VirtualMessageList list ? list.ResidentRows : source;

			foreach (var id in ids)
				UpdateConversationStatus (new UniqueId (id.Id), flagged: flagged);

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

			UpdateConversationStatus (new UniqueId (uid), answered: true);

			if (row is { Answered: false })
				ReplaceArchiveRow (row, row with { Answered = true });
		}

		void ReplaceArchiveRow (ArchiveRow row, ArchiveRow replacement)
		{
			if (conversation is { } view) {
				foreach (var pair in view.List.ResidentPositions) {
					if (pair.Value is ConversationRow thread && ReferenceEquals (thread.Message, row)) {
						bool keep = Messages.Selection.IsSelected (pair.Key);

						view.List.Replace (pair.Key, thread with { Message = replacement });

						if (keep)
							Messages.Selection.Select (pair.Key);

						break;
					}
				}

				return;
			}

			if (source is not IList rows)
				return;

			int index = rows.IndexOf (row);

			if (index < 0)
				return;

			bool selected = !threaded && Messages.Selection.IsSelected (index);
			updatingReadRow = true;

			try {
				if (source is VirtualMessageList list)
					list.Replace (index, replacement);
				else
					rows[index] = replacement;

				if (selected)
					Messages.Selection.Select (index);
			} finally {
				updatingReadRow = false;
			}
		}

		/// <summary>
		/// Chooses the message list presentation for the current reader position.
		/// </summary>
		/// <remarks>
		/// A reader below the list uses table columns under a header with sortable, resizable column headings;
		/// a reader beside it uses message cards. The top visible row is kept when the layout changes.
		/// </remarks>
		/// <param name="below">Whether the reader is positioned below the list.</param>
		internal void SetLayout (bool below)
		{
			var anchor = below != belowLayout ? CaptureLayoutAnchor () : null;
			belowLayout = below;

			Messages.ItemContainerTheme = (ControlTheme) Resources[below ? "TableRow" : "MessageRow"]!;

			var flatTemplate = (IDataTemplate) Resources[below ? "TableCells" : "Card"]!;
			var threadTemplate = (IDataTemplate) Resources[below ? "ThreadTableCells" : "ThreadCard"]!;

			Messages.ItemTemplate = threaded ? new FuncDataTemplate<object> ((item, _) =>
				(item is ConversationRow ? threadTemplate : flatTemplate).Build (item)!) : flatTemplate;
			TableHeader.IsVisible = below;

			UpdatePreviewClasses ();

			if (below)
				Dispatcher.UIThread.Post (() => SizeColumns (FindScrollViewer ()?.Viewport.Width ?? 0));

			if (anchor.HasValue)
				QueueViewportRestore (anchor);
		}

		(int Index, double HiddenFraction)? CaptureLayoutAnchor ()
		{
			if (!TryGetVisibleRows (out int index, out _) || Messages.ContainerFromIndex (index) is not { } row ||
				row.FindAncestorOfType<ScrollContentPresenter> () is not { } viewport || row.TranslatePoint (default, viewport) is not Point origin)
				return null;

			return (index, Math.Clamp (-origin.Y / row.Bounds.Height, 0, 1));
		}

		void PositionRow (int index, double? hiddenFraction)
		{
			if ((uint) index >= (uint) Messages.ItemCount)
				return;

			Messages.UpdateLayout ();

			// An unrealized row may be placed at either edge by the virtualizing panel.
			// Remember which side it was on before asking the panel to measure it.
			bool? below = null;

			if (Messages.ContainerFromIndex (index) == null) {
				below = index > TopIndex ();
				Messages.ScrollIntoView (index);
				Messages.UpdateLayout ();
			}

			if (Messages.ContainerFromIndex (index) is not { } row || row.FindAncestorOfType<ScrollContentPresenter> () is not { } viewport ||
				FindScrollViewer () is not { } viewer)
				return;

			// A date heading above a fully visible message doesn't need to be scrolled into view.
			var target = !hiddenFraction.HasValue && DatesVisible
				? row.GetVisualDescendants ().OfType<Panel> ().FirstOrDefault (panel => panel.Name == "RowBody") ?? row
				: row;

			if (target.TranslatePoint (default, viewport) is not Point origin)
				return;

			double delta = hiddenFraction is double fraction ? origin.Y + fraction * row.Bounds.Height :
				ViewportDemand.RevealDelta (origin.Y, target.Bounds.Height, viewport.Bounds.Height, below);

			if (Math.Abs (delta) >= 0.5)
				viewer.Offset = new Vector (viewer.Offset.X, viewer.Offset.Y + delta);
		}

		void RestoreViewport ((int Index, double HiddenFraction)? anchor, int? reveal)
		{
			if (anchor is { } top)
				PositionRow (top.Index, top.HiddenFraction);

			if (reveal is int index && Messages.SelectedIndex == index)
				PositionRow (index, null);
		}

		void QueueViewportRestore ((int Index, double HiddenFraction)? anchor, int? reveal = null)
		{
			int generation = ++restoreGeneration;
			var items = Messages.ItemsSource;

			pendingAnchor = anchor;
			restorePending = true;
			Dispatcher.UIThread.Post (async () => {
				if (generation != restoreGeneration)
					return;

				try {
					if (items != Messages.ItemsSource)
						return;

					RestoreViewport (anchor, reveal);
					Messages.UpdateLayout ();
					await ViewportWork;

					// Column sizing, date headers and placeholder replacement can change
					// the panel's extent after the first apparently correct placement.
					await Dispatcher.UIThread.InvokeAsync (() => {
						if (generation == restoreGeneration && items == Messages.ItemsSource)
							RestoreViewport (anchor, reveal);
					}, DispatcherPriority.Background);
				} finally {
					if (generation == restoreGeneration)
						restorePending = false;
				}
			}, DispatcherPriority.Loaded);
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
			var selection = Messages.Selection.SelectedItems.OfType<InboxRow> ().Select (row => row.Key).ToHashSet ();
			double estimate = RowEstimate ();
			int top = TopIndex ();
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

					if (ReferenceEquals (rows[i], row))
						continue;

					if (rows[i].CanUpdateFrom (row)) {
						var status = ConversationRow.StatusOf (rows[i]);

						rows[i].UpdateFrom (row);
						if (threaded && status != ConversationRow.StatusOf (rows[i]))
							UpdateConversationStatus (row.Uid);
					} else {
						rows[i] = row;
					}
				}

				// A server change isn't a reading action: leave the document alone
				// even if the list selects a neighbor when the selected row disappears.
				if (threaded)
					return; // The coalesced projection update restores selection and scroll by message key.

				var retained = selected == null ? null : rows.FirstOrDefault (row => row.Key == selected.Key);

				if (!ReferenceEquals (Messages.SelectedItem, retained))
					Messages.SelectedItem = retained;

				if (Messages.SelectionMode != SelectionMode.Single && selection.Count > 1) {
					for (int i = 0; i < rows.Count; i++) {
						if (selection.Contains (rows[i].Key))
							Messages.Selection.Select (i);
					}
				}

				if (anchor.HasValue) {
					int index = Array.FindIndex (page, row => row.Key == anchor.Value);

					if (index >= 0 && index != top)
						ScrollToIndex (index, estimate);
				}
			} finally {
				updatingReadRow = false;
			}
		}

		/// <summary>
		/// Measures the stacked pane's headers and one and a half table rows without loading any messages.
		/// </summary>
		/// <remarks>
		/// The estimate uses the realized top row when there is one, otherwise the font's line height and the table row padding.
		/// </remarks>
		/// <returns>The height in device-independent pixels from the top of this view.</returns>
		internal double GetMinimumTableHeight ()
		{
			var viewer = FindScrollViewer ();
			var padding = this.TryFindResource ("TableRowPadding", ActualThemeVariant, out var value) && value is Thickness thickness ? thickness : default;
			var line = new FormattedText ("Ag", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface (Messages.FontFamily), Messages.FontSize, null);
			double rowHeight = Math.Max (24, line.Height) + padding.Top + padding.Bottom + 2;
			double headingHeight = 0;
			double viewportTop = (Messages.TranslatePoint (new Point (), this)?.Y ?? 0) + Messages.BorderThickness.Top;

			if (viewer?.TranslatePoint (new Point (), this) is Point origin)
				viewportTop = origin.Y;

			if (Messages.ContainerFromIndex (TopIndex ()) is ListBoxItem row &&
				row.GetVisualDescendants ().OfType<Panel> ().FirstOrDefault (panel => panel.Name == "RowBody") is { Bounds.Height: > 0 } body) {
				rowHeight = body.Bounds.Height;
				headingHeight = row.Bounds.Height - rowHeight;
			}

			return Math.Ceiling (Margin.Top + viewportTop + headingHeight + 1.5 * rowHeight + Margin.Bottom);
		}

		ScrollViewer? FindScrollViewer ()
		{
			return Messages.FindDescendantOfType<ScrollViewer> ();
		}

		/// <summary>
		/// Estimates the height of one row from the panel's extent.
		/// </summary>
		/// <remarks>
		/// The virtualizing panel sizes its extent from the average height of the rows it has measured, so dividing the extent
		/// by the item count gives the same scale the panel uses to map an offset to a row.
		/// </remarks>
		double RowEstimate ()
		{
			var viewer = FindScrollViewer ();
			int count = Messages.ItemCount;

			return viewer != null && count > 0 && viewer.Extent.Height > 0 ? viewer.Extent.Height / count : 24;
		}

		void OnMessageLayoutUpdated (object? sender, EventArgs e)
		{
			if (previewingMove)
				UpdateMovePreview ();

			if (Messages.ItemsSource is VirtualMessageList list && TryGetVisibleRows (out var first, out var count))
				list.SetViewport (first, count);
		}

		bool TryGetVisibleRows (out int first, out int count)
		{
			int last = -1;

			first = Messages.ItemCount;
			count = 0;

			if (Messages.ItemsPanelRoot?.FindAncestorOfType<ScrollContentPresenter> () is not { Bounds.Height: > 0 } viewport)
				return false;

			foreach (var row in Messages.GetRealizedContainers ()) {
				if (!row.IsVisible || row.Bounds.Height <= 0 || row.TranslatePoint (default, viewport) is not Point origin ||
					origin.Y >= viewport.Bounds.Height || origin.Y + row.Bounds.Height <= 0) {
					continue;
				}

				int index = Messages.IndexFromContainer (row);

				if ((uint) index < (uint) Messages.ItemCount) {
					first = Math.Min (first, index);
					last = Math.Max (last, index);
				}
			}

			count = last >= first ? last - first + 1 : 0;

			return count > 0;
		}

		(int First, int Count) ViewportRows ()
		{
			if (TryGetVisibleRows (out int first, out int count))
				return (first, count);

			var viewer = FindScrollViewer ();

			if (Messages.ItemCount == 0 || viewer == null)
				return (0, Math.Min (1, Messages.ItemCount));

			double height = RowEstimate ();

			first = Math.Clamp ((int) Math.Floor (viewer.Offset.Y / height), 0, Messages.ItemCount - 1);

			int end = Math.Clamp ((int) Math.Ceiling ((viewer.Offset.Y + viewer.Viewport.Height) / height), first + 1, Messages.ItemCount);

			return (first, end - first);
		}

		int TopIndex () => ViewportRows ().First;

		/// <summary>
		/// Captures the top visible row immediately before a same-query rebind, even if it is still a placeholder.
		/// </summary>
		/// <remarks>
		/// The display index is a fallback for scroll restoration, not a stable membership identity.
		/// Only a loaded IMAP row supplies a UID that can be matched across snapshots.
		/// </remarks>
		/// <returns>The display index, IMAP UID or default, and fraction clipped above the viewport; null at the top or without a valid row.</returns>
		internal (int Index, UniqueId Uid, double HiddenFraction)? CaptureSyncViewport ()
		{
			var measured = CaptureLayoutAnchor ();
			int index = measured?.Index ?? TopIndex ();

			if (index < 0 || index >= Messages.ItemCount || (index == 0 && measured is not { HiddenFraction: > 0 }))
				return null;

			var item = Messages.Items[index];
			var message = item is ConversationRow thread ? thread.Message : item;

			return (index, message is InboxRow row ? row.Uid : default, measured?.HiddenFraction ?? 0);
		}

		/// <summary>
		/// Keeps the same visible IMAP membership after sync, or the nearest available list position
		/// when the row was removed or the replacement does not expose ordered UIDs.
		/// </summary>
		/// <remarks>
		/// The UID must match the mailbox generation. If the conversation scan has not reached it,
		/// a later layout can replace the provisional scroll position with the resolved anchor.
		/// </remarks>
		/// <param name="viewport">The anchor captured before synchronization, or null to leave scrolling alone.</param>
		/// <param name="result">The newly bound snapshot for the same mailbox and query.</param>
		internal void RestoreSyncViewport ((int Index, UniqueId Uid, double HiddenFraction)? viewport, FolderResult result)
		{
			if (viewport is not { } top || Messages.ItemCount == 0)
				return;

			int index = Math.Min (top.Index, Messages.ItemCount - 1);

			if (top.Uid.Validity != 0 && top.Uid.IsValid) {
				if (IsThreaded && conversation == null) {
					for (int i = 0; i < Messages.ItemCount; i++) {
						if (Messages.Items[i] is ConversationRow { Message: InboxRow row } && row.Uid.Validity == top.Uid.Validity && row.Uid == top.Uid) {
							index = i;
							break;
						}
					}
				} else {
					int position = result.IndexOfUid (top.Uid);

					if (position < 0 && conversation is { } view) {
						position = view.Status.IndexOfUid (top.Uid, view.Layout?.Nodes.Length ?? 0);

						if (position < 0 && ConversationIncomplete)
							view.UnresolvedTop = (top.Uid, top.HiddenFraction);
					}

					if (position >= 0) {
						int visible = conversation?.Index (position) ?? position;

						if (visible >= 0)
							index = visible;
					}
				}
			}

			QueueViewportRestore ((index, top.HiddenFraction));
		}

		/// <summary>
		/// Captures the visible messages, or an empty page while any visible slot is still unloaded.
		/// </summary>
		/// <returns>Unwrapped summaries in display order, or an empty array if the visible range cannot be measured or is incomplete.</returns>
		internal object[] CaptureVisiblePage ()
		{
			if (!TryGetVisibleRows (out int first, out int count))
				return [];

			var page = CaptureLoadedPage (first, count);

			return page.Length == count ? page : [];
		}

		void ScrollToIndex (int index, double? estimate = null)
		{
			if (FindScrollViewer () is { } viewer)
				viewer.Offset = new Vector (viewer.Offset.X, Math.Max (0, index * (estimate ?? RowEstimate ())));
		}

		void QueueRestore (Action restore)
		{
			int generation = ++restoreGeneration;

			pendingAnchor = null;
			restorePending = true;
			Dispatcher.UIThread.Post (() => {
				if (generation != restoreGeneration)
					return;

				restorePending = false;
				restore ();
			}, DispatcherPriority.Loaded);
		}

		void AbortRestore ()
		{
			if (restorePending) {
				restoreGeneration++;
				restorePending = false;
			}
		}
	}

	/// <summary>
	/// Lays out the cells of a message table row, or of the table header, in the list's shared column widths.
	/// </summary>
	/// <remarks>
	/// Children are given in logical order (From, Subject, Received). The owning <see cref="MessageListView"/> supplies
	/// the widths and the display order, so the header and every realized row line up without a shared-size scope.
	/// Before the list has measured its viewport, the cells split the available width evenly.
	/// </remarks>
	public sealed class MessageTableRow : Panel
	{
		MessageListView? owner;

		/// <summary>
		/// Starts following the owning list's column layout.
		/// </summary>
		/// <remarks>
		/// The panel subscribes to the list's column changes only while attached, so recycled or discarded rows don't keep it alive.
		/// </remarks>
		/// <param name="e">Describes the visual tree the panel joined.</param>
		protected override void OnAttachedToVisualTree (VisualTreeAttachmentEventArgs e)
		{
			base.OnAttachedToVisualTree (e);

			owner = this.FindAncestorOfType<MessageListView> ();

			if (owner != null)
				owner.ColumnsChanged += InvalidateMeasure;

			InvalidateMeasure ();
		}

		/// <summary>
		/// Stops following the owning list's column layout.
		/// </summary>
		/// <remarks>
		/// Reattaching the panel subscribes again to whichever list then contains it.
		/// </remarks>
		/// <param name="e">Describes the visual tree the panel left.</param>
		protected override void OnDetachedFromVisualTree (VisualTreeAttachmentEventArgs e)
		{
			base.OnDetachedFromVisualTree (e);

			if (owner != null)
				owner.ColumnsChanged -= InvalidateMeasure;

			owner = null;
		}

		/// <summary>
		/// Measures each cell at its column width.
		/// </summary>
		/// <remarks>
		/// The desired width is the sum of the column widths, whatever the cells' content would prefer.
		/// </remarks>
		/// <param name="availableSize">The space offered by the row.</param>
		/// <returns>The total column width and the tallest cell's height.</returns>
		protected override Size MeasureOverride (Size availableSize)
		{
			double height = 0, total = 0;

			for (int i = 0; i < Children.Count; i++) {
				double width = CellWidth (i, availableSize.Width);

				Children[i].Measure (new Size (width, availableSize.Height));
				height = Math.Max (height, Children[i].DesiredSize.Height);
				total += width;
			}

			return new Size (total, height);
		}

		/// <summary>
		/// Places the cells left to right in the list's display order.
		/// </summary>
		/// <remarks>
		/// Each cell spans the full row height.
		/// </remarks>
		/// <param name="finalSize">The space assigned to the row.</param>
		/// <returns>The assigned size.</returns>
		protected override Size ArrangeOverride (Size finalSize)
		{
			double x = 0;

			foreach (int column in owner?.DisplayOrder () ?? [0, 1, 2]) {
				if (column >= Children.Count)
					continue;

				double width = CellWidth (column, finalSize.Width);

				Children[column].Arrange (new Rect (x, 0, width, finalSize.Height));
				x += width;
			}

			return finalSize;
		}

		double CellWidth (int column, double available)
		{
			double width = owner?.ColumnWidth (column) ?? 0;

			if (width > 0)
				return width;

			return double.IsInfinity (available) ? 100 : available / Math.Max (1, Children.Count);
		}
	}
}
