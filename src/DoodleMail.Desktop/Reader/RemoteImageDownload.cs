// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace DoodleMail.Desktop {
	/// <summary>
	/// An in-memory image approved for display in a reader document.
	/// </summary>
	/// <remarks>
	/// Embedded MIME resources and completed downloads use the same representation. The bytes
	/// remain in their image format until the reader embeds them as a data URL.
	/// </remarks>
	/// <param name="MimeType">The accepted image media type.</param>
	/// <param name="Bytes">The image bytes, not the base64 text of a MIME part.</param>
	internal sealed record ReaderImage (string MimeType, byte[] Bytes);

	/// <summary>
	/// Fetches eligible external images for the message reader.
	/// </summary>
	/// <remarks>
	/// Requests do not use cookies or automatic redirects. The download path limits both response size and time independently of MIME attachment handling.
	/// </remarks>
	internal static class RemoteImageDownload
	{
		/// <summary>
		/// The maximum number of redirects followed for a single image download.
		/// </summary>
		internal const int MaxRedirects = 5;
		const int MaxImageBytes = 4 * 1024 * 1024;

		/// <summary>
		/// Gets the shared transport for reader requests to public addresses.
		/// </summary>
		/// <remarks>
		/// Callers must check the URL with <see cref="IsEligible"/> and must not change the
		/// default headers or dispose the client. Redirects and ambient credentials are disabled.
		/// </remarks>
		/// <value>The cookie-free client used for images and one-click unsubscribe.</value>
		internal static HttpClient Client { get; } = new HttpClient (new SocketsHttpHandler {
			ConnectCallback = ConnectAsync,
			ActivityHeadersPropagator = null,
			AllowAutoRedirect = false,
			UseCookies = false,
			UseProxy = false,
		});

		/// <summary>
		/// Converts a bare DNS name from Settings to the exact ASCII host used by the reader, without a network lookup.
		/// </summary>
		/// <param name="input">Host name entered by the user, possibly containing international characters.</param>
		/// <returns>The host, or null for a URL, pattern, IP address or ineligible domain.</returns>
		internal static string? ParseHost (string input)
		{
			string host;

			try {
				host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii (input.Trim ());
			} catch (ArgumentException) {
				return null;
			}

			return Uri.CheckHostName (host) == UriHostNameType.Dns && Uri.TryCreate ("https://" + host, UriKind.Absolute, out var uri) && IsEligible (uri)
				? uri.IdnHost : null;
		}

		/// <summary>
		/// Checks whether an image URL has an acceptable scheme, host, and port.
		/// </summary>
		/// <remarks>
		/// This checks URL syntax only. The connection callback separately resolves the host and filters destination addresses before connecting.
		/// </remarks>
		/// <param name="uri">Candidate image address from the message body.</param>
		/// <returns>True for eligible absolute HTTP or HTTPS URLs without credentials or nondefault ports.</returns>
		internal static bool IsEligible (Uri uri)
		{
			return uri.IsAbsoluteUri && uri.Scheme is "http" or "https" &&
				uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.HostNameType == UriHostNameType.Dns &&
				uri.IdnHost.TrimEnd ('.').Contains ('.') && !uri.IsLoopback;
		}

		static bool IsPublic (IPAddress address)
		{
			if (address.IsIPv4MappedToIPv6)
				address = address.MapToIPv4 ();

			var bytes = address.GetAddressBytes ();

			if (bytes.Length == 16)
				return (bytes[0] & 0xe0) == 0x20 && !(bytes[0] == 0x20 && (bytes[1] == 0x02 || bytes[1] == 1 && (bytes[2] == 0 || bytes[2] == 0x0d && bytes[3] == 0xb8)));

			return bytes[0] is not (0 or 10 or 127) && bytes[0] < 224 && !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
				!(bytes[0] == 169 && bytes[1] == 254) && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
				!(bytes[0] == 192 && bytes[1] is 0 or 168) && !(bytes[0] == 198 && bytes[1] is 18 or 19);
		}

		static async ValueTask<Stream> ConnectAsync (SocketsHttpConnectionContext context, CancellationToken cancellationToken)
		{
			// Connect to the checked addresses, rather than doing a second DNS lookup.
			var addresses = await Dns.GetHostAddressesAsync (context.DnsEndPoint.Host, cancellationToken);
			var targets = addresses.Where (IsPublic).ToArray ();

			if (targets.Length == 0)
				throw new HttpRequestException ("The host has no public address.");

			var socket = new Socket (SocketType.Stream, ProtocolType.Tcp);

			try {
				await socket.ConnectAsync (targets, context.DnsEndPoint.Port, cancellationToken);

				return new NetworkStream (socket, ownsSocket: true);
			} catch {
				socket.Dispose ();

				throw;
			}
		}

		/// <summary>
		/// Downloads a reader image from an eligible remote URL.
		/// </summary>
		/// <remarks>
		/// Permission for the original host covers eligible redirects to other domains for this download only.
		/// HTTPS cannot downgrade to HTTP, even for an explicit download.
		/// The response must fit the buffer limit and declare a supported image media type; the bytes are not decoded here.
		/// </remarks>
		/// <param name="uri">Address of the requested external image.</param>
		/// <param name="isTrusted">Checks permission for the original DNS host before each request, or null for a user-requested download.</param>
		/// <param name="cancellationToken">Cancellation token for the HTTP request.</param>
		/// <returns>A task yielding the declared image type and response bytes.</returns>
		/// <exception cref="HttpRequestException">
		/// The address or connection was rejected, the response failed, or its content exceeded the size limit.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The response did not declare an accepted image format.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The request was canceled or timed out.
		/// </exception>
		internal static Task<ReaderImage> FetchAsync (Uri uri, Func<string, bool>? isTrusted, CancellationToken cancellationToken)
		{
			return FetchAsync (Client, uri, isTrusted, cancellationToken);
		}

		/// <summary>
		/// Downloads an image through a bounded redirect chain using a caller-owned transport.
		/// </summary>
		/// <remarks>
		/// The transport must disable automatic redirects, credentials, proxies and cookies and connect only to checked public addresses.
		/// Each redirect must be eligible and the original host must still be trusted for an automatic download.
		/// The entire chain shares one timeout. Redirect bodies are discarded without buffering.
		/// </remarks>
		/// <param name="http">The HTTP client, which remains owned by the caller.</param>
		/// <param name="uri">Starting image URL.</param>
		/// <param name="isTrusted">Checks permission for the original DNS host before each request, or null for a user-requested download.</param>
		/// <param name="cancellationToken">Cancels the entire download.</param>
		/// <returns>A task yielding the final image's declared media type and encoded bytes.</returns>
		/// <exception cref="HttpRequestException">
		/// The initial URL or a redirect was rejected, the request failed, or the response exceeded the buffer limit.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The final response lacks a supported image media type.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The download was canceled or timed out.
		/// </exception>
		internal static async Task<ReaderImage> FetchAsync (HttpClient http, Uri uri, Func<string, bool>? isTrusted, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			var current = uri;

			if (!IsEligible (uri) || (isTrusted != null && !isTrusted (uri.IdnHost)))
				throw new HttpRequestException ("Unsupported remote image address.");

			timeout.CancelAfter (TimeSpan.FromSeconds (10));

			for (int redirects = 0; ; redirects++) {
				using var response = await http.GetAsync (current, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait (false);

				if ((int) response.StatusCode is 301 or 302 or 303 or 307 or 308) {
					if (redirects >= MaxRedirects) {
						throw new HttpRequestException (HttpRequestError.ConfigurationLimitExceeded,
							$"Image download reached the limit of {MaxRedirects} redirects.", null, response.StatusCode);
					}

					if (response.Headers.Location is not { } location || !Uri.TryCreate (current, location, out var next) || !IsEligible (next) ||
						(current.Scheme == "https" && next.Scheme != "https") || (isTrusted != null && !isTrusted (uri.IdnHost)))
						throw new HttpRequestException ("Image redirect not followed.", null, response.StatusCode);

					current = next;
					continue;
				}

				response.EnsureSuccessStatusCode ();
				string? type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant ();

				if (type is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif"))
					throw new InvalidDataException ("Unsupported remote image format.");

				await response.Content.LoadIntoBufferAsync (MaxImageBytes, timeout.Token).ConfigureAwait (false);
				return new ReaderImage (type, await response.Content.ReadAsByteArrayAsync (timeout.Token).ConfigureAwait (false));
			}
		}
	}
}
