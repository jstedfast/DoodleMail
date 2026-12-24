// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Provides color, character and paragraph formatting for an <see cref="HtmlEditor"/>.
	/// </summary>
	/// <remarks>
	/// Call <see cref="Attach"/> before issuing commands. The editor retains the selection while the menu has focus.
	/// </remarks>
	public partial class FormattingOptionsMenu : ContextMenu
	{
		HtmlEditor? editor;

		HtmlEditor Editor => editor ?? throw new InvalidOperationException ("Attach the formatting menu to an editor before use.");

		/// <summary>
		/// Gets the context menu style key, so that the menu keeps the theme's context menu appearance.
		/// </summary>
		/// <value>The <see cref="ContextMenu"/> type.</value>
		protected override Type StyleKeyOverride => typeof (ContextMenu);

		/// <summary>
		/// Creates the formatting menu and its color palettes.
		/// </summary>
		/// <remarks>
		/// The font and highlight swatches are available immediately, but no editor is selected at construction.
		/// </remarks>
		public FormattingOptionsMenu ()
		{
			InitializeComponent ();
			InitializeColorPalettes ();
		}

		/// <summary>
		/// Targets formatting at the supplied editor.
		/// </summary>
		/// <remarks>
		/// The editor reports formatting changes itself through <see cref="HtmlEditor.StateChanged"/>, so the owner
		/// refreshes its toolbar from that event rather than from this menu.
		/// </remarks>
		/// <param name="editor">The editor that supplies selection state and receives subsequent formatting commands.</param>
		internal void Attach (HtmlEditor editor)
		{
			this.editor = editor;
		}

		/// <summary>
		/// Checks the formatting toggles for styles active at the caret or throughout the selection.
		/// </summary>
		/// <remarks>
		/// All four toggles are cleared until the editor reports its first selection state.
		/// </remarks>
		/// <param name="bold">The bold toggle.</param>
		/// <param name="italic">The italic toggle.</param>
		/// <param name="underline">The underline toggle.</param>
		/// <param name="strike">The strikethrough toggle.</param>
		/// <exception cref="InvalidOperationException">
		/// No editor has been attached to the menu.
		/// </exception>
		internal void UpdateFormatButtons (ToggleButton bold, ToggleButton italic, ToggleButton underline, ToggleButton strike)
		{
			var state = Editor.State;

			bold.IsChecked = state?.Bold == true;
			italic.IsChecked = state?.Italic == true;
			underline.IsChecked = state?.Underline == true;
			strike.IsChecked = state?.Strike == true;
		}

		/// <summary>
		/// Runs an editor command on the selection and returns the keyboard focus to the editor.
		/// </summary>
		/// <param name="command">The editor command name, such as <c>foreColor</c>.</param>
		/// <param name="value">The command argument, or null for a command that takes no argument.</param>
		/// <exception cref="InvalidOperationException">
		/// No editor has been attached to the menu.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The editor cannot serialize the command argument for its page.
		/// </exception>
		internal void Execute (string command, object? value = null)
		{
			Editor.ExecCommand (command, value);
			Editor.FocusEditor ();
		}

		/// <summary>
		/// Adds the highlight colors and reset action to a standalone toolbar palette.
		/// </summary>
		/// <param name="palette">The menu to populate with swatches targeting the attached editor.</param>
		internal void PopulateHighlightPalette (ContextMenu palette)
		{
			var app = App.Current;
			var reset = new MenuItem { Header = "No color", Theme = (ControlTheme) app.Resource ("PaletteRow")! };

			palette.ItemsPanel = (ITemplate<Panel?>) app.Resource ("ColorPalettePanel")!;
			palette.Items.Add (new MenuItem { Header = "Text highlight color", Theme = (ControlTheme) app.Resource ("PaletteTitle")! });
			palette.Items.Add (new Separator { Theme = (ControlTheme) app.Resource ("PaletteDivider")! });
			reset.Click += OnClearHighlight;
			palette.Items.Add (reset);
			AddHighlightSwatches (palette, color => Execute ("hiliteColor", color));
		}

		void OnClearHighlight (object? sender, RoutedEventArgs e)
		{
			Execute ("hiliteColor", "transparent");
		}

		void InitializeColorPalettes ()
		{
			AddPaletteSwatches (FontColorMenu, color => Execute ("foreColor", color), [
				"#51A7F9", "#6FC040", "#F5D427", "#F3901D", "#ED5C57", "#B36AE2",
				"#0C64C0", "#0C882A", "#DCBE22", "#DE6A19", "#C82613", "#763E9B",
				"#174E86", "#0F5C1A", "#C3971D", "#BE5B17", "#861106", "#5E327C",
				"#002451", "#06400C", "#A37519", "#934511", "#570606", "#3B204D",
				"#FFFFFF", "#CCCCCC", "#999999", "#666666", "#333333", "#000000"
			], ["blue", "green", "yellow", "orange", "red", "purple"], ["Light ", "", "Dark ", "Deep "]);
			AddHighlightSwatches (HighlightColorMenu, color => Execute ("hiliteColor", color));
		}

		/// <summary>
		/// Inserts the highlight swatches after the title of a color palette.
		/// </summary>
		/// <param name="menu">The menu or submenu containing the title and any trailing actions.</param>
		/// <param name="select">Receives the chosen opaque color in <c>#RRGGBB</c> format.</param>
		internal static void AddHighlightSwatches (ItemsControl menu, Action<string> select)
		{
			AddPaletteSwatches (menu, select, Preferences.HighlightColors,
				["cyan", "green", "yellow", "orange", "red", "magenta"], ["", "Light "]);
		}

		static void AddPaletteSwatches (ItemsControl menu, Action<string> select, IReadOnlyList<string> colors, string[] hues, string[] shades)
		{
			string[] grays = ["White", "Light gray", "Gray", "Dark gray", "Charcoal", "Black"];
			var theme = (ControlTheme) App.Current.Resource ("ColorSwatch")!;

			for (int i = 0; i < colors.Count; i++) {
				int row = i / 6, column = i % 6;
				string name = row == shades.Length ? grays[column] : shades[row] + hues[column];
				string color = colors[i];
				var swatch = new MenuItem { Header = name, Background = new SolidColorBrush (Color.Parse (color)), Theme = theme };

				ToolTip.SetTip (swatch, $"{name} ({color})");
				swatch.Margin = new Thickness (column == 0 ? 8 : 0, 0, column == 5 ? 8 : 0, 0);
				swatch.Click += (_, _) => select (color);
				menu.Items.Insert (i + 1, swatch);
			}
		}

		void OnAutomaticFontColor (object? sender, RoutedEventArgs e)
		{
			Execute ("foreColor", "inherit");
		}

		async void OnCustomFontColor (object? sender, RoutedEventArgs e)
		{
			var editor = Editor;

			if (TopLevel.GetTopLevel (editor) is not Window owner)
				return;

			var current = Color.TryParse (editor.State?.Color ?? "", out var parsed) ? parsed : Colors.Black;
			var dialog = new FontColorWindow (current);

			if (await dialog.ShowDialog<bool?> (owner) == true)
				Execute ("foreColor", $"#{dialog.SelectedColor.R:x2}{dialog.SelectedColor.G:x2}{dialog.SelectedColor.B:x2}");
			else
				editor.FocusEditor ();
		}

		void OnCommand (object? sender, RoutedEventArgs e)
		{
			if (sender is MenuItem { Tag: string command })
				Execute (command);
		}

		/// <summary>
		/// Toggles strikethrough for the selection or subsequent typing in the attached editor.
		/// </summary>
		/// <exception cref="InvalidOperationException">
		/// No editor has been attached to the menu.
		/// </exception>
		internal void ToggleStrike ()
		{
			Execute ("strikeThrough");
		}

		void OnParagraphDirection (object? sender, RoutedEventArgs e)
		{
			if (sender is MenuItem { Tag: string direction })
				Execute ("direction", direction);
		}

		void OnStyle (object? sender, RoutedEventArgs e)
		{
			if (sender is MenuItem { Header: string style })
				ApplyStyle (style);
		}

		/// <summary>
		/// Applies the named composer style (Normal, Heading 1–3, Quote or Clear formatting) to the current selection or paragraph.
		/// </summary>
		/// <param name="style">The style name as displayed in the menu.</param>
		/// <exception cref="InvalidOperationException">
		/// No editor has been attached to the menu.
		/// </exception>
		internal void ApplyStyle (string style)
		{
			Execute ("style", style);
		}
	}
}
