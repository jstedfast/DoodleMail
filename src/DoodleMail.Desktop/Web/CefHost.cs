// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Xilium.CefGlue;
using Xilium.CefGlue.Common;

namespace DoodleMail.Desktop.Web {
	/// <summary>
	/// Configures the process-wide Chromium Embedded Framework runtime used by every <see cref="HtmlView"/>.
	/// </summary>
	/// <remarks>
	/// CEF must be configured once, after Avalonia's platform setup and before the first browser is created.
	/// The browser subprocess (<c>Xilium.CefGlue.BrowserProcess</c>) ships beside the application and is found by CefGlue.
	/// Rendering is windowless so that browsers clip, layer and receive keyboard input like any other Avalonia control.
	/// </remarks>
	internal static class CefHost
	{
		/// <summary>
		/// Gets the folder that holds Chromium's profile, cache and crash data.
		/// </summary>
		/// <remarks>
		/// Pages never receive persistent cookies or storage from DoodleMail; the folder exists because Chromium requires one.
		/// </remarks>
		internal static string ProfileFolder => Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "ReaderWebView");

		/// <summary>
		/// Gets the Chromium version bundled with the application, for diagnostics.
		/// </summary>
		internal static string ChromiumVersion => CefRuntime.ChromeVersion;

		/// <summary>
		/// Gets the CefGlue binding version, for diagnostics.
		/// </summary>
		internal static string BindingVersion => typeof (CefRuntimeLoader).Assembly.GetName ().Version?.ToString () ?? "unknown";

		/// <summary>
		/// Schedules CEF initialization with DoodleMail's settings.
		/// </summary>
		/// <remarks>
		/// CefGlue defers the actual start-up until the first browser control is created, so calling this costs nothing
		/// when the user never opens a message.
		/// </remarks>
		internal static void Configure ()
		{
			Directory.CreateDirectory (ProfileFolder);

			var settings = new CefSettings {
				RootCachePath = ProfileFolder,
				CachePath = Path.Combine (ProfileFolder, "Cache"),
				WindowlessRenderingEnabled = true,
				PersistSessionCookies = false,
				LogSeverity = CefLogSeverity.Disable,
			};
			var flags = new[] {
				// Mail is rendered from memory; nothing should run in the background or phone home.
				KeyValuePair.Create ("disable-background-networking", "1"),
				KeyValuePair.Create ("disable-component-update", "1"),
				KeyValuePair.Create ("disable-domain-reliability", "1"),
				KeyValuePair.Create ("disable-sync", "1"),
				KeyValuePair.Create ("no-pings", "1"),
			};

			CefRuntimeLoader.Initialize (settings, flags);
		}
	}
}
