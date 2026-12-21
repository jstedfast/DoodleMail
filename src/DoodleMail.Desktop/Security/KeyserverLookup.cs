// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MimeKit;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes a public certificate found by a directory search, not a verified identity.
	/// </summary>
	/// <remarks>
	/// A keyserver index supplies only identifying information. An exact directory or domain lookup
	/// includes the certificate so the user's selection need not trigger another request.
	/// </remarks>
	/// <param name="Fingerprint">The full primary fingerprint in uppercase hexadecimal.</param>
	/// <param name="Identities">The user IDs to display, separated by semicolons, or an empty string if unnamed.</param>
	internal sealed record KeyserverMatch (string Fingerprint, string Identities)
	{
		/// <summary>
		/// Gets the listed identities or a label for an unnamed result.
		/// </summary>
		/// <value>The identity text, or <c>(no identity listed)</c> for an empty list.</value>
		public string DisplayIdentities => Identities.Length == 0 ? "(no identity listed)" : Identities;

		/// <summary>
		/// Gets the public certificate supplied by the selected directory, or null for an index-only entry.
		/// </summary>
		/// <value>The binary public key ring, or <see langword="null"/> if a separate download is required.</value>
		internal byte[]? Certificate { get; init; }
	}

	/// <summary>
	/// Looks up public certificates in the explicitly selected directory and publishes to keys.openpgp.org on request.
	/// </summary>
	/// <remarks>
	/// The shared client follows no redirects and sends no cookies. A search never imports a result or
	/// changes local verification decisions. The caller must confirm which certificate to keep or publish.
	/// </remarks>
	internal static class KeyserverLookup
	{
		static readonly HttpClient client = new HttpClient (new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) {
			BaseAddress = new Uri ("https://keyserver.ubuntu.com/pks/"), Timeout = TimeSpan.FromSeconds (20),
			MaxResponseContentBufferSize = 4 * 1024 * 1024
		};

		static bool IsFingerprint (string value) => value.Length is 40 or 64 && value.All (Uri.IsHexDigit);

		const string DirectoryApi = "https://keys.openpgp.org/vks/v1/";

		/// <summary>
		/// Searches keys.openpgp.org by exact email address or full primary fingerprint, without falling back to another source.
		/// </summary>
		/// <param name="query">A bare email address or a 40- or 64-digit hexadecimal fingerprint, optionally grouped with spaces.</param>
		/// <param name="token">A token for canceling the directory request and response read.</param>
		/// <returns>A task yielding one matching certificate, or an empty list if the directory reports no match.</returns>
		/// <exception cref="ArgumentException">
		/// <paramref name="query"/> is neither a complete mailbox with a DNS domain nor a full fingerprint.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// The request failed or the directory returned an unsuccessful status other than not found.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The response does not contain exactly one public certificate matching the query.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The directory lookup was canceled or timed out.
		/// </exception>
		internal static async Task<List<KeyserverMatch>> SearchDirectoryAsync (string query, CancellationToken token)
		{
			var compact = query.Replace (" ", "", StringComparison.Ordinal);
			string? fingerprint = IsFingerprint (compact) ? compact.ToUpperInvariant () : null;

			if (fingerprint == null && !IsDomainQuery (query))
				throw new ArgumentException ("Enter an exact email address or full fingerprint, or choose Ubuntu keyserver to search by name.");

			var path = fingerprint == null ? "by-email/" + Uri.EscapeDataString (query) : "by-fingerprint/" + fingerprint;
			using var response = await client.GetAsync (DirectoryApi + path, token).ConfigureAwait (false);

			if (response.StatusCode == HttpStatusCode.NotFound)
				return [];

			response.EnsureSuccessStatusCode ();

			var bytes = await response.Content.ReadAsByteArrayAsync (token).ConfigureAwait (false);

			return [DirectoryMatch (bytes, fingerprint, query)];
		}

		/// <summary>
		/// Checks the returned public certificate against the exact lookup. Fingerprint matches need not have public user IDs.
		/// </summary>
		/// <param name="bytes">The binary or ASCII-armored directory response.</param>
		/// <param name="fingerprint">The normalized uppercase primary fingerprint, or <see langword="null"/> for an email search.</param>
		/// <param name="query">The original search text, compared with user ID addresses when searching by email.</param>
		/// <returns>The matched certificate with its actual fingerprint and all listed user IDs.</returns>
		/// <exception cref="InvalidDataException">
		/// The response does not begin with a public key, contains additional packets after the key ring,
		/// or fails the fingerprint or mailbox comparison.
		/// </exception>
		/// <exception cref="IOException">
		/// The response cannot be decoded as OpenPGP packets.
		/// </exception>
		internal static KeyserverMatch DirectoryMatch (byte[] bytes, string? fingerprint, string query)
		{
			using var input = new MemoryStream (bytes);
			using var decoded = PgpUtilities.GetDecoderStream (input);
			using var packets = new BcpgInputStream (decoded);

			if (packets.NextPacketTag () != PacketTag.PublicKey)
				throw new InvalidDataException ("The directory did not return a public certificate.");

			var ring = new PgpPublicKeyRing (packets);
			var primary = ring.GetPublicKey ();
			var actual = Convert.ToHexString (primary.GetFingerprint ());
			var ids = primary.GetUserIds ().ToArray ();

			if ((int) packets.NextPacketTag () >= 0 || (fingerprint != null ? actual != fingerprint :
				!ids.Any (id => MailboxAddress.TryParse (id, out var address) && address.Address.Equals (query, StringComparison.OrdinalIgnoreCase))))
				throw new InvalidDataException ("The downloaded certificate does not match your search.");

			return new KeyserverMatch (actual, string.Join ("; ", ids)) { Certificate = ring.GetEncoded () };
		}

		/// <summary>
		/// Represents a keys.openpgp.org reply to a certificate upload or address verification request.
		/// </summary>
		/// <remarks>
		/// A reply confirms publication status only if the fingerprint matches the submitted key and
		/// the address status map is present. A token is needed only to request verification.
		/// </remarks>
		/// <param name="Token">The directory's token for a follow-up verification request, if issued.</param>
		/// <param name="Fingerprint">The reported primary fingerprint from the <c>key_fpr</c> field, if present.</param>
		/// <param name="Status">The directory's publication state for each address, or <see langword="null"/> if omitted.</param>
		internal sealed record DirectoryReply (string? Token, [property: JsonPropertyName ("key_fpr")] string? Fingerprint, Dictionary<string, string>? Status);

		static async Task<DirectoryReply> PostAsync (HttpClient http, string path, JsonObject payload, string fingerprint)
		{
			using var response = await http.PostAsJsonAsync (DirectoryApi + path, payload, KeyserverJson.Default.JsonObject).ConfigureAwait (false);

			response.EnsureSuccessStatusCode ();

			var reply = await response.Content.ReadFromJsonAsync (KeyserverJson.Default.DirectoryReply).ConfigureAwait (false);

			if (reply?.Fingerprint != fingerprint || reply.Status == null)
				throw new InvalidDataException ("Unexpected directory response. Publication status could not be confirmed.");

			return reply;
		}

		/// <summary>
		/// Uploads the reviewed public certificate and requests address verification only for the chosen mailboxes.
		/// </summary>
		/// <remarks>
		/// The full public certificate is uploaded even when no addresses are selected. Only selected
		/// addresses reported as unpublished are submitted for verification. Failure of that second
		/// request does not undo the upload.
		/// </remarks>
		/// <param name="certificate">The public key ring approved for publication.</param>
		/// <param name="addresses">The mailboxes for which the user authorizes verification email.</param>
		/// <param name="transport">A caller-owned HTTP client, or <see langword="null"/> to use the shared client.</param>
		/// <returns>A task yielding the upload confirmation and the latest status of each selected address.</returns>
		/// <exception cref="InvalidDataException">
		/// The directory did not confirm the expected fingerprint and statuses, omitted a required token,
		/// or failed to confirm a subsequent verification request.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// The initial upload request failed or returned an unsuccessful HTTP status.
		/// </exception>
		/// <exception cref="JsonException">
		/// The initial upload response could not be decoded as a directory reply.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The initial upload was canceled or timed out.
		/// </exception>
		internal static async Task<string> PublishAsync (PgpPublicKeyRing certificate, string[] addresses, HttpClient? transport = null)
		{
			var http = transport ?? client;
			var fingerprint = Convert.ToHexString (certificate.GetPublicKey ().GetFingerprint ());
			var reply = await PostAsync (http, "upload", new JsonObject { ["keytext"] = Convert.ToBase64String (certificate.GetEncoded ()) }, fingerprint).ConfigureAwait (false);
			var request = addresses.Where (address => reply.Status!.GetValueOrDefault (address) == "unpublished").ToArray ();

			if (request.Length != 0) {
				if (string.IsNullOrEmpty (reply.Token))
					throw new InvalidDataException ("Certificate uploaded, but the directory did not provide an address verification token.");
				try {
					reply = await PostAsync (http, "request-verify", new JsonObject { ["token"] = reply.Token, ["addresses"] = new JsonArray (request.Select (a => JsonValue.Create (a)).ToArray<JsonNode?> ()) }, fingerprint).ConfigureAwait (false);
				} catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException or System.Text.Json.JsonException) {
					throw new InvalidDataException ("Certificate uploaded. The address verification request could not be confirmed.", ex);
				}
			}

			var statuses = addresses.Select (address => address + ": " + (reply.Status!.GetValueOrDefault (address) switch {
				"published" => "searchable by email", "pending" => "email verification pending", "revoked" => "revoked",
				"unpublished" => "not searchable by email", _ => "address status unknown"
			}));

			return "Public certificate uploaded to keys.openpgp.org." + (addresses.Length == 0 ? "" : "\n" + string.Join ("\n", statuses));
		}

		/// <summary>
		/// Searches the Ubuntu keyserver's machine-readable index without downloading certificates.
		/// </summary>
		/// <param name="query">A name, mailbox or full fingerprint. A bare full fingerprint receives the HKP <c>0x</c> prefix.</param>
		/// <param name="token">A token for canceling the index request and response read.</param>
		/// <returns>A task yielding matches grouped by primary fingerprint, or an empty list when no match was found.</returns>
		/// <exception cref="InvalidDataException">
		/// The index is invalid, incomplete or reports more than 200 entries.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// The lookup failed or the server returned an unsuccessful status other than not found.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The index lookup was canceled or timed out.
		/// </exception>
		internal static async Task<List<KeyserverMatch>> SearchAsync (string query, CancellationToken token)
		{
			if (IsFingerprint (query))
				query = "0x" + query;

			using var response = await client.GetAsync ("lookup?op=index&options=mr&fingerprint=on&search=" + Uri.EscapeDataString (query), token).ConfigureAwait (false);

			if (response.StatusCode == HttpStatusCode.NotFound)
				return [];

			response.EnsureSuccessStatusCode ();

			return ParseIndex (await response.Content.ReadAsStringAsync (token).ConfigureAwait (false));
		}

		/// <summary>
		/// Groups percent-encoded HKP user IDs by full primary fingerprint, not by mailbox or short key ID.
		/// </summary>
		/// <param name="text">The machine-readable version 1 HKP index response.</param>
		/// <returns>One entry per distinct primary fingerprint, with the associated user IDs decoded for display.</returns>
		/// <exception cref="InvalidDataException">
		/// The header is invalid, the entry count exceeds 200 or differs from the advertised total,
		/// or a public key entry lacks a full fingerprint.
		/// </exception>
		internal static List<KeyserverMatch> ParseIndex (string text)
		{
			using var lines = new StringReader (text);
			var header = lines.ReadLine ()?.Split (':');

			if (header is not ["info", "1", var count, ..] || !int.TryParse (count, out int total) || total < 0)
				throw new InvalidDataException ("The keyserver did not return a valid search index.");

			if (total > 200)
				throw new InvalidDataException ("Too many matches. Search for a more specific name, email address, or fingerprint.");

			var keys = new Dictionary<string, List<string>> (StringComparer.OrdinalIgnoreCase);
			List<string>? identities = null;
			int entries = 0;

			while (lines.ReadLine () is string line) {
				var fields = line.Split (':');

				if (fields[0] == "pub") {
					if (++entries > total || fields.Length < 2 || !IsFingerprint (fields[1]))
						throw new InvalidDataException ("The keyserver returned an invalid key entry.");

					var fingerprint = fields[1].ToUpperInvariant ();

					if (!keys.TryGetValue (fingerprint, out identities))
						keys.Add (fingerprint, identities = new List<string> ());
				} else if (fields[0] == "uid" && fields.Length >= 2 && identities != null) {
					identities.Add (Uri.UnescapeDataString (fields[1]));
				}
			}

			if (entries != total)
				throw new InvalidDataException ("The keyserver returned an incomplete result list.");

			return keys.Select (pair => new KeyserverMatch (pair.Key, string.Join ("; ", pair.Value))).ToList ();
		}

		/// <summary>
		/// Accepts only a single bare email address with a DNS domain for an explicit domain lookup.
		/// </summary>
		/// <param name="query">The unadorned mailbox address to check.</param>
		/// <returns><see langword="true"/> if the parsed address equals the input and its domain is a dotted DNS hostname.</returns>
		internal static bool IsDomainQuery (string query) =>
			MailboxAddress.TryParse (query, out var address) && address.Address == query &&
			address.Domain.Contains ('.') && Uri.CheckHostName (address.Domain) == UriHostNameType.Dns;

		/// <summary>
		/// Builds the advanced or direct WKD HTTPS URL using the protocol's SHA-1 and z-base-32 mailbox locator.
		/// </summary>
		/// <remarks>
		/// Only the locator uses the lowercased local part. The query string also sends the original local part
		/// to the chosen host.
		/// </remarks>
		/// <param name="query">A single bare email address with a DNS domain.</param>
		/// <param name="advanced"><see langword="true"/> to use the <c>openpgpkey</c> subdomain; <see langword="false"/> to use the mailbox domain itself.</param>
		/// <returns>The absolute Web Key Directory request URI for the address.</returns>
		/// <exception cref="ArgumentException">
		/// <paramref name="query"/> is not a valid domain lookup address.
		/// </exception>
		internal static Uri DomainUri (string query, bool advanced)
		{
			if (!IsDomainQuery (query))
				throw new ArgumentException ("Enter one complete email address.", nameof (query));

			var address = MailboxAddress.Parse (query);
			var domain = address.GetDomain (true).ToLowerInvariant ();
			var digest = SHA1.HashData (Encoding.UTF8.GetBytes (address.LocalPart.ToLowerInvariant ()));
			const string alphabet = "ybndrfg8ejkmcpqxot1uwisza345h769";
			var locator = new StringBuilder (32);
			int bits = 0, buffer = 0;

			foreach (byte value in digest) {
				buffer = (buffer << 8) | value;
				bits += 8;

				while (bits >= 5) {
					bits -= 5;
					locator.Append (alphabet[(buffer >> bits) & 31]);
				}
			}

			var host = advanced ? "openpgpkey." + domain : domain;
			var prefix = advanced ? domain + "/" : "";

			return new Uri ($"https://{host}/.well-known/openpgpkey/{prefix}hu/{locator}?l={Uri.EscapeDataString (address.LocalPart)}");
		}

		/// <summary>
		/// Queries the mailbox domain only on request, trying direct WKD if the advanced hostname does not resolve.
		/// </summary>
		/// <remarks>
		/// An HTTP not-found response ends the search without trying another host or a public keyserver.
		/// </remarks>
		/// <param name="query">The exact email address whose Web Key Directory to query.</param>
		/// <param name="token">A token for canceling either request or the response read.</param>
		/// <returns>A task yielding certificates listing the requested mailbox, or an empty list if none match.</returns>
		/// <exception cref="ArgumentException">
		/// The query is not a bare mailbox address with a DNS domain.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// The lookup failed after any applicable DNS fallback or returned an unsuccessful status other than not found.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The returned packet sequence contains data other than public key rings.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The domain lookup was canceled or timed out.
		/// </exception>
		internal static async Task<List<KeyserverMatch>> SearchDomainAsync (string query, CancellationToken token)
		{
			HttpResponseMessage response;

			try {
				response = await client.GetAsync (DomainUri (query, true), token).ConfigureAwait (false);
			} catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.NameResolutionError) {
				response = await client.GetAsync (DomainUri (query, false), token).ConfigureAwait (false);
			}

			using (response) {
				if (response.StatusCode == HttpStatusCode.NotFound)
					return [];

				response.EnsureSuccessStatusCode ();

				var bytes = await response.Content.ReadAsByteArrayAsync (token).ConfigureAwait (false);

				return DomainMatches (bytes, query);
			}
		}

		/// <summary>
		/// Keeps only domain-published public certificates claiming the requested mailbox. This does not establish local trust.
		/// </summary>
		/// <remarks>
		/// Only matching user IDs are shown in the result list. Each result retains its entire public key ring for import.
		/// </remarks>
		/// <param name="bytes">The binary Web Key Directory response, which may contain multiple key rings.</param>
		/// <param name="query">The requested email address, matched without regard to case.</param>
		/// <returns>The matching certificates in response order, or an empty list if none list the address.</returns>
		/// <exception cref="InvalidDataException">
		/// A key ring was expected but the next packet was not a public key.
		/// </exception>
		/// <exception cref="IOException">
		/// The returned key packets could not be decoded.
		/// </exception>
		internal static List<KeyserverMatch> DomainMatches (byte[] bytes, string query)
		{
			using var input = new MemoryStream (bytes);
			using var packets = new BcpgInputStream (input);
			var matches = new List<KeyserverMatch> ();

			while ((int) packets.NextPacketTag () >= 0) {
				if (packets.NextPacketTag () != PacketTag.PublicKey)
					throw new InvalidDataException ("The domain did not return public certificates.");

				var ring = new PgpPublicKeyRing (packets);
				var primary = ring.GetPublicKey ();
				var ids = primary.GetUserIds ().Where (id => MailboxAddress.TryParse (id, out var mailbox) &&
					mailbox.Address.Equals (query, StringComparison.OrdinalIgnoreCase)).ToList ();

				if (ids.Count != 0)
					matches.Add (new KeyserverMatch (Convert.ToHexString (primary.GetFingerprint ()), string.Join ("; ", ids)) { Certificate = ring.GetEncoded () });
			}

			return matches;
		}

		/// <summary>
		/// Retrieves only the selected public certificate; the keyserver cannot choose which key is imported.
		/// </summary>
		/// <param name="match">The Ubuntu keyserver index entry selected by the user.</param>
		/// <param name="token">A token for canceling the certificate download.</param>
		/// <returns>A task yielding the binary certificate after its primary fingerprint has been checked.</returns>
		/// <exception cref="HttpRequestException">
		/// The download failed or the keyserver returned an unsuccessful status.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The response did not contain exactly the selected public certificate.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The download was canceled or timed out.
		/// </exception>
		internal static async Task<byte[]> DownloadAsync (KeyserverMatch match, CancellationToken token)
		{
			var bytes = await client.GetByteArrayAsync ("lookup?op=get&options=mr&search=0x" + match.Fingerprint, token).ConfigureAwait (false);

			return SelectedCertificate (bytes, match.Fingerprint);
		}

		/// <summary>
		/// Returns a single binary public certificate after checking its actual primary fingerprint.
		/// </summary>
		/// <param name="bytes">The binary or ASCII-armored keyserver download.</param>
		/// <param name="fingerprint">The selected full primary fingerprint in uppercase hexadecimal.</param>
		/// <returns>The matching public key ring encoded as binary OpenPGP packets.</returns>
		/// <exception cref="InvalidDataException">
		/// The response does not begin with a public key, contains trailing packets or has a different primary fingerprint.
		/// </exception>
		/// <exception cref="IOException">
		/// The downloaded packets could not be decoded.
		/// </exception>
		internal static byte[] SelectedCertificate (byte[] bytes, string fingerprint)
		{
			using var input = new MemoryStream (bytes);
			using var decoded = PgpUtilities.GetDecoderStream (input);
			using var packets = new BcpgInputStream (decoded);

			if (packets.NextPacketTag () != PacketTag.PublicKey)
				throw new InvalidDataException ("The keyserver did not return a public certificate.");

			var ring = new PgpPublicKeyRing (packets);

			if ((int) packets.NextPacketTag () >= 0 || Convert.ToHexString (ring.GetPublicKey ().GetFingerprint ()) != fingerprint)
				throw new InvalidDataException ("The downloaded certificate does not match the selected result.");

			return ring.GetEncoded ();
		}
	}

	/// <summary>
	/// Generates the serialization code for the keys.openpgp.org API, with web defaults: camel-case names, read case-insensitively.
	/// </summary>
	/// <remarks>
	/// Upload and verification requests use JSON objects, while both responses share the
	/// <see cref="KeyserverLookup.DirectoryReply"/> contract.
	/// </remarks>
	[JsonSourceGenerationOptions (JsonSerializerDefaults.Web)]
	[JsonSerializable (typeof (KeyserverLookup.DirectoryReply))]
	[JsonSerializable (typeof (JsonObject))]
	internal sealed partial class KeyserverJson : JsonSerializerContext
	{
	}
}
