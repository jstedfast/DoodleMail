// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Text;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Cryptography;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes the list commands advertised by a message, without contacting the list.
	/// </summary>
	/// <param name="Manual">First usable RFC 2369 web or mail link, in the list's preferred order.</param>
	/// <param name="OneClick">Candidate HTTPS endpoint, not authorized until its signature has been verified.</param>
	/// <param name="ListId">The unambiguous list identifier, or null if absent or invalid.</param>
	internal sealed record ListUnsubscribe (string Manual, Uri? OneClick, string? ListId)
	{
		/// <summary>
		/// Gets the exact unsubscribe URI used for cleanup only when List-Id is absent.
		/// </summary>
		/// <remarks>
		/// Compare the original spelling, including query parameters, without URI normalization.
		/// This value may contain private tokens. It does not authorize a POST.
		/// </remarks>
		/// <value>The single HTTPS link, or null if a List-Id field exists or the link is ambiguous.</value>
		internal string? CleanupUri { get; private init; }

		static string? SingleValue (HeaderList headers, HeaderId id)
		{
			int index = headers.IndexOf (id);

			if (index < 0 || headers.LastIndexOf (id) != index)
				return null;

			return Header.Unfold (Encoding.Latin1.GetString (headers[index].RawValue));
		}

		/// <summary>
		/// Reads the identifier for destructive matching, rejecting multiple List-Id fields.
		/// </summary>
		/// <param name="headers">Original message headers or a projection containing all List-Id fields.</param>
		/// <returns>The bare identifier, or null if absent, malformed or ambiguous.</returns>
		internal static string? ReadListId (HeaderList headers)
		{
			return MailingListId.FromHeader (SingleValue (headers, HeaderId.ListId));
		}

		static bool IsMailLink (string value)
		{
			try {
				using var message = ReaderLink.CreateMessage (value);

				return message.To.Count == 1 && message.To[0] is MailboxAddress && message.Cc.Count == 0 && message.Bcc.Count == 0;
			} catch (FormatException) {
				return false;
			}
		}

		static bool SkipComments (ref ReadOnlySpan<char> text)
		{
			text = text.TrimStart (" \t");

			while (!text.IsEmpty && text[0] == '(') {
				int depth = 1, index = 1;

				while (index < text.Length && depth != 0) {
					switch (text[index++]) {
					case '\\': index++; break;
					case '(': depth++; break;
					case ')': depth--; break;
					}
				}

				if (depth != 0)
					return false;

				text = text[index..].TrimStart (" \t");
			}

			return true;
		}

		static bool CoversCommands (Header signature)
		{
			foreach (var tag in signature.Value.Split (';')) {
				var parts = tag.Split ('=', 2, StringSplitOptions.TrimEntries);

				if (parts.Length != 2 || parts[0] != "h")
					continue;

				var names = parts[1].Split (':', StringSplitOptions.TrimEntries);

				return names.Contains ("List-Unsubscribe", StringComparer.OrdinalIgnoreCase) &&
					names.Contains ("List-Unsubscribe-Post", StringComparer.OrdinalIgnoreCase);
			}

			return false;
		}

		/// <summary>
		/// Selects DKIM signatures that name both list commands in their signed header set.
		/// </summary>
		/// <param name="headers">Original message headers.</param>
		/// <returns>Candidate signatures within MimeKit's default limit, in message order.</returns>
		internal static IEnumerable<Header> Signatures (HeaderList headers)
		{
			return headers.Where (header => header.Id == HeaderId.DkimSignature).Take (10).Where (CoversCommands);
		}

		/// <summary>
		/// Parses bracketed list commands without performing DNS or HTTP requests.
		/// </summary>
		/// <remarks>
		/// RFC 8058 requires exactly one HTTPS URI but permits non-web alternatives.
		/// A signature naming both fields is a candidate, not evidence that the signature passed.
		/// </remarks>
		/// <param name="headers">The original message's header collection.</param>
		/// <returns>Available commands, or null if no usable command was supplied.</returns>
		internal static ListUnsubscribe? FromHeaders (HeaderList headers)
		{
			if (SingleValue (headers, HeaderId.ListUnsubscribe) is not { } value)
				return null;

			var remaining = value.AsSpan ().Trim ();
			bool candidate = true;
			string? manual = null;
			Uri? endpoint = null;

			while (!remaining.IsEmpty) {
				if (!SkipComments (ref remaining) || remaining.IsEmpty || remaining[0] != '<')
					return null;

				int end = remaining.IndexOf ('>');

				if (end < 2)
					return null;

				// RFC 2369 allows readers to ignore whitespace inserted by folding within a URL.
				var link = remaining[1..end].ToString ().Replace (" ", string.Empty).Replace ("\t", string.Empty);

				if (link.Any (c => c <= ' ' || c >= 127 || c is '<' or '\\') || !Uri.TryCreate (link, UriKind.Absolute, out var uri))
					return null;

				if (uri.Scheme == Uri.UriSchemeMailto && IsMailLink (link)) {
					manual ??= link;
				} else if (!uri.IsWellFormedOriginalString ()) {
					return null;
				} else if (RemoteImageDownload.IsEligible (uri)) {
					candidate &= endpoint == null && uri.Scheme == Uri.UriSchemeHttps && uri.Fragment.Length == 0;
					endpoint = uri;
					manual ??= uri.AbsoluteUri;
				} else if (uri.Scheme is "http" or "https" or "mailto") {
					candidate = false;
				}

				remaining = remaining[(end + 1)..];
				if (!SkipComments (ref remaining))
					return null;

				if (remaining.IsEmpty)
					break;

				if (remaining[0] != ',')
					return null;

				remaining = remaining[1..].TrimStart ();
				if (remaining.IsEmpty)
					return null;
			}

			if (manual == null)
				return null;

			if (!candidate)
				endpoint = null;

			var post = SingleValue (headers, HeaderId.ListUnsubscribePost);
			bool oneClick = endpoint != null && string.Equals (post, "List-Unsubscribe=One-Click", StringComparison.OrdinalIgnoreCase) &&
				Signatures (headers).Any ();

			return new ListUnsubscribe (manual, oneClick ? endpoint : null, ReadListId (headers)) {
				CleanupUri = headers.Contains (HeaderId.ListId) ? null : endpoint?.OriginalString
			};
		}
	}

	/// <summary>
	/// Authorizes a POST only to the endpoint verified on the original message.
	/// </summary>
	internal sealed class OneClickUnsubscribe
	{
		readonly Uri endpoint;

		OneClickUnsubscribe (Uri endpoint)
		{
			this.endpoint = endpoint;
		}

		/// <summary>
		/// Verifies the original message before authorizing a one-click request.
		/// </summary>
		/// <remarks>
		/// The caller retains the stream. No HTTP request is made. A single passing DKIM
		/// signature must cover both commands on the same message.
		/// </remarks>
		/// <param name="command">List commands displayed in the reader.</param>
		/// <param name="source">Original MIME bytes positioned at the beginning of the message.</param>
		/// <param name="resolver">Resolver for the signing domain's public key.</param>
		/// <param name="cancellationToken">Cancels parsing and verification.</param>
		/// <returns>The verified request, or null if only manual unsubscribe is available.</returns>
		/// <exception cref="OperationCanceledException">
		/// Verification was canceled.
		/// </exception>
		internal static async Task<OneClickUnsubscribe?> VerifyAsync (ListUnsubscribe command, Stream source, IDnsResolver resolver, CancellationToken cancellationToken)
		{
			using var message = MimeMessage.Load (source, MimeContentStorage.Source, cancellationToken);
			var original = ListUnsubscribe.FromHeaders (message.Headers);
			var verifier = new DkimVerifier (resolver);

			if (original?.OneClick == null || original != command)
				return null;

			foreach (var signature in ListUnsubscribe.Signatures (message.Headers)) {
				var result = await verifier.VerifyAsync (message, signature, cancellationToken).ConfigureAwait (false);

				if (result.Status == DkimSignatureStatus.Pass)
					return new OneClickUnsubscribe (original.OneClick);
			}

			return null;
		}

		/// <summary>
		/// Sends the RFC 8058 form once after user consent and successful verification.
		/// </summary>
		/// <remarks>
		/// The caller supplies a cookie-free transport without automatic redirects, credentials
		/// or proxies. A redirect is not an acknowledgment and must not trigger deletion.
		/// </remarks>
		/// <param name="http">Caller-owned transport restricted to public destinations.</param>
		/// <param name="cancellationToken">Cancels the request but cannot recall an accepted POST.</param>
		/// <returns>A task completing only after a successful HTTP response.</returns>
		/// <exception cref="HttpRequestException">
		/// The request failed or the server did not acknowledge it with a 2xx response.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The request timed out or was canceled.
		/// </exception>
		internal async Task PostAsync (HttpClient http, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			using var request = new HttpRequestMessage (HttpMethod.Post, endpoint) {
				Content = new FormUrlEncodedContent ([new KeyValuePair<string, string> ("List-Unsubscribe", "One-Click")])
			};

			timeout.CancelAfter (TimeSpan.FromSeconds (20));
			using var response = await http.SendAsync (request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait (false);

			response.EnsureSuccessStatusCode ();
		}
	}
}
