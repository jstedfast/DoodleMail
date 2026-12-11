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

			public Provider (string smtpSocket = "STARTTLS")
			{
				this.smtpSocket = smtpSocket;
			}

			public List<Uri> Requests { get; } = [];

			protected override Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Requests.Add (request.RequestUri!);

				return Task.FromResult (new HttpResponseMessage (HttpStatusCode.OK) { Content = new StringContent ($"""
					<clientConfig version="1.1"><emailProvider><domain>example.org</domain>
					<incomingServer type="imap"><hostname>imap.example.org</hostname><port>993</port><socketType>SSL</socketType>
					<authentication>OAuth2</authentication><username>%EMAILLOCALPART%</username></incomingServer>
					<outgoingServer type="smtp"><hostname>smtp.example.org</hostname><port>587</port><socketType>{smtpSocket}</socketType>
					<username>%EMAILADDRESS%</username></outgoingServer></emailProvider></clientConfig>
					""") });
			}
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
				Assert.That (first.Imap.OAuth, Is.True);
				Assert.That (first.Imap.Username, Is.EqualTo ("one"));
				var second = (await db.LookupAsync ("two@example.org", default)).Profile!;
				Assert.That (second.Smtp.Username, Is.EqualTo ("two@example.org"));
				Assert.That (second.Imap.Security, Is.EqualTo (ConnectionSecurity.SslTls));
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
	}
}
