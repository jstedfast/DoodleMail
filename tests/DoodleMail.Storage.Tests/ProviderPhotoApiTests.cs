// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Http.Headers;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ProviderPhotoApiTests
	{
		const string Address = "sender@example.test";
		const string Graph = "https://graph.microsoft.com/v1.0/";
		const string Google = "https://people.googleapis.com/v1/people:searchContacts";

		sealed class Transport : HttpMessageHandler
		{
			readonly Queue<(string Url, string? Token, HttpResponseMessage Response)> requests =
				new Queue<(string, string?, HttpResponseMessage)> ();

			/// <summary>
			/// Queues one expected GET, its bearer token (null for anonymous requests), and its response.
			/// </summary>
			internal void Expect (string url, string? token, HttpContent content, HttpStatusCode status = HttpStatusCode.OK)
			{
				requests.Enqueue ((url, token, new HttpResponseMessage (status) { Content = content }));
			}

			/// <summary>
			/// Verifies that every expected request was made.
			/// </summary>
			internal void AssertComplete ()
			{
				Assert.That (requests, Is.Empty);
			}

			/// <summary>
			/// Validates the destination and credentials before returning the queued synthetic response.
			/// </summary>
			protected override Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var expected = requests.Dequeue ();
				var auth = request.Headers.Authorization;

				Assert.That (request.Method, Is.EqualTo (HttpMethod.Get));
				Assert.That (request.RequestUri!.GetLeftPart (UriPartial.Path), Is.EqualTo (expected.Url));
				Assert.That (auth?.ToString (), Is.EqualTo (expected.Token == null ? null : "Bearer " + expected.Token));
				return Task.FromResult (expected.Response);
			}
		}

		static HttpContent Photo ()
		{
			var content = new ByteArrayContent ([1, 2, 3]);

			content.Headers.ContentType = new MediaTypeHeaderValue ("image/jpeg");
			return content;
		}

		/// <summary>
		/// A missing photo for an exact Graph contact permits a UPN lookup only with directory access enabled.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public async Task GraphUsesOnlyExactContactsAndFallsBackOnlyWhenEnabled (bool directory)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			const string token = "synthetic-graph-token";

			transport.Expect (Graph + "me/contacts", token, new StringContent ("""
				{"value":[
				  {"id":"prefix","emailAddresses":[{"address":"sender@example.test.invalid"}]},
				  {"id":"exact","emailAddresses":[{"address":"SENDER@example.test"}]}
				]}
				"""));
			transport.Expect (Graph + "me/contacts/exact/photo/$value", token, new StringContent (""), HttpStatusCode.NotFound);
			if (directory)
				transport.Expect (Graph + "users/sender%40example.test/photo/$value", token, Photo ());

			var result = await ProviderPhotoApi.FetchAsync (http, MailHost.Microsoft365, Address, token, directory, default);

			Assert.That (result, Is.EqualTo (directory ? new byte[] { 1, 2, 3 } : null));
			transport.AssertComplete ();
		}

		/// <summary>
		/// A Google contact photo must match the sender and come from a trusted host without the API token.
		/// </summary>
		[Test]
		public async Task GoogleUsesOnlyTheMatchingContactsTrustedNonDefaultPhotoWithoutAuthorization ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var token = Guid.NewGuid ().ToString ("N");

			transport.Expect (Google, token, new StringContent ("{}"));
			transport.Expect (Google, token, new StringContent ("""
				{"results":[
				  {"person":{"emailAddresses":[{"value":"sender@example.test.invalid"}],
				             "photos":[{"url":"https://lh3.googleusercontent.com/wrong"}]}},
				  {"person":{"emailAddresses":[{"value":"SENDER@example.test"}],"photos":[
				    {"default":true,"url":"https://lh3.googleusercontent.com/default"},
				    {"url":"https://lh3.googleusercontent.com.example.test/wrong"},
				    {"url":"https://lh3.googleusercontent.com/exact"}]}}
				]}
				"""));
			transport.Expect ("https://lh3.googleusercontent.com/exact", null, Photo ());

			var result = await ProviderPhotoApi.FetchAsync (http, MailHost.Gmail, Address, token, true, default);

			Assert.That (result, Is.EqualTo (new byte[] { 1, 2, 3 }));
			transport.AssertComplete ();
		}
	}
}
