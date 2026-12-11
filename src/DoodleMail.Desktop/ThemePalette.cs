// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Defines the accent brushes shared by mail views, primary actions and WPF control templates.
	/// </summary>
	internal sealed class ThemePalette
	{
		/// <summary>
		/// Creates the palette for the chosen swatch, substituting Windows system colors in high contrast.
		/// </summary>
		internal ThemePalette (AccentColorChoice choice, bool highContrast, bool dark)
		{
			var swatch = Swatch (choice);
			var color = swatch.Color;
			double luminance = 0.2126 * color.ScR + 0.7152 * color.ScG + 0.0722 * color.ScB;

			Accent = highContrast ? SystemColors.HighlightBrush : swatch;
			AccentForeground = highContrast ? SystemColors.WindowTextBrush : swatch;
			AccentText = highContrast ? SystemColors.HighlightTextBrush : luminance > 0.179 ? Brushes.Black : Brushes.White;
			PrimaryButtonForeground = highContrast ? SystemColors.HighlightTextBrush : Brushes.White;
			MouseOverRowBackground = highContrast ? Brushes.Transparent : Brush (Color.FromArgb (28, color.R, color.G, color.B));

			if (dark && !highContrast && choice == AccentColorChoice.Orange) {
				FolderRowHoverBackground = Brush (Color.FromRgb (0x73, 0x1F, 0x06));
				UnreadForeground = Brush (Color.FromRgb (0xF7, 0x5B, 0x23));
				PrimaryButtonBackground = Brush (Color.FromRgb (0xAB, 0x2F, 0x05));
				PrimaryButtonHover = Darken (PrimaryButtonBackground.Color, 0.96);
				PrimaryButtonPressed = Darken (PrimaryButtonBackground.Color, 0.86);
			} else {
				FolderRowHoverBackground = MouseOverRowBackground;
				PrimaryButtonBackground = highContrast ? Accent : Darken (color, 0.93);
				PrimaryButtonHover = highContrast ? Accent : Darken (color, 0.9);
				PrimaryButtonPressed = highContrast ? Accent : Darken (color, 0.8);
				UnreadForeground = highContrast ? SystemColors.WindowTextBrush : PrimaryButtonBackground;
			}

			SelectedRowBackground = highContrast ? Accent : Brush (Color.FromArgb (60, color.R, color.G, color.B));
			SelectedRowOutline = Accent;
		}

		/// <summary>
		/// Gets the fill used for focus indicators and selected controls.
		/// </summary>
		internal SolidColorBrush Accent { get; }

		/// <summary>
		/// Gets the accent for glyphs drawn on the window background.
		/// </summary>
		internal SolidColorBrush AccentForeground { get; }

		/// <summary>
		/// Gets contrasting text for the undarkened accent fill.
		/// </summary>
		internal SolidColorBrush AccentText { get; }

		/// <summary>
		/// Gets the resting fill for primary action buttons.
		/// </summary>
		internal SolidColorBrush PrimaryButtonBackground { get; }

		/// <summary>
		/// Gets the text and glyph brush for primary actions.
		/// </summary>
		internal SolidColorBrush PrimaryButtonForeground { get; }

		/// <summary>
		/// Gets the fill for a primary action under the pointer.
		/// </summary>
		internal SolidColorBrush PrimaryButtonHover { get; }

		/// <summary>
		/// Gets the fill for a pressed primary action.
		/// </summary>
		internal SolidColorBrush PrimaryButtonPressed { get; }

		/// <summary>
		/// Gets the text brush for unread messages and folder counts.
		/// </summary>
		internal SolidColorBrush UnreadForeground { get; }

		/// <summary>
		/// Gets the background of a selected message row.
		/// </summary>
		internal SolidColorBrush SelectedRowBackground { get; }

		/// <summary>
		/// Gets the border of a selected message row.
		/// </summary>
		internal SolidColorBrush SelectedRowOutline { get; }

		/// <summary>
		/// Gets the background of a message row under the pointer.
		/// </summary>
		internal SolidColorBrush MouseOverRowBackground { get; }

		/// <summary>
		/// Gets the background of an unselected folder row under the pointer.
		/// </summary>
		internal SolidColorBrush FolderRowHoverBackground { get; }

		/// <summary>
		/// Returns the original picker color, independent of high-contrast substitutions.
		/// </summary>
		internal static SolidColorBrush Swatch (AccentColorChoice choice)
		{
			return Brush (choice switch {
				AccentColorChoice.Blue => Color.FromRgb (0x00, 0x78, 0xD4),
				AccentColorChoice.Orange => Color.FromRgb (0xE6, 0x56, 0x32),
				AccentColorChoice.Red => Color.FromRgb (0xD3, 0x2D, 0x4A),
				AccentColorChoice.Green => Color.FromRgb (0x4F, 0xA4, 0x78),
				AccentColorChoice.Purple => Color.FromRgb (0x8C, 0x1A, 0xF0),
				AccentColorChoice.Pink => Color.FromRgb (0xEB, 0x57, 0xA3),
				_ => throw new ArgumentOutOfRangeException (nameof (choice))
			});
		}

		/// <summary>
		/// Applies the Settings navigation and page surfaces for the resolved WPF theme.
		/// </summary>
		internal static void ApplySettingsSurfaces (Window window)
		{
			bool dark = !SystemParameters.HighContrast && window.Background is SolidColorBrush { Color: { R: < 128, G: < 128, B: < 128 } };
			var resources = window.Resources;

			resources["SettingsRailBackground"] = dark ? Brush (Color.FromRgb (0x14, 0x14, 0x14)) : window.FindResource ("SolidBackgroundFillColorBaseBrush");
			resources["SettingsPageBackground"] = dark ? Brush (Color.FromRgb (0x29, 0x29, 0x29)) : window.FindResource ("SolidBackgroundFillColorQuarternaryBrush");
			resources["SettingsRailDivider"] = dark ? Brush (Color.FromRgb (0x52, 0x52, 0x52)) : window.FindResource ("ControlStrokeColorDefaultBrush");
			resources["SettingsPageDivider"] = dark ? Brush (Color.FromRgb (0x3D, 0x3D, 0x3D)) : window.FindResource ("ControlStrokeColorDefaultBrush");
			resources["SettingsSelectedPageBackground"] = dark ? Brushes.Transparent : window.FindResource ("SolidBackgroundFillColorTertiaryBrush");
			resources["SettingsSelectedCategoryBackground"] = dark ? Brushes.Transparent : window.FindResource ("ApplicationBackgroundBrush");
		}

		static SolidColorBrush Darken (Color color, double factor)
		{
			return Brush (Color.FromRgb ((byte) (color.R * factor), (byte) (color.G * factor), (byte) (color.B * factor)));
		}

		static SolidColorBrush Brush (Color color)
		{
			var brush = new SolidColorBrush (color);

			brush.Freeze ();
			return brush;
		}
	}
}
