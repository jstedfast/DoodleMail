// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Entry point: configures Avalonia for the current platform.
	/// </summary>
	internal static class Program
	{
		/// <summary>
		/// Starts the application and runs the desktop message loop until the main window closes.
		/// </summary>
		/// <param name="args">Command-line arguments, passed to the application lifetime.</param>
		/// <returns>The process exit code.</returns>
		[STAThread]
		static int Main (string[] args)
		{
			return BuildAvaloniaApp ().StartWithClassicDesktopLifetime (args);
		}

		/// <summary>
		/// Builds the Avalonia application. Also used by the XAML previewer.
		/// </summary>
		public static AppBuilder BuildAvaloniaApp ()
		{
			DesktopLauncher.CaptureSessionEnvironment ();

			return AppBuilder.Configure<App> ()
				.UsePlatformDetect ()
				.UseWaylandWithFallback ()
				.With (new X11PlatformOptions {
					WmClass = "doodlemail",
				})
				.With (new WaylandPlatformOptions {
					AppId = "doodlemail",
				})
				.LogToTrace ();
		}
	}
}
