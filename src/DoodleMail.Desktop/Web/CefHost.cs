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
			ShortenTempFolder ();

			var settings = new CefSettings {
				RootCachePath = ProfileFolder,
				CachePath = Path.Combine (ProfileFolder, "Cache"),
				WindowlessRenderingEnabled = true,
				PersistSessionCookies = false,
				LogSeverity = CefLogSeverity.Disable,
			};
			var flags = new[] {
				KeyValuePair.Create ("enable-features", "OverlayScrollbar"),
				// Mail is rendered from memory; nothing should run in the background or phone home.
				KeyValuePair.Create ("disable-background-networking", "1"),
				KeyValuePair.Create ("disable-component-update", "1"),
				KeyValuePair.Create ("disable-domain-reliability", "1"),
				KeyValuePair.Create ("disable-sync", "1"),
				KeyValuePair.Create ("no-pings", "1"),
			};

			CefRuntimeLoader.Initialize (settings, flags);
		}

		/// <summary>
		/// Gets the <c>TMPDIR</c> inherited at start-up when <see cref="Configure"/> replaced it, otherwise <see langword="null"/>.
		/// </summary>
		/// <remarks>
		/// <see cref="DesktopLauncher"/> restores it for programs started on the user's behalf.
		/// </remarks>
		internal static string? OriginalTempFolder { get; private set; }

		/// <summary>
		/// Points <c>TMPDIR</c> at a short folder when the inherited one is too long for Chromium's Unix sockets.
		/// </summary>
		/// <remarks>
		/// Chromium creates IPC sockets under <c>TMPDIR</c>, and a socket path longer than about 108 bytes makes the
		/// browser process abort with SIGTRAP. Shells such as <c>nix-shell</c> set long temporary paths, so on Unix a
		/// <c>TMPDIR</c> over 48 characters is replaced, for this process and the browser subprocesses it starts, by
		/// <c>XDG_RUNTIME_DIR</c> or <c>/tmp</c>.
		/// </remarks>
		static void ShortenTempFolder ()
		{
			if (OperatingSystem.IsWindows () || Environment.GetEnvironmentVariable ("TMPDIR") is not { Length: > 48 } original)
				return;

			OriginalTempFolder = original;

			var runtime = Environment.GetEnvironmentVariable ("XDG_RUNTIME_DIR");
			var shorter = runtime is { Length: > 0 and <= 48 } && Directory.Exists (runtime) ? runtime : "/tmp";

			// .NET keeps its own copy of the environment on Unix; Chromium reads the native one.
			Environment.SetEnvironmentVariable ("TMPDIR", shorter);
			setenv ("TMPDIR", shorter, 1);
		}

		[System.Runtime.InteropServices.DllImport ("libc", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
		static extern int setenv (string name, string value, int overwrite);
	}
}
