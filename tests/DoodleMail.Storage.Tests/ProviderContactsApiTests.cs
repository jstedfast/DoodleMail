// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text.Json;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ProviderContactsApiTests
	{
		const string Graph = "https://graph.microsoft.com/v1.0/me/contactFolders/book/contacts/delta";
		const string FirstGraph = "https://graph.microsoft.com/v1.0/me/contacts?$select=parentFolderId&$top=1";
		const string FirstDelta = Graph + "?$select=displayName,emailAddresses";
		const string Google = "https://people.googleapis.com/v1/people/me/connections?personFields=metadata,names,emailAddresses" +
			"&sources=READ_SOURCE_TYPE_CONTACT&requestSyncToken=true&pageSize=500";

		sealed class Transport : HttpMessageHandler
		{
			readonly Queue<(string Url, string Json, HttpStatusCode Status)> replies = new Queue<(string, string, HttpStatusCode)> ();

			/// <summary>
			/// Queues a response for an authenticated request to exactly this URL.
			/// </summary>
			internal void Expect (string url, string json, HttpStatusCode status = HttpStatusCode.OK)
			{
				replies.Enqueue ((url, json, status));
			}

			/// <summary>
			/// Returns the next response only if the destination, order and credentials match.
			/// </summary>
			protected override Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var expected = replies.Dequeue ();

				Assert.That (request.Method, Is.EqualTo (HttpMethod.Get));
				Assert.That (request.RequestUri!.AbsoluteUri, Is.EqualTo (expected.Url));
				Assert.That (request.Headers.Authorization?.ToString (), Is.EqualTo ("Bearer test"));
				return Task.FromResult (new HttpResponseMessage (expected.Status) { Content = new StringContent (expected.Json) });
			}
		}

		/// <summary>
		/// A Google sync preserves the sync parameters on opaque page-token requests and processes tombstones.
		/// </summary>
		[Test]
		public async Task PeopleReadsEveryChangeBeforeReturningTheCursor ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var url = Google + "&syncToken=old%2Fsync";

			transport.Expect (url, """
				{"connections":[{"resourceName":"people/1","metadata":{"previousResourceNames":["people/old"]},
				"names":[{"displayName":"Alias"},{"displayName":"Primary","metadata":{"primary":true}}],
				"emailAddresses":[{"value":"one@example.test"},{"value":"two@example.test"}]}],"nextPageToken":"a&b"}
				""");
			transport.Expect (url + "&pageToken=a%26b", """
				{"connections":[{"resourceName":"people/2","metadata":{"deleted":true}}],"nextSyncToken":"new"}
				""");

			var batch = await ProviderContactsApi.FetchAsync (http, MailHost.Gmail, "test", "old/sync", default);

			Assert.That (batch.ReplaceAll, Is.False);
			Assert.That (batch.Cursor, Is.EqualTo ("new"));
			Assert.That (batch.Changes.Select (change => change.Id), Is.EqualTo (new[] { "people/old", "people/1", "people/2" }));
			Assert.That (batch.Changes[0].Addresses, Is.Empty);
			Assert.That (batch.Changes[1].Addresses, Is.EqualTo (new[] {
				new ContactAddress ("Primary", "one@example.test"), new ContactAddress ("Primary", "two@example.test")
			}));
			Assert.That (batch.Changes[2].Addresses, Is.Empty);
		}

		/// <summary>
		/// An expired cursor mid-round discards earlier pages and returns only a fresh snapshot.
		/// </summary>
		[Test]
		public async Task PeopleRestartsAnExpiredRoundWithoutKeepingPartialChanges ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect (Google + "&syncToken=old", """{"connections":[{"resourceName":"discard"}],"nextPageToken":"next"}""");
			transport.Expect (Google + "&syncToken=old&pageToken=next", "", HttpStatusCode.Gone);
			transport.Expect (Google, """{"nextSyncToken":"fresh"}""");

			var batch = await ProviderContactsApi.FetchAsync (http, MailHost.Gmail, "test", "old", default);

			Assert.That (batch.ReplaceAll, Is.True);
			Assert.That (batch.Changes, Is.Empty);
			Assert.That (batch.Cursor, Is.EqualTo ("fresh"));
		}

		/// <summary>
		/// Graph discovers the default folder, completes all pages, then resumes there and applies removals.
		/// </summary>
		[Test]
		public async Task GraphContinuesFromTheCompletedDefaultFolderDelta ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			const string next = Graph + "?$skiptoken=more";
			const string cursor = Graph + "?$deltatoken=first";

			transport.Expect (FirstGraph, """{"value":[{"parentFolderId":"book"}]}""");
			transport.Expect (FirstDelta, $$"""
				{"value":[{"id":"one","displayName":"Ada","emailAddresses":[{"address":"ada@example.test"}]}],"@odata.nextLink":"{{next}}"}
				""");
			transport.Expect (next, $$"""{"value":[],"@odata.deltaLink":"{{cursor}}"}""");
			transport.Expect (cursor, $$$"""
				{"value":[{"id":"one","@removed":{"reason":"deleted"}}],"@odata.deltaLink":"{{{Graph}}}?$deltatoken=again"}
				""");

			var full = await ProviderContactsApi.FetchAsync (http, MailHost.Microsoft365, "test", null, default);
			var delta = await ProviderContactsApi.FetchAsync (http, MailHost.Microsoft365, "test", full.Cursor, default);

			Assert.That (full.ReplaceAll, Is.True);
			Assert.That (full.Changes.Single ().Addresses.Single (), Is.EqualTo (new ContactAddress ("Ada", "ada@example.test")));
			Assert.That (delta.ReplaceAll, Is.False);
			Assert.That (delta.Changes.Single ().Id, Is.EqualTo ("one"));
			Assert.That (delta.Changes.Single ().Addresses, Is.Empty);
			Assert.That (delta.Cursor, Is.EqualTo (Graph + "?$deltatoken=again"));
		}

		/// <summary>
		/// An untrusted next or delta link cannot receive a token, escape the folder, or become the committed cursor.
		/// </summary>
		[TestCase ("@odata.nextLink", "https://graph.microsoft.com.example.test/v1.0/me/contactFolders/book/contacts/delta?$skiptoken=x")]
		[TestCase ("@odata.nextLink", "https://graph.microsoft.com/v1.0/me/contactFolders/other/contacts/delta?$skiptoken=x")]
		[TestCase ("@odata.deltaLink", "https://graph.microsoft.com/v1.0/users?$deltatoken=x")]
		public void GraphRejectsUnsafeLinks (string property, string link)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			const string cursor = Graph + "?$deltatoken=old";

			transport.Expect (cursor, JsonSerializer.Serialize (new Dictionary<string, object> { ["value"] = Array.Empty<object> (), [property] = link }));

			Assert.ThrowsAsync<InvalidDataException> (() => ProviderContactsApi.FetchAsync (http, MailHost.Microsoft365, "test", cursor, default));
		}

		/// <summary>
		/// A corrupt persisted URL triggers default-folder discovery; an empty folder is probed again at the next refresh.
		/// </summary>
		[Test]
		public async Task GraphRediscoversAnEmptyFolderInsteadOfUsingAnInvalidCursor ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect (FirstGraph, """{"value":[]}""");
			transport.Expect (FirstGraph, """{"value":[{"parentFolderId":"book"}]}""");
			transport.Expect (FirstDelta, $$"""{"value":[{"id":"new"}],"@odata.deltaLink":"{{Graph}}?$deltatoken=new"}""");

			var empty = await ProviderContactsApi.FetchAsync (http, MailHost.Microsoft365, "test", "https://example.test/invalid", default);
			var populated = await ProviderContactsApi.FetchAsync (http, MailHost.Microsoft365, "test", empty.Cursor, default);

			Assert.That (empty.ReplaceAll, Is.True);
			Assert.That (empty.Changes, Is.Empty);
			Assert.That (populated.ReplaceAll, Is.True);
			Assert.That (populated.Changes.Single ().Id, Is.EqualTo ("new"));
		}

		[TestCase ("""{"error":{"code":403,"message":"People API is disabled for this project."}}""", "People API is disabled for this project.")]
		[TestCase ("<html>Forbidden</html>", "403 Forbidden")]
		public void PeopleReportsTheReasonForDeniedContactAccess (string body, string expected)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect (Google, body, HttpStatusCode.Forbidden);
			var error = Assert.ThrowsAsync<HttpRequestException> (() => ProviderContactsApi.FetchAsync (http, MailHost.Gmail, "test", null, default));

			Assert.That (error!.StatusCode, Is.EqualTo (HttpStatusCode.Forbidden));
			Assert.That (error.Message, Does.Contain (expected));
		}

		/// <summary>
		/// A later page that fails authentication never becomes a successful partial sync or an automatic retry.
		/// </summary>
		[Test]
		public void PeoplePropagatesAuthenticationFailures ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect (Google + "&syncToken=old", """{"connections":[{"resourceName":"discard"}],"nextPageToken":"next"}""");
			transport.Expect (Google + "&syncToken=old&pageToken=next", "", HttpStatusCode.Unauthorized);

			var error = Assert.ThrowsAsync<HttpRequestException> (() => ProviderContactsApi.FetchAsync (http, MailHost.Gmail, "test", "old", default));
			Assert.That (error!.StatusCode, Is.EqualTo (HttpStatusCode.Unauthorized));
		}
	}
}
