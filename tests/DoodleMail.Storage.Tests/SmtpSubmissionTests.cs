// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Text;
using DoodleMail.Desktop;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class SmtpSubmissionTests
	{
		[TestCase (MailHost.Gmail, "smtp.gmail.com")]
		[TestCase (MailHost.Microsoft365, "smtp.office365.com")]
		public void BrowserCredentialsStayAtTheProvider (MailHost provider, string host)
		{
			var account = new MailAccount (Guid.NewGuid (), provider, "user@example.org", "imap.example.org", 993);
			var smtp = AccountSignIn.SubmissionSettings (account);
			Assert.That (smtp, Is.EqualTo (new SmtpSettings (host, 587, ConnectionSecurity.StartTls, account.Login)));
			Assert.That (AccountSignIn.UseSubmissionToken (provider, smtp, false), Is.True);
			Assert.Throws<InvalidOperationException> (() => AccountSignIn.UseSubmissionToken (provider, smtp with { Security = ConnectionSecurity.None }, false));
			var custom = smtp with { Host = host + ".example.org", Username = "relay-login" };
			Assert.That (AccountSignIn.SubmissionSettings (account with { Smtp = custom }), Is.EqualTo (custom));
			Assert.Throws<InvalidOperationException> (() => AccountSignIn.UseSubmissionToken (provider, custom, false));
			Assert.That (AccountSignIn.UseSubmissionToken (provider, custom, true), Is.False);
			Assert.Throws<InvalidOperationException> (() => AccountSignIn.SubmissionSettings (account with { Provider = MailHost.Other }));
		}

		[TestCase (false, false, false)]
		[TestCase (true, false, false)]
		[TestCase (false, true, true)]
		[TestCase (false, true, false)]
		[TestCase (false, false, true)]
		public async Task AllRecipientsMustBeAcceptedBeforeSendingData (bool reject, bool supportsDsn, bool requestReceipt)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var lines = new List<string> ();
			var peer = ReplayAsync (listener, lines, reject, supportsDsn, stop.Token);
			using var message = new MimeMessage ();
			if (requestReceipt)
				message.Headers[AccountSignIn.DeliveryReceiptHeader] = "yes";
			message.From.Add (MailboxAddress.Parse ("me@example.org"));
			message.To.Add (MailboxAddress.Parse ("to@example.org"));
			message.Bcc.Add (MailboxAddress.Parse ("hidden@example.org"));
			message.Body = new TextPart ("plain") { Text = "Hello." };
			using var client = new SmtpClient ();
			await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
			if (reject) {
				var error = Assert.ThrowsAsync<InvalidOperationException> (async () => await AccountSignIn.SubmitAsync (client, message, stop.Token));
				Assert.That (error!.Message, Does.Contain ("RecipientNotAccepted (550)").And.Not.Contain ("server text"));
			} else {
				await AccountSignIn.SubmitAsync (client, message, stop.Token);
			}
			await peer;
			foreach (var address in new[] { "to@example.org", "hidden@example.org" }) {
				var options = supportsDsn && requestReceipt ? " NOTIFY=SUCCESS,FAILURE,DELAY ORCPT=rfc822;" + address : "";
				Assert.That (lines, Does.Contain ($"RCPT TO:<{address}>{options}"));
			}
			Assert.That (lines.Any (line => line.StartsWith (AccountSignIn.DeliveryReceiptHeader + ":", StringComparison.OrdinalIgnoreCase)), Is.False);
			Assert.That (lines.Contains ("DATA"), Is.EqualTo (!reject));
			Assert.That (string.Join ("\n", lines.Skip (lines.IndexOf ("DATA") + 1)), Does.Not.Contain ("Bcc:").IgnoreCase);
			Assert.That (message.Bcc.Mailboxes.Single ().Address, Is.EqualTo ("hidden@example.org"));
		}

		[Test]
		public async Task DisplayedReceiptUsesEmptyReversePathAndDoesNotIncludeOriginalBody ()
		{
			using var original = new MimeMessage ();
			var sender = MailboxAddress.Parse ("author@example.org");
			var recipient = MailboxAddress.Parse ("reader@example.org");
			original.Headers[HeaderId.DispositionNotificationTo] = sender.Address;
			original.Headers[HeaderId.ReturnPath] = "<author@example.org>";
			original.From.Add (sender);
			original.To.Add (recipient);
			original.Body = new TextPart ("plain") { Text = "Private original text." };
			var request = ReadReceiptRequest.FromMessage (original)!;
			Assert.That (request.MatchesReturnPath, Is.True);

			using var response = request.CreateResponse (recipient, confirmed: false);
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var lines = new List<string> ();
			listener.Start ();
			var peer = ReplayAsync (listener, lines, false, false, stop.Token);
			using var client = new SmtpClient ();
			await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
			await AccountSignIn.SubmitAsync (client, response, stop.Token);
			await peer;

			Assert.That (lines, Does.Contain ("MAIL FROM:<>"));
			Assert.That (lines, Does.Contain ("RCPT TO:<author@example.org>"));
			Assert.That (lines, Does.Contain ("Disposition: manual-action/MDN-sent-automatically; displayed"));
			Assert.That (lines, Does.Not.Contain ("Private original text."));
		}

		[Test]
		public void AutomaticOrAmbiguousRequestsCannotTriggerUnattendedReceipts ()
		{
			using var original = new MimeMessage ();
			original.Headers[HeaderId.DispositionNotificationTo] = "author@example.org";
			Assert.That (ReadReceiptRequest.FromMessage (original)!.MatchesReturnPath, Is.False);
			original.Headers[HeaderId.ReturnPath] = "<other@example.org>";
			Assert.That (ReadReceiptRequest.FromMessage (original)!.MatchesReturnPath, Is.False);
			original.Headers.Add ("Auto-Submitted", "auto-replied");
			Assert.That (ReadReceiptRequest.FromMessage (original), Is.Null);
			original.Headers.RemoveAll ("Auto-Submitted");
			original.Headers.Add (HeaderId.DispositionNotificationTo, "elsewhere@example.org");
			Assert.That (ReadReceiptRequest.FromMessage (original), Is.Null);
		}

		static async Task ReplayAsync (TcpListener listener, List<string> lines, bool reject, bool supportsDsn, CancellationToken cancellationToken)
		{
			using var peer = await listener.AcceptTcpClientAsync (cancellationToken);
			using var stream = peer.GetStream ();
			using var reader = new StreamReader (stream, Encoding.ASCII);
			using var writer = new StreamWriter (stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
			await writer.WriteLineAsync ("220 test");
			bool data = false;
			while (await reader.ReadLineAsync (cancellationToken) is { } line) {
				lines.Add (line);
				if (data && line != ".")
					continue;
				if (line.StartsWith ("EHLO ", StringComparison.Ordinal))
					await writer.WriteLineAsync (supportsDsn ? "250-test\r\n250-DSN\r\n250 PIPELINING" : "250-test\r\n250 PIPELINING");
				else if (reject && line == "RCPT TO:<hidden@example.org>")
					await writer.WriteLineAsync ("550 server text");
				else if (line == "DATA") {
					data = true;
					await writer.WriteLineAsync ("354 continue");
				} else {
					await writer.WriteLineAsync ("250 ok");
					if (line is "." or "RSET")
						return;
				}
			}
		}
	}
}
