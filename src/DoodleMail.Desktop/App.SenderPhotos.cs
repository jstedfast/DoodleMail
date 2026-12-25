// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using DoodleMail.Storage;
using MailWindow = DoodleMail.Desktop.MainWindow;

namespace DoodleMail.Desktop
{
	public partial class App
	{
		// Unlike URLs in message bodies, this endpoint is fixed by the application.
		static readonly HttpClient gravatar = new HttpClient (new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) {
			BaseAddress = new Uri ("https://gravatar.com/avatar/"),
			Timeout = TimeSpan.FromSeconds (10),
			MaxResponseContentBufferSize = 256 * 1024
		};

		/// <summary>
		/// Carries a badge image and the explanation displayed in its tooltip.
		/// </summary>
		/// <remarks>
		/// Multiple badges may share the cached bitmap. A badge must not dispose it when the sender changes.
		/// </remarks>
		/// <param name="Source">Decoded photo or logo, or null to keep the initials badge.</param>
		/// <param name="Status">Identifies the photo source or explains why no image was displayed.</param>
		internal sealed record PhotoResult (Bitmap? Source, string Status);

		/// <summary>
		/// Caches access tokens for a mailbox's contact and directory photo lookups.
		/// </summary>
		/// <remarks>
		/// Concurrent lookups share one renewal task. A token with a minute or less remaining is renewed before use.
		/// </remarks>
		sealed class PhotoGrant
		{
			/// <summary>
			/// Account store that persists the protected credential after a token renewal.
			/// </summary>
			internal readonly AccountBook Book;

			/// <summary>
			/// Mailbox whose provider and identity are used for photo authorization.
			/// </summary>
			internal readonly MailAccount Account;

			/// <summary>
			/// In-memory provider access token, or null before the first successful token request.
			/// </summary>
			internal string? Token;

			/// <summary>
			/// Expiration of the current access token, used to renew it before a lookup.
			/// </summary>
			internal DateTimeOffset Expires;

			/// <summary>
			/// Token renewal shared by concurrent badge requests for this grant.
			/// </summary>
			internal Task<string>? Refresh;

			/// <summary>
			/// Associates the mailbox with its credential store without acquiring a token until a badge needs it.
			/// </summary>
			/// <remarks>
			/// The grant retains the caller's account book for later renewals and does not take ownership of it.
			/// </remarks>
			/// <param name="book">Store for renewed credentials.</param>
			/// <param name="account">Mailbox that authorized photo access.</param>
			internal PhotoGrant (AccountBook book, MailAccount account)
			{
				Book = book;
				Account = account;
			}
		}

		// Accessed on the UI thread. Sharing downloaded artwork must never share a message's DMARC verdict.
		sealed class PhotoCache<TKey> where TKey : notnull
		{
			readonly Dictionary<TKey, (Task<PhotoResult> Photo, DateTime Expires)> entries = [];

			/// <summary>
			/// Shares in-flight work and caches completed photos and misses for fifteen minutes.
			/// </summary>
			/// <param name="key">Identity appropriate to this source.</param>
			/// <param name="load">Starts the lookup on a cache miss.</param>
			/// <returns>The shared lookup, including a new attempt after cancellation or failure.</returns>
			internal Task<PhotoResult> GetAsync (TKey key, Func<Task<PhotoResult>> load)
			{
				if (entries.TryGetValue (key, out var entry) && entry.Expires > DateTime.UtcNow && !entry.Photo.IsFaulted && !entry.Photo.IsCanceled)
					return entry.Photo;

				if (entries.Count >= 256 && entries.FirstOrDefault (pair => pair.Value.Photo.IsCompleted) is { Value.Photo: not null } oldest)
					entries.Remove (oldest.Key);

				var task = load ();

				entries[key] = (task, DateTime.UtcNow.AddMinutes (15));
				return task;
			}

			/// <summary>
			/// Finds already loaded artwork without starting or waiting for a lookup.
			/// </summary>
			internal Bitmap? FindImage (Func<TKey, bool> matches)
			{
				var now = DateTime.UtcNow;

				foreach (var (key, entry) in entries) {
					if (entry.Expires > now && entry.Photo.IsCompletedSuccessfully && matches (key) && entry.Photo.Result.Source is { } image)
						return image;
				}

				return null;
			}

