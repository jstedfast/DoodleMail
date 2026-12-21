// SPDX-License-Identifier: GPL-3.0-only

using MimeKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Interprets message priority headers for sorting.
	/// </summary>
	/// <remarks>
	/// Uses only a MimeKit <see cref="HeaderList"/>. Computing a priority does not require parsing
	/// multipart bodies or decoding attachments, which matters when indexing an entire mailbox.
	/// </remarks>
	public static class MailImportance
	{
		/// <summary>
		/// Determines the importance of a message from the first recognized priority header.
		/// </summary>
		/// <remarks>
		/// Checks <c>Importance</c>, <c>X-Priority</c>, <c>X-MSMail-Priority</c>, then <c>Priority</c>.
		/// A recognized normal priority takes precedence over lower-ranked headers, just as high or low priority does.
		/// </remarks>
		/// <param name="headers">The message headers, or null if unavailable.</param>
		/// <returns>-1 for low importance, 1 for high importance, or 0 if normal or unspecified.</returns>
		/// <example>
		/// To index an <c>.eml</c> file without constructing a <see cref="MimeMessage"/>:
		/// <code>
		/// using var source = File.OpenRead (path);
		/// int importance = MailImportance.Parse (HeaderList.Load (source));
		/// </code>
		/// </example>
		public static int Parse (HeaderList? headers)
		{
			if (headers == null)
				return 0;

			return ParseWord (headers["Importance"]) ?? ParseXPriority (headers["X-Priority"]) ??
				ParseWord (headers["X-MSMail-Priority"]) ?? ParseWord (headers["Priority"]) ?? 0;
		}

		static int? ParseXPriority (string? value)
		{
			if (value == null)
				return null;

			var token = value.AsSpan ().Trim ();
			var end = token.IndexOfAny (" (\t\r\n");

			if (end >= 0)
				token = token[..end];

			switch (token) {
			case "1":
			case "2":
				return 1;
			case "3":
				return 0;
			case "4":
			case "5":
				return -1;
			default:
				return ParseWord (value);
			}
		}

		static int? ParseWord (string? value)
		{
			switch (value?.Trim ().ToLowerInvariant ()) {
			case "high":
			case "highest":
			case "urgent":
				return 1;
			case "normal":
				return 0;
			case "low":
			case "lowest":
			case "non-urgent":
				return -1;
			default:
				return null;
			}
		}
	}
}
