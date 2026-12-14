// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using DoodleMail.Storage;
using Google.Apis.Auth;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Microsoft.Identity.Client;

namespace DoodleMail.Desktop {
	internal static partial class AccountSignIn
	{
		/// <summary>
		/// Acquires a contacts token for the specified mailbox, independently of mail sign-in.
		/// </summary>
		/// <remarks>
		/// Only an explicit settings action passes a null credential and opens a browser.
		/// Background refresh uses the caller's saved contacts grant and never broadens its scopes.
		/// </remarks>
		/// <param name="account">Microsoft or Google mailbox whose login must match the authorized identity.</param>
		/// <param name="directory">Whether to request directory photo access in addition to contacts.</param>
		/// <param name="credential">The protected grant for this feature and mailbox, or null for interactive consent.</param>
		/// <param name="cancellationToken">Cancels authorization or token renewal.</param>
		/// <returns>The access token, its expiration, and the protected credential to save for the next renewal.</returns>
		/// <exception cref="NotSupportedException">
		/// The mailbox provider does not support contact photo authorization.
		/// </exception>
		internal static async Task<(string Token, DateTimeOffset Expires, byte[] Credential)> PhotoAccessAsync (
			MailAccount account, bool directory, byte[]? credential, CancellationToken cancellationToken)
		{
			var entropy = account.Id.ToByteArray ();
			byte[]? cache = credential == null ? null : CredentialProtection.Unprotect (credential, entropy);
			byte[]? next = null;

			try {
				string access;
				DateTimeOffset expires;

				if (account.Provider == MailHost.Microsoft365) {
					var app = PublicClientApplicationBuilder.Create (Setting ("MICROSOFT_CLIENT_ID"))
						.WithAuthority (AzureCloudInstance.AzurePublic, RegistrationSetting ("MICROSOFT_TENANT") ?? "common")
						.WithRedirectUri ("http://localhost").Build ();
					string[] scopes = directory ? ["https://graph.microsoft.com/Contacts.Read", "https://graph.microsoft.com/ProfilePhoto.Read.All"] :
						["https://graph.microsoft.com/Contacts.Read"];
					app.UserTokenCache.SetBeforeAccess (args => args.TokenCache.DeserializeMsalV3 (cache));
					app.UserTokenCache.SetAfterAccess (args => {
						if (args.HasStateChanged)
							next = args.TokenCache.SerializeMsalV3 ();
					});

					var result = credential == null ?
						await app.AcquireTokenInteractive (scopes).WithLoginHint (account.Login).WithUseEmbeddedWebView (false)
							.WithSystemWebViewOptions (new SystemWebViewOptions { OpenBrowserAsync = OpenSystemBrowserAsync }).ExecuteAsync (cancellationToken) :
						await app.AcquireTokenSilent (scopes, account.Login).ExecuteAsync (cancellationToken);

					if (!StringComparer.OrdinalIgnoreCase.Equals (result.Account.Username, account.Login))
						throw new InvalidOperationException ("Choose the Microsoft identity belonging to this mailbox.");

					access = result.AccessToken;
					expires = result.ExpiresOn;
				} else if (account.Provider == MailHost.Gmail) {
					const string contacts = "https://www.googleapis.com/auth/contacts.readonly";
					const string workspace = "https://www.googleapis.com/auth/directory.readonly";
					var clientId = Setting ("GOOGLE_CLIENT_ID");
					using var flow = new GoogleAuthorizationCodeFlow (new GoogleAuthorizationCodeFlow.Initializer {
						ClientSecrets = new ClientSecrets { ClientId = clientId, ClientSecret = Setting ("GOOGLE_CLIENT_SECRET") },
						Scopes = directory ? [contacts, workspace, "openid", "email"] : [contacts, "openid", "email"],
						Prompt = "consent", LoginHint = account.Login, DataStore = new GoogleSession ()
					});
					UserCredential user;

					if (cache == null) {
						user = await new AuthorizationCodeInstalledApp (flow, new BrowserCodeReceiver ()).AuthorizeAsync (account.Login, cancellationToken);
						var identity = await GoogleJsonWebSignature.ValidateAsync (user.Token.IdToken,
							new GoogleJsonWebSignature.ValidationSettings { Audience = [clientId] });

						if (!identity.EmailVerified || !StringComparer.OrdinalIgnoreCase.Equals (identity.Email, account.Login))
							throw new InvalidOperationException ("Choose the Google identity belonging to this mailbox.");

						var granted = user.Token.Scope?.Split (' ') ?? [];
						if (!granted.Contains (contacts) || directory && !granted.Contains (workspace))
							throw new InvalidOperationException ("Google did not grant the requested contact permissions.");
					} else {
						user = new UserCredential (flow, account.Login, new TokenResponse { RefreshToken = Encoding.UTF8.GetString (cache) });
						await user.RefreshTokenAsync (cancellationToken);
					}

					if (user.Token.RefreshToken != null)
						next = Encoding.UTF8.GetBytes (user.Token.RefreshToken);
					access = user.Token.AccessToken;
					expires = DateTimeOffset.UtcNow.AddSeconds (user.Token.ExpiresInSeconds ?? 0);
				} else {
					throw new NotSupportedException ("Contacts access requires a Microsoft or Google OAuth mailbox.");
				}

				cancellationToken.ThrowIfCancellationRequested ();

				return (access, expires, next != null ? CredentialProtection.Protect (next, entropy) :
					credential ?? throw new InvalidOperationException ("The provider did not grant offline access to contacts."));
			} finally {
				if (cache != null)
					CryptographicOperations.ZeroMemory (cache);
				if (next != null)
					CryptographicOperations.ZeroMemory (next);
			}
		}
	}
}
