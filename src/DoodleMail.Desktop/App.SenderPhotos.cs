// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using DoodleMail.Storage;
using Google.Apis.Auth;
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
		/// <param name="Source">Decoded photo, or null to keep the initials badge.</param>
		/// <param name="Status">Identifies the photo source or explains why no image was displayed.</param>
		sealed record PhotoResult (BitmapSource? Source, string Status);

		/// <summary>
		/// Holds one mailbox's consent and token state for contact and optional directory photo lookups.
		/// </summary>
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
			/// Whether consent includes directory lookups in addition to personal contacts.
			/// </summary>
			internal readonly bool Directory;

			/// <summary>
			/// Protected credential for renewing photo access, separate from the mailbox sign-in credential.
			/// </summary>
			internal byte[] Credential;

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
			/// Retains the protected photo grant without decrypting it until a badge needs a token.
			/// </summary>
			/// <param name="book">Store for renewed credentials.</param>
			/// <param name="account">Mailbox that authorized photo access.</param>
			/// <param name="credential">Protected provider credential from the saved photo grant.</param>
			/// <param name="directory">Whether the grant permits organization directory lookups.</param>
			internal PhotoGrant (AccountBook book, MailAccount account, byte[] credential, bool directory)
			{
				Book = book;
				Account = account;
				Credential = credential;
				Directory = directory;
			}
		}

		readonly SemaphoreSlim photoSlots = new SemaphoreSlim (4);
		readonly Dictionary<SenderPhotoKey, (Task<PhotoResult> Photo, DateTime Expires)> photos = new Dictionary<SenderPhotoKey, (Task<PhotoResult>, DateTime)> ();
		readonly Dictionary<Guid, PhotoGrant> grants = new Dictionary<Guid, PhotoGrant> ();
		readonly HashSet<Image> badges = new HashSet<Image> ();
		CancellationTokenSource? photoSession;
		bool useGravatar;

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
		/// Applies or forgets an account's saved contact-photo grant and invalidates stale badges.
		/// </summary>
		/// <param name="book">Account store used to persist credential renewals.</param>
		/// <param name="account">Mailbox whose photo lookup settings changed.</param>
		/// <param name="grant">Protected credential and directory permission, or null to stop provider lookups for this mailbox.</param>
		internal void SetPhotoAccount (AccountBook book, MailAccount account, (byte[] Credential, bool Directory)? grant)
		{
			if (grant is { } stored)
				grants[account.Id] = new PhotoGrant (book, account, stored.Credential, stored.Directory);
			else if (!grants.Remove (account.Id))
				return;

			RestartPhotos ();
		}

		/// <summary>
		/// Gets the directory preference for a mailbox, or null if contact photos are disabled.
		/// </summary>
		/// <param name="id">Mailbox account identifier.</param>
		/// <returns>True for contacts and directory, false for contacts only, or null if no grant is loaded.</returns>
		internal bool? PhotoDirectory (Guid id)
		{
			return grants.GetValueOrDefault (id)?.Directory;
		}

		void RestartPhotos ()
		{
			photoSession?.Cancel ();
			photoSession?.Dispose ();
			photos.Clear ();

			foreach (var grant in grants.Values)
				grant.Refresh = null;

			photoSession = useGravatar || grants.Count != 0 ? new CancellationTokenSource () : null;

			foreach (var image in badges)
				UpdatePhoto (image);
		}

		void OnPhotoAddressUpdated (object sender, DataTransferEventArgs e)
		{
			if (e.Property == FrameworkElement.TagProperty)
				UpdatePhoto ((Image) sender);
		}

		void OnPhotoLoaded (object sender, RoutedEventArgs e)
		{
			badges.Add ((Image) sender);
			UpdatePhoto ((Image) sender);
		}

		void OnPhotoUnloaded (object sender, RoutedEventArgs e)
		{
			badges.Remove ((Image) sender);
		}

		void OnPhotoVisibilityChanged (object sender, DependencyPropertyChangedEventArgs e)
		{
			UpdatePhoto ((Image) sender);
		}

		async void UpdatePhoto (Image image)
		{
			image.Source = null;
			image.ToolTip = "No sender address to look up.";

			if (image.Tag is not SenderPhotoKey address || address.Address.IndexOf ('@') <= 0)
				return;

			var grant = address.AccountId.HasValue ? grants.GetValueOrDefault (address.AccountId.Value) : null;

			if (photoSession == null || !useGravatar && grant == null) {
				image.ToolTip = "Sender photos are off for this mailbox.";
				return;
			}

			if (!image.IsVisible)
				return;

			var stop = photoSession.Token;

			image.ToolTip = "Looking up sender photo...";

			try {
				if (!photos.TryGetValue (address, out var entry) || entry.Expires <= DateTime.UtcNow) {
					await photoSlots.WaitAsync (stop);

					try {
						if (stop.IsCancellationRequested || !image.IsVisible || !Equals (image.Tag, address))
							return;

						if (!photos.TryGetValue (address, out entry) || entry.Expires <= DateTime.UtcNow) {
							// Keep active requests shared even when the completed cache is full.
							if (photos.Count >= 256 && photos.FirstOrDefault (pair => pair.Value.Photo.IsCompleted).Key is { } oldest)
								photos.Remove (oldest);

							photos[address] = entry = (LookupPhotoAsync (grant, address.Address, useGravatar, stop), DateTime.UtcNow.AddMinutes (15));
						}

						await entry.Photo;
					} finally {
						photoSlots.Release ();
					}
				}

				var result = await entry.Photo;

				if (!stop.IsCancellationRequested && image.IsVisible && Equals (image.Tag, address)) {
					image.Source = result.Source;
					image.ToolTip = result.Status;
				}
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// The user changed the photo permissions while this badge was waiting.
			}
		}

		static async Task<string> RefreshPhotoTokenAsync (PhotoGrant grant, CancellationToken cancellationToken)
		{
			var result = await AccountSignIn.PhotoAccessAsync (grant.Account, grant.Directory, grant.Credential, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			grant.Book.SetPhotoGrant (grant.Account.Id, result.Credential, grant.Directory);
			grant.Credential = result.Credential;
			grant.Expires = result.Expires;

			return grant.Token = result.Token;
		}

		static async Task<PhotoResult> LookupPhotoAsync (PhotoGrant? grant, string address, bool fallback, CancellationToken cancellationToken)
		{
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

				if (await ProviderPhotoApi.FetchAsync (grant.Account.Provider, address, token, grant.Directory, cancellationToken).ConfigureAwait (false) is { } bytes) {
					using var stream = new MemoryStream (bytes, false);
					return new PhotoResult (DecodePhoto (stream), $"Photo from {provider}.");
				}

				status = $"{provider} has no matching photo.";
			} catch (Exception ex) when (MailWindow.IsConnectionError (ex) ||
				ex is JsonException or InvalidJwtException or COMException) {
				cancellationToken.ThrowIfCancellationRequested ();

				Trace.TraceWarning ("{0} photo lookup failed ({1}).", provider, ex.GetType ().Name);
				status = $"{provider} photo lookup failed. Check the account's photo permissions.";
			}

			cancellationToken.ThrowIfCancellationRequested ();

			if (!fallback)
				return new PhotoResult (null, status);

			var photo = await LoadPhotoAsync (address, cancellationToken).ConfigureAwait (false);

			return photo with { Status = status + " " + photo.Status };
		}

		static BitmapImage DecodePhoto (Stream stream)
		{
			var image = new BitmapImage ();

			image.BeginInit ();
			image.CacheOption = BitmapCacheOption.OnLoad;
			image.DecodePixelWidth = 64;
			image.DecodePixelHeight = 64;
			image.StreamSource = stream;
			image.EndInit ();
			image.Freeze ();

			return image;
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
			} catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or FormatException or NotSupportedException or COMException ||
				ex is OperationCanceledException && !cancellationToken.IsCancellationRequested) {
				Trace.TraceWarning ("Cannot load Gravatar photo ({0}).", ex.GetType ().Name);

				return new PhotoResult (null, "Could not download or display the Gravatar photo.");
			}
		}
	}
}
