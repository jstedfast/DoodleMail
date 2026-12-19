// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text.Json.Nodes;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ProviderContactEditorTests
	{
		const string GoogleUrl = "https://people.googleapis.com/v1/people/c1";
		const string GoogleFields = "personFields=metadata,names,emailAddresses,organizations,phoneNumbers,addresses,birthdays,urls,biographies,events,relations&sources=READ_SOURCE_TYPE_CONTACT";
		const string GraphUrl = "https://graph.microsoft.com/v1.0/me/contacts/C%2F1%3D";
		const string GraphFields = "$select=id,changeKey,displayName,emailAddresses,givenName,surname,companyName,createdDateTime,jobTitle,department,officeLocation,yomiCompanyName," +
			"homePhones,businessPhones,mobilePhone,homeAddress,businessAddress,otherAddress,birthday,businessHomePage,personalNotes,spouseName";
		const string GooglePerson = """
			{"resourceName":"people/c1","etag":"person-version","metadata":{"sources":[{"type":"CONTACT","id":"c1","etag":"source-version"}]},
			"phoneNumbers":[{"value":"555"}],"addresses":[{"type":"work","formattedValue":"1 Lane"}],
			"organizations":[{"name":"Engine Co","title":"Engineer","department":"Research"}],
			"birthdays":[{"date":{"month":4,"day":23}}],"urls":[{"type":"work","value":"https://work.example"}],"biographies":[{"value":"Original note"}],
			"names":[{"displayName":"Dr Ada M Lovelace","givenName":"Ada","middleName":"M","honorificPrefix":"Dr","familyName":"Lovelace",
			"metadata":{"source":{"type":"CONTACT","id":"c1"},"primary":true}}],
			"emailAddresses":[{"value":"old1@test","type":"home","metadata":{"source":{"type":"CONTACT","id":"c1"}}},
			{"value":"old2@test","type":"custom","displayName":"Correspondence","metadata":{"source":{"type":"CONTACT","id":"c1"},"sourcePrimary":true}}]}
			""";
		const string GraphContact = """
			{"id":"C/1=","@odata.etag":"W/\"exact-tag\"","changeKey":"key","givenName":"Ada","surname":"Lovelace",
			"birthday":"1980-04-23T00:00:00Z","businessHomePage":"https://work.example","personalNotes":"Original note",
			"displayName":"The Countess","middleName":"M","companyName":"Engine Co","createdDateTime":"2020-05-04T00:00:00Z","emailAddresses":[{"name":"Private","address":"old1@test"},
			{"name":"Letters","address":"old2@test"}],"businessPhones":["555"],"jobTitle":"Engineer","department":"Research","businessAddress":{"street":"1 Lane"}}
			""";

		sealed class Transport : HttpMessageHandler
		{
			readonly Queue<(HttpMethod Method, string Url, string Json, HttpStatusCode Status)> replies = new Queue<(HttpMethod, string, string, HttpStatusCode)> ();

			/// <summary>
			/// Gets the last patch body for inspection.
			/// </summary>
			internal JsonObject? Patch { get; private set; }

			/// <summary>
			/// Gets the bytes sent with a JPEG content type on a Graph photo upload.
			/// </summary>
			internal byte[]? Jpeg { get; private set; }

			/// <summary>
			/// Gets the version precondition on the last write.
			/// </summary>
			internal string? IfMatch { get; private set; }

			/// <summary>
			/// Adds the only allowed next request and its response.
			/// </summary>
			internal void Expect (HttpMethod method, string url, string json, HttpStatusCode status = HttpStatusCode.OK)
			{
				replies.Enqueue ((method, url, json, status));
			}

			/// <summary>
			/// Verifies the credential destination and captures a request without network access.
			/// </summary>
			protected override async Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var expected = replies.Dequeue ();

				Assert.That (request.Method, Is.EqualTo (expected.Method));
				Assert.That (request.RequestUri!.AbsoluteUri, Is.EqualTo (expected.Url));
				Assert.That (request.Headers.Authorization?.ToString (), Is.EqualTo ("Bearer secret"));

				IfMatch = request.Headers.IfMatch.SingleOrDefault ()?.ToString ();
				if (request.Content?.Headers.ContentType?.MediaType == "image/jpeg") {
					Jpeg = await request.Content.ReadAsByteArrayAsync (cancellationToken);
				} else if (request.Content != null) {
					Patch = JsonNode.Parse (await request.Content!.ReadAsStringAsync (cancellationToken))!.AsObject ();
				}
				return new HttpResponseMessage (expected.Status) { Content = new StringContent (expected.Json) };
			}

			/// <summary>
			/// Only the provider's id and canonical contact populate the cache, even when it returns no addresses.
			/// </summary>
			[TestCase (true)]
			[TestCase (false)]
			public async Task CreateReturnsProviderIdentityAndAddresslessPerson (bool google)
			{
				var transport = new Transport ();
				using var http = new HttpClient (transport);
				var response = JsonNode.Parse (google ? GooglePerson : GraphContact)!.AsObject ();
				response["emailAddresses"] = new JsonArray ();
				transport.Expect (HttpMethod.Post, google ? "https://people.googleapis.com/v1/people:createContact?" + GoogleFields :
					"https://graph.microsoft.com/v1.0/me/contacts", response.ToJsonString (), google ? HttpStatusCode.OK : HttpStatusCode.Created);

				var change = await ProviderContactsApi.CreateContactAsync (http, google ? MailHost.Gmail : MailHost.Microsoft365,
					"secret", "Input", "Name", ["submitted@test", ""], default);

				Assert.That (JsonNode.DeepEquals (transport.Patch, JsonNode.Parse (google ?
					"""{"names":[{"givenName":"Input","familyName":"Name"}],"emailAddresses":[{"value":"submitted@test"}]}""" :
					"""{"givenName":"Input","surname":"Name","emailAddresses":[{"address":"submitted@test"}]}""")), Is.True);
				Assert.That (change.Id, Is.EqualTo (google ? "people/c1" : "C/1="));
				Assert.That (change.GivenName, Is.EqualTo ("Ada"));
				Assert.That (change.Addresses, Is.Empty);
				Assert.That (change.IsDeleted, Is.False);
				Assert.That ((change.JobTitle, change.Department), Is.EqualTo (("Engineer", "Research")));
				Assert.That (change.Phones.Single (), Is.EqualTo (new ContactField (google ? "" : "Work", "555")));
				Assert.That (change.PostalAddresses.Single (), Is.EqualTo (new ContactField ("Work", "1 Lane") {
					Parts = google ? null : new ContactAddressParts ("1 Lane", "", "", "", "")
				}));
				Assert.That (change.Birthday, Is.EqualTo (google ? "--04-23" : "1980-04-23"));
				Assert.That (change.Websites.Single (), Is.EqualTo (new ContactField ("Work", "https://work.example")));
				Assert.That (change.Notes, Is.EqualTo ("Original note"));
			}

			/// <summary>
			/// An unreadable success response does not trigger a second create or a speculative cache record.
			/// </summary>
			[Test]
			public void AmbiguousCreateIsNeverRetried ()
			{
				var transport = new Transport ();
				using var http = new HttpClient (transport);
				transport.Expect (HttpMethod.Post, "https://graph.microsoft.com/v1.0/me/contacts", "", HttpStatusCode.Created);

				Assert.CatchAsync<System.Text.Json.JsonException> (() => ProviderContactsApi.CreateContactAsync (http,
					MailHost.Microsoft365, "secret", "Ada", "", [], default));
			}

			/// <summary>
			/// Delete rechecks the exact displayed version, checks local consent and sends the Graph entity tag.
			/// </summary>
			[TestCase (true)]
			[TestCase (false)]
			public async Task ConfirmedDeleteReturnsTombstone (bool google)
			{
				var transport = new Transport ();
				using var http = new HttpClient (transport);
				var provider = google ? MailHost.Gmail : MailHost.Microsoft365;
				var url = google ? GoogleUrl + "?" + GoogleFields : GraphUrl + "?" + GraphFields;
				var reply = google ? GooglePerson : GraphContact;
				bool checkedAccount = false;
				transport.Expect (HttpMethod.Get, url, reply);
				transport.Expect (HttpMethod.Get, url, reply);
				transport.Expect (HttpMethod.Delete, google ? GoogleUrl + ":deleteContact" : GraphUrl, "", google ? HttpStatusCode.OK : HttpStatusCode.NoContent);

				var snapshot = await ProviderContactsApi.OpenEditorAsync (http, provider, "secret", google ? "people/c1" : "C/1=", default);
				var change = await ProviderContactsApi.DeleteContactAsync (http, provider, "secret", snapshot, () => checkedAccount = true, default);

				Assert.That (change.Id, Is.EqualTo (snapshot.Id));
				Assert.That (change.IsDeleted, Is.True);
				Assert.That (checkedAccount, Is.True);
				Assert.That (transport.IfMatch, Is.EqualTo (google ? null : "W/\"exact-tag\""));
			}

			/// <summary>
			/// A contact version or local account change during confirmation prevents the delete request itself.
			/// </summary>
			[TestCase (true, false)]
			[TestCase (false, false)]
			[TestCase (true, true)]
			[TestCase (false, true)]
			public async Task StaleConfirmationNeverSendsDelete (bool google, bool staleAccount)
			{
				var transport = new Transport ();
				using var http = new HttpClient (transport);
				var provider = google ? MailHost.Gmail : MailHost.Microsoft365;
				var url = google ? GoogleUrl + "?" + GoogleFields : GraphUrl + "?" + GraphFields;
				var reply = google ? GooglePerson : GraphContact;
				transport.Expect (HttpMethod.Get, url, reply);
				transport.Expect (HttpMethod.Get, url, staleAccount ? reply : reply.Replace (google ? "source-version" : "exact-tag", "new-version"));

				var snapshot = await ProviderContactsApi.OpenEditorAsync (http, provider, "secret", google ? "people/c1" : "C/1=", default);
				AsyncTestDelegate remove = async () => await ProviderContactsApi.DeleteContactAsync (http, provider, "secret", snapshot,
					() => throw new OperationCanceledException (), default);
				if (staleAccount)
					Assert.ThrowsAsync<OperationCanceledException> (remove);
				else
					Assert.That (Assert.ThrowsAsync<HttpRequestException> (remove)!.StatusCode, Is.EqualTo (HttpStatusCode.PreconditionFailed));
			}
		}

		/// <summary>
		/// A reviewed copy retains metadata on the matching email slot and never transfers removed metadata to new values.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task CopyReplacesOnlyTheReviewedProviderSlots (bool google)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var provider = google ? MailHost.Gmail : MailHost.Microsoft365;
			transport.Expect (HttpMethod.Get, google ? GoogleUrl + "?" + GoogleFields : GraphUrl + "?" + GraphFields, google ? GooglePerson : GraphContact);
			var original = await ProviderContactsApi.OpenEditorAsync (http, provider, "secret", google ? "people/c1" : "C/1=", default);
			var desired = original.Details! with {
				DisplayName = "Reviewed name", EmailFields = [new ContactField ("Work", "new@test"), original.Details.EmailFields[1]]
			};

			var patch = ProviderContactsApi.PrepareCopyEdit (original, desired);
			var emails = patch["emailAddresses"]!.AsArray ();
			var address = google ? "value" : "address";

			Assert.That (emails.Select (e => (string?) e![address]), Is.EqualTo (new[] { "old2@test", "new@test" }));
			if (google) {
				Assert.That ((bool?) emails[0]!["metadata"]!["sourcePrimary"], Is.True);
				Assert.That (emails[1]!["metadata"], Is.Null);
				Assert.That ((string?) emails[1]!["type"], Is.EqualTo ("work"));
				Assert.That (patch.ContainsKey ("names"), Is.False);
			} else {
				Assert.That ((string?) emails[0]!["name"], Is.EqualTo ("Letters"));
				Assert.That (emails[1]!["name"], Is.Null);
				Assert.That ((string?) patch["displayName"], Is.EqualTo ("Reviewed name"));
				Assert.Throws<ArgumentException> (() => ProviderContactsApi.PrepareCopyEdit (original, desired with {
					Phones = [new ContactField ("Mobile", "123"), new ContactField ("Mobile", "456")]
				}));
			}
		}

		/// <summary>
		/// When two original entries have the same mailbox, a surviving labeled entry keeps its own provider metadata.
		/// </summary>
		[Test]
		public async Task CopyKeepsTheExactGoogleSlotWhenAddressesRepeat ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, GooglePerson.Replace ("old1@test", "old2@test"));
			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			var desired = original.Details! with { EmailFields = [original.Details.EmailFields[1]] };

			var patch = ProviderContactsApi.PrepareCopyEdit (original, desired);
			var survivor = patch["emailAddresses"]!.AsArray ().Single ();
			Assert.That ((string?) survivor!["type"], Is.EqualTo ("custom"));
			Assert.That ((bool?) survivor["metadata"]!["sourcePrimary"], Is.True);
		}

		/// <summary>
		/// Uploads the portrait to the confirmed contact identity in the format expected by its provider.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task UploadsImportedPhoto (bool google)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var provider = google ? MailHost.Gmail : MailHost.Microsoft365;
			var photo = Convert.FromBase64String (VCardKitTests.PhotoPng);
			transport.Expect (google ? HttpMethod.Patch : HttpMethod.Put, google ? GoogleUrl + ":updateContactPhoto" : GraphUrl + "/photo/$value", "");

			await ProviderContactsApi.UploadPhotoAsync (http, provider, "secret", google ? "people/c1" : "C/1=", photo, default);

			if (google) {
				Assert.That ((string?) transport.Patch!["photoBytes"], Is.EqualTo (VCardKitTests.PhotoPng));
			} else {
				using var stream = new MemoryStream (transport.Jpeg!);
				using var codec = SkiaSharp.SKCodec.Create (stream);
				Assert.That (codec.EncodedFormat, Is.EqualTo (SkiaSharp.SKEncodedImageFormat.Jpeg));
				Assert.That ((codec.Info.Width, codec.Info.Height), Is.EqualTo ((2, 1)));
			}
		}

		[Test]
		public void PhotoUploadRefusalIsReportedWithoutRecreatingContact ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			transport.Expect (HttpMethod.Patch, GoogleUrl + ":updateContactPhoto", "", HttpStatusCode.Forbidden);

			var error = Assert.ThrowsAsync<HttpRequestException> (() => ProviderContactsApi.UploadPhotoAsync (http, MailHost.Gmail, "secret",
				"people/c1", Convert.FromBase64String (VCardKitTests.PhotoPng), default));
			Assert.That (error!.StatusCode, Is.EqualTo (HttpStatusCode.Forbidden));
		}

		/// <summary>
		/// Creating a contact from details alone writes labeled provider slots and uses the returned identity.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task CreateWithPersonalDetails (bool google)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var provider = google ? MailHost.Gmail : MailHost.Microsoft365;
			var details = new ContactChange ("", []) {
				DisplayName = "Custom display name", Company = "Example", JobTitle = "Engineer", Department = "Research", Notes = "Line 1\nLine 2",
				WorkLocation = "West", CompanyNamePronunciation = "Eg-zam-pul",
				Anniversary = google ? "--02-29" : "", SignificantOther = "Lee",
				Birthday = google ? "--02-29" : "2000-02-29", Phones = [new ContactField ("Work", "123"), new ContactField ("Mobile", "9")],
				PostalAddresses = [new ContactField ("Home", "1 Lane\nTown")], Websites = [new ContactField ("Work", "https://example.test")]
			};
			transport.Expect (HttpMethod.Post, google ? "https://people.googleapis.com/v1/people:createContact?" + GoogleFields :
				"https://graph.microsoft.com/v1.0/me/contacts", google ? GooglePerson : GraphContact, google ? HttpStatusCode.OK : HttpStatusCode.Created);

			var saved = await ProviderContactsApi.CreateContactAsync (http, provider, "secret", "", "", [], details, default);
			var expected = JsonNode.Parse (google ? """
				{"organizations":[{"name":"Example","title":"Engineer","department":"Research","location":"West","phoneticName":"Eg-zam-pul"}],"biographies":[{"value":"Line 1\nLine 2","contentType":"TEXT_PLAIN"}],
				"birthdays":[{"date":{"month":2,"day":29}}],"phoneNumbers":[{"type":"work","value":"123"},{"type":"mobile","value":"9"}],
				"events":[{"type":"anniversary","date":{"month":2,"day":29}}],"relations":[{"type":"partner","person":"Lee"}],
				"addresses":[{"type":"home","formattedValue":"1 Lane\nTown"}],"urls":[{"type":"work","value":"https://example.test"}]}
				""" : """
				{"displayName":"Custom display name","companyName":"Example","jobTitle":"Engineer","department":"Research","personalNotes":"Line 1\nLine 2","birthday":"2000-02-29T00:00:00Z",
				"spouseName":"Lee","officeLocation":"West","yomiCompanyName":"Eg-zam-pul",
				"businessPhones":["123"],"mobilePhone":"9","homeAddress":{"street":"1 Lane\nTown"},"businessHomePage":"https://example.test"}
				""");

			Assert.That (JsonNode.DeepEquals (transport.Patch, expected), Is.True);
			Assert.That (saved.Id, Is.EqualTo (google ? "people/c1" : "C/1="));
			Assert.That (saved.Company, Is.EqualTo ("Engine Co"));
		}

		/// <summary>
		/// Structured creation sends each native component and does not flatten a multiline street.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task CreateWithStructuredAddress (bool google)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var field = new ContactField ("Home", "1 Lane\nSuite 2\nCity\nRegion\nUK\nCode") {
				Parts = new ContactAddressParts ("1 Lane\nSuite 2", "City", "Region", "UK", "Code")
			};
			var details = new ContactChange ("", []) { PostalAddresses = [field] };
			transport.Expect (HttpMethod.Post, google ? "https://people.googleapis.com/v1/people:createContact?" + GoogleFields :
				"https://graph.microsoft.com/v1.0/me/contacts", google ? GooglePerson : GraphContact, google ? HttpStatusCode.OK : HttpStatusCode.Created);

			await ProviderContactsApi.CreateContactAsync (http, google ? MailHost.Gmail : MailHost.Microsoft365, "secret", "", "", [], details, default);

			Assert.That (JsonNode.DeepEquals (transport.Patch, JsonNode.Parse (google ? """
				{"addresses":[{"type":"home","streetAddress":"1 Lane\nSuite 2","city":"City","region":"Region","country":"UK","postalCode":"Code"}]}
				""" : """
				{"homeAddress":{"street":"1 Lane\nSuite 2","city":"City","state":"Region","countryOrRegion":"UK","postalCode":"Code"}}
				""")), Is.True);
		}

		/// <summary>
		/// Clearing the last details of the primary organization leaves secondary organizations intact.
		/// </summary>
		[Test]
		public async Task GoogleClearsPrimaryWorkDetails ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var person = JsonNode.Parse (GooglePerson)!;
			person["organizations"] = JsonNode.Parse ("""
				[{"name":"Former","metadata":{"source":{"type":"CONTACT","id":"c1"}}},
				{"location":"West","phoneticName":"Kur-ent","metadata":{"primary":true,"source":{"type":"CONTACT","id":"c1"}}}]
				""");
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, person.ToJsonString ());
			transport.Expect (HttpMethod.Patch, GoogleUrl + ":updateContact?updatePersonFields=organizations&" + GoogleFields, GooglePerson);

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			var details = original.Details! with { WorkLocation = "", CompanyNamePronunciation = "" };
			await ProviderContactsApi.SaveEditAsync (http, MailHost.Gmail, "secret", original, original.GivenName, original.FamilyName,
				original.Addresses, details, default);

			person["organizations"]!.AsArray ().RemoveAt (1);
			Assert.That (JsonNode.DeepEquals (transport.Patch!["organizations"], person["organizations"]), Is.True);
		}

		/// <summary>
		/// An edit preserves Google's unexposed components and metadata, discarding a country code only when its country changes.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task GooglePreservesHiddenAddressComponents (bool countryChanged)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var person = JsonNode.Parse (GooglePerson)!;
			var address = JsonNode.Parse ("""
				{"formattedValue":"Original","poBox":"Box 1","extendedAddress":"Suite 4","country":"United States","countryCode":"US","region":"WA",
				"metadata":{"primary":true,"source":{"type":"CONTACT","id":"c1"}}}
				""")!.AsObject ();
			var box = JsonNode.Parse ("""{"poBox":"Box 2","metadata":{"source":{"type":"CONTACT","id":"c1"}}}""")!;
			person["addresses"] = new JsonArray (address, box);
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, person.ToJsonString ());
			transport.Expect (HttpMethod.Patch, GoogleUrl + ":updateContact?updatePersonFields=addresses&" + GoogleFields, GooglePerson);

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			var fields = original.Details!.PostalAddresses;
			var edited = new ContactField ("", "City") { Parts = fields[0].Parts! with {
				City = "City", Region = "", Country = countryChanged ? "Canada" : "United States"
			} };
			await ProviderContactsApi.SaveEditAsync (http, MailHost.Gmail, "secret", original, original.GivenName, original.FamilyName,
				original.Addresses, original.Details with { PostalAddresses = [edited, fields[1]] }, default);

			address.Remove ("formattedValue");
			address.Remove ("region");
			address["city"] = "City";
			if (countryChanged) {
				address.Remove ("countryCode");
				address["country"] = "Canada";
			}
			Assert.That (fields[1].Value, Is.EqualTo ("Box 2"));
			Assert.That (fields[1].Parts, Is.EqualTo (new ContactAddressParts ("", "", "", "", "")));
			Assert.That (JsonNode.DeepEquals (transport.Patch!["addresses"], person["addresses"]), Is.True);
		}

		/// <summary>
		/// Moving a Graph address copies the source object to the new slot and explicitly clears its old slot.
		/// </summary>
		[Test]
		public async Task GraphMovesAddressWithComponentEdits ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var person = JsonNode.Parse (GraphContact)!;
			person["businessAddress"] = JsonNode.Parse ("""{"street":"1 Lane","city":"Town","state":"Region","postalCode":"Code","futureField":"keep"}""");
			transport.Expect (HttpMethod.Get, GraphUrl + "?" + GraphFields, person.ToJsonString ());
			transport.Expect (HttpMethod.Patch, GraphUrl, GraphContact);

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Microsoft365, "secret", "C/1=", default);
			var edited = new ContactField ("Home", "1 Lane\nCity\nCode") { Parts = original.Details!.PostalAddresses.Single ().Parts! with {
				City = "City", Region = ""
			} };
			await ProviderContactsApi.SaveEditAsync (http, MailHost.Microsoft365, "secret", original, original.GivenName, original.FamilyName,
				original.Addresses, original.Details with { PostalAddresses = [edited] }, default);

			Assert.That (JsonNode.DeepEquals (transport.Patch, JsonNode.Parse ("""
				{"displayName":"The Countess","homeAddress":{"street":"1 Lane","city":"City","postalCode":"Code","futureField":"keep"},
				"businessAddress":{"street":null,"city":null,"state":null,"postalCode":null,"futureField":null}}
				""")), Is.True);
		}

		/// <summary>
		/// Replacing Google arrays retains hidden entries, provider labels, metadata and unrelated organization components.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task GoogleChangesOnlyWritableDetails (bool compact)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var person = JsonNode.Parse (GooglePerson)!.AsObject ();
			person["organizations"] = JsonNode.Parse ("""[{"name":"Other Co"},{"name":"Original Co","department":"Keep","location":"West"}]""");
			person["phoneNumbers"] = JsonNode.Parse ("""[{"type":"mobile","value":"123"},{"type":"custom","formattedType":"Office","value":"456"},{"type":"unknown"}]""");
			foreach (var property in new[] { "organizations", "phoneNumbers", "urls", "birthdays", "biographies" }) {
				foreach (var entry in person[property]!.AsArray ())
					entry!["metadata"] = JsonNode.Parse ("""{"source":{"type":"CONTACT","id":"c1"}}""");
			}
			person["organizations"]![1]!["metadata"]!["primary"] = true;
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, person.ToJsonString ());
			transport.Expect (HttpMethod.Patch, GoogleUrl + ":updateContact?updatePersonFields=organizations,phoneNumbers,urls,birthdays,biographies&" + GoogleFields, GooglePerson);

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			var details = original.Details! with { Company = "New Co", Phones = compact ? [new ContactField ("Office", "789")] :
				[new ContactField ("Mobile", ""), new ContactField ("Office", "789")],
				Websites = [], Birthday = "", Notes = "" };
			await ProviderContactsApi.SaveEditAsync (http, MailHost.Gmail, "secret", original, original.GivenName, original.FamilyName,
				original.Addresses, details, default);

			var expected = JsonNode.Parse (person.ToJsonString ())!;
			expected["organizations"]![1]!["name"] = "New Co";
			expected["phoneNumbers"]!.AsArray ().RemoveAt (0);
			expected["phoneNumbers"]![0]!["value"] = "789";
			foreach (var property in new[] { "organizations", "phoneNumbers", "metadata", "etag" })
				Assert.That (JsonNode.DeepEquals (transport.Patch![property], expected[property]), Is.True, property);
			foreach (var property in new[] { "urls", "birthdays", "biographies" })
				Assert.That (transport.Patch![property]!.AsArray (), Is.Empty);
			Assert.That (transport.Patch!.ContainsKey ("addresses"), Is.False);
		}

		/// <summary>
		/// Editing or clearing a personal detail changes only the projected entry, even with other matching types.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task GoogleChangesOnlySelectedPersonalEntries (bool clear)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var person = JsonNode.Parse (GooglePerson)!;
			person["events"] = JsonNode.Parse ("""[{"type":"anniversary","date":{"year":2001}},{"type":"anniversary","date":{"month":2,"day":29}},{"type":"other","date":{"year":2005}}]""");
			person["relations"] = JsonNode.Parse ("""[{"type":"spouse","person":"First"},{"type":"domesticPartner","person":"Selected","formattedType":"Partner"},{"type":"child","person":"Child"}]""");
			foreach (var property in new[] { "events", "relations" }) {
				foreach (var entry in person[property]!.AsArray ())
					entry!["metadata"] = JsonNode.Parse ("""{"source":{"type":"CONTACT","id":"c1"}}""");
				person[property]![1]!["metadata"]!["primary"] = true;
			}
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, person.ToJsonString ());
			transport.Expect (HttpMethod.Patch, GoogleUrl + ":updateContact?updatePersonFields=events,relations&" + GoogleFields, GooglePerson);

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			var details = original.Details! with { Anniversary = clear ? "" : "2020-03-24", SignificantOther = clear ? "" : "New" };
			Assert.That ((original.Details!.Anniversary, original.Details.SignificantOther), Is.EqualTo (("--02-29", "Selected")));
			await ProviderContactsApi.SaveEditAsync (http, MailHost.Gmail, "secret", original, original.GivenName, original.FamilyName,
				original.Addresses, details, default);

			if (clear) {
				person["events"]!.AsArray ().RemoveAt (1);
				person["relations"]!.AsArray ().RemoveAt (1);
			} else {
				person["events"]![1]!["date"] = JsonNode.Parse ("""{"year":2020,"month":3,"day":24}""");
				person["relations"]![1]!["person"] = "New";
			}
			foreach (var property in new[] { "events", "relations" })
				Assert.That (JsonNode.DeepEquals (transport.Patch![property], person[property]), Is.True, property);
		}

		/// <summary>
		/// Relabeling a Google postal address preserves its structured components; replacing the text removes stale ones.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task GoogleChangesOnlyEditedAddressParts (bool labelOnly)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var person = JsonNode.Parse (GooglePerson)!;
			var address = JsonNode.Parse ("""
				{"type":"work","formattedType":"Office","streetAddress":"1 Lane","city":"Town",
				"metadata":{"primary":true,"source":{"type":"CONTACT","id":"c1"}}}
				""")!;
			person["addresses"] = new JsonArray (address);
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, person.ToJsonString ());
			transport.Expect (HttpMethod.Patch, GoogleUrl + ":updateContact?updatePersonFields=addresses&" + GoogleFields, GooglePerson);

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			var field = original.Details!.PostalAddresses.Single ();
			var edited = labelOnly ? field with { Label = "Home" } : field with { Value = "2 Lane\nCity" };
			await ProviderContactsApi.SaveEditAsync (http, MailHost.Gmail, "secret", original, original.GivenName, original.FamilyName,
				original.Addresses, original.Details with { PostalAddresses = [edited] }, default);

			if (labelOnly) {
				address["type"] = "home";
				address.AsObject ().Remove ("formattedType");
			} else {
				address["formattedValue"] = edited.Value;
				address.AsObject ().Remove ("streetAddress");
				address.AsObject ().Remove ("city");
			}
			Assert.That (JsonNode.DeepEquals (transport.Patch!["addresses"]![0], address), Is.True);
		}

		/// <summary>
		/// Submitting unchanged display projections never rewrites an HTML biography, a timestamp or a structured address.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task UnchangedDetailsDoNotWrite (bool google)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var provider = google ? MailHost.Gmail : MailHost.Microsoft365;
			var url = google ? GoogleUrl + "?" + GoogleFields : GraphUrl + "?" + GraphFields;
			var json = google ? GooglePerson.Replace ("\"value\":\"Original note\"", "\"contentType\":\"TEXT_HTML\",\"value\":\"<b>Original note</b>\"")
				: GraphContact.Replace ("00:00:00Z", "12:00:00Z");
			transport.Expect (HttpMethod.Get, url, json);
			transport.Expect (HttpMethod.Get, url, json);

			var original = await ProviderContactsApi.OpenEditorAsync (http, provider, "secret", google ? "people/c1" : "C/1=", default);
			var details = original.Details! with { Phones = original.Details.Phones.ToList (), Websites = original.Details.Websites.ToList () };
			var saved = await ProviderContactsApi.SaveEditAsync (http, provider, "secret", original, original.GivenName, original.FamilyName,
				original.Addresses, details, default);

			Assert.That (saved.Birthday, Is.EqualTo (details.Birthday));
			Assert.That (saved.Notes, Is.EqualTo (details.Notes));
			Assert.That (transport.Patch, Is.Null);
		}

		/// <summary>
		/// A Graph detail patch clears individual slots without overwriting an unchanged structured address or work phones.
		/// </summary>
		[Test]
		public async Task GraphEditsAndClearsOnlyChangedSlots ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var person = JsonNode.Parse (GraphContact)!;
			person["businessAddress"]!["city"] = "Town";
			person["homeAddress"] = JsonNode.Parse ("""{"street":"Keep","city":"Intact"}""");
			person["mobilePhone"] = "123";
			person["spouseName"] = "Lee";
			transport.Expect (HttpMethod.Get, GraphUrl + "?" + GraphFields, person.ToJsonString ());
			transport.Expect (HttpMethod.Patch, GraphUrl, GraphContact);

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Microsoft365, "secret", "C/1=", default);
			var details = original.Details! with { JobTitle = "", Birthday = "", Notes = "", Websites = [], SignificantOther = "",
				Phones = [new ContactField ("Home", "123"), new ContactField ("Home", "456"), new ContactField ("Work", "555")],
				PostalAddresses = [original.Details.PostalAddresses[0], new ContactField ("Work", "New\nAddress")] };
			await ProviderContactsApi.SaveEditAsync (http, MailHost.Microsoft365, "secret", original, original.GivenName, original.FamilyName,
				original.Addresses, details, default);

			Assert.That (transport.IfMatch, Is.EqualTo ("W/\"exact-tag\""));
			Assert.That (JsonNode.DeepEquals (transport.Patch, JsonNode.Parse ("""
				{"jobTitle":"","birthday":null,"businessHomePage":null,"personalNotes":"","spouseName":"","mobilePhone":null,"homePhones":["123","456"],
				"businessAddress":{"street":"New\nAddress","city":null},"displayName":"The Countess"}
				""")), Is.True);
		}

		/// <summary>
		/// Unsupported detail edits fail before any provider write, instead of flattening, truncating or relabeling data.
		/// </summary>
		[TestCase ("yearless")]
		[TestCase ("mobile")]
		[TestCase ("website")]
		[TestCase ("postal")]
		[TestCase ("bad-date")]
		[TestCase ("graph-anniversary")]
		[TestCase ("bad-anniversary")]
		public void InvalidCreateNeverWrites (string field)
		{
			using var http = new HttpClient (new Transport ());
			var details = new ContactChange ("", []) {
				Birthday = field switch { "yearless" => "--02-29", "bad-date" => "--02-30", _ => "" },
				Anniversary = field switch { "graph-anniversary" => "2000-02-29", "bad-anniversary" => "--02-30", _ => "" },
				Phones = field == "mobile" ? [new ContactField ("Mobile", "1"), new ContactField ("Mobile", "2")] : [],
				Websites = field == "website" ? [new ContactField ("Home", "example.test")] : [],
				PostalAddresses = field == "postal" ? [new ContactField ("Home", "A"), new ContactField ("Home", "B")] : []
			};

			Assert.ThrowsAsync<ArgumentException> (() => ProviderContactsApi.CreateContactAsync (http, field is "bad-date" or "bad-anniversary" ? MailHost.Gmail :
				MailHost.Microsoft365, "secret", "Test", "", [], details, default));
		}

		/// <summary>
		/// A contact can still be opened when a detail is read-only, but replacing the array is unsafe.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task GoogleRejectsReadOnlyDetailChanges (bool foreignSource)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var person = JsonNode.Parse (GooglePerson)!;
			person["biographies"] = JsonNode.Parse ("""[{"value":"<b>Hello</b>","contentType":"TEXT_HTML","metadata":{"source":{"type":"CONTACT","id":"c1"}}}]""");
			person["phoneNumbers"]![0]!["metadata"] = JsonNode.Parse ("""{"source":{"type":"PROFILE","id":"other"}}""");
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, person.ToJsonString ());

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			var details = foreignSource ? original.Details! with { Phones = [] } : original.Details! with { Notes = "Replace" };
			Assert.ThrowsAsync<InvalidDataException> (() => ProviderContactsApi.SaveEditAsync (http, MailHost.Gmail, "secret", original,
				original.GivenName, original.FamilyName, original.Addresses, details, default));
		}

		[Test]
		public async Task PictureOnlyEditRequiresTheOriginalContactVersion ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var url = GoogleUrl + "?" + GoogleFields;
			transport.Expect (HttpMethod.Get, url, GooglePerson);
			transport.Expect (HttpMethod.Get, url, GooglePerson.Replace ("source-version", "new-version"));

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			var details = original.Details! with { Photo = Convert.FromBase64String (VCardKitTests.PhotoPng) };
			var error = Assert.ThrowsAsync<HttpRequestException> (() => ProviderContactsApi.SaveEditAsync (http, MailHost.Gmail,
				"secret", original, original.GivenName, original.FamilyName, original.Addresses, details, default));

			Assert.That (error!.StatusCode, Is.EqualTo (HttpStatusCode.PreconditionFailed));
		}

		/// <summary>
		/// Changing only the email category updates its provider type without relabeling the other address.
		/// </summary>
		[Test]
		public async Task GoogleChangesEmailTypeWithoutChangingAddress ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, GooglePerson);
			transport.Expect (HttpMethod.Patch, GoogleUrl + ":updateContact?updatePersonFields=emailAddresses&" + GoogleFields, GooglePerson);

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			var details = original.Details! with { EmailFields = [new ContactField ("Work", original.Addresses[0]), original.Details!.EmailFields[1]] };
			await ProviderContactsApi.SaveEditAsync (http, MailHost.Gmail, "secret", original, original.GivenName, original.FamilyName,
				original.Addresses, details, default);

			var expected = JsonNode.Parse (GooglePerson)!["emailAddresses"]!;
			expected[0]!["type"] = "work";
			Assert.That (JsonNode.DeepEquals (transport.Patch!["emailAddresses"], expected), Is.True);
		}

		/// <summary>
		/// An email-only Google update keeps slot metadata and does not replace names or other fields.
		/// </summary>
		[Test]
		public async Task GoogleChangesOnlyEmailsAndReturnsProviderProjection ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, GooglePerson);
			transport.Expect (HttpMethod.Patch, GoogleUrl + ":updateContact?updatePersonFields=emailAddresses&" + GoogleFields,
				GooglePerson.Replace ("old2@test", "canonical@test").Replace ("Research", "Design").Replace ("Original note", "Updated note"));

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			var saved = await ProviderContactsApi.SaveEditAsync (http, MailHost.Gmail, "secret", original, "Ada", "Lovelace",
				["", "new2@test", "new3@test"], default);
			var patch = transport.Patch!;
			var expected = JsonNode.Parse (GooglePerson)!;

			Assert.That (patch.Select (p => p.Key), Is.EquivalentTo (new[] { "metadata", "etag", "emailAddresses" }));
			Assert.That (JsonNode.DeepEquals (patch["metadata"], expected["metadata"]), Is.True);
			Assert.That ((string?) patch["etag"], Is.EqualTo ("person-version"));
			expected["emailAddresses"]![1]!["value"] = "new2@test";
			Assert.That (JsonNode.DeepEquals (patch["emailAddresses"]![0], expected["emailAddresses"]![1]), Is.True);
			Assert.That (JsonNode.DeepEquals (patch["emailAddresses"]![1], JsonNode.Parse ("""{"value":"new3@test"}""")), Is.True);
			Assert.That (saved.Addresses.Last (), Is.EqualTo (new ContactAddress ("Dr Ada M Lovelace", "canonical@test")));
			Assert.That ((saved.GivenName, saved.FamilyName, saved.Company), Is.EqualTo (("Ada", "Lovelace", "Engine Co")));
			Assert.That (saved.EmailFields.Last (), Is.EqualTo (new ContactField ("custom", "canonical@test")));
			Assert.That ((saved.JobTitle, saved.Department), Is.EqualTo (("Engineer", "Design")));
			Assert.That (saved.Phones.Single (), Is.EqualTo (new ContactField ("", "555")));
			Assert.That (saved.PostalAddresses.Single (), Is.EqualTo (new ContactField ("Work", "1 Lane")));
			Assert.That (saved.Notes, Is.EqualTo ("Updated note"));
			Assert.That (saved.Birthday, Is.EqualTo ("--04-23"));
			Assert.That (saved.Websites.Single (), Is.EqualTo (new ContactField ("Work", "https://work.example")));
			Assert.That (saved.CreatedAt, Is.Null);
		}

		/// <summary>
		/// Updating a Google singleton name retains its other structured components and source.
		/// </summary>
		[Test]
		public async Task GoogleNameEditPreservesComponentsWithoutReplacingAddresses ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, GooglePerson);
			transport.Expect (HttpMethod.Patch, GoogleUrl + ":updateContact?updatePersonFields=names&" + GoogleFields, GooglePerson);

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default);
			await ProviderContactsApi.SaveEditAsync (http, MailHost.Gmail, "secret", original, "Anne", "Lovelace", original.Addresses, default);
			var name = transport.Patch!["names"]![0]!;

			Assert.That (transport.Patch.ContainsKey ("emailAddresses"), Is.False);
			Assert.That ((string?) name["givenName"], Is.EqualTo ("Anne"));
			Assert.That ((string?) name["middleName"], Is.EqualTo ("M"));
			Assert.That ((string?) name["honorificPrefix"], Is.EqualTo ("Dr"));
			Assert.That ((string?) name["metadata"]!["source"]!["id"], Is.EqualTo ("c1"));
		}

		/// <summary>
		/// A mixed source field, ambiguous singleton, or absent version cannot become a writable Google snapshot.
		/// </summary>
		[TestCase ("\"id\":\"c1\"},\"primary\"", "\"id\":\"other\"},\"primary\"")]
		[TestCase ("\"source-version\"", "\"\"")]
		[TestCase ("\"names\":[", "\"names\":[{},")]
		public void GoogleRejectsAmbiguousContacts (string before, string after)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			transport.Expect (HttpMethod.Get, GoogleUrl + "?" + GoogleFields, GooglePerson.Replace (before, after));

			Assert.ThrowsAsync<InvalidDataException> (() => ProviderContactsApi.OpenEditorAsync (http, MailHost.Gmail, "secret", "people/c1", default));
		}

		/// <summary>
		/// Graph preserves custom display names and per-email names, and receives its exact version condition.
		/// </summary>
		[Test]
		public async Task GraphSetsOnlyChangedPropertiesAndPreservesCustomDisplayName ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			transport.Expect (HttpMethod.Get, GraphUrl + "?" + GraphFields, GraphContact);
			transport.Expect (HttpMethod.Patch, GraphUrl, GraphContact.Replace ("old2@test", "normalized@test")
				.Replace ("1 Lane", "2 Lane").Replace ("Original note", "Updated note"));

			var original = await ProviderContactsApi.OpenEditorAsync (http, MailHost.Microsoft365, "secret", "C/1=", default);
			var saved = await ProviderContactsApi.SaveEditAsync (http, MailHost.Microsoft365, "secret", original, "Ada", "Lovelace",
				["", "new2@test"], default);

			Assert.That (transport.IfMatch, Is.EqualTo ("W/\"exact-tag\""));
			Assert.That (JsonNode.DeepEquals (transport.Patch, JsonNode.Parse ("""
				{"emailAddresses":[{"name":"Letters","address":"new2@test"}],"displayName":"The Countess"}
				""")), Is.True);
			Assert.That (saved.Addresses.Last (), Is.EqualTo (new ContactAddress ("The Countess", "normalized@test")));
			Assert.That ((saved.GivenName, saved.FamilyName, saved.Company), Is.EqualTo (("Ada", "Lovelace", "Engine Co")));
			Assert.That (saved.EmailFields.Last (), Is.EqualTo (new ContactField ("", "normalized@test")));
			Assert.That ((saved.JobTitle, saved.Department), Is.EqualTo (("Engineer", "Research")));
			Assert.That (saved.Phones.Single (), Is.EqualTo (new ContactField ("Work", "555")));
			Assert.That (saved.PostalAddresses.Single (), Is.EqualTo (new ContactField ("Work", "2 Lane") {
				Parts = new ContactAddressParts ("2 Lane", "", "", "", "")
			}));
			Assert.That (saved.Notes, Is.EqualTo ("Updated note"));
			Assert.That (saved.Birthday, Is.EqualTo ("1980-04-23"));
			Assert.That (saved.Websites.Single (), Is.EqualTo (new ContactField ("Work", "https://work.example")));
			Assert.That (saved.CreatedAt, Is.EqualTo (new DateTimeOffset (2020, 5, 4, 0, 0, 0, TimeSpan.Zero)));
		}

		/// <summary>
		/// A stale-version error is not retried and does not echo a diagnostic containing the bearer credential.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task EditConflictPropagatesWithoutRetryOrSecrets (bool google)
		{
			var provider = google ? MailHost.Gmail : MailHost.Microsoft365;
			var status = google ? HttpStatusCode.BadRequest : HttpStatusCode.PreconditionFailed;
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			transport.Expect (HttpMethod.Get, google ? GoogleUrl + "?" + GoogleFields : GraphUrl + "?" + GraphFields, google ? GooglePerson : GraphContact);
			transport.Expect (HttpMethod.Patch, google ? GoogleUrl + ":updateContact?updatePersonFields=names&" + GoogleFields : GraphUrl,
				"""{"error":{"message":"secret","reason":"failedPrecondition"}}""", status);

			var original = await ProviderContactsApi.OpenEditorAsync (http, provider, "secret", google ? "people/c1" : "C/1=", default);
			var error = Assert.ThrowsAsync<HttpRequestException> (() => ProviderContactsApi.SaveEditAsync (http, provider, "secret", original,
				"Anne", original.FamilyName, original.Addresses, default));

			Assert.That (error!.StatusCode, Is.EqualTo (status));
			Assert.That (error.ToString (), Does.Not.Contain ("secret"));
			if (!google) {
				Assert.That (JsonNode.DeepEquals (transport.Patch, JsonNode.Parse ("""{"givenName":"Anne","displayName":"The Countess"}""")), Is.True);
			}
		}
	}
}
