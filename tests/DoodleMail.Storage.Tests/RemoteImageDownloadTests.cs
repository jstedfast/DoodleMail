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
			/// Gets the HTTP status used for redirects in this download.
			/// </summary>
			internal HttpStatusCode RedirectStatus { get; init; } = HttpStatusCode.MovedPermanently;

			/// <summary>
			/// Returns a synthetic response without opening a network connection.
			/// </summary>
			protected override Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Requests.Add (request.RequestUri!);
				if (locations.TryDequeue (out var target)) {
					var redirect = new HttpResponseMessage (RedirectStatus);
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
			var hosts = new HashSet<string> { "mail.example.test" };

			var result = await RemoteImageDownload.FetchAsync (http, new Uri ("http://mail.example.test/logo"), once ? null : hosts.Contains, default);

			Assert.That (transport.Requests[^1].AbsoluteUri, Is.EqualTo ("https://cdn.example.test/image"));
			Assert.That (result.Bytes, Is.EqualTo (new byte[] { 1, 2, 3 }));
		}

		/// <summary>
		/// Checks that following a redirect does not authorize a separate image on the destination host.
		/// </summary>
		/// <remarks>
		/// Only the original domain is trusted. The second download must stop before making a request.
		/// </remarks>
		[Test]
		public async Task RedirectPermissionAppliesOnlyToTheOriginalDownload ()
		{
			var destination = new Uri ("https://cdn.example.test/image");
			var transport = new Transport (destination.AbsoluteUri) { RedirectStatus = HttpStatusCode.Found };
			using var http = new HttpClient (transport);
			var hosts = new HashSet<string> { "mail.example.test" };

			await RemoteImageDownload.FetchAsync (http, new Uri ("https://mail.example.test/logo"), hosts.Contains, default);

			Assert.ThrowsAsync<HttpRequestException> (() => RemoteImageDownload.FetchAsync (http, destination, hosts.Contains, default));
			Assert.That (transport.Requests, Has.Count.EqualTo (2));
			Assert.That (transport.Requests[1], Is.EqualTo (destination));
		}

		[TestCase ("https://cdn.example.test:8443/image", false)]
		[TestCase ("http://cdn.example.test/image", false)]
		[TestCase ("https://localhost/image", false)]
		[TestCase ("http://cdn.example.test/image", true)]
		[TestCase ("https://localhost/image", true)]
		public void StopsBeforeContactingRejectedDestination (string destination, bool once)
		{
			var transport = new Transport ("https://cdn.example.test/first", destination);
			using var http = new HttpClient (transport);
			var hosts = new HashSet<string> { "mail.example.test" };

			var error = Assert.ThrowsAsync<HttpRequestException> (() => RemoteImageDownload.FetchAsync (http, new Uri ("http://mail.example.test/logo"), once ? null : hosts.Contains, default));

			Assert.That (error!.HttpRequestError, Is.Not.EqualTo (HttpRequestError.ConfigurationLimitExceeded));
			Assert.That (transport.Requests.Count, Is.EqualTo (2));
		}

		/// <summary>
		/// Checks that revoking permission for the original host stops an automatic download.
		/// </summary>
		/// <remarks>
		/// The first response arrives after permission was revoked, before the redirect is followed.
		/// </remarks>
		/// <param name="destination">A redirect on the original host or a different domain.</param>
		[TestCase ("/next")]
		[TestCase ("https://cdn.example.test/image")]
		public void RechecksOriginalHostPermissionOnRedirect (string destination)
		{
			var transport = new Transport (destination);
			using var http = new HttpClient (transport);

			Assert.ThrowsAsync<HttpRequestException> (() => RemoteImageDownload.FetchAsync (http, new Uri ("https://images.example.test/start"),
				host => host != "images.example.test" || transport.Requests.Count == 0, default));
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
			var transport = new Transport (Enumerable.Repeat ("/loop", 6).ToArray ()) { RedirectStatus = HttpStatusCode.Found };
			using var http = new HttpClient (transport);

			var error = Assert.ThrowsAsync<HttpRequestException> (() => RemoteImageDownload.FetchAsync (http, new Uri ("https://mail.example.test/logo"), null, default));

			Assert.That (error!.HttpRequestError, Is.EqualTo (HttpRequestError.ConfigurationLimitExceeded));
			Assert.That (error.StatusCode, Is.EqualTo (HttpStatusCode.Found));
			Assert.That (transport.Requests.Count, Is.EqualTo (6));
		}
	}
}
