// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Provides color, character and paragraph formatting for a rich-text editor.
	/// </summary>
	public partial class FormattingOptionsMenu : ContextMenu
	{
		RichTextBox? editor;
		Action? updateToolbar;

		RichTextBox Editor => editor ?? throw new InvalidOperationException ("Attach the formatting menu to an editor before use.");

		/// <summary>
		/// Creates the formatting menu and its color palettes.
		/// </summary>
		public FormattingOptionsMenu ()
		{
			InitializeComponent ();
			InitializeColorPalettes ();
		}

		/// <summary>
		/// Targets formatting at the supplied editor and refreshes its toolbar after style changes.
		/// </summary>
		internal void Attach (RichTextBox editor, Action updateToolbar)
		{
			if (this.editor != null)
				this.editor.RemoveHandler (CommandManager.ExecutedEvent, new ExecutedRoutedEventHandler (OnFormattingCommand));

			this.editor = editor;
			this.updateToolbar = updateToolbar;
			editor.AddHandler (CommandManager.ExecutedEvent, new ExecutedRoutedEventHandler (OnFormattingCommand), true);
		}

		void OnFormattingCommand (object sender, ExecutedRoutedEventArgs e)
		{
			if (e.Command == EditingCommands.ToggleBold || e.Command == EditingCommands.ToggleItalic || e.Command == EditingCommands.ToggleUnderline)
				updateToolbar?.Invoke ();
		}

		/// <summary>
		/// Checks the formatting toggles for styles active at the caret or throughout the selection.
		/// </summary>
		internal void UpdateFormatButtons (ToggleButton bold, ToggleButton italic, ToggleButton underline, ToggleButton strike)
		{
			var selection = Editor.Selection;
			var decorations = selection.GetPropertyValue (Inline.TextDecorationsProperty) as TextDecorationCollection;

			bold.IsChecked = Equals (selection.GetPropertyValue (TextElement.FontWeightProperty), FontWeights.Bold);
			italic.IsChecked = Equals (selection.GetPropertyValue (TextElement.FontStyleProperty), FontStyles.Italic);
			underline.IsChecked = decorations?.Any (d => d.Location == TextDecorationLocation.Underline) == true;
			strike.IsChecked = decorations?.Any (d => d.Location == TextDecorationLocation.Strikethrough) == true;
		}

		/// <summary>
		/// Adds the highlight colors and reset action to a standalone toolbar palette.
		/// </summary>
		internal void PopulateHighlightPalette (ContextMenu palette)
		{
			var reset = new MenuItem { Header = "No color", Style = (Style) FindResource ("PaletteRow") };

			palette.ItemsPanel = (ItemsPanelTemplate) FindResource ("ColorPalettePanel");
			palette.Items.Add (new MenuItem { Header = "Text highlight color", Style = (Style) FindResource ("PaletteTitle") });
			palette.Items.Add (new Separator { Style = (Style) FindResource ("PaletteDivider") });
			reset.Click += OnClearHighlight;
			palette.Items.Add (reset);
			AddHighlightSwatches (palette);
		}

		void ApplySelection (DependencyProperty property, object? value)
		{
			Editor.Selection.ApplyPropertyValue (property, value);
			Editor.Focus ();
		}

		void OnClearHighlight (object sender, RoutedEventArgs e)
		{
			ApplySelection (TextElement.BackgroundProperty, null);
		}

		void InitializeColorPalettes ()
		{
			AddPaletteSwatches (FontColorMenu, TextElement.ForegroundProperty, [
				"#51A7F9", "#6FC040", "#F5D427", "#F3901D", "#ED5C57", "#B36AE2",
				"#0C64C0", "#0C882A", "#DCBE22", "#DE6A19", "#C82613", "#763E9B",
				"#174E86", "#0F5C1A", "#C3971D", "#BE5B17", "#861106", "#5E327C",
				"#002451", "#06400C", "#A37519", "#934511", "#570606", "#3B204D",
				"#FFFFFF", "#CCCCCC", "#999999", "#666666", "#333333", "#000000"
			], ["blue", "green", "yellow", "orange", "red", "purple"], ["Light ", "", "Dark ", "Deep "]);
			AddHighlightSwatches (HighlightColorMenu);
		}

		void AddHighlightSwatches (ItemsControl menu)
		{
			AddPaletteSwatches (menu, TextElement.BackgroundProperty, [
				"#00FFFF", "#00FF00", "#FFFF00", "#FF8000", "#FF0000", "#FF00FF",
				"#80FFFF", "#80FF80", "#FFFF80", "#FFC080", "#FF8080", "#FF80FF",
				"#FFFFFF", "#CCCCCC", "#999999", "#666666", "#333333", "#000000"
			], ["cyan", "green", "yellow", "orange", "red", "magenta"], ["", "Light "]);
		}

		void AddPaletteSwatches (ItemsControl menu, DependencyProperty property, string[] colors, string[] hues, string[] shades)
		{
			string[] grays = ["White", "Light gray", "Gray", "Dark gray", "Charcoal", "Black"];
			var style = (Style) FindResource ("ColorSwatch");
			var reset = menu.Items.OfType<MenuItem> ().First (item => item.IsEnabled);

			for (int i = 0; i < colors.Length; i++) {
				int row = i / 6, column = i % 6;
				string name = row == shades.Length ? grays[column] : shades[row] + hues[column];
				var brush = new SolidColorBrush ((Color) ColorConverter.ConvertFromString (colors[i]));
				var swatch = new MenuItem { Header = name, ToolTip = $"{name} ({colors[i]})", Background = brush, Style = style };

				swatch.Margin = new Thickness (column == 0 ? 8 : 0, 0, column == 5 ? 8 : 0, 0);
				swatch.Click += (_, _) => ApplySelection (property, brush);
				swatch.PreviewKeyDown += (_, e) => NavigatePalette (menu, swatch, colors.Length, reset, e);
				menu.Items.Insert (i + 1, swatch);
			}
		}

		static void NavigatePalette (ItemsControl menu, MenuItem swatch, int count, MenuItem reset, KeyEventArgs e)
		{
			int index = menu.Items.IndexOf (swatch);
			int next = e.Key switch {
				Key.Left when (index - 1) % 6 != 0 => index - 1,
				Key.Right when index % 6 != 0 => index + 1,
				Key.Up when index > 6 => index - 6,
				Key.Down => index + 6 <= count ? index + 6 : menu.Items.IndexOf (reset),
				_ => -1
			};
			if (next >= 0)
				e.Handled = ((MenuItem) menu.Items[next]).Focus ();
		}

		void OnAutomaticFontColor (object sender, RoutedEventArgs e)
		{
			ApplySelection (TextElement.ForegroundProperty, Editor.Document.Foreground);
		}

		void OnCustomFontColor (object sender, RoutedEventArgs e)
		{
			var current = Editor.Selection.GetPropertyValue (TextElement.ForegroundProperty) as SolidColorBrush;
			var dialog = new FontColorWindow (current?.Color ?? Colors.Black) { Owner = Window.GetWindow (Editor) };
			if (dialog.ShowDialog () == true)
				ApplySelection (TextElement.ForegroundProperty, new SolidColorBrush (dialog.SelectedColor));
		}

		void OnBullets (object sender, RoutedEventArgs e)
		{
			EditingCommands.ToggleBullets.Execute (null, Editor);
			Editor.Focus ();
		}

		void OnNumbering (object sender, RoutedEventArgs e)
		{
			EditingCommands.ToggleNumbering.Execute (null, Editor);
			Editor.Focus ();
		}

		void OnDecreaseIndent (object sender, RoutedEventArgs e)
		{
			ApplyIndentation (EditingCommands.DecreaseIndentation);
		}

		void OnIncreaseIndent (object sender, RoutedEventArgs e)
		{
			ApplyIndentation (EditingCommands.IncreaseIndentation);
		}

		void OnAlign (object sender, RoutedEventArgs e)
		{
			if (e.OriginalSource is MenuItem { Tag: TextAlignment alignment })
				ApplySelection (Block.TextAlignmentProperty, alignment);
		}

		void ApplyIndentation (RoutedUICommand command)
		{
			// WPF gates its indentation commands on AcceptsTab. Keep Tab navigation outside the command.
			bool acceptsTab = Editor.AcceptsTab;

			try {
				Editor.AcceptsTab = true;
				command.Execute (null, Editor);
			} finally {
				Editor.AcceptsTab = acceptsTab;
			}

			Editor.Focus ();
		}

		void OnFontVariant (object sender, RoutedEventArgs e)
		{
			if (sender is MenuItem { Tag: FontVariants variant }) {
				var current = Editor.Selection.GetPropertyValue (Typography.VariantsProperty);
				ApplySelection (Typography.VariantsProperty, Equals (current, variant) ? FontVariants.Normal : variant);
			}
		}

		/// <summary>
		/// Toggles strikethrough for the selection or subsequent typing in the attached editor.
		/// </summary>
		internal void ToggleStrike ()
		{
			var decorations = (Editor.Selection.GetPropertyValue (Inline.TextDecorationsProperty) as TextDecorationCollection)?.Clone () ?? [];

			if (decorations.FirstOrDefault (d => d.Location == TextDecorationLocation.Strikethrough) is { } strike)
				decorations.Remove (strike);
			else
				decorations.Add (TextDecorations.Strikethrough[0]);

			ApplySelection (Inline.TextDecorationsProperty, decorations);
			updateToolbar?.Invoke ();
		}

		void OnParagraphDirection (object sender, RoutedEventArgs e)
		{
			if (e.OriginalSource is MenuItem { Tag: FlowDirection direction })
				ApplyToParagraphs (paragraph => paragraph.FlowDirection = direction);
		}

		/// <summary>
		/// Applies an edit to the current or selected paragraphs as one undoable change.
		/// </summary>
		internal void ApplyToParagraphs (Action<Paragraph> apply)
		{
			var selection = Editor.Selection;
			var first = selection.Start.Paragraph;
			var last = selection.IsEmpty ? first : selection.End.Paragraph;

			using (Editor.DeclareChangeBlock ()) {
				foreach (var paragraph in ComposerWindow.Elements<Paragraph> (Editor.Document)) {
					if (paragraph == first || (!selection.IsEmpty && paragraph.ContentEnd.CompareTo (selection.Start) > 0 &&
						paragraph.ContentStart.GetInsertionPosition (LogicalDirection.Forward).CompareTo (selection.End) < 0))
						apply (paragraph);

					if (paragraph == last)
						break;
				}
			}

			Editor.Focus ();
		}

		void OnStyle (object sender, RoutedEventArgs e)
		{
			if (e.OriginalSource is MenuItem { Header: string style })
				ApplyStyle (style);
		}

		/// <summary>
		/// Applies the named composer style to the current selection or paragraph.
		/// </summary>
		internal void ApplyStyle (string style)
		{
			var selection = Editor.Selection;
			var first = selection.Start.Paragraph;
			var last = selection.IsEmpty ? first : selection.End.GetInsertionPosition (LogicalDirection.Backward).Paragraph;

			if (first == null || last == null)
				return;

			bool clear = style == "Clear formatting";

			using (Editor.DeclareChangeBlock ()) {
				var range = clear && !selection.IsEmpty ? selection : new TextRange (first.ContentStart, last.ContentEnd);
				range.ClearAllProperties ();

				for (var paragraph = first; paragraph != null; paragraph = paragraph.NextBlock as Paragraph) {
					if (clear && !selection.IsEmpty &&
						(selection.Start.GetInsertionPosition (LogicalDirection.Forward).CompareTo (paragraph.ContentStart.GetInsertionPosition (LogicalDirection.Forward)) > 0 ||
						 selection.End.GetInsertionPosition (LogicalDirection.Backward).CompareTo (paragraph.ContentEnd.GetInsertionPosition (LogicalDirection.Backward)) < 0)) {
						// Clear character overrides without changing the paragraph around a partial selection.
						if (paragraph == last)
							break;

						continue;
					}

					paragraph.Margin = style == "Quote" ? new Thickness (20, 4, 0, 4) : new Thickness (0);

					if (clear || style == "Normal") {
						paragraph.ClearValue (TextElement.FontSizeProperty);
						paragraph.ClearValue (TextElement.FontWeightProperty);
						paragraph.ClearValue (TextElement.FontStyleProperty);
					} else {
						paragraph.FontSize = style switch { "Heading 1" => 28, "Heading 2" => 24, "Heading 3" => 20, _ => Editor.FontSize };
						paragraph.FontWeight = style == "Quote" ? FontWeights.Normal : FontWeights.Bold;
						paragraph.FontStyle = style == "Quote" ? FontStyles.Italic : FontStyles.Normal;
					}

					if (paragraph == last)
						break;
				}
			}

			Editor.Focus ();
			updateToolbar?.Invoke ();
		}

	}
}
