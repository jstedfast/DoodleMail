// SPDX-License-Identifier: GPL-3.0-only

using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Captures a single receipt destination and the visible recipients of the original message.
	/// </summary>
	/// <remarks>
	/// Recognizing a request does not authorize a reply. The reader uses the visible recipients
	/// to choose an account and requires confirmation when the return path does not match.
	/// </remarks>
	/// <param name="Destination">Mailbox from the Disposition-Notification-To header.</param>
	/// <param name="MessageId">Original MIME Message-Id without angle brackets, or null if absent.</param>
	/// <param name="Recipients">Mailbox addresses from To and Cc, excluding display names.</param>
	/// <param name="MatchesReturnPath">True if the sole Return-Path mailbox matches the requested destination ignoring case.</param>
	internal sealed record ReadReceiptRequest (MailboxAddress Destination, string? MessageId, string[] Recipients, bool MatchesReturnPath)
	{
		/// <summary>
		/// Reads a supported display-notification request, ignoring reports, automatic mail and ambiguous destinations.
		/// </summary>
		/// <param name="message">The original message, including its delivery headers and MIME body.</param>
		/// <returns>The request for policy evaluation, or null if absent or ineligible for a response.</returns>
		internal static ReadReceiptRequest? FromMessage (MimeMessage message)
		{
			var headers = message.Headers;
			var request = headers[HeaderId.DispositionNotificationTo];

			if (request == null || headers.Count (h => h.Id == HeaderId.DispositionNotificationTo) != 1 ||
				!MailboxAddress.TryParse (request, out var destination) || destination.Domain.Length == 0 ||
				message.Body is MultipartReport or MessageDispositionNotification || headers.Contains ("List-Id") ||
				headers.Contains ("Disposition-Notification-Options") ||
				headers.Any (h => h.Field.Equals ("Auto-Submitted", StringComparison.OrdinalIgnoreCase) && !h.Value.Equals ("no", StringComparison.OrdinalIgnoreCase)))
				return null;

			var path = headers[HeaderId.ReturnPath]?.Trim ();
			if (path == "<>")
				return null;

			bool matches = headers.Count (h => h.Id == HeaderId.ReturnPath) == 1 && MailboxAddress.TryParse (path ?? "", out var sender) &&
				string.Equals (sender.Address, destination.Address, StringComparison.OrdinalIgnoreCase);
			var recipients = message.To.Mailboxes.Concat (message.Cc.Mailboxes).Select (m => m.Address).ToArray ();

			return new ReadReceiptRequest (destination, message.MessageId, recipients, matches);
		}

		/// <summary>
		/// Creates a displayed MDN without quoting the subject, body, or attachments of the original.
		/// </summary>
		/// <param name="identity">Mailbox that received the original message and will send the receipt.</param>
		/// <param name="confirmed">True to report manual approval of the receipt; false for an automatic response.</param>
		/// <returns>A new, unsent multipart report addressed to the requested mailbox. The caller owns the message.</returns>
		internal MimeMessage CreateResponse (MailboxAddress identity, bool confirmed)
		{
			var notification = new MessageDispositionNotification ();
			var response = new MimeMessage ();

			notification.Fields.Add ("Final-Recipient", "rfc822; " + identity.Address);

			if (MessageId != null)
				notification.Fields.Add ("Original-Message-ID", "<" + MessageId + ">");

			notification.Fields.Add ("Disposition", "manual-action/" + (confirmed ? "MDN-sent-manually" : "MDN-sent-automatically") + "; displayed");

			response.From.Add (identity);
			response.To.Add (new MailboxAddress ("", Destination.Address));
			response.Subject = "Read receipt";
			response.Headers.Add ("Auto-Submitted", "auto-replied");
			response.Body = new MultipartReport ("disposition-notification") {
				new TextPart ("plain") { Text = "Your message was displayed." }, notification
			};

			return response;
		}
	}
}