			/// <summary>
			/// Forgets results and pending requests when permissions change.
			/// </summary>
			internal void Clear ()
			{
				entries.Clear ();
			}
		}

		readonly SemaphoreSlim photoSlots = new SemaphoreSlim (4);
		readonly PhotoCache<SenderPhotoKey> photos = new PhotoCache<SenderPhotoKey> ();
		readonly PhotoCache<(SenderPhotoKey Message, string Domain)> bimi = new PhotoCache<(SenderPhotoKey, string)> ();
		readonly PhotoCache<string> gravatars = new PhotoCache<string> ();
		readonly PhotoCache<(bool Bimi, string Url)> logos = new PhotoCache<(bool, string)> ();
		readonly Lazy<DkimDnsResolver> logoDns = new Lazy<DkimDnsResolver> ();
		readonly Dictionary<Guid, PhotoGrant> grants = new Dictionary<Guid, PhotoGrant> ();
		readonly HashSet<SenderPhoto> badges = new HashSet<SenderPhoto> ();
		CancellationTokenSource photoSession = new CancellationTokenSource ();
		(bool Bimi, bool Gravatar, bool Favicons) photoOptions;

		/// <summary>
		/// Requests that HTML conversation badges discard photos and reapply current permissions.
		/// </summary>
		internal event Action? PhotoPermissionsChanged;

		/// <summary>
		/// Applies the saved network permissions for sender images to all visible badges.
		/// </summary>
		/// <remarks>
		/// All permissions are applied together so saving several changes cannot start a lookup under intermediate settings.
		/// </remarks>
		internal void ApplySenderPhotos ()
		{
			photoOptions = Preferences.User.SenderPhotos;
			RestartPhotos ();
		}

		/// <summary>
		/// Registers or forgets a mailbox for provider photo lookup and invalidates stale badges.
		/// </summary>
		/// <param name="book">Account store used to persist credential renewals.</param>
		/// <param name="account">Mailbox whose photo lookup settings changed.</param>
		/// <param name="enabled">Whether the mailbox is available for photo lookups.</param>
		internal void SetPhotoAccount (AccountBook book, MailAccount account, bool enabled)
		{
			if (enabled)
				grants[account.Id] = new PhotoGrant (book, account);
			else if (!grants.Remove (account.Id))
				return;

			RestartPhotos ();
		}

		/// <summary>
		/// Discards cached lookups and refreshes visible badges after contact photos or their permissions change.
		/// </summary>
		internal void RestartPhotos ()
		{
			photoSession.Cancel ();
			photoSession.Dispose ();
			photos.Clear ();
			bimi.Clear ();
			gravatars.Clear ();
			logos.Clear ();

			foreach (var grant in grants.Values)
				grant.Refresh = null;

			photoSession = new CancellationTokenSource ();

			foreach (var image in badges)
				UpdatePhoto (image);

			PhotoPermissionsChanged?.Invoke ();
		}

		/// <summary>
		/// Tracks an avatar while it is in the visual tree and starts its lookup.
		/// </summary>
		/// <param name="image">The badge to refresh when photo permissions change.</param>
		internal void AttachPhoto (SenderPhoto image)
		{
			badges.Add (image);
			UpdatePhoto (image);
		}

		/// <summary>
		/// Stops refreshing an avatar that left the visual tree.
		/// </summary>
		/// <param name="image">The departing badge. Other badges can still use its shared lookup.</param>
		internal void DetachPhoto (SenderPhoto image)
		{
			badges.Remove (image);
		}

		/// <summary>
		/// Restarts the lookup after an avatar's sender or visibility changed.
		/// </summary>
		/// <param name="image">The badge whose current sender key and visibility determine whether to load a photo.</param>
		internal void RefreshPhoto (SenderPhoto image)
		{
			UpdatePhoto (image);
		}

		/// <summary>
		/// Retries visible IMAP sender badges that could not check BIMI before the reader cached the message.
		/// </summary>
		/// <param name="key">The offline IMAP membership key, not a server UID.</param>
		internal void MessageCached (Guid key)
		{
			if (photoOptions.Bimi) {
				foreach (var image in badges.Where (image => image.Key?.MessageKey == key))
					UpdatePhoto (image);
			}
		}

