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

		[TestCase (false)]
		[TestCase (true)]
		public async Task AllRecipientsMustBeAcceptedBeforeSendingData (bool reject)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			var lines = new List<string> ();
			var peer = ReplayAsync (listener, lines, reject, stop.Token);
			using var message = new MimeMessage ();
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
			Assert.That (lines, Does.Contain ("RCPT TO:<to@example.org>"));
			Assert.That (lines, Does.Contain ("RCPT TO:<hidden@example.org>"));
			Assert.That (lines.Contains ("DATA"), Is.EqualTo (!reject));
			Assert.That (string.Join ("\n", lines.Skip (lines.IndexOf ("DATA") + 1)), Does.Not.Contain ("Bcc:").IgnoreCase);
			Assert.That (message.Bcc.Mailboxes.Single ().Address, Is.EqualTo ("hidden@example.org"));
		}

		static async Task ReplayAsync (TcpListener listener, List<string> lines, bool reject, CancellationToken stop)
		{
			using var peer = await listener.AcceptTcpClientAsync (stop);
			using var stream = peer.GetStream ();
			using var reader = new StreamReader (stream, Encoding.ASCII);
			using var writer = new StreamWriter (stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
			await writer.WriteLineAsync ("220 test");
			bool data = false;
			while (await reader.ReadLineAsync (stop) is { } line) {
				lines.Add (line);
				if (data && line != ".")
					continue;
				if (line.StartsWith ("EHLO ", StringComparison.Ordinal))
					await writer.WriteLineAsync ("250-test\r\n250 PIPELINING");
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
