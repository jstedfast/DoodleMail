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
	/// Describes a keyserver index entry, not a verified identity.
	/// </summary>
	internal sealed record KeyserverMatch (string Fingerprint, string Identities)
	{
		/// <summary>
		/// Gets the listed identities or a label for an unnamed result.
		/// </summary>
		public string DisplayIdentities => Identities.Length == 0 ? "(no identity listed)" : Identities;

		/// <summary>
		/// Gets the public certificate supplied by the selected directory, or null for an index-only entry.
		/// </summary>
		internal byte[]? Certificate { get; init; }
	}

	/// <summary>
	/// Looks up public certificates in the explicitly selected directory and publishes to keys.openpgp.org on request.
	/// </summary>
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
		/// Searches only on request. A missing index result is not a transport failure.
		/// </summary>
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
		internal static bool IsDomainQuery (string query) =>
			MailboxAddress.TryParse (query, out var address) && address.Address == query &&
			address.Domain.Contains ('.') && Uri.CheckHostName (address.Domain) == UriHostNameType.Dns;

		/// <summary>
		/// Builds the advanced or direct WKD HTTPS URL using the protocol's SHA-1 and z-base-32 mailbox locator.
		/// </summary>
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
		internal static async Task<byte[]> DownloadAsync (KeyserverMatch match, CancellationToken token)
		{
			var bytes = await client.GetByteArrayAsync ("lookup?op=get&options=mr&search=0x" + match.Fingerprint, token).ConfigureAwait (false);

			return SelectedCertificate (bytes, match.Fingerprint);
		}

		/// <summary>
		/// Returns a single binary public certificate after checking its actual primary fingerprint.
		/// </summary>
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
	[JsonSourceGenerationOptions (JsonSerializerDefaults.Web)]
	[JsonSerializable (typeof (KeyserverLookup.DirectoryReply))]
	[JsonSerializable (typeof (JsonObject))]
	internal sealed partial class KeyserverJson : JsonSerializerContext
	{
	}
}
