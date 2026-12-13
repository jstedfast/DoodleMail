// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DoodleMail.Desktop.Web;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays message headers, body content, and attachments.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The embedded Chromium browser (<see cref="HtmlView"/>) requests the current document at a per-message address.
	/// The view serves that document and permitted image resources from memory rather than navigating the browser to
	/// the sender's site; every other request, including link clicks, is refused.
	/// </para>
	/// <para>
	/// Page scripts stay disabled, and the served document also carries a restrictive Content-Security-Policy as a
	/// second line of defense. Reading the selection still works because <see cref="HtmlView.EvaluateAsync{T}"/> runs
	/// host script through Chromium's V8 context, which neither the page setting nor the page policy restricts.
	/// </para>
	/// </remarks>
	public partial class MessageReaderView : UserControl
	{
		/// <summary>
		/// The page policy. CSP delivered in a meta element cannot express <c>frame-ancestors</c>; the reader is never framed.
		/// </summary>
		const string Policy = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";
		const string DarkClass = "doodlemail-dark";
		readonly HashSet<string> trusted = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
		readonly HtmlView? browser;
		readonly string? browserError;
		IReadOnlyDictionary<string, Uri>? remote;
		Dictionary<string, ReaderImage>? images;
		CancellationTokenSource? loadingImages;
		Func<Task<Stream>>? attachmentSource;
		ActionTiming? rendering;
		volatile ReaderPage? page;
		string? html;
		bool plainText;
		bool documentVisible;
		int zoomPercent = 100;
		string? address;
		string? loadedAddress;
		int remoteBytes;

		/// <summary>
		/// The document and images served at one reader address.
		/// </summary>
		/// <remarks>
		/// Chromium asks for resources on its own threads, so the UI thread publishes each page as a whole, immutable
		/// snapshot in <see cref="page"/> and never mutates a published one.
		/// </remarks>
		/// <param name="Address">The unique address the document is served at.</param>
		/// <param name="Document">The UTF-8 document bytes.</param>
		/// <param name="Images">Embedded and downloaded images, keyed by their path below <paramref name="Address"/>.</param>
		sealed record ReaderPage (string Address, byte[] Document, IReadOnlyDictionary<string, ReaderImage> Images);

		/// <summary>
		/// Signals a change in the availability of the original message.
		/// </summary>
		/// <remarks>
		/// The host can reevaluate message actions when the reader shows a preview, notice, or full message.
		/// </remarks>
		internal event Action? OriginalChanged;

		/// <summary>
		/// Signals that the current message body is visible for the first time, not just its preview.
		/// </summary>
		internal event Action? DocumentShown;

		/// <summary>
		/// Notifies print controls when the reader hides, navigates, or finishes loading a document.
		/// </summary>
		internal event Action? PrintAvailabilityChanged;

		/// <summary>
		/// Gets whether the reader is displaying the document rather than loading it or showing a notice.
		/// </summary>
		/// <value>True when the current message document is shown; a header preview alone does not qualify.</value>
		internal bool IsDocumentVisible {
			get {
				return documentVisible && address != null;
			}
		}

		/// <summary>
		/// Creates the reading pane and its locked-down embedded browser.
		/// </summary>
		/// <remarks>
		/// The browser is created immediately and placed (invisibly) in the visual tree, so Chromium warms up as soon as
		/// the main window shows rather than when the first message opens. The reader also restores its list of trusted
		/// image hosts. If Chromium cannot be loaded, messages show a notice instead of their body.
		/// </remarks>
		public MessageReaderView ()
		{
			InitializeComponent ();

			try {
				browser = new HtmlView (enableScripts: false, enableContextMenu: false) {
					ResourceRequested = Serve,
					NavigationStarting = AllowNavigation,
				};
				browser.DocumentLoaded += OnDocumentLoaded;
				BrowserHost.Child = browser;
			} catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or InvalidOperationException or IOException) {
				Trace.TraceWarning ("DoodleMail reader browser failed to start: {0}", ex.Message);
				browserError = ex.Message;
			}

			trusted.UnionWith (Preferences.User.Get<string[]> ("trustedImageHosts") ?? []);
		}

		void SetDocumentVisible (bool visible)
		{
			// Hidden rather than removed, so the browser keeps its size and the next document renders without a relayout.
			documentVisible = visible;
			BrowserHost.Opacity = visible ? 1 : 0;
			BrowserHost.IsHitTestVisible = visible;
			PrintAvailabilityChanged?.Invoke ();
		}

		void Reset (string text)
		{
			rendering?.Mark ("superseded");
			rendering = null;
			address = null;
			page = null;
			loadingImages?.Cancel ();
			loadingImages = null;
			remote = null;
			remoteBytes = 0;
			ImageActions.IsVisible = false;
			ImageActions.IsEnabled = true;
			ImageStatus.Text = "";
			html = null;
			plainText = false;
			images = null;
			SetDocumentVisible (false);
			EmptyState.IsVisible = false;
			Notice.Text = text;
		}

		/// <summary>
		/// Shows the reading pane's prompt to select a message.
		/// </summary>
		/// <remarks>
		/// Discards the previous message and its actions before displaying the prompt.
		/// </remarks>
		internal void ShowEmpty ()
		{
			ShowNotice ("");
			EmptyState.IsVisible = true;
		}

		/// <summary>
		/// Replaces the current message with a status notice.
		/// </summary>
		/// <remarks>
		/// Clears headers, attachments, and the original source so actions cannot target the previous message.
		/// </remarks>
		/// <param name="text">Status text shown in place of the document.</param>
		internal void ShowNotice (string text)
		{
			Attachments.ItemsSource = null;
			attachmentSource = null;
			OriginalChanged?.Invoke ();
			Subject.Text = "";
			Headers.Inlines = null;
			Headers.Text = "";
			ReaderAvatar.IsVisible = false;
			ReaderAvatar.Content = null;
			Reset (text);
		}

		void ShowHeaders (MessageHeaders fields)
		{
			var inlines = new InlineCollection ();

			Subject.Text = fields.Subject;
			ReaderAvatar.Content = fields;
			ReaderAvatar.IsVisible = !string.IsNullOrWhiteSpace (fields.From);

			foreach (var (label, value) in fields.Details) {
				if (inlines.Count != 0)
					inlines.Add (new LineBreak ());

				inlines.Add (new Bold { Inlines = { new Run (label + ":") } });
				inlines.Add (new Run (" " + value));
			}

			Headers.Text = null;
			Headers.Inlines = inlines;
		}

		/// <summary>
		/// Shows cached message headers while the full document loads.
		/// </summary>
		/// <remarks>
		/// The snippet is displayed when available; attachments and the original source are not yet available.
		/// </remarks>
		/// <param name="summary">Inbox summary with headers and optional preview text.</param>
		internal void ShowPreview (InboxRow summary)
		{
			Attachments.ItemsSource = null;
			attachmentSource = null;

			ShowHeaders (summary.Headers);

			OriginalChanged?.Invoke ();

			Reset (string.IsNullOrEmpty (summary.Preview) ? "Loading message..." : summary.Preview + "\n\nLoading message...");
		}

		/// <summary>
		/// Serves the current document and its images to Chromium, blocking everything else.
		/// </summary>
		/// <remarks>
		/// Runs on a Chromium thread and therefore reads only the published <see cref="page"/> snapshot.
		/// A <see langword="null"/> result makes <see cref="HtmlView"/> answer with HTTP 403.
		/// </remarks>
		HtmlResource? Serve (HtmlResourceRequest request)
		{
			var current = page;

			if (current == null)
				return null;

			if (request.Kind == HtmlResourceKind.Image && request.Url.StartsWith (current.Address, StringComparison.Ordinal) &&
				current.Images.TryGetValue (request.Url[current.Address.Length..], out var image))
				return new HtmlResource (image.Bytes, image.MimeType);

			if (request.Kind == HtmlResourceKind.Document && request.Url == current.Address)
				return new HtmlResource (current.Document, "text/html");

			return null;
		}

		/// <summary>
		/// Permits only the navigation to the current reader address.
		/// </summary>
		/// <remarks>
		/// Runs on a Chromium thread. Link clicks and popups are refused without opening anything, as in the WebView2 reader.
		/// </remarks>
		bool AllowNavigation (HtmlNavigation navigation)
		{
			return navigation.IsMainFrame && navigation.Url == page?.Address;
		}

		/// <summary>
		/// Gets whether a browser is available for reader zoom.
		/// </summary>
		internal bool SupportsZoom => browser != null;

		/// <summary>
		/// Gets or sets the reader magnification as a percentage. It applies to each new document without changing its MIME content.
		/// </summary>
		internal int ZoomPercent {
			get => zoomPercent;
			set {
				zoomPercent = value;
				if (browser != null && CanPrint)
					browser.ZoomLevel = Math.Log (value / 100d, 1.2);
			}
		}

		void OnDocumentLoaded (object? sender, string url)
		{
			loadedAddress = url;

			if (address != null && url == address) {
				browser!.ZoomLevel = Math.Log (zoomPercent / 100d, 1.2);
				ShowDocument ();
			} else {
				PrintAvailabilityChanged?.Invoke ();
			}
		}

		/// <summary>
		/// Re-renders a displayed plain-text document when the reading pane's background changes.
		/// </summary>
		/// <remarks>
		/// Plain-text mail follows the reader's light or dark background. Chromium offers no per-browser color scheme,
		/// so the document is served again, under a new address, with the matching scheme.
		/// </remarks>
		/// <param name="change">The Avalonia property change.</param>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);

			if (change.Property == BackgroundProperty && plainText && address != null && browser != null && loadingImages == null)
				Navigate ();
		}

		bool IsDark ()
		{
			return plainText && !SystemTheme.HighContrast && Background is ISolidColorBrush { Color.R: < 128 };
		}

		/// <summary>
		/// Wraps the message HTML with the page policy and color scheme for one address.
		/// </summary>
		/// <remarks>
		/// Plain text follows the reader background; authored HTML keeps Chromium's default scheme, which is what the
		/// WebView2 reader's automatic scheme amounted to.
		/// </remarks>
		byte[] BuildDocument (string body)
		{
			var builder = new StringBuilder ();
			bool dark = IsDark ();

			if (body.StartsWith ("<!doctype html>", StringComparison.OrdinalIgnoreCase))
				body = body["<!doctype html>".Length..];

			builder.Append ("<!doctype html><html");

			if (dark)
				builder.Append (" class=\"").Append (DarkClass).Append ('"');

			builder.Append ("><head><meta charset=utf-8><meta http-equiv=\"Content-Security-Policy\" content=\"").Append (Policy).Append ("\">");

			if (plainText)
				builder.Append ("<meta name=\"color-scheme\" content=\"").Append (dark ? "dark" : "light").Append ("\">");

			builder.Append ("<style>:root{scrollbar-width:thin}</style>");
			builder.Append (body);

			return Encoding.UTF8.GetBytes (builder.ToString ());
		}

		/// <summary>
		/// Publishes the current document and images under a fresh address and starts loading it.
		/// </summary>
		/// <remarks>
		/// A fresh address per load means a load that completes for a superseded address is recognized as stale.
		/// </remarks>
		void Navigate ()
		{
			var current = address = $"https://doodlemail-reader.invalid/{Guid.NewGuid ():N}/";

			page = new ReaderPage (current, BuildDocument (html!), new Dictionary<string, ReaderImage> (images!));
			PrintAvailabilityChanged?.Invoke ();
			browser!.Navigate (current);
		}

		void ShowDocument ()
		{
			Notice.Text = "";
			SetDocumentVisible (true);
			if (rendering != null) {
				rendering.Mark ("visible");
				rendering = null;
				DocumentShown?.Invoke ();
			}
		}

		void OnAttachmentMenu (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageReaderView.AttachmentMenu");

			if (sender is not Button { DataContext: ReaderAttachment attachment } button || attachmentSource == null)
				return;

			var source = attachmentSource;
			var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
			var save = new MenuItem { Header = "_Save as..." };

			save.Click += async (_, _) => {
				using var timing = ActionTiming.Begin ("attachment.save");
				var owner = TopLevel.GetTopLevel (this) as Window;

				try {
					var file = await TopLevel.GetTopLevel (this)!.StorageProvider.SaveFilePickerAsync (new FilePickerSaveOptions {
						Title = "Save attachment as",
						SuggestedFileName = attachment.Name,
						ShowOverwritePrompt = true,
						FileTypeChoices = [new FilePickerFileType ("All files") { Patterns = ["*"] }],
					});

					if (file == null)
						return;

					string destination = file.TryGetLocalPath () ?? throw new NotSupportedException ("The selected location is not a local file.");
					using var stream = await source ();

					await Task.Run (() => attachment.Save (stream, destination));
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or
					InvalidOperationException or NotSupportedException or SqliteException) {
					await MessageBox.ShowAsync (owner, ex.Message, "Cannot save attachment", MessageBoxButton.OK, MessageBoxImage.Error);
				}
			};

			menu.Items.Add (save);
			menu.Open (button);
		}

		async void OnDownloadImages (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageReaderView.DownloadImages");

			await LoadImagesAsync (true);
		}

		void OnImageMenu (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageReaderView.ImageMenu");

			if (remote == null || sender is not Button button)
				return;

			var current = remote;
			var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };

			foreach (var host in remote.Values.Select (u => u.IdnHost).Distinct (StringComparer.OrdinalIgnoreCase).Order ()) {
				var item = new MenuItem { Header = $"Always allow images from {host}", ToggleType = MenuItemToggleType.CheckBox, IsChecked = trusted.Contains (host) };

				item.Click += async (_, _) => {
					using var timing = ActionTiming.Begin ("images.change-permission");

					if (current != remote)
						return;

					// Decide from the stored permission rather than the item's state, which the menu may already have toggled.
					bool allow = !trusted.Contains (host);
					var next = new HashSet<string> (trusted, trusted.Comparer);

					if (allow)
						next.Add (host);
					else
						next.Remove (host);

					try {
						Preferences.User.Set ("trustedImageHosts", next.Order ().ToArray ());
					} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
						ImageStatus.Text = "Cannot save image permission: " + ex.Message;

						return;
					}

					trusted.Clear ();
					trusted.UnionWith (next);
					item.IsChecked = allow;

					if (allow)
						await LoadImagesAsync (false);
				};

				menu.Items.Add (item);
			}

			menu.Open (button);
		}

		static string ImageFailureReason (Exception error)
		{
			return error switch {
				HttpRequestException { StatusCode: { } status } when (int) status is >= 300 and < 400 => $"redirect not followed (HTTP {(int) status})",
				HttpRequestException { StatusCode: { } status } => $"HTTP {(int) status}",
				HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "secure connection failed",
				HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "host name lookup failed",
				HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => "image exceeds the download limit",
				OperationCanceledException => "request timed out",
				InvalidDataException => "unsupported image format",
				IOException => "response could not be read",
				_ => "request blocked or connection failed"
			};
		}

		async Task LoadImagesAsync (bool once)
		{
			if (remote == null || images == null || loadingImages != null)
				return;

			var pending = remote.Where (p => !images.ContainsKey (p.Key) && (once || trusted.Contains (p.Value.IdnHost))).ToArray ();

			if (pending.Length == 0)
				return;

			using var stop = new CancellationTokenSource ();
			var trustedHosts = once ? null : new HashSet<string> (trusted, trusted.Comparer);
			var reasons = new HashSet<string> (StringComparer.Ordinal);
			const string messageLimit = "24 MiB per-message image limit reached";
			int failed = 0, loaded = 0;

			loadingImages = stop;
			ImageActions.IsEnabled = false;
			ImageStatus.Text = "Downloading images...";

			try {
				foreach (var (key, uri) in pending) {
					try {
						if (remoteBytes >= 24 * 1024 * 1024) {
							reasons.Add (messageLimit);
							failed = pending.Length - loaded;
							break;
						}

						var image = await RemoteImageDownload.FetchAsync (uri, trustedHosts, stop.Token);
						stop.Token.ThrowIfCancellationRequested ();

						if (image.Bytes.Length > 24 * 1024 * 1024 - remoteBytes) {
							reasons.Add (messageLimit);
							failed++;
							continue;
						}

						images.Add (key, image);
						remoteBytes += image.Bytes.Length;
						loaded++;
					} catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidDataException) {
						stop.Token.ThrowIfCancellationRequested ();
						reasons.Add (ImageFailureReason (ex));
						failed++;
					}
				}

				// The page snapshot is immutable, so downloaded images are shown by serving the document again.
				if (loaded != 0 && address != null)
					Navigate ();

				ImageStatus.Text = failed == 0 ? "" :
					$"{failed} remote {(failed == 1 ? "image" : "images")} could not be loaded: {string.Join ("; ", reasons.Order ())}.";
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			} finally {
				if (loadingImages == stop) {
					loadingImages = null;
					ImageActions.IsEnabled = true;
				}
			}
		}

		/// <summary>
		/// Gets the factory for opening the displayed message's original bytes.
		/// </summary>
		/// <remarks>
		/// A preview or status notice has no original stream to open.
		/// </remarks>
		/// <value>An asynchronous stream factory, or null when no original is available.</value>
		internal Func<Task<Stream>>? OriginalSource {
			get {
				return attachmentSource;
			}
		}

		/// <summary>
		/// Reads the selected text from the displayed message.
		/// </summary>
		/// <remarks>
		/// A selection obtained after navigation to another message is discarded. The script runs from the host, which
		/// works although page scripts are disabled.
		/// </remarks>
		/// <returns>A task yielding the selection, or null if the current document was unavailable or changed.</returns>
		internal async Task<string?> SelectedTextAsync ()
		{
			if (browser == null || !CanPrint)
				return null;

			var current = address;
			string? text;

			try {
				text = await browser.EvaluateAsync<string> ("return window.getSelection().toString();");
			} catch (Exception ex) when (ex is not OutOfMemoryException) {
				Trace.TraceWarning ("DoodleMail reader could not read the selection ({0}).", ex.GetType ().Name);
				return null;
			}

			return address == current ? text : null;
		}

		/// <summary>
		/// Gets whether the original message can be saved.
		/// </summary>
		/// <remarks>
		/// Saving requires a source stream factory, not a completed browser navigation.
		/// </remarks>
		/// <value>True if the reader holds an original-message source.</value>
		internal bool CanSave {
			get {
				return attachmentSource != null;
			}
		}

		/// <summary>
		/// Gets whether the browser is displaying the current printable document.
		/// </summary>
		/// <remarks>
		/// A hidden browser, or one whose last completed load was a previous address, is not ready to print.
		/// </remarks>
		/// <value>True when the visible browser has finished loading the current message address.</value>
		internal bool CanPrint {
			get {
				return browser != null && documentVisible && address != null && loadedAddress == address;
			}
		}

		/// <summary>
		/// Prints the displayed message.
		/// </summary>
		/// <remarks>
		/// Printing uses the rendered document rather than the original MIME stream. On Windows Chromium shows the system
		/// print dialog; elsewhere the document is rendered to a temporary PDF and opened in the desktop's default viewer.
		/// </remarks>
		/// <returns>A task yielding <see langword="false"/> if the document could not be handed to the printer or viewer.</returns>
		/// <exception cref="InvalidOperationException">
		/// The current document is not ready to print.
		/// </exception>
		internal Task<bool> PrintAsync ()
		{
			if (!CanPrint)
				throw new InvalidOperationException ("The message is not ready to print.");

			return browser!.PrintAsync ();
		}

		/// <summary>
		/// Prompts for a destination and writes the original message as an EML file.
		/// </summary>
		/// <remarks>
		/// Canceling leaves the destination untouched. The copy is completed in a sibling file before replacing the destination.
		/// </remarks>
		/// <param name="owner">Window that owns the save dialog.</param>
		/// <returns>A task that completes after cancellation or after the original has been saved.</returns>
		/// <exception cref="InvalidOperationException">
		/// No original message source is available.
		/// </exception>
		/// <exception cref="IOException">
		/// The message could not be copied or the destination file could not be replaced.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The chosen location is not a local file.
		/// </exception>
		internal async Task SaveMessageAsync (Window owner)
		{
			var source = attachmentSource ?? throw new InvalidOperationException ("The message is not ready to save.");
			var file = await owner.StorageProvider.SaveFilePickerAsync (new FilePickerSaveOptions {
				Title = "Save message as",
				SuggestedFileName = ReaderAttachment.MessageFileName (Subject.Text ?? ""),
				DefaultExtension = "eml",
				ShowOverwritePrompt = true,
				FileTypeChoices = [new FilePickerFileType ("Email messages") { Patterns = ["*.eml"], MimeTypes = ["message/rfc822"] }],
			});

			if (file == null)
				return;

			string destination = file.TryGetLocalPath () ?? throw new NotSupportedException ("The selected location is not a local file.");
			using var input = await source ();
			string temp = Path.Combine (Path.GetDirectoryName (destination)!, Path.GetRandomFileName ());
			using var output = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);

			try {
				await input.CopyToAsync (output);
				output.Close ();
				File.Move (temp, destination, true);
			} finally {
				output.Close ();
				File.Delete (temp);
			}
		}

		/// <summary>
		/// Shows the message headers, attachments, and rendered document.
		/// </summary>
		/// <remarks>
		/// Each render uses a distinct local address so a superseded navigation cannot display the previous message.
		/// </remarks>
		/// <param name="content">Prepared headers, HTML, images, and attachment metadata.</param>
		/// <param name="openSource">Factory that opens the original message for saving or attachment access.</param>
		/// <param name="timing">Timing context for navigation and rendering.</param>
		internal async void ShowMessage (MessageContent content, Func<Task<Stream>> openSource, ActionTiming timing)
		{
			ShowHeaders (content.Headers);
			Reset ("Loading message...");

			rendering = timing;
			attachmentSource = openSource;
			OriginalChanged?.Invoke ();
			Attachments.ItemsSource = content.Attachments;

			if (browser == null) {
				timing.Mark ("render-failed");
				rendering = null;
				Reset ($"Cannot start the message reader: {browserError}");
				return;
			}

			html = content.Html;
			plainText = content.IsPlainText;
			images = new Dictionary<string, ReaderImage> (content.Images);
			remote = content.RemoteImages;

			timing.Mark ("navigate");
			Navigate ();
			ImageActions.IsVisible = remote.Count != 0;
			await LoadImagesAsync (false);
		}
	}
}
