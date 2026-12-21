// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;

namespace DoodleMail.Desktop.Web {
	/// <summary>
	/// Delivers keyboard input to the offscreen WebKitGTK view with the correct shift level.
	/// </summary>
	/// <remarks>
	/// Avalonia.Controls.WebView (through 12.1.2) translates each key with the keyboard state XOR Shift, Caps Lock, Ctrl
	/// and Alt, so on a German layout ß typed "?", Shift+ß typed "ẞ" and AltGr+ß typed "¿". This sends the same GDK key
	/// events it would, with the keyval of the character Avalonia resolved for the key (so AltGr, Caps Lock and the layout
	/// apply under X11 and Wayland alike), and marks the Avalonia key event handled so the package does not send its own.
	/// Keys without a character are translated with Avalonia's Shift; keys it cannot map are left to the package.
	/// </remarks>
	[SupportedOSPlatform ("linux")]
	static class WebKitGtkKeyboard
	{
		const string Glib = "libglib-2.0.so.0", Gobject = "libgobject-2.0.so.0", Gtk = "libgtk-3.so.0", Gdk = "libgdk-3.so.0";
		const int GdkKeyPress = 8, GdkKeyRelease = 9;
		const uint ShiftMask = 1, ControlMask = 4, Mod1Mask = 8, MetaMask = 0x10000000;

		// The package's PhysicalKey → X keycode table; null if a later version moves it.
		static readonly Func<PhysicalKey, ushort>? scanCode = FindScanCodeTable ();

		/// <summary>
		/// Routes the view's key events through <see cref="Send"/> once its adapter is WebKitGTK.
		/// </summary>
		/// <remarks>
		/// Attach once when creating the view. If the package's scan-code table is unavailable,
		/// the view keeps its normal key handling without installing any event handlers.
		/// </remarks>
		/// <param name="view">Offscreen native web view that receives Avalonia key presses and releases.</param>
		internal static void Attach (NativeWebView view)
		{
			if (scanCode == null)
				return;

			view.AddHandler (InputElement.KeyDownEvent, (_, e) => OnKey (view, e, true), RoutingStrategies.Tunnel);
			view.AddHandler (InputElement.KeyUpEvent, (_, e) => OnKey (view, e, false), RoutingStrategies.Tunnel);
		}

		// Keeps the method when the app is trimmed or compiled ahead of time.
		[DynamicDependency ("ScanCodeFromPhysicalKey", "Avalonia.Controls.Gtk.KeyTransform", "Avalonia.Controls.WebView")]
		[UnconditionalSuppressMessage ("Trimming", "IL2026", Justification = "The method is kept by DynamicDependency; a missing type falls back to the package's key handling.")]
		static Func<PhysicalKey, ushort>? FindScanCodeTable ()
		{
			var method = typeof (WebViewAdapterInfo).Assembly.GetType ("Avalonia.Controls.Gtk.KeyTransform")?
				.GetMethod ("ScanCodeFromPhysicalKey", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, [typeof (PhysicalKey)]);

			return method?.ReturnType == typeof (ushort) ? method.CreateDelegate<Func<PhysicalKey, ushort>> () : null;
		}

		static void OnKey (NativeWebView view, KeyEventArgs e, bool press)
		{
			if (e.Handled || view.AdapterInfo?.Type != WebViewAdapterType.WebKitGtk ||
				view.TryGetPlatformHandle () is not IGtkWebViewPlatformHandle { WebKitWebView: var webView } || webView == IntPtr.Zero)
				return;

			var keycode = scanCode! (e.PhysicalKey);
			if (keycode == 0)
				return;

			uint modifiers = 0;
			if (e.KeyModifiers.HasFlag (KeyModifiers.Shift))
				modifiers |= ShiftMask;
			if (e.KeyModifiers.HasFlag (KeyModifiers.Control))
				modifiers |= ControlMask;
			if (e.KeyModifiers.HasFlag (KeyModifiers.Alt))
				modifiers |= Mod1Mask;
			if (e.KeyModifiers.HasFlag (KeyModifiers.Meta))
				modifiers |= MetaMask;

			// The character Avalonia resolved for the key, with AltGr and Caps Lock applied. GTK's own keyboard state cannot
			// supply those under Wayland: its separate connection only hears modifiers for surfaces it focuses.
			var symbol = e.KeySymbol is { } text && Rune.TryGetRuneAt (text, 0, out var rune) && rune.Utf16SequenceLength == text.Length &&
				!Rune.IsControl (rune) ? (uint) rune.Value : 0;

			Post (new KeyRequest (webView, press, keycode, modifiers, symbol));
			e.Handled = true;
		}

		sealed record KeyRequest (IntPtr WebView, bool Press, ushort Keycode, uint Modifiers, uint Symbol);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		delegate int SourceFunc (IntPtr data);

		// Kept alive for the process: GLib holds its function pointer.
		static readonly SourceFunc onIdle = OnIdle;

		// GTK may only be used on the GLib thread the package runs; idle callbacks run there in the order they were added.
		static void Post (KeyRequest request)
		{
			var handle = GCHandle.Alloc (request);
			g_idle_add (onIdle, GCHandle.ToIntPtr (handle));
		}