		async void UpdatePhoto (SenderPhoto image)
		{
			var request = ++image.LookupVersion;

			if (image.Address is DomainBadge domain) {
				image.Source = photoOptions.Bimi ? bimi.FindImage (key => key.Domain == domain.Host) : null;
				ToolTip.SetTip (image, "Domain artwork does not verify individual messages.");
				return;
			}

			image.Source = null;
			ToolTip.SetTip (image, "No sender address to look up.");

			if (image.Key is not { } address || address.ContactId == null && address.Address.IndexOf ('@') <= 0)
				return;

			ToolTip.SetTip (image, "Looking up sender photo...");

			var result = await ReadBadgeAsync (address, () => request == image.LookupVersion && image.CanLoad (address));

			if (result != null && request == image.LookupVersion && Equals (image.Key, address)) {
				image.Source = result.Source;
				ToolTip.SetTip (image, result.Status);
			}
		}

		/// <summary>
		/// Looks up a visible sender using the mailbox's permissions and shared cache.
		/// </summary>
		/// <remarks>
		/// Requests for the same key share a task cached for up to fifteen minutes. Restarting the photo session
		/// cancels pending lookups and clears the cache. A badge becoming stale does not cancel another badge's request.
		/// </remarks>
		/// <param name="address">The sender key identifying the mailbox, address and optional contact.</param>
		/// <param name="current">Checks whether the badge may still display a result for this key.</param>
		/// <returns>The photo, sender logo or initials status, or null if the badge is stale or the photo session was canceled.</returns>
		internal async Task<PhotoResult?> ReadBadgeAsync (SenderPhotoKey address, Func<bool> current)
		{
			if (!current ())
				return null;

			var stop = photoSession.Token;

			try {
				await photoSlots.WaitAsync (stop);

				try {
					if (stop.IsCancellationRequested || !current ())
						return null;

					var result = await LookupBadgeAsync (address, current, stop);

					return !stop.IsCancellationRequested && current () ? result : null;
				} finally {
					photoSlots.Release ();
				}
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				return null;
			}
		}

		async Task<PhotoResult> LookupBadgeAsync (SenderPhotoKey key, Func<bool> current, CancellationToken stop)
		{
			var grant = key.AccountId.HasValue ? grants.GetValueOrDefault (key.AccountId.Value) : null;
			var contact = key with { MessageKey = null };
			var result = await photos.GetAsync (contact, () => LookupPhotoAsync (grant, contact, stop));

			stop.ThrowIfCancellationRequested ();
			if (result.Source != null || key.Address.Length == 0 || key.ContactId != null && key.AccountId == Guid.Empty || !current ())
				return result;

			var domain = key.MessageKey.HasValue && (photoOptions.Bimi || photoOptions.Favicons) ? SenderLogos.Domain (key.Address) : null;

			if (photoOptions.Bimi && domain != null && key.MessageKey is { } id && MainWindow is MailWindow window &&
				window.CachedSenderSource (key.AccountId, id) is { } open) {
				try {
					result = await bimi.GetAsync ((key, domain), () => LookupBimiAsync (open, domain, stop));
				} catch (FileNotFoundException) {
					// The reader can retry this message once its original MIME bytes are available.
					result = new PhotoResult (null, "BIMI needs a locally available message.");
				}

				stop.ThrowIfCancellationRequested ();

				if (result.Source != null || !current ())
					return result;
			}

			if (photoOptions.Gravatar) {
				var photo = await gravatars.GetAsync (key.Address, () => LoadPhotoAsync (key.Address, stop));

				stop.ThrowIfCancellationRequested ();

				result = photo with { Status = result.Status + " " + photo.Status };

				if (result.Source != null || !current ())
					return result;
			}

			if (photoOptions.Favicons && domain != null) {
				var icon = await LoadLogoAsync (SenderLogos.Favicon (domain), false, stop);

				return icon.Source != null ? icon : icon with { Status = result.Status + " " + icon.Status };
			}

			return result;
		}

		async Task<PhotoResult> LookupBimiAsync (Func<Stream> open, string domain, CancellationToken stop)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (stop);

			timeout.CancelAfter (TimeSpan.FromSeconds (10));

