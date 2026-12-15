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
	internal sealed class HtmlMessageEventArgs : EventArgs
	{
		/// <summary>
		/// Wraps the posted value without interpreting application-specific commands.
		/// </summary>
		internal HtmlMessageEventArgs (string payload, bool isJson)
		{
			Payload = payload;
			IsJson = isJson;
		}

		/// <summary>
		/// Gets the string or serialized JSON payload.
		/// </summary>
		internal string Payload { get; }

		/// <summary>
		/// Gets whether the payload is a serialized value rather than a posted string.
		/// </summary>
		internal bool IsJson { get; }

		/// <summary>
		/// Returns a string message, or null for a posted object.
		/// </summary>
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
			protected override Type StyleKeyOverride => typeof (NativeWebView);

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
		internal static WebViewAdapterInfo? Runtime { get; private set; }

		bool UnsupportedRuntime => browser.AdapterInfo is { Type: not (WebViewAdapterType.WebView2 or WebViewAdapterType.WebKitGtk or WebViewAdapterType.WkWebView) };

		static string MissingRuntime => OperatingSystem.IsWindows () ? "Install the Microsoft Edge WebView2 Evergreen Runtime to display HTML." :
			OperatingSystem.IsLinux () ? "Install GTK 3 and WebKitGTK 4.1 to display HTML." : "A supported system web view is not available.";

		/// <summary>
		/// Gets the content security policy nonce for packaged application scripts.
		/// </summary>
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
		internal async void ExecuteScript (string script)
		{
			await ExecuteScriptAsync (script);
		}

		/// <summary>
		/// Runs a command with the same document lifetime and error handling as <see cref="ExecuteScript"/>,
		/// allowing input producers to wait before submitting the next command.
		/// </summary>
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
