// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Retrieves sender photos from the signed-in account's contacts and, if enabled, its directory.
	/// </summary>
	/// <remarks>
	/// Sender lookups match an email address and may use an authorized directory. Editing,
	/// copying and exporting instead use a personal contact ID so they never substitute a
	/// different person's portrait when contacts share a mailbox.
	/// </remarks>
	internal static class ProviderPhotoApi
	{
		const string Graph = "https://graph.microsoft.com/v1.0/";
		const string People = "https://people.googleapis.com/v1/people:";
		const string Contacts = People + "searchContacts?readMask=emailAddresses,photos&pageSize=30&query=";
		const string Directory = People + "searchDirectoryPeople?readMask=emailAddresses,photos&pageSize=100" +
			"&sources=DIRECTORY_SOURCE_TYPE_DOMAIN_PROFILE&sources=DIRECTORY_SOURCE_TYPE_DOMAIN_CONTACT&query=";
		const int MaxBytes = 2 * 1024 * 1024;
		const int MaxPages = 5;

		static readonly HttpClient client = new HttpClient (new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
		static readonly SemaphoreSlim warmupGate = new SemaphoreSlim (1);
		static readonly Dictionary<string, long> warmups = new Dictionary<string, long> ();

		/// <summary>
		/// Reads a selected personal contact's photo by provider identity, without directory or sender fallbacks.
		/// </summary>
		/// <param name="provider">The service that owns the card, Gmail or Microsoft 365.</param>
		/// <param name="id">The personal contact's resource name or Graph ID in the signed-in mailbox.</param>
		/// <param name="token">The mailbox's contacts access token.</param>
		/// <param name="cancellationToken">Cancels the contact lookup and image download.</param>
		/// <returns>A task whose result is the encoded portrait, or <see langword="null"/> if no usable photo is available.</returns>
		/// <exception cref="NotSupportedException">
		/// The mailbox provider has no supported personal contacts API.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The ID is invalid, Google returned a different contact, or the photo response is not an image.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// The lookup or download failed for a reason other than a missing contact or photo.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The lookup or download was canceled or timed out.
		/// </exception>
		internal static Task<byte[]?> ReadContactPhotoAsync (MailHost provider, string id, string token, CancellationToken cancellationToken)
		{
			return ReadContactPhotoAsync (client, provider, id, token, cancellationToken);
		}

		/// <summary>
		/// Reads an export photo using the caller's non-redirecting transport. Only the provider API receives the token.
		/// </summary>
		/// <remarks>
		/// The same client downloads Google image URLs without attaching the bearer token. It must
		/// not supply default credentials, authorization headers or cookies.
		/// </remarks>
		/// <param name="http">The caller-owned HTTP client with automatic redirects disabled.</param>
		/// <param name="provider">The service that owns the card, Gmail or Microsoft 365.</param>
		/// <param name="id">The personal contact's resource name or Graph ID in the signed-in mailbox.</param>
		/// <param name="token">The mailbox's contacts access token.</param>
		/// <param name="cancellationToken">Cancels the contact lookup and image download.</param>
		/// <returns>A task whose result is the encoded portrait, or <see langword="null"/> if no usable photo is available.</returns>
		/// <exception cref="NotSupportedException">
		/// The mailbox provider has no supported personal contacts API.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The ID is invalid, Google's response does not identify the selected contact, or the photo response is not an image.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// The lookup or download failed for a reason other than a missing contact or photo.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The lookup or download was canceled or timed out.
		/// </exception>
		internal static async Task<byte[]?> ReadContactPhotoAsync (HttpClient http, MailHost provider, string id, string token, CancellationToken cancellationToken)
		{
			var url = ProviderContactsApi.EditorUrl (provider, id);
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);

			timeout.CancelAfter (TimeSpan.FromSeconds (30));
			if (provider == MailHost.Microsoft365)
				return await ReadAsync (http, url + "/photo/$value", token, true, timeout.Token, ContactCardImport.MaxPhotoBytes).ConfigureAwait (false);

			using var person = await ReadJsonAsync (http, url + "?personFields=photos&sources=READ_SOURCE_TYPE_CONTACT", token, timeout.Token).ConfigureAwait (false);
			if (person == null)
				return null;

			if (!person.RootElement.TryGetProperty ("resourceName", out var name) || name.GetString () != id)
				throw new InvalidDataException ("Google did not return the selected contact.");

			return await ReadGooglePhotoAsync (http, person.RootElement, ContactCardImport.MaxPhotoBytes, timeout.Token).ConfigureAwait (false);
		}

		/// <summary>
		/// Gets photo bytes for an exact address or returns null when no usable photo was found.
		/// </summary>
		/// <remarks>
		/// Contacts take precedence. Directory lookup requires explicit opt-in. Authentication,
		/// transport and cancellation errors propagate rather than being cached as missing photos.
		/// </remarks>
		/// <param name="provider">The mailbox's photo provider, Microsoft 365 or Gmail.</param>
		/// <param name="address">Sender email address to match.</param>
		/// <param name="token">Provider access token obtained with the mailbox's photo grant.</param>
		/// <param name="directory">Whether a contact miss may fall back to the organization's directory.</param>
		/// <param name="cancellationToken">Cancels the lookup and any image download.</param>
		/// <returns>A task whose result is the encoded image, or <see langword="null"/> if the lookup yields no usable photo.</returns>
		/// <exception cref="InvalidDataException">
		/// The provider returned invalid or excessive pagination or a non-image response for a photo.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// A provider or image request failed for a reason other than a missing resource.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The lookup or download was canceled or timed out.
		/// </exception>
		internal static Task<byte[]?> FetchAsync (MailHost provider, string address, string token, bool directory, CancellationToken cancellationToken)
		{
			return FetchAsync (client, provider, address, token, directory, cancellationToken);
		}

		/// <summary>
		/// Looks up a sender's contact photo, optionally falling back to the mailbox directory, using a caller-owned HTTP client.
		/// </summary>
		/// <remarks>
		/// The transport must not supply default authorization headers, credentials or cookies;
		/// bearer tokens belong only on requests to the provider API, never on image downloads.
		/// </remarks>
		/// <param name="http">HTTP client with automatic redirects disabled. The caller retains ownership.</param>
		/// <param name="provider">The mailbox's photo provider, Microsoft 365 or Gmail.</param>
		/// <param name="address">Sender email address to match.</param>
		/// <param name="token">Access token for the provider's contacts API and any authorized directory lookup.</param>
		/// <param name="directory">Whether the mailbox owner authorized a directory fallback.</param>
		/// <param name="cancellationToken">Cancels the lookup and any image download.</param>
		/// <returns>A task whose result is the encoded image, or <see langword="null"/> if the lookup yields no usable photo.</returns>
		/// <exception cref="InvalidDataException">
		/// The provider returned invalid or excessive pagination or a non-image response for a photo.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// A provider or image request failed for a reason other than a missing resource.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The lookup or download was canceled or timed out.
		/// </exception>
		internal static async Task<byte[]?> FetchAsync (HttpClient http, MailHost provider, string address, string token, bool directory, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();
			if (address.IndexOf ('@') <= 0 || address.EndsWith ('@'))
				return null;

			timeout.CancelAfter (TimeSpan.FromSeconds (15));
			switch (provider) {
			case MailHost.Microsoft365:
				return await GraphPhotoAsync (http, address, token, directory, timeout.Token).ConfigureAwait (false);
			case MailHost.Gmail:
				await WarmContactsAsync (http, token, timeout.Token).ConfigureAwait (false);
				var photo = await PeoplePhotoAsync (http, address, token, false, timeout.Token).ConfigureAwait (false);
				if (photo != null || !directory)
					return photo;
				return await PeoplePhotoAsync (http, address, token, true, timeout.Token).ConfigureAwait (false);
			default:
				return null;
			}
		}

		static async Task<byte[]?> GraphPhotoAsync (HttpClient http, string address, string token, bool directory, CancellationToken cancellationToken)
		{
			var literal = address.Replace ("'", "''");
			var filter = Uri.EscapeDataString ($"emailAddresses/any(a:a/address eq '{literal}')");
			var url = Graph + "me/contacts?$select=id,emailAddresses&$top=100&$filter=" + filter;

			for (int page = 0; ; page++) {
				using var data = await ReadJsonAsync (http, url, token, cancellationToken).ConfigureAwait (false);
				if (data == null)
					break;

				foreach (var contact in data.RootElement.GetProperty ("value").EnumerateArray ()) {
					var id = contact.GetProperty ("id").GetString ();
					if (string.IsNullOrEmpty (id) || id is "." or ".." || !HasAddress (contact, "address", address))
						continue;

					var photoUrl = Graph + "me/contacts/" + Uri.EscapeDataString (id) + "/photo/$value";
					var photo = await ReadAsync (http, photoUrl, token, true, cancellationToken).ConfigureAwait (false);
					if (photo != null)
						return photo;
				}

				if (!data.RootElement.TryGetProperty ("@odata.nextLink", out var link))
					break;
				if (page + 1 >= MaxPages || !Uri.TryCreate (link.GetString (), UriKind.Absolute, out var next) ||
					next.GetLeftPart (UriPartial.Path) != Graph + "me/contacts" || next.Fragment.Length != 0)
					throw new InvalidDataException ("Invalid or excessive contact pagination.");
				url = next.AbsoluteUri;
			}

			if (!directory)
				return null;

			// Graph requires parenthesized OData key syntax for UPNs starting with '$'.
			var user = address.StartsWith ('$') ? "users('" + Uri.EscapeDataString (literal) + "')" : "users/" + Uri.EscapeDataString (address);
			return await ReadAsync (http, Graph + user + "/photo/$value", token, true, cancellationToken).ConfigureAwait (false);
		}

		static async Task WarmContactsAsync (HttpClient http, string token, CancellationToken cancellationToken)
		{
			var key = Convert.ToHexString (SHA256.HashData (Encoding.UTF8.GetBytes (token)));
			long ready;

			await warmupGate.WaitAsync (cancellationToken).ConfigureAwait (false);
			try {
				if (!warmups.TryGetValue (key, out ready) || Environment.TickCount64 - ready >= 5 * 60 * 1000) {
					using var result = await ReadJsonAsync (http, Contacts, token, cancellationToken).ConfigureAwait (false);
					if (result == null)
						return;
					// People refreshes the search index asynchronously after the empty query.
					ready = Environment.TickCount64 + 2000;
					if (warmups.Count >= 64)
						warmups.Clear ();
					warmups[key] = ready;
				}
			} finally {
				warmupGate.Release ();
			}

			var delay = ready - Environment.TickCount64;
			if (delay > 0)
				await Task.Delay (TimeSpan.FromMilliseconds (delay), cancellationToken).ConfigureAwait (false);
		}

		static async Task<byte[]?> PeoplePhotoAsync (HttpClient http, string address, string token, bool directory, CancellationToken cancellationToken)
		{
			var search = (directory ? Directory : Contacts) + Uri.EscapeDataString (address);
			var url = search;

			for (int page = 0; page < MaxPages; page++) {
				using var data = await ReadJsonAsync (http, url, token, cancellationToken).ConfigureAwait (false);
				if (data == null)
					return null;

				if (data.RootElement.TryGetProperty (directory ? "people" : "results", out var entries)) {
					foreach (var entry in entries.EnumerateArray ()) {
						var person = directory ? entry : entry.GetProperty ("person");
						if (!HasAddress (person, "value", address))
							continue;

						var bytes = await ReadGooglePhotoAsync (http, person, MaxBytes, cancellationToken).ConfigureAwait (false);
						if (bytes != null)
							return bytes;
					}
				}

				if (!directory || !data.RootElement.TryGetProperty ("nextPageToken", out var next) || string.IsNullOrEmpty (next.GetString ()))
					return null;
				url = search + "&pageToken=" + Uri.EscapeDataString (next.GetString ()!);
			}

			throw new InvalidDataException ("Excessive directory pagination.");
		}

		static async Task<byte[]?> ReadGooglePhotoAsync (HttpClient http, JsonElement person, int maxBytes, CancellationToken cancellationToken)
		{
			if (!person.TryGetProperty ("photos", out var photos))
				return null;

			foreach (var photo in photos.EnumerateArray ()) {
				if (photo.TryGetProperty ("default", out var flag) && flag.GetBoolean ())
					continue;
				if (!photo.TryGetProperty ("url", out var image) || !Uri.TryCreate (image.GetString (), UriKind.Absolute, out var uri) || !IsGoogleImage (uri))
					continue;

				var bytes = await ReadAsync (http, uri.AbsoluteUri, null, true, cancellationToken, maxBytes).ConfigureAwait (false);
				if (bytes != null)
					return bytes;
			}

			return null;
		}

		static bool IsGoogleImage (Uri uri)
		{
			return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
				uri.IdnHost is "lh3.googleusercontent.com" or "lh4.googleusercontent.com" or "lh5.googleusercontent.com" or "lh6.googleusercontent.com";
		}

		static bool HasAddress (JsonElement person, string field, string address)
		{
			return person.TryGetProperty ("emailAddresses", out var emails) && emails.EnumerateArray ().Any (email =>
				email.TryGetProperty (field, out var value) && string.Equals (value.GetString (), address, StringComparison.OrdinalIgnoreCase));
		}

		static async Task<JsonDocument?> ReadJsonAsync (HttpClient http, string url, string token, CancellationToken cancellationToken)
		{
			var bytes = await ReadAsync (http, url, token, false, cancellationToken).ConfigureAwait (false);
			return bytes == null ? null : JsonDocument.Parse (bytes);
		}

		static async Task<byte[]?> ReadAsync (HttpClient http, string url, string? token, bool image, CancellationToken cancellationToken, int maxBytes = MaxBytes)
		{
			using var request = new HttpRequestMessage (HttpMethod.Get, url);
			if (token != null)
				request.Headers.Authorization = new AuthenticationHeaderValue ("Bearer", token);

			using var response = await http.SendAsync (request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait (false);
			if (response.StatusCode == HttpStatusCode.NotFound)
				return null;
			response.EnsureSuccessStatusCode ();

			if (image && response.Content.Headers.ContentType?.MediaType?.StartsWith ("image/", StringComparison.OrdinalIgnoreCase) != true)
				throw new InvalidDataException ("Expected a provider photo.");

			await response.Content.LoadIntoBufferAsync (maxBytes, cancellationToken).ConfigureAwait (false);
			return await response.Content.ReadAsByteArrayAsync (cancellationToken).ConfigureAwait (false);
		}
	}
}
