// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shows the desktop notification for new Inbox mail and plays the platform's new-mail sound.
	/// </summary>
	/// <remarks>
	/// On Windows the notification is a notification-area balloon owned by the main window, as before. On Linux and
	/// other freedesktop systems it is a libnotify notification that replaces the previous one instead of stacking, and
	/// the notification server plays the <c>message-new-email</c> theme sound. Failures never throw: callers show the
	/// returned message in the status bar.
	/// </remarks>
	internal static class MailAlert
	{
		const string Title = "DoodleMail", Text = "New mail has arrived in your Inbox.";

		/// <summary>
		/// Shows (or refreshes) the new-mail notification.
		/// </summary>
		/// <param name="window">The main window, which owns the Windows notification icon.</param>
		/// <param name="sound">Whether to play the new-mail sound.</param>
		/// <returns><see langword="null"/> on success, otherwise a status message explaining what failed.</returns>
		internal static string? Show (Window window, bool sound)
		{
			try {
				if (OperatingSystem.IsWindows ())
					return Win32.Show (window, sound);

				return FreeDesktop.Show (sound);
			} catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) {
				Trace.TraceWarning ("Desktop notifications are unavailable ({0}).", ex.GetType ().Name);
				return "This desktop has no notification service for new mail alerts.";
			}
		}

		/// <summary>
		/// Removes the notification and, on Windows, the notification-area icon.
		/// </summary>
		internal static void Remove (Window window)
		{
			try {
				if (OperatingSystem.IsWindows ())
					Win32.Remove (window);
				else
					FreeDesktop.Remove ();
			} catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) {
				// Nothing was shown.
			}
		}

		/// <summary>
		/// Uses libnotify, which talks to the session's org.freedesktop.Notifications service.
		/// </summary>
		static class FreeDesktop
		{
			const string Library = "libnotify.so.4";

			static IntPtr notification;
			static bool initialized;

			[DllImport (Library)]
			static extern bool notify_init ([MarshalAs (UnmanagedType.LPUTF8Str)] string appName);

			[DllImport (Library)]
			static extern IntPtr notify_notification_new ([MarshalAs (UnmanagedType.LPUTF8Str)] string summary,
				[MarshalAs (UnmanagedType.LPUTF8Str)] string? body, [MarshalAs (UnmanagedType.LPUTF8Str)] string? icon);

			[DllImport (Library)]
			static extern void notify_notification_set_hint_string (IntPtr notification, [MarshalAs (UnmanagedType.LPUTF8Str)] string key,
				[MarshalAs (UnmanagedType.LPUTF8Str)] string value);

			[DllImport (Library)]
			static extern void notify_notification_set_category (IntPtr notification, [MarshalAs (UnmanagedType.LPUTF8Str)] string category);

			[DllImport (Library)]
			static extern bool notify_notification_show (IntPtr notification, out IntPtr error);

			[DllImport (Library)]
			static extern bool notify_notification_close (IntPtr notification, out IntPtr error);

			[DllImport ("libglib-2.0.so.0")]
			static extern void g_error_free (IntPtr error);

			[DllImport ("libgobject-2.0.so.0")]
			static extern void g_object_unref (IntPtr instance);

			internal static string? Show (bool sound)
			{
				if (!initialized && !(initialized = notify_init (Title)))
					return "The desktop notification service is not available.";

				if (notification != IntPtr.Zero)
					g_object_unref (notification);

				notification = notify_notification_new (Title, Text, "mail-unread");
				notify_notification_set_category (notification, "email.arrived");
				notify_notification_set_hint_string (notification, "desktop-entry", "doodlemail");
				if (sound)
					notify_notification_set_hint_string (notification, "sound-name", "message-new-email");

				if (notify_notification_show (notification, out var error))
					return null;

				if (error != IntPtr.Zero)
					g_error_free (error);

				return "The desktop could not show the new mail notification.";
			}

			internal static void Remove ()
			{
				if (notification == IntPtr.Zero)
					return;

				notify_notification_close (notification, out var error);
				if (error != IntPtr.Zero)
					g_error_free (error);
				g_object_unref (notification);
				notification = IntPtr.Zero;
			}
		}

		/// <summary>
		/// Uses a notification-area balloon and the Windows <c>MailBeep</c> sound.
		/// </summary>
		static class Win32
		{
			const uint SoundAsync = 1, NoDefault = 2, SoundAlias = 0x10000, SystemNotification = 0x200000;
			const uint Icon = 2, Tip = 4, Info = 16, NoSound = 16;
			const uint Add = 0, Modify = 1, Delete = 2;
			const int ApplicationIconId = 32512;

			[StructLayout (LayoutKind.Sequential, CharSet = CharSet.Unicode)]
			struct NotifyIconData
			{
				public uint Size;
				public IntPtr Window;
				public uint Id, Flags, Callback;
				public IntPtr IconHandle;
				[MarshalAs (UnmanagedType.ByValTStr, SizeConst = 128)] public string? Tip;
				public uint State, StateMask;
				[MarshalAs (UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
				public uint Timeout;
				[MarshalAs (UnmanagedType.ByValTStr, SizeConst = 64)] public string? Title;
				public uint InfoFlags;
				public Guid Guid;
				public IntPtr BalloonIcon;
			}

			[DllImport ("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
			static extern bool Notify (uint operation, ref NotifyIconData data);

			[DllImport ("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode, ExactSpelling = true)]
			static extern bool PlaySound (string alias, IntPtr module, uint flags);

			[DllImport ("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
			static extern IntPtr GetModuleHandle (string? module);

			[DllImport ("user32.dll", EntryPoint = "LoadIconW")]
			static extern IntPtr LoadIcon (IntPtr instance, IntPtr name);

			static IntPtr Handle (Window window) => window.TryGetPlatformHandle ()?.Handle ?? IntPtr.Zero;

			internal static string? Show (Window window, bool sound)
			{
				var data = new NotifyIconData {
					Size = (uint) Marshal.SizeOf<NotifyIconData> (), Window = Handle (window), Id = 1, Flags = Info,
					Title = Title, Info = Text, InfoFlags = NoSound, Timeout = 5000
				};

				if (!Notify (Modify, ref data)) {
					data.Flags |= Icon | Tip;
					// The SDK embeds ApplicationIcon in the executable under the standard application icon ID.
					data.IconHandle = LoadIcon (GetModuleHandle (null), ApplicationIconId);
					data.Tip = Title;

					if (!Notify (Add, ref data))
						return "Windows could not show the new mail notification.";
				}

				if (sound && !PlaySound ("MailBeep", IntPtr.Zero, SoundAlias | SoundAsync | NoDefault | SystemNotification))
					return "Windows could not play the new mail sound.";

				return null;
			}

			internal static void Remove (Window window)
			{
				var data = new NotifyIconData { Size = (uint) Marshal.SizeOf<NotifyIconData> (), Window = Handle (window), Id = 1 };

				Notify (Delete, ref data);
			}
		}
	}
}
