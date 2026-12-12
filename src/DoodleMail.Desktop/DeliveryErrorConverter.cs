// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia.Data.Converters;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Extracts an Outbox error for display in the message list.
	/// </summary>
	/// <remarks>
	/// Threaded rows wrap the underlying message. Both list layouts read the error from the same archive entry rather than inferring delivery state from its subject.
	/// </remarks>
	internal sealed class DeliveryErrorConverter : IValueConverter
	{
		/// <summary>
		/// Reads the delivery failure associated with a displayed row.
		/// </summary>
		/// <remarks>
		/// An error belongs to the individual archive row. A conversation wrapper is unwrapped before the lookup; other row types have no local submission error.
		/// </remarks>
		/// <param name="value">The archive row or conversation row to inspect.</param>
		/// <param name="targetType">Binding target type; unused.</param>
		/// <param name="parameter">Optional binding parameter; unused.</param>
		/// <param name="culture">Binding culture; unused.</param>
		/// <returns>The delivery error on the archive row (including one wrapped in a conversation), or null when absent.</returns>
		public object? Convert (object? value, Type targetType, object? parameter, CultureInfo culture)
		{
			var entry = value is ConversationRow thread ? thread.Content : value;
			return (entry as ArchiveRow)?.DeliveryError;
		}

		/// <summary>
		/// Rejects conversion from the display value back to the source.
		/// </summary>
		/// <remarks>
		/// The label reports queue state. Changing its text cannot clear an error or retry submission.
		/// </remarks>
		/// <param name="value">The displayed value; ignored.</param>
		/// <param name="targetType">Binding target type; unused.</param>
		/// <param name="parameter">Optional binding parameter; unused.</param>
		/// <param name="culture">Binding culture; unused.</param>
		/// <returns>This one-way converter does not return a source value.</returns>
		/// <exception cref="NotSupportedException">
		/// Delivery errors are for display, not editing.
		/// </exception>
		public object? ConvertBack (object? value, Type targetType, object? parameter, CultureInfo culture)
		{
			throw new NotSupportedException ();
		}
	}
}
