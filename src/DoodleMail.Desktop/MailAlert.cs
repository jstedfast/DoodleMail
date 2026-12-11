// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shows a silent Windows notification so that only the selected mail sound can accompany it.
	/// </summary>
	internal static class MailAlert
	{
		const uint SoundAsync = 1, NoDefault = 2, SoundAlias = 0x10000, SystemNotification = 0x200000;
		const uint Icon = 2, Tip = 4, Info = 16, NoSound = 16;
		const uint Add = 0, Modify = 1, Delete = 2;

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

		/// <summary>
		/// Starts the user's configured Windows new mail sound without substituting a generic beep.
		/// </summary>
		internal static bool PlayWindowsSound () => PlaySound ("MailBeep", IntPtr.Zero, SoundAlias | SoundAsync | NoDefault | SystemNotification);

		/// <summary>
		/// Shows the arrival alert, registering the borrowed icon if Explorer does not already have it.
		/// </summary>
		internal static bool Show (IntPtr window, IntPtr icon)
		{
			var data = new NotifyIconData {
				Size = (uint) Marshal.SizeOf<NotifyIconData> (), Window = window, Id = 1, Flags = Info,
				Title = "DoodleMail", Info = "New mail has arrived in your Inbox.", InfoFlags = NoSound, Timeout = 5000
			};

			if (Notify (Modify, ref data))
				return true;

			data.Flags |= Icon | Tip;
			data.IconHandle = icon;
			data.Tip = "DoodleMail";

			return Notify (Add, ref data);
		}

		/// <summary>
		/// Removes the notification area icon belonging to this window, if present.
		/// </summary>
		internal static void Remove (IntPtr window)
		{
			var data = new NotifyIconData { Size = (uint) Marshal.SizeOf<NotifyIconData> (), Window = window, Id = 1 };

			Notify (Delete, ref data);
		}
	}
}
