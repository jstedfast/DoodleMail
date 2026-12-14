// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Synchronizes Google personal contacts or the default Microsoft Graph Contacts folder, never a directory.
	/// </summary>
	internal static class ProviderContactsApi
	{
		static readonly HttpClient client = new HttpClient (new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
		const string People = "https://people.googleapis.com/v1/people/me/connections?personFields=metadata,names,emailAddresses" +
			"&sources=READ_SOURCE_TYPE_CONTACT&requestSyncToken=true&pageSize=500";
		const string Graph = "https://graph.microsoft.com/v1.0/me/";
		const string GraphProbe = Graph + "contacts?$select=parentFolderId&$top=1";
		const string EmptyFolder = "graph:empty";
		const int MaxPageBytes = 8 * 1024 * 1024;
		const int MaxPages = 4096;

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
		/// <returns>The changes and continuation state from the completed round.</returns>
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
		/// <returns>A complete snapshot or incremental batch, never partial changes.</returns>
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

		static string Required (JsonElement element, string property)
		{
			var value = Text (element, property);
			return !string.IsNullOrWhiteSpace (value) ? value : throw new InvalidDataException ("Missing provider contact field: " + property);
		}

		static IReadOnlyList<ContactAddress> Addresses (JsonElement contact, string field, string? name)
		{
			var addresses = new List<ContactAddress> ();

			if (contact.TryGetProperty ("emailAddresses", out var emails)) {
				foreach (var email in emails.EnumerateArray ()) {
					var address = Text (email, field)?.Trim ();

					if (!string.IsNullOrEmpty (address))
						addresses.Add (new ContactAddress (name?.Trim () ?? string.Empty, address));
				}
			}

			return addresses;
		}

		static void AddPerson (List<ContactChange> changes, JsonElement person)
		{
			var id = Required (person, "resourceName");
			string? name = null;

			if (person.TryGetProperty ("metadata", out var metadata)) {
				if (metadata.TryGetProperty ("previousResourceNames", out var previous)) {
					foreach (var old in previous.EnumerateArray ()) {
						if (old.GetString () is string oldId && oldId != id)
							changes.Add (new ContactChange (oldId, []));
					}
				}

				if (metadata.TryGetProperty ("deleted", out var deleted) && deleted.GetBoolean ()) {
					changes.Add (new ContactChange (id, []));
					return;
				}
			}

			if (person.TryGetProperty ("names", out var names)) {
				foreach (var entry in names.EnumerateArray ()) {
					var display = Text (entry, "displayName");

					if (string.IsNullOrWhiteSpace (display))
						continue;

					if (entry.TryGetProperty ("metadata", out var flags) && flags.TryGetProperty ("primary", out var primary) && primary.GetBoolean ()) {
						name = display;
						break;
					}

					name ??= display;
				}
			}

			changes.Add (new ContactChange (id, Addresses (person, "value", name)));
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

		static bool IsGraphLink (string link, string? folderId, string parameter)
		{
			if (!Uri.TryCreate (link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
				uri.IdnHost != "graph.microsoft.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
				return false;

			var parts = uri.AbsolutePath.Split ('/');
			if (parts.Length != 7 || parts[1] != "v1.0" || parts[2] != "me" || !parts[3].Equals ("contactFolders", StringComparison.OrdinalIgnoreCase) ||
				parts[5] != "contacts" || parts[6] is not ("delta" or "microsoft.graph.delta"))
				return false;

			var id = Uri.UnescapeDataString (parts[4]);
			if (!IsFolderId (id) || (folderId != null && id != folderId))
				return false;

			foreach (var pair in uri.Query.TrimStart ('?').Split ('&')) {
				var fields = pair.Split ('=', 2);
				if (fields.Length == 2 && fields[1].Length > 0 && Uri.UnescapeDataString (fields[0]).Equals (parameter, StringComparison.OrdinalIgnoreCase))
					return true;
			}

			return false;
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

				url = Graph + "contactFolders/" + Uri.EscapeDataString (folderId) + "/contacts/delta?$select=displayName,emailAddresses";
			} else {
				folderId = Uri.UnescapeDataString (new Uri (cursor).AbsolutePath.Split ('/')[4]);
				url = cursor;
			}

			for (int page = 0; page < MaxPages && seen.Add (url); page++) {
				using var data = await ReadPageAsync (http, url, token, cancellationToken).ConfigureAwait (false);
				var root = data.RootElement;

				foreach (var contact in root.GetProperty ("value").EnumerateArray ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					var id = Required (contact, "id");

					changes.Add (new ContactChange (id, contact.TryGetProperty ("@removed", out _) ? [] :
						Addresses (contact, "address", Text (contact, "displayName"))));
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
