// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Synchronizes personal contacts and reads the signed-in Microsoft user's own profile, never a directory.
	/// </summary>
	/// <remarks>
	/// Contact IDs, edit versions and synchronization cursors belong to the signed-in mailbox.
	/// The caller supplies its access token and persists the confirmed changes. A failed or
	/// canceled write may already have reached the provider, so refresh before retrying it.
	/// </remarks>
	internal static partial class ProviderContactsApi
	{
		static readonly HttpClient client = new HttpClient (new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
		const string GoogleProjection = "personFields=metadata,names,emailAddresses,organizations,phoneNumbers,addresses,birthdays,urls,biographies,events,relations,memberships&sources=READ_SOURCE_TYPE_CONTACT";
		const string People = "https://people.googleapis.com/v1/people/me/connections?" + GoogleProjection + "&requestSyncToken=true&pageSize=500";
		const string GraphContactFields = "displayName,emailAddresses,givenName,surname,companyName,createdDateTime,jobTitle,department,officeLocation,yomiCompanyName," +
			"homePhones,businessPhones,mobilePhone,homeAddress,businessAddress,otherAddress,birthday,businessHomePage,personalNotes,spouseName,categories";
		const string Graph = "https://graph.microsoft.com/v1.0/me/";
		const string GraphProbe = Graph + "contacts?$select=parentFolderId&$top=1";
		const string EmptyFolder = "graph:empty";
		const int MaxPageBytes = 8 * 1024 * 1024;
		const int MaxPages = 4096;

		/// <summary>
		/// Reads the signed-in Microsoft user's primary SMTP address and mailbox aliases.
		/// </summary>
		/// <remarks>
		/// The sign-in name can differ from the primary SMTP address. Exchange marks the primary
		/// with uppercase SMTP and secondary addresses with lowercase smtp. The profile identifies
		/// the addresses but does not report whether the organization permits sending from aliases.
		/// </remarks>
		/// <param name="account">The Microsoft 365 account whose profile is being refreshed.</param>
		/// <param name="token">A delegated Microsoft Graph token with User.Read, not an Exchange token.</param>
		/// <param name="cancellationToken">Cancels the profile request and response read.</param>
		/// <param name="http">An optional caller-owned client with redirects and cookies disabled.</param>
		/// <returns>The primary sender followed by distinct SMTP aliases belonging to this mailbox.</returns>
		/// <exception cref="InvalidDataException">
		/// The profile does not match the account or lacks a usable, unambiguous set of addresses.
		/// </exception>
		internal static async Task<List<SendingIdentity>> GetGraphSendingIdentitiesAsync (MailAccount account, string token,
			CancellationToken cancellationToken, HttpClient? http = null)
		{
			const string url = "https://graph.microsoft.com/v1.0/me?$select=userPrincipalName,displayName,mail,proxyAddresses";
			using var data = await ReadPageAsync (http ?? client, url, token, cancellationToken).ConfigureAwait (false);
			var profile = data.RootElement;
			var addresses = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
			string? primary = null;

			if (profile.ValueKind != JsonValueKind.Object || !profile.TryGetProperty ("proxyAddresses", out var proxies) ||
				proxies.ValueKind != JsonValueKind.Array)
				throw new InvalidDataException ("Microsoft Graph did not return the mailbox addresses.");

			foreach (var entry in proxies.EnumerateArray ()) {
				if (entry.ValueKind != JsonValueKind.String)
					throw new InvalidDataException ("Microsoft Graph returned an invalid proxy address.");

				var proxy = entry.GetString ()!;

				if (!proxy.StartsWith ("smtp:", StringComparison.OrdinalIgnoreCase))
					continue;

				var address = proxy[5..];

				if (proxy.StartsWith ("SMTP:", StringComparison.Ordinal)) {
					if (primary != null && !primary.Equals (address, StringComparison.OrdinalIgnoreCase))
						throw new InvalidDataException ("Microsoft Graph returned multiple primary SMTP addresses.");

					primary = address;
				}

				addresses.Add (address);
			}

			primary ??= Text (profile, "mail");

			if (string.IsNullOrWhiteSpace (primary))
				throw new InvalidDataException ("Microsoft Graph did not return a primary SMTP address.");

			if (!string.Equals (Text (profile, "userPrincipalName"), account.Login, StringComparison.OrdinalIgnoreCase) &&
				!primary.Equals (account.Login, StringComparison.OrdinalIgnoreCase) && !addresses.Contains (account.Login))
				throw new InvalidDataException ("Microsoft Graph returned identities for a different mailbox.");

			var name = Text (profile, "displayName") ?? account.DisplayName;
			var identities = new List<SendingIdentity> ();

			if (name.Any (char.IsControl))
				throw new InvalidDataException ("Microsoft Graph returned an invalid display name.");

			addresses.Remove (primary);

			foreach (var address in addresses.Prepend (primary)) {
				if (address.Any (char.IsControl) || !MailboxAddress.TryParse (address, out var mailbox) ||
					mailbox.Domain.Length == 0 || mailbox.Address != address)
					throw new InvalidDataException ("Microsoft Graph returned an invalid SMTP address.");

				identities.Add (new SendingIdentity (account, address, name, null, address == primary, true));
			}

			return identities;
		}

		/// <summary>
		/// Reads a complete round of changes, starting with a full snapshot if no usable cursor exists.
		/// </summary>
		/// <remarks>
		/// The caller must commit the changes and cursor together. A failed or canceled read returns neither.
		/// Google excludes other contacts and directory profiles; Graph excludes custom contact folders.
		/// </remarks>
		/// <param name="provider">Gmail or Microsoft 365.</param>
		/// <param name="token">The signed-in mailbox owner's contacts access token.</param>
		/// <param name="cursor">The last committed provider cursor for this mailbox, or null.</param>
		/// <param name="cancellationToken">Cancels all requests and page processing.</param>
		/// <returns>A task whose result contains the changes and continuation state from the completed round.</returns>
		/// <exception cref="NotSupportedException">
		/// The mailbox provider has no supported personal contacts API.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// Required contact data is missing or the provider returned invalid or excessive pagination.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// A page request failed and could not be recovered by restarting without a cursor.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Synchronization was canceled or a request timed out.
		/// </exception>
		internal static Task<ContactSyncBatch> FetchAsync (MailHost provider, string token, string? cursor, CancellationToken cancellationToken)
		{
			return FetchAsync (client, provider, token, cursor, cancellationToken);
		}

		/// <summary>
		/// Reads all pages using a caller-owned HTTP client without redirects, cookies or default credentials.
		/// </summary>
		/// <remarks>
		/// A rejected saved cursor causes one full read; authentication, throttling and transport failures propagate.
		/// </remarks>
		/// <param name="http">The HTTP transport, retained by its caller.</param>
		/// <param name="provider">Gmail or Microsoft 365.</param>
		/// <param name="token">The mailbox owner's contacts access token.</param>
		/// <param name="cursor">The last committed cursor for the same mailbox, or null.</param>
		/// <param name="cancellationToken">Cancels the synchronization.</param>
		/// <returns>A task whose result is a complete snapshot or incremental batch, never partial changes.</returns>
		/// <exception cref="NotSupportedException">
		/// The mailbox provider has no supported personal contacts API.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// Required contact data is missing or the provider returned invalid or excessive pagination.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// A page request failed and could not be recovered by restarting without a cursor.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Synchronization was canceled or a request timed out.
		/// </exception>
		internal static async Task<ContactSyncBatch> FetchAsync (HttpClient http, MailHost provider, string token, string? cursor, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (string.IsNullOrWhiteSpace (cursor) || (provider == MailHost.Microsoft365 && !IsGraphLink (cursor, null, "$deltatoken")))
				cursor = null;

			while (true) {
				try {
					switch (provider) {
					case MailHost.Gmail:
						return await ReadPeopleAsync (http, token, cursor, cancellationToken).ConfigureAwait (false);
					case MailHost.Microsoft365:
						return await ReadGraphAsync (http, token, cursor, cancellationToken).ConfigureAwait (false);
					default:
						throw new NotSupportedException ("The account has no personal contacts API.");
					}
				} catch (HttpRequestException ex) when (cursor != null && (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Gone ||
					(provider == MailHost.Microsoft365 && ex.StatusCode == HttpStatusCode.NotFound))) {
					cursor = null;
				}
			}
		}

		static string? Text (JsonElement element, string property)
		{
			return element.TryGetProperty (property, out var value) ? value.GetString () : null;
		}

		static string SortText (JsonElement? element, string property)
		{
			return element.HasValue ? Text (element.Value, property)?.Trim () ?? string.Empty : string.Empty;
		}

		static string Required (JsonElement element, string property)
		{
			var value = Text (element, property);
			return !string.IsNullOrWhiteSpace (value) ? value : throw new InvalidDataException ("Missing provider contact field: " + property);
		}

		static string GoogleLabel (JsonElement entry)
		{
			var formatted = SortText (entry, "formattedType");
			if (formatted.Length > 0)
				return formatted;

			var type = SortText (entry, "type");
			return type switch {
				"work" => "Work",
				"home" => "Home",
				"mobile" => "Mobile",
				"other" => "Other",
				_ => type
			};
		}

		static string AddressLines (JsonElement address, params string[] properties)
		{
			return string.Join ("\n", properties.Select (key => SortText (address, key)).Where (value => value.Length > 0));
		}

		static string GooglePostalAddress (JsonElement address)
		{
			var formatted = SortText (address, "formattedValue");
			if (formatted.Length > 0)
				return formatted;

			return AddressLines (address, "poBox", "streetAddress", "extendedAddress", "city", "region", "postalCode",
				SortText (address, "country").Length == 0 ? "countryCode" : "country");
		}

		static ContactAddressParts? GoogleAddressParts (JsonElement address)
		{
			if (AddressLines (address, "poBox", "streetAddress", "extendedAddress", "city", "region", "postalCode", "country", "countryCode").Length == 0)
				return null;

			var country = SortText (address, "country");

			return new ContactAddressParts (SortText (address, "streetAddress"), SortText (address, "city"), SortText (address, "region"),
				country.Length > 0 ? country : SortText (address, "countryCode"), SortText (address, "postalCode"));
		}

		static int DatePart (JsonElement date, string property)
		{
			if (!date.TryGetProperty (property, out var value))
				return 0;

			return value.ValueKind == JsonValueKind.Number && value.TryGetInt32 (out int part) ? part : -1;
		}

		static string GoogleDate (JsonElement entry)
		{
			if (entry.TryGetProperty ("date", out var date) && date.ValueKind == JsonValueKind.Object) {
				int year = DatePart (date, "year"), month = DatePart (date, "month"), day = DatePart (date, "day");

				if (year is >= 0 and <= 9999 && month is >= 1 and <= 12) {
					// February 29 is valid when the year is unspecified.
					if (day > 0 && day <= DateTime.DaysInMonth (year == 0 ? 2000 : year, month))
						return year == 0 ? FormattableString.Invariant ($"--{month:D2}-{day:D2}") :
							FormattableString.Invariant ($"{year:D4}-{month:D2}-{day:D2}");

					if (day == 0 && year > 0)
						return FormattableString.Invariant ($"{year:D4}-{month:D2}");
				} else if (year is >= 1 and <= 9999 && month == 0 && day == 0) {
					return year.ToString ("D4", CultureInfo.InvariantCulture);
				}
			}

			return SortText (entry, "text");
		}

		static string GoogleNotes (JsonElement person)
		{
			var plain = PrimaryEntry (person, "biographies", entry => Text (entry, "contentType") == "TEXT_PLAIN" &&
				!string.IsNullOrWhiteSpace (Text (entry, "value")));

			if (plain.HasValue)
				return SortText (plain, "value");

			var other = PrimaryEntry (person, "biographies", entry =>
				Text (entry, "contentType") is (null or "CONTENT_TYPE_UNSPECIFIED" or "TEXT_HTML") &&
				!string.IsNullOrWhiteSpace (Text (entry, "value")));
			var value = SortText (other, "value");

			if (other.HasValue && (Text (other.Value, "contentType") == "TEXT_HTML" || value.Contains ('<')))
				return new HtmlToText ().Convert (value).Trim ();

			return value;
		}

		static List<ContactField> ReadFields (JsonElement contact, string property, bool google, Func<JsonElement, string> readValue,
			Func<JsonElement, ContactAddressParts?>? readParts = null)
		{
			var fields = new List<ContactField> ();

			if (contact.TryGetProperty (property, out var entries) && entries.ValueKind == JsonValueKind.Array) {
				foreach (var entry in entries.EnumerateArray ()) {
					var value = readValue (entry);

					if (value.Length > 0)
						fields.Add (new ContactField (google ? GoogleLabel (entry) : string.Empty, value) { Parts = readParts?.Invoke (entry) });
				}
			}

			return fields;
		}

		static JsonElement? PrimaryEntry (JsonElement person, string field, Func<JsonElement, bool> usable)
		{
			JsonElement? first = null;

			if (person.TryGetProperty (field, out var entries) && entries.ValueKind == JsonValueKind.Array) {
				foreach (var entry in entries.EnumerateArray ()) {
					if (!usable (entry))
						continue;

					if (entry.TryGetProperty ("metadata", out var flags) && flags.TryGetProperty ("primary", out var primary) && primary.GetBoolean ())
						return entry;

					first ??= entry;
				}
			}

			return first;
		}

		static bool HasOrganizationDetails (JsonElement entry)
		{
			return SortText (entry, "name").Length > 0 || SortText (entry, "title").Length > 0 || SortText (entry, "department").Length > 0 ||
				SortText (entry, "location").Length > 0 || SortText (entry, "phoneticName").Length > 0;
		}

		static bool IsAnniversary (JsonElement entry)
		{
			return Text (entry, "type") == "anniversary" && GoogleDate (entry).Length > 0;
		}

		static bool IsSignificantOther (JsonElement entry)
		{
			return Text (entry, "type") is ("spouse" or "domesticPartner" or "partner") && SortText (entry, "person").Length > 0;
		}

		static void AddPerson (List<ContactChange> changes, JsonElement person)
		{
			var id = Required (person, "resourceName");

			if (person.TryGetProperty ("metadata", out var metadata)) {
				if (metadata.TryGetProperty ("previousResourceNames", out var previous)) {
					foreach (var old in previous.EnumerateArray ()) {
						if (old.GetString () is string oldId && oldId != id)
							changes.Add (new ContactChange (oldId, []) { IsDeleted = true });
					}
				}

				if (metadata.TryGetProperty ("deleted", out var deleted) && deleted.GetBoolean ()) {
					changes.Add (new ContactChange (id, []) { IsDeleted = true });
					return;
				}
			}

			var name = PrimaryEntry (person, "names", entry => !string.IsNullOrWhiteSpace (Text (entry, "displayName")) ||
				!string.IsNullOrWhiteSpace (Text (entry, "givenName")) || !string.IsNullOrWhiteSpace (Text (entry, "familyName")));
			var organization = PrimaryEntry (person, "organizations", HasOrganizationDetails);
			var emails = ReadFields (person, "emailAddresses", true, entry => SortText (entry, "value"));
			var primary = SortText (PrimaryEntry (person, "emailAddresses", entry => SortText (entry, "value").Length > 0), "value");
			var birthday = PrimaryEntry (person, "birthdays", entry => GoogleDate (entry).Length > 0);
			var anniversary = PrimaryEntry (person, "events", IsAnniversary);
			var significantOther = PrimaryEntry (person, "relations", IsSignificantOther);

			var display = SortText (name, "displayName");
			if (display.Length == 0 && name.HasValue)
				display = SortText (PrimaryEntry (person, "names", entry => !string.IsNullOrWhiteSpace (Text (entry, "displayName"))), "displayName");

			changes.Add (new ContactChange (id, emails.OrderByDescending (email => email.Value == primary)
				.Select (email => new ContactAddress (display, email.Value)).ToArray ()) {
				IsDeleted = false, DisplayName = display,
				GroupKeys = person.TryGetProperty ("memberships", out var memberships) ? memberships.EnumerateArray ()
					.Where (membership => membership.TryGetProperty ("contactGroupMembership", out _))
					.Select (membership => Required (membership.GetProperty ("contactGroupMembership"), "contactGroupResourceName")).ToArray () : [],
				GivenName = SortText (name, "givenName"),
				FamilyName = SortText (name, "familyName"),
				Company = SortText (organization, "name"),
				JobTitle = SortText (organization, "title"),
				Department = SortText (organization, "department"),
				WorkLocation = SortText (organization, "location"), CompanyNamePronunciation = SortText (organization, "phoneticName"),
				EmailFields = emails,
				Phones = ReadFields (person, "phoneNumbers", true, entry => SortText (entry, "value")),
				PostalAddresses = ReadFields (person, "addresses", true, GooglePostalAddress, GoogleAddressParts),
				Birthday = birthday.HasValue ? GoogleDate (birthday.Value) : string.Empty,
				Anniversary = anniversary.HasValue ? GoogleDate (anniversary.Value) : string.Empty,
				SignificantOther = SortText (significantOther, "person"),
				Websites = ReadFields (person, "urls", true, entry => SortText (entry, "value")),
				Notes = GoogleNotes (person)
			});
		}

		static async Task<ContactSyncBatch> ReadPeopleAsync (HttpClient http, string token, string? cursor, CancellationToken cancellationToken)
		{
			var changes = new List<ContactChange> ();
			var seen = new HashSet<string> (StringComparer.Ordinal);
			var query = cursor == null ? People : People + "&syncToken=" + Uri.EscapeDataString (cursor);
			var url = query;

			for (int page = 0; page < MaxPages && seen.Add (url); page++) {
				using var data = await ReadPageAsync (http, url, token, cancellationToken).ConfigureAwait (false);
				var root = data.RootElement;

				if (root.TryGetProperty ("connections", out var people)) {
					foreach (var person in people.EnumerateArray ()) {
						cancellationToken.ThrowIfCancellationRequested ();
						AddPerson (changes, person);
					}
				}

				var next = Text (root, "nextPageToken");

				if (string.IsNullOrEmpty (next))
					return new ContactSyncBatch (cursor == null, changes, Required (root, "nextSyncToken"));

				url = query + "&pageToken=" + Uri.EscapeDataString (next);
			}

			throw new InvalidDataException ("Repeated or excessive Google contacts pagination.");
		}

		static bool IsFolderId (string id)
		{
			return id.Length > 0 && id.All (c => char.IsAsciiLetterOrDigit (c) || c is '+' or '/' or '=' or '-' or '_');
		}

		/// <summary>
		/// Reads the contact folder ID from a Graph delta link in either path form Graph returns:
		/// <c>contactFolders/{id}/contacts/delta</c> or the OData key form <c>contactFolders('{id}')/contacts/delta</c>.
		/// </summary>
		static string? GraphLinkFolder (Uri uri)
		{
			var parts = uri.AbsolutePath.Split ('/');
			var key = parts.Length == 6 ? Uri.UnescapeDataString (parts[3]) : string.Empty;
			string folder;

			if (parts.Length == 7 && parts[3].Equals ("contactFolders", StringComparison.OrdinalIgnoreCase))
				folder = parts[4];
			else if (key.StartsWith ("contactFolders('", StringComparison.OrdinalIgnoreCase) && key.EndsWith ("')", StringComparison.Ordinal))
				folder = key["contactFolders('".Length..^2];
			else
				return null;

			if (parts[1] != "v1.0" || parts[2] != "me" || parts[^2] != "contacts" || parts[^1] is not ("delta" or "microsoft.graph.delta"))
				return null;

			var id = Uri.UnescapeDataString (folder);

			return IsFolderId (id) ? id : null;
		}

		static bool IsGraphLink (string link, string? folderId, string parameter)
		{
			if (!Uri.TryCreate (link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
				uri.IdnHost != "graph.microsoft.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
				return false;

			var id = GraphLinkFolder (uri);
			if (id == null || (folderId != null && id != folderId))
				return false;

			foreach (var pair in uri.Query.TrimStart ('?').Split ('&')) {
				var fields = pair.Split ('=', 2);

				if (fields.Length == 2 && fields[1].Length > 0 && Uri.UnescapeDataString (fields[0]).Equals (parameter, StringComparison.OrdinalIgnoreCase))
					return true;
			}

			return false;
		}

		static IReadOnlyList<ContactField> GraphPhones (JsonElement contact)
		{
			var phones = new List<ContactField> ();

			foreach (var (property, label) in new[] { ("homePhones", "Home"), ("businessPhones", "Work") }) {
				if (contact.TryGetProperty (property, out var values) && values.ValueKind == JsonValueKind.Array) {
					foreach (var value in values.EnumerateArray ()) {
						if (value.GetString ()?.Trim () is { Length: > 0 } phone)
							phones.Add (new ContactField (label, phone));
					}
				}
			}

			var mobile = SortText (contact, "mobilePhone");

			if (mobile.Length > 0)
				phones.Add (new ContactField ("Mobile", mobile));

			return phones;
		}

		static readonly (string Property, string Label)[] GraphAddressSlots = [
			("homeAddress", "Home"), ("businessAddress", "Work"), ("otherAddress", "Other")
		];

		static IReadOnlyList<ContactField> GraphPostalAddresses (JsonElement contact)
		{
			var addresses = new List<ContactField> ();

			foreach (var (property, label) in GraphAddressSlots) {
				if (contact.TryGetProperty (property, out var address) && address.ValueKind == JsonValueKind.Object) {
					var value = AddressLines (address, "street", "city", "state", "postalCode", "countryOrRegion");

					if (value.Length > 0) {
						addresses.Add (new ContactField (label, value) { Parts = new ContactAddressParts (SortText (address, "street"),
							SortText (address, "city"), SortText (address, "state"), SortText (address, "countryOrRegion"), SortText (address, "postalCode")) });
					}
				}
			}

			return addresses;
		}

		static ContactChange GraphChange (JsonElement contact)
		{
			var id = Required (contact, "id");

			if (contact.TryGetProperty ("@removed", out _))
				return new ContactChange (id, []) { IsDeleted = true };

			var display = SortText (contact, "displayName");
			var emails = ReadFields (contact, "emailAddresses", false, entry => SortText (entry, "address"));
			var website = SortText (contact, "businessHomePage");

			return new ContactChange (id, emails.Select (email => new ContactAddress (display, email.Value)).ToArray ()) {
				IsDeleted = false, DisplayName = display,
				GroupKeys = GraphCategoryNames (contact).Select (ContactGroup.CategoryKey).ToArray (),
				GivenName = SortText (contact, "givenName"),
				FamilyName = SortText (contact, "surname"),
				Company = SortText (contact, "companyName"),
				Department = SortText (contact, "department"),
				WorkLocation = SortText (contact, "officeLocation"), CompanyNamePronunciation = SortText (contact, "yomiCompanyName"),
				JobTitle = SortText (contact, "jobTitle"),
				EmailFields = emails,
				Phones = GraphPhones (contact),
				PostalAddresses = GraphPostalAddresses (contact),
				Birthday = contact.TryGetProperty ("birthday", out var birthday) && birthday.ValueKind == JsonValueKind.String &&
					birthday.TryGetDateTimeOffset (out var date) ? date.ToString (date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "O", CultureInfo.InvariantCulture) : string.Empty,
				Websites = website.Length > 0 ? [new ContactField ("Work", website)] : [],
				Notes = SortText (contact, "personalNotes"),
				SignificantOther = SortText (contact, "spouseName"),
				CreatedAt = contact.TryGetProperty ("createdDateTime", out var created) && created.ValueKind == JsonValueKind.String &&
					created.TryGetDateTimeOffset (out var timestamp) ? timestamp : null
			};
		}

		static async Task<ContactSyncBatch> ReadGraphAsync (HttpClient http, string token, string? cursor, CancellationToken cancellationToken)
		{
			var changes = new List<ContactChange> ();
			var seen = new HashSet<string> (StringComparer.Ordinal);
			string folderId, url;

			if (cursor == null) {
				// Graph's documented contact delta route requires the folder ID, not its localized name.
				using var probe = await ReadPageAsync (http, GraphProbe, token, cancellationToken).ConfigureAwait (false);
				var contacts = probe.RootElement.GetProperty ("value");

				if (contacts.GetArrayLength () == 0) {
					if (probe.RootElement.TryGetProperty ("@odata.nextLink", out _))
						throw new InvalidDataException ("Incomplete default contact folder probe.");

					return new ContactSyncBatch (true, changes, EmptyFolder);
				}

				folderId = Required (contacts[0], "parentFolderId");
				if (!IsFolderId (folderId))
					throw new InvalidDataException ("Invalid default contact folder ID.");

				url = Graph + "contactFolders/" + Uri.EscapeDataString (folderId) + "/contacts/delta?$select=" + GraphContactFields;
			} else {
				folderId = GraphLinkFolder (new Uri (cursor))!;
				url = cursor;
			}

			for (int page = 0; page < MaxPages && seen.Add (url); page++) {
				using var data = await ReadPageAsync (http, url, token, cancellationToken).ConfigureAwait (false);
				var root = data.RootElement;

				foreach (var contact in root.GetProperty ("value").EnumerateArray ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					changes.Add (GraphChange (contact));
				}

				var next = Text (root, "@odata.nextLink");

				url = next ?? Required (root, "@odata.deltaLink");

				if (!IsGraphLink (url, folderId, next == null ? "$deltatoken" : "$skiptoken"))
					throw new InvalidDataException ("Invalid Microsoft Graph contacts continuation.");

				if (next == null)
					return new ContactSyncBatch (cursor == null, changes, url);
			}

			throw new InvalidDataException ("Repeated or excessive Microsoft Graph contacts pagination.");
		}

		static async Task<HttpRequestException> GoogleForbiddenAsync (HttpContent content, CancellationToken cancellationToken)
		{
			const string prefix = "Google People API refused the contacts request (403 Forbidden).";
			string message = prefix;

			try {
				await content.LoadIntoBufferAsync (64 * 1024, cancellationToken).ConfigureAwait (false);
				using var data = JsonDocument.Parse (await content.ReadAsByteArrayAsync (cancellationToken).ConfigureAwait (false));

				if (data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty ("error", out var error) &&
					error.ValueKind == JsonValueKind.Object && error.TryGetProperty ("message", out var detail) &&
					detail.ValueKind == JsonValueKind.String && detail.GetString ()?.Trim () is { Length: > 0 } text)
					message += " " + text[..Math.Min (text.Length, 1024)];
			} catch (Exception ex) when (ex is JsonException or HttpRequestException) {
				// A proxy or oversized error page may not provide Google's JSON diagnostic.
			}

			return new HttpRequestException (message, null, HttpStatusCode.Forbidden);
		}

		static async Task<JsonDocument> ReadPageAsync (HttpClient http, string url, string token, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			using var request = new HttpRequestMessage (HttpMethod.Get, url);

			timeout.CancelAfter (TimeSpan.FromSeconds (30));
			request.Headers.Authorization = new AuthenticationHeaderValue ("Bearer", token);

			using var response = await http.SendAsync (request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait (false);

			if (response.StatusCode == HttpStatusCode.Forbidden && request.RequestUri!.Host == "people.googleapis.com")
				throw await GoogleForbiddenAsync (response.Content, timeout.Token).ConfigureAwait (false);

			response.EnsureSuccessStatusCode ();

			await response.Content.LoadIntoBufferAsync (MaxPageBytes, timeout.Token).ConfigureAwait (false);
			var bytes = await response.Content.ReadAsByteArrayAsync (timeout.Token).ConfigureAwait (false);

			timeout.Token.ThrowIfCancellationRequested ();

			return JsonDocument.Parse (bytes);
		}
	}
}
