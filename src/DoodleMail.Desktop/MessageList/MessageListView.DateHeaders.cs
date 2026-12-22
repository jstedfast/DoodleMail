// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class MessageListView
	{
		static readonly StyledProperty<bool> ShowDateHeadersProperty =
			AvaloniaProperty.Register<MessageListView, bool> ("ShowDateHeaders");

		readonly DispatcherTimer dateRollover = new DispatcherTimer ();
		bool dateHeadersPending;

		bool DatesVisible {
			get { return GetValue (ShowDateHeadersProperty) && !threaded && SortField == MailSortField.Date; }
		}

		void QueueDateHeaders (bool force = false)
		{
			if (dateHeadersPending || (!force && !GetValue (ShowDateHeadersProperty)))
				return;

			dateHeadersPending = true;
			Dispatcher.UIThread.Post (() => {
				dateHeadersPending = false;

				var now = DateTimeOffset.Now;
				var today = now.LocalDateTime.Date;

				if (DatesVisible && IsLoaded && !dateRollover.IsEnabled) {
					dateRollover.Interval = new DateTimeOffset (today.AddDays (1)) - now;
					dateRollover.Start ();
				} else if (!DatesVisible || !IsLoaded) {
					dateRollover.Stop ();
				}

				foreach (var row in preparedRows)
					SetDayHeading (row, DatesVisible ? DayHeading (row, today) : null);
			}, DispatcherPriority.Loaded);
		}

		string? DayHeading (ListBoxItem row, DateTime today)
		{
			var date = LocalDay (Messages.ItemFromContainer (row));

			if (date == null)
				return null;

			int index = Messages.IndexFromContainer (row);
			if (index < 0)
				return null;

			if (index > 0) {
				// Don't materialize an off-screen row just to decide whether to show a heading.
				var previous = source is VirtualMessageList list ? list.ResidentPositions.GetValueOrDefault (index - 1) : Messages.Items[index - 1];

				if (LocalDay (previous) is not DateTime prior || prior == date)
					return null;
			}

			if (date == today)
				return "Today";

			if (date == today.AddDays (-1))
				return "Yesterday";

			return date.Value.ToString (ReceivedDatePattern, CultureInfo.InvariantCulture);
		}

		static DateTime? LocalDay (object? item)
		{
			return item switch {
				ArchiveRow row => row.Received.LocalDateTime.Date,
				InboxRow row => row.Received?.LocalDateTime.Date,
				SearchHit hit => hit.Received?.LocalDateTime.Date,
				_ => null
			};
		}

		// The row template shows the item status above the row, so assistive technology and the display share one heading.
		static void SetDayHeading (ListBoxItem row, string? heading)
		{
			if (heading == null) {
				if (row.IsSet (AutomationProperties.ItemStatusProperty))
					row.ClearValue (AutomationProperties.ItemStatusProperty);
			} else if (AutomationProperties.GetItemStatus (row) != heading) {
				AutomationProperties.SetItemStatus (row, heading);
			}
		}
	}
}