			try {
				var uri = await Task.Run (async () => {
					using var source = open ();

					return await SenderLogos.FindBimiAsync (source, domain, logoDns.Value, timeout.Token);
				}, timeout.Token);

				stop.ThrowIfCancellationRequested ();

				if (uri == null)
					return new PhotoResult (null, "No eligible BIMI logo for this message.");

				var result = await LoadLogoAsync (uri, true, stop);

				stop.ThrowIfCancellationRequested ();

				if (result.Source != null) {
					foreach (var image in badges) {
						if (image.Address is DomainBadge badge && badge.Host == domain)
							image.Source = result.Source;
					}
				}

				return result;
			} catch (Exception ex) when (ex is not FileNotFoundException && (MailWindow.IsConnectionError (ex) || ex is ArgumentException)) {
				stop.ThrowIfCancellationRequested ();
				Trace.TraceWarning ("BIMI lookup failed ({0}).", ex.GetType ().Name);
				return new PhotoResult (null, "Could not check BIMI for this message.");
			}
		}

		Task<PhotoResult> LoadLogoAsync (Uri uri, bool brand, CancellationToken stop)
		{
			return logos.GetAsync ((brand, uri.AbsoluteUri), () => DownloadLogoAsync (uri, brand, stop));
		}

		static async Task<PhotoResult> DownloadLogoAsync (Uri uri, bool brand, CancellationToken stop)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (stop);
			var name = brand ? "BIMI logo" : "website icon";

			timeout.CancelAfter (TimeSpan.FromSeconds (10));

