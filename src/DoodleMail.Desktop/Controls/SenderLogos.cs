// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using MimeKit;
using MimeKit.Cryptography;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Discovers sender logos without treating a domain icon as evidence of message authentication.
	/// </summary>
	internal static class SenderLogos
	{
		/// <summary>
		/// Extracts the DNS name from a bare sender mailbox, excluding shared personal mail services.
		/// </summary>
		/// <param name="address">A single mailbox, not a formatted From header.</param>
		/// <returns>The ASCII domain to look up, or null to skip both logo services.</returns>
		internal static string? Domain (string address)
		{
			if (!MailboxAddress.TryParse (address, out var mailbox) || mailbox.Address != address ||
				RemoteImageDownload.ParseHost (mailbox.Domain) is not { } domain)
				return null;

			if (domain.EndsWith ('.') || domain.EndsWith (".local", StringComparison.Ordinal) ||
				domain.EndsWith (".internal", StringComparison.Ordinal) || domain.EndsWith (".localhost", StringComparison.Ordinal))
				return null;

			return domain switch {
				"gmail.com" or "googlemail.com" or "outlook.com" or "hotmail.com" or "live.com" or "msn.com" or
				"yahoo.com" or "ymail.com" or "icloud.com" or "me.com" or "mac.com" or "aol.com" or
				"proton.me" or "protonmail.com" or "pm.me" or "fastmail.com" or "gmx.com" or "mail.com" => null,
				_ => domain
			};
		}

		/// <summary>
		/// Creates the Google favicon request for an eligible sender domain.
		/// </summary>
		/// <param name="domain">The normalized DNS name returned by <see cref="Domain"/>.</param>
		/// <returns>A request containing the domain only, never the mailbox or message identity.</returns>
		internal static Uri Favicon (string domain)
		{
			return new Uri ("https://www.google.com/s2/favicons?sz=96&domain=" + Uri.EscapeDataString (domain));
		}

		static Dictionary<string, string>? ParseTags (string record, string version)
		{
			var tags = new Dictionary<string, string> (StringComparer.OrdinalIgnoreCase);

			foreach (var field in record.Split (';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
				int separator = field.IndexOf ('=');

				if (separator <= 0 || !tags.TryAdd (field[..separator].Trim (), field[(separator + 1)..].Trim ()))
					return null;

				if (tags.Count == 1 && tags.GetValueOrDefault ("v") != version)
					return null;
			}

			return tags.Count > 0 ? tags : null;
		}

		static async Task<bool> EnforcesPolicyAsync (IDnsResolver dns, string policyDomain, CancellationToken cancellationToken)
		{
			// MimeKit implements current DMARC, which ignores the legacy sampling percentage. BIMI still requires 100%.
			var response = await dns.QueryTxtAsync ("_dmarc." + policyDomain + ".", cancellationToken).ConfigureAwait (false);
			var policies = response.Records.Where (record => DmarcRecord.TryParse (record, out _)).ToArray ();

			return response.Status == DnsQueryStatus.Success && policies.Length == 1 &&
				ParseTags (policies[0], "DMARC1") is { } tags && tags.GetValueOrDefault ("pct", "100") == "100" &&
				tags.GetValueOrDefault ("p") is "quarantine" or "reject";
		}

		/// <summary>
		/// Verifies one locally available message and discovers its default BIMI logo.
		/// </summary>
		/// <remarks>
		/// The caller owns the original stream and must keep it open during verification. Neither an untrusted
		/// Authentication-Results header nor another message's verdict can authorize a lookup. No SPF verdict
		/// is inferred from a stored message. A logo is self-asserted; no mark certificate is validated.
		/// </remarks>
		/// <param name="source">Original MIME bytes at position zero.</param>
		/// <param name="domain">The domain shown in this message's avatar.</param>
		/// <param name="dns">Resolver for DKIM, DMARC and BIMI records.</param>
		/// <param name="cancellationToken">Cancels parsing, authentication and DNS requests.</param>
		/// <returns>The authorized HTTPS logo URL or null if there is no eligible assertion.</returns>
		internal static async Task<Uri?> FindBimiAsync (Stream source, string domain, IDnsResolver dns, CancellationToken cancellationToken)
		{
			using var message = MimeMessage.Load (source, MimeContentStorage.Source, cancellationToken);

			if (message.From is not [MailboxAddress author] || Domain (author.Address) != domain ||
				message.Headers.Count (header => header.Id == HeaderId.From) != 1 || !message.Headers.Contains (HeaderId.DkimSignature))
				return null;

			var verifier = new DmarcVerifier (dns);
			var result = await verifier.VerifyAsync (message, null, cancellationToken).ConfigureAwait (false);

			if (result.Status != DmarcStatus.Pass || result.AlignedDkimResult?.BodyCoverage != DkimBodyCoverage.Full ||
				result.IsTesting || result.Policy is not (DmarcPolicy.Quarantine or DmarcPolicy.Reject) ||
				result.PolicyDomain == null || !await EnforcesPolicyAsync (dns, result.PolicyDomain, cancellationToken).ConfigureAwait (false))
				return null;

			// Only absence permits an organizational-domain fallback. An empty l= explicitly declines a logo.
			foreach (var name in new[] { domain, result.OrganizationalDomain }.Distinct (StringComparer.OrdinalIgnoreCase)) {
				if (name == null || !name.Contains ('.'))
					continue;

				var response = await dns.QueryTxtAsync ("default._bimi." + name + ".", cancellationToken).ConfigureAwait (false);
				var records = response.Records.Where (text => text.TrimStart ().StartsWith ("v=BIMI1", StringComparison.Ordinal)).ToArray ();

				if (response.Status == DnsQueryStatus.TemporaryFailure)
					return null;
				if (records.Length == 0)
					continue;

				if (records.Length != 1 || ParseTags (records[0], "BIMI1") is not { } tags ||
					!Uri.TryCreate (tags.GetValueOrDefault ("l"), UriKind.Absolute, out var uri) ||
					uri.Scheme != "https" || !RemoteImageDownload.IsEligible (uri) || uri.Fragment.Length != 0)
					return null;

				return uri;
			}

			return null;
		}

		/// <summary>
		/// Downloads a bounded sender image and rasterizes it before it reaches the UI or HTML reader.
		/// </summary>
		/// <remarks>
		/// The caller owns the transport. It must enforce public destination addresses, with automatic redirects,
		/// proxy credentials and cookies disabled. Only the favicon service can redirect to Google's image hosts.
		/// </remarks>
		/// <param name="http">The public-address image client.</param>
		/// <param name="uri">The discovered BIMI URL or the fixed Google favicon request.</param>
		/// <param name="bimi">Whether to require a static SVG Tiny PS logo instead of a raster favicon.</param>
		/// <param name="cancellationToken">Cancels the request and response buffering.</param>
		/// <returns>A PNG thumbnail, or null if no icon was found.</returns>
		internal static async Task<byte[]?> DownloadAsync (HttpClient http, Uri uri, bool bimi, CancellationToken cancellationToken)
		{
			for (int redirects = 0; ; redirects++) {
				if (uri.Scheme != "https" || !RemoteImageDownload.IsEligible (uri) ||
					(!bimi && uri.IdnHost != "www.google.com" && !uri.IdnHost.EndsWith (".gstatic.com", StringComparison.Ordinal)))
					throw new InvalidDataException ("Unsupported sender logo URL.");

				using var response = await http.GetAsync (uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait (false);

				if (!bimi && (int) response.StatusCode is 301 or 302 or 303 or 307 or 308 &&
					redirects < RemoteImageDownload.MaxRedirects && response.Headers.Location is { } next) {
					uri = new Uri (uri, next);
					continue;
				}

				if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
					return null;

				response.EnsureSuccessStatusCode ();

				var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant ();

				if (bimi ? type != "image/svg+xml" : type is not ("image/png" or "image/jpeg" or "image/webp" or "image/x-icon" or "image/vnd.microsoft.icon"))
					throw new InvalidDataException ("Unsupported sender logo type.");

				await response.Content.LoadIntoBufferAsync (bimi ? 32 * 1024 : 256 * 1024, cancellationToken).ConfigureAwait (false);
				using var stream = await response.Content.ReadAsStreamAsync (cancellationToken).ConfigureAwait (false);

				cancellationToken.ThrowIfCancellationRequested ();

				return SenderLogoImage.Render (stream, bimi);
			}
		}
	}
}
