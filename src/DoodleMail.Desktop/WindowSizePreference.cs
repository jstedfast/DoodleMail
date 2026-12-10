// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Persists and restores the normal size of a desktop window.
	/// </summary>
	/// <remarks>
	/// Restored dimensions are clamped to the usable monitor area in WPF units. Closing a maximized window saves its restore bounds, not the maximized size.
	/// </remarks>
	internal static class WindowSizePreference
	{
		/// <summary>
		/// Represents the rectangle returned by a native monitor query.
		/// </summary>
		/// <remarks>
		/// Subtracting the edges gives a size in screen pixels; convert it using the monitor scale before comparing it with WPF window dimensions.
		/// </remarks>
		[StructLayout (LayoutKind.Sequential)]
		struct NativeRect
		{
			/// <summary>
			/// Left, top, right, and bottom edges of the rectangle in screen pixels.
			/// </summary>
			public int Left, Top, Right, Bottom;
		}

		/// <summary>
		/// Marshals the Windows monitor information used to size a window.
		/// </summary>
		/// <remarks>
		/// The size field is initialized before the native query. The work rectangle excludes reserved areas such as the taskbar.
		/// </remarks>
		[StructLayout (LayoutKind.Sequential)]
		struct MonitorInfo
		{
			/// <summary>
			/// Size in bytes of the native MONITORINFO structure, supplied before the monitor query.
			/// </summary>
			public int Size;
			/// <summary>
			/// Full monitor bounds and usable work area, respectively, in virtual-screen coordinates.
			/// </summary>
			public NativeRect Monitor, Work;
			/// <summary>
			/// Monitor attributes returned by Windows, including the primary-monitor bit.
			/// </summary>
			public uint Flags;
		}

		[DllImport ("user32.dll")]
		static extern IntPtr MonitorFromWindow (IntPtr window, uint flags);

		[DllImport ("user32.dll", EntryPoint = "GetMonitorInfoW")]
		static extern bool GetMonitorInfo (IntPtr monitor, ref MonitorInfo info);

		static Size WorkArea (Window window)
		{
			var handle = new WindowInteropHelper (window).Handle;
			var monitor = MonitorFromWindow (handle, 2); // MONITOR_DEFAULTTONEAREST
			var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo> () };

			if (!GetMonitorInfo (monitor, ref info)) {
				Trace.TraceWarning ("Cannot determine window monitor; using the primary work area.");

				return SystemParameters.WorkArea.Size;
			}

			var dpi = VisualTreeHelper.GetDpi (window);

			return new Size ((info.Work.Right - info.Work.Left) / dpi.DpiScaleX, (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY);
		}

		/// <summary>
		/// Stores the normal window size independently of its maximized or minimized state.
		/// </summary>
		/// <remarks>
		/// The saved width and height are WPF device-independent units, not screen pixels. They can be applied on a monitor with a different DPI.
		/// </remarks>
		/// <param name="Width">Restored width in device-independent units.</param>
		/// <param name="Height">Restored height in device-independent units.</param>
		sealed record Dimensions (double Width, double Height);

		/// <summary>
		/// Restores a window's saved dimensions and records its size when it closes.
		/// </summary>
		/// <remarks>
		/// Restoration uses the owner's monitor when available; closing a maximized window saves its normal bounds.
		/// </remarks>
		/// <param name="window">Window to attach before its native source is initialized.</param>
		/// <param name="key">User preference key dedicated to this window's dimensions.</param>
		internal static void Attach (Window window, string key)
		{
			window.SourceInitialized += (_, _) => {
				double width = window.Width, height = window.Height;

				if (Preferences.User.Get<Dimensions> (key) is { } size) {
					if (size.Width > 0 && size.Height > 0) {
						width = size.Width;
						height = size.Height;
					} else {
						Trace.TraceWarning ("Invalid window dimensions for {0}; using defaults.", key);
					}
				}

				var area = WorkArea (window.Owner ?? window);

				window.Width = Math.Clamp (width, window.MinWidth, Math.Max (window.MinWidth, area.Width));
				window.Height = Math.Clamp (height, window.MinHeight, Math.Max (window.MinHeight, area.Height));
			};

			window.Closing += (_, _) => {
				var bounds = window.RestoreBounds;

				if (bounds.IsEmpty)
					return;

				try {
					Preferences.User.Set (key, new Dimensions (bounds.Width, bounds.Height));
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
					Trace.TraceWarning ("Cannot save window size: {0}", ex.Message);
				}
			};
		}
	}
}
