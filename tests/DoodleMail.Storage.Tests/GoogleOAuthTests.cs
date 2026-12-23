// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class GoogleOAuthTests
	{
		const string ClientId = "client.apps.googleusercontent.com";

		sealed class Transport : HttpMessageHandler
		{
			readonly Queue<Func<HttpRequestMessage, string, HttpResponseMessage>> replies = new ();

			/// <summary>
			/// Queues a handler that inspects the request and its form body and returns a response.
			/// </summary>
			internal void Expect (Func<HttpRequestMessage, string, HttpResponseMessage> reply)
			{
				replies.Enqueue (reply);
			}

			internal int Pending => replies.Count;

			protected override async Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync (cancellationToken);

				return replies.Dequeue () (request, body);
			}
		}

		static HttpResponseMessage Json (string json, HttpStatusCode status = HttpStatusCode.OK)
		{
			return new HttpResponseMessage (status) { Content = new StringContent (json, Encoding.UTF8, "application/json") };
		}

		/// <summary>
		/// Only the primary address and accepted aliases are selectable, even when Gmail lists the primary last.
		/// </summary>
		[Test]
		public async Task GmailReturnsVerifiedSendersWithTheirOwnReplyAddresses ()
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "owner@example.org", "imap.gmail.com", 993);
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect ((request, _) => {
				Assert.That (request.Method, Is.EqualTo (HttpMethod.Get));
				Assert.That (request.RequestUri!.GetLeftPart (UriPartial.Path), Is.EqualTo ("https://gmail.googleapis.com/gmail/v1/users/me/settings/sendAs"));
				Assert.That (request.Headers.Authorization!.ToString (), Is.EqualTo ("Bearer mail-token"));

				return Json ("""
					{"sendAs":[
						{"sendAsEmail":"work@example.org","verificationStatus":"accepted","isDefault":true,"replyToAddress":"team@example.org"},
						{"sendAsEmail":"waiting@example.org","verificationStatus":"pending"},
						{"sendAsEmail":"other@example.org"},
						{"sendAsEmail":"owner@example.org","displayName":"Owner","isPrimary":true}
					]}
					""");
			});

			var result = await GoogleOAuth.GetSendingIdentitiesAsync (account, "mail-token", default, http);

			Assert.That (result, Is.EqualTo (new[] {
				new SendingIdentity (account, "work@example.org", "Owner", "team@example.org", true, true),
				new SendingIdentity (account, account.Login, "Owner", null, false, true)
			}));
		}

		/// <summary>
		/// A wrong mailbox, malformed address or incomplete response must not replace a cached set.
		/// </summary>
		[TestCase ("other@example.org", "reply@example.org", true)]
		[TestCase ("owner@example.org", "one@example.org,two@example.org", true)]
		[TestCase ("owner@example.org", "reply@example.org", false)]
		public void GmailRejectsInvalidIdentitySnapshots (string owner, string reply, bool hasDefault)
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "owner@example.org", "imap.gmail.com", 993);
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect ((_, _) => Json ($$"""
				{"sendAs":[{"sendAsEmail":"{{owner}}","isPrimary":true,"isDefault":{{hasDefault.ToString ().ToLowerInvariant ()}},"replyToAddress":"{{reply}}"}]}
				"""));

			Assert.ThrowsAsync<InvalidDataException> (() => GoogleOAuth.GetSendingIdentitiesAsync (account, "mail-token", default, http));
		}

		static Dictionary<string, string> Form (string body)
		{
			var form = HttpUtility.ParseQueryString (body);

			return form.AllKeys.ToDictionary (key => key!, key => form[key]!);
		}

		static string Encode (JsonObject value)
		{
			return Base64Url.EncodeToString (Encoding.UTF8.GetBytes (value.ToJsonString ()));
		}

		static string Sign (RSA key, string kid, JsonObject claims, string alg = "RS256")
		{
			var signed = Encode (new JsonObject { ["alg"] = alg, ["kid"] = kid, ["typ"] = "JWT" }) + "." + Encode (claims);
			var signature = key.SignData (Encoding.ASCII.GetBytes (signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

			return signed + "." + Base64Url.EncodeToString (signature);
		}

		static string Keys (RSA key, string kid)
		{
			var parameters = key.ExportParameters (false);

			return new JsonObject {
				["keys"] = new JsonArray (new JsonObject {
					["kty"] = "RSA", ["alg"] = "RS256", ["use"] = "sig", ["kid"] = kid,
					["n"] = Base64Url.EncodeToString (parameters.Modulus), ["e"] = Base64Url.EncodeToString (parameters.Exponent)
				})
			}.ToJsonString ();
		}

		static JsonObject Claims (DateTimeOffset now)
		{
			return new JsonObject {
				["iss"] = "https://accounts.google.com", ["aud"] = ClientId, ["email"] = "ada@example.test", ["email_verified"] = true,
				["iat"] = now.ToUnixTimeSeconds (), ["exp"] = now.AddHours (1).ToUnixTimeSeconds ()
			};
		}

		/// <summary>
		/// A downloaded desktop registration supplies a matching pair, including after a file replacement.
		/// </summary>
		[Test]
		public void RegistrationLoadsTheCurrentDesktopClient ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				var folder = root.CreateSubdirectory ("DoodleMail");
				var path = Path.Combine (folder.FullName, "gmail_secret.json");

				Assert.That (GoogleOAuth.LoadRegistration (null, null, root.FullName), Is.Null);
				File.WriteAllText (path, """{"installed":{"client_id":"custom","client_secret":"first","project_id":"example"}}""");
				Assert.That (GoogleOAuth.LoadRegistration (null, null, root.FullName), Is.EqualTo (("custom", "first")));

				File.WriteAllText (path, """{"installed":{"client_id":"custom","client_secret":"second"}}""");
				Assert.That (GoogleOAuth.LoadRegistration ("custom", null, root.FullName), Is.EqualTo (("custom", "second")));
				var error = Assert.Throws<InvalidOperationException> (() => GoogleOAuth.LoadRegistration ("other", null, root.FullName));

				Assert.That (error!.Message, Does.Contain ("DOODLEMAIL_GOOGLE_CLIENT_ID").And.Not.Contain ("second"));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// The environment secret works with either client ID even if the file cannot be parsed.
		/// </summary>
		[Test]
		public void EnvironmentSecretBypassesTheRegistrationFile ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				var folder = root.CreateSubdirectory ("DoodleMail");
				var path = Path.Combine (folder.FullName, "gmail_secret.json");

				File.WriteAllText (path, "not JSON");
				Assert.That (GoogleOAuth.LoadRegistration (ClientId, "override", root.FullName), Is.EqualTo ((ClientId, "override")));
				var registration = GoogleOAuth.LoadRegistration (null, "override", root.FullName);

				Assert.That (registration?.ClientId, Does.EndWith (".apps.googleusercontent.com"));
				Assert.That (registration?.ClientSecret, Is.EqualTo ("override"));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Diagnose an invalid registration without including file contents in the error.
		/// </summary>
		[TestCase ("""{"installed":{"client_secret":"private-value"}""")]
		[TestCase ("""{"web":{"client_id":"custom","client_secret":"private-value"}}""")]
		[TestCase ("""{"installed":{"client_secret":"private-value"}}""")]
		[TestCase ("""{"installed":{"client_id":"custom","client_secret":" "}}""")]
		[TestCase ("""{"installed":{"client_id":"custom","client_secret":123}}""")]
		public void InvalidRegistrationDoesNotExposeItsContents (string json)
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				var folder = root.CreateSubdirectory ("DoodleMail");
				var path = Path.Combine (folder.FullName, "gmail_secret.json");

				File.WriteAllText (path, json);
				var error = Assert.Throws<InvalidOperationException> (() => GoogleOAuth.LoadRegistration (null, null, root.FullName));

				Assert.That (error!.Message, Does.Contain ("gmail_secret.json"));
				Assert.That (error.ToString (), Does.Not.Contain ("private-value"));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// A refresh posts the stored refresh token and keeps it when Google does not rotate it.
		/// </summary>
		[Test]
		public async Task RefreshKeepsTheStoredRefreshToken ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect ((request, body) => {
				Assert.That (request.Method, Is.EqualTo (HttpMethod.Post));
				Assert.That (request.RequestUri!.AbsoluteUri, Is.EqualTo (GoogleOAuth.TokenEndpoint));
				Assert.That (Form (body), Is.EquivalentTo (new Dictionary<string, string> {
					["grant_type"] = "refresh_token", ["refresh_token"] = "saved", ["client_id"] = ClientId, ["client_secret"] = "secret"
				}));
				return Json ("""{"access_token":"fresh","expires_in":3599,"scope":"https://mail.google.com/ openid","token_type":"Bearer"}""");
			});

			var tokens = await GoogleOAuth.RefreshAsync (ClientId, "secret", "saved", default, http);

			Assert.That (tokens, Is.EqualTo (new GoogleTokens ("fresh", "saved", null, "https://mail.google.com/ openid", 3599)));
		}

		/// <summary>
		/// A replacement refresh token is used for the next renewal and survives an empty response field.
		/// </summary>
		[Test]
		public async Task RefreshRetainsTheLastUsableReplacement ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect ((_, _) => Json ("""{"access_token":"first","refresh_token":"replacement"}"""));
			transport.Expect ((_, body) => {
				Assert.That (Form (body)["refresh_token"], Is.EqualTo ("replacement"));
				return Json ("""{"access_token":"second","refresh_token":""}""");
			});

			var first = await GoogleOAuth.RefreshAsync (ClientId, "secret", "saved", default, http);
			var second = await GoogleOAuth.RefreshAsync (ClientId, "secret", first.RefreshToken!, default, http);

			Assert.That (second.RefreshToken, Is.EqualTo ("replacement"));
		}

		/// <summary>
		/// An OAuth error keeps its code so sign-in can fall back to the browser on a revoked grant.
		/// </summary>
		[Test]
		public void RefreshReportsTheOAuthErrorCode ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect ((_, _) => Json ("""{"error":"invalid_grant","error_description":"Token has been expired or revoked."}""", HttpStatusCode.BadRequest));

			var ex = Assert.ThrowsAsync<GoogleTokenException> (() => GoogleOAuth.RefreshAsync (ClientId, "secret", "saved", default, http));

			Assert.That (ex!.Error, Is.EqualTo ("invalid_grant"));
			Assert.That (ex.Message, Does.Contain ("Token has been expired or revoked."));
		}

		/// <summary>
		/// A non-JSON failure, such as a proxy error page, surfaces as an HTTP failure.
		/// </summary>
		[Test]
		public void RefreshReportsNonJsonFailuresAsHttpErrors ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect ((_, _) => new HttpResponseMessage (HttpStatusCode.BadGateway) { Content = new StringContent ("<html>Bad gateway</html>") });

			var ex = Assert.ThrowsAsync<HttpRequestException> (() => GoogleOAuth.RefreshAsync (ClientId, "secret", "saved", default, http));

			Assert.That (ex!.StatusCode, Is.EqualTo (HttpStatusCode.BadGateway));
		}

		/// <summary>
		/// Invalid success responses reach the account window as handled sign-in failures.
		/// </summary>
		[TestCase ("<html>Unavailable</html>")]
		[TestCase ("[]")]
		[TestCase ("{}")]
		public void RefreshReportsMalformedSuccess (string body)
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect ((_, _) => Json (body));

			Assert.ThrowsAsync<InvalidOperationException> (() => GoogleOAuth.RefreshAsync (ClientId, "secret", "saved", default, http));
		}

		/// <summary>
		/// A valid access token does not make an oversized response acceptable.
		/// </summary>
		[Test]
		public void RefreshRejectsOversizedResponses ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			transport.Expect ((_, _) => Json ("""{"access_token":"fresh"}""" + new string (' ', 256 * 1024)));

			Assert.That (async () => await GoogleOAuth.RefreshAsync (ClientId, "secret", "saved", default, http),
				Throws.InstanceOf<HttpRequestException> ());
		}

		/// <summary>
		/// The browser flow sends PKCE and offline-access parameters, accepts only the redirect with its state,
		/// and exchanges the code with the matching verifier and redirect URI.
		/// </summary>
		[Test]
		public async Task AuthorizeExchangesTheLoopbackCodeWithPkce ()
		{
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			using var browser = new HttpClient ();
			Dictionary<string, string>? request = null;
			Task<HttpResponseMessage>[] visits = [];

			transport.Expect ((_, body) => {
				var form = Form (body);

				Assert.That (form["grant_type"], Is.EqualTo ("authorization_code"));
				Assert.That (form["code"], Is.EqualTo ("the-code"));
				Assert.That (form["redirect_uri"], Is.EqualTo (request!["redirect_uri"]));
				Assert.That ((form["client_id"], form["client_secret"]), Is.EqualTo ((ClientId, "secret")));
				Assert.That (Base64Url.EncodeToString (SHA256.HashData (Encoding.ASCII.GetBytes (form["code_verifier"]))), Is.EqualTo (request["code_challenge"]));
				return Json ("""{"access_token":"access","refresh_token":"refresh","id_token":"id","expires_in":3599}""");
			});

			var tokens = await GoogleOAuth.AuthorizeAsync (ClientId, "secret", ["https://mail.google.com/", "openid", "email"], "ada@example.test", url => {
				var uri = new Uri (url);

				Assert.That (uri.GetLeftPart (UriPartial.Path), Is.EqualTo (GoogleOAuth.AuthorizationEndpoint));
				request = Form (uri.Query.TrimStart ('?'));

				var redirect = request["redirect_uri"];

				Assert.That (redirect, Does.Match (@"^http://127\.0\.0\.1:\d+/authorize/$"));
				Assert.That ((request["response_type"], request["client_id"], request["scope"]), Is.EqualTo (("code", ClientId, "https://mail.google.com/ openid email")));
				Assert.That ((request["code_challenge_method"], request["access_type"], request["prompt"], request["login_hint"]),
					Is.EqualTo (("S256", "offline", "consent", "ada@example.test")));

				// A stray request and a forged state must not complete sign-in; the real redirect does.
				visits = [
					browser.GetAsync (redirect.Replace ("/authorize/", "/favicon.ico")),
					browser.GetAsync (redirect + "?state=forged&code=evil"),
				];
				Task.WhenAll (visits).ContinueWith (_ => browser.GetAsync (redirect + "?state=" + Uri.EscapeDataString (request["state"]) + "&code=the-code"));
				return true;
			}, default, http);

			Assert.That (tokens, Is.EqualTo (new GoogleTokens ("access", "refresh", "id", null, 3599)));
			Assert.That ((await visits[0]).StatusCode, Is.EqualTo (HttpStatusCode.NotFound));
			Assert.That ((await visits[1]).StatusCode, Is.EqualTo (HttpStatusCode.NotFound));
			Assert.That (transport.Pending, Is.Zero);
		}

		/// <summary>
		/// A cancelled sign-in stops the loopback listener instead of waiting for a browser that never returns.
		/// </summary>
		[Test]
		public void AuthorizeStopsWhenCancelled ()
		{
			using var cancel = new CancellationTokenSource ();

			Assert.That (async () => await GoogleOAuth.AuthorizeAsync (ClientId, "secret", ["openid"], "ada@example.test", _ => {
				cancel.CancelAfter (100);
				return true;
			}, cancel.Token), Throws.InstanceOf<OperationCanceledException> ());
		}

		/// <summary>
		/// Cancellation before or during browser launch must not start waiting on a stopped listener.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public void AuthorizeHonorsCancellationBeforeTheCallback (bool alreadyCanceled)
		{
			using var cancel = new CancellationTokenSource ();
			bool opened = false;

			if (alreadyCanceled)
				cancel.Cancel ();

			Assert.That (async () => await GoogleOAuth.AuthorizeAsync (ClientId, "secret", ["openid"], "ada@example.test", _ => {
				opened = true;
				cancel.Cancel ();
				return true;
			}, cancel.Token), Throws.InstanceOf<OperationCanceledException> ());
			Assert.That (opened, Is.EqualTo (!alreadyCanceled));
		}

		/// <summary>
		/// A denied consent screen reports Google's error code.
		/// </summary>
		[Test]
		public void AuthorizeReportsDeniedConsent ()
		{
			using var browser = new HttpClient ();

			var ex = Assert.ThrowsAsync<GoogleTokenException> (() => GoogleOAuth.AuthorizeAsync (ClientId, "secret", ["openid"], "ada@example.test", url => {
				var request = Form (new Uri (url).Query.TrimStart ('?'));

				_ = browser.GetAsync (request["redirect_uri"] + "?state=" + Uri.EscapeDataString (request["state"]) + "&error=access_denied");
				return true;
			}, default));

			Assert.That (ex!.Error, Is.EqualTo ("access_denied"));
		}

		/// <summary>
		/// A browser that cannot be opened fails immediately.
		/// </summary>
		[Test]
		public void AuthorizeFailsWithoutABrowser ()
		{
			Assert.ThrowsAsync<InvalidOperationException> (() => GoogleOAuth.AuthorizeAsync (ClientId, "secret", ["openid"], "ada@example.test", _ => false, default));
		}

		/// <summary>
		/// A token signed with Google's published key yields its email claims.
		/// </summary>
		[Test]
		public async Task VerifyAcceptsAGoogleSignedToken ()
		{
			using var key = RSA.Create (2048);
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var now = DateTimeOffset.UtcNow;

			transport.Expect ((request, _) => {
				Assert.That (request.RequestUri!.AbsoluteUri, Is.EqualTo (GoogleOAuth.KeysEndpoint));
				return Json (Keys (key, "k1"));
			});

			var identity = await GoogleOAuth.VerifyIdTokenAsync (Sign (key, "k1", Claims (now)), ClientId, default, http, now);

			Assert.That (identity, Is.EqualTo (new GoogleIdentity ("ada@example.test", true)));
		}

		/// <summary>
		/// The signing-key endpoint has the same JSON and size constraints as the token endpoint.
		/// </summary>
		[Test]
		public void VerifyRejectsMalformedAndOversizedKeyResponses ()
		{
			using var key = RSA.Create (2048);
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var token = Sign (key, "k1", Claims (DateTimeOffset.UtcNow));

			transport.Expect ((_, _) => Json ("<html>Unavailable</html>"));
			transport.Expect ((_, _) => Json (Keys (key, "k1") + new string (' ', 256 * 1024)));

			Assert.ThrowsAsync<InvalidOperationException> (() => GoogleOAuth.VerifyIdTokenAsync (token, ClientId, default, http));
			Assert.That (async () => await GoogleOAuth.VerifyIdTokenAsync (token, ClientId, default, http),
				Throws.InstanceOf<HttpRequestException> ());
		}

		/// <summary>
		/// Tokens with a foreign signature, issuer, audience, expired lifetime or unknown key are rejected.
		/// </summary>
		[TestCase ("foreign-key")]
		[TestCase ("unknown-kid")]
		[TestCase ("issuer")]
		[TestCase ("audience")]
		[TestCase ("expired")]
		[TestCase ("future")]
		[TestCase ("algorithm")]
		[TestCase ("tampered")]
		public void VerifyRejectsUntrustedTokens (string defect)
		{
			using var key = RSA.Create (2048);
			using var other = RSA.Create (2048);
			var transport = new Transport ();
			using var http = new HttpClient (transport);
			var now = DateTimeOffset.UtcNow;
			var claims = Claims (now);

			transport.Expect ((_, _) => Json (Keys (key, "k1")));

			switch (defect) {
			case "issuer": claims["iss"] = "https://accounts.example.test"; break;
			case "audience": claims["aud"] = "other.apps.googleusercontent.com"; break;
			case "expired": claims["exp"] = now.AddMinutes (-10).ToUnixTimeSeconds (); break;
			case "future": claims["iat"] = now.AddMinutes (10).ToUnixTimeSeconds (); break;
			}

			var token = defect switch {
				"foreign-key" => Sign (other, "k1", claims),
				"unknown-kid" => Sign (key, "k2", claims),
				"algorithm" => Sign (key, "k1", claims, "HS256"),
				_ => Sign (key, "k1", claims)
			};

			if (defect == "tampered") {
				var parts = token.Split ('.');
				claims["email"] = "mallory@example.test";
				token = parts[0] + "." + Encode (claims) + "." + parts[2];
			}

			Assert.ThrowsAsync<InvalidOperationException> (() => GoogleOAuth.VerifyIdTokenAsync (token, ClientId, default, http, now));
		}
	}
}
