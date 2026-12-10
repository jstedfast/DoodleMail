// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows.Data;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Formats a receipt timestamp in local time for the message list.
	/// </summary>
	/// <remarks>
	/// Today's messages show only a time. The preceding six dates show a weekday and time;
	/// all other dates use year-month-day so that the date remains unambiguous.
	/// </remarks>
	public sealed class ReceivedDateFormatter : IValueConverter
	{
		/// <summary>
		/// Selects a list timestamp format by the age of the receipt date.
		/// </summary>
		/// <remarks>
		/// Uses calendar days, not elapsed 24-hour periods. Dates outside the recent window use an invariant year-month-day label.
		/// </remarks>
		/// <param name="received">Local receipt time.</param>
		/// <param name="today">Reference date in the same time zone.</param>
		/// <param name="culture">Culture for recent weekday and time labels.</param>
		/// <returns>The timestamp to display in the message list.</returns>
		internal static string Format (DateTime received, DateTime today, CultureInfo culture)
		{
			int days = (today.Date - received.Date).Days;

			switch (days) {
			case 0:
				return received.ToString ("h:mm tt", culture);
			case > 0 and < 7:
				return received.ToString ("ddd h:mm tt", culture);
			default:
				return received.ToString ("yyyy-MM-dd", CultureInfo.InvariantCulture);
			}
		}

		/// <summary>
		/// Formats a receipt timestamp for the message list.
		/// </summary>
		/// <remarks>
		/// Converts the timestamp to local time before comparing calendar dates; an unavailable timestamp produces an empty label.
		/// </remarks>
		/// <param name="value">The receipt timestamp as a DateTimeOffset.</param>
		/// <param name="targetType">Binding target type; unused.</param>
		/// <param name="parameter">Optional binding parameter; unused.</param>
		/// <param name="culture">Culture for formatting the label.</param>
		/// <returns>The local date or time label, or an empty string if the timestamp is unavailable.</returns>
		public object Convert (object value, Type targetType, object parameter, CultureInfo culture)
		{
			return value is DateTimeOffset received ? Format (received.LocalDateTime, DateTime.Today, culture) : "";
		}

		/// <summary>
		/// Rejects conversion from the display value back to the source.
		/// </summary>
		/// <remarks>
		/// A label such as a weekday and time does not retain the original date and UTC offset.
		/// </remarks>
		/// <param name="value">The displayed value; ignored.</param>
		/// <param name="targetType">Binding target type; unused.</param>
		/// <param name="parameter">Optional binding parameter; unused.</param>
		/// <param name="culture">Binding culture; unused.</param>
		/// <returns>This one-way converter does not return a source value.</returns>
		/// <exception cref="NotSupportedException">
		/// This converter only supports display bindings.
		/// </exception>
		public object ConvertBack (object value, Type targetType, object parameter, CultureInfo culture)
		{
			throw new NotSupportedException ();
		}
	}
}
