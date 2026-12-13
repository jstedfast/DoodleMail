// SPDX-License-Identifier: GPL-3.0-only

using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Handles the link destinations that a reader gesture can open outside the message document.
	/// </summary>
	internal static class ReaderLink
	{
		/// <summary>
		/// Returns an absolute web destination or a mailto request, never a relative path or custom protocol.
		/// </summary>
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
