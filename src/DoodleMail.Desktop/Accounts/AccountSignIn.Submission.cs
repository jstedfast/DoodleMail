// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Smtp;
using MimeKit;

namespace DoodleMail.Desktop {
	internal static partial class AccountSignIn
	{
		/// <summary>
		/// Identifies the persisted delivery receipt choice in drafts and queued mail; never submitted as a MIME header.
		/// </summary>
		internal const string DeliveryReceiptHeader = "X-DoodleMail-Request-Delivery-Receipt";

		/// <summary>
		/// Resolves an account's outgoing endpoint and login.
		/// </summary>
		/// <remarks>
		/// Explicit SMTP settings take precedence; Gmail and Microsoft 365 can use provider defaults with mandatory STARTTLS.
		/// </remarks>
		/// <param name="account">Account selected for sending.</param>
		/// <returns>The effective submission settings.</returns>
		/// <exception cref="InvalidOperationException">
		/// Neither explicit settings nor a provider default is available.
		/// </exception>
		internal static SmtpSettings SubmissionSettings (MailAccount account)
		{
			// The browser-sign-in wizard stores the provider identity rather than an SMTP endpoint.
			return account.Smtp ?? account.Provider switch {
				MailHost.Gmail => new SmtpSettings ("smtp.gmail.com", 587, ConnectionSecurity.StartTls, account.Login),
				MailHost.Microsoft365 => new SmtpSettings ("smtp.office365.com", 587, ConnectionSecurity.StartTls, account.Login),
				_ => throw new InvalidOperationException ("Configure an outgoing SMTP server in account settings.")
			};
		}

		/// <summary>
		/// Identifies Microsoft's standard SMTP submission endpoints for Outlook.com and Microsoft 365.
		/// </summary>
		/// <param name="host">The configured SMTP hostname, if any.</param>
		/// <returns>True for smtp.office365.com or smtp-mail.outlook.com, ignoring case; otherwise false.</returns>
		internal static bool IsMicrosoftSubmissionHost (string? host)
		{
			return host?.ToLowerInvariant () is "smtp.office365.com" or "smtp-mail.outlook.com";
		}

		/// <summary>
		/// Determines whether submission should use provider OAuth rather than a password.
		/// </summary>
		/// <remarks>
		/// A separate outgoing password takes precedence. Provider tokens are restricted to recognized submission hosts with mandatory encryption.
		/// </remarks>
		/// <param name="provider">Incoming account provider.</param>
		/// <param name="smtp">Effective submission endpoint and security settings.</param>
		/// <param name="hasSmtpPassword">Whether a separate outgoing password is stored.</param>
		/// <returns>True for provider token authentication; false for password authentication.</returns>
		/// <exception cref="InvalidOperationException">
		/// Token authentication would send the credential to an untrusted host or over an unsuitable connection.
		/// </exception>
		internal static bool UseSubmissionToken (MailHost provider, SmtpSettings smtp, bool hasSmtpPassword)
		{
			if (hasSmtpPassword || provider is MailHost.Other or MailHost.Pop3)
				return false;

			bool trusted = provider switch {
				MailHost.Gmail => smtp.Host.ToLowerInvariant () is "smtp.gmail.com" or "smtp.googlemail.com",
				MailHost.Microsoft365 => IsMicrosoftSubmissionHost (smtp.Host),
				_ => false
			};

			if (!trusted || smtp.Security is not (ConnectionSecurity.StartTls or ConnectionSecurity.SslTls))
				throw new InvalidOperationException ("Browser sign-in requires an encrypted connection to the provider's SMTP server. Configure a separate SMTP password for another server.");

			return true;
		}

		/// <summary>
		/// Submits a message on an authenticated MailKit SMTP session.
		/// </summary>
		/// <remarks>
		/// Blind recipients remain in the envelope but not the serialized Bcc headers. A rejected recipient fails the request before message data is transmitted.
		/// </remarks>
		/// <param name="client">Connected submission client; ownership stays with the caller.</param>
		/// <param name="message">Message supplying content and envelope addresses.</param>
		/// <param name="cancellationToken">Cancellation token for the send request.</param>
		/// <returns>A task that completes after SMTP acceptance.</returns>
		/// <exception cref="InvalidOperationException">
		/// The server rejected an SMTP command.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Submission was canceled.
		/// </exception>
		internal static async Task SubmitAsync (SmtpClient client, MimeMessage message, CancellationToken cancellationToken)
		{
			// SmtpSendRequest throws at RCPT rejection, before DATA even with pipelining.
			// MailTransport's default formatting omits Bcc/Resent-Bcc without changing the envelope.
			// A disposition report uses an empty SMTP reverse path to avoid receipt/bounce loops.
			var request = message.Body is MultipartReport { ReportType: "disposition-notification" }
				? new SmtpSendRequest (message, new MailboxAddress ("", ""), message.To.Mailboxes)
				: new SmtpSendRequest (message);
			var marker = message.Headers[DeliveryReceiptHeader];

			if (marker == "yes")
				request.DeliveryStatusNotifications = DeliveryStatusNotification.Success | DeliveryStatusNotification.Failure | DeliveryStatusNotification.Delay;

			message.Headers.RemoveAll (DeliveryReceiptHeader);

			try {
				await client.SendAsync (request, cancellationToken).ConfigureAwait (false);
			} catch (SmtpCommandException ex) {
				throw new InvalidOperationException ($"SMTP submission failed: {ex.ErrorCode} ({(int) ex.StatusCode}).");
			} finally {
				if (marker != null)
					message.Headers[DeliveryReceiptHeader] = marker;
			}
		}
	}
}
