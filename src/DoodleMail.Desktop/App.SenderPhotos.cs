// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
		/// <param name="Source">Decoded photo, or null to keep the initials badge.</param>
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

		readonly SemaphoreSlim photoSlots = new SemaphoreSlim (4);
		readonly Dictionary<SenderPhotoKey, (Task<PhotoResult> Photo, DateTime Expires)> photos = new Dictionary<SenderPhotoKey, (Task<PhotoResult>, DateTime)> ();
		readonly Dictionary<Guid, PhotoGrant> grants = new Dictionary<Guid, PhotoGrant> ();
		readonly HashSet<SenderPhoto> badges = new HashSet<SenderPhoto> ();
		CancellationTokenSource photoSession = new CancellationTokenSource ();
		bool useGravatar;

		/// <summary>
		/// Requests that HTML conversation badges discard photos and reapply current permissions.
		/// </summary>
		internal event Action? PhotoPermissionsChanged;

		/// <summary>
		/// Enables or disables Gravatar for realized message badges.
		/// </summary>
		/// <remarks>
		/// Changing this independent fallback restarts visible badges with the new privacy setting.
		/// </remarks>
		/// <param name="enabled">Whether badges may query Gravatar for a sender photo.</param>
		internal void SetGravatar (bool enabled)
		{
			useGravatar = enabled;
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

		async void UpdatePhoto (SenderPhoto image)
		{
			image.Source = null;
			ToolTip.SetTip (image, "No sender address to look up.");

			if (image.Key is not { } address || address.ContactId == null && address.Address.IndexOf ('@') <= 0)
				return;

			ToolTip.SetTip (image, "Looking up sender photo...");

			var result = await ReadBadgeAsync (address, () => image.CanLoad (address));

			if (result != null && Equals (image.Key, address)) {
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
		/// <returns>The photo or fallback status, or null if the badge is stale or the photo session was canceled.</returns>
		internal async Task<PhotoResult?> ReadBadgeAsync (SenderPhotoKey address, Func<bool> current)
		{
			var grant = address.AccountId.HasValue ? grants.GetValueOrDefault (address.AccountId.Value) : null;

			if (!current ())
				return null;

			var stop = photoSession.Token;

			try {
				if (!photos.TryGetValue (address, out var entry) || entry.Expires <= DateTime.UtcNow) {
					await photoSlots.WaitAsync (stop);

					try {
						if (stop.IsCancellationRequested || !current ())
							return null;

						if (!photos.TryGetValue (address, out entry) || entry.Expires <= DateTime.UtcNow) {
							// Keep active requests shared even when the completed cache is full.
							if (photos.Count >= 256 && photos.FirstOrDefault (pair => pair.Value.Photo.IsCompleted).Key is { } oldest)
								photos.Remove (oldest);

							photos[address] = entry = (LookupPhotoAsync (grant, address, useGravatar, stop), DateTime.UtcNow.AddMinutes (15));
						}

						await entry.Photo;
					} finally {
						photoSlots.Release ();
					}
				}

				var result = await entry.Photo;

				return !stop.IsCancellationRequested && current () ? result : null;
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				return null;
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

		static async Task<PhotoResult> LookupPhotoAsync (PhotoGrant? grant, SenderPhotoKey key, bool fallback, CancellationToken cancellationToken)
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

				if (key.ContactId != null && key.AccountId == Guid.Empty || grant == null && !fallback || key.Address.Length == 0)
					return new PhotoResult (null, "No local contact photo.");
			}

			var address = key.Address;

			if (grant == null)
				return await LoadPhotoAsync (address, cancellationToken);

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
					return await LookupPhotoAsync (grant, key with { ContactId = null }, fallback, cancellationToken);

				status = $"{provider} has no matching photo.";
			} catch (Exception ex) when (MailWindow.IsConnectionError (ex) ||
				ex is JsonException or COMException or ArgumentException) {
				cancellationToken.ThrowIfCancellationRequested ();

				Trace.TraceWarning ("{0} photo lookup failed ({1}).", provider, ex.GetType ().Name);
				status = $"{provider} photo lookup failed. If permissions are missing, reconnect this mailbox in Mail.";
			}

			cancellationToken.ThrowIfCancellationRequested ();

			if (!fallback || address.Length == 0)
				return new PhotoResult (null, status);

			var photo = await LoadPhotoAsync (address, cancellationToken).ConfigureAwait (false);

			return photo with { Status = status + " " + photo.Status };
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
