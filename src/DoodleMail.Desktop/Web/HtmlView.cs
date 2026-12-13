// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Xilium.CefGlue;
using Xilium.CefGlue.Avalonia;
using Xilium.CefGlue.Common.Handlers;

namespace DoodleMail.Desktop.Web {
	/// <summary>
	/// Describes what kind of resource a page asked <see cref="HtmlView.ResourceRequested"/> for.
	/// </summary>
	internal enum HtmlResourceKind
	{
		/// <summary>A top-level or frame document.</summary>
		Document,
		/// <summary>An image, including CSS backgrounds and favicons.</summary>
		Image,
		/// <summary>A style sheet.</summary>
		Stylesheet,
		/// <summary>A script.</summary>
		Script,
		/// <summary>A web font.</summary>
		Font,
		/// <summary>Anything else: media, fetch, XHR, prefetch and so on.</summary>
		Other,
	}

	/// <summary>
	/// A resource request made by the page in an <see cref="HtmlView"/>.
	/// </summary>
	/// <param name="Url">The absolute URL requested.</param>
	/// <param name="Kind">What the page will do with the response.</param>
	internal sealed record HtmlResourceRequest (string Url, HtmlResourceKind Kind);

	/// <summary>
	/// The bytes served for an intercepted <see cref="HtmlResourceRequest"/>.
	/// </summary>
	/// <param name="Content">The response body. The array is read, never modified.</param>
	/// <param name="MimeType">The response media type, such as <c>text/html</c> or <c>image/png</c>.</param>
	/// <param name="Status">The HTTP status reported to the page.</param>
	internal sealed record HtmlResource (byte[] Content, string MimeType, int Status = 200);

	/// <summary>
	/// A navigation the page or the user is about to make in an <see cref="HtmlView"/>.
	/// </summary>
	/// <param name="Url">The destination URL.</param>
	/// <param name="IsMainFrame">Whether the top-level document would be replaced.</param>
	/// <param name="UserGesture">Whether a click or key press started the navigation.</param>
	internal sealed record HtmlNavigation (string Url, bool IsMainFrame, bool UserGesture);

	/// <summary>
	/// A message the page posted with <c>window.chrome.webview.postMessage</c>.
	/// </summary>
	internal sealed class HtmlMessageEventArgs : EventArgs
	{
		/// <summary>
		/// Creates the event data for one posted message.
		/// </summary>
		internal HtmlMessageEventArgs (string payload, bool isJson)
		{
			Payload = payload;
			IsJson = isJson;
		}

		/// <summary>
		/// Gets the posted string, or the JSON serialization of a posted object.
		/// </summary>
		internal string Payload { get; }

		/// <summary>
		/// Gets whether the page posted an object (serialized as JSON) rather than a string.
		/// </summary>
		internal bool IsJson { get; }

		/// <summary>
		/// Returns the posted string, or <see langword="null"/> when the page posted an object.
		/// </summary>
		internal string? TryGetString () => IsJson ? null : Payload;
	}

