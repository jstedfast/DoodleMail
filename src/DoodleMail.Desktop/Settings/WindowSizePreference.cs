// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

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
		/// Fits all desktop windows to the monitor on which they open, including dialogs without a saved size.
		/// </summary>
		/// <remarks>
		/// Register once before creating the main window. Avalonia raises the routed event before assigning
		/// the owner; the instance Opened event has the owner, initial position and native frame measurements.
		/// </remarks>
		internal static void LimitStartupSizes ()
		{
			Window.WindowOpenedEvent.AddClassHandler<Window> ((window, _) => window.Opened += FitToScreen);
		}

		static void FitToScreen (object? sender, EventArgs e)
		{
			var window = (Window) sender!;

			window.Opened -= FitToScreen;
			if (window.WindowState != WindowState.Normal)
				return;

			var screen = window.Screens.ScreenFromWindow (window.Owner as Window ?? window) ?? window.Screens.Primary;

			if (screen == null || screen.WorkingArea.Width <= 0 || screen.WorkingArea.Height <= 0) {
				Trace.TraceWarning ("Cannot determine window monitor; not limiting the window size.");
				return;
			}

			var area = screen.WorkingArea;
			var client = window.ClientSize;
			var frame = window.FrameSize ?? client;
			double borders = Math.Max (0, frame.Width - client.Width);
			double chrome = Math.Max (0, frame.Height - client.Height);

			// Some window managers don't report the size of their title bar and borders.
			if (chrome == 0 && window.WindowDecorations == WindowDecorations.Full) {
				borders = Math.Max (borders, 16);
				chrome = 48;
			}

			var limit = WindowDimensions.ClientLimit (area.Width, area.Height, screen.Scaling, borders, chrome);

			if (window.MinWidth > limit.Width)
				window.MinWidth = limit.Width;
			if (window.MinHeight > limit.Height)
				window.MinHeight = limit.Height;

			if (window.SizeToContent.HasFlag (SizeToContent.Width))
				window.MaxWidth = Math.Min (window.MaxWidth, limit.Width);
			else if (client.Width > limit.Width)
				window.Width = limit.Width;

			if (window.SizeToContent.HasFlag (SizeToContent.Height))
				window.MaxHeight = Math.Min (window.MaxHeight, limit.Height);
			else if (client.Height > limit.Height)
				window.Height = limit.Height;

			// Centering an oversized window can put its title bar above the work area.
			var fitted = new Size (Math.Min (client.Width, limit.Width) + borders, Math.Min (client.Height, limit.Height) + chrome);
			var pixels = PixelSize.FromSize (fitted, screen.Scaling);
			var position = window.Position;
			int x = Math.Clamp (position.X, area.X, Math.Max (area.X, area.Right - pixels.Width));
			int y = Math.Clamp (position.Y, area.Y, Math.Max (area.Y, area.Bottom - pixels.Height));

			if (x != position.X || y != position.Y)
				window.Position = new PixelPoint (x, y);
		}

		/// <summary>
		/// Restores the saved size for <paramref name="key"/> before initial layout and saves it on closing.
		/// </summary>
		/// <remarks>
		/// Only the normal (restored) size is saved: closing a maximized window keeps the size it would restore to.
		/// A failure to write the preference is logged and does not prevent the window from closing.
		/// </remarks>
		/// <param name="window">The window to track. Attach once before showing it.</param>
		/// <param name="key">The settings key shared by windows that should reopen at the same size.</param>
		internal static void Attach (Window window, string key)
		{
			if (Preferences.User.Get<WindowDimensions> (key) is { } size) {
				if (size.Width > 0 && size.Height > 0) {
					window.Width = Math.Max (window.MinWidth, size.Width);
					window.Height = Math.Max (window.MinHeight, size.Height);
				} else {
					Trace.TraceWarning ("Invalid window dimensions for {0}; using defaults.", key);
				}
			}

			var restored = new Size (window.Width, window.Height);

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
