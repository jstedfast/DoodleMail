// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Fetches eligible external images for the message reader.
	/// </summary>
	/// <remarks>
	/// Requests do not use cookies or automatic redirects. The download path limits both response size and time independently of MIME attachment handling.
	/// </remarks>
	internal static class RemoteImageDownload
	{
		static readonly HttpClient client = new HttpClient (new SocketsHttpHandler {
			ConnectCallback = ConnectAsync,
			AllowAutoRedirect = false,
			UseCookies = false,
			UseProxy = false,
		}) {
			Timeout = TimeSpan.FromSeconds (10),
			MaxResponseContentBufferSize = 4 * 1024 * 1024
		};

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
				throw new HttpRequestException ("Image host has no public address.");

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
		/// Redirects are not followed. The response must fit the buffer limit and declare a supported image media type; the bytes are not decoded here.
		/// </remarks>
		/// <param name="uri">Address of the requested external image.</param>
		/// <param name="cancellationToken">Cancellation token for the HTTP request.</param>
		/// <returns>The declared image type and response bytes.</returns>
		/// <exception cref="HttpRequestException">
		/// The address or connection was rejected, the response failed, or its content exceeded the size limit.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The response did not declare an accepted image format.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The request was canceled or timed out.
		/// </exception>
		internal static async Task<ReaderImage> FetchAsync (Uri uri, CancellationToken cancellationToken)
		{
			if (!IsEligible (uri))
				throw new HttpRequestException ("Unsupported remote image address.");

			using var response = await client.GetAsync (uri, cancellationToken);

			response.EnsureSuccessStatusCode ();

			string? type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant ();

			if (type is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif"))
				throw new InvalidDataException ("Unsupported remote image format.");

			return new ReaderImage (type, await response.Content.ReadAsByteArrayAsync (cancellationToken));
		}
	}
}