	/// <summary>
	/// Hosts a locked-down Chromium browser for mail bodies, the emoji picker and the HTML composer.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The browser renders off screen into this control, so it clips, layers and takes keyboard focus like any other
	/// Avalonia element. Window-level tunnelling key handlers see keys before the page does.
	/// </para>
	/// <para>
	/// Popups and downloads are always refused. When <see cref="ResourceRequested"/> is set, every request the page
	/// makes is routed through it and a <see langword="null"/> answer blocks the request with HTTP 403, so nothing
	/// reaches the network unless the owner serves it. <see cref="ResourceRequested"/> and <see cref="NavigationStarting"/>
	/// run on Chromium threads, not the UI thread: they must only read state that the owner publishes atomically.
	/// </para>
	/// <para>
	/// Pages that include <see cref="BridgeScript"/> get a <c>window.chrome.webview</c> object compatible with the
	/// subset of the WebView2 messaging API DoodleMail uses: <c>postMessage</c> raises <see cref="MessageReceived"/>
	/// on the UI thread, and <see cref="PostMessageAsJson"/> raises the page's <c>message</c> listeners.
	/// </para>
	/// </remarks>
	internal sealed class HtmlView : Decorator
	{
		/// <summary>
		/// Script that pages include to talk to the host; see the type remarks.
		/// </summary>
		/// <remarks>
		/// CefGlue binds the host object only after the page starts running, so the shim queues messages until it appears.
		/// </remarks>
		internal const string BridgeScript = """
			(function () {
				if (window.chrome && window.chrome.webview) return;
				var queue = [], listeners = [];
				function flush () {
					if (typeof window.doodlemailHost !== 'object') { setTimeout (flush, 15); return; }
					while (queue.length) { var m = queue.shift (); window.doodlemailHost.post (m[0], m[1]); }
				}
				window.chrome = window.chrome || {};
				window.chrome.webview = {
					postMessage: function (message) {
						queue.push (typeof message === 'string' ? [message, false] : [JSON.stringify (message), true]);
						flush ();
					},
					addEventListener: function (type, listener) { if (type === 'message') listeners.push (listener); },
					removeEventListener: function (type, listener) {
						var i = listeners.indexOf (listener);
						if (type === 'message' && i >= 0) listeners.splice (i, 1);
					},
					__receive: function (data) {
						listeners.slice ().forEach (function (l) { l ({ data: data }); });
					}
				};
			}) ();
			""";

		readonly AvaloniaCefBrowser browser;
		CefBrowser? native;

		/// <summary>
		/// Creates a browser with scripts disabled and no default context menu.
		/// </summary>
		/// <param name="enableScripts">Whether page scripts may run. Mail bodies keep scripts off.</param>
		/// <param name="enableContextMenu">Whether Chromium's own context menu (cut, copy, paste, spelling) is shown.</param>
		/// <param name="transparentCanvas">Whether unpainted areas show the host surface instead of opaque white.</param>
		internal HtmlView (bool enableScripts = false, bool enableContextMenu = false, bool transparentCanvas = false)
		{
			browser = new AvaloniaCefBrowser ();
			browser.Settings.JavaScript = enableScripts ? CefState.Enabled : CefState.Disabled;
			browser.Settings.JavaScriptAccessClipboard = CefState.Disabled;
			browser.Settings.JavaScriptCloseWindows = CefState.Disabled;
			browser.Settings.LocalStorage = CefState.Disabled;
			browser.Settings.Databases = CefState.Disabled;
			browser.Settings.WebGL = CefState.Disabled;
			// Keep received mail opaque: authors may specify dark text without a background.
			browser.Settings.BackgroundColor = transparentCanvas ? new CefColor (0, 0, 0, 0) : new CefColor (255, 255, 255, 255);
			browser.RequestHandler = new RequestFilter (this);
			browser.LifeSpanHandler = new LifeSpan (this);
			browser.ContextMenuHandler = new MenuFilter (enableContextMenu);
			browser.DownloadHandler = new RefuseDownloads ();
			browser.LoadEnd += OnLoadEnd;
			browser.Focusable = true;
			browser.KeyDown += OnBrowserKeyDown;
			browser.AddHandler (TextInputEvent, OnBrowserTextInput, RoutingStrategies.Tunnel);
			if (enableScripts)
				browser.RegisterJavascriptObject (new Bridge (this), "doodlemailHost");

			Child = browser;
		}

		/// <summary>
		/// Serves or blocks each request the page makes; see the type remarks for threading.
		/// </summary>
		internal Func<HtmlResourceRequest, HtmlResource?>? ResourceRequested { get; set; }

		/// <summary>
		/// Decides whether a navigation may proceed; return <see langword="false"/> to cancel it.
		/// </summary>
		/// <remarks>
		/// Runs on a Chromium thread. Navigations started by <see cref="Navigate"/> are also offered to the filter.
		/// </remarks>
		internal Func<HtmlNavigation, bool>? NavigationStarting { get; set; }

