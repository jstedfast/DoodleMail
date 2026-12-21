// SPDX-License-Identifier: GPL-3.0-only

using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Handles the link destinations that a reader gesture can open outside the message document.
	/// </summary>
	/// <remarks>
	/// Filtering the scheme and parsing the contents of a mail link are separate steps.
	/// Neither step navigates the web view or sends a message.
	/// </remarks>
	internal static class ReaderLink
	{
		/// <summary>
		/// Returns an absolute web destination or a mailto request, never a relative path or custom protocol.
		/// </summary>
		/// <param name="href">The link attribute from the message, or null if absent.</param>
		/// <returns>A normalized HTTP or HTTPS URL, a trimmed mailto link, or null for an unsupported destination.</returns>
		internal static string? Destination (string? href)
		{
			var value = href?.Trim ();

			if (string.IsNullOrEmpty (value) || value.Any (char.IsControl))
				return null;

			if (value.StartsWith ("mailto:", StringComparison.OrdinalIgnoreCase))
				return value;

			return Uri.TryCreate (value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0
				? uri.AbsoluteUri : null;
		}

		static void AddRecipients (InternetAddressList recipients, string value)
		{
			if (value.Length == 0)
				return;

			if (value.Any (char.IsControl) || !InternetAddressList.TryParse (value, out var addresses))
				throw new FormatException ("The mail link contains an invalid recipient.");

			recipients.AddRange (addresses);
		}

		/// <summary>
		/// Creates an unsent plain-text message from a mailto link. Only recipient, subject and body fields are imported.
		/// </summary>
		/// <remarks>
		/// Recipients accumulate across the address path and repeated To, Cc and Bcc fields.
		/// For the subject and body, the last supplied value wins.
		/// </remarks>
		/// <param name="mailto">A mailto destination including the scheme and any percent-encoded fields.</param>
		/// <returns>A new message for the caller to review in the composer and dispose.</returns>
		/// <exception cref="FormatException">
		/// A recipient list cannot be parsed, or a decoded recipient or subject contains a control character.
		/// </exception>
		internal static MimeMessage CreateMessage (string mailto)
		{
			var parts = mailto["mailto:".Length..].Split ('#', 2)[0].Split ('?', 2);
			var to = new InternetAddressList ();
			var cc = new InternetAddressList ();
			var bcc = new InternetAddressList ();
			string subject = "", body = "";

			AddRecipients (to, Uri.UnescapeDataString (parts[0]));

			if (parts.Length > 1) {
				foreach (var pair in parts[1].Split ('&')) {
					var field = pair.Split ('=', 2);

					if (field.Length != 2)
						continue;

					var value = Uri.UnescapeDataString (field[1]);

					switch (Uri.UnescapeDataString (field[0]).ToLowerInvariant ()) {
					case "to": AddRecipients (to, value); break;
					case "cc": AddRecipients (cc, value); break;
					case "bcc": AddRecipients (bcc, value); break;
					case "subject":
						if (value.Any (char.IsControl))
							throw new FormatException ("The mail link contains an invalid subject.");

						subject = value;
						break;
					case "body": body = value; break;
					}
				}
			}

			var message = new MimeMessage { Subject = subject, Body = new TextPart ("plain") { Text = body } };
			message.To.AddRange (to);
			message.Cc.AddRange (cc);
			message.Bcc.AddRange (bcc);

			return message;
		}
	}
}
