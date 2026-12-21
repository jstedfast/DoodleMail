// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Represents one usable server entry from a Thunderbird provider profile.
	/// </summary>
	/// <remarks>
	/// A discovered endpoint describes how the client should connect; it is not evidence that the server has authenticated the user.
	/// </remarks>
	/// <param name="Host">Server DNS hostname.</param>
	/// <param name="Port">Server TCP port.</param>
	/// <param name="Security">Connection security declared by the profile.</param>
	/// <param name="Username">Login after expansion of any supported email placeholder.</param>
	/// <param name="OAuth">Whether the entry advertises OAuth2 authentication.</param>
	internal sealed record ProviderServer (string Host, int Port, ConnectionSecurity Security, string Username, bool OAuth);

	/// <summary>
	/// Collects the supported mail services advertised by one provider.
	/// </summary>
	/// <remarks>
	/// Incoming and submission settings are independent: the SMTP host, port and username need not match the IMAP values.
	/// </remarks>
	/// <param name="Imap">Incoming IMAP settings, if available.</param>
	/// <param name="Pop3">Incoming POP3 settings, if available.</param>
	/// <param name="Smtp">Outgoing SMTP settings, if available.</param>
	internal sealed record ProviderProfile (ProviderServer? Imap, ProviderServer? Pop3, ProviderServer? Smtp);

	/// <summary>
	/// Discovers mail settings from locally cached or downloaded Thunderbird provider profiles.
	/// </summary>
	/// <remarks>
	/// Only the domain is sent in the lookup; address placeholders are expanded locally.
	/// </remarks>
	internal sealed class IspDatabase
	{
		const int Limit = 128 * 1024;
		static readonly HttpClient client = new HttpClient (new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) {
			MaxResponseContentBufferSize = Limit, Timeout = TimeSpan.FromSeconds (5)
		};

		/// <summary>
		/// Provides the shared lookup service backed by the current user's local provider profile cache.
		/// </summary>
		internal static readonly IspDatabase Default = new IspDatabase (client, Path.Combine (
			Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "ProviderProfiles"));

		readonly HttpClient http;
		readonly string directory;

		/// <summary>
		/// Configures the provider lookup transport and local profile cache.
		/// </summary>
		/// <remarks>
		/// Construction does not request a profile. The same transport and cache directory are reused for subsequent lookups.
		/// </remarks>
		/// <param name="http">Client used to request profiles from Thunderbird.</param>
		/// <param name="directory">Directory for domain-specific cached XML profiles.</param>
		public IspDatabase (HttpClient http, string directory)
		{
			this.http = http;
			this.directory = directory;
		}

		static ProviderServer? Server (XElement provider, string element, string protocol, MailboxAddress mailbox)
		{
			foreach (var server in provider.Elements (element).Where (elem => (string?) elem.Attribute ("type") == protocol)) {
				string host = ((string?) server.Element ("hostname") ?? string.Empty).Trim ();
				ConnectionSecurity? security;

				switch (((string?) server.Element ("socketType"))?.Trim ()) {
				case "SSL":
					security = ConnectionSecurity.SslTls;
					break;
				case "STARTTLS":
					security = ConnectionSecurity.StartTls;
					break;
				case "plain":
					security = ConnectionSecurity.None;
					break;
				default:
					security = null;
					break;
				}

				if (security == null || Uri.CheckHostName (host) != UriHostNameType.Dns ||
					!int.TryParse ((string?) server.Element ("port"), out int port) || port is < 1 or > 65535)
					continue;

				string? username;
				switch (((string?) server.Element ("username"))?.Trim ()) {
				case null:
				case "%EMAILADDRESS%":
					username = mailbox.Address;
					break;
				case "%EMAILLOCALPART%":
					username = mailbox.LocalPart;
					break;
				case string literal when literal.Length > 0 && !literal.Contains ('%'):
					username = literal;
					break;
				default:
					username = null;
					break;
				}

				if (username != null)
					return new ProviderServer (host, port, security.Value, username,
					server.Elements ("authentication").Any (a => a.Value == "OAuth2"));
			}

			return null;
		}

		/// <summary>
		/// Identifies the sign-in provider only if the IMAP entry advertises OAuth2 on a supported host.
		/// </summary>
		/// <param name="imap">The discovered incoming IMAP entry, if present.</param>
		/// <returns>The Gmail or Microsoft 365 provider, or null when browser sign-in cannot be inferred.</returns>
		internal static MailHost? OAuthProvider (ProviderServer? imap)
		{
			if (imap is not { OAuth: true })
				return null;

			return imap.Host.TrimEnd ('.').ToLowerInvariant () switch {
				"imap.gmail.com" or "imap.googlemail.com" => MailHost.Gmail,
				"outlook.office365.com" => MailHost.Microsoft365,
				_ => null
			};
		}

		static ProviderProfile? Parse (byte[] xml, string domain, MailboxAddress mailbox)
		{
			using var stream = new MemoryStream (xml);
			using var reader = XmlReader.Create (stream, new XmlReaderSettings () { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = Limit });
			var root = XDocument.Load (reader).Root;

			if (root?.Name != "clientConfig" || (string?) root.Attribute ("version") != "1.1")
				return null;

			foreach (var provider in root.Elements ("emailProvider")) {
				if (!provider.Elements ("domain").Any (d => string.Equals (domain, d.Value.Trim (), StringComparison.OrdinalIgnoreCase)))
					continue;

				var imap = Server (provider, "incomingServer", "imap", mailbox);
				var pop3 = Server (provider, "incomingServer", "pop3", mailbox);
				var smtp = Server (provider, "outgoingServer", "smtp", mailbox);

				if (imap != null || pop3 != null)
					return new ProviderProfile (imap, pop3, smtp);
			}

			return null;
		}

		/// <summary>
		/// Looks up incoming and outgoing server settings for an email address.
		/// </summary>
		/// <remarks>
		/// Only the domain is requested from Thunderbird. Login placeholders are expanded locally, including when reading a cached profile.
		/// </remarks>
		/// <param name="address">Email address whose domain selects the profile.</param>
		/// <param name="cancellationToken">Cancellation token for looking up the provider.</param>
		/// <returns>A profile with at least one usable incoming service, or null, and a note describing the lookup.</returns>
		/// <exception cref="ParseException">
		/// MimeKit could not parse the supplied address as a mailbox.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The caller canceled the lookup.
		/// </exception>
		internal async Task<(ProviderProfile? Profile, string Note)> LookupAsync (string address, CancellationToken cancellationToken)
		{
			var mailbox = MailboxAddress.Parse (address);
			string domain;

			try {
				domain = new IdnMapping ().GetAscii (mailbox.Domain).ToLowerInvariant ();
			}
			catch (ArgumentException) {
				return (null, "Not a public DNS domain.");
			}

			if (!domain.Contains ('.') || Uri.CheckHostName (domain) != UriHostNameType.Dns)
				return (null, "Not a public DNS domain.");

			string path = Path.Combine (directory, Convert.ToHexString (SHA256.HashData (Encoding.UTF8.GetBytes (domain))) + ".xml");

			try {
				var file = new FileInfo (path);

				if (file.Exists && file.Length <= Limit && file.LastWriteTimeUtc >= DateTime.UtcNow.AddDays (-30)) {
					var cached = Parse (await File.ReadAllBytesAsync (path, cancellationToken), domain, mailbox);

					if (cached != null)
						return (cached, "Settings from the cached Thunderbird provider profile.");
				}
			} catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Cannot read cached provider profile: {0}", ex.GetType ().Name);
			}

			try {
				using var response = await http.GetAsync (new Uri ("https://autoconfig.thunderbird.net/v1.1/" + Uri.EscapeDataString (domain)), cancellationToken);

				if (response.StatusCode == HttpStatusCode.NotFound)
					return (null, "No Thunderbird provider profile.");

				response.EnsureSuccessStatusCode ();
				var xml = await response.Content.ReadAsByteArrayAsync (cancellationToken);
				var profile = xml.Length <= Limit ? Parse (xml, domain, mailbox) : null;

				if (profile == null)
					return (null, "No usable incoming settings in the Thunderbird provider profile.");

				try {
					Directory.CreateDirectory (directory);
					string temp = path + "." + Guid.NewGuid ().ToString ("N");

					try {
						await File.WriteAllBytesAsync (temp, xml, cancellationToken);
						File.Move (temp, path, true);
					} finally {
						File.Delete (temp);
					}
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
					return (profile, "Settings from Thunderbird (could not cache locally).");
				}

				return (profile, "Settings from Thunderbird's provider database.");
			} catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
				return (null, "Thunderbird provider lookup timed out.");
			} catch (Exception ex) when (ex is HttpRequestException or IOException or XmlException) {
				return (null, $"Thunderbird provider lookup failed ({ex.GetType ().Name}).");
			}
		}
	}
}
