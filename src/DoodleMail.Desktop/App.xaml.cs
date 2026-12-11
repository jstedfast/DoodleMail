// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Starts the DoodleMail desktop client and registers legacy character encodings for reading mail.
	/// </summary>
	/// <remarks>
	/// The code-page provider is registered before the first message is opened so that
	/// decoders can resolve legacy character sets declared by MIME text parts.
	/// </remarks>
	public partial class App : Application
	{
		ParserErrorLog? parserErrors;
		ActionTiming? closeTiming;
		ResourceDictionary? highContrastPalette;
		AppearanceMode appearance;
		AccentColorChoice accent;

		/// <summary>
		/// Updates the accent for primary actions, navigation, dropdown selections, checkboxes and radio buttons. High contrast uses the Windows selection colors.
		/// </summary>
		internal void ApplyAccent (AccentColorChoice choice)
		{
			bool dark = TryFindResource ("SolidBackgroundFillColorBaseBrush") is SolidColorBrush { Color: { R: < 128, G: < 128, B: < 128 } };
			var palette = new ThemePalette (choice, SystemParameters.HighContrast, dark);
			var fill = palette.Accent;
			var checkmark = palette.PrimaryButtonForeground;

			accent = choice;
			Resources[nameof (ThemePalette.Accent)] = fill;
			Resources["InterfaceAccentColor"] = fill.Color;
			Resources[nameof (ThemePalette.AccentForeground)] = palette.AccentForeground;
			Resources[nameof (ThemePalette.AccentText)] = palette.AccentText;
			Resources[nameof (ThemePalette.PrimaryButtonBackground)] = palette.PrimaryButtonBackground;
			Resources[nameof (ThemePalette.PrimaryButtonForeground)] = checkmark;
			Resources[nameof (ThemePalette.PrimaryButtonHover)] = palette.PrimaryButtonHover;
			Resources[nameof (ThemePalette.PrimaryButtonPressed)] = palette.PrimaryButtonPressed;
			Resources[nameof (ThemePalette.UnreadForeground)] = palette.UnreadForeground;
			var rowText = dark && !SystemParameters.HighContrast ? (SolidColorBrush) FindResource ("TextFillColorPrimaryBrush") : SystemColors.WindowTextBrush;
			Resources["MailRowForeground"] = rowText;
			Resources["MailRowTextColor"] = rowText.Color;
			Resources["MailRowDivider"] = SystemParameters.HighContrast ? SystemColors.WindowTextBrush :
				dark ? new SolidColorBrush (Color.FromRgb (0x52, 0x52, 0x52)) : FindResource ("ControlStrokeColorDefaultBrush");
			Resources["NeutralHoverBackground"] = dark ? new SolidColorBrush (Color.FromRgb (0x38, 0x38, 0x38)) :
				new SolidColorBrush (Color.FromRgb (0xEB, 0xEB, 0xEB));
			if (dark && !SystemParameters.HighContrast)
				Resources["MailColumnHeaderBackground"] = new SolidColorBrush (Color.FromRgb (0x1C, 0x1C, 0x1C));
			else
				Resources.Remove ("MailColumnHeaderBackground");

			Resources["MailNavigationBackground"] = dark && !SystemParameters.HighContrast ?
				new SolidColorBrush (Color.FromRgb (0x14, 0x14, 0x14)) : Brushes.Transparent;
			Resources["MailSurfaceBackground"] = SystemParameters.HighContrast ? SystemColors.WindowBrush :
				dark ? new SolidColorBrush (Color.FromRgb (0x29, 0x29, 0x29)) : Brushes.White;
			Resources[nameof (ThemePalette.MouseOverRowBackground)] = palette.MouseOverRowBackground;
			Resources[nameof (ThemePalette.FolderRowHoverBackground)] = palette.FolderRowHoverBackground;
			Resources[nameof (ThemePalette.SelectedRowBackground)] = palette.SelectedRowBackground;
			Resources[nameof (ThemePalette.SelectedRowOutline)] = palette.SelectedRowOutline;

			Resources["ComboBoxItemPillFillBrush"] = fill;
			Resources["CheckBoxCheckGlyphForeground"] = checkmark;
			Resources["CheckBoxCheckGlyphForegroundPressed"] = checkmark;
			Resources["RadioButtonCheckGlyphFill"] = checkmark;
			Resources["RadioButtonOuterEllipseCheckedFill"] = fill;
			Resources["RadioButtonOuterEllipseCheckedStroke"] = fill;

			foreach (var (state, shade) in new[] { ("", fill), ("PointerOver", palette.PrimaryButtonHover), ("Pressed", palette.PrimaryButtonPressed) }) {
				if (state.Length != 0)
					Resources["RadioButtonCheckOuterEllipseCheckedFill" + state] = shade;

				foreach (var selection in new[] { "Checked", "Indeterminate" }) {
					Resources["CheckBoxCheckBackgroundFill" + selection + state] = shade;
					Resources["CheckBoxCheckBackgroundStroke" + selection + state] = shade;
				}

			}
		}

		/// <summary>
		/// Refreshes mail colors after WPF changes the resolved light or dark window surface.
		/// </summary>
		internal void RefreshMailPalette ()
		{
			ApplyAccent (accent);
		}

		/// <summary>
		/// Applies the saved interface mode to all windows, deferring to Windows in high contrast.
		/// </summary>
		internal void ApplyAppearance (AppearanceMode mode)
		{
			appearance = mode;
			bool contrast = SystemParameters.HighContrast;
			// Fluent adds a 10-DIP inset inside top-level menu headers; the high-contrast template does not.
			Resources["FileMenuHeaderPadding"] = contrast ? new Thickness (0) : new Thickness (0, -7, 0, -7);
#pragma warning disable WPF0001 // WPF's application-wide runtime theme switch.
			ThemeMode = contrast ? ThemeMode.None : mode switch {
				AppearanceMode.System => ThemeMode.System,
				AppearanceMode.Light => ThemeMode.Light,
				AppearanceMode.Dark => ThemeMode.Dark,
				_ => throw new ArgumentOutOfRangeException (nameof (mode))
			};
#pragma warning restore WPF0001
			if (contrast) {
				highContrastPalette ??= new ResourceDictionary { Source = new Uri ("/DoodleMail.Desktop;component/HighContrastPalette.xaml", UriKind.Relative) };
				if (!Resources.MergedDictionaries.Contains (highContrastPalette))
					Resources.MergedDictionaries.Add (highContrastPalette);
			} else if (highContrastPalette != null) {
				Resources.MergedDictionaries.Remove (highContrastPalette);
			}
		}

		void OnSystemParametersChanged (object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName == nameof (SystemParameters.HighContrast))
				Dispatcher.InvokeAsync (() => {
					ApplyAppearance (appearance);
					ApplyAccent (accent);
				});
		}

		/// <summary>
		/// Starts the close timer on the first request and keeps it alive through application exit.
		/// </summary>
		internal ActionTiming BeginClose ()
		{
			return closeTiming ??= ActionTiming.Start ("MainWindow.CloseWindow");
		}

		/// <summary>
		/// Updates the font and spacing resources used by both message list layouts and the folder tree.
		/// </summary>
		internal void ApplyListDensity (ListDensity density)
		{
			const double point = 96d / 72d;
			var (offset, spacing) = density switch {
				ListDensity.Small => (-1, -1),
				ListDensity.Medium => (0, 0),
				ListDensity.Large => (2, 2),
				_ => throw new ArgumentOutOfRangeException (nameof (density))
			};
			var size = SystemFonts.MessageFontSize + offset * point;

			Resources["ListTextSize"] = size;
			Resources["ListSecondarySize"] = size - point;
			double previewLineHeight = Math.Ceiling ((size - point) * 1.4);
			Resources["PreviewLineHeight"] = previewLineHeight;
			Resources["TwoPreviewLinesHeight"] = 2 * previewLineHeight;
			Resources["CardPadding"] = new Thickness (6, 7 + spacing, 6, 7 + spacing);
			Resources["TableRowPadding"] = new Thickness (2, 2 + spacing, 2, 2 + spacing);
			Resources["FolderRowPadding"] = new Thickness (0, 4 + spacing, 1, 4 + spacing);
		}

		/// <summary>
		/// Applies the saved preview choice to card and table rows without reloading messages.
		/// </summary>
		internal void ApplyPreviewLayout (PreviewLayout layout)
		{
			Resources["CardPreviewLayout"] = layout == PreviewLayout.PaneBased ? PreviewLayout.OneLine : layout;
			Resources["TablePreviewLayout"] = layout == PreviewLayout.PaneBased ? PreviewLayout.Inline : layout;
		}

		/// <summary>
		/// Registers mail text encodings and starts parser diagnostics before raising the WPF startup event.
		/// </summary>
		/// <remarks>
		/// Startup handlers can open messages immediately: the code-page provider and parser log are already available.
		/// </remarks>
		/// <param name="e">Startup event data supplied by WPF.</param>
		protected override void OnStartup (StartupEventArgs e)
		{
			Encoding.RegisterProvider (CodePagesEncodingProvider.Instance);
			MailSecurity.RegisterBackend ();
			Preferences.User.DefaultTypography = MailTypography.CreateDefault (MailFontChoices.Families);
			ApplyAppearance (Preferences.User.Appearance);
			ApplyAccent (Preferences.User.AccentColor);
			SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
			ApplyListDensity (Preferences.User.Density);
			ApplyPreviewLayout (Preferences.User.ListPreviewLayout);
			Resources["SubjectFirst"] = Preferences.User.SubjectFirst;
			Resources["ShowDateHeaders"] = Preferences.User.ShowDateHeaders;
			Resources["ReadQuickActionVisibility"] = Preferences.User.ShowReadQuickAction ? Visibility.Visible : Visibility.Collapsed;
			Resources["MoveQuickActionVisibility"] = Preferences.User.ShowMoveQuickAction ? Visibility.Visible : Visibility.Collapsed;
			Resources["ShowFlagQuickAction"] = Preferences.User.ShowFlagQuickAction;
			Resources["DeleteQuickActionVisibility"] = Preferences.User.ShowDeleteQuickAction ? Visibility.Visible : Visibility.Collapsed;
			Resources["ArchiveQuickActionVisibility"] = Preferences.User.ShowArchiveQuickAction ? Visibility.Visible : Visibility.Collapsed;
			Resources["ReceivedDatePattern"] = Preferences.User.ReceivedDatePattern;
			Resources["ReceivedTimePattern"] = Preferences.User.ReceivedTimePattern;
			Resources["IndentConversations"] = Preferences.User.IndentConversations;
			Resources["ListSenderDisplay"] = Preferences.User.ListSenderDisplay;
			SetGravatar (Preferences.User.Get<bool> ("gravatarPhotos"));
			parserErrors = new ParserErrorLog (Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Logs"));
			base.OnStartup (e);
		}

		/// <summary>
		/// Raises the WPF exit event before shutting down parser diagnostics and action timing.
		/// </summary>
		/// <remarks>
		/// Diagnostics remain available while exit handlers run.
		/// </remarks>
		/// <param name="e">Exit event data supplied by WPF.</param>
		protected override void OnExit (ExitEventArgs e)
		{
			base.OnExit (e);
			SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
			parserErrors?.Dispose ();
			closeTiming?.Dispose ();
			ActionTiming.Shutdown ();
		}
	}
}
