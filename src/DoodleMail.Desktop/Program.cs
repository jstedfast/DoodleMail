// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using DoodleMail.Desktop.Web;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Entry point: configures Avalonia for the current platform and schedules the embedded browser runtime.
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
		/// Builds the Avalonia application. Also used by the XAML previewer, which must not start Chromium.
		/// </summary>
		public static AppBuilder BuildAvaloniaApp ()
		{
			return AppBuilder.Configure<App> ()
				.UsePlatformDetect ()
				.With (new X11PlatformOptions {
					// Chromium is embedded off screen; Avalonia keeps its own X11 rendering path.
					WmClass = "doodlemail",
				})
				.AfterSetup (_ => {
					if (!Design.IsDesignMode)
						CefHost.Configure ();
				})
				.LogToTrace ();
		}
	}
}
