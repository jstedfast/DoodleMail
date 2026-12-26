// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Reports the desktop's appearance settings in place of WPF's <c>SystemParameters</c>, <c>SystemColors</c> and <c>SystemFonts</c>.
	/// </summary>
	/// <remarks>
	/// Contrast and accent come from the platform, while the application theme determines the window palette.
	/// Subscribe to <see cref="Changed"/> to refresh any colors cached by a control.
	/// </remarks>
	internal static class SystemTheme
	{
		/// <summary>
		/// Raised on the UI thread when the desktop's contrast preference or light/dark setting changes.
		/// </summary>
		internal static event EventHandler? Changed;

		/// <summary>
		/// Gets whether the desktop asks applications for high contrast.
		/// </summary>
		/// <value><see langword="true"/> only when the platform explicitly requests high contrast.</value>
		internal static bool HighContrast => Application.Current?.PlatformSettings?.GetColorValues ().ContrastPreference == ColorContrastPreference.High;

		/// <summary>
		/// Gets whether the application currently resolves to the dark theme variant.
		/// </summary>
		/// <value><see langword="true"/> for the dark variant; <see langword="false"/> if light or unavailable.</value>
		internal static bool IsDark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

		/// <summary>
		/// Gets whether the desktop allows decorative animations.
		/// </summary>
		/// <remarks>
		/// Avalonia exposes no reduced-motion setting, so Doodle Mail checks <c>DOODLEMAIL_REDUCE_MOTION</c> instead.
		/// </remarks>
		/// <value><see langword="true"/> if the variable is absent, empty or <c>0</c>; otherwise <see langword="false"/>.</value>
		internal static bool ClientAreaAnimation => Environment.GetEnvironmentVariable ("DOODLEMAIL_REDUCE_MOTION") is null or "" or "0";

		/// <summary>
		/// Gets the user interface font family, replacing <c>SystemFonts.MessageFontFamily</c>.
		/// </summary>
		/// <value>Avalonia's default font family.</value>
		internal static FontFamily MessageFontFamily => FontFamily.Default;

		/// <summary>
		/// Gets the user interface font size in device-independent pixels, replacing <c>SystemFonts.MessageFontSize</c>.
		/// </summary>
		/// <remarks>
		/// Windows reports 12 (9 pt Segoe UI). Linux desktops usually run unscaled with larger default fonts, so 13 keeps
		/// the message list readable while preserving the WPF layout proportions.
		/// </remarks>
		/// <value>13 device-independent pixels on every platform.</value>
		internal static double MessageFontSize => 13;

		/// <summary>
		/// Gets the desktop's accent color, used for selection in high contrast.
		/// </summary>
		/// <value>The primary platform accent, or blue (<c>#0078D4</c>) if platform settings are unavailable.</value>
		internal static Color AccentColor => Application.Current?.PlatformSettings?.GetColorValues ().AccentColor1 ?? Color.FromRgb (0x00, 0x78, 0xD4);

		/// <summary>
		/// Gets the window background color (<c>SystemColors.WindowColor</c>).
		/// </summary>
		/// <value>Dark gray (<c>#202020</c>) in the dark theme, otherwise white.</value>
		internal static Color WindowColor => IsDark ? Color.FromRgb (0x20, 0x20, 0x20) : Colors.White;

		/// <summary>
		/// Gets the window text color (<c>SystemColors.WindowTextColor</c>).
		/// </summary>
		/// <value>White in the dark theme, otherwise black.</value>
		internal static Color WindowTextColor => IsDark ? Colors.White : Colors.Black;

		/// <summary>
		/// Gets the selection background (<c>SystemColors.HighlightColor</c>).
		/// </summary>
		/// <value>The current <see cref="AccentColor"/>.</value>
		internal static Color HighlightColor => AccentColor;

		/// <summary>
		/// Gets the selected text color (<c>SystemColors.HighlightTextColor</c>).
		/// </summary>
		/// <value>White in both light and dark themes.</value>
		internal static Color HighlightTextColor => Colors.White;

		/// <summary>
		/// Gets the disabled text color (<c>SystemColors.GrayTextColor</c>).
		/// </summary>
		/// <value>Light gray (<c>#9E9E9E</c>) in the dark theme, otherwise dark gray (<c>#6D6D6D</c>).</value>
		internal static Color GrayTextColor => IsDark ? Color.FromRgb (0x9E, 0x9E, 0x9E) : Color.FromRgb (0x6D, 0x6D, 0x6D);

		/// <summary>
		/// Subscribes to platform and theme-variant changes; called once at start-up.
		/// </summary>
		/// <param name="application">The running Avalonia application whose appearance changes raise <see cref="Changed"/>.</param>
		internal static void Watch (Application application)
		{
			if (application.PlatformSettings is { } settings)
				settings.ColorValuesChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post (Raise);

			application.ActualThemeVariantChanged += (_, _) => Raise ();
		}

		static void Raise ()
		{
			try {
				Changed?.Invoke (null, EventArgs.Empty);
			} catch (Exception ex) {
				Trace.TraceError ("Theme change handler failed: {0}", ex);
			}
		}
	}

	/// <summary>
	/// Opens files and web links with the desktop's default application.
	/// </summary>
	/// <remarks>
	/// Prepare the session before starting Avalonia so Linux applications launched later retain
	/// the original Wayland display and WebKit renderer settings.
	/// </remarks>
	internal static class DesktopLauncher
	{
		const string WebKitForceShm = "WEBKIT_DMABUF_RENDERER_FORCE_SHM";
		static string? waylandDisplay;
		static bool addedWebKitForceShm;
		static bool sessionCaptured;

		[DllImport ("libc", SetLastError = true)]
		static extern int setenv (string name, string value, int overwrite);

		/// <summary>
		/// Records the desktop session and selects shared memory for offscreen WebKitGTK views on Linux.
		/// </summary>
		/// <remarks>
		/// Call before Avalonia starts. WebKit caches the buffer transport on first use. Shared memory
		/// avoids GBM allocation failures on some drivers without disabling accelerated compositing.
		/// An explicit setting from the user's session takes precedence.
		/// </remarks>
		internal static void PrepareSessionEnvironment ()
		{
			if (sessionCaptured)
				return;

			waylandDisplay = Environment.GetEnvironmentVariable ("WAYLAND_DISPLAY");
			if (OperatingSystem.IsLinux () && Environment.GetEnvironmentVariable (WebKitForceShm) == null) {
				// WebKit reads libc's environment, not the managed copy updated by Environment.SetEnvironmentVariable.
				addedWebKitForceShm = setenv (WebKitForceShm, "1", 0) == 0;
				if (!addedWebKitForceShm)
					Trace.TraceWarning ("Could not select shared memory for WebKitGTK: {0}", Marshal.GetLastPInvokeErrorMessage ());
			}

			sessionCaptured = true;
		}

		/// <summary>
		/// Opens a file path or an <c>http</c>, <c>https</c> or <c>mailto</c> URL; returns <see langword="false"/> on failure.
		/// </summary>
		/// <remarks>
		/// Uses the shell on Windows, <c>open</c> on macOS and <c>xdg-open</c> on Linux. Never pass a URL from a message without checking its scheme first.
		/// On Linux the launched program does not inherit <c>LD_LIBRARY_PATH</c>: it is only needed to load Doodle Mail's own
		/// native libraries (for example under <c>nix-shell</c>) and makes browsers built against other library versions fail
		/// to start. It also gets back the session's <c>WAYLAND_DISPLAY</c>, which Avalonia's GTK helper replaces with a
		/// placeholder when the web view starts GTK; Qt-based launchers such as KDE's then failed to reach the compositor.
		/// </remarks>
		/// <param name="target">The file path or URL whose scheme the caller has already checked.</param>
		/// <returns><see langword="true"/> if the launch request succeeded without waiting for the application to open the target;
		/// <see langword="false"/> if the launcher could not be started.</returns>
		internal static bool Open (string target)
		{
			try {
				var start = OperatingSystem.IsWindows () || OperatingSystem.IsMacOS ()
					? new ProcessStartInfo (OperatingSystem.IsWindows () ? target : "open") { UseShellExecute = OperatingSystem.IsWindows () }
					: new ProcessStartInfo ("xdg-open") { UseShellExecute = false };

				if (!OperatingSystem.IsWindows ())
					start.ArgumentList.Add (target);

				if (OperatingSystem.IsLinux ()) {
					start.Environment.Remove ("LD_LIBRARY_PATH");
					if (addedWebKitForceShm)
						start.Environment.Remove (WebKitForceShm);

					if (sessionCaptured) {
						if (waylandDisplay == null)
							start.Environment.Remove ("WAYLAND_DISPLAY");
						else
							start.Environment["WAYLAND_DISPLAY"] = waylandDisplay;
					}
				}

				using var process = Process.Start (start);
				return true;
			} catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) {
				Trace.TraceWarning ("Cannot open {0}: {1}", target.StartsWith ("http", StringComparison.OrdinalIgnoreCase) ? "link" : "file", ex.Message);
				return false;
			}
		}
	}
}