		/// <summary>
		/// Raised on the UI thread when the top-level document has finished loading.
		/// </summary>
		/// <remarks>
		/// The argument is the URL that finished loading; compare it with the URL passed to <see cref="Navigate"/>
		/// to ignore a stale load that completes after a newer navigation started.
		/// </remarks>
		internal event EventHandler<string>? DocumentLoaded;

		/// <summary>
		/// Raised on the UI thread for each <c>window.chrome.webview.postMessage</c> call; see <see cref="BridgeScript"/>.
		/// </summary>
		internal event EventHandler<HtmlMessageEventArgs>? MessageReceived;

		/// <summary>
		/// Gets the URL of the current or pending top-level document.
		/// </summary>
		internal string? Address => browser.Address;

		/// <summary>
		/// Gets or sets the Chromium zoom level, where 0 is 100% and each step is a factor of 1.2.
		/// </summary>
		internal double ZoomLevel {
			get => browser.ZoomLevel;
			set => browser.ZoomLevel = value;
		}

		/// <summary>
		/// Starts loading a URL in the top-level frame.
		/// </summary>
		internal void Navigate (string url)
		{
			browser.Address = url;
		}

		/// <summary>
		/// Runs a script in the top-level frame without waiting for it.
		/// </summary>
		internal void ExecuteScript (string script)
		{
			browser.ExecuteJavaScript (script);
		}

		/// <summary>
		/// Runs a script body in the top-level frame and returns the value of its <c>return</c> statement.
		/// </summary>
		/// <remarks>
		/// The script is wrapped in a function, so it must use <c>return</c>. Strings, numbers, booleans, arrays and plain
		/// objects convert to <typeparamref name="T"/>; a script error faults the task.
		/// </remarks>
		internal Task<T> EvaluateAsync<T> (string script, TimeSpan? timeout = null)
		{
			return browser.EvaluateJavaScript<T> (script, timeout: timeout ?? TimeSpan.FromSeconds (10));
		}

		/// <summary>
		/// Delivers a JSON value to the page's <c>window.chrome.webview</c> message listeners.
		/// </summary>
		/// <param name="json">A complete JSON text; listeners receive it parsed, as <c>event.data</c>.</param>
		internal void PostMessageAsJson (string json)
		{
			// Validate rather than splice arbitrary text into a script.
			using (JsonDocument.Parse (json)) { }

			browser.ExecuteJavaScript ("window.chrome && window.chrome.webview && window.chrome.webview.__receive(" + json + ");");
		}

		/// <summary>
		/// Gives keyboard focus to the page.
		/// </summary>
		internal void FocusPage ()
		{
			browser.Focus ();
		}

		/// <summary>
		/// Prints the current document.
		/// </summary>
		/// <remarks>
		/// On Windows Chromium shows the system print dialog. Elsewhere CEF has no print dialog of its own, so the document
		/// is rendered to a temporary PDF and opened with the desktop's default viewer, from which the user prints.
		/// </remarks>
		/// <returns><see langword="false"/> if the browser is not ready or the PDF could not be produced.</returns>
		internal async Task<bool> PrintAsync ()
		{
			if (native == null)
				return false;

			if (OperatingSystem.IsWindows ()) {
				native.GetHost ().Print ();
				return true;
			}

			var path = Path.Combine (Path.GetTempPath (), "DoodleMail-print-" + Guid.NewGuid ().ToString ("N") + ".pdf");

			if (!await SavePdfAsync (path))
				return false;

			DesktopLauncher.Open (path);
			return true;
		}

		/// <summary>
		/// Renders the current document to a PDF file.
		/// </summary>
		internal Task<bool> SavePdfAsync (string path)
		{
			if (native == null)
				return Task.FromResult (false);

			var done = new PdfDone ();

			native.GetHost ().PrintToPdf (path, new CefPdfPrintSettings { PrintBackground = true }, done);
			return done.Task;
		}

