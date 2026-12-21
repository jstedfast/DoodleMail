// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits a contact date while preserving an untouched provider timestamp, yearless date or free-text value.
	/// </summary>
	/// <remarks>
	/// The selectors show only calendar components. Restoring the initial selection retains the
	/// original text, including any time and offset, unless the user explicitly cleared the field.
	/// </remarks>
	internal partial class ContactDateField : UserControl
	{
		(int Month, int Day, int Year) initial;
		bool allowYearless, updating, cleared;
		string original = string.Empty;

		/// <summary>
		/// Creates the three date selectors.
		/// </summary>
		/// <remarks>
		/// Call <see cref="LoadDate"/> to populate the choices and set whether a year is required.
		/// </remarks>
		public ContactDateField ()
		{
			InitializeComponent ();
			Month.SelectionChanged += OnChanged;
			Day.SelectionChanged += OnChanged;
			Year.SelectionChanged += OnChanged;
		}

		/// <summary>
		/// Notifies the editor when a selection or explicit clear changes the date.
		/// </summary>
		internal event Action? Changed;

		(int Month, int Day, int Year) Parts {
			get { return (Month.SelectedIndex, Day.SelectedIndex, Year.SelectedItem is int year ? year : 0); }
		}

		/// <summary>
		/// Loads the provider value and the calendar choices without reporting a user edit.
		/// </summary>
		/// <param name="title">The date field name used to label each selector for accessibility.</param>
		/// <param name="value">The stored date, timestamp or unparsed text, or an empty string for no date.</param>
		/// <param name="yearless">Whether an edited month and day can be saved without a year.</param>
		internal void LoadDate (string title, string value, bool yearless)
		{
			var culture = CultureInfo.CurrentCulture;
			var months = culture.DateTimeFormat.Calendar is GregorianCalendar ? culture.DateTimeFormat : CultureInfo.InvariantCulture.DateTimeFormat;
			bool noYear = value.StartsWith ("--", StringComparison.Ordinal);
			string iso = noYear ? "2000" + value[1..] : value;
			bool parsed = DateOnly.TryParseExact (iso, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date);

			if (!parsed && DateTimeOffset.TryParseExact (value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp)) {
				date = DateOnly.FromDateTime (stamp.DateTime);
				parsed = true;
			}

			updating = true;
			original = value;
			allowYearless = yearless;
			cleared = false;
			AutomationProperties.SetName (Month, title + " month");
			AutomationProperties.SetName (Day, title + " day");
			AutomationProperties.SetName (Year, title + " year");
			Month.ItemsSource = Enumerable.Range (1, 12).Select (months.GetMonthName).Prepend ("").ToArray ();
			Day.ItemsSource = Enumerable.Range (1, 31).Cast<object> ().Prepend ("").ToArray ();
			Year.ItemsSource = Enumerable.Range (1, Math.Max (DateTime.Today.Year, date.Year)).Reverse ().Cast<object> ().Prepend ("").ToArray ();
			Month.SelectedIndex = parsed ? date.Month : 0;
			Day.SelectedIndex = parsed ? date.Day : 0;

			if (parsed && !noYear)
				Year.SelectedItem = date.Year;
			else
				Year.SelectedIndex = 0;

			initial = Parts;
			OriginalText.Text = value;
			OriginalText.IsVisible = !parsed && value.Length != 0;
			ClearDate.IsVisible = value.Length != 0;
			updating = false;
		}

		/// <summary>
		/// Returns the original value or the edited ISO date, or null for an incomplete or invalid selection.
		/// </summary>
		/// <value>
		/// The original text, a date in <c>yyyy-MM-dd</c> or <c>--MM-dd</c> form, an empty string for a
		/// cleared field, or <see langword="null"/> when the selection cannot be saved.
		/// </value>
		internal string? Value {
			get {
				var parts = Parts;

				if (!cleared && parts == initial)
					return original;

				if (parts == (0, 0, 0))
					return string.Empty;

				if (parts.Month is < 1 or > 12 || parts.Day < 1 || parts.Year == 0 && !allowYearless ||
					parts.Day > DateTime.DaysInMonth (parts.Year == 0 ? 2000 : parts.Year, parts.Month))
					return null;

				return parts.Year == 0 ? FormattableString.Invariant ($"--{parts.Month:00}-{parts.Day:00}") :
					FormattableString.Invariant ($"{parts.Year:0000}-{parts.Month:00}-{parts.Day:00}");
			}
		}

		void OnChanged (object? sender, SelectionChangedEventArgs e)
		{
			if (updating)
				return;

			OriginalText.IsVisible = !cleared && original.Length != 0 && initial == (0, 0, 0) && Parts == initial;
			ClearDate.IsVisible = OriginalText.IsVisible || Parts != (0, 0, 0);
			Changed?.Invoke ();
		}

		void OnClear (object? sender, RoutedEventArgs e)
		{
			updating = true;
			cleared = true;
			Month.SelectedIndex = Day.SelectedIndex = Year.SelectedIndex = 0;
			updating = false;
			OriginalText.IsVisible = ClearDate.IsVisible = false;
			Changed?.Invoke ();
		}
	}
}
