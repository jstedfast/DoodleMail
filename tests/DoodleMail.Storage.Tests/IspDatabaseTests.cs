// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class IspDatabaseTests
	{
		sealed class Provider : HttpMessageHandler
		{
			readonly string smtpSocket;
			readonly string protocol;

			public Provider (string smtpSocket = "STARTTLS", string protocol = "imap")
			{
				this.smtpSocket = smtpSocket;
				this.protocol = protocol;
			}

			public List<Uri> Requests { get; } = [];

			protected override Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Requests.Add (request.RequestUri!);

				return Task.FromResult (new HttpResponseMessage (HttpStatusCode.OK) { Content = new StringContent ($"""
					<clientConfig version="1.1"><emailProvider><domain>example.org</domain>
					<incomingServer type="{protocol}"><hostname>{protocol}.example.org</hostname><port>{(protocol == "pop3" ? 995 : 993)}</port><socketType>SSL</socketType>
					<authentication>OAuth2</authentication><username>%EMAILLOCALPART%</username></incomingServer>
					<outgoingServer type="smtp"><hostname>smtp.example.org</hostname><port>587</port><socketType>{smtpSocket}</socketType>
					<username>%EMAILADDRESS%</username></outgoingServer></emailProvider></clientConfig>
					""") });
			}
		}

		[TestCase ("GMAIL.com", MailHost.Gmail)]
		[TestCase ("outlook.com", MailHost.Microsoft365)]
		[TestCase ("live.de", null)]
		[TestCase ("gmail.com.example.org", null)]
		public void IdentifiesBrowserProviderWithoutDiscovery (string domain, MailHost? expected)
		{
			Assert.That (IspDatabase.OAuthProvider (domain), Is.EqualTo (expected));
		}

		[TestCase ("Outlook.Office365.com.", true, MailHost.Microsoft365)]
		[TestCase ("imap.gmail.com", true, MailHost.Gmail)]
		[TestCase ("imap.gmail.com", false, null)]
		[TestCase ("imap.gmail.com.example.org", true, null)]
		[TestCase (null, false, null)]
		public void DiscoveredBrowserProviderRequiresOAuthOnRecognizedImapHost (string? host, bool oauth, MailHost? expected)
		{
			var imap = host == null ? null : new ProviderServer (host, 993, ConnectionSecurity.SslTls, "user", oauth);

			Assert.That (IspDatabase.OAuthProvider (imap), Is.EqualTo (expected));
		}

		[TestCase ("STARTTLS", ConnectionSecurity.StartTls)]
		[TestCase ("plain", ConnectionSecurity.None)]
		public async Task DomainOnlyLookupReusesTemplateUntilExpiry (string socket, ConnectionSecurity expected)
		{
			var dir = Directory.CreateTempSubdirectory ("doodlemail-ispdb-");

			try {
				var provider = new Provider (socket);
				using var http = new HttpClient (provider);
				var db = new IspDatabase (http, dir.FullName);
				var first = (await db.LookupAsync ("one@example.org", default)).Profile!;
				Assert.That (first.Imap!.OAuth, Is.True);
				Assert.That (first.Imap.Username, Is.EqualTo ("one"));
				Assert.That (first.Pop3, Is.Null);
				var second = (await db.LookupAsync ("two@example.org", default)).Profile!;
				Assert.That (second.Smtp!.Username, Is.EqualTo ("two@example.org"));
				Assert.That (second.Imap!.Security, Is.EqualTo (ConnectionSecurity.SslTls));
				Assert.That (second.Smtp.Security, Is.EqualTo (expected));
				Assert.That (provider.Requests.Single ().AbsoluteUri, Is.EqualTo ("https://autoconfig.thunderbird.net/v1.1/example.org"));
				File.SetLastWriteTimeUtc (dir.GetFiles ().Single ().FullName, DateTime.UtcNow.AddDays (-31));
				await db.LookupAsync ("two@example.org", default);
				Assert.That (provider.Requests, Has.Count.EqualTo (2));
				Assert.That ((await db.LookupAsync ("two@other.example", default)).Profile, Is.Null);
				Assert.That (dir.GetFiles (), Has.Length.EqualTo (1));
			} finally {
				dir.Delete (true);
			}

		}

		[Test]
		public async Task Pop3DiscoveryDoesNotRequireImapOrSmtp ()
		{
			var dir = Directory.CreateTempSubdirectory ("doodlemail-ispdb-");

			try {
				using var http = new HttpClient (new Provider ("unsupported", "pop3"));
				var db = new IspDatabase (http, dir.FullName);
				var (profile, _) = await db.LookupAsync ("one@example.org", default);

				Assert.That (profile!.Pop3, Is.EqualTo (new ProviderServer ("pop3.example.org", 995, ConnectionSecurity.SslTls, "one", true)));
				Assert.That (profile.Imap, Is.Null);
				Assert.That (profile.Smtp, Is.Null);
			} finally {
				dir.Delete (true);
			}
		}
	}
}
