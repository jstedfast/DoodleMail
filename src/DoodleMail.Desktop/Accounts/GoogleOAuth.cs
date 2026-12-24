// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Text;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Reports an OAuth error returned by Google's token or authorization endpoint.
	/// </summary>
	/// <remarks>
	/// A refusal in the browser is reported as <c>access_denied</c>, distinct from cancellation by the calling application.
	/// </remarks>
	internal sealed class GoogleTokenException : Exception
	{
		/// <summary>
		/// Creates the exception for an OAuth error code such as <c>invalid_grant</c>.
		/// </summary>
		/// <remarks>
		/// The provider's error code is kept separate from the diagnostic so callers can decide whether
		/// to request consent again without parsing the message.
		/// </remarks>
		/// <param name="error">The OAuth error code, or an empty string when Google sent none.</param>
		/// <param name="message">The diagnostic shown to the user.</param>
		public GoogleTokenException (string error, string message) : base (message)
		{
			Error = error;
		}

		/// <summary>
		/// Gets the OAuth error code.
		/// </summary>
		/// <value>The provider's machine-readable error, or an empty string when no code was supplied.</value>
		public string Error { get; }
	}

	/// <summary>
	/// Tokens returned by Google's token endpoint.
	/// </summary>
	/// <remarks>
	/// Google may omit the refresh token during renewal. In that case the caller must retain the
	/// previous refresh token for subsequent requests.
	/// </remarks>
	/// <param name="AccessToken">The bearer token for IMAP, SMTP and Google APIs.</param>
	/// <param name="RefreshToken">The long-lived refresh token, when Google issued or kept one.</param>
	/// <param name="IdToken">The OpenID Connect ID token, when requested.</param>
	/// <param name="Scope">The space-separated granted scopes, when Google reported them.</param>
	/// <param name="ExpiresInSeconds">The access token lifetime, when reported.</param>
	internal sealed record GoogleTokens (string AccessToken, string? RefreshToken, string? IdToken, string? Scope, long? ExpiresInSeconds);

	/// <summary>
	/// The verified identity claims of a Google ID token.
	/// </summary>
	/// <remarks>
	/// A valid token alone does not establish mailbox ownership. Sign-in also requires a verified
	/// email address that matches the selected mailbox.
	/// </remarks>
	/// <param name="Email">The email claim, or an empty string if absent.</param>
	/// <param name="EmailVerified">Whether Google verified the email address.</param>
	internal sealed record GoogleIdentity (string Email, bool EmailVerified);

	/// <summary>
	/// Implements Google's installed-app OAuth flow: browser authorization with PKCE on a loopback redirect,
	/// refresh-token renewal, and ID token verification.
	/// </summary>
	/// <remarks>
	/// The shared HTTP client does not follow redirects or use cookies. A supplied client remains caller-owned.
	/// Callers must verify the returned identity against the selected mailbox and protect any saved refresh token.
	/// </remarks>
	internal static class GoogleOAuth
	{
		const string DefaultClientId = "169516573745-her7m8lfdnc9lf1qtqpld4bbg0lh02j6.apps.googleusercontent.com";
		const string RegistrationFile = "gmail_secret.json";

		/// <summary>
		/// Explains how to configure browser sign-in when no Google desktop registration is available.
		/// </summary>
		internal const string MissingRegistration = $"Save Google's Desktop app JSON as {RegistrationFile} beside settings.json, or set DOODLEMAIL_GOOGLE_CLIENT_SECRET and restart Doodle Mail.";

		/// <summary>
		/// The browser endpoint where the user grants access to Google services.
		/// </summary>
		internal const string AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";

		/// <summary>
		/// The endpoint that exchanges authorization codes and refresh tokens for access tokens.
		/// </summary>
		internal const string TokenEndpoint = "https://oauth2.googleapis.com/token";

		/// <summary>
		/// The endpoint publishing Google's current public keys for ID token verification.
		/// </summary>
		internal const string KeysEndpoint = "https://www.googleapis.com/oauth2/v3/certs";

		const int MaxResponseBytes = 256 * 1024;
		static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes (5);

		static readonly HttpClient client = new HttpClient (new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) {
			Timeout = TimeSpan.FromSeconds (30)
		};

		/// <summary>
		/// Resolves the Google desktop client for browser sign-in and token renewal.
		/// </summary>
		/// <remarks>
		/// An environment secret bypasses the file and uses the configured or built-in client ID.
		/// Otherwise read the downloaded registration as a pair, ignoring any endpoint URLs in it.
		/// </remarks>
		/// <param name="clientId">The nonblank client ID override, or null.</param>
		/// <param name="clientSecret">The nonblank secret override, or null.</param>
		/// <param name="localAppData">The current user's local application data directory.</param>
		/// <returns>The client ID and secret, or null if neither source is configured.</returns>
		/// <exception cref="InvalidOperationException">
		/// The registration file is unreadable, invalid or does not match the configured client ID.
		/// </exception>
		internal static (string ClientId, string ClientSecret)? LoadRegistration (string? clientId, string? clientSecret, string localAppData)
		{
			if (clientSecret != null)
				return (clientId ?? DefaultClientId, clientSecret);

			if (!Path.IsPathFullyQualified (localAppData))
				return null;

			var path = Path.Combine (localAppData, "DoodleMail", RegistrationFile);

			try {
				using var file = File.OpenRead (path);
				using var document = JsonDocument.Parse (file);
				var root = document.RootElement;

				if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty ("installed", out var installed) ||
					installed.ValueKind != JsonValueKind.Object)
					throw new InvalidOperationException ($"Use the JSON for a Google Desktop app in {path}.");

				var id = Text (installed, "client_id");
				var secret = Text (installed, "client_secret");

				if (string.IsNullOrWhiteSpace (id) || string.IsNullOrWhiteSpace (secret))
					throw new InvalidOperationException ($"The Google Desktop app in {path} needs both client_id and client_secret.");

				if (clientId != null && clientId != id)
					throw new InvalidOperationException ($"DOODLEMAIL_GOOGLE_CLIENT_ID does not match the Google Desktop app in {path}.");

				return (id, secret);
			} catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
				return null;
			} catch (JsonException) {
				throw new InvalidOperationException ($"Invalid JSON in {path}. Download the Google Desktop app registration again.");
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				throw new InvalidOperationException ($"Cannot read the Google Desktop app registration in {path}. Check file permissions.", ex);
			}
		}

		/// <summary>
		/// Renews an access token; Google keeps the refresh token unless it returns a new one.
		/// </summary>
		/// <param name="clientId">The desktop application ID for which access was granted.</param>
		/// <param name="clientSecret">The secret associated with that registration.</param>
		/// <param name="refreshToken">The account's previously issued refresh token.</param>
		/// <param name="cancellationToken">Cancels the token request and response read.</param>
		/// <param name="http">A caller-owned HTTP client, or null to use the shared client.</param>
		/// <returns>The renewed tokens, retaining the previous refresh token if Google omitted it.</returns>
		/// <exception cref="GoogleTokenException">
		/// Google rejected the refresh request with an OAuth error.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The successful response was malformed or lacked an access token.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The request was canceled or timed out.
		/// </exception>
		internal static async Task<GoogleTokens> RefreshAsync (string clientId, string clientSecret, string refreshToken, CancellationToken cancellationToken, HttpClient? http = null)
		{
			var tokens = await RequestTokenAsync (http ?? client, [
				new ("grant_type", "refresh_token"), new ("refresh_token", refreshToken),
				new ("client_id", clientId), new ("client_secret", clientSecret)
			], cancellationToken).ConfigureAwait (false);

			return string.IsNullOrWhiteSpace (tokens.RefreshToken) ? tokens with { RefreshToken = refreshToken } : tokens;
		}

		/// <summary>
		/// Opens the system browser for consent and exchanges the code received on a loopback listener.
		/// </summary>
		/// <remarks>
		/// Only a callback matching this request's state completes the wait. The listener is disposed on exit,
		/// including cancellation, without closing the user's browser.
		/// </remarks>
		/// <param name="clientId">The Google desktop application ID.</param>
		/// <param name="clientSecret">The registration secret for the code exchange.</param>
		/// <param name="scopes">Permissions to request from the user.</param>
		/// <param name="loginHint">The suggested Google account, not proof of the authorized identity.</param>
		/// <param name="openBrowser">Opens the supplied authorization URL and reports whether the launch succeeded.</param>
		/// <param name="cancellationToken">Cancels the callback wait or the subsequent code exchange.</param>
		/// <param name="http">A caller-owned HTTP client for the exchange, or null to use the shared client.</param>
		/// <returns>The tokens issued for the grant, before ID token verification.</returns>
		/// <exception cref="InvalidOperationException">
		/// The browser could not start or the successful token response was malformed or missing its access token.
		/// </exception>
		/// <exception cref="GoogleTokenException">
		/// Authorization returned an error or no code, or Google refused the code exchange.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled or the token request timed out.
		/// </exception>
		internal static async Task<GoogleTokens> AuthorizeAsync (string clientId, string clientSecret, IEnumerable<string> scopes, string loginHint,
			Func<string, bool> openBrowser, CancellationToken cancellationToken, HttpClient? http = null)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var verifier = Base64Url.EncodeToString (RandomNumberGenerator.GetBytes (32));
			var challenge = Base64Url.EncodeToString (SHA256.HashData (Encoding.ASCII.GetBytes (verifier)));
			var state = Base64Url.EncodeToString (RandomNumberGenerator.GetBytes (16));
			var redirect = $"http://127.0.0.1:{FreePort ()}/authorize/";

			using var listener = new HttpListener ();
			listener.Prefixes.Add (redirect);
			listener.Start ();

			var url = AuthorizationEndpoint + "?" + Query ([
				new ("response_type", "code"), new ("client_id", clientId), new ("redirect_uri", redirect),
				new ("scope", string.Join (' ', scopes)), new ("state", state),
				new ("code_challenge", challenge), new ("code_challenge_method", "S256"),
				new ("access_type", "offline"), new ("prompt", "consent"), new ("login_hint", loginHint)
			]);

			cancellationToken.ThrowIfCancellationRequested ();

			if (!openBrowser (url))
				throw new InvalidOperationException ("Could not open a web browser for Google sign-in.");

			var code = await ReceiveCodeAsync (listener, state, cancellationToken).ConfigureAwait (false);

			return await RequestTokenAsync (http ?? client, [
				new ("grant_type", "authorization_code"), new ("code", code), new ("redirect_uri", redirect),
				new ("client_id", clientId), new ("client_secret", clientSecret), new ("code_verifier", verifier)
			], cancellationToken).ConfigureAwait (false);
		}

		static int FreePort ()
		{
			using var probe = new TcpListener (IPAddress.Loopback, 0);

			probe.Start ();

			return ((IPEndPoint) probe.LocalEndpoint).Port;
		}

		static string Query (IEnumerable<KeyValuePair<string, string>> pairs)
		{
			return string.Join ('&', pairs.Select (pair => Uri.EscapeDataString (pair.Key) + "=" + Uri.EscapeDataString (pair.Value)));
		}

		static async Task<string> ReceiveCodeAsync (HttpListener listener, string state, CancellationToken cancellationToken)
		{
			while (true) {
				cancellationToken.ThrowIfCancellationRequested ();

				// Cancel the wait, not the listener. AuthorizeAsync disposes it when this unwinds.
				var context = await listener.GetContextAsync ().WaitAsync (cancellationToken).ConfigureAwait (false);
				var query = context.Request.QueryString;

				// Browsers also request favicons; only the redirect carrying our state completes sign-in.
				if (context.Request.Url?.AbsolutePath != "/authorize/" || query["state"] != state) {
					context.Response.StatusCode = 404;
					context.Response.Close ();
					continue;
				}

				var error = query["error"];
				var code = query["code"];

				await RespondAsync (context.Response, error == null && !string.IsNullOrEmpty (code)
					? "Sign-in complete. You can close this window and return to Doodle Mail."
					: "Sign-in was not completed. You can close this window and return to Doodle Mail.").ConfigureAwait (false);

				if (error != null)
					throw new GoogleTokenException (error, error == "access_denied" ? "Google sign-in was cancelled." : $"Google sign-in failed ({error}).");

				return string.IsNullOrEmpty (code) ? throw new GoogleTokenException (string.Empty, "Google sign-in returned no authorization code.") : code;
			}
		}

		static async Task RespondAsync (HttpListenerResponse response, string message)
		{
			var body = Encoding.UTF8.GetBytes ("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Doodle Mail</title></head>" +
				"<body style=\"font-family:sans-serif;margin:3em\"><p>" + WebUtility.HtmlEncode (message) + "</p></body></html>");

			response.ContentType = "text/html; charset=utf-8";
			response.ContentLength64 = body.Length;
			await response.OutputStream.WriteAsync (body).ConfigureAwait (false);
			response.Close ();
		}

		static async Task<JsonDocument> ReadJsonAsync (HttpResponseMessage response, CancellationToken cancellationToken)
		{
			await response.Content.LoadIntoBufferAsync (MaxResponseBytes, cancellationToken).ConfigureAwait (false);

			var bytes = await response.Content.ReadAsByteArrayAsync (cancellationToken).ConfigureAwait (false);

			try {
				return JsonDocument.Parse (bytes);
			} catch (JsonException ex) {
				response.EnsureSuccessStatusCode ();
				throw new InvalidOperationException ("Google returned an invalid JSON response.", ex);
			}
		}

		static string ReadMailbox (string? value)
		{
			if (string.IsNullOrWhiteSpace (value) || value.Any (char.IsControl) ||
				!MailboxAddress.TryParse (value, out var mailbox) || mailbox.Domain.Length == 0 || mailbox.Address != value)
				throw new InvalidDataException ("Gmail returned an invalid sending address.");

			return mailbox.Address;
		}

		/// <summary>
		/// Reads the primary address and verified custom From addresses for the authenticated Gmail account.
		/// </summary>
		/// <remarks>
		/// Requests only identity fields, not signatures or relay settings. The supplied client remains
		/// caller-owned and must not follow redirects. No account settings are changed at Google.
		/// </remarks>
		/// <param name="account">The profile whose login must match Gmail's primary mailbox.</param>
		/// <param name="token">The account's mail access token.</param>
		/// <param name="cancellationToken">Cancels the request and response read.</param>
		/// <param name="http">An optional client in place of the shared Google client.</param>
		/// <returns>A complete snapshot of usable sending identities.</returns>
		/// <exception cref="InvalidDataException">
		/// The response is incomplete, ambiguous, or belongs to another mailbox.
		/// </exception>
		internal static async Task<List<SendingIdentity>> GetSendingIdentitiesAsync (MailAccount account, string token,
			CancellationToken cancellationToken, HttpClient? http = null)
		{
			const string url = "https://gmail.googleapis.com/gmail/v1/users/me/settings/sendAs" +
				"?fields=sendAs(sendAsEmail,displayName,replyToAddress,isPrimary,isDefault,verificationStatus)";
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			using var request = new HttpRequestMessage (HttpMethod.Get, url);

			http ??= client;
			timeout.CancelAfter (http.Timeout);
			request.Headers.Authorization = new AuthenticationHeaderValue ("Bearer", token);

			using var response = await http.SendAsync (request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait (false);

			if (response.StatusCode == HttpStatusCode.Forbidden)
				throw new InvalidOperationException ("Gmail denied access to sending identities. Check that the Gmail API is enabled for the Google OAuth project.");

			response.EnsureSuccessStatusCode ();

			using var data = await ReadJsonAsync (response, timeout.Token).ConfigureAwait (false);
			var root = data.RootElement;
			var identities = new List<SendingIdentity> ();
			var addresses = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
			string? primaryName = null;

			if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty ("sendAs", out var sendAs) || sendAs.ValueKind != JsonValueKind.Array)
				throw new InvalidDataException ("Gmail returned no sending identities.");

			foreach (var item in sendAs.EnumerateArray ()) {
				bool primary = item.TryGetProperty ("isPrimary", out var isPrimary) && isPrimary.GetBoolean ();

				if (!primary && Text (item, "verificationStatus") != "accepted")
					continue;

				var address = ReadMailbox (Text (item, "sendAsEmail"));
				var name = Text (item, "displayName") ?? "";
				var reply = Text (item, "replyToAddress");
				bool defaultSender = item.TryGetProperty ("isDefault", out var isDefault) && isDefault.GetBoolean ();

				if (!addresses.Add (address) || name.Any (char.IsControl))
					throw new InvalidDataException ("Gmail returned a duplicate address or invalid display name.");

				if (primary) {
					if (!address.Equals (account.Login, StringComparison.OrdinalIgnoreCase))
						throw new InvalidDataException ("Gmail returned identities for a different mailbox.");

					primaryName = name.Length == 0 ? account.DisplayName : name;
				}

				identities.Add (new SendingIdentity (account, address, name, string.IsNullOrEmpty (reply) ? null : ReadMailbox (reply), defaultSender, true));
			}

			if (primaryName == null || identities.Count (identity => identity.IsDefault) != 1)
				throw new InvalidDataException ("Gmail did not return a primary address and a unique usable default sender.");

			for (int i = 0; i < identities.Count; i++) {
				if (identities[i].DisplayName.Length == 0)
					identities[i] = identities[i] with { DisplayName = primaryName };
			}

			return identities;
		}

		static async Task<GoogleTokens> RequestTokenAsync (HttpClient http, KeyValuePair<string, string>[] form, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			using var request = new HttpRequestMessage (HttpMethod.Post, TokenEndpoint) { Content = new FormUrlEncodedContent (form) };

			timeout.CancelAfter (http.Timeout);

			using var response = await http.SendAsync (request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait (false);
			using var data = await ReadJsonAsync (response, timeout.Token).ConfigureAwait (false);
			var root = data.RootElement;

			if (root.ValueKind != JsonValueKind.Object) {
				response.EnsureSuccessStatusCode ();
				throw new InvalidOperationException ("Google's token endpoint returned no JSON object.");
			}

			if (!response.IsSuccessStatusCode || root.TryGetProperty ("error", out _)) {
				var error = Text (root, "error") ?? string.Empty;
				var description = Text (root, "error_description");

				if (error.Length == 0)
					throw new HttpRequestException ($"Google's token endpoint failed ({(int) response.StatusCode}).", null, response.StatusCode);

				throw new GoogleTokenException (error, $"Google refused the token request ({error}{(description is { Length: > 0 } ? ": " + description : string.Empty)}).");
			}

			var access = Text (root, "access_token");

			if (string.IsNullOrEmpty (access))
				throw new InvalidOperationException ("Google's token endpoint returned no access token.");

			return new GoogleTokens (access, Text (root, "refresh_token"), Text (root, "id_token"), Text (root, "scope"),
				root.TryGetProperty ("expires_in", out var expires) && expires.ValueKind == JsonValueKind.Number && expires.TryGetInt64 (out var seconds) ? seconds : null);
		}

		static string? Text (JsonElement element, string property)
		{
			return element.TryGetProperty (property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString () : null;
		}

		/// <summary>
		/// Verifies an RS256 ID token against Google's published signing keys, its issuer, audience and lifetime.
		/// </summary>
		/// <remarks>
		/// A valid signature does not guarantee a verified email claim. Check both the verification flag and
		/// the address before associating the identity with an existing mailbox.
		/// </remarks>
		/// <param name="idToken">The compact signed ID token from Google's token response.</param>
		/// <param name="clientId">The application ID expected among the token's audiences.</param>
		/// <param name="cancellationToken">Cancels signing key retrieval.</param>
		/// <param name="http">A caller-owned HTTP client for key retrieval, or null to use the shared client.</param>
		/// <param name="now">The reference instant for lifetime checks, or null for the current UTC time.</param>
		/// <returns>The signed email claim and its verification status.</returns>
		/// <exception cref="InvalidOperationException">
		/// The token is malformed, unsigned by Google, expired or for another client.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Signing key retrieval was canceled or timed out.
		/// </exception>
		internal static async Task<GoogleIdentity> VerifyIdTokenAsync (string idToken, string clientId, CancellationToken cancellationToken,
			HttpClient? http = null, DateTimeOffset? now = null)
		{
			var parts = idToken.Split ('.');

			if (parts.Length != 3)
				throw Invalid ("it is not a signed JWT");

			JsonElement header, payload;
			byte[] signature;

			try {
				header = JsonDocument.Parse (Base64Url.DecodeFromChars (parts[0])).RootElement.Clone ();
				payload = JsonDocument.Parse (Base64Url.DecodeFromChars (parts[1])).RootElement.Clone ();
				signature = Base64Url.DecodeFromChars (parts[2]);
			} catch (Exception ex) when (ex is FormatException or JsonException) {
				throw Invalid ("it is malformed", ex);
			}

			if (header.ValueKind != JsonValueKind.Object || payload.ValueKind != JsonValueKind.Object || Text (header, "alg") != "RS256" || Text (header, "kid") is not { Length: > 0 } kid)
				throw Invalid ("it does not use an RS256 signing key");

			using var key = await FindKeyAsync (http ?? client, kid, cancellationToken).ConfigureAwait (false);

			if (!key.VerifyData (Encoding.ASCII.GetBytes (parts[0] + "." + parts[1]), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
				throw Invalid ("its signature does not match Google's key");

			if (Text (payload, "iss") is not ("accounts.google.com" or "https://accounts.google.com"))
				throw Invalid ("it was not issued by Google");

			var audienceMatches = payload.TryGetProperty ("aud", out var audience) && (audience.ValueKind == JsonValueKind.String
				? audience.GetString () == clientId
				: audience.ValueKind == JsonValueKind.Array && audience.EnumerateArray ().Any (value => value.ValueKind == JsonValueKind.String && value.GetString () == clientId));

			if (!audienceMatches)
				throw Invalid ("it was issued for another client");

			var time = now ?? DateTimeOffset.UtcNow;

			if (Seconds (payload, "exp") is not { } exp || time - ClockSkew >= DateTimeOffset.FromUnixTimeSeconds (exp))
				throw Invalid ("it has expired");

			if (Seconds (payload, "iat") is { } iat && time + ClockSkew < DateTimeOffset.FromUnixTimeSeconds (iat))
				throw Invalid ("it was issued in the future");

			var verified = payload.TryGetProperty ("email_verified", out var flag) &&
				(flag.ValueKind == JsonValueKind.True || (flag.ValueKind == JsonValueKind.String && flag.GetString () == "true"));

			return new GoogleIdentity (Text (payload, "email") ?? string.Empty, verified);
		}

		static long? Seconds (JsonElement payload, string property)
		{
			return payload.TryGetProperty (property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64 (out var seconds) ? seconds : null;
		}

		static InvalidOperationException Invalid (string reason, Exception? inner = null)
		{
			return new InvalidOperationException ($"The Google ID token could not be verified because {reason}. Check the system clock and the configured Google client ID, then reconnect.", inner);
		}

		static async Task<RSA> FindKeyAsync (HttpClient http, string kid, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);

			timeout.CancelAfter (http.Timeout);

			using var response = await http.GetAsync (KeysEndpoint, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait (false);

			response.EnsureSuccessStatusCode ();

			using var data = await ReadJsonAsync (response, timeout.Token).ConfigureAwait (false);

			if (data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty ("keys", out var keys) && keys.ValueKind == JsonValueKind.Array) {
				foreach (var jwk in keys.EnumerateArray ()) {
					if (jwk.ValueKind != JsonValueKind.Object || Text (jwk, "kid") != kid || Text (jwk, "kty") != "RSA" ||
						Text (jwk, "n") is not { } modulus || Text (jwk, "e") is not { } exponent)
						continue;

					var rsa = RSA.Create ();

					try {
						rsa.ImportParameters (new RSAParameters { Modulus = Base64Url.DecodeFromChars (modulus), Exponent = Base64Url.DecodeFromChars (exponent) });
						return rsa;
					} catch {
						rsa.Dispose ();
						throw;
					}
				}
			}

			throw Invalid ("Google no longer publishes its signing key");
		}
	}
}
