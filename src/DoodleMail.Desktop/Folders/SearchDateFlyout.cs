// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Chooses a fixed search date or an inclusive Outlook range without changing the input on dismissal.
	/// </summary>
	internal sealed class SearchDateFlyout : Flyout
	{
		/// <summary>
		/// Creates a calendar for the current search dialect and today's quick choices.
		/// </summary>
		/// <param name="syntax">The dialect used for both selection and insertion.</param>
		/// <param name="value">The existing date text, if any.</param>
		/// <param name="insert">Receives the formatted value only when a choice is confirmed.</param>
		internal SearchDateFlyout (SearchSyntax syntax, string? value, Action<string> insert)
		{
			var today = DateTime.Today;
			var range = syntax == SearchSyntax.Outlook;
			var parts = value?.Split ("..", 2);
			var date = DateTime.TryParse (parts?[0], System.Globalization.CultureInfo.InvariantCulture, out var day) ? day.Date : today;
			var calendar = new Calendar {
				Classes = { "search-dates" },
				SelectionMode = range ? CalendarSelectionMode.SingleRange : CalendarSelectionMode.SingleDate
			};
			var presets = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
			var apply = new Button { Classes = { "search-date-apply" }, Content = "_Insert date", HorizontalAlignment = HorizontalAlignment.Right };
			var panel = new StackPanel { Spacing = 8 };

			AutomationProperties.SetName (calendar, range ? "Search date or range" : "Search date");

			if (range)
				panel.Children.Add (new TextBlock { Text = "Choose a day or drag across a range of dates." });

			calendar.DisplayDate = date;

			// A typed range may span years. Show its start without allocating every intervening day.
			if (range && parts?.Length == 2)
				apply.IsEnabled = false;
			else
				calendar.SelectedDate = date;

			foreach (var (text, label) in SearchSuggestion.DatePresets (DateOnly.FromDateTime (today), syntax)) {
				var choice = new Button { Classes = { "search-date-preset" }, Content = label, Tag = text };

				choice.Click += (_, _) => {
					Hide ();
					insert (text);
				};

				presets.Children.Add (choice);
			}

			calendar.SelectedDatesChanged += (_, _) => {
				apply.IsEnabled = calendar.SelectedDates.Count > 0;
				apply.Content = calendar.SelectedDates.Count > 1 ? "_Insert range" : "_Insert date";
			};
			apply.Click += (_, _) => {
				var dates = calendar.SelectedDates;
				var text = FolderQuery.FormatDate (DateOnly.FromDateTime (dates.Min ()), syntax);

				if (dates.Count > 1)
					text += ".." + FolderQuery.FormatDate (DateOnly.FromDateTime (dates.Max ()), syntax);

				Hide ();
				insert (text);
			};

			panel.Children.Add (new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { calendar, presets } });
			panel.Children.Add (apply);
			Content = panel;
		}
	}
}
