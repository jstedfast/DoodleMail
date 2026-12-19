// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Http.Headers;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class RemoteImageDownloadTests
	{
		sealed class Transport : HttpMessageHandler
		{
			readonly Queue<string> locations;

			internal Transport (params string[] locations)
			{
				this.locations = new Queue<string> (locations);
			}

			/// <summary>
			/// Records each destination before returning the next redirect or the final image.
			/// </summary>
			internal List<Uri> Requests { get; } = new List<Uri> ();

			/// <summary>
			/// Returns a synthetic response without opening a network connection.
			/// </summary>
			protected override Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Requests.Add (request.RequestUri!);
				if (locations.TryDequeue (out var target)) {
					var redirect = new HttpResponseMessage (HttpStatusCode.MovedPermanently);
					redirect.Headers.Location = new Uri (target, UriKind.RelativeOrAbsolute);
					return Task.FromResult (redirect);
				}

				var response = new HttpResponseMessage (HttpStatusCode.OK) { Content = new ByteArrayContent ([1, 2, 3]) };
				response.Content.Headers.ContentType = new MediaTypeHeaderValue ("image/png");
				return Task.FromResult (response);
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task FollowsUpgradeAndRelativeRedirectToAllowedImage (bool once)
		{
			var transport = new Transport ("https://cdn.example.test/art/logo", "../image");
			using var http = new HttpClient (transport);
			var hosts = new HashSet<string> { "mail.example.test", "cdn.example.test" };

			var result = await RemoteImageDownload.FetchAsync (http, new Uri ("http://mail.example.test/logo"), once ? null : hosts.Contains, default);

			Assert.That (transport.Requests[^1].AbsoluteUri, Is.EqualTo ("https://cdn.example.test/image"));
			Assert.That (result.Bytes, Is.EqualTo (new byte[] { 1, 2, 3 }));
		}

		[TestCase ("https://other.example.test/image", false)]
		[TestCase ("http://cdn.example.test/image", true)]
		[TestCase ("https://localhost/image", true)]
		public void StopsBeforeContactingRejectedDestination (string destination, bool once)
		{
			var transport = new Transport ("https://cdn.example.test/first", destination);
			using var http = new HttpClient (transport);
			var hosts = new HashSet<string> { "mail.example.test", "cdn.example.test" };

			Assert.ThrowsAsync<HttpRequestException> (() => RemoteImageDownload.FetchAsync (http, new Uri ("http://mail.example.test/logo"), once ? null : hosts.Contains, default));
			Assert.That (transport.Requests.Count, Is.EqualTo (2));
		}

		[Test]
		public void RechecksPermissionOnSameHostRedirect ()
		{
			var transport = new Transport ("/next");
			using var http = new HttpClient (transport);

			Assert.ThrowsAsync<HttpRequestException> (() => RemoteImageDownload.FetchAsync (http, new Uri ("https://images.example.test/start"),
				_ => transport.Requests.Count == 0, default));
			Assert.That (transport.Requests, Has.Count.EqualTo (1));
		}

		[TestCase (" Images.Example.Test ", "images.example.test")]
		[TestCase ("b\u00fccher.example", "xn--bcher-kva.example")]
		[TestCase ("*.example.test", null)]
		[TestCase ("https://images.example.test", null)]
		[TestCase ("images.example.test/path", null)]
		[TestCase ("images.example.test:443", null)]
		[TestCase ("user@images.example.test", null)]
		[TestCase ("127.0.0.1", null)]
		[TestCase ("localhost", null)]
		public void AcceptsOnlyExactImageDomainNames (string text, string? expected)
		{
			Assert.That (RemoteImageDownload.ParseHost (text), Is.EqualTo (expected));
		}

		[Test]
		public void BoundsTheNumberOfRedirects ()
		{
			var transport = new Transport (Enumerable.Repeat ("/loop", 6).ToArray ());
			using var http = new HttpClient (transport);

			Assert.ThrowsAsync<HttpRequestException> (() => RemoteImageDownload.FetchAsync (http, new Uri ("https://mail.example.test/logo"), null, default));
			Assert.That (transport.Requests.Count, Is.EqualTo (6));
		}
	}
}
