// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text;
using DoodleMail.Desktop;
using MimeKit;
using MimeKit.Cryptography;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using SkiaSharp;

namespace DoodleMail.Storage.Tests {
	public class SenderLogoTests
	{
		const string Logo = "https://assets.example.test/brand.svg";
		const string Assertion = "v=BIMI1; l=" + Logo + "; a=;";
		const string Artwork = """
			<svg xmlns="http://www.w3.org/2000/svg" version="1.2" baseProfile="tiny-ps" viewBox="0 0 20 20">
			  <title>Example</title><path class="cls-2" fill="#ff0000" d="M5 5 H15 V15 H5 Z"/>
			</svg>
			""";

		sealed class Resolver : IDnsResolver
		{
			readonly Ed25519PrivateKeyParameters key = new Ed25519PrivateKeyParameters (new SecureRandom ());

			/// <summary>
			/// Gets or sets the DMARC policy published for the signing domain.
			/// </summary>
			internal string Policy { get; set; } = "v=DMARC1; p=reject";

			/// <summary>
			/// Gets or sets the records published at the default BIMI selector.
			/// </summary>
			internal string[] Assertions { get; set; } = [Assertion];

			/// <summary>
			/// Gets the number of logo queries, excluding authentication lookups.
			/// </summary>
			internal int LogoQueries { get; private set; }

			/// <summary>
			/// Resolves the test signing key, policy and brand assertion without network access.
			/// </summary>
			public DnsTxtResponse QueryTxt (string domain, CancellationToken cancellationToken = default)
			{
				cancellationToken.ThrowIfCancellationRequested ();

				switch (domain.TrimEnd ('.')) {
				case "news._domainkey.example.test":
					return new DnsTxtResponse (["v=DKIM1; k=ed25519; p=" + Convert.ToBase64String (key.GeneratePublicKey ().GetEncoded ())]);
				case "_dmarc.example.test":
					return new DnsTxtResponse ([Policy]);
				case "default._bimi.example.test":
					LogoQueries++;
					return new DnsTxtResponse (Assertions);
				default:
					return new DnsTxtResponse (DnsQueryStatus.NonExistentDomain);
				}
			}

			/// <summary>
			/// Returns the matching synthetic DNS answer as a completed task.
			/// </summary>
			public Task<DnsTxtResponse> QueryTxtAsync (string domain, CancellationToken cancellationToken = default)
			{
				return Task.FromResult (QueryTxt (domain, cancellationToken));
			}

			/// <summary>
			/// Signs and optionally changes a test message before checking its serialized bytes for BIMI eligibility.
			/// </summary>
			internal async Task<Uri?> CheckAsync (string domain = "example.test", bool modified = false)
			{
				using var message = new MimeMessage { Body = new TextPart ("plain") { Text = "Order\r\n" } };
				using var source = new MemoryStream ();
				var signer = new DkimSigner (key, "example.test", "news", DkimSignatureAlgorithm.Ed25519Sha256);

				message.From.Add (MailboxAddress.Parse ("news@" + domain));
				message.Headers.Add (HeaderId.AuthenticationResults, "mx.example.test; dmarc=pass header.from=example.test");
				message.Prepare (EncodingConstraint.SevenBit);
				signer.Sign (message, [HeaderId.From]);
				if (modified)
					message.Body = new TextPart ("plain") { Text = "Changed\r\n" };

				message.WriteTo (source);
				source.Position = 0;
				return await SenderLogos.FindBimiAsync (source, domain, this, default);
			}
		}

		/// <summary>
		/// A forged Authentication-Results header cannot authorize a modified copy of an earlier valid message.
		/// </summary>
		[TestCase ("example.test")]
		[TestCase ("mail.example.test")]
		public async Task EachMessageMustAuthenticateBeforeUsingTheDomainLogo (string domain)
		{
			var resolver = new Resolver ();

			Assert.That (await resolver.CheckAsync (domain), Is.EqualTo (new Uri (Logo)));
			Assert.That (await resolver.CheckAsync (domain, modified: true), Is.Null);
			Assert.That (resolver.LogoQueries, Is.EqualTo (1));
		}

		/// <summary>
		/// Monitoring, sampling and testing do not meet the BIMI enforcement requirement.
		/// </summary>
		[TestCase ("v=DMARC1; p=none")]
		[TestCase ("v=DMARC1; p=quarantine; pct=50")]
		[TestCase ("v=DMARC1; p=reject; t=y")]
		public async Task NonEnforcingPoliciesSkipLogoDiscovery (string policy)
		{
			var resolver = new Resolver { Policy = policy };

			Assert.That (await resolver.CheckAsync (), Is.Null);
			Assert.That (resolver.LogoQueries, Is.Zero);
		}

		/// <summary>
		/// An opt-out, an unsafe URL or conflicting assertions cannot select a logo.
		/// </summary>
		[TestCase ("v=BIMI1; l=; a=;")]
		[TestCase ("v=BIMI1; l=http://assets.example.test/logo.svg")]
		[TestCase ("v=BIMI1; l=https://127.0.0.1/logo.svg")]
		[TestCase ("v=BIMI1; l=https://user@assets.example.test/logo.svg")]
		[TestCase (Assertion + " l=" + Logo)]
		public async Task RejectsInvalidOrAmbiguousLogoRecords (string record)
		{
			var resolver = new Resolver { Assertions = [record] };

			Assert.That (await resolver.CheckAsync (), Is.Null);
			resolver.Assertions = [Assertion, Assertion];
			Assert.That (await resolver.CheckAsync (), Is.Null);
		}

