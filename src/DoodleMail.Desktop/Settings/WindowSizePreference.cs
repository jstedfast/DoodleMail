// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Remembers a window's restored size between sessions and keeps it within the current monitor's work area.
	/// </summary>
	/// <remarks>
	/// Dimensions are stored in device-independent pixels. The owner's screen supplies the work area
	/// for a dialog; a window without an owner uses its own screen.
	/// </remarks>
	internal static class WindowSizePreference
	{
		/// <summary>
		/// Looks up the window's work area, falling back to the primary screen.
		/// </summary>
		/// <param name="window">The window used to select the screen.</param>
		/// <returns>The work area in device-independent pixels, or an unbounded size if no screen is available.</returns>
		static Size WorkArea (Window window)
		{
			var screen = window.Screens.ScreenFromWindow (window) ?? window.Screens.Primary;

			if (screen == null) {
				Trace.TraceWarning ("Cannot determine window monitor; not limiting the window size.");
				return new Size (double.PositiveInfinity, double.PositiveInfinity);
			}

			return screen.WorkingArea.Size.ToSize (screen.Scaling);
		}

		/// <summary>
		/// Restores the saved size for <paramref name="key"/> when the window opens and saves it on closing.
		/// </summary>
		/// <remarks>
		/// Only the normal (restored) size is saved: closing a maximized window keeps the size it would restore to.
		/// A failure to write the preference is logged and does not prevent the window from closing.
		/// </remarks>
		/// <param name="window">The window to track. Attach once before showing it.</param>
		/// <param name="key">The settings key shared by windows that should reopen at the same size.</param>
		internal static void Attach (Window window, string key)
		{
			var restored = new Size (window.Width, window.Height);

			window.Opened += (_, _) => {
				double width = window.Width, height = window.Height;

				if (Preferences.User.Get<WindowDimensions> (key) is { } size) {
					if (size.Width > 0 && size.Height > 0) {
						width = size.Width;
						height = size.Height;
					} else {
						Trace.TraceWarning ("Invalid window dimensions for {0}; using defaults.", key);
					}
				}

				var area = WorkArea (window.Owner as Window ?? window);

				window.Width = Math.Clamp (width, window.MinWidth, Math.Max (window.MinWidth, area.Width));
				window.Height = Math.Clamp (height, window.MinHeight, Math.Max (window.MinHeight, area.Height));
				restored = new Size (window.Width, window.Height);
			};

			window.PropertyChanged += (_, e) => {
				if (e.Property == Window.ClientSizeProperty && window.WindowState == WindowState.Normal && window.IsVisible)
					restored = window.ClientSize;
			};

			window.Closing += (_, _) => {
				if (restored.Width <= 0 || restored.Height <= 0 || double.IsNaN (restored.Width))
					return;

				try {
					Preferences.User.Set (key, new WindowDimensions (restored.Width, restored.Height));
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
					Trace.TraceWarning ("Cannot save window size: {0}", ex.Message);
				}
			};
		}
	}
}
