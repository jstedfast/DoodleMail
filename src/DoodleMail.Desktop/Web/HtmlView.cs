// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace DoodleMail.Desktop.Web {
	/// <summary>
	/// A string or serialized JSON value sent by an application-owned page.
	/// </summary>
	/// <remarks>
	/// The bridge decodes posted strings but preserves the JSON representation of all other
	/// values. A string containing JSON is still a string, not a structured command.
	/// </remarks>
	internal sealed class HtmlMessageEventArgs : EventArgs
	{
		/// <summary>
		/// Wraps the posted value without interpreting application-specific commands.
		/// </summary>
		/// <remarks>
		/// The caller supplies the message kind from the bridge envelope. The payload is
		/// neither parsed nor validated by this constructor.
		/// </remarks>
		/// <param name="payload">Decoded string or raw JSON for a non-string value.</param>
		/// <param name="isJson">True if the payload is still serialized as JSON.</param>
		internal HtmlMessageEventArgs (string payload, bool isJson)
		{
			Payload = payload;
			IsJson = isJson;
		}

		/// <summary>
		/// Gets the string or serialized JSON payload.
		/// </summary>
		/// <value>The posted value without its document identifier or enclosing bridge object.</value>
		internal string Payload { get; }

		/// <summary>
		/// Gets whether the payload is a serialized value rather than a posted string.
		/// </summary>
		/// <value>True for a JSON object, array, number, Boolean or null; false for a string.</value>
		internal bool IsJson { get; }

		/// <summary>
		/// Reads a posted string without converting structured messages to text.
		/// </summary>
		/// <returns>The decoded string, or null for any non-string value.</returns>
		internal string? TryGetString () => IsJson ? null : Payload;
	}

	/// <summary>
	/// Hosts an in-memory application document in the platform's native web view.
	/// </summary>
	/// <remarks>
	/// Logical addresses identify loads, not network locations. No mail or editor assets are served over HTTP.
	/// The small bootstrap document avoids WebView2's NavigateToString size limit. Only application scripts
	/// carrying this view's nonce may execute; message bodies belong inside the reader's scriptless sandbox.
	/// </remarks>
	internal sealed class HtmlView : Decorator
	{
		sealed class WindowsWebView : NativeWebView
		{
			/// <summary>
			/// Selects the standard native web view styles for the Windows subclass.
			/// </summary>
			/// <value>The <see cref="NativeWebView"/> type used for Avalonia style matching.</value>
			protected override Type StyleKeyOverride => typeof (NativeWebView);

			/// <summary>
			/// Forwards keyboard focus to the native adapter when the Avalonia control gains focus.
			/// </summary>
			/// <remarks>
			/// During modal window reactivation, WebView2 may reject the focus move before the
			/// owner window is enabled. Only that adapter's invalid-argument failure is logged and ignored.
			/// </remarks>
			/// <param name="e">The Avalonia focus change being forwarded.</param>
			protected override void OnGotFocus (FocusChangedEventArgs e)
			{
				try {
					base.OnGotFocus (e);
				} catch (ArgumentException ex) when (ex.HResult == unchecked ((int) 0x80070057) && AdapterInfo?.Type == WebViewAdapterType.WebView2) {
					// WebView2 rejects MoveFocus if Windows reactivates a modal owner before enabling its HWND.
					Trace.TraceWarning ("WebView2 declined focus during window activation (E_INVALIDARG).");
				}
			}
		}

		/// <summary>
		/// Messaging API included by trusted editor and picker pages, never by message bodies.
		/// </summary>
		internal const string BridgeScript = """
			window.doodleMail = (() => {
				const listeners = new Set();
				return {
					postMessage(value) { window.invokeCSharpAction(JSON.stringify({id: window.doodleMailDocument, value})); },
					addEventListener(type, fn) { if (type === 'message') listeners.add(fn); },
					removeEventListener(type, fn) { if (type === 'message') listeners.delete(fn); },
					__receive(data) { for (const fn of listeners) fn({data}); }
				};
			})();
			""";

		static readonly Uri Blank = new Uri ("about:blank");
		readonly NativeWebView browser = OperatingSystem.IsWindows () ? new WindowsWebView () : new NativeWebView ();
		readonly SemaphoreSlim commands = new SemaphoreSlim (1);
		readonly DispatcherTimer loadTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds (30) };
		string? address, document, loadId, bootstrapUri;
		bool ready, closed;
		double zoom;

		/// <summary>
		/// Creates the native host and restricts navigation before any document is loaded.
		/// </summary>
		/// <remarks>
		/// The host blocks popups and allows only the bootstrap page, blank document and inline frames.
		/// On Linux it uses offscreen WebKitGTK so Avalonia retains control of focus and keyboard input.
		/// </remarks>
		internal HtmlView ()
		{
			browser.Background = Brushes.Transparent;
			browser.Focusable = true;

			if (OperatingSystem.IsLinux ()) {
				browser.AdapterPreference = [WebViewAdapterType.WebKitGtk];
				WebKitGtkKeyboard.Attach (browser);
			}

			browser.EnvironmentRequested += ConfigureEnvironment;
			browser.NavigationStarted += (_, e) => e.Cancel = e.Request != Blank && e.Request?.AbsoluteUri != "about:srcdoc"
				&& (bootstrapUri == null || e.Request?.OriginalString != bootstrapUri);
			browser.NewWindowRequested += (_, e) => e.Handled = true;
			browser.NavigationCompleted += OnNavigationCompleted;
			browser.WebMessageReceived += OnWebMessage;
			browser.PropertyChanged += (_, e) => {
				if (e.Property == NativeWebView.AdapterInfoProperty && loadId != null && UnsupportedRuntime)
					Fail (MissingRuntime);
			};
			browser.AdapterCreated += (_, _) => Runtime = browser.AdapterInfo;

			loadTimer.Tick += (_, _) => Fail ("The native web view did not load the document. Check that the system web runtime is installed.");

			Child = browser;
		}

		/// <summary>
		/// Gets the engine and version reported by the last initialized native adapter.
		/// </summary>
		/// <value>Adapter information shared across views, or null before an adapter has reported its details.</value>
		internal static WebViewAdapterInfo? Runtime { get; private set; }

		bool UnsupportedRuntime => browser.AdapterInfo is { Type: not (WebViewAdapterType.WebView2 or WebViewAdapterType.WebKitGtk or WebViewAdapterType.WkWebView) };

		static string MissingRuntime => OperatingSystem.IsWindows () ? "Install the Microsoft Edge WebView2 Evergreen Runtime to display HTML." :
			OperatingSystem.IsLinux () ? "Install GTK 3 and WebKitGTK 4.1 to display HTML." : "A supported system web view is not available.";

		/// <summary>
		/// Gets the content security policy nonce for packaged application scripts.
		/// </summary>
		/// <value>A random Base64 string generated once for this view, not for each document load.</value>
		internal string ScriptNonce { get; } = Convert.ToBase64String (RandomNumberGenerator.GetBytes (24));

		/// <summary>
		/// Raised when the current document and its child frame have loaded, with its logical address.
		/// </summary>
		internal event EventHandler<string>? DocumentLoaded;

		/// <summary>
		/// Raised when the native host cannot display the requested document.
		/// </summary>
		internal event EventHandler<string>? DocumentFailed;

		/// <summary>
		/// Raised for a message from the current application document.
		/// </summary>
		internal event EventHandler<HtmlMessageEventArgs>? MessageReceived;

		static void ConfigureEnvironment (object? sender, WebViewEnvironmentRequestedEventArgs e)
		{
			switch (e) {
			case WindowsWebView2EnvironmentRequestedEventArgs windows:
				windows.UserDataFolder = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "NativeWebView");
				windows.IsInPrivateModeEnabled = true;
				break;
			case GtkWebViewEnvironmentRequestedEventArgs gtk:
				// A reparented GTK window never sees focus-in, so Avalonia kept focus on the previous control and WebKit drew
				// no caret while X11 delivered keys to the page. Offscreen, Avalonia owns focus and input and draws the page.
				gtk.ExperimentalOffscreen = true;
				gtk.EphemeralDataManager = true;
				gtk.DisableCache = true;
				break;
			case AppleWKWebViewEnvironmentRequestedEventArgs apple:
				apple.NonPersistentDataStore = true;
				break;
			}
		}

		/// <summary>
		/// Replaces the document. A later load invalidates pending script results and completion messages.
		/// </summary>
		/// <remarks>
		/// Loading is asynchronous. Wait for <see cref="DocumentLoaded"/> before using the new page;
		/// <see cref="DocumentFailed"/> reports unavailable runtimes and load failures.
		/// </remarks>
		/// <param name="address">Logical identifier returned on successful load, not a URL to navigate to.</param>
		/// <param name="html">Complete application-built document to install in memory.</param>
		/// <exception cref="ObjectDisposedException">
		/// The view has been closed.
		/// </exception>
		internal void LoadHtml (string address, string html)
		{
			ObjectDisposedException.ThrowIf (closed, this);

			this.address = address;

			document = html;
			loadId = Guid.NewGuid ().ToString ("N");
			ready = false;

			if (UnsupportedRuntime) {
				Fail (MissingRuntime);
				return;
			}

			loadTimer.Stop ();
			loadTimer.Start ();

			var bootstrap = $"""
				<!doctype html><html data-load="{loadId}"><head>
				<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-{ScriptNonce}'; style-src 'unsafe-inline'; img-src data:; font-src data:; frame-src about: 'self'; base-uri 'none'; form-action 'none'">
				<meta name="referrer" content="no-referrer"></head><body></body></html>
				""";

			// WebView2 reports NavigateToString as a data: navigation. Permit this exact shell, not arbitrary data URLs.
			bootstrapUri = "data:text/html;charset=utf-8;base64," + Convert.ToBase64String (Encoding.UTF8.GetBytes (bootstrap));
			browser.NavigateToString (bootstrap, Blank);
		}

		async void OnNavigationCompleted (object? sender, WebViewNavigationCompletedEventArgs e)
		{
			var id = loadId;

			if (!e.IsSuccess || id == null || document == null)
				return;

			try {
				var installed = await browser.InvokeScript ($$"""
					(() => {
						if (document.documentElement.dataset.load !== '{{id}}') return false;
						document.open();
						window.doodleMailDocument = '{{id}}';
						document.write({{ScriptJson.Quote (document)}});
						window.addEventListener('load', () => window.invokeCSharpAction(JSON.stringify({id:'{{id}}', loaded:true})), {once:true});
						document.close();
						return true;
					})()
					""");
				if (id == loadId && installed == "true")
					document = null;
			} catch (Exception ex) when (IsBrowserError (ex)) {
				if (id == loadId)
					ReportFailure (ex);
			}
		}

		void OnWebMessage (object? sender, WebMessageReceivedEventArgs e)
		{
			if (closed || loadId == null || string.IsNullOrEmpty (e.Body))
				return;

			// Only the packaged bridge and the host's document-load acknowledgement use this protocol.
			if (!e.Body.StartsWith ('{'))
				return;

			JsonDocument envelope;

			try {
				envelope = JsonDocument.Parse (e.Body);
			} catch (JsonException) {
				Trace.TraceWarning ("NativeWebView ignored an invalid host message.");
				return;
			}

			using var parsed = envelope;
			var message = parsed.RootElement;

			if (!message.TryGetProperty ("id", out var id) || id.ValueKind != JsonValueKind.String || !id.ValueEquals (loadId))
				return;

			if (message.TryGetProperty ("loaded", out var loaded) && loaded.ValueKind == JsonValueKind.True) {
				if (ready)
					return;

				loadTimer.Stop ();
				ready = true;
				document = null;
				ApplyZoom ();
				DocumentLoaded?.Invoke (this, address!);
			} else if (message.TryGetProperty ("value", out var value)) {
				bool isString = value.ValueKind == JsonValueKind.String;
				MessageReceived?.Invoke (this, new HtmlMessageEventArgs (isString ? value.GetString ()! : value.GetRawText (), !isString));
			}
		}

		void ReportFailure (Exception ex)
		{
			Trace.TraceWarning ("NativeWebView document failed: {0}", ex.GetType ().Name);
			Fail ("The native web view could not display this document.");
		}

		static bool IsBrowserError (Exception ex)
		{
			// The package's JavaScriptException and WKError wrapper aren't public exception types.
			return ex.GetType ().Assembly == typeof (NativeWebView).Assembly ||
				ex is InvalidOperationException or ExternalException or IOException or TimeoutException or JsonException or NotSupportedException;
		}

		void Fail (string reason)
		{
			loadTimer.Stop ();
			document = loadId = null;
			ready = false;
			DocumentFailed?.Invoke (this, reason);
		}

		/// <summary>
		/// Gets or sets reader magnification in steps of 1.2, with zero representing 100 percent.
		/// </summary>
		/// <remarks>
		/// The setting is applied to the current document when ready and reapplied after each successful load.
		/// </remarks>
		/// <value>The exponent used to calculate the zoom factor as 1.2 raised to this power.</value>
		internal double ZoomLevel {
			get => zoom;
			set {
				zoom = value;
				if (ready)
					ApplyZoom ();
			}
		}

		void ApplyZoom ()
		{
			ExecuteScript ("document.documentElement.style.zoom = " + Math.Pow (1.2, zoom).ToString (CultureInfo.InvariantCulture));
		}

		/// <summary>
		/// Runs a command in order with other editor commands; reports failures through DocumentFailed.
		/// </summary>
		/// <param name="script">Trusted JavaScript statements to execute without waiting for the result.</param>
		internal async void ExecuteScript (string script)
		{
			await ExecuteScriptAsync (script);
		}

		/// <summary>
		/// Runs a command against the current document so input producers can wait before submitting the next command.
		/// </summary>
		/// <remarks>
		/// A command for a closed or superseded document is discarded. Browser errors affecting
		/// the current document are reported through <see cref="DocumentFailed"/>.
		/// </remarks>
		/// <param name="script">Trusted JavaScript statements that need not return a value.</param>
		/// <returns>A task that completes after execution, dismissal of a stale command or reporting a browser error.</returns>
		internal async Task ExecuteScriptAsync (string script)
		{
			var id = loadId;

			try {
				await EvaluateAsync<bool> (script + "\n; return true;");
			} catch (OperationCanceledException) when (closed || id == null || loadId != id) {
			} catch (Exception ex) when (IsBrowserError (ex)) {
				if (!closed && loadId == id)
					ReportFailure (ex);
			}
		}

		/// <summary>
		/// Runs a function body in the current document and decodes its return value, preserving command order.
		/// </summary>
		/// <remarks>
		/// The timeout starts after earlier commands release the view. Timing out stops the wait,
		/// not the native script. A result from a previous document is never returned to the caller.
		/// </remarks>
		/// <typeparam name="T">Result type registered with <see cref="ScriptJson"/>.</typeparam>
		/// <param name="script">Trusted JavaScript function body returning a JSON-serializable value.</param>
		/// <param name="timeout">Maximum wait for the native invocation, or null for ten seconds.</param>
		/// <returns>A task yielding the function's return value deserialized as <typeparamref name="T"/>.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The supplied timeout is outside the range supported by the task wait.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// No load is active, the view was closed, or the current document changed before the result was accepted.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// The native invocation did not complete within the allotted time.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The web view did not return a result for the expected document.
		/// </exception>
		/// <exception cref="JsonException">
		/// The returned value is not valid JSON for the requested type.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// No serialization metadata is available for <typeparamref name="T"/>.
		/// </exception>
		internal async Task<T> EvaluateAsync<T> (string script, TimeSpan? timeout = null)
		{
			var id = loadId;

			await commands.WaitAsync ();

			try {
				if (id == null || id != loadId || closed)
					throw new OperationCanceledException ();

				var result = await browser.InvokeScript ($$"""
					(() => {
						if (window.doodleMailDocument !== '{{id}}') return 'stale';
						return 'result:' + JSON.stringify((function () { {{script}}
						})());
					})()
					""").WaitAsync (timeout ?? TimeSpan.FromSeconds (10));

				if (id != loadId || closed)
					throw new OperationCanceledException ();

				// WebView2 returns JSON-encoded strings; WebKit returns the string itself.
				if (result?.StartsWith ('"') == true)
					result = JsonSerializer.Deserialize (result, ScriptJson.Default.String);

				if (result == null || !result.StartsWith ("result:", StringComparison.Ordinal))
					throw new InvalidOperationException ("The native web view did not return a script result.");

				return JsonSerializer.Deserialize (result.AsSpan (7), ScriptJson.TypeInfo<T> ())!;
			} finally {
				commands.Release ();
			}
		}

		/// <summary>
		/// Sends a JSON value to the packaged page's message listeners.
		/// </summary>
		/// <param name="json">One serialized JSON value to deliver as the message data.</param>
		/// <exception cref="JsonException">
		/// The input does not contain a single valid JSON value.
		/// </exception>
		internal void PostMessageAsJson (string json)
		{
			using var data = JsonDocument.Parse (json);
			ExecuteScript ("window.doodleMail.__receive(" + data.RootElement.GetRawText () + ");");
		}

		/// <summary>
		/// Moves keyboard focus to the native view.
		/// </summary>
		internal void FocusPage () => browser.Focus ();

		/// <summary>
		/// Opens the platform print dialog for the loaded document.
		/// </summary>
		/// <remarks>
		/// Completion indicates that the dialog was requested, not that the user printed the document.
		/// </remarks>
		/// <returns>A completed task yielding true if printing was requested, or false if the view is closed or not ready.</returns>
		internal Task<bool> PrintAsync ()
		{
			if (!ready || closed)
				return Task.FromResult (false);

			browser.ShowPrintUI ();
			return Task.FromResult (true);
		}

		/// <summary>
		/// Detaches the native control, destroys its adapter and invalidates pending loads.
		/// </summary>
		internal void Close ()
		{
			closed = true;
			loadTimer.Stop ();
			document = loadId = null;
			Child = null;
		}
	}
}
