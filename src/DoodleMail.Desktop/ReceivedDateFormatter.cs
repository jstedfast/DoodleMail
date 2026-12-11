// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows.Data;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Formats a receipt timestamp in local time for the message list.
	/// </summary>
	/// <remarks>
	/// Today's messages show only a time. The preceding six dates show a weekday and time;
	/// all other dates use the selected full-date pattern.
	/// </remarks>
	public sealed class ReceivedDateFormatter : IMultiValueConverter
	{
		/// <summary>
		/// Selects a list timestamp format by the age of the receipt date.
		/// </summary>
		/// <remarks>
		/// Uses calendar days, not elapsed 24-hour periods. Full dates use the same invariant formatting as the settings examples.
		/// </remarks>
		/// <param name="received">Local receipt time.</param>
		/// <param name="today">Reference date in the same time zone.</param>
		/// <param name="culture">Culture for recent weekday and time labels.</param>
		/// <param name="pattern">Full-date pattern for older or future messages.</param>
		/// <param name="timePattern">Clock pattern for recent messages.</param>
		/// <returns>The timestamp to display in the message list.</returns>
		internal static string Format (DateTime received, DateTime today, CultureInfo culture, string pattern, string timePattern)
		{
			int days = (today.Date - received.Date).Days;

			switch (days) {
			case 0:
				return received.ToString (timePattern, culture);
			case > 0 and < 7:
				return received.ToString ("ddd " + timePattern, culture);
			default:
				return received.ToString (pattern, CultureInfo.InvariantCulture);
			}
		}

		/// <summary>
		/// Formats a receipt timestamp for the message list.
		/// </summary>
		/// <remarks>
		/// Converts the timestamp to local time before comparing calendar dates; an unavailable timestamp produces an empty label.
		/// </remarks>
		/// <param name="values">The receipt timestamp, full-date pattern and 24-hour clock preference.</param>
		/// <param name="targetType">Binding target type; unused.</param>
		/// <param name="parameter">Optional binding parameter; unused.</param>
		/// <param name="culture">Culture for formatting the label.</param>
		/// <returns>The local date or time label, or an empty string if the timestamp is unavailable.</returns>
		public object Convert (object[] values, Type targetType, object parameter, CultureInfo culture)
		{
			return values is [DateTimeOffset received, string pattern, string timePattern] ? Format (received.LocalDateTime, DateTime.Today, culture, pattern, timePattern) : "";
		}

		/// <summary>
		/// Rejects conversion from the display value back to the source.
		/// </summary>
		/// <remarks>
		/// A label such as a weekday and time does not retain the original date and UTC offset.
		/// </remarks>
		/// <param name="value">The displayed value; ignored.</param>
		/// <param name="targetTypes">Binding source types; unused.</param>
		/// <param name="parameter">Optional binding parameter; unused.</param>
		/// <param name="culture">Binding culture; unused.</param>
		/// <returns>This one-way converter does not return a source value.</returns>
		/// <exception cref="NotSupportedException">
		/// This converter only supports display bindings.
		/// </exception>
		public object[] ConvertBack (object value, Type[] targetTypes, object parameter, CultureInfo culture)
		{
			throw new NotSupportedException ();
		}
	}
}