			try {
				var bytes = await SenderLogos.DownloadAsync (RemoteImageDownload.Client, uri, brand, timeout.Token).ConfigureAwait (false);

				if (bytes == null)
					return new PhotoResult (null, $"No {name} available.");

				using var stream = new MemoryStream (bytes, false);
				var hint = brand ? "BIMI logo published by the domain. No mark certificate was checked." :
					"Website icon from Google based on the email domain. This does not verify the sender.";

				return new PhotoResult (new Bitmap (stream), hint);
			} catch (Exception ex) when (MailWindow.IsConnectionError (ex) || ex is XmlException or ArgumentException or OverflowException or COMException) {
				stop.ThrowIfCancellationRequested ();
				Trace.TraceWarning ("Sender {0} download failed ({1}).", name, ex.GetType ().Name);
				return new PhotoResult (null, $"Could not load the {name}.");
			}
		}

		static async Task<string> RefreshPhotoTokenAsync (PhotoGrant grant, CancellationToken cancellationToken)
		{
			var result = await AccountSignIn.GetPeopleAccessAsync (grant.Book, grant.Account, AccountSignIn.CanRequestDirectoryPhotos (grant.Account), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			grant.Expires = result.Expires;

			return grant.Token = result.Token;
		}

		static Bitmap? LoadLocalPhoto (SenderPhotoKey key)
		{
			if (AddressSuggestions.ReadLocalPhoto (key) is not { } bytes)
				return null;

			return DecodeContactThumbnail (bytes, 64);
		}

		/// <summary>
		/// Decodes a saved contact picture with its longer edge limited to the requested pixel size.
		/// </summary>
		/// <param name="bytes">The encoded image from the contact record.</param>
		/// <param name="size">The maximum width or height in pixels. Smaller images are not enlarged.</param>
		/// <returns>A new bitmap owned by the caller.</returns>
		/// <exception cref="InvalidDataException">
		/// No image decoder could open the saved photo.
		/// </exception>
		internal static Bitmap DecodeContactThumbnail (byte[] bytes, int size)
		{
			using var stream = new MemoryStream (bytes, false);
			using var codec = SkiaSharp.SKCodec.Create (new MemoryStream (bytes, false));

			if (codec == null)
				throw new InvalidDataException ("Cannot decode the saved contact photo.");

			// Limit the longer edge, including for very tall portraits.
			return codec.Info.Height > codec.Info.Width
				? Bitmap.DecodeToHeight (stream, Math.Min (size, codec.Info.Height), BitmapInterpolationMode.MediumQuality)
				: Bitmap.DecodeToWidth (stream, Math.Min (size, codec.Info.Width), BitmapInterpolationMode.MediumQuality);
		}

		static async Task<PhotoResult> LookupPhotoAsync (PhotoGrant? grant, SenderPhotoKey key, CancellationToken cancellationToken)
		{
			bool providerContact = key.ContactId != null && key.AccountId != Guid.Empty && grant != null;

			if (!providerContact) {
				try {
					var local = await Task.Run (() => LoadLocalPhoto (key), cancellationToken);

					cancellationToken.ThrowIfCancellationRequested ();

					if (local != null)
						return new PhotoResult (local, "Photo from Local Contacts.");
				} catch (Exception ex) when (ex is not OperationCanceledException && (MailWindow.IsConnectionError (ex) || ex is COMException or ArgumentException)) {
					Trace.TraceWarning ("Local contact photo lookup failed ({0}).", ex.GetType ().Name);
					return new PhotoResult (null, "Could not read the local contact photo.");
				}

				if (key.ContactId != null && key.AccountId == Guid.Empty || key.Address.Length == 0)
					return new PhotoResult (null, "No local contact photo.");
			}

			var address = key.Address;

			if (grant == null)
				return new PhotoResult (null, "No local contact photo.");

			var provider = grant.Account.Provider == MailHost.Gmail ? "Google People" : "Microsoft Graph";
			string status;

			try {
				var token = grant.Token;

				if (token == null || grant.Expires <= DateTimeOffset.UtcNow.AddMinutes (1)) {
					if (grant.Refresh == null || grant.Refresh.IsCompleted)
						grant.Refresh = RefreshPhotoTokenAsync (grant, cancellationToken);
					token = await grant.Refresh;
				}

				var bytes = providerContact
					? await ProviderPhotoApi.ReadContactPhotoAsync (grant.Account.Provider, key.ContactId!, token, cancellationToken)
					: await ProviderPhotoApi.FetchAsync (grant.Account.Provider, address, token, AccountSignIn.CanRequestDirectoryPhotos (grant.Account), cancellationToken).ConfigureAwait (false);

				if (bytes != null) {
					using var stream = new MemoryStream (bytes, false);
					return new PhotoResult (DecodePhoto (stream), $"Photo from {provider}.");
				}

				if (providerContact && address.Length > 0)
					return await LookupPhotoAsync (grant, key with { ContactId = null }, cancellationToken);

				status = $"{provider} has no matching photo.";
			} catch (Exception ex) when (MailWindow.IsConnectionError (ex) ||
				ex is JsonException or COMException or ArgumentException) {
				cancellationToken.ThrowIfCancellationRequested ();

				Trace.TraceWarning ("{0} photo lookup failed ({1}).", provider, ex.GetType ().Name);
				status = $"{provider} photo lookup failed. If permissions are missing, reconnect this mailbox in Mail.";
			}

			cancellationToken.ThrowIfCancellationRequested ();

			return new PhotoResult (null, status);
		}

		static Bitmap DecodePhoto (Stream stream)
		{
			return Bitmap.DecodeToWidth (stream, 64, BitmapInterpolationMode.MediumQuality);
		}

		static Task<PhotoResult> LoadPhotoAsync (string address, CancellationToken cancellationToken)
		{
			var bytes = Encoding.UTF8.GetBytes (address.Trim ().ToLowerInvariant ());
			var hash = Convert.ToHexStringLower (SHA256.HashData (bytes));

			return FetchPhotoAsync (hash, cancellationToken);
		}

		static async Task<PhotoResult> FetchPhotoAsync (string hash, CancellationToken cancellationToken)
		{
			try {
				using var response = await gravatar.GetAsync ($"{hash}?s=64&d=404&r=g", cancellationToken).ConfigureAwait (false);

				if (response.StatusCode == HttpStatusCode.NotFound)
					return new PhotoResult (null, "Gravatar has no G-rated photo for this address.");

				response.EnsureSuccessStatusCode ();

				if (response.Content.Headers.ContentType?.MediaType?.StartsWith ("image/", StringComparison.OrdinalIgnoreCase) != true)
					throw new InvalidDataException ("Expected an image from Gravatar.");

				using var stream = await response.Content.ReadAsStreamAsync (cancellationToken).ConfigureAwait (false);

				return new PhotoResult (DecodePhoto (stream), "Photo from Gravatar.");
			} catch (HttpRequestException ex) when (ex.StatusCode is { } status) {
				Trace.TraceWarning ("Gravatar lookup returned HTTP {0}.", (int) status);

				return new PhotoResult (null, $"Gravatar lookup failed (HTTP {(int) status}).");
			} catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or FormatException or NotSupportedException or COMException or ArgumentException ||
				ex is OperationCanceledException && !cancellationToken.IsCancellationRequested) {
				Trace.TraceWarning ("Cannot load Gravatar photo ({0}).", ex.GetType ().Name);

				return new PhotoResult (null, "Could not download or display the Gravatar photo.");
			}
		}
	}
}
