// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using MimeKit.Cryptography;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Starts the Doodle Mail desktop client and registers legacy character encodings for reading mail.
	/// </summary>
	/// <remarks>
	/// The code-page provider is registered before the first message is opened so that
	/// decoders can resolve legacy character sets declared by MIME text parts.
	/// </remarks>
	public partial class App : Application
	{
		ResourceDictionary? highContrastPalette;
		ParserErrorLog? parserErrors;
		ActionTiming? closeTiming;
		AppearanceMode appearance;
		AccentColorChoice accent;
		Color searchHighlightColor;

		/// <summary>
		/// Gets the running application.
		/// </summary>
		/// <value>The Doodle Mail instance registered with Avalonia during startup.</value>
		internal static new App Current => (App) Application.Current!;

		/// <summary>
		/// Gets the main window, or <see langword="null"/> before it is created.
		/// </summary>
		/// <value>The window assigned to the classic desktop lifetime, or null if the lifetime or window is unavailable.</value>
		internal static Window? MainWindow => (Current.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

		/// <summary>
		/// Initializes MimeKit's cryptography module and loads the application resources declared in App.axaml.
		/// </summary>
		public override void Initialize ()
		{
			CryptographyModule.Initialize ();
			AvaloniaXamlLoader.Load (this);
		}

		/// <summary>
		/// Looks up an application resource for the current theme variant, or returns <see langword="null"/>.
		/// </summary>
		/// <param name="key">The application resource name.</param>
		/// <returns>The value resolved for the active theme, or null when the resource is missing.</returns>
		internal object? Resource (string key)
		{
			return TryGetResource (key, ActualThemeVariant, out var value) ? value : null;
		}

		/// <summary>
		/// Raised after the theme and accent brushes are ready for views that cannot bind to dynamic resources.
		/// </summary>
		internal event Action? PaletteChanged;

		/// <summary>
		/// Updates the accent for primary actions, navigation, dropdown selections, checkboxes and radio buttons. High contrast uses the desktop's selection colors.
		/// </summary>
		/// <param name="choice">The accent preference to retain across theme changes.</param>
		internal void ApplyAccent (AccentColorChoice choice)
		{
			bool contrast = SystemTheme.HighContrast;
			bool dark = ActualThemeVariant == ThemeVariant.Dark;
			var palette = new ThemePalette (choice, contrast, dark);
			var fill = palette.Accent;
			var checkmark = palette.PrimaryButtonForeground;
			var color = fill.Color;

			accent = choice;
			Resources[nameof (ThemePalette.Accent)] = fill;
			Resources["InterfaceAccentColor"] = color;
			Resources["SystemFillColorAttentionBrush"] = new SolidColorBrush (contrast ? SystemTheme.WindowTextColor : SystemTheme.AccentColor);
			// Avalonia's Fluent theme derives focus, selection and toggle colors from these.
			Resources["SystemAccentColor"] = color;
			Resources["SystemAccentColorDark1"] = Shade (color, 0.9);
			Resources["SystemAccentColorDark2"] = Shade (color, 0.8);
			Resources["SystemAccentColorDark3"] = Shade (color, 0.7);
			Resources["SystemAccentColorLight1"] = Tint (color, 0.2);
			Resources["SystemAccentColorLight2"] = Tint (color, 0.4);
			Resources["SystemAccentColorLight3"] = Tint (color, 0.6);
			Resources[nameof (ThemePalette.AccentForeground)] = palette.AccentForeground;
			Resources[nameof (ThemePalette.AccentText)] = palette.AccentText;
			Resources["ContactLinkBrush"] = contrast ? palette.AccentText : new SolidColorBrush (dark ? Color.FromRgb (117, 190, 255) : Color.FromRgb (0, 94, 166));
			Resources[nameof (ThemePalette.PrimaryButtonBackground)] = palette.PrimaryButtonBackground;
			Resources[nameof (ThemePalette.PrimaryButtonForeground)] = checkmark;
			Resources[nameof (ThemePalette.PrimaryButtonHover)] = palette.PrimaryButtonHover;
			Resources[nameof (ThemePalette.PrimaryButtonPressed)] = palette.PrimaryButtonPressed;
			Resources[nameof (ThemePalette.UnreadForeground)] = palette.UnreadForeground;
			var rowText = dark && !contrast ? (ISolidColorBrush) Resource ("TextFillColorPrimaryBrush")! : new SolidColorBrush (SystemTheme.WindowTextColor);
			Resources["MailRowForeground"] = rowText;
			Resources["MailRowTextColor"] = rowText.Color;
			Resources["MailRowDivider"] = contrast ? new SolidColorBrush (SystemTheme.WindowTextColor) :
				dark ? new SolidColorBrush (Color.FromRgb (0x52, 0x52, 0x52)) : Resource ("ControlStrokeColorDefaultBrush");
			Resources["NeutralHoverBackground"] = dark ? new SolidColorBrush (Color.FromRgb (0x38, 0x38, 0x38)) :
				new SolidColorBrush (Color.FromRgb (0xEB, 0xEB, 0xEB));
			Resources["MailColumnHeaderBackground"] = dark && !contrast ? new SolidColorBrush (Color.FromRgb (0x1C, 0x1C, 0x1C)) : Brushes.Transparent;
			Resources["NavigationSelectedBackground"] = dark && !contrast ? Brushes.Transparent : Resource ("ApplicationBackgroundBrush");

			Resources["MailNavigationBackground"] = dark && !contrast ?
				new SolidColorBrush (Color.FromRgb (0x14, 0x14, 0x14)) : Brushes.Transparent;
			Resources["MailSurfaceBackground"] = contrast ? new SolidColorBrush (SystemTheme.WindowColor) :
				dark ? new SolidColorBrush (Color.FromRgb (0x29, 0x29, 0x29)) : Brushes.White;
			Resources[nameof (ThemePalette.MouseOverRowBackground)] = palette.MouseOverRowBackground;
			Resources[nameof (ThemePalette.FolderRowHoverBackground)] = palette.FolderRowHoverBackground;
			Resources[nameof (ThemePalette.SelectedRowBackground)] = palette.SelectedRowBackground;
			Resources[nameof (ThemePalette.SelectedRowOutline)] = palette.SelectedRowOutline;

			Resources["ComboBoxItemPillFillBrush"] = fill;
			Resources["CheckBoxCheckGlyphForeground"] = checkmark;
			Resources["CheckBoxCheckGlyphForegroundChecked"] = checkmark;
			Resources["CheckBoxCheckGlyphForegroundPressed"] = checkmark;
			Resources["RadioButtonCheckGlyphFill"] = checkmark;
			Resources["RadioButtonOuterEllipseCheckedFill"] = fill;
			Resources["RadioButtonOuterEllipseCheckedStroke"] = fill;

			foreach (var (state, shade) in new[] { ("", fill), ("PointerOver", palette.PrimaryButtonHover), ("Pressed", palette.PrimaryButtonPressed) }) {
				if (state.Length != 0)
					Resources["RadioButtonOuterEllipseCheckedFill" + state] = shade;

				foreach (var selection in new[] { "Checked", "Indeterminate" }) {
					Resources["CheckBoxCheckBackgroundFill" + selection + state] = shade;
					Resources["CheckBoxCheckBackgroundStroke" + selection + state] = shade;
				}
			}

			PaletteChanged?.Invoke ();
		}

		/// <summary>
		/// Updates visible search matches, using the desktop's selection colors in high contrast.
		/// </summary>
		/// <param name="color">The opaque background to retain across system theme changes.</param>
		internal void ApplySearchHighlight (Color color)
		{
			bool contrast = SystemTheme.HighContrast;

			searchHighlightColor = color;
			Resources["SearchHighlight"] = new SolidColorBrush (contrast ? SystemTheme.HighlightColor : color);
			Resources["SearchHighlightText"] = contrast ? new SolidColorBrush (SystemTheme.HighlightTextColor) : ThemePalette.ContrastingText (color);
		}

		static Color Shade (Color color, double factor)
		{
			return Color.FromRgb ((byte) (color.R * factor), (byte) (color.G * factor), (byte) (color.B * factor));
		}

		static Color Tint (Color color, double amount)
		{
			return Color.FromRgb ((byte) (color.R + (255 - color.R) * amount), (byte) (color.G + (255 - color.G) * amount), (byte) (color.B + (255 - color.B) * amount));
		}

		/// <summary>
		/// Refreshes mail colors after the resolved light or dark theme variant changes.
		/// </summary>
		internal void RefreshMailPalette ()
		{
			ApplyAccent (accent);
		}

		/// <summary>
		/// Applies the saved interface mode to all windows, deferring to the desktop in high contrast.
		/// </summary>
		/// <param name="mode">The preferred system, light or dark theme.</param>
		/// <exception cref="ArgumentOutOfRangeException">
		/// High contrast is off and the mode is not a recognized appearance preference.
		/// </exception>
		internal void ApplyAppearance (AppearanceMode mode)
		{
			bool contrast = SystemTheme.HighContrast;

			appearance = mode;

			Resources["FileMenuHeaderPadding"] = new Thickness (10, 4);
			RequestedThemeVariant = contrast ? ThemeVariant.Default : mode switch {
				AppearanceMode.System => ThemeVariant.Default,
				AppearanceMode.Light => ThemeVariant.Light,
				AppearanceMode.Dark => ThemeVariant.Dark,
				_ => throw new ArgumentOutOfRangeException (nameof (mode))
			};

			if (highContrastPalette != null)
				Resources.MergedDictionaries.Remove (highContrastPalette);

			if (contrast)
				Resources.MergedDictionaries.Add (highContrastPalette = HighContrastPalette ());
		}

		/// <summary>
		/// Maps the Fluent surface and text keys to plain desktop colors, as WPF's high-contrast palette did.
		/// </summary>
		static ResourceDictionary HighContrastPalette ()
		{
			var window = new SolidColorBrush (SystemTheme.WindowColor);
			var text = new SolidColorBrush (SystemTheme.WindowTextColor);
			var gray = new SolidColorBrush (SystemTheme.GrayTextColor);
			var palette = new ResourceDictionary ();

			foreach (var key in new[] { "ApplicationBackgroundBrush", "SolidBackgroundFillColorBaseBrush", "SolidBackgroundFillColorQuarternaryBrush",
				"SolidBackgroundFillColorTertiaryBrush", "SolidBackgroundFillColorSecondaryBrush", "ControlAltFillColorTertiaryBrush" })
				palette[key] = window;

			foreach (var key in new[] { "TextFillColorPrimaryBrush", "ControlStrokeColorDefaultBrush", "ControlStrongStrokeColorDefaultBrush",
				"SystemFillColorAttentionBrush", "SystemFillColorCautionBrush", "SurfaceStrokeColorDefaultBrush", "AccentTextFillColorPrimaryBrush",
				"SystemFillColorSuccessBrush", "SystemFillColorCriticalBrush", "ReplyIconBrush", "ForwardIconBrush" })
				palette[key] = text;

			palette["TextFillColorSecondaryBrush"] = gray;
			palette["TextFillColorDisabledBrush"] = gray;
			palette["SubtleFillColorTertiaryBrush"] = Brushes.Transparent;
			palette["ControlStrokeColorDefault"] = SystemTheme.WindowTextColor;

			return palette;
		}

		void OnSystemThemeChanged (object? sender, EventArgs e)
		{
			ApplyAppearance (appearance);
			ApplyAccent (accent);
			ApplySearchHighlight (searchHighlightColor);
		}

		/// <summary>
		/// Starts the close timer on the first request and keeps it alive through application exit.
		/// </summary>
		/// <returns>The application-owned timing shared by all stages of shutdown.</returns>
		internal ActionTiming BeginClose ()
		{
			return closeTiming ??= ActionTiming.Start ("MainWindow.CloseWindow");
		}

		/// <summary>
		/// Updates the font and spacing resources used by both message list layouts and the folder tree.
		/// </summary>
		/// <param name="density">The relative size of list text, row spacing and contact pictures.</param>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The density is not small, medium or large.
		/// </exception>
		internal void ApplyListDensity (ListDensity density)
		{
			const double point = 96d / 72d;
			var (offset, spacing) = density switch {
				ListDensity.Small => (-1, -1),
				ListDensity.Medium => (0, 0),
				ListDensity.Large => (2, 2),
				_ => throw new ArgumentOutOfRangeException (nameof (density))
			};
			var size = SystemTheme.MessageFontSize + offset * point;

			Resources["ListTextSize"] = size;
			Resources["ListSecondarySize"] = size - point;

			var (contactHeight, avatarSize) = density switch {
				ListDensity.Small => (40d, 24d),
				ListDensity.Medium => (46d, 28d),
				_ => (69d, 32d)
			};

			Resources["ContactRowHeight"] = contactHeight;
			Resources["ContactAvatarSize"] = avatarSize;
			Resources["ContactShowSubtitle"] = density != ListDensity.Small;
			Resources["ContactInfoOrientation"] = density == ListDensity.Small ? Avalonia.Layout.Orientation.Horizontal : Avalonia.Layout.Orientation.Vertical;

			double previewLineHeight = Math.Ceiling ((size - point) * 1.4);
			Resources["PreviewLineHeight"] = previewLineHeight;
			Resources["TwoPreviewLinesHeight"] = 2 * previewLineHeight;
			Resources["CardPadding"] = new Thickness (6, 7 + spacing, 6, 7 + spacing);
			Resources["TableRowPadding"] = new Thickness (2, 2 + spacing, 2, 2 + spacing);
			Resources["FolderRowPadding"] = new Thickness (0, 3 + spacing, 1, 3 + spacing);
		}

		/// <summary>
		/// Applies the saved preview choice to card and table rows without reloading messages.
		/// </summary>
		/// <param name="layout">The selected preview style. Pane-based previews use one line on cards and inline text in tables.</param>
		internal void ApplyPreviewLayout (PreviewLayout layout)
		{
			Resources["CardPreviewLayout"] = layout == PreviewLayout.PaneBased ? PreviewLayout.OneLine : layout;
			Resources["TablePreviewLayout"] = layout == PreviewLayout.PaneBased ? PreviewLayout.Inline : layout;
		}

		/// <summary>
		/// Shows or hides one of the message row quick actions everywhere it is drawn.
		/// </summary>
		/// <remarks>
		/// The resource keys are <c>ReadQuickActionVisible</c>, <c>MoveQuickActionVisible</c>, <c>DeleteQuickActionVisible</c>
		/// and <c>ArchiveQuickActionVisible</c>; views bind <c>IsVisible</c> to them with <c>DynamicResource</c>.
		/// </remarks>
		/// <param name="key">The visibility resource for the selected action.</param>
		/// <param name="visible">True to show the action on message rows; false to hide it.</param>
		internal void SetQuickActionVisible (string key, bool visible)
		{
			Resources[key] = visible;
		}

		/// <summary>
		/// Registers mail text encodings and starts parser diagnostics, then opens the main window.
		/// </summary>
		/// <remarks>
		/// The main window can open messages immediately: the code-page provider and parser log are already available.
		/// </remarks>
		public override void OnFrameworkInitializationCompleted ()
		{
			Encoding.RegisterProvider (CodePagesEncodingProvider.Instance);
			MailSecurity.RegisterBackend ();
			Preferences.User.DefaultTypography = MailTypography.CreateDefault (MailFontChoices.Families);
			SystemTheme.Watch (this);
			ApplyAppearance (Preferences.User.Appearance);
			ApplyAccent (Preferences.User.AccentColor);
			ApplySearchHighlight (Color.Parse (Preferences.User.SearchHighlightColor));
			SystemTheme.Changed += OnSystemThemeChanged;
			ApplyListDensity (Preferences.User.Density);
			ApplyPreviewLayout (Preferences.User.ListPreviewLayout);
			Resources["SubjectFirst"] = Preferences.User.SubjectFirst;
			Resources["ContactLastNameFirst"] = Preferences.User.ContactLastNameFirst;
			Resources["ShowDateHeaders"] = Preferences.User.ShowDateHeaders;
			Resources["ReadQuickActionVisible"] = Preferences.User.ShowReadQuickAction;
			Resources["MoveQuickActionVisible"] = Preferences.User.ShowMoveQuickAction;
			Resources["ShowFlagQuickAction"] = Preferences.User.ShowFlagQuickAction;
			Resources["DeleteQuickActionVisible"] = Preferences.User.ShowDeleteQuickAction;
			Resources["ArchiveQuickActionVisible"] = Preferences.User.ShowArchiveQuickAction;
			Resources["ReceivedDatePattern"] = Preferences.User.ReceivedDatePattern;
			Resources["ReceivedTimePattern"] = Preferences.User.ReceivedTimePattern;
			Resources["IndentConversations"] = Preferences.User.ListGrouping == MessageGrouping.Thread;
			Resources["ListSenderDisplay"] = Preferences.User.ListSenderDisplay;
			ApplySenderPhotos ();
			parserErrors = new ParserErrorLog (Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Logs"));

			if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
				WindowSizePreference.LimitStartupSizes ();
				desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
				desktop.MainWindow = new MainWindow ();
				desktop.Exit += OnExit;
			}

			base.OnFrameworkInitializationCompleted ();
		}

		/// <summary>
		/// Shuts down parser diagnostics and action timing after the last window has closed.
		/// </summary>
		/// <remarks>
		/// Diagnostics remain available while window closing handlers run.
		/// </remarks>
		void OnExit (object? sender, ControlledApplicationLifetimeExitEventArgs e)
		{
			SystemTheme.Changed -= OnSystemThemeChanged;
			parserErrors?.Dispose ();
			closeTiming?.Dispose ();
			ActionTiming.Shutdown ();
		}
	}
}
