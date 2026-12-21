// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Collects the local date and time for a scheduled message.
	/// </summary>
	/// <remarks>
	/// The dialog waits for the queue operation to succeed before closing. A validation or persistence error leaves the
	/// selection available for correction. Show it with <c>ShowDialog&lt;bool?&gt;</c>; it closes with
	/// <see langword="true"/> once the callback has queued the message.
	/// </remarks>
	internal partial class ScheduleSendWindow : Window
	{
		readonly Func<DateTimeOffset, Task<string?>> submit;
		readonly TimeZoneInfo zone = TimeZoneInfo.Local;
		bool submitting;

		/// <summary>
		/// Creates the dialog for the XAML previewer with a callback that accepts any time.
		/// </summary>
		/// <remarks>
		/// Local time validation still runs, but accepting a valid selection does not create an Outbox entry.
		/// </remarks>
		public ScheduleSendWindow () : this (_ => Task.FromResult<string?> (null))
		{
		}

		/// <summary>
		/// Initializes the custom send-time dialog.
		/// </summary>
		/// <remarks>
		/// The callback runs only after a local selection resolves to an unambiguous future instant.
		/// Returning an error keeps the dialog open so the user can correct the problem.
		/// </remarks>
		/// <param name="submit">Queues the message at the selected instant and returns null on success or a user-facing error.</param>
		internal ScheduleSendWindow (Func<DateTimeOffset, Task<string?>> submit)
		{
			InitializeComponent ();
			this.submit = submit;
			var now = DateTime.Now;
			var next = now.Date.AddMinutes (((now.Hour * 60 + now.Minute) / 30 + 1) * 30);

			while (zone.IsInvalidTime (next) || zone.IsAmbiguousTime (next))
				next = next.AddMinutes (30);

			var start = TimeOnly.FromDateTime (next);

			for (int minute = 0; minute < 24 * 60; minute += 30) {
				var time = new TimeOnly (minute / 60, minute % 60);
				var item = new ComboBoxItem { Content = time.ToShortTimeString (), Tag = time };

				Clock.Items.Add (item);
				if (time == start)
					Clock.SelectedItem = item;
			}

			Day.DisplayDateStart = now.Date;
			Day.SelectedDate = next.Date;
			Day.DisplayDate = next.Date;
			ZoneLabel.Text = "Local time zone: " + zone.DisplayName;
			Day.SelectedDatesChanged += (_, _) => Feedback.Text = "";
			Clock.SelectionChanged += (_, _) => Feedback.Text = "";
			Opened += (_, _) => Clock.Focus ();
			Closing += (_, e) => e.Cancel = submitting;
		}

		async void OnSchedule (object? sender, RoutedEventArgs e)
		{
			if (submitting)
				return;

			string? error;
			try {
				DateTimeOffset time = ComposerSchedule.Resolve (Day.SelectedDate, (Clock.SelectedItem as ComboBoxItem)?.Tag as TimeOnly?, zone, DateTimeOffset.Now);
				submitting = true;
				Inputs.IsEnabled = false;
				Feedback.Text = "Scheduling message…";
				error = await submit (time);
			} catch (FormatException ex) {
				error = ex.Message;
			} finally {
				submitting = false;
				Inputs.IsEnabled = true;
			}

			if (error == null)
				Close (true);
			else
				Feedback.Text = error;
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}
	}
}
