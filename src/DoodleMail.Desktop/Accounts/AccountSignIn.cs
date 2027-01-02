// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Identity.Client;
using MimeKit;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Owns an authenticated IMAP client between serialized reader operations.
	/// </summary>
	/// <remarks>
	/// Each owner serves one serialized lane (folder work or foreground reads during a query).
	/// Callers borrow the client rather than disposing it.
	/// </remarks>
	internal sealed class ReaderConnection : IDisposable
	{
		ImapClient? client;
		Guid owner;

		/// <summary>
		/// Looks up the live reader session for an account.
		/// </summary>
		/// <remarks>
		/// This lookup checks the retained client's state without contacting the IMAP server or reconnecting.
		/// The returned client is borrowed; callers must not dispose it or use it concurrently with other reader operations.
		/// </remarks>
		/// <param name="account">The requested account identifier.</param>
		/// <returns>The retained client, or null if the account differs or the client is no longer connected and authenticated.</returns>
		public ImapClient? For (Guid account)
		{
			return account == owner && client is { IsConnected: true, IsAuthenticated: true } ? client : null;
		}

		/// <summary>
		/// Disposes the previous session and takes ownership of its replacement.
		/// </summary>
		/// <remarks>
		/// Pass a replacement client, not the already retained instance. Subsequent reads borrow it from this owner.
		/// </remarks>
		/// <param name="account">The account that authenticated the client.</param>
		/// <param name="authenticated">The connected, authenticated IMAP client to retain.</param>
		public void Keep (Guid account, ImapClient authenticated)
		{
			Dispose ();
			owner = account;
			client = authenticated;
			ActionTiming.TrackConnection (authenticated, "reader.retained");
		}

		/// <summary>
		/// Disposes and forgets the retained client, if any.
		/// </summary>
		/// <remarks>
		/// A subsequent lookup cannot reuse this session; a new connection can still be retained.
		/// </remarks>
		public void Dispose ()
		{
			client?.Dispose ();
			client = null;
		}
	}

	/// <summary>
	/// Authenticates mail accounts and coordinates incoming mail, submission, and filing.
	/// </summary>
	/// <remarks>
	/// Provider tokens or passwords are protected for the current user before being saved (DPAPI on Windows, a keyring-backed key elsewhere).
	/// Browser sign-in opens the system browser and receives the authorization response on a loopback (<c>http://localhost</c>) redirect.
	/// </remarks>
	internal static partial class AccountSignIn
	{
		const string DefaultMicrosoftClientId = "bdf68de0-bedd-4122-8893-28157a0b9a60";
		const string ExchangeScope = "https://outlook.office.com/IMAP.AccessAsUser.All";
		const string SubmissionScope = "https://outlook.office.com/SMTP.Send";
		const string GoogleMailScope = "https://mail.google.com/";
		const string GoogleContactsScope = "https://www.googleapis.com/auth/contacts";
		const string GoogleDirectoryScope = "https://www.googleapis.com/auth/directory.readonly";
		const string GraphContactsScope = "https://graph.microsoft.com/Contacts.ReadWrite";
		const string GraphSettingsScope = "https://graph.microsoft.com/MailboxSettings.ReadWrite";
		const string GraphProfileScope = "https://graph.microsoft.com/User.Read";
		static readonly string[] GraphPhotoScopes = [GraphContactsScope, "https://graph.microsoft.com/ProfilePhoto.Read.All"];
		static readonly string[] GraphSignInScopes = [.. GraphPhotoScopes, GraphProfileScope];
		static readonly string[] GraphCategoryScopes = [GraphContactsScope, GraphSettingsScope];

		/// <summary>
		/// Signals a failed IMAP greeting on port 993 when implicit TLS was not selected.
		/// </summary>
		/// <remarks>
		/// A missing IMAP greeting on port 993 can indicate that the client is waiting for plaintext while the server is waiting for a TLS handshake. This diagnostic does not establish that the password was rejected.
		/// </remarks>
		internal sealed class ImapSecurityMismatchException : InvalidOperationException
		{
			/// <summary>
			/// Describes the suspected security mismatch without losing the connection failure.
			/// </summary>
			/// <remarks>
			/// The inner exception preserves the original transport diagnostic for troubleshooting.
			/// </remarks>
			/// <param name="message">The diagnostic and suggested setting.</param>
			/// <param name="cause">The exception raised during connection.</param>
			public ImapSecurityMismatchException (string message, Exception cause) : base (message, cause)
			{
			}
		}

		static bool IsGreetingFailure (Exception error)
		{
			for (Exception? ex = error; ex != null; ex = ex.InnerException) {
				if (ex is SocketException socket)
					return socket.SocketErrorCode is SocketError.ConnectionReset or SocketError.TimedOut or SocketError.ConnectionAborted;
			}

			return error is ProtocolException or TimeoutException ||
				error is IOException && !error.Message.StartsWith ("Failed to resolve host:", StringComparison.Ordinal);
		}

		static string? RegistrationSetting (string suffix)
		{
			var value = Environment.GetEnvironmentVariable ("DOODLEMAIL_" + suffix);

			if (!string.IsNullOrWhiteSpace (value))
				return value;

			return suffix == "MICROSOFT_CLIENT_ID" ? DefaultMicrosoftClientId : null;
		}

		static (string ClientId, string ClientSecret)? GoogleRegistration ()
		{
			return GoogleOAuth.LoadRegistration (RegistrationSetting ("GOOGLE_CLIENT_ID"), RegistrationSetting ("GOOGLE_CLIENT_SECRET"),
				Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData));
		}

		/// <summary>
		/// Checks whether this process has the desktop registration needed to start the provider's browser sign-in.
		/// </summary>
		/// <param name="provider">The incoming mail provider selected during setup.</param>
		/// <returns>True for Microsoft with a client ID or Google with both a client ID and secret; otherwise false.</returns>
		/// <exception cref="InvalidOperationException">
		/// The Google desktop registration file is unreadable, invalid or for a different client.
		/// </exception>
		internal static bool HasRegistration (MailHost provider)
		{
			return provider switch {
				MailHost.Microsoft365 => RegistrationSetting ("MICROSOFT_CLIENT_ID") != null,
				MailHost.Gmail => GoogleRegistration ().HasValue,
				_ => false
			};
		}

		static string Setting (string suffix)
		{
			return RegistrationSetting (suffix) is { Length: > 0 } value
				? value : throw new InvalidOperationException ($"Set DOODLEMAIL_{suffix} for Doodle Mail's desktop app registration, then restart Doodle Mail.");
		}

		static Task OpenSystemBrowserAsync (Uri url)
		{
			if (!DesktopLauncher.Open (url.AbsoluteUri))
				throw new InvalidOperationException ("Could not open a web browser for Microsoft sign-in.");

			return Task.CompletedTask;
		}

		/// <summary>
		/// Indicates whether provider photo lookup can use an organization directory for this mailbox.
		/// </summary>
		/// <remarks>
		/// The provider and login indicate eligibility, not whether the user has granted directory access.
		/// </remarks>
		/// <param name="account">The mailbox whose provider and login determine the requested scopes.</param>
		/// <returns>True for Microsoft 365 or a Google login outside the gmail.com and googlemail.com domains.</returns>
		internal static bool CanRequestDirectoryPhotos (MailAccount account)
		{
			return account.Provider == MailHost.Microsoft365 || (account.Provider == MailHost.Gmail &&
				!account.Login.EndsWith ("@gmail.com", StringComparison.OrdinalIgnoreCase) &&
				!account.Login.EndsWith ("@googlemail.com", StringComparison.OrdinalIgnoreCase));
		}

		/// <summary>
		/// Acquires an access token for a mailbox or contact operation.
		/// </summary>
		/// <remarks>
		/// The requested service determines the token scopes. The caller must protect any reusable credential
		/// it saves and clear the unprotected bytes after use.
		/// </remarks>
		/// <param name="account">The mailbox to authenticate.</param>
		/// <param name="saved">The unprotected provider credential, or <see langword="null"/> for a new sign-in.</param>
		/// <param name="interactive">True to allow a browser prompt when silent authorization fails.</param>
		/// <param name="submission">True for outgoing mail rather than incoming mail.</param>
		/// <param name="cancellationToken">The token that cancels the operation.</param>
		/// <param name="contacts">True to request contact access instead of mail access.</param>
		/// <param name="directory">True to request directory photo access.</param>
		/// <param name="categories">True to include Outlook mailbox settings access for categories.</param>
		/// <param name="mailSettings">True to read sending identities using Gmail mail access or Microsoft Graph profile access.</param>
		/// <param name="forceRefresh">True to bypass a Microsoft access token rejected by IMAP.</param>
		/// <returns>The login, access token, reusable credential, expiration and whether MSAL reused a cached access token.</returns>
		static async Task<(string Login, string Token, byte[] Cache, DateTimeOffset Expires, bool FromCache)> AcquireOAuthAsync (MailAccount account, byte[]? saved,
			bool interactive, bool submission, CancellationToken cancellationToken, bool contacts = false, bool directory = false, bool categories = false,
			bool mailSettings = false, bool forceRefresh = false)
		{
			string login = account.Login;
			byte[]? next = null;

			try {
				switch (account.Provider) {
				case MailHost.Gmail:
					var (clientId, clientSecret) = GoogleRegistration () ?? throw new InvalidOperationException (GoogleOAuth.MissingRegistration);
					bool requestDirectory = CanRequestDirectoryPhotos (account);
					GoogleTokens? tokens = null;

					if (saved != null) {
						try {
							tokens = await GoogleOAuth.RefreshAsync (clientId, clientSecret, Encoding.UTF8.GetString (saved), cancellationToken);

							// Refreshing aliases only needs mail access. Google may omit an unchanged scope.
							if (interactive && (!mailSettings || !string.IsNullOrEmpty (tokens.Scope))) {
								var granted = tokens.Scope?.Split (' ') ?? [];
								bool missingContacts = !granted.Contains (GoogleContactsScope) || (requestDirectory && !granted.Contains (GoogleDirectoryScope));

								if (!granted.Contains (GoogleMailScope) || (!mailSettings && missingContacts))
									tokens = null;
							}
						} catch (GoogleTokenException ex) when (interactive && ex.Error is "invalid_grant" or "invalid_scope") {
							tokens = null;
						} catch (GoogleTokenException ex) when (ex.Error == "invalid_grant") {
							throw new InvalidOperationException ("Google no longer accepts this account's saved sign-in. Choose Reconnect... to sign in again.", ex);
						}
					}

					if (tokens == null) {
						if (!interactive)
							throw new InvalidOperationException ("Reconnect this account to renew browser sign-in.");

						tokens = await GoogleOAuth.AuthorizeAsync (clientId, clientSecret,
							requestDirectory ? [GoogleMailScope, GoogleContactsScope, GoogleDirectoryScope, "openid", "email"] : [GoogleMailScope, GoogleContactsScope, "openid", "email"],
							login, DesktopLauncher.Open, cancellationToken);

						if (string.IsNullOrEmpty (tokens.IdToken))
							throw new InvalidOperationException ("Google sign-in returned no ID token. Reconnect and complete browser sign-in for this mailbox.");

						var identity = await GoogleOAuth.VerifyIdTokenAsync (tokens.IdToken, clientId, cancellationToken);

						if (!identity.EmailVerified || !StringComparer.OrdinalIgnoreCase.Equals (identity.Email, login))
							throw new InvalidOperationException ("Choose the Google identity belonging to this mailbox.");
					}

					// Google may omit scope when it granted the requested scopes. IMAP/SMTP
					// still verifies mail access; optional People permissions are checked below.
					if (!contacts && tokens.Scope is { Length: > 0 } mailScopes && !mailScopes.Split (' ').Contains (GoogleMailScope))
						throw new InvalidOperationException ("Sign in again and allow Doodle Mail to access Gmail.");

					if (contacts && tokens.Scope is { Length: > 0 } authorized && !authorized.Split (' ').Contains (GoogleContactsScope))
						throw new InvalidOperationException ("Reconnect this Gmail account to grant contacts access.");

					if (directory && tokens.Scope is { Length: > 0 } photoScopes && !photoScopes.Split (' ').Contains (GoogleDirectoryScope))
						throw new InvalidOperationException ("Reconnect this Gmail account to grant directory photo access.");

					return (login, tokens.AccessToken, Encoding.UTF8.GetBytes (tokens.RefreshToken ??
						throw new InvalidOperationException ("Google did not grant offline access. Revoke the old Doodle Mail grant and sign in again.")),
						DateTimeOffset.UtcNow.AddSeconds (tokens.ExpiresInSeconds ?? 0), false);
				case MailHost.Microsoft365:
					var app = PublicClientApplicationBuilder.Create (Setting ("MICROSOFT_CLIENT_ID"))
						.WithAuthority (AzureCloudInstance.AzurePublic, RegistrationSetting ("MICROSOFT_TENANT") ?? "common")
						.WithRedirectUri ("http://localhost").Build ();
					next = saved;

					app.UserTokenCache.SetBeforeAccess (args => args.TokenCache.DeserializeMsalV3 (next));
					app.UserTokenCache.SetAfterAccess (args => {
						if (args.HasStateChanged)
							next = args.TokenCache.SerializeMsalV3 ();
					});

					bool exchangeSignIn = interactive && !contacts && !mailSettings;
					string[] scopes = mailSettings ? [GraphProfileScope] : categories ? GraphCategoryScopes :
						directory ? GraphPhotoScopes : contacts ? [GraphContactsScope] :
						exchangeSignIn ? [ExchangeScope, SubmissionScope] : [submission ? SubmissionScope : ExchangeScope];
					AuthenticationResult result;

					try {
						if (exchangeSignIn)
							await app.AcquireTokenSilent (GraphSignInScopes, login).ExecuteAsync (cancellationToken);

						result = await app.AcquireTokenSilent (scopes, login).WithForceRefresh (forceRefresh).ExecuteAsync (cancellationToken);
					} catch (MsalUiRequiredException) when (interactive) {
						var request = app.AcquireTokenInteractive (scopes).WithLoginHint (login).WithUseEmbeddedWebView (false);

						// Only mailbox sign-in needs consent for a second token audience.
						if (exchangeSignIn)
							request.WithExtraScopesToConsent (GraphSignInScopes);

						result = await request
							.WithSystemWebViewOptions (new SystemWebViewOptions { OpenBrowserAsync = OpenSystemBrowserAsync }).ExecuteAsync (cancellationToken);
					}

					if (saved != null && !StringComparer.OrdinalIgnoreCase.Equals (login, result.Account.Username))
						throw new InvalidOperationException ("Choose the identity belonging to this saved account.");

					return (result.Account.Username, result.AccessToken, next ?? throw new InvalidOperationException ("Microsoft did not return a reusable token cache."),
						result.ExpiresOn, result.AuthenticationResultMetadata.TokenSource == TokenSource.Cache);
				default:
					throw new NotSupportedException ("Unknown OAuth provider.");
				}
			} catch {
				if (next != null && next != saved)
					CryptographicOperations.ZeroMemory (next);
				throw;
			}
		}

		static void SaveRenewedCredential (AccountBook book, Guid id, byte[] previous, byte[] saved, byte[] renewed)
		{
			if (!renewed.AsSpan ().SequenceEqual (saved))
				book.UpdateOAuthCredential (id, previous, CredentialProtection.Protect (renewed, id.ToByteArray ()));
		}

		/// <summary>
		/// Silently acquires a contacts token from the mailbox credential without opening a browser.
		/// </summary>
		/// <param name="book">The caller's account book in which refreshed credentials may be saved.</param>
		/// <param name="account">The mailbox whose personal contacts are being accessed.</param>
		/// <param name="cancellationToken">Cancels token acquisition.</param>
		/// <returns>The provider's access token for contacts, without requesting directory photos.</returns>
		/// <exception cref="InvalidOperationException">
		/// The provider requires consent that cannot be obtained silently.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Token acquisition was canceled.
		/// </exception>
		internal static async Task<string> GetContactTokenAsync (AccountBook book, MailAccount account, CancellationToken cancellationToken)
		{
			return (await GetPeopleAccessAsync (book, account, false, cancellationToken).ConfigureAwait (false)).Token;
		}

		/// <summary>
		/// Silently acquires contacts access from the saved mailbox credential.
		/// </summary>
		/// <remarks>
		/// The caller may also request directory photos. Missing consent is reported without opening a
		/// browser.
		/// </remarks>
		/// <param name="book">The account book that stores the mailbox credentials.</param>
		/// <param name="account">The mailbox whose contacts are being accessed.</param>
		/// <param name="directory">True to request directory photo access.</param>
		/// <param name="cancellationToken">The token that cancels the operation.</param>
		/// <returns>The access token and its expiration time.</returns>
		/// <exception cref="InvalidOperationException">
		/// The requested contact or directory permissions require additional consent.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Authorization was canceled. An already renewed credential remains saved.
		/// </exception>
		internal static Task<(string Token, DateTimeOffset Expires)> GetPeopleAccessAsync (AccountBook book, MailAccount account, bool directory, CancellationToken cancellationToken)
		{
			return AcquireServiceAccessAsync (book, account, directory, false, false, cancellationToken);
		}

		/// <summary>
		/// Acquires a token for Outlook master categories.
		/// </summary>
		/// <remarks>
		/// Only an explicit category command may open the consent page. Background refresh must use silent
		/// authorization.
		/// </remarks>
		/// <param name="book">The account book that stores the mailbox credentials.</param>
		/// <param name="account">The mailbox whose Outlook categories are being accessed.</param>
		/// <param name="interactive">True to allow a browser prompt when silent authorization fails.</param>
		/// <param name="cancellationToken">The token that cancels the operation.</param>
		/// <returns>The access token for the Outlook category operation.</returns>
		/// <exception cref="InvalidOperationException">
		/// Microsoft requires additional consent for access to Outlook categories.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Category authorization was canceled.
		/// </exception>
		internal static async Task<string> GetCategoryTokenAsync (AccountBook book, MailAccount account, bool interactive, CancellationToken cancellationToken)
		{
			return (await AcquireServiceAccessAsync (book, account, false, true, interactive, cancellationToken).ConfigureAwait (false)).Token;
		}

		/// <summary>
		/// Refreshes the locally cached From addresses for a Gmail or Microsoft 365 account.
		/// </summary>
		/// <remarks>
		/// The saved mail credential is renewed independently of the identity snapshot. A failed
		/// or canceled request leaves the previous set of sending identities available offline.
		/// </remarks>
		/// <param name="book">The account book containing the profile and protected credential.</param>
		/// <param name="account">The account whose aliases should be refreshed.</param>
		/// <param name="interactive">True for a user-requested refresh that may open browser sign-in; false for background refresh.</param>
		/// <param name="cancellationToken">Cancels authorization or retrieval before saving the snapshot.</param>
		internal static async Task RefreshSendingIdentitiesAsync (AccountBook book, MailAccount account, bool interactive, CancellationToken cancellationToken)
		{
			if (account.Provider is not (MailHost.Gmail or MailHost.Microsoft365))
				throw new NotSupportedException ("This account does not support automatic sending identity discovery.");

			var access = await AcquireServiceAccessAsync (book, account, false, false, interactive, cancellationToken, contacts: false).ConfigureAwait (false);
			var identities = account.Provider == MailHost.Gmail
				? await GoogleOAuth.GetSendingIdentitiesAsync (account, access.Token, cancellationToken).ConfigureAwait (false)
				: await ProviderContactsApi.GetGraphSendingIdentitiesAsync (account, access.Token, cancellationToken).ConfigureAwait (false);

			cancellationToken.ThrowIfCancellationRequested ();
			book.ReplaceSendingIdentities (account, identities);
		}

		/// <summary>
		/// Obtains access to the requested provider service and updates the saved credential if needed.
		/// </summary>
		/// <remarks>
		/// The refreshed credential replaces the one read at the start of the operation. The temporary
		/// unprotected credential buffers are cleared even if authorization is canceled.
		/// </remarks>
		/// <param name="book">The account book that stores the mailbox credentials.</param>
		/// <param name="account">The mailbox whose provider service is being accessed.</param>
		/// <param name="directory">True to request directory photo access.</param>
		/// <param name="categories">True to request access to Outlook master categories.</param>
		/// <param name="interactive">True to allow a browser prompt when silent authorization fails.</param>
		/// <param name="cancellationToken">The token that cancels the operation.</param>
		/// <param name="contacts">True for contacts, or false for mail settings.</param>
		/// <returns>The access token and its expiration time.</returns>
		/// <exception cref="InvalidOperationException">
		/// Microsoft requires additional consent and the token could not be acquired silently.
		/// </exception>
		static async Task<(string Token, DateTimeOffset Expires)> AcquireServiceAccessAsync (AccountBook book, MailAccount account,
			bool directory, bool categories, bool interactive, CancellationToken cancellationToken, bool contacts = true)
		{
			var previous = book.ReadCredential (account.Id);
			var saved = CredentialProtection.Unprotect (previous, account.Id.ToByteArray ());
			byte[]? next = null;

			try {
				var result = await AcquireOAuthAsync (account, saved, interactive, false, cancellationToken, contacts: contacts,
					directory: directory, categories: categories, mailSettings: !contacts).ConfigureAwait (false);

				next = result.Cache;
				SaveRenewedCredential (book, account.Id, previous, saved, next);
				cancellationToken.ThrowIfCancellationRequested ();

				return (result.Token, result.Expires);
			} catch (MsalUiRequiredException ex) {
				if (!contacts)
					throw new InvalidOperationException ("Choose Refresh under Sending identities to grant Microsoft profile access.", ex);

				throw new InvalidOperationException (categories ? "Choose Add category > Sync Outlook categories to grant access." : "Reconnect this account to grant contacts access.", ex);
			} finally {
				CryptographicOperations.ZeroMemory (saved);

				if (next != null)
					CryptographicOperations.ZeroMemory (next);
			}
		}

		/// <summary>
		/// Signs in, performs the requested incoming-mail operation, and saves the resulting account settings.
		/// </summary>
		/// <remarks>
		/// For IMAP, a status request takes precedence over a body download, and both bypass summary paging.
		/// An interactive replica reconnect leaves selection and inventory to the folder queue.
		/// Silent OAuth reconnects save a replacement credential before starting IMAP work, even if that
		/// work later fails or is canceled. Saving unread counts must not undo a concurrent renewal.
		/// For POP3 the message count comes from the maildrop, independently of whether messages are downloaded.
		/// </remarks>
		/// <param name="book">The account and protected credential store.</param>
		/// <param name="account">The account settings to authenticate.</param>
		/// <param name="password">The incoming password for a new password-based account.</param>
		/// <param name="existing">Whether to load the saved incoming credential.</param>
		/// <param name="chooseFolders">Optional callback to confirm IMAP filing folders; returning null cancels the operation.</param>
		/// <param name="downloadTo">Optional POP3 retrieval that tracks committed messages even on interruption.</param>
		/// <param name="cancellationToken">Cancellation token for sign-in and mail operations.</param>
		/// <param name="interactive">Whether browser-based authorization may prompt the user.</param>
		/// <param name="folderName">Full IMAP folder name for paging or body download.</param>
		/// <param name="before">Optional UID anchor for an older page.</param>
		/// <param name="downloadMessage">Optional offline membership key of a message body to download.</param>
		/// <param name="connection">Optional owner to retain the authenticated IMAP client after success.</param>
		/// <param name="statusFolders">Optional IMAP folder names for an unread-status-only operation.</param>
		/// <param name="smtpPassword">Optional separate submission password to protect and save.</param>
		/// <param name="progress">Optional body transfer progress receiver.</param>
		/// <param name="checkInbox">Optional notification check using the authenticated incoming client before disconnect.</param>
		/// <returns>The saved settings, folder or maildrop count (zero for status or body requests), and IMAP summary page if requested.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested or folder selection was declined.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The incoming provider is not recognized.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// Required credentials or provider settings are unavailable or incompatible.
		/// </exception>
		/// <exception cref="ImapSecurityMismatchException">
		/// The greeting failed on port 993 without implicit TLS.
		/// </exception>
		public static async Task<(MailAccount Account, int Messages, InboxRow[]? Page)> ConnectAsync (AccountBook book, MailAccount account,
			string? password, bool existing, Func<MailAccount, FolderChoices, Task<MailAccount?>>? chooseFolders, PopDownload? downloadTo, CancellationToken cancellationToken,
			bool interactive = true, string folderName = "INBOX", UniqueId? before = null, Guid? downloadMessage = null,
			ReaderConnection? connection = null, string[]? statusFolders = null, string? smtpPassword = null, MessageReadProgress? progress = null,
			Func<MailService, Task>? checkInbox = null)
		{
			var previous = existing ? book.ReadCredential (account.Id) : null;
			var saved = previous != null ? CredentialProtection.Unprotect (previous, account.Id.ToByteArray ()) : null;
			MailService? client = null;
			string login = account.Login;
			byte[]? next = null;

			try {
				string host = IncomingHost (account);
				bool generic = account.Provider is MailHost.Other or MailHost.Pop3;
				var port = existing || generic ? account.Port : 993;

				bool replica = interactive && !before.HasValue && !downloadMessage.HasValue && statusFolders == null &&
					ReplicaAccount.IsSelected (account, ReplicaAccount.SelectedId);

				client = account.Provider == MailHost.Pop3 ? new Pop3Client () : replica ? new ReplicaImapClient () : ImapDiagnostics.CreateClient ();

				if (!interactive && !generic && previous != null && saved != null) {
					login = await ConnectSavedOAuthAsync (book, account, client, previous, saved, cancellationToken);
				} else {
					string? accessToken = null;

					if (account.Provider is MailHost.Gmail or MailHost.Microsoft365)
						(login, accessToken, next, _, _) = await AcquireOAuthAsync (account, saved, interactive, false, cancellationToken);
					else if (generic)
						next = saved ?? Encoding.UTF8.GetBytes (password ?? throw new InvalidOperationException ("Enter the IMAP password."));
					else
						throw new NotSupportedException ("Unknown mail provider.");

					await ConnectIncomingAsync (client, account, host, port, login, next, accessToken, cancellationToken);
				}

				Dictionary<string, int>? unread = null;
				FolderChoices? folders = null;
				InboxRow[]? page = null;
				int count;

				if (client is ImapClient monitor && statusFolders != null) {
					unread = await ImapInbox.VisibleUnreadAsync (monitor, statusFolders, cancellationToken);
					count = 0;
				} else if (client is ImapClient reader && downloadMessage.HasValue) {
					await ImapInbox.DownloadAsync (account, reader, folderName, downloadMessage.Value, cancellationToken, progress);
					count = 0;
				} else if (client is ImapClient imap) {
					if (replica) {
						var folder = await imap.GetFolderAsync (folderName, cancellationToken);

						await folder.StatusAsync (StatusItems.Count, cancellationToken);
						count = folder.Count;
					} else {
						if (!before.HasValue)
							unread = await ImapInbox.UnreadCountsAsync (imap, cancellationToken);

						page = await ImapInbox.RefreshAsync (account, imap, cancellationToken, folderName, before);
						count = (await imap.GetFolderAsync (folderName, cancellationToken)).Count;
					}

					if (chooseFolders != null)
						folders = await MailDiscovery.FoldersAsync (imap, account, cancellationToken);
				} else {
					var pop = (Pop3Client) client;
					count = pop.Count;

					if (downloadTo != null)
						await DownloadPopAsync (pop, downloadTo, book, account, cancellationToken);
				}

				if (checkInbox != null)
					await checkInbox (client);

				if (connection == null || client is not ImapClient)
					await client.DisconnectAsync (true, cancellationToken);

				account = account with { Host = host, Port = port, Login = login };

				cancellationToken.ThrowIfCancellationRequested ();

				if (folders != null && chooseFolders != null)
					account = await chooseFolders (account, folders) ?? throw new OperationCanceledException ();

				if (next != null) {
					book.Save (account, CredentialProtection.Protect (next, account.Id.ToByteArray ()), unread,
						string.IsNullOrEmpty (smtpPassword) ? null : ProtectPassword (smtpPassword, account.Id));
				} else if (unread != null) {
					book.SetFolderUnreadCounts (account.Id, unread);
				}

				if (connection != null && client is ImapClient authenticated) {
					connection.Keep (account.Id, authenticated);
					client = null;
				}

				return (account, count, page);
			} finally {
				client?.Dispose ();

				if (saved != null)
					CryptographicOperations.ZeroMemory (saved);

				if (next != null)
					CryptographicOperations.ZeroMemory (next);
			}
		}

		/// <summary>
		/// Verifies a manual IMAP or POP3 login without saving credentials, synchronizing mail, or borrowing the reader connection.
		/// </summary>
		/// <remarks>
		/// The temporary client is disposed and the encoded password buffer cleared even if sign-in fails or is canceled.
		/// </remarks>
		/// <param name="account">The proposed incoming endpoint, security settings and login.</param>
		/// <param name="password">The password to try with that login.</param>
		/// <param name="cancellationToken">Cancels connection, authentication or disconnection.</param>
		/// <returns>A task that completes after the test session authenticates and disconnects.</returns>
		/// <exception cref="ArgumentException">
		/// The account does not use manual IMAP or POP3 authentication.
		/// </exception>
		/// <exception cref="ImapSecurityMismatchException">
		/// An IMAP greeting failure on port 993 suggests that the endpoint expects implicit TLS.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The login check was canceled.
		/// </exception>
		internal static async Task VerifyIncomingAsync (MailAccount account, string password, CancellationToken cancellationToken)
		{
			using MailService client = account.Provider switch {
				MailHost.Pop3 => new Pop3Client (),
				MailHost.Other => ImapDiagnostics.CreateClient (),
				_ => throw new ArgumentException ("Expected a password-based account.", nameof (account))
			};
			var credential = Encoding.UTF8.GetBytes (password);

			try {
				await ConnectIncomingAsync (client, account, account.Host, account.Port, account.Login, credential, null, cancellationToken).ConfigureAwait (false);
				await client.DisconnectAsync (true, cancellationToken).ConfigureAwait (false);
			} finally {
				CryptographicOperations.ZeroMemory (credential);
			}
		}

		static string IncomingHost (MailAccount account)
		{
			return account.Provider switch {
				MailHost.Gmail => "imap.gmail.com",
				MailHost.Microsoft365 => "outlook.office365.com",
				_ => account.Host
			};
		}

		static async Task<(string Login, string Token, bool FromCache)> AcquireImapAccessAsync (AccountBook book, MailAccount account,
			byte[] previous, byte[] saved, bool forceRefresh, CancellationToken cancellationToken)
		{
			byte[]? cache = null;

			try {
				var result = await AcquireOAuthAsync (account, saved, false, false, cancellationToken, forceRefresh: forceRefresh).ConfigureAwait (false);

				cache = result.Cache;
				if (!result.FromCache)
					SaveRenewedCredential (book, account.Id, previous, saved, cache);

				return (result.Login, result.Token, result.FromCache);
			} catch (MsalUiRequiredException ex) {
				throw new InvalidOperationException ("Reconnect this account to renew IMAP access.", ex);
			} finally {
				if (cache != null && cache != saved)
					CryptographicOperations.ZeroMemory (cache);
			}
		}

		static Task<string> ConnectSavedOAuthAsync (AccountBook book, MailAccount account, MailService client, byte[] previous,
			byte[] saved, CancellationToken cancellationToken)
		{
			return ImapWatchRecovery.ConnectWithOAuthAsync (client,
				forceRefresh => AcquireImapAccessAsync (book, account, previous, saved, forceRefresh, cancellationToken),
				(login, token) => ConnectIncomingAsync (client, account, IncomingHost (account), account.Port, login, saved, token, cancellationToken),
				cancellationToken);
		}

		static async Task ConnectIncomingAsync (MailService client, MailAccount account, string host, int port,
			string login, byte[] credential, string? token, CancellationToken cancellationToken)
		{
			bool oauth = account.Provider is MailHost.Gmail or MailHost.Microsoft365;

			if (oauth && account.Security == ConnectionSecurity.None)
				throw new InvalidOperationException ("Browser sign-in requires an encrypted connection.");

			try {
				using (ActionTiming.Measure ("mail.connect"))
					await client.ConnectAsync (host, port, SocketOptions (account.Security), cancellationToken).ConfigureAwait (false);
			} catch (SslHandshakeException ex) when (cancellationToken.IsCancellationRequested && ex.InnerException is OperationCanceledException) {
				// MailKit wraps cancellation during TLS, including when a foreground read interrupts a poll.
				throw new OperationCanceledException (null, ex, cancellationToken);
			} catch (Exception ex) when (client is ImapClient && port == 993 && account.Security != ConnectionSecurity.SslTls &&
				!cancellationToken.IsCancellationRequested && IsGreetingFailure (ex)) {
				throw new ImapSecurityMismatchException ("No IMAP greeting was received. Port 993 normally requires SSL/TLS; select SSL/TLS and try again.", ex);
			}

			using (ActionTiming.Measure ("mail.authenticate")) {
				if (oauth) {
					SaslMechanism mechanism = account.Provider == MailHost.Gmail && client.AuthenticationMechanisms.Contains ("OAUTHBEARER")
						? new SaslMechanismOAuthBearer (login, token!) : new SaslMechanismOAuth2 (login, token!);
					await client.AuthenticateAsync (mechanism, cancellationToken).ConfigureAwait (false);
				} else {
					await client.AuthenticateAsync (login, Encoding.UTF8.GetString (credential), cancellationToken).ConfigureAwait (false);
				}
			}
		}

		/// <summary>
		/// Files a sent message or draft in its account's IMAP mailbox.
		/// </summary>
		/// <remarks>
		/// Authenticates without prompting and checks the filing marker before appending. Supply a separate MIME copy because filing may change its headers.
		/// </remarks>
		/// <param name="book">Source of saved settings and incoming credentials.</param>
		/// <param name="account">Account settings selected for this filing operation.</param>
		/// <param name="folderName">Full destination mailbox name.</param>
		/// <param name="message">MIME copy reserved for filing.</param>
		/// <param name="emailId">Stable local identifier reused on filing retries.</param>
		/// <param name="draft">Whether to append with the IMAP draft flag.</param>
		/// <param name="cancellationToken">Cancellation token for authentication and filing.</param>
		/// <returns>A task that completes when the copy is found or appended.</returns>
		/// <exception cref="ArgumentException">
		/// The destination name is null or empty.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The account does not support IMAP filing, settings changed, or saved credentials cannot authenticate.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Filing was canceled.
		/// </exception>
		internal static async Task FileImapAsync (AccountBook book, MailAccount account, string folderName, MimeMessage message,
			Guid emailId, bool draft, CancellationToken cancellationToken)
		{
			await FileImapAsync (book, account, folderName, message, emailId, draft, true, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Files the caller's MIME copy through an independently authenticated connection to the pinned mailbox.
		/// </summary>
		/// <remarks>
		/// A draft's APPENDUID is returned only when the server supplied it; a recovered retry match is not a deletion receipt.
		/// </remarks>
		/// <param name="book">The caller's account book containing the current settings and protected credentials.</param>
		/// <param name="account">The saved account whose incoming endpoint and login must still match.</param>
		/// <param name="folderName">The full destination mailbox name.</param>
		/// <param name="message">A caller-owned filing copy whose headers may be modified.</param>
		/// <param name="emailId">The stable local message identifier used to recognize a retry.</param>
		/// <param name="draft">True to file a draft; false to file a sent copy.</param>
		/// <param name="retry">True to look for an identical draft first. Sent copies always check their filing marker.</param>
		/// <param name="cancellationToken">Cancels authentication or filing without rolling back an accepted append.</param>
		/// <returns>The server-assigned UID for a newly appended draft when available; otherwise null.</returns>
		/// <exception cref="ArgumentException">
		/// The mailbox name is null or empty.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The account is not IMAP, its settings changed, or silent sign-in failed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Sign-in or filing was canceled.
		/// </exception>
		internal static async Task<UniqueId?> FileImapAsync (AccountBook book, MailAccount account, string folderName, MimeMessage message,
			Guid emailId, bool draft, bool retry, CancellationToken cancellationToken)
		{
			ArgumentException.ThrowIfNullOrEmpty (folderName);

			using var client = ImapDiagnostics.CreateClient ();
			await ConnectIndependentClientAsync (book, account, client, cancellationToken).ConfigureAwait (false);

			var folder = await client.GetFolderAsync (folderName, cancellationToken).ConfigureAwait (false);

			if (draft)
				return await AppendDraftAsync (folder, message, emailId, retry, cancellationToken).ConfigureAwait (false);

			await AppendCopyAsync (folder, message, emailId, draft, cancellationToken).ConfigureAwait (false);

			return null;
		}

		/// <summary>
		/// Authenticates a caller-owned IMAP session without replacing the folder connection.
		/// </summary>
		/// <remarks>
		/// Sign-in is noninteractive. A renewed credential is saved before connecting. The caller disposes
		/// the client even if authentication fails.
		/// </remarks>
		/// <param name="book">Store containing the current incoming account settings and protected credentials.</param>
		/// <param name="account">Account whose saved endpoint and login must still match.</param>
		/// <param name="client">Disconnected client to connect and authenticate.</param>
		/// <param name="cancellationToken">Cancels connection or authentication.</param>
		/// <returns>A task that completes when the client is authenticated.</returns>
		/// <exception cref="InvalidOperationException">
		/// The account is not IMAP, its incoming settings changed, or its credentials cannot authenticate noninteractively.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Sign-in was canceled.
		/// </exception>
		internal static async Task ConnectIndependentClientAsync (AccountBook book, MailAccount account, ImapClient client, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (account.Provider is not (MailHost.Other or MailHost.Gmail or MailHost.Microsoft365))
				throw new InvalidOperationException ("This operation requires an IMAP account.");

			var encrypted = book.ReadCredential (account.Id);

			// Read settings after the credential so a changed endpoint never receives its replacement's secret.
			if (book.List ().FirstOrDefault (a => a.Id == account.Id) is not { } current ||
				current.Provider != account.Provider || current.Login != account.Login || current.Host != account.Host ||
				current.Port != account.Port || current.Security != account.Security)
				throw new InvalidOperationException ("The incoming account settings changed. Retry with the updated account.");

			var saved = CredentialProtection.Unprotect (encrypted, account.Id.ToByteArray ());

			try {
				if (account.Provider == MailHost.Other)
					await ConnectIncomingAsync (client, account, account.Host, account.Port, account.Login, saved, null, cancellationToken).ConfigureAwait (false);
				else
					await ConnectSavedOAuthAsync (book, account, client, encrypted, saved, cancellationToken).ConfigureAwait (false);
			} catch (GoogleTokenException) {
				throw new InvalidOperationException ("Reconnect this account to renew IMAP access.");
			} catch (Exception ex) when (ex is AuthenticationException or SaslException or MsalException) {
				throw new InvalidOperationException ("IMAP authentication failed. Check the incoming credentials and provider settings.");
			} finally {
				CryptographicOperations.ZeroMemory (saved);
			}
		}

		static SecureSocketOptions SocketOptions (ConnectionSecurity security)
		{
			return security switch {
				ConnectionSecurity.SslTls => SecureSocketOptions.SslOnConnect,
				ConnectionSecurity.StartTls => SecureSocketOptions.StartTls,
				ConnectionSecurity.None => SecureSocketOptions.None,
				_ => throw new NotSupportedException ("Unknown connection security.")
			};
		}

		/// <summary>
		/// Connects to the configured submission server and authenticates and submits the message.
		/// </summary>
		/// <remarks>
		/// Success means SMTP acceptance, not delivery to the recipient's inbox. A socket close error after acceptance does not reverse that outcome.
		/// </remarks>
		/// <param name="book">Store containing current settings and protected credentials.</param>
		/// <param name="account">Account selected for submission.</param>
		/// <param name="message">Message whose addresses supply the SMTP envelope.</param>
		/// <param name="cancellationToken">Cancellation token for connection and submission.</param>
		/// <returns>A task that completes after the server accepts the message.</returns>
		/// <exception cref="InvalidOperationException">
		/// Submission settings are unusable or changed, authentication failed, or an SMTP command was rejected.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Submission was canceled.
		/// </exception>
		internal static async Task SendSmtpAsync (AccountBook book, MailAccount account, MimeMessage message, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var smtp = SubmissionSettings (account);
			var options = SocketOptions (smtp.Security);
			var encrypted = book.ReadSmtpCredential (account.Id);

			// Settings may have changed after the dispatcher selected this account. Never pair
			// a new outgoing password with the previous destination.
			if (book.List ().FirstOrDefault (a => a.Id == account.Id) is not { } current || current.Smtp != account.Smtp)
				throw new InvalidOperationException ("The outgoing account settings changed. Review them before retrying.");

			bool oauth = UseSubmissionToken (account.Provider, smtp, encrypted != null);

			var client = new SmtpClient ();
			bool accepted = false;

			try {
				await client.ConnectAsync (smtp.Host, smtp.Port, options, cancellationToken).ConfigureAwait (false);
				await AuthenticateSubmissionAsync (client, book, account, smtp, encrypted ?? book.ReadCredential (account.Id), oauth, cancellationToken).ConfigureAwait (false);
				await SubmitAsync (client, message, cancellationToken).ConfigureAwait (false);
				accepted = true;
			} finally {
				try {
					client.Dispose ();
				} catch (Exception ex) when (accepted && ex is (IOException or SocketException)) {
					// Closing the socket cannot undo the final positive DATA/BDAT response.
				}
			}
		}

		static async Task AuthenticateSubmissionAsync (SmtpClient client, AccountBook book, MailAccount account, SmtpSettings smtp, byte[] encrypted,
			bool oauth, CancellationToken cancellationToken)
		{
			var saved = CredentialProtection.Unprotect (encrypted, account.Id.ToByteArray ());
			byte[]? cache = null;

			try {
				if (oauth) {
					string token;

					(_, token, cache, _, _) = await AcquireOAuthAsync (account, saved, false, true, cancellationToken).ConfigureAwait (false);
					SaveRenewedCredential (book, account.Id, encrypted, saved, cache);

					SaslMechanism mechanism = account.Provider == MailHost.Gmail && client.AuthenticationMechanisms.Contains ("OAUTHBEARER")
						? new SaslMechanismOAuthBearer (smtp.Username, token) : new SaslMechanismOAuth2 (smtp.Username, token);

					await client.AuthenticateAsync (mechanism, cancellationToken).ConfigureAwait (false);
				} else {
					await client.AuthenticateAsync (smtp.Username, Encoding.UTF8.GetString (saved), cancellationToken).ConfigureAwait (false);
				}
			} catch (Exception ex) when (ex is MsalUiRequiredException or GoogleTokenException) {
				throw new InvalidOperationException ("Reconnect this account to grant or renew SMTP access.");
			} catch (Exception ex) when (ex is AuthenticationException or SaslException or MsalException or SmtpCommandException or SmtpProtocolException) {
				throw new InvalidOperationException ("SMTP authentication failed. Check the outgoing credentials and provider settings.");
			} finally {
				CryptographicOperations.ZeroMemory (saved);

				if (cache != null && cache != saved)
					CryptographicOperations.ZeroMemory (cache);
			}
		}

		/// <summary>
		/// Protects an account password for storage under the current user.
		/// </summary>
		/// <remarks>
		/// The account ID supplies additional entropy (DPAPI entropy on Windows, authenticated data elsewhere) and must match when decrypting.
		/// </remarks>
		/// <param name="password">Plaintext password to protect.</param>
		/// <param name="id">Account identifier associated with the credential.</param>
		/// <returns>Protected password bytes suitable for the account book.</returns>
		/// <exception cref="CryptographicException">
		/// The platform could not protect the credential.
		/// </exception>
		internal static byte[] ProtectPassword (string password, Guid id)
		{
			var bytes = Encoding.UTF8.GetBytes (password);

			try {
				return CredentialProtection.Protect (bytes, id.ToByteArray ());
			} finally {
				CryptographicOperations.ZeroMemory (bytes);
			}
		}

		/// <summary>
		/// Recovers the saved account password for the current user.
		/// </summary>
		/// <remarks>
		/// The intermediate plaintext bytes are cleared, but the returned string still contains the credential.
		/// </remarks>
		/// <param name="encrypted">Credential protected by <see cref="ProtectPassword"/>.</param>
		/// <param name="id">Account identifier used to protect the password.</param>
		/// <returns>The decoded plaintext password.</returns>
		/// <exception cref="CryptographicException">
		/// The credential cannot be decrypted with the supplied account ID and user context.
		/// </exception>
		internal static string UnprotectPassword (byte[] encrypted, Guid id)
		{
			var bytes = CredentialProtection.Unprotect (encrypted, id.ToByteArray ());

			try {
				return Encoding.UTF8.GetString (bytes);
			} finally {
				CryptographicOperations.ZeroMemory (bytes);
			}
		}

		static async Task DownloadPopAsync (Pop3Client pop, PopDownload download, AccountBook book, MailAccount account, CancellationToken cancellationToken)
		{
			var ids = await pop.GetMessageUidsAsync (cancellationToken).ConfigureAwait (false);

			await download.RunAsync (book, account, pop.Count, ids, (index, token) => pop.GetStreamAsync (index, cancellationToken: token), (archive, entry) => {
				using var source = archive.OpenMessage (entry.EmailId);
				var headers = HeaderList.Load (source, cancellationToken);
				var type = headers[HeaderId.ContentType];

				if (type != null && (!ContentType.TryParse (type, out var parsed) || parsed.IsMimeType ("multipart", "report")))
					return;

				using var message = new MimeMessage (headers);
				IncomingAutocrypt.Observe (account.Id, message, entry.Received);
			}, cancellationToken).ConfigureAwait (false);
		}
	}
}