		static int OnIdle (IntPtr data)
		{
			var handle = GCHandle.FromIntPtr (data);
			try {
				Send ((KeyRequest) handle.Target!);
			} catch (Exception ex) {
				System.Diagnostics.Trace.TraceWarning ("Could not deliver a key to WebKitGTK: " + ex.Message);
			} finally {
				handle.Free ();
			}
			return 0; // G_SOURCE_REMOVE
		}

		static void Send (KeyRequest request)
		{
			var window = gtk_widget_get_window (request.WebView);
			if (window == IntPtr.Zero)
				return;

			var display = gdk_display_get_default ();
			var keymap = gdk_keymap_get_for_display (display);

			// Caps Lock, Num Lock and AltGr come from GTK's keyboard state where it has one (X11); Shift, Ctrl, Alt and Super
			// from the event.
			var keyboardState = gdk_keymap_get_modifier_state (keymap) & ~(ShiftMask | ControlMask | Mod1Mask | MetaMask);
			var translateState = keyboardState | (request.Modifiers & ShiftMask);

			if (!gdk_keymap_translate_keyboard_state (keymap, request.Keycode, translateState, 0, out var keyval, out var group, out _, out _))
				return;

			if (request.Symbol != 0 && gdk_unicode_to_keyval (request.Symbol) is var symbolKeyval and not 0)
				keyval = symbolKeyval;

			var ev = gdk_event_new (request.Press ? GdkKeyPress : GdkKeyRelease);
			try {
				// gdk_event_free releases the window reference.
				Marshal.WriteIntPtr (ev, Offset (nameof (GdkEventKey.window)), g_object_ref (window));
				Marshal.WriteByte (ev, Offset (nameof (GdkEventKey.send_event)), 1);
				Marshal.WriteInt32 (ev, Offset (nameof (GdkEventKey.state)), (int) (keyboardState | request.Modifiers));
				Marshal.WriteInt32 (ev, Offset (nameof (GdkEventKey.keyval)), (int) keyval);
				Marshal.WriteInt16 (ev, Offset (nameof (GdkEventKey.hardware_keycode)), (short) request.Keycode);
				Marshal.WriteByte (ev, Offset (nameof (GdkEventKey.group)), (byte) group);
				gdk_event_set_device (ev, gdk_seat_get_keyboard (gdk_display_get_default_seat (display)));
				gdk_event_put (ev);
			} finally {
				gdk_event_free (ev);
			}
		}

		static int Offset (string field) => (int) Marshal.OffsetOf<GdkEventKey> (field);

		// GdkEventKey from GDK 3, up to the fields this writes; gdk_event_new zeroes the rest.
		[StructLayout (LayoutKind.Sequential)]
		struct GdkEventKey
		{
			/// <summary>
			/// GDK event kind selected when allocating a key press or release.
			/// </summary>
			public int type;
			/// <summary>
			/// Target GDK window whose reference is released with the event.
			/// </summary>
			public IntPtr window;
			/// <summary>
			/// Nonzero to identify the event as explicitly sent rather than delivered by the window system.
			/// </summary>
			public sbyte send_event;
			/// <summary>
			/// Event timestamp in milliseconds, left at zero for synthesized input.
			/// </summary>
			public uint time;
			/// <summary>
			/// GDK modifier mask combining keyboard state with the modifiers reported by Avalonia.
			/// </summary>
			public uint state;
			/// <summary>
			/// Key symbol resolved from the typed character or the active GTK keymap.
			/// </summary>
			public uint keyval;
			/// <summary>
			/// Byte count for the legacy text buffer, left at zero because the event uses a key symbol.
			/// </summary>
			public int length;
			/// <summary>
			/// Pointer to the unused legacy key string, retained for native field alignment.
			/// </summary>
			public IntPtr text;
			/// <summary>
			/// Native keycode corresponding to the physical key, independent of the character it produces.
			/// </summary>
			public ushort hardware_keycode;
			/// <summary>
			/// Effective keyboard layout group returned by GDK's keymap translation.
			/// </summary>
			public byte group;
		}

		[DllImport (Glib)] static extern uint g_idle_add (SourceFunc function, IntPtr data);
		[DllImport (Gobject)] static extern IntPtr g_object_ref (IntPtr instance);
		[DllImport (Gtk)] static extern IntPtr gtk_widget_get_window (IntPtr widget);
		[DllImport (Gdk)] static extern IntPtr gdk_display_get_default ();
		[DllImport (Gdk)] static extern IntPtr gdk_display_get_default_seat (IntPtr display);
		[DllImport (Gdk)] static extern IntPtr gdk_seat_get_keyboard (IntPtr seat);
		[DllImport (Gdk)] static extern IntPtr gdk_keymap_get_for_display (IntPtr display);
		[DllImport (Gdk)] static extern uint gdk_keymap_get_modifier_state (IntPtr keymap);
		[DllImport (Gdk)] [return: MarshalAs (UnmanagedType.Bool)]
		static extern bool gdk_keymap_translate_keyboard_state (IntPtr keymap, uint keycode, uint state, int group, out uint keyval, out int effectiveGroup, out int level, out uint consumed);
		[DllImport (Gdk)] static extern uint gdk_unicode_to_keyval (uint codepoint);
		[DllImport (Gdk)] static extern IntPtr gdk_event_new (int type);
		[DllImport (Gdk)] static extern void gdk_event_set_device (IntPtr ev, IntPtr device);
		[DllImport (Gdk)] static extern void gdk_event_put (IntPtr ev);
		[DllImport (Gdk)] static extern void gdk_event_free (IntPtr ev);
	}
}