		// CefGlue sends Chromium the raw key-down for every key but the character event only from Avalonia's TextInput,
		// which Avalonia never raises for Enter. Chromium's editor inserts paragraphs on the "\r" character event, so
		// without it Enter does nothing in editable pages. Send it here, and drop any "\r" a platform does deliver as
		// text so it is not inserted twice.
		void OnBrowserKeyDown (object? sender, KeyEventArgs e)
		{
			if (e.Handled || e.Key != Key.Enter || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
				return;

			browser.SendKeyEvent (new CefKeyEvent {
				EventType = CefKeyEventType.Char,
				WindowsKeyCode = '\r',
				Character = '\r',
				UnmodifiedCharacter = '\r',
				Modifiers = (e.KeyModifiers & KeyModifiers.Shift) != 0 ? CefEventFlags.ShiftDown : CefEventFlags.None,
			});
		}

		static void OnBrowserTextInput (object? sender, TextInputEventArgs e)
		{
			if (e.Text is "\r" or "\n" or "\r\n")
				e.Handled = true;
		}

		void OnLoadEnd (object sender, Xilium.CefGlue.Common.Events.LoadEndEventArgs e)
		{
			if (!e.Frame.IsMain)
				return;

			var url = e.Frame.Url;

			Dispatcher.UIThread.Post (() => DocumentLoaded?.Invoke (this, url));
		}

		/// <summary>
		/// Releases the Chromium browser when the control leaves the visual tree for good.
		/// </summary>
		/// <remarks>
		/// Owners call this from their window's <c>Closed</c> handler. A disposed view cannot be reused.
		/// </remarks>
		internal void Close ()
		{
			browser.Dispose ();
		}

		static HtmlResourceKind Kind (CefResourceType type) => type switch {
			CefResourceType.MainFrame or CefResourceType.SubFrame => HtmlResourceKind.Document,
			CefResourceType.Image or CefResourceType.Favicon => HtmlResourceKind.Image,
			CefResourceType.Stylesheet => HtmlResourceKind.Stylesheet,
			CefResourceType.Script => HtmlResourceKind.Script,
			CefResourceType.FontResource => HtmlResourceKind.Font,
			_ => HtmlResourceKind.Other,
		};

		/// <summary>
		/// Receives <c>postMessage</c> calls from the page through CefGlue's object binding.
		/// </summary>
		sealed class Bridge
		{
			readonly HtmlView owner;

			internal Bridge (HtmlView owner)
			{
				this.owner = owner;
			}

			/// <summary>
			/// Called by <see cref="BridgeScript"/> on a CefGlue thread; forwards to the UI thread.
			/// </summary>
			public void Post (string payload, bool isJson)
			{
				Dispatcher.UIThread.Post (() => owner.MessageReceived?.Invoke (owner, new HtmlMessageEventArgs (payload, isJson)));
			}
		}

		/// <summary>
		/// Routes navigations and resource requests to the owner's filters.
		/// </summary>
		sealed class RequestFilter : RequestHandler
		{
			readonly HtmlView owner;

			internal RequestFilter (HtmlView owner)
			{
				this.owner = owner;
			}

			/// <summary>
			/// Cancels the navigation when the owner's <see cref="NavigationStarting"/> filter refuses it.
			/// </summary>
			protected override bool OnBeforeBrowse (CefBrowser browser, CefFrame frame, CefRequest request, bool userGesture, bool isRedirect)
			{
				var filter = owner.NavigationStarting;

				return filter != null && !filter (new HtmlNavigation (request.Url, frame.IsMain, userGesture));
			}

			/// <summary>
			/// Supplies a handler that serves from <see cref="ResourceRequested"/>, or none for default network loading.
			/// </summary>
			protected override CefResourceRequestHandler? GetResourceRequestHandler (CefBrowser browser, CefFrame frame, CefRequest request,
				bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
			{
				var serve = owner.ResourceRequested;

				if (serve == null)
					return null;

				disableDefaultHandling = true;
				return new ServeRequest (serve);
			}
		}

		/// <summary>
		/// Serves one request from the owner's callback, blocking it when the callback returns nothing.
		/// </summary>
		sealed class ServeRequest : CefResourceRequestHandler
		{
			readonly Func<HtmlResourceRequest, HtmlResource?> serve;

			internal ServeRequest (Func<HtmlResourceRequest, HtmlResource?> serve)
			{
				this.serve = serve;
			}

			/// <summary>
			/// Returns no cookie filter: served pages never see cookies.
			/// </summary>
			protected override CefCookieAccessFilter? GetCookieAccessFilter (CefBrowser browser, CefFrame frame, CefRequest request) => null;

			/// <summary>
			/// Asks the owner for the bytes and wraps them, or a 403, in a resource handler.
			/// </summary>
			protected override CefResourceHandler GetResourceHandler (CefBrowser browser, CefFrame frame, CefRequest request)
			{
				HtmlResource? resource;

				try {
					resource = serve (new HtmlResourceRequest (request.Url, Kind (request.ResourceType)));
				} catch (Exception ex) {
					Trace.TraceWarning ("HTML resource handler failed ({0}).", ex.GetType ().Name);
					resource = null;
				}

				resource ??= new HtmlResource ([], "text/plain", 403);

				return new DefaultResourceHandler {
					Response = new MemoryStream (resource.Content, false),
					MimeType = resource.MimeType,
					Status = resource.Status,
					StatusText = resource.Status == 200 ? "OK" : "Blocked",
				};
			}
		}

		/// <summary>
		/// Captures the native browser for printing and refuses every popup window.
		/// </summary>
		sealed class LifeSpan : LifeSpanHandler
		{
			readonly HtmlView owner;

			internal LifeSpan (HtmlView owner)
			{
				this.owner = owner;
			}

			/// <summary>
			/// Remembers the native browser once Chromium has created it.
			/// </summary>
			protected override void OnAfterCreated (CefBrowser browser)
			{
				owner.native = browser;
			}

			/// <summary>
			/// Returns <see langword="true"/> to cancel every popup and <c>target=_blank</c> window.
			/// </summary>
			protected override bool OnBeforePopup (CefBrowser browser, CefFrame frame, string targetUrl, string targetFrameName,
				CefWindowOpenDisposition targetDisposition, bool userGesture, CefPopupFeatures popupFeatures, CefWindowInfo windowInfo,
				ref CefClient client, CefBrowserSettings settings, ref CefDictionaryValue extraInfo, ref bool noJavascriptAccess)
			{
				var filter = owner.NavigationStarting;

				// Offer the click to the navigation filter so that owners can open links externally.
				if (userGesture && filter != null)
					filter (new HtmlNavigation (targetUrl, true, true));

				return true;
			}
		}

		/// <summary>
		/// Clears Chromium's context menu unless the owner asked for it.
		/// </summary>
		sealed class MenuFilter : ContextMenuHandler
		{
			readonly bool enabled;

			internal MenuFilter (bool enabled)
			{
				this.enabled = enabled;
			}

			/// <summary>
			/// Removes every item, which suppresses the menu, when the menu is disabled.
			/// </summary>
			protected override void OnBeforeContextMenu (CefBrowser browser, CefFrame frame, CefContextMenuParams state, CefMenuModel model)
			{
				if (!enabled)
					model.Clear ();
			}
		}

		/// <summary>
		/// Refuses every download; attachments are saved through DoodleMail's own commands.
		/// </summary>
		sealed class RefuseDownloads : DownloadHandler
		{
			/// <summary>
			/// Does nothing, which leaves the download uncontinued and therefore cancelled.
			/// </summary>
			protected override void OnBeforeDownload (CefBrowser browser, CefDownloadItem downloadItem, string suggestedName, CefBeforeDownloadCallback callback)
			{
			}
		}

		/// <summary>
		/// Completes a task when Chromium finishes writing a PDF.
		/// </summary>
		sealed class PdfDone : CefPdfPrintCallback
		{
			readonly TaskCompletionSource<bool> done = new TaskCompletionSource<bool> (TaskCreationOptions.RunContinuationsAsynchronously);

			internal Task<bool> Task => done.Task;

			/// <summary>
			/// Reports whether the file was written.
			/// </summary>
			protected override void OnPdfPrintFinished (string path, bool ok)
			{
				done.TrySetResult (ok);
			}
		}
	}
}
