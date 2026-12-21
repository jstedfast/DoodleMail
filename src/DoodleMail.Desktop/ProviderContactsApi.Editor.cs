// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DoodleMail.Storage;
using SkiaSharp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Editable fields from one versioned contact read, without its access token.
	/// </summary>
	/// <remarks>
	/// The document and version come from the same response. Edits preserve unmodified fields from
	/// that document and use its version to detect intervening provider changes.
	/// </remarks>
	/// <param name="Provider">The service that issued the version.</param>
	/// <param name="Id">The provider contact identifier, scoped to the signed-in mailbox.</param>
	/// <param name="GivenName">The given name, or an empty string.</param>
	/// <param name="FamilyName">The family name, or an empty string.</param>
	/// <param name="Addresses">Original email slots in provider order, retaining duplicates.</param>
	/// <param name="Document">The immutable provider projection used to preserve unedited field data.</param>
	/// <param name="Version">The source etag or Graph entity tag guarding a conditional update.</param>
	internal sealed record ContactEditSnapshot (MailHost Provider, string Id, string GivenName, string FamilyName,
		IReadOnlyList<string> Addresses, JsonElement Document, string Version)
	{
		/// <summary>
		/// Gets the local account whose write session loaded this contact, when opened from People.
		/// </summary>
		internal Guid? AccountId { get; init; }

		/// <summary>
		/// Gets the details projected from this exact provider document, not from the synchronized cache.
		/// </summary>
		internal ContactChange? Details { get; init; }
	}

	internal static partial class ProviderContactsApi
	{
		const string GraphProjection = "$select=id,changeKey," + GraphContactFields;

		static InvalidDataException UnsupportedContact ()
		{
			return new InvalidDataException ("The provider returned an incomplete or unsupported contact.");
		}

		/// <summary>
		/// Constructs the provider's personal contact URL after validating the account-scoped identifier.
		/// </summary>
		internal static string EditorUrl (MailHost provider, string id)
		{
			switch (provider) {
			case MailHost.Gmail:
				if (id.StartsWith ("people/", StringComparison.Ordinal) && id.Length > 7 && id != "people/me" &&
					id[7..].All (c => char.IsAsciiLetterOrDigit (c) || c is '-' or '_'))
					return "https://people.googleapis.com/v1/" + id;
				break;
			case MailHost.Microsoft365:
				if (IsFolderId (id))
					return Graph + "contacts/" + Uri.EscapeDataString (id);
				break;
			default:
				throw new NotSupportedException ("The account has no personal contacts API.");
			}

			throw UnsupportedContact ();
		}

		static void CheckGoogleFieldSource (JsonElement entry, string id)
		{
			if (!entry.TryGetProperty ("metadata", out var metadata) || !metadata.TryGetProperty ("source", out var source) ||
				Text (source, "type") != "CONTACT" || Text (source, "id") != id)
				throw UnsupportedContact ();
		}

		static ContactEditSnapshot ReadSnapshot (MailHost provider, string id, JsonElement root, string? httpTag)
		{
			var addresses = new List<string> ();
			string? sourceId = null, given = null, family = null;
			string version, field;

			if (provider == MailHost.Gmail) {
				if (Required (root, "resourceName") != id || !root.TryGetProperty ("metadata", out var metadata) ||
					(metadata.TryGetProperty ("deleted", out var deleted) && deleted.GetBoolean ()) ||
					!metadata.TryGetProperty ("sources", out var sources) || sources.GetArrayLength () != 1 ||
					Text (sources[0], "type") != "CONTACT")
					throw UnsupportedContact ();

				sourceId = Required (sources[0], "id");
				version = Required (sources[0], "etag");
				field = "value";

				if (root.TryGetProperty ("names", out var names)) {
					if (names.GetArrayLength () > 1)
						throw UnsupportedContact ();

					foreach (var name in names.EnumerateArray ()) {
						CheckGoogleFieldSource (name, sourceId);
						given = Text (name, "givenName");
						family = Text (name, "familyName");
					}
				}
			} else {
				if (Required (root, "id") != id || root.TryGetProperty ("@removed", out _) ||
					!root.TryGetProperty ("emailAddresses", out _))
					throw UnsupportedContact ();

				var tag = Text (root, "@odata.etag") ?? httpTag ?? "W/\"" + Required (root, "changeKey") + "\"";
				if (!EntityTagHeaderValue.TryParse (tag, out var etag) || etag.Tag == "*")
					throw UnsupportedContact ();

				version = etag.ToString ();
				given = Text (root, "givenName");
				family = Text (root, "surname");
				field = "address";
			}

			if (root.TryGetProperty ("emailAddresses", out var slots)) {
				foreach (var email in slots.EnumerateArray ()) {
					if (sourceId != null)
						CheckGoogleFieldSource (email, sourceId);

					addresses.Add (Required (email, field));
				}
			}

			var snapshot = new ContactEditSnapshot (provider, id, given ?? string.Empty, family ?? string.Empty, addresses.AsReadOnly (), root.Clone (), version);

			return snapshot with { Details = CacheChange (snapshot) };
		}

		static AuthenticationHeaderValue ContactAuthorization (string token)
		{
			if (string.IsNullOrEmpty (token) || token.Any (c => c < '!' || c > '~'))
				throw new InvalidOperationException ("The contacts access token is invalid.");

			return new AuthenticationHeaderValue ("Bearer", token);
		}

		static async Task<ContactEditSnapshot?> RequestContactAsync (HttpClient http, MailHost provider, string token, string? id,
			HttpMethod method, string url, JsonObject? body, string? ifMatch, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			using var request = new HttpRequestMessage (method, url);

			timeout.CancelAfter (TimeSpan.FromSeconds (30));
			request.Headers.Authorization = ContactAuthorization (token);

			if (ifMatch != null)
				request.Headers.IfMatch.Add (EntityTagHeaderValue.Parse (ifMatch));

			if (body != null)
				request.Content = new StringContent (body.ToJsonString (), System.Text.Encoding.UTF8, "application/json");

			using var response = await http.SendAsync (request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait (false);
			if (!response.IsSuccessStatusCode) {
				var message = $"The provider refused the contact request (HTTP {(int) response.StatusCode}).";

				if (method != HttpMethod.Get && response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
					message += " Reopen the contact before trying again.";

				throw new HttpRequestException (message, null, response.StatusCode);
			}

			if (method == HttpMethod.Delete) {
				if (response.StatusCode != (provider == MailHost.Gmail ? HttpStatusCode.OK : HttpStatusCode.NoContent))
					throw new InvalidDataException ("The provider did not confirm the deletion.");

				return null;
			}

			if (method == HttpMethod.Post && response.StatusCode != (provider == MailHost.Gmail ? HttpStatusCode.OK : HttpStatusCode.Created))
				throw new InvalidDataException ("The provider did not confirm creation of the contact.");

			await response.Content.LoadIntoBufferAsync (MaxPageBytes, timeout.Token).ConfigureAwait (false);
			var bytes = await response.Content.ReadAsByteArrayAsync (timeout.Token).ConfigureAwait (false);

			using var data = JsonDocument.Parse (bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
			if (id == null) {
				id = Required (data.RootElement, provider == MailHost.Gmail ? "resourceName" : "id");
				EditorUrl (provider, id);
			}

			return ReadSnapshot (provider, id, data.RootElement, response.Headers.ETag?.ToString ());
		}

		static byte[] GraphPhotoBytes (byte[] photo)
		{
			if (photo.Length >= 2 && photo[0] == 0xff && photo[1] == 0xd8)
				return photo;

			// The importer already validated the PNG and its dimensions. Graph only accepts JPEG.
			using var image = SKImage.FromEncodedData (photo);

			if (image == null)
				throw new InvalidDataException ("Cannot decode the imported photo.");

			var scale = Math.Min (1.0, 1024.0 / Math.Max (image.Width, image.Height));
			using var portrait = new SKBitmap (Math.Max (1, (int) (image.Width * scale)), Math.Max (1, (int) (image.Height * scale)));
			using var canvas = new SKCanvas (portrait);

			canvas.Clear (SKColors.White);
			canvas.DrawImage (image, new SKRect (0, 0, portrait.Width, portrait.Height), new SKSamplingOptions (SKFilterMode.Linear));
			using var jpeg = portrait.Encode (SKEncodedImageFormat.Jpeg, 90);

			return jpeg?.ToArray () ?? throw new InvalidDataException ("Cannot convert the imported photo to JPEG.");
		}

		/// <summary>
		/// Uploads a validated vCard portrait to a newly created contact, without replaying its creation.
		/// </summary>
		internal static Task UploadPhotoAsync (MailHost provider, string token, string id, byte[] photo, CancellationToken cancellationToken)
		{
			return UploadPhotoAsync (client, provider, token, id, photo, cancellationToken);
		}

		/// <summary>
		/// Uploads the portrait using the caller's non-redirecting transport and the provider-assigned identity.
		/// </summary>
		internal static async Task UploadPhotoAsync (HttpClient http, MailHost provider, string token, string id, byte[] photo, CancellationToken cancellationToken)
		{
			var google = provider == MailHost.Gmail;
			var url = EditorUrl (provider, id) + (google ? ":updateContactPhoto" : "/photo/$value");
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			using var request = new HttpRequestMessage (google ? HttpMethod.Patch : HttpMethod.Put, url);

			timeout.CancelAfter (TimeSpan.FromSeconds (30));
			request.Headers.Authorization = ContactAuthorization (token);

			if (google) {
				var body = new JsonObject { ["photoBytes"] = Convert.ToBase64String (photo) };
				request.Content = new StringContent (body.ToJsonString (), System.Text.Encoding.UTF8, "application/json");
			} else {
				request.Content = new ByteArrayContent (GraphPhotoBytes (photo));
				request.Content.Headers.ContentType = new MediaTypeHeaderValue ("image/jpeg");
			}

			using var response = await http.SendAsync (request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait (false);
			response.EnsureSuccessStatusCode ();
		}

		/// <summary>
		/// Loads the versioned editable contact and its original provider fields from the signed-in mailbox.
		/// </summary>
		internal static Task<ContactEditSnapshot> OpenEditorAsync (MailHost provider, string token, string contactId, CancellationToken cancellationToken)
		{
			return OpenEditorAsync (client, provider, token, contactId, cancellationToken);
		}

		/// <summary>
		/// Loads a versioned contact using the caller's non-redirecting HTTP transport.
		/// </summary>
		internal static async Task<ContactEditSnapshot> OpenEditorAsync (HttpClient http, MailHost provider, string token, string contactId,
			CancellationToken cancellationToken)
		{
			var url = EditorUrl (provider, contactId) + "?" + (provider == MailHost.Gmail ? GoogleProjection : GraphProjection);

			return (await RequestContactAsync (http, provider, token, contactId, HttpMethod.Get, url, null, null, cancellationToken).ConfigureAwait (false))!;
		}

		static JsonObject CopyObject (JsonElement element)
		{
			return JsonNode.Parse (element.GetRawText ())!.AsObject ();
		}

		static string? GoogleEmailTypeChange (ContactChange details, int index, string address, string originalLabel)
		{
			if (index >= details.EmailFields.Count || address.Length == 0)
				return null;

			var field = details.EmailFields[index];
			if (field.Value != address.Trim () || field.Label == originalLabel)
				return null;

			return field.Label switch { "Work" => "work", "Home" => "home", "Other" => "other", _ => field.Label };
		}

		static JsonArray UpdatedEmails (ContactEditSnapshot original, IReadOnlyList<string> addresses, ContactChange details, out bool typesChanged)
		{
			var emails = new JsonArray ();
			bool google = original.Provider == MailHost.Gmail;

			typesChanged = false;
			original.Document.TryGetProperty ("emailAddresses", out var slots);

			for (int i = 0; i < addresses.Count; i++) {
				if (addresses[i].Length == 0)
					continue;

				var email = i < original.Addresses.Count ? CopyObject (slots[i]) : new JsonObject ();

				email[google ? "value" : "address"] = addresses[i];

				if (google && GoogleEmailTypeChange (details, i, addresses[i], i < original.Addresses.Count ? GoogleLabel (slots[i]) : string.Empty) is { } type) {
					if (type.Length == 0)
						email.Remove ("type");
					else
						email["type"] = type;

					email.Remove ("formattedType");
					typesChanged = true;
				}

				emails.Add ((JsonNode) email);
			}

			return emails;
		}

		static JsonArray UpdatedGoogleName (JsonElement root, string givenName, string familyName)
		{
			var name = root.TryGetProperty ("names", out var names) && names.GetArrayLength () > 0 ? CopyObject (names[0]) : new JsonObject ();

			// A free-form name cannot safely be decomposed into given and family names.
			if (!string.IsNullOrEmpty ((string?) name["unstructuredName"]))
				throw new InvalidDataException ("This contact has an unstructured name that cannot be edited here.");

			name.Remove ("displayName");
			name.Remove ("displayNameLastFirst");
			name["givenName"] = givenName;
			name["familyName"] = familyName;
			return new JsonArray (name);
		}

		static ContactChange CacheChange (ContactEditSnapshot saved)
		{
			if (saved.Details != null)
				return saved.Details;

			if (saved.Provider == MailHost.Gmail) {
				var changes = new List<ContactChange> ();
				AddPerson (changes, saved.Document);
				return changes[^1] with { GroupKeys = null };
			}

			return GraphChange (saved.Document) with { GroupKeys = null };
		}

		static DateOnly ParseContactDate (string value, bool google, string field)
		{
			var full = google && value.StartsWith ("--", StringComparison.Ordinal) ? "2000" + value[1..] : value;

			if (!DateOnly.TryParseExact (full, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
				throw new ArgumentException (google ? $"Enter the {field} as yyyy-MM-dd or --MM-dd." : $"Enter the {field} as yyyy-MM-dd.");

			return date;
		}

		static void WriteText (JsonObject patch, string property, string before, string after)
		{
			if (before != after)
				patch[property] = after;
		}

		static string[] GraphValues (IReadOnlyList<ContactField> fields, string label)
		{
			return fields.Where (f => f.Label.Equals (label, StringComparison.OrdinalIgnoreCase) && f.Value.Length > 0).Select (f => f.Value).ToArray ();
		}

		static void CheckLabels (IReadOnlyList<ContactField> fields, params string[] labels)
		{
			if (fields.Any (f => f.Value.Length > 0 && !labels.Contains (f.Label, StringComparer.OrdinalIgnoreCase)))
				throw new ArgumentException ("Microsoft supports only these labels for this field: " + string.Join (", ", labels) + ".");
		}

		static string? GraphSingle (IReadOnlyList<ContactField> fields, string label, string field)
		{
			var values = GraphValues (fields, label);

			if (values.Length > 1)
				throw new ArgumentException ($"Microsoft supports only one {label} {field}.");

			return values.FirstOrDefault ();
		}

		static void WriteGraphDetails (JsonObject patch, ContactEditSnapshot? original, ContactChange before, ContactChange after)
		{
			WriteText (patch, "companyName", before.Company, after.Company);
			WriteText (patch, "jobTitle", before.JobTitle, after.JobTitle);
			WriteText (patch, "department", before.Department, after.Department);
			WriteText (patch, "officeLocation", before.WorkLocation, after.WorkLocation);
			WriteText (patch, "yomiCompanyName", before.CompanyNamePronunciation, after.CompanyNamePronunciation);
			WriteText (patch, "personalNotes", before.Notes, after.Notes);
			WriteText (patch, "spouseName", before.SignificantOther, after.SignificantOther);

			if (before.Anniversary != after.Anniversary)
				throw new ArgumentException ("The Microsoft contact API does not expose an anniversary field.");

			if (before.Birthday != after.Birthday) {
				if (after.Birthday.Length > 0)
					ParseContactDate (after.Birthday, false, "birthday");

				patch["birthday"] = after.Birthday.Length == 0 ? null : after.Birthday + "T00:00:00Z";
			}

			CheckLabels (after.Websites, "Work");

			var website = GraphSingle (after.Websites, "Work", "website");
			if (website != GraphSingle (before.Websites, "Work", "website"))
				patch["businessHomePage"] = website;

			CheckLabels (after.Phones, "Home", "Work", "Mobile");

			foreach (var (label, property) in new[] { ("Home", "homePhones"), ("Work", "businessPhones") }) {
				var numbers = GraphValues (after.Phones, label);

				if (!numbers.SequenceEqual (GraphValues (before.Phones, label)))
					patch[property] = new JsonArray (numbers.Select (number => (JsonNode?) number).ToArray ());
			}

			var mobile = GraphSingle (after.Phones, "Mobile", "phone");
			if (mobile != GraphSingle (before.Phones, "Mobile", "phone"))
				patch["mobilePhone"] = mobile;

			WriteGraphAddresses (patch, original, before.PostalAddresses, after.PostalAddresses);
		}

		static JsonObject GraphAddressObject (ContactEditSnapshot? original, string property)
		{
			return original != null && original.Document.TryGetProperty (property, out var entry) && entry.ValueKind == JsonValueKind.Object
				? CopyObject (entry) : new JsonObject ();
		}

		static void UpdateAddressPart (JsonObject address, string key, string? old, string value)
		{
			if (value == (old ?? string.Empty))
				return;

			if (value.Length > 0)
				address[key] = value;
			else
				address.Remove (key);
		}

		static ContactAddressParts? EditedParts (ContactField? old, ContactField? field)
		{
			// A legacy `with { Value = ... }` edit carries the original parts by reference.
			if (old != null && field != null && ReferenceEquals (field.Parts, old.Parts) && field.Label == old.Label && field.Value != old.Value)
				return null;

			return field?.Parts;
		}

		static void WriteGraphAddresses (JsonObject patch, ContactEditSnapshot? original, IReadOnlyList<ContactField> before, IReadOnlyList<ContactField> after)
		{
			CheckLabels (after, "Home", "Work", "Other");

			foreach (var (property, label) in GraphAddressSlots) {
				var indices = Enumerable.Range (0, after.Count).Where (i => after[i].Value.Length > 0 &&
					after[i].Label.Equals (label, StringComparison.OrdinalIgnoreCase)).ToArray ();

				if (indices.Length > 1)
					throw new ArgumentException ($"Microsoft supports only one {label} address.");

				var old = before.FirstOrDefault (f => f.Label == label);
				int index = indices.FirstOrDefault (-1);
				var field = index == -1 ? null : after[index];
				var source = index >= 0 && after.Count >= before.Count ? before.ElementAtOrDefault (index) : old;

				if (field?.Value == old?.Value && (field?.Parts == null || (field.Parts == old?.Parts && source == old)))
					continue;

				var destination = GraphAddressObject (original, property);
				var address = new JsonObject ();

				if (EditedParts (source, field) is { } parts) {
					if (source != null)
						address = GraphAddressObject (original, GraphAddressSlots.First (s => s.Label == source.Label).Property);
					else if (old == null)
						address = destination.DeepClone ().AsObject ();

					UpdateAddressPart (address, "street", source?.Parts?.Street, parts.Street);
					UpdateAddressPart (address, "city", source?.Parts?.City, parts.City);
					UpdateAddressPart (address, "state", source?.Parts?.Region, parts.Region);
					UpdateAddressPart (address, "countryOrRegion", source?.Parts?.Country, parts.Country);
					UpdateAddressPart (address, "postalCode", source?.Parts?.PostalCode, parts.PostalCode);
				} else {
					address["street"] = field?.Value;
				}

				// Nested PATCH semantics require explicit clears, including when a row moves to another slot.
				foreach (var key in destination.Select (p => p.Key)) {
					if (!address.ContainsKey (key))
						address[key] = null;
				}

				patch[property] = address;
			}
		}

		static JsonElement[] GoogleEntries (ContactEditSnapshot? original, string property)
		{
			if (original == null || !original.Document.TryGetProperty (property, out var entries))
				return [];

			// A People update mask replaces the entire array, so all entries sent back must be contact-owned.
			var source = Required (original.Document.GetProperty ("metadata").GetProperty ("sources")[0], "id");
			var array = entries.EnumerateArray ().ToArray ();

			foreach (var entry in array) {
				if (!entry.TryGetProperty ("metadata", out var metadata) || !metadata.TryGetProperty ("source", out var owner) ||
					Text (owner, "type") != "CONTACT" || Text (owner, "id") != source)
					throw new InvalidDataException ($"Google did not identify all {property} entries as writable contact data. Edit this field in Google Contacts.");
			}

			return array;
		}

		static void ApplyGoogleField (JsonObject entry, string property, ContactField? old, ContactField field)
		{
			if (field.Label != (old?.Label ?? string.Empty)) {
				entry.Remove ("formattedType");

				if (field.Label.Length == 0)
					entry.Remove ("type");
				else
					entry["type"] = field.Label switch { "Home" => "home", "Mobile" => "mobile", "Work" => "work", "Other" => "other", _ => field.Label };
			}

			if (property == "addresses" && EditedParts (old, field) is { } parts) {
				var previous = old?.Parts;

				if (parts == previous || (old != null && previous == null && field.Label != old.Label &&
					parts == new ContactAddressParts (old.Value, string.Empty, string.Empty, string.Empty, string.Empty)))
					return;

				entry.Remove ("formattedValue");
				UpdateAddressPart (entry, "streetAddress", previous?.Street, parts.Street);
				UpdateAddressPart (entry, "city", previous?.City, parts.City);
				UpdateAddressPart (entry, "region", previous?.Region, parts.Region);
				UpdateAddressPart (entry, "postalCode", previous?.PostalCode, parts.PostalCode);

				if (parts.Country != (previous?.Country ?? string.Empty)) {
					entry.Remove ("countryCode");
					UpdateAddressPart (entry, "country", previous?.Country, parts.Country);
				}

				return;
			}

			if (field.Value == old?.Value)
				return;

			if (property == "addresses") {
				foreach (var key in new[] { "poBox", "streetAddress", "extendedAddress", "city", "region", "postalCode", "country", "countryCode" })
					entry.Remove (key);

				entry["formattedValue"] = field.Value;
			} else {
				if (property == "phoneNumbers")
					entry.Remove ("canonicalForm");

				entry["value"] = field.Value;
			}
		}

		static bool UnchangedField (ContactField before, ContactField after)
		{
			return before.Label == after.Label && before.Value == after.Value && (after.Parts == null || before.Parts == after.Parts);
		}

		static IReadOnlyList<ContactField> ExpandRemovedRows (IReadOnlyList<ContactField> before, IReadOnlyList<ContactField> after)
		{
			// A compact list is safe only when each survivor can be identified without guessing at source metadata.
			var rows = before.Select (field => field with { Value = string.Empty }).ToArray ();
			int previous = -1;

			foreach (var field in after) {
				var matches = Enumerable.Range (previous + 1, before.Count - previous - 1).Where (i => UnchangedField (before[i], field)).Take (2).ToArray ();

				if (matches.Length == 0)
					matches = Enumerable.Range (previous + 1, before.Count - previous - 1).Where (i => before[i].Label == field.Label).Take (2).ToArray ();

				if (matches.Length != 1)
					throw new ArgumentException ("Keep the original contact rows in order and leave removed values blank.");

				previous = matches[0];
				rows[previous] = field;
			}

			return rows;
		}

		static void WriteGoogleList (JsonObject patch, ContactEditSnapshot? original, string property,
			IReadOnlyList<ContactField> before, IReadOnlyList<ContactField> after)
		{
			if (before.Count <= after.Count && before.Zip (after).All (pair => UnchangedField (pair.First, pair.Second)) &&
				!after.Skip (before.Count).Any (field => field.Value.Length > 0))
				return;

			if (after.Count > 0 && after.Count < before.Count)
				after = ExpandRemovedRows (before, after);

			var result = new JsonArray ();
			int index = 0;

			foreach (var raw in GoogleEntries (original, property)) {
				var entry = CopyObject (raw);
				var value = property == "addresses" ? GooglePostalAddress (raw) : SortText (raw, "value");

				if (value.Length == 0) {
					result.Add ((JsonNode) entry);
					continue;
				}

				if (index < after.Count && after[index].Value.Length > 0) {
					ApplyGoogleField (entry, property, before[index], after[index]);
					result.Add ((JsonNode) entry);
				}

				index++;
			}

			foreach (var field in after.Skip (index)) {
				if (field.Value.Length == 0)
					continue;

				var entry = new JsonObject ();
				ApplyGoogleField (entry, property, null, field);
				result.Add ((JsonNode) entry);
			}

			patch[property] = result;
		}

		static void WriteGoogleOrganization (JsonObject patch, ContactEditSnapshot? original, ContactChange before, ContactChange after)
		{
			var entries = GoogleEntries (original, "organizations");
			var selected = original != null ? PrimaryEntry (original.Document, "organizations", HasOrganizationDetails) : null;
			var result = new JsonArray ();
			var organization = selected.HasValue ? CopyObject (selected.Value) : new JsonObject ();

			WriteText (organization, "name", before.Company, after.Company);
			WriteText (organization, "title", before.JobTitle, after.JobTitle);
			WriteText (organization, "department", before.Department, after.Department);
			WriteText (organization, "location", before.WorkLocation, after.WorkLocation);
			WriteText (organization, "phoneticName", before.CompanyNamePronunciation, after.CompanyNamePronunciation);

			foreach (var entry in entries) {
				if (!selected.HasValue || !entry.Equals (selected.Value))
					result.Add ((JsonNode) CopyObject (entry));
				else if (after.Company.Length > 0 || after.JobTitle.Length > 0 || after.Department.Length > 0 ||
					after.WorkLocation.Length > 0 || after.CompanyNamePronunciation.Length > 0 ||
					organization.Any (p => p.Key is not ("metadata" or "name" or "title" or "department" or "location" or "phoneticName")))
					result.Add ((JsonNode) organization);
			}

			if (!selected.HasValue)
				result.Add ((JsonNode) organization);

			patch["organizations"] = result;
		}

		static JsonObject GoogleDateParts (string value, string field)
		{
			var date = ParseContactDate (value, true, field);
			var parts = new JsonObject { ["month"] = date.Month, ["day"] = date.Day };

			if (!value.StartsWith ("--", StringComparison.Ordinal))
				parts["year"] = date.Year;

			return parts;
		}

		static void WriteGooglePersonalEntry (JsonObject patch, ContactEditSnapshot? original, string property, string value)
		{
			bool anniversary = property == "events";
			var entries = GoogleEntries (original, property);
			var selected = original != null ? PrimaryEntry (original.Document, property, anniversary ? IsAnniversary : IsSignificantOther) : null;
			var result = new JsonArray ();
			var edited = selected.HasValue ? CopyObject (selected.Value) : new JsonObject { ["type"] = anniversary ? "anniversary" : "partner" };

			if (value.Length > 0) {
				if (anniversary)
					edited["date"] = GoogleDateParts (value, "anniversary");
				else
					edited["person"] = value;
			}

			foreach (var entry in entries) {
				if (!selected.HasValue || !entry.Equals (selected.Value))
					result.Add ((JsonNode) CopyObject (entry));
				else if (value.Length > 0)
					result.Add ((JsonNode) edited);
			}

			if (!selected.HasValue && value.Length > 0)
				result.Add ((JsonNode) edited);

			patch[property] = result;
		}

		static void WriteGoogleSingleton (JsonObject patch, ContactEditSnapshot? original, string property, string value)
		{
			var entries = GoogleEntries (original, property);
			if (entries.Length > 1)
				throw new InvalidDataException ($"This contact has multiple {property} entries; edit them in Google Contacts.");

			var entry = entries.Length == 1 ? CopyObject (entries[0]) : new JsonObject ();
			if (property == "biographies" && ((string?) entry["contentType"] is not (null or "TEXT_PLAIN" or "CONTENT_TYPE_UNSPECIFIED") ||
				((string?) entry["contentType"] != "TEXT_PLAIN" && ((string?) entry["value"])?.Contains ('<') == true)))
				throw new InvalidDataException ("Edit this contact’s formatted notes in Google Contacts.");

			var result = new JsonArray ();
			if (value.Length > 0) {
				if (property == "birthdays") {
					entry["date"] = GoogleDateParts (value, "birthday");
					entry.Remove ("text");
				} else {
					entry["value"] = value;
					entry["contentType"] = "TEXT_PLAIN";
				}

				result.Add ((JsonNode) entry);
			}

			patch[property] = result;
		}

		static void WriteDetails (JsonObject patch, MailHost provider, ContactEditSnapshot? original, ContactChange after)
		{
			var before = original != null ? CacheChange (original) : new ContactChange (string.Empty, []);

			if (provider == MailHost.Microsoft365) {
				WriteGraphDetails (patch, original, before, after);
				return;
			}

			if (before.Company != after.Company || before.JobTitle != after.JobTitle || before.Department != after.Department ||
				before.WorkLocation != after.WorkLocation || before.CompanyNamePronunciation != after.CompanyNamePronunciation)
				WriteGoogleOrganization (patch, original, before, after);

			WriteGoogleList (patch, original, "phoneNumbers", before.Phones, after.Phones);
			WriteGoogleList (patch, original, "addresses", before.PostalAddresses, after.PostalAddresses);
			WriteGoogleList (patch, original, "urls", before.Websites, after.Websites);

			if (before.Birthday != after.Birthday)
				WriteGoogleSingleton (patch, original, "birthdays", after.Birthday);

			if (before.Notes != after.Notes)
				WriteGoogleSingleton (patch, original, "biographies", after.Notes);

			if (before.Anniversary != after.Anniversary)
				WriteGooglePersonalEntry (patch, original, "events", after.Anniversary);

			if (before.SignificantOther != after.SignificantOther)
				WriteGooglePersonalEntry (patch, original, "relations", after.SignificantOther);
		}

		/// <summary>
		/// Saves only changed contact fields, conditional on the version opened for editing, and returns the provider's cache projection.
		/// </summary>
		/// <remarks>
		/// Supply addresses in original slot order with an empty string for each removal; append new slots last.
		/// Never retry a failed write automatically. A lost response or cancellation does not roll back a provider write.
		/// </remarks>
		internal static Task<ContactChange> SaveEditAsync (MailHost provider, string token, ContactEditSnapshot original,
			string givenName, string familyName, IReadOnlyList<string> addresses, CancellationToken cancellationToken)
		{
			return SaveEditAsync (client, provider, token, original, givenName, familyName, addresses, cancellationToken);
		}

		/// <summary>
		/// Conditionally updates the signed-in mailbox's contact with the caller's non-redirecting HTTP transport.
		/// </summary>
		internal static Task<ContactChange> SaveEditAsync (HttpClient http, MailHost provider, string token, ContactEditSnapshot original,
			string givenName, string familyName, IReadOnlyList<string> addresses, CancellationToken cancellationToken)
		{
			return SaveEditAsync (http, provider, token, original, givenName, familyName, addresses, CacheChange (original), cancellationToken);
		}

		/// <summary>
		/// Saves changed fields against the opened version, returning the provider's canonical contact.
		/// </summary>
		/// <remarks>
		/// Google detail lists and Graph postal addresses use original row order: leave a blank value for a
		/// removed row and append new rows last. An empty list clears all projected rows. A Graph postal
		/// row's label selects its destination slot, so a relabeled row carries its original address there.
		/// </remarks>
		internal static Task<ContactChange> SaveEditAsync (MailHost provider, string token, ContactEditSnapshot original,
			string givenName, string familyName, IReadOnlyList<string> addresses, ContactChange details, CancellationToken cancellationToken)
		{
			return SaveEditAsync (client, provider, token, original, givenName, familyName, addresses, details, cancellationToken);
		}

		/// <summary>
		/// Builds the conditional update for a reviewed copy, retaining metadata only on surviving provider slots.
		/// Provider restrictions are checked before the user leaves review, without making a write.
		/// </summary>
		internal static JsonObject PrepareCopyEdit (ContactEditSnapshot original, ContactChange desired)
		{
			if (original.Id != desired.Id)
				throw new ArgumentException ("The edit does not match the reviewed contact.");

			var before = CacheChange (original);

			if (before.EmailFields.Count != original.Addresses.Count)
				throw UnsupportedContact ();

			var slots = desired with {
				EmailFields = ContactMerge.AlignSlots (before.EmailFields, desired.EmailFields, email: true),
				Phones = ContactMerge.AlignSlots (before.Phones, desired.Phones),
				PostalAddresses = ContactMerge.AlignSlots (before.PostalAddresses, desired.PostalAddresses),
				Websites = ContactMerge.AlignSlots (before.Websites, desired.Websites)
			};

			return EditPatch (original, desired.GivenName, desired.FamilyName,
				slots.EmailFields.Select (f => f.Value).ToArray (), slots, desired.DisplayName);
		}

		/// <summary>
		/// Submits the reviewed fields against the destination snapshot without retrying a failed write.
		/// </summary>
		internal static Task<ContactChange> SaveCopyEditAsync (string token, ContactEditSnapshot original, ContactChange desired,
			CancellationToken cancellationToken)
		{
			return SendEditAsync (client, token, original, PrepareCopyEdit (original, desired), true, cancellationToken);
		}

		/// <summary>
		/// Saves changes to names, mailboxes and personal details using the caller's transport and the original version.
		/// </summary>
		internal static async Task<ContactChange> SaveEditAsync (HttpClient http, MailHost provider, string token, ContactEditSnapshot original,
			string givenName, string familyName, IReadOnlyList<string> addresses, ContactChange details, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (original.Provider != provider || addresses.Count < original.Addresses.Count)
				throw new ArgumentException ("The edit does not match the original contact.");

			var patch = EditPatch (original, givenName, familyName, addresses, details, null);

			return await SendEditAsync (http, token, original, patch, details.Photo != null, cancellationToken).ConfigureAwait (false);
		}

		static JsonObject EditPatch (ContactEditSnapshot original, string givenName, string familyName, IReadOnlyList<string> addresses,
			ContactChange details, string? reviewedDisplayName)
		{
			var provider = original.Provider;
			var patch = new JsonObject ();
			var nameChanged = givenName != original.GivenName || familyName != original.FamilyName;
			var emails = UpdatedEmails (original, addresses, details, out var typesChanged);
			var emailsChanged = typesChanged || !original.Addresses.SequenceEqual (addresses.Take (original.Addresses.Count)) ||
				addresses.Skip (original.Addresses.Count).Any (value => value.Length > 0);

			WriteDetails (patch, provider, original, details);

			if (provider == MailHost.Microsoft365 && reviewedDisplayName != null && reviewedDisplayName != CacheChange (original).DisplayName)
				patch["displayName"] = reviewedDisplayName;

			if (patch.Count == 0 && !nameChanged && !emailsChanged)
				return patch;

			if (emailsChanged)
				patch["emailAddresses"] = emails;

			if (provider == MailHost.Gmail) {
				if (nameChanged)
					patch["names"] = UpdatedGoogleName (original.Document, givenName, familyName);
			} else {
				// Graph returns the contact on a successful PATCH; $select belongs on the read request.
				if (givenName != original.GivenName)
					patch["givenName"] = givenName;

				if (familyName != original.FamilyName)
					patch["surname"] = familyName;

				// Graph can regenerate displayName even on an email-only patch. Preserve custom display names.
				var display = Text (original.Document, "displayName");

				if (reviewedDisplayName != null)
					patch["displayName"] = reviewedDisplayName;
				else if (display != null && (!nameChanged || display != (original.GivenName + " " + original.FamilyName).Trim ()))
					patch["displayName"] = display;
			}

			return patch;
		}

		static async Task<ContactChange> SendEditAsync (HttpClient http, string token, ContactEditSnapshot original,
			JsonObject patch, bool requireReviewedVersion, CancellationToken cancellationToken)
		{
			var provider = original.Provider;
			var url = EditorUrl (provider, original.Id);

			if (patch.Count == 0) {
				var current = await OpenEditorAsync (http, provider, token, original.Id, cancellationToken).ConfigureAwait (false);

				if (requireReviewedVersion && current.Version != original.Version)
					throw new HttpRequestException ("The contact changed. Reopen it before trying again.", null, HttpStatusCode.PreconditionFailed);

				return CacheChange (current);
			}

			if (provider == MailHost.Gmail) {
				url += ":updateContact?updatePersonFields=" + string.Join (",", patch.Select (p => p.Key)) + "&" + GoogleProjection;
				patch["metadata"] = new JsonObject { ["sources"] = new JsonArray (CopyObject (original.Document.GetProperty ("metadata").GetProperty ("sources")[0])) };

				if (Text (original.Document, "etag") is string etag)
					patch["etag"] = etag;
			}

			var saved = await RequestContactAsync (http, provider, token, original.Id, HttpMethod.Patch, url, patch,
				provider == MailHost.Microsoft365 ? original.Version : null, cancellationToken).ConfigureAwait (false);

			return CacheChange (saved!);
		}

		/// <summary>
		/// Creates one personal contact, returning the provider's assigned identity and canonical fields.
		/// </summary>
		/// <remarks>
		/// No create request is replayed, even if the response is lost or unreadable.
		/// </remarks>
		internal static Task<ContactChange> CreateContactAsync (MailHost provider, string token, string givenName, string familyName,
			IReadOnlyList<string> addresses, CancellationToken cancellationToken)
		{
			return CreateContactAsync (client, provider, token, givenName, familyName, addresses, cancellationToken);
		}

		/// <summary>
		/// Creates a contact using a caller-owned, non-redirecting transport.
		/// </summary>
		internal static Task<ContactChange> CreateContactAsync (HttpClient http, MailHost provider, string token, string givenName,
			string familyName, IReadOnlyList<string> addresses, CancellationToken cancellationToken)
		{
			return CreateContactAsync (http, provider, token, givenName, familyName, addresses, new ContactChange (string.Empty, []), cancellationToken);
		}

		/// <summary>
		/// Creates one contact with provider-supported personal details and returns its canonical provider projection.
		/// </summary>
		internal static Task<ContactChange> CreateContactAsync (MailHost provider, string token, string givenName, string familyName,
			IReadOnlyList<string> addresses, ContactChange details, CancellationToken cancellationToken)
		{
			return CreateContactAsync (client, provider, token, givenName, familyName, addresses, details, cancellationToken);
		}

		/// <summary>
		/// Creates a contact with personal details on the caller's transport; a lost response is never retried.
		/// </summary>
		internal static async Task<ContactChange> CreateContactAsync (HttpClient http, MailHost provider, string token, string givenName,
			string familyName, IReadOnlyList<string> addresses, ContactChange details, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var url = provider switch {
				MailHost.Gmail => "https://people.googleapis.com/v1/people:createContact?" + GoogleProjection,
				// Graph returns the created contact without a separate response field mask.
				MailHost.Microsoft365 => Graph + "contacts",
				_ => throw new NotSupportedException ("The account has no personal contacts API.")
			};
			var emails = new JsonArray ();
			var body = new JsonObject ();
			var name = provider == MailHost.Gmail ? new JsonObject () : body;

			if (!string.IsNullOrWhiteSpace (givenName))
				name["givenName"] = givenName;

			if (!string.IsNullOrWhiteSpace (familyName))
				name[provider == MailHost.Gmail ? "familyName" : "surname"] = familyName;

			if (provider == MailHost.Gmail && name.Count > 0)
				body["names"] = new JsonArray (name);

			if (provider == MailHost.Microsoft365 && details.DisplayName.Length > 0)
				body["displayName"] = details.DisplayName;

			for (int i = 0; i < addresses.Count; i++) {
				var address = addresses[i];

				if (string.IsNullOrWhiteSpace (address))
					continue;

				var email = new JsonObject { [provider == MailHost.Gmail ? "value" : "address"] = address };

				if (provider == MailHost.Gmail && GoogleEmailTypeChange (details, i, address, string.Empty) is { } type)
					email["type"] = type;

				emails.Add ((JsonNode) email);
			}

			if (emails.Count > 0)
				body["emailAddresses"] = emails;

			WriteDetails (body, provider, null, details);

			if (body.Count == 0)
				throw new ArgumentException ("Enter at least one field for the new contact.");

			var saved = await RequestContactAsync (http, provider, token, null, HttpMethod.Post, url, body, null, cancellationToken).ConfigureAwait (false);

			return CacheChange (saved!);
		}

		/// <summary>
		/// Rechecks the confirmed version and local authorization, then deletes that provider identity.
		/// </summary>
		internal static Task<ContactChange> DeleteContactAsync (MailHost provider, string token, ContactEditSnapshot original,
			Action checkAccount, CancellationToken cancellationToken)
		{
			return DeleteContactAsync (client, provider, token, original, checkAccount, cancellationToken);
		}

		/// <summary>
		/// Deletes a contact using a caller-owned, non-redirecting transport after verifying its version and authorization.
		/// </summary>
		/// <remarks>
		/// Graph also receives the exact If-Match header. Google provides no atomic conditional delete;
		/// its source etag can only be checked in the read immediately before deletion.
		/// </remarks>
		internal static async Task<ContactChange> DeleteContactAsync (HttpClient http, MailHost provider, string token,
			ContactEditSnapshot original, Action checkAccount, CancellationToken cancellationToken)
		{
			if (original.Provider != provider)
				throw new ArgumentException ("The contact belongs to another provider.");

			var current = await OpenEditorAsync (http, provider, token, original.Id, cancellationToken).ConfigureAwait (false);

			if (current.Version != original.Version || (provider == MailHost.Gmail &&
				(Text (current.Document, "etag") != Text (original.Document, "etag") ||
				current.Document.GetProperty ("metadata").GetProperty ("sources")[0].GetProperty ("id").GetString () !=
				original.Document.GetProperty ("metadata").GetProperty ("sources")[0].GetProperty ("id").GetString ())))
				throw new HttpRequestException ("The contact has changed. Reopen it before deleting.", null, HttpStatusCode.PreconditionFailed);

			var url = EditorUrl (provider, original.Id) + (provider == MailHost.Gmail ? ":deleteContact" : string.Empty);

			cancellationToken.ThrowIfCancellationRequested ();

			checkAccount ();

			await RequestContactAsync (http, provider, token, original.Id, HttpMethod.Delete, url, null,
				provider == MailHost.Microsoft365 ? original.Version : null, cancellationToken).ConfigureAwait (false);

			return new ContactChange (original.Id, []) { IsDeleted = true };
		}
	}
}
