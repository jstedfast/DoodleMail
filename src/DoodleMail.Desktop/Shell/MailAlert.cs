// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shows the desktop notification for new Inbox mail and plays the platform's new-mail sound.
	/// </summary>
	/// <remarks>
	/// On Windows the main window owns a notification-area icon. On freedesktop systems
	/// libnotify asks the notification server to show the alert and optionally play the
	/// <c>message-new-email</c> theme sound. Callers can display reported failures in the status bar.
	/// </remarks>
	internal static class MailAlert
	{
		const string Title = "Doodle Mail", Text = "New mail has arrived in your Inbox.";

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
		/// <param name="window">The main window used to show the Windows notification. Ignored on other platforms.</param>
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

			/// <summary>
			/// Posts a new-mail alert through the desktop notification service.
			/// </summary>
			/// <remarks>
			/// Initializes libnotify on first use and keeps a reference to the latest notification
			/// so it can be closed when the application exits.
			/// </remarks>
			/// <param name="sound">True to request the desktop theme's new-mail sound.</param>
			/// <returns>Null on success, or a status message if initialization or display failed.</returns>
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

			/// <summary>
			/// Asks the desktop to close the latest notification and releases its native reference, if any.
			/// </summary>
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

			/// <summary>
			/// Supplies the Windows shell with the notification icon identity and balloon contents.
			/// </summary>
			/// <remarks>
			/// Field order and fixed string capacities match the Unicode NOTIFYICONDATA layout.
			/// Unused members preserve the offsets of later fields.
			/// </remarks>
			[StructLayout (LayoutKind.Sequential, CharSet = CharSet.Unicode)]
			struct NotifyIconData
			{
				/// <summary>
				/// Size of the marshaled structure in bytes.
				/// </summary>
				public uint Size;
				/// <summary>
				/// Native handle of the window that owns the icon.
				/// </summary>
				public IntPtr Window;
				/// <summary>
				/// Id identifies the icon within the window, Flags selects supplied fields, and Callback is the optional window message number.
				/// </summary>
				public uint Id, Flags, Callback;
				/// <summary>
				/// Handle of the application icon displayed in the notification area.
				/// </summary>
				public IntPtr IconHandle;
				/// <summary>
				/// Tooltip text shown when the pointer rests on the icon.
				/// </summary>
				[MarshalAs (UnmanagedType.ByValTStr, SizeConst = 128)] public string? Tip;
				/// <summary>
				/// State supplies the icon state bits and StateMask selects which bits to update.
				/// </summary>
				public uint State, StateMask;
				/// <summary>
				/// Body text of the new-mail balloon.
				/// </summary>
				[MarshalAs (UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
				/// <summary>
				/// Requested balloon duration in milliseconds on Windows versions that honor it.
				/// </summary>
				public uint Timeout;
				/// <summary>
				/// Caption displayed above the balloon text.
				/// </summary>
				[MarshalAs (UnmanagedType.ByValTStr, SizeConst = 64)] public string? Title;
				/// <summary>
				/// Balloon options, including suppression of the shell's default sound.
				/// </summary>
				public uint InfoFlags;
				/// <summary>
				/// Optional globally unique icon identifier, unused because this icon is identified by window and ID.
				/// </summary>
				public Guid Guid;
				/// <summary>
				/// Optional custom balloon icon handle, left unset for new mail.
				/// </summary>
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

			/// <summary>
			/// Refreshes the Windows new-mail balloon, adding the notification icon if necessary.
			/// </summary>
			/// <remarks>
			/// The balloon's default sound is suppressed. A failure to start the separate
			/// asynchronous MailBeep sound does not remove the displayed notification.
			/// </remarks>
			/// <param name="window">Main window whose native handle identifies the icon owner.</param>
			/// <param name="sound">True to play the Windows new-mail sound after showing the balloon.</param>
			/// <returns>Null on success, or a status message identifying a notification or sound failure.</returns>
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

			/// <summary>
			/// Requests deletion of the new-mail icon from the Windows notification area.
			/// </summary>
			/// <param name="window">Window whose handle was used to register the icon.</param>
			internal static void Remove (Window window)
			{
				var data = new NotifyIconData { Size = (uint) Marshal.SizeOf<NotifyIconData> (), Window = Handle (window), Id = 1 };

				Notify (Delete, ref data);
			}
		}
	}
}
