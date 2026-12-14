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
	internal static class IncomingAutocrypt
	{
		/// <summary>
		/// Gets the profile's key database. Direct observations in it remain isolated by receiving account.
		/// </summary>
		internal static OpenPgpKeyStore Keys { get; } = new OpenPgpKeyStore (
			Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail"));

		/// <summary>
		/// Observes a received message using its account and original receipt time, never its displayed mailbox or read time.
		/// </summary>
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
