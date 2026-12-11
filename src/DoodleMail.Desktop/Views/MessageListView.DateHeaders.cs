// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class MessageListView
	{
		static readonly DependencyProperty ShowDateHeadersProperty = DependencyProperty.Register (
			"ShowDateHeaders", typeof (bool), typeof (MessageListView), new PropertyMetadata (false, OnShowDateHeadersChanged));

		readonly HashSet<ListViewItem> dateRows = new HashSet<ListViewItem> ();
		readonly DispatcherTimer dateRollover = new DispatcherTimer ();
		bool dateHeadersPending;

		bool DatesVisible {
			get { return (bool) GetValue (ShowDateHeadersProperty) && !threaded && SortField == MailSortField.Date; }
		}

		static void OnShowDateHeadersChanged (DependencyObject sender, DependencyPropertyChangedEventArgs e)
		{
			((MessageListView) sender).QueueDateHeaders (true);
		}

		void OnDateRowLoaded (object sender, RoutedEventArgs e)
		{
			dateRows.Add ((ListViewItem) sender);
			QueueDateHeaders ();
		}

		void OnDateRowUnloaded (object sender, RoutedEventArgs e)
		{
			var row = (ListViewItem) sender;
			dateRows.Remove (row);
			SetDayHeading (row, null);
		}

		void QueueDateHeaders (bool force = false)
		{
			if (dateHeadersPending || (!force && !(bool) GetValue (ShowDateHeadersProperty)))
				return;

			dateHeadersPending = true;
			Dispatcher.InvokeAsync (() => {
				dateHeadersPending = false;

				var now = DateTimeOffset.Now;
				var today = now.LocalDateTime.Date;

				if (DatesVisible && IsLoaded && !dateRollover.IsEnabled) {
					dateRollover.Interval = new DateTimeOffset (today.AddDays (1)) - now;
					dateRollover.Start ();
				} else if (!DatesVisible || !IsLoaded) {
					dateRollover.Stop ();
				}

				foreach (var row in dateRows)
					SetDayHeading (row, DatesVisible ? DayHeading (row, today) : null);
			}, DispatcherPriority.Loaded);
		}

		string? DayHeading (ListViewItem row, DateTime today)
		{
			var date = LocalDay (row.Content);

			if (date == null)
				return null;

			int index = Messages.ItemContainerGenerator.IndexFromContainer (row);
			if (index < 0)
				return null;

			while (index > 0) {
				index--;

				// Don't materialize an off-screen row just to decide whether to show a heading.
				var previous = source is VirtualMessageList list ? list.ResidentPositions.GetValueOrDefault (index) : Messages.Items[index];

				if (previous is InboxRow { PendingMove: true })
					continue;

				if (LocalDay (previous) is not DateTime prior || prior == date)
					return null;

				break;
			}

			if (date == today)
				return "Today";

			if (date == today.AddDays (-1))
				return "Yesterday";

			return date.Value.ToString (ReceivedDatePattern, CultureInfo.InvariantCulture);
		}

		static DateTime? LocalDay (object? item) => item switch {
			ArchiveRow row => row.Received.LocalDateTime.Date,
			InboxRow row => row.Received?.LocalDateTime.Date,
			_ => null
		};

		void SetDayHeading (ListViewItem row, string? heading)
		{
			if (heading == null) {
				if (row.ReadLocalValue (AutomationProperties.ItemStatusProperty) != DependencyProperty.UnsetValue)
					row.ClearValue (AutomationProperties.ItemStatusProperty);
			} else if (AutomationProperties.GetItemStatus (row) != heading) {
				AutomationProperties.SetItemStatus (row, heading);
			}
		}
	}
}