		/// <summary>
		/// Shared mailbox providers and non-domain inputs must not trigger logo requests.
		/// </summary>
		[TestCase ("name@gmail.com")]
		[TestCase ("name@OUTLOOK.com")]
		[TestCase ("sender@localhost")]
		[TestCase ("sender@[127.0.0.1]")]
		[TestCase ("Label <name@example.test>")]
		public void SkipsPersonalProvidersAndInvalidDomains (string address)
		{
			Assert.That (SenderLogos.Domain (address), Is.Null);
		}

		/// <summary>
		/// Remote artwork is rejected before the renderer can process active content or references.
		/// </summary>
		[TestCase ("<image href='https://assets.example.test/extra.png'/>")]
		[TestCase ("<script>alert(1)</script>")]
		[TestCase ("<use href='#recursive'/>")]
		[TestCase ("<path fill='url(https://assets.example.test/extra.svg)'/>")]
		[TestCase ("<style>@import 'theme.css';</style>")]
		public void BimiRendererRejectsActiveAndReferencedContent (string extra)
		{
			using var stream = new MemoryStream (Encoding.UTF8.GetBytes (Artwork.Replace ("</svg>", extra + "</svg>")));

			Assert.Throws<InvalidDataException> (() => SenderLogoImage.Render (stream, true));
		}

		sealed class Transport : HttpMessageHandler
		{
			/// <summary>
			/// Gets the expected requests with their synthetic responses in order.
			/// </summary>
			internal Queue<(string Url, HttpResponseMessage Response)> Responses { get; } = new Queue<(string, HttpResponseMessage)> ();

			/// <summary>
			/// Checks the anonymous request before delivering the next response.
			/// </summary>
			protected override Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var (url, response) = Responses.Dequeue ();

				Assert.That (request.RequestUri!.AbsoluteUri, Is.EqualTo (url));
				Assert.That (request.Headers.Authorization, Is.Null);
				Assert.That (request.Headers.Referrer, Is.Null);
				return Task.FromResult (response);
			}
		}

		/// <summary>
		/// SVG and favicon lookups produce pixels without forwarding the mailbox or following arbitrary redirects.
		/// </summary>
		[Test]
		public async Task RasterizesBrandArtworkAndFollowsOnlyGoogleFaviconRedirects ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var domain = SenderLogos.Domain ("private+tag@Shop.Example.test");
			var favicon = SenderLogos.Favicon (domain!);
			const string request = "https://www.google.com/s2/favicons?sz=96&domain=shop.example.test";
			const string target = "https://t1.gstatic.com/faviconV2?test";

			transport.Responses.Enqueue ((Logo, new HttpResponseMessage { Content = new StringContent (Artwork, Encoding.UTF8, "image/svg+xml") }));
			var png = await SenderLogos.DownloadAsync (http, new Uri (Logo), true, default);
			using var bitmap = SKBitmap.Decode (png!);

			Assert.That (bitmap.GetPixel (48, 48), Is.EqualTo (SKColors.Red));
			Assert.That (bitmap.GetPixel (0, 0), Is.EqualTo (SKColors.White));

			transport.Responses.Enqueue ((request, new HttpResponseMessage (HttpStatusCode.Redirect) { Headers = { Location = new Uri (target) } }));
			transport.Responses.Enqueue ((target, new HttpResponseMessage { Content = new ByteArrayContent (png!) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue ("image/png") } } }));
			var icon = await SenderLogos.DownloadAsync (http, favicon, false, default);
			using var decoded = SKBitmap.Decode (icon!);

			Assert.That (decoded.GetPixel (48, 48), Is.EqualTo (SKColors.Red));
			transport.Responses.Enqueue ((request, new HttpResponseMessage (HttpStatusCode.Redirect) { Headers = { Location = new Uri (Logo) } }));
			Assert.ThrowsAsync<InvalidDataException> (() => SenderLogos.DownloadAsync (http, favicon, false, default));
			Assert.That (transport.Responses, Is.Empty);
		}

		/// <summary>
		/// A missing or oversized response must not replace initials with a blank badge.
		/// </summary>
		[Test]
		public async Task MissingAndOversizedLogosDoNotReachTheRenderer ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var uri = new Uri (Logo);
			var oversized = new StringContent (Artwork.PadRight (32769), Encoding.UTF8, "image/svg+xml");

			transport.Responses.Enqueue ((Logo, new HttpResponseMessage (HttpStatusCode.NotFound)));
			transport.Responses.Enqueue ((Logo, new HttpResponseMessage { Content = oversized }));
			Assert.That (await SenderLogos.DownloadAsync (http, uri, true, default), Is.Null);
			Assert.ThrowsAsync<HttpRequestException> (() => SenderLogos.DownloadAsync (http, uri, true, default));
		}
	}
}
