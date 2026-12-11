// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays message headers, body content, and attachments.
	/// </summary>
	/// <remarks>
	/// The embedded browser requests the current document at a per-message address.
	/// The view serves that document and permitted image resources rather than navigating
	/// the browser to the sender's site.
	/// </remarks>
	public partial class MessageReaderView : UserControl
	{
		const string Policy = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
		readonly HashSet<string> trusted = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
		IReadOnlyDictionary<string, Uri>? remote;
		Dictionary<string, ReaderImage>? images;
		CancellationTokenSource? loadingImages;
		Func<Task<Stream>>? attachmentSource;
		ActionTiming? rendering;
		Task? initialization;
		ulong navigation;
		byte[]? document;
		bool plainText;
		string? address;
		int remoteBytes;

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
		/// Gets whether the reader is displaying the document rather than loading it or showing a notice.
		/// </summary>
		/// <value>True when the current message document is shown; a header preview alone does not qualify.</value>
		internal bool IsDocumentVisible {
			get {
				return Browser.Visibility == Visibility.Visible && address != null;
			}
		}

		/// <summary>
		/// Creates the reading pane and configures its embedded browser to use a dedicated local profile.
		/// </summary>
		/// <remarks>
		/// Browser warm-up starts on load, and the reader restores its list of trusted image hosts.
		/// </remarks>
		public MessageReaderView ()
		{
			InitializeComponent ();

			Browser.CreationProperties = new CoreWebView2CreationProperties {
				UserDataFolder = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "ReaderWebView")
			};

			Browser.AllowExternalDrop = false;
			Loaded += WarmBrowser;

			trusted.UnionWith (Preferences.User.Get<string[]> ("trustedImageHosts") ?? []);
		}

		void Reset (string text)
		{
			rendering?.Mark ("superseded");
			rendering = null;
			address = null;
			loadingImages?.Cancel ();
			loadingImages = null;
			remote = null;
			remoteBytes = 0;
			ImageActions.Visibility = Visibility.Collapsed;
			ImageActions.IsEnabled = true;
			ImageStatus.Text = "";
			document = null;
			plainText = false;
			images = null;
			Browser.Visibility = Visibility.Hidden;
			EmptyState.Visibility = Visibility.Collapsed;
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
			EmptyState.Visibility = Visibility.Visible;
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
			Subject.Text = Headers.Text = "";
			ReaderAvatar.Visibility = Visibility.Collapsed;
			ReaderAvatar.Content = null;
			Reset (text);
		}

		void ShowHeaders (MessageHeaders fields)
		{
			Subject.Text = fields.Subject;
			ReaderAvatar.Content = fields;
			ReaderAvatar.Visibility = string.IsNullOrWhiteSpace (fields.From) ? Visibility.Collapsed : Visibility.Visible;
			Headers.Inlines.Clear ();

			foreach (var (label, value) in fields.Details) {
				if (Headers.Inlines.Count != 0)
					Headers.Inlines.Add (new LineBreak ());

				Headers.Inlines.Add (new Bold (new Run (label + ":")));
				Headers.Inlines.Add (new Run (" " + value));
			}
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

		async void WarmBrowser (object sender, RoutedEventArgs e)
		{
			Loaded -= WarmBrowser;

			await Dispatcher.Yield (DispatcherPriority.Background);

			if (!IsLoaded)
				return;

			try {
				await EnsureBrowserAsync ();
			} catch (Exception ex) when (IsBrowserError (ex)) {
				Trace.TraceWarning ("DoodleMail reader warm-up failed: {0}", ex.Message);
			}
		}

		static bool IsBrowserError (Exception ex)
		{
			return ex is WebView2RuntimeNotFoundException or COMException or InvalidOperationException or UnauthorizedAccessException;
		}

		async Task EnsureBrowserAsync ()
		{
			var attempt = initialization ??= InitializeBrowserAsync ();

			try {
				await attempt;
			} finally {
				if (!attempt.IsCompletedSuccessfully && initialization == attempt)
					initialization = null;
			}
		}

		async Task InitializeBrowserAsync ()
		{
			using var timing = ActionTiming.Begin ("reader.initialize");

			await Browser.EnsureCoreWebView2Async ();

			var core = Browser.CoreWebView2;
			core.Settings.IsScriptEnabled = false;
			core.Settings.IsWebMessageEnabled = false;
			core.Settings.AreHostObjectsAllowed = false;
			core.Settings.AreDevToolsEnabled = false;
			core.Settings.AreDefaultContextMenusEnabled = false;
			core.Settings.AreBrowserAcceleratorKeysEnabled = false;
			core.NewWindowRequested += (_, e) => e.Handled = true;
			core.DownloadStarting += (_, e) => e.Cancel = true;
			core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
			core.NavigationStarting += (_, e) => {
				if (e.Uri != address)
					e.Cancel = true;
				else
					navigation = e.NavigationId;
			};
			core.DOMContentLoaded += (_, e) => {
				if (address != null && e.NavigationId == navigation && core.Source == address)
					ShowDocument ();
			};
			core.NavigationCompleted += (_, e) => {
				if (address == null || e.NavigationId != navigation || core.Source != address)
					return;

				if (e.IsSuccess) {
					ShowDocument ();
				} else {
					rendering?.Mark ("render-failed");
					rendering = null;
					Reset ($"Cannot display message: {e.WebErrorStatus}");
				}

			};
			core.AddWebResourceRequestedFilter ("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
			core.WebResourceRequested += (_, e) => {
				if (e.ResourceContext == CoreWebView2WebResourceContext.Image && address != null && images != null &&
					e.Request.Uri.StartsWith (address, StringComparison.Ordinal) && images.TryGetValue (e.Request.Uri[address.Length..], out var image)) {
					e.Response = core.Environment.CreateWebResourceResponse (new MemoryStream (image.Bytes, false), 200, "OK",
						"Content-Type: " + image.MimeType + "\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");

					return;
				}

				bool allowed = e.ResourceContext == CoreWebView2WebResourceContext.Document && e.Request.Uri == address && document != null;

				e.Response = allowed ? core.Environment.CreateWebResourceResponse (new MemoryStream (document!, false), 200, "OK",
					"Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Security-Policy: " + Policy) :
					core.Environment.CreateWebResourceResponse (null, 403, "Blocked", "");
			};
		}

		/// <summary>
		/// Updates a displayed plain-text document when the reading pane's theme changes.
		/// </summary>
		/// <param name="e">The WPF property change.</param>
		protected override void OnPropertyChanged (DependencyPropertyChangedEventArgs e)
		{
			base.OnPropertyChanged (e);

			if (e.Property == BackgroundProperty && plainText && Browser?.CoreWebView2 != null)
				UpdateBrowserColors ();
		}

		void UpdateBrowserColors ()
		{
			var scheme = CoreWebView2PreferredColorScheme.Auto;

			if (plainText && !SystemParameters.HighContrast)
				scheme = Background is SolidColorBrush { Color.R: < 128 } ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;

			Browser.CoreWebView2.Profile.PreferredColorScheme = scheme;
		}

		void ShowDocument ()
		{
			Notice.Text = "";
			Browser.Visibility = Visibility.Visible;
			if (rendering != null) {
				rendering.Mark ("visible");
				rendering = null;
				DocumentShown?.Invoke ();
			}
		}

		void OnAttachmentMenu (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageReaderView.AttachmentMenu");

			if (sender is not Button { DataContext: ReaderAttachment attachment } button || attachmentSource == null)
				return;

			var source = attachmentSource;
			var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
			var save = new MenuItem { Header = "_Save as..." };

			save.Click += async (_, _) => {
				using var timing = ActionTiming.Begin ("attachment.save");
				var owner = Window.GetWindow (this);
				var dialog = new SaveFileDialog { Title = "Save attachment as", FileName = attachment.Name,
					Filter = "All files (*.*)|*.*", AddExtension = false, OverwritePrompt = true };

				try {
					if (dialog.ShowDialog (owner) != true)
						return;

					string destination = dialog.FileName;
					using var stream = await source ();

					await Task.Run (() => attachment.Save (stream, destination));
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or
					InvalidOperationException or NotSupportedException or SqliteException) {
					MessageBox.Show (owner, ex.Message, "Cannot save attachment", MessageBoxButton.OK, MessageBoxImage.Error);
				}
			};

			menu.Items.Add (save);
			menu.IsOpen = true;
		}

		async void OnDownloadImages (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageReaderView.DownloadImages");

			await LoadImagesAsync (true);
		}

		void OnImageMenu (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageReaderView.ImageMenu");

			if (remote == null)
				return;

			var current = remote;
			var menu = new ContextMenu { PlacementTarget = (Button) sender, Placement = PlacementMode.Bottom };

			foreach (var host in remote.Values.Select (u => u.IdnHost).Distinct (StringComparer.OrdinalIgnoreCase).Order ()) {
				var item = new MenuItem { Header = $"Always allow images from {host}", IsCheckable = true, IsChecked = trusted.Contains (host) };

				item.Click += async (_, _) => {
					using var timing = ActionTiming.Begin ("images.change-permission");

					if (current != remote)
						return;

					var next = new HashSet<string> (trusted, trusted.Comparer);

					if (item.IsChecked)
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

					if (item.IsChecked)
						await LoadImagesAsync (false);
				};

				menu.Items.Add (item);
			}

			menu.IsOpen = true;
		}

		async Task LoadImagesAsync (bool once)
		{
			if (remote == null || images == null || loadingImages != null)
				return;

			var pending = remote.Where (p => !images.ContainsKey (p.Key) && (once || trusted.Contains (p.Value.IdnHost))).ToArray ();

			if (pending.Length == 0)
				return;

			using var stop = new CancellationTokenSource ();
			int failed = 0, loaded = 0;

			loadingImages = stop;
			ImageActions.IsEnabled = false;
			ImageStatus.Text = "Downloading images...";

			try {
				foreach (var (key, uri) in pending) {
					try {
						if (remoteBytes >= 24 * 1024 * 1024) {
							failed = pending.Length - loaded;
							break;
						}

						var image = await RemoteImageDownload.FetchAsync (uri, stop.Token);
						stop.Token.ThrowIfCancellationRequested ();

						if (image.Bytes.Length > 24 * 1024 * 1024 - remoteBytes) {
							failed++;
							continue;
						}

						images.Add (key, image);
						remoteBytes += image.Bytes.Length;
						loaded++;
					} catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidDataException) {
						stop.Token.ThrowIfCancellationRequested ();
						failed++;
					}
				}

				if (loaded != 0 && address != null)
					Browser.CoreWebView2.Navigate (address = $"https://doodlemail-reader.invalid/{Guid.NewGuid ():N}/");

				ImageStatus.Text = failed == 0 ? "" : $"{failed} remote image(s) could not be loaded.";
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			} catch (Exception ex) when (ex is InvalidOperationException or COMException) {
				ImageStatus.Text = "Cannot display downloaded images: " + ex.Message;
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
		/// A selection obtained after navigation to another message is discarded.
		/// </remarks>
		/// <returns>A task yielding the selection, or null if the current document was unavailable or changed.</returns>
		internal async Task<string?> SelectedTextAsync ()
		{
			var core = Browser.CoreWebView2;

			if (core == null || !CanPrint)
				return null;

			var current = address;
			var json = await core.ExecuteScriptAsync ("window.getSelection().toString()");

			return address == current ? JsonSerializer.Deserialize<string> (json) : null;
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
		/// A hidden browser or a browser still showing the previous address is not ready to print.
		/// </remarks>
		/// <value>True when the visible browser's source matches the current message address.</value>
		internal bool CanPrint {
			get {
				return Browser.Visibility == Visibility.Visible && address != null && Browser.CoreWebView2?.Source == address;
			}
		}

		/// <summary>
		/// Opens the system print dialog for the displayed message.
		/// </summary>
		/// <remarks>
		/// Printing uses the rendered document rather than the original MIME stream.
		/// </remarks>
		/// <exception cref="InvalidOperationException">
		/// The current document is not ready to print.
		/// </exception>
		internal void Print ()
		{
			if (!CanPrint)
				throw new InvalidOperationException ("The message is not ready to print.");

			Browser.CoreWebView2.ShowPrintUI (CoreWebView2PrintDialogKind.System);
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
		internal async Task SaveMessageAsync (Window owner)
		{
			var source = attachmentSource ?? throw new InvalidOperationException ("The message is not ready to save.");
			var dialog = new SaveFileDialog { Title = "Save message as", FileName = ReaderAttachment.MessageFileName (Subject.Text),
				DefaultExt = ".eml", Filter = "Email messages (*.eml)|*.eml", OverwritePrompt = true };

			if (dialog.ShowDialog (owner) != true)
				return;

			string destination = dialog.FileName;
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

			var current = address = $"https://doodlemail-reader.invalid/{Guid.NewGuid ():N}/";

			document = Encoding.UTF8.GetBytes (content.Html);
			plainText = content.IsPlainText;
			images = new Dictionary<string, ReaderImage> (content.Images);
			remote = content.RemoteImages;

			try {
				await EnsureBrowserAsync ();

				if (current == address) {
					UpdateBrowserColors ();
					timing.Mark ("navigate");
					Browser.CoreWebView2.Navigate (current);
					ImageActions.Visibility = remote.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
					await LoadImagesAsync (false);
				}
			} catch (Exception ex) when (IsBrowserError (ex)) {
				if (current == address) {
					timing.Mark ("render-failed");
					rendering = null;
					Reset ($"Cannot start the WebView2 message reader: {ex.Message}");
				}
			}
		}
	}
}
