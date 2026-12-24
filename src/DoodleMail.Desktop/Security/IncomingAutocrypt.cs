// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Records optional direct Autocrypt state without making reading or receiving mail depend on the key database.
	/// </summary>
	/// <remarks>
	/// A sender's advertisement is specific to the receiving account. Recording it does not verify the
	/// advertised key for that sender. Storage failures are traced by exception type only.
	/// </remarks>
	internal static class IncomingAutocrypt
	{
		/// <summary>
		/// Gets the profile's key database. Direct observations in it remain isolated by receiving account.
		/// </summary>
		/// <value>The shared OpenPGP key store in Doodle Mail's local application data directory.</value>
		internal static OpenPgpKeyStore Keys { get; } = new OpenPgpKeyStore (
			Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail"));

		/// <summary>
		/// Observes a received message using its account and original receipt time, never its displayed mailbox or read time.
		/// </summary>
		/// <param name="account">The identifier of the account that received the message.</param>
		/// <param name="message">The caller-owned message whose sender and Autocrypt headers are inspected.</param>
		/// <param name="received">The original receipt timestamp used to order observations.</param>
		/// <exception cref="ArgumentException">
		/// <paramref name="account"/> is <see cref="Guid.Empty"/>.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="message"/> is <see langword="null"/>.
		/// </exception>
		internal static void Observe (Guid account, MimeMessage message, DateTimeOffset received)
		{
			try {
				Keys.ObserveAutocrypt (account, message, received);
			} catch (Exception ex) when (ex is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException) {
				Trace.TraceWarning ("Cannot store incoming Autocrypt state ({0}).", ex.GetType ().Name);
			}
		}
	}
}
