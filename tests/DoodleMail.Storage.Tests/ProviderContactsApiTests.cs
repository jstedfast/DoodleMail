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
		const string FirstDelta = Graph + "?$select=displayName,emailAddresses,givenName,surname,companyName,createdDateTime,jobTitle,department,officeLocation,yomiCompanyName," +
			"homePhones,businessPhones,mobilePhone,homeAddress,businessAddress,otherAddress,birthday,businessHomePage,personalNotes,spouseName";
		const string Google = "https://people.googleapis.com/v1/people/me/connections?personFields=metadata,names,emailAddresses,organizations,phoneNumbers,addresses,birthdays,urls,biographies,events,relations" +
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
				"names":[{"displayName":"Alias"},{"displayName":"Primary","givenName":"Jean Marie","familyName":"van Dyke","metadata":{"primary":true}}],
				"organizations":[{"name":"Previous"},{"name":"Current","title":"Manager","department":"Sales","location":"West","phoneticName":"Kur-ent","metadata":{"primary":true}}],
				"birthdays":[{"date":{"year":1978,"month":1,"day":12}},{"date":{"month":2,"day":29},"metadata":{"primary":true}}],
				"events":[{"type":"other","date":{"year":1970}},{"type":"anniversary","date":{"month":2,"day":29}}],
				"relations":[{"type":"manager","person":"Other"},{"type":"spouse","person":"Lee"}],
				"biographies":[{"value":"<i>Primary</i>","contentType":"TEXT_HTML","metadata":{"primary":true}},{"value":"Plain\nnote","contentType":"TEXT_PLAIN"}],
				"urls":[{"type":"work","value":"https://work.example"},{"value":" "},{"formattedType":"Portfolio","value":"https://art.example"}],
				"phoneNumbers":[{"value":"123","type":"mobile"},{"value":" "},{"value":"456","type":"Hotline"}],
				"addresses":[{"formattedValue":" PO Box 12\nExample ","streetAddress":"Redundant","type":"home"},
				{"streetAddress":"Test Lane","city":"Town","postalCode":"12345","countryCode":"US","type":"work"},{}],
				"emailAddresses":[{"value":"one@example.test","type":"home"},{"value":"two@example.test","type":"custom","formattedType":"Mailing list"}]}],"nextPageToken":"a&b"}
				""");
			transport.Expect (url + "&pageToken=a%26b", """
				{"connections":[{"resourceName":"people/2","metadata":{"deleted":true}},
				{"resourceName":"people/3","names":[{"displayName":"Phone only"}]}],"nextSyncToken":"new"}
				""");

			var batch = await ProviderContactsApi.FetchAsync (http, MailHost.Gmail, "test", "old/sync", default);

			Assert.That (batch.ReplaceAll, Is.False);
			Assert.That (batch.Cursor, Is.EqualTo ("new"));
			Assert.That (batch.Changes.Select (change => change.Id), Is.EqualTo (new[] { "people/old", "people/1", "people/2", "people/3" }));
			Assert.That (batch.Changes.Select (change => change.IsDeleted), Is.EqualTo (new[] { true, false, true, false }));
			Assert.That (batch.Changes[3].DisplayName, Is.EqualTo ("Phone only"));
			Assert.That (batch.Changes[3].Addresses, Is.Empty);
			Assert.That (batch.Changes[0].Addresses, Is.Empty);
			Assert.That (batch.Changes[1].Addresses, Is.EqualTo (new[] {
				new ContactAddress ("Primary", "one@example.test"), new ContactAddress ("Primary", "two@example.test")
			}));
			Assert.That (batch.Changes[2].Addresses, Is.Empty);
			var person = batch.Changes[1];
			Assert.That ((person.GivenName, person.FamilyName, person.Company), Is.EqualTo (("Jean Marie", "van Dyke", "Current")));
			Assert.That ((person.WorkLocation, person.CompanyNamePronunciation), Is.EqualTo (("West", "Kur-ent")));
			Assert.That ((person.JobTitle, person.Department), Is.EqualTo (("Manager", "Sales")));
			Assert.That (person.EmailFields, Is.EqualTo (new[] { new ContactField ("Home", "one@example.test"), new ContactField ("Mailing list", "two@example.test") }));
			Assert.That (person.Phones, Is.EqualTo (new[] { new ContactField ("Mobile", "123"), new ContactField ("Hotline", "456") }));
			Assert.That (person.PostalAddresses, Is.EqualTo (new[] {
				new ContactField ("Home", "PO Box 12\nExample") { Parts = new ContactAddressParts ("Redundant", "", "", "", "") },
				new ContactField ("Work", "Test Lane\nTown\n12345\nUS") { Parts = new ContactAddressParts ("Test Lane", "Town", "", "US", "12345") }
			}));
			Assert.That (person.CreatedAt, Is.Null);
			Assert.That (person.Birthday, Is.EqualTo ("--02-29"));
			Assert.That ((person.Anniversary, person.SignificantOther), Is.EqualTo (("--02-29", "Lee")));
			Assert.That (person.Websites, Is.EqualTo (new[] { new ContactField ("Work", "https://work.example"), new ContactField ("Portfolio", "https://art.example") }));
			Assert.That (person.Notes, Is.EqualTo ("Plain\nnote"));
		}

		/// <summary>
		/// Cached postal fields round-trip with their components alongside legacy formatted-only JSON.
		/// </summary>
		[Test]
		public void CachedAddressJsonRetainsLegacyShapeWhenUnstructured ()
		{
			const string legacy = """{"Label":"Work","Value":"Unparsed address"}""";
			var flat = JsonSerializer.Deserialize<ContactField> (legacy)!;
			var structured = new ContactField ("Home", "Formatted") { Parts = new ContactAddressParts ("1 Lane", "City", "Region", "Country", "Code") };
			var fields = new[] { structured, flat };

			Assert.That (flat.Parts, Is.Null);
			Assert.That (JsonSerializer.Serialize (flat), Is.EqualTo (legacy));
			Assert.That (JsonSerializer.Deserialize<ContactField[]> (JsonSerializer.Serialize (fields)), Is.EqualTo (fields));
		}

		/// <summary>
		/// A birthday can have fewer than three components or only a provider-supplied description.
		/// </summary>
		[TestCase ("""{"date":{"year":2004,"month":2,"day":29},"text":"leap day"}""", "2004-02-29")]
		[TestCase ("""{"date":{"year":2004,"month":2}}""", "2004-02")]
		[TestCase ("""{"date":{"year":2004}}""", "2004")]
		[TestCase ("""{"text":"First day of spring"}""", "First day of spring")]
		public async Task PeoplePreservesBirthdayPrecision (string birthday, string expected)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect (Google, $$"""{"connections":[{"resourceName":"people/1","birthdays":[{{birthday}}]}],"nextSyncToken":"new"}""");
			var batch = await ProviderContactsApi.FetchAsync (http, MailHost.Gmail, "test", null, default);

			Assert.That (batch.Changes.Single ().Birthday, Is.EqualTo (expected));
		}

		/// <summary>
		/// Only text is extracted from HTML biographies; unsupported encodings are ignored.
		/// </summary>
		[TestCase ("TEXT_HTML", "A & B")]
		[TestCase ("CONTENT_TYPE_UNSPECIFIED", "A & B")]
		[TestCase ("UNKNOWN", "")]
		public async Task PeopleReadsBiographyAsText (string contentType, string expected)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect (Google, $$"""
				{"connections":[{"resourceName":"people/1","biographies":[{"value":"<b>A &amp; B</b>","contentType":"{{contentType}}"}]}],"nextSyncToken":"new"}
				""");
			var batch = await ProviderContactsApi.FetchAsync (http, MailHost.Gmail, "test", null, default);

			Assert.That (batch.Changes.Single ().Notes, Is.EqualTo (expected));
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
				{"value":[{"id":"one","displayName":"Ada","givenName":"Augusta Ada","surname":"King","companyName":"Engine Co",
				"jobTitle":"Manager","department":"Sales","officeLocation":"North","yomiCompanyName":"En-jin","homePhones":["123"],"businessPhones":["456","789"],"mobilePhone":" 111 ",
				"birthday":"1995-08-03T00:00:00+14:00","businessHomePage":"https://work.example","personalNotes":"First\nSecond","spouseName":"Lee",
				"homeAddress":{"street":"1 Test Lane","city":"Example","countryOrRegion":"UK"},"businessAddress":null,"otherAddress":{"street":null},
				"createdDateTime":"2022-10-12T08:30:45.123Z","emailAddresses":[{"address":"ada@example.test","name":"Looks like a label"}]}],"@odata.nextLink":"{{next}}"}
				""");
			transport.Expect (next, $$"""{"value":[],"@odata.deltaLink":"{{cursor}}"}""");
			transport.Expect (cursor, $$$"""
				{"value":[{"id":"one","@removed":{"reason":"deleted"}},{"id":"two","displayName":"Phone only","emailAddresses":[],"birthday":"1995-08-03T02:25:00+14:00"}],
				"@odata.deltaLink":"{{{Graph}}}?$deltatoken=again"}
				""");

			var full = await ProviderContactsApi.FetchAsync (http, MailHost.Microsoft365, "test", null, default);
			var delta = await ProviderContactsApi.FetchAsync (http, MailHost.Microsoft365, "test", full.Cursor, default);

			Assert.That (full.ReplaceAll, Is.True);
			Assert.That (full.Changes.Single ().Addresses.Single (), Is.EqualTo (new ContactAddress ("Ada", "ada@example.test")));
			var person = full.Changes.Single ();
			Assert.That ((person.GivenName, person.FamilyName, person.Company), Is.EqualTo (("Augusta Ada", "King", "Engine Co")));
			Assert.That ((person.WorkLocation, person.CompanyNamePronunciation), Is.EqualTo (("North", "En-jin")));
			Assert.That ((person.JobTitle, person.Department), Is.EqualTo (("Manager", "Sales")));
			Assert.That (person.EmailFields.Single (), Is.EqualTo (new ContactField ("", "ada@example.test")));
			Assert.That (person.Phones, Is.EqualTo (new[] { new ContactField ("Home", "123"), new ContactField ("Work", "456"),
				new ContactField ("Work", "789"), new ContactField ("Mobile", "111") }));
			Assert.That (person.PostalAddresses, Is.EqualTo (new[] { new ContactField ("Home", "1 Test Lane\nExample\nUK") {
				Parts = new ContactAddressParts ("1 Test Lane", "Example", "", "UK", "")
			} }));
			Assert.That (person.CreatedAt, Is.EqualTo (new DateTimeOffset (2022, 10, 12, 8, 30, 45, 123, TimeSpan.Zero)));
			Assert.That (person.Birthday, Is.EqualTo ("1995-08-03"));
			Assert.That ((person.Anniversary, person.SignificantOther), Is.EqualTo (("", "Lee")));
			Assert.That (person.Websites.Single (), Is.EqualTo (new ContactField ("Work", "https://work.example")));
			Assert.That (person.Notes, Is.EqualTo ("First\nSecond"));
			Assert.That (delta.ReplaceAll, Is.False);
			Assert.That (delta.Changes.Select (change => (change.Id, change.IsDeleted)), Is.EqualTo (new[] { ("one", true), ("two", false) }));
			Assert.That (delta.Changes[1].DisplayName, Is.EqualTo ("Phone only"));
			Assert.That (delta.Changes[1].Birthday, Is.EqualTo ("1995-08-03T02:25:00.0000000+14:00"));
			Assert.That (delta.Changes[1].Addresses, Is.Empty);
			Assert.That (delta.Cursor, Is.EqualTo (Graph + "?$deltatoken=again"));
		}

		/// <summary>
		/// Graph returns continuation links with the folder in OData key form, and those links also serve as the persisted cursor.
		/// </summary>
		[Test]
		public async Task GraphAcceptsKeySegmentContinuationLinks ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			const string keyed = "https://graph.microsoft.com/v1.0/me/contactFolders('book')/contacts/delta";
			const string next = keyed + "?$skiptoken=more";
			const string cursor = keyed + "?$deltatoken=first";

			transport.Expect (FirstGraph, """{"value":[{"parentFolderId":"book"}]}""");
			transport.Expect (FirstDelta, $$"""{"value":[{"id":"one","displayName":"Ada"}],"@odata.nextLink":"{{next}}"}""");
			transport.Expect (next, $$"""{"value":[{"id":"two","displayName":"Lee"}],"@odata.deltaLink":"{{cursor}}"}""");
			transport.Expect (cursor, $$$"""{"value":[{"id":"one","@removed":{"reason":"deleted"}}],"@odata.deltaLink":"{{{keyed}}}?$deltatoken=again"}""");

			var full = await ProviderContactsApi.FetchAsync (http, MailHost.Microsoft365, "test", null, default);
			var delta = await ProviderContactsApi.FetchAsync (http, MailHost.Microsoft365, "test", full.Cursor, default);

			Assert.That (full.Changes.Select (change => change.Id), Is.EqualTo (new[] { "one", "two" }));
			Assert.That (full.Cursor, Is.EqualTo (cursor));
			Assert.That (delta.Changes.Single ().IsDeleted, Is.True);
			Assert.That (delta.Cursor, Is.EqualTo (keyed + "?$deltatoken=again"));
		}

		/// <summary>
		/// An untrusted next or delta link cannot receive a token, escape the folder, or become the committed cursor.
		/// </summary>
		[TestCase ("@odata.nextLink", "https://graph.microsoft.com.example.test/v1.0/me/contactFolders/book/contacts/delta?$skiptoken=x")]
		[TestCase ("@odata.nextLink", "https://graph.microsoft.com/v1.0/me/contactFolders/other/contacts/delta?$skiptoken=x")]
		[TestCase ("@odata.nextLink", "https://graph.microsoft.com/v1.0/me/contactFolders('other')/contacts/delta?$skiptoken=x")]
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
