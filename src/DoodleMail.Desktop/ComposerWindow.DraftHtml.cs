// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace DoodleMail.Desktop
{
	public partial class ComposerWindow
	{
		// Note: AngleSharp's HTML parser exposes <DIV> and <div> alike as LocalName "div",
		// so both sets can compare lowercase HTML names with StringComparer.Ordinal.
		// This goes for both DraftBlockElements and IgnoredDraftElements.
		static readonly HashSet<string> DraftBlockElements = new HashSet<string> (StringComparer.Ordinal) {
			"p", "div", "blockquote", "li", "ul", "ol", "hr",
			"h1", "h2", "h3", "h4", "h5", "h6",
			"table", "tbody", "tr"
		};

		static readonly HashSet<string> IgnoredDraftElements = new HashSet<string> (StringComparer.Ordinal) {
			"style", "script", "iframe", "object", "template"
		};

		void LoadDraftHtml (string html)
		{
			// Parse markup as data; do not navigate, load resources or instantiate controls from it.
			using var parsed = new HtmlParser ().ParseDocument (html);
			var blocks = HtmlField.Document.Blocks;

			blocks.Clear ();

			if (parsed.Body != null)
				AddDraftBlocks (blocks, parsed.Body, 0);

			if (blocks.Count == 0)
				blocks.Add (new Paragraph ());
		}

		void RestoreLineSpacing (string html)
		{
			// WPF does not reliably round-trip paragraph line heights through its RTF reader.
			if (!html.Contains ("line-height:", StringComparison.Ordinal))
				return;

			using var parsed = new HtmlParser ().ParseDocument (html);
			var blocks = parsed.QuerySelectorAll ("body > div div");

			foreach (var (paragraph, block) in Elements<Paragraph> (HtmlField.Document).Zip (blocks)) {
				foreach (var declaration in (block.GetAttribute ("style") ?? "").Split (';')) {
					var pair = declaration.Split (':', 2, StringSplitOptions.TrimEntries);

					if (pair.Length == 2 && pair[0] == "line-height" &&
						double.TryParse (pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double factor) && factor is > 0 and <= 100)
						paragraph.LineHeight = SingleLineHeight (paragraph) * factor;
				}
			}
		}

		static bool CollapseDraftWhitespace (IElement element, bool inherited)
		{
			bool collapse = element.LocalName != "pre" && inherited;

			foreach (var declaration in (element.GetAttribute ("style") ?? "").Split (';')) {
				var pair = declaration.Split (':', 2, StringSplitOptions.TrimEntries);

				if (pair.Length == 2 && pair[0].Equals ("white-space", StringComparison.OrdinalIgnoreCase)) {
					collapse = pair[1].ToLowerInvariant () switch {
						"pre" or "pre-wrap" or "break-spaces" or "pre-line" => false,
						"normal" or "nowrap" => true,
						_ => collapse
					};
				}
			}

			return collapse;
		}

		/// <summary>
		/// Appends editable blocks from parsed draft or clipboard HTML without loading external resources.
		/// </summary>
		internal static void AddDraftBlocks (BlockCollection blocks, IElement parent, int depth, bool collapseWhitespace = true)
		{
			Paragraph? paragraph = null;

			collapseWhitespace = CollapseDraftWhitespace (parent, collapseWhitespace);
			foreach (var child in parent.ChildNodes) {
				if (child is IElement element && DraftBlockElements.Contains (element.LocalName)) {
					if (depth >= 100)
						throw new NotSupportedException ("This draft is nested too deeply to edit safely.");

					if (element.LocalName == "hr") {
						blocks.Add (new Paragraph { BorderBrush = Brushes.Gray, BorderThickness = new Thickness (0, 0, 0, 1) });
						paragraph = null;
						continue;
					}

					if (element.LocalName == "table") {
						AddDraftTable (blocks, element, depth + 1);
						paragraph = null;
						continue;
					}

					if (element.LocalName is "ol" or "ul") {
						AddDraftList (blocks, element, depth + 1);
						paragraph = null;
						continue;
					}

					var section = new Section ();
					blocks.Add (section);

					double headingScale = element.LocalName switch {
						"h1" => 2,
						"h2" => 1.5,
						"h3" => 1.17,
						"h4" => 1,
						"h5" => 0.83,
						"h6" => 0.67,
						_ => 0
					};

					if (headingScale > 0) {
						section.FontSize *= headingScale;
						section.FontWeight = FontWeights.Bold;
					} else if (element.LocalName == "blockquote") {
						section.Tag = "blockquote";
						section.Margin = new Thickness (40, 8, 40, 8);
					}

					ApplyDraftStyle (section, element);
					AddDraftBlocks (section.Blocks, element, depth + 1, collapseWhitespace);

					if (section.Blocks.Count == 0)
						section.Blocks.Add (new Paragraph ());

					paragraph = null;
				} else {
					if (paragraph == null && child is IText text && string.IsNullOrWhiteSpace (text.Data))
						continue;

					if (DraftInline (child, depth, collapseWhitespace) is not { } inline)
						continue;

					if (paragraph == null) {
						if (collapseWhitespace && inline is Run run)
							run.Text = run.Text.TrimStart (' ');

						paragraph = new Paragraph ();
						blocks.Add (paragraph);
					}

					paragraph.Inlines.Add (inline);
				}
			}
		}

		static void AddDraftList (BlockCollection blocks, IElement element, int depth)
		{
			if (depth > 100)
				throw new NotSupportedException ("This draft is nested too deeply to edit safely.");

			bool ordered = element.LocalName == "ol";
			var list = new List {
				MarkerStyle = ordered ? TextMarkerStyle.Decimal :
				element.ParentElement?.Closest ("ul") == null ? TextMarkerStyle.Disc : TextMarkerStyle.Circle
			};

			blocks.Add (list);

			if (element.ParentElement?.Closest ("ul, ol") != null)
				list.Margin = new Thickness (0);

			ApplyDraftStyle (list, element);

			if (ordered && int.TryParse (element.GetAttribute ("start"), out int start) && start > 0)
				list.StartIndex = start;

			foreach (var child in element.Children) {
				if (child.LocalName == "li") {
					var item = new ListItem ();

					list.ListItems.Add (item);

					ApplyDraftStyle (item, child);
					AddDraftBlocks (item.Blocks, child, depth + 1, true);

					if (item.Blocks.Count == 0)
						item.Blocks.Add (new Paragraph ());
				} else if (child.LocalName is "ol" or "ul") {
					// Outlook can place a sublist after the closing li rather than inside it.
					var parent = list.ListItems.LastListItem;

					if (parent == null) {
						parent = new ListItem ();
						list.ListItems.Add (parent);
					}

					AddDraftList (parent.Blocks, child, depth + 1);
				}
			}
		}

		static bool DraftPixelLength (string value, out double length)
		{
			length = 0;

			return value.EndsWith ("px", StringComparison.OrdinalIgnoreCase) &&
				double.TryParse (value[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out length) && length is >= 0 and <= 1000;
		}

		static SolidColorBrush? DraftBrush (string value)
		{
			if (value.Length == 7 && value[0] == '#' && int.TryParse (value.AsSpan (1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb))
				return new SolidColorBrush (Color.FromRgb ((byte) (rgb >> 16), (byte) (rgb >> 8), (byte) rgb));

			if (value.StartsWith ("rgb(", StringComparison.OrdinalIgnoreCase) && value.EndsWith (')')) {
				var parts = value[4..^1].Split (',', StringSplitOptions.TrimEntries);

				if (parts.Length == 3 && byte.TryParse (parts[0], out byte r) && byte.TryParse (parts[1], out byte g) && byte.TryParse (parts[2], out byte b))
					return new SolidColorBrush (Color.FromRgb (r, g, b));
			}

			return null;
		}

		static void AddDraftTable (BlockCollection blocks, IElement element, int depth)
		{
			var table = new Table { CellSpacing = 0 };
			bool bordered = int.TryParse (element.GetAttribute ("border"), out int border) && border > 0;

			ApplyDraftStyle (table, element);

			foreach (var part in element.Children) {
				if (part.LocalName == "caption") {
					AddDraftBlocks (blocks, part, depth);
					continue;
				}

				if (part.LocalName is not ("thead" or "tbody" or "tfoot"))
					continue;

				var group = new TableRowGroup ();

				ApplyDraftStyle (group, part);
				table.RowGroups.Add (group);

				foreach (var tr in part.Children.Where (child => child.LocalName == "tr")) {
					var row = new TableRow ();

					ApplyDraftStyle (row, tr);
					group.Rows.Add (row);

					foreach (var td in tr.Children.Where (child => child.LocalName is "th" or "td")) {
						var cell = new TableCell { Padding = new Thickness (1), BorderBrush = Brushes.Black };

						if (bordered)
							cell.BorderThickness = new Thickness (1);

						if (int.TryParse (td.GetAttribute ("colspan"), out int columns) && columns is > 1 and <= 1000)
							cell.ColumnSpan = columns;

						if (int.TryParse (td.GetAttribute ("rowspan"), out int rows) && rows is > 1 and <= 1000)
							cell.RowSpan = rows;

						ApplyDraftStyle (cell, td);
						AddDraftBlocks (cell.Blocks, td, depth + 3, true);

						if (cell.Blocks.Count == 0)
							cell.Blocks.Add (new Paragraph ());

						row.Cells.Add (cell);
					}
				}
			}

			if (table.RowGroups.Count > 0) {
				blocks.Add (table);
				LayoutDraftTable (table, element);
			}
		}

		static void LayoutDraftTable (Table table, IElement element)
		{
			var rows = table.RowGroups.SelectMany (group => group.Rows).ToArray ();
			int columns = rows.FirstOrDefault ()?.Cells.Count ?? 0;

			if (columns == 0 || rows.Any (row => row.Cells.Count != columns ||
				row.Cells.Any (cell => cell.ColumnSpan != 1 || cell.RowSpan != 1)))
				return;

			var style = element.GetAttribute ("style") ?? "";
			bool collapse = Regex.IsMatch (style, @"(?:^|;)\s*border-collapse\s*:\s*collapse\b", RegexOptions.IgnoreCase);
			bool fit = !element.HasAttribute ("width") && !Regex.IsMatch (style, @"(?:^|;)\s*width\s*:", RegexOptions.IgnoreCase);
			var widths = new double[columns];

			for (int r = 0; r < rows.Length; r++) {
				for (int c = 0; c < columns; c++) {
					var cell = rows[r].Cells[c];
					var border = cell.BorderThickness;

					if (collapse) {
						cell.BorderThickness = new Thickness (border.Left, border.Top,
							c + 1 == columns ? border.Right : Math.Max (0, border.Right - rows[r].Cells[c + 1].BorderThickness.Left),
							r + 1 == rows.Length ? border.Bottom : Math.Max (0, border.Bottom - rows[r + 1].Cells[c].BorderThickness.Top));
					}

					if (fit)
						widths[c] = Math.Max (widths[c], DraftCellWidth (cell));
				}
			}

			// WPF shares spare space between Auto columns instead of shrink-wrapping a short HTML table.
			if (fit && widths.Sum () <= 640) {
				foreach (double width in widths)
					table.Columns.Add (new TableColumn { Width = new GridLength (width) });
			}
		}

		static double DraftCellWidth (TableCell cell)
		{
			double line = 0, widest = 0;

			for (var pos = cell.ContentStart; pos != null && pos.CompareTo (cell.ContentEnd) < 0; pos = pos.GetNextContextPosition (LogicalDirection.Forward)) {
				if (pos.GetPointerContext (LogicalDirection.Forward) != TextPointerContext.ElementStart)
					continue;

				switch (pos.GetAdjacentElement (LogicalDirection.Forward)) {
				case Table:
					return double.PositiveInfinity;
				case Paragraph or LineBreak:
					line = 0;
					break;
				case Run run when run.Text.Length > 0:
					if (run.Text.Length > 1024)
						return double.PositiveInfinity;

					var face = new Typeface (run.FontFamily, run.FontStyle, run.FontWeight, run.FontStretch);
					var text = new FormattedText (run.Text, CultureInfo.CurrentCulture, cell.FlowDirection, face, run.FontSize, Brushes.Black, 1);

					line += text.WidthIncludingTrailingWhitespace;
					widest = Math.Max (widest, line);
					break;
				}
			}

			return Math.Ceiling (widest + cell.Padding.Left + cell.Padding.Right + cell.BorderThickness.Left + cell.BorderThickness.Right + 1);
		}

		static Inline? DraftInline (INode node, int depth, bool collapseWhitespace)
		{
			if (node is IText text)
				return new Run (collapseWhitespace ? Regex.Replace (text.Data, @"[ \t\r\n\f]+", " ") : text.Data);

			if (node is not IElement element || IgnoredDraftElements.Contains (element.LocalName))
				return null;

			if (depth >= 100)
				throw new NotSupportedException ("This draft is nested too deeply to edit safely.");

			if (element.LocalName == "br")
				return new LineBreak ();

			if (element.LocalName == "img")
				return new Run (element.GetAttribute ("alt") ?? "");

			Span span = element.LocalName == "a" && Uri.TryCreate (element.GetAttribute ("href"), UriKind.Absolute, out var uri) &&
				ComposerLinkWindow.Allowed (uri) ? new Hyperlink { NavigateUri = uri } : new Span ();

			ApplyDraftStyle (span, element);

			collapseWhitespace = CollapseDraftWhitespace (element, collapseWhitespace);

			foreach (var child in element.ChildNodes) {
				if (DraftInline (child, depth + 1, collapseWhitespace) is { } inline)
					span.Inlines.Add (inline);
			}

			return span;
		}

		static void ApplyDraftStyle (TextElement target, IElement element)
		{
			bool underline = element.LocalName == "u", strike = element.LocalName is "s" or "del" or "strike";

			if (target is Block blockTarget && element.GetAttribute ("dir") is "rtl" or "ltr")
				blockTarget.FlowDirection = element.GetAttribute ("dir") == "rtl" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

			if (element.LocalName is "strong" or "b" or "h1" or "h2" or "h3" or "th")
				target.FontWeight = FontWeights.Bold;

			if (element.LocalName is "em" or "i")
				target.FontStyle = FontStyles.Italic;

			if (element.LocalName == "sub")
				Typography.SetVariants (target, FontVariants.Subscript);
			else if (element.LocalName == "sup")
				Typography.SetVariants (target, FontVariants.Superscript);

			foreach (var declaration in (element.GetAttribute ("style") ?? "").Split (';')) {
				var pair = declaration.Split (':', 2, StringSplitOptions.TrimEntries);

				if (pair.Length != 2)
					continue;

				string value = pair[1];

				switch (pair[0].ToLowerInvariant ()) {
				case "font-weight" when value is "bold" or "700":
					target.FontWeight = FontWeights.Bold;
					break;
				case "font-style" when value == "italic":
					target.FontStyle = FontStyles.Italic;
					break;
				case "vertical-align" when value == "sub":
					Typography.SetVariants (target, FontVariants.Subscript);
					break;
				case "vertical-align" when value == "super":
					Typography.SetVariants (target, FontVariants.Superscript);
					break;
				case "text-decoration":
					underline |= value.Contains ("underline", StringComparison.OrdinalIgnoreCase);
					strike |= value.Contains ("line-through", StringComparison.OrdinalIgnoreCase);
					break;
				case "font-size" when value.EndsWith ("pt") || value.EndsWith ("px"):
					if (double.TryParse (value[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double size) && size is > 0 and <= 1000)
						target.FontSize = value.EndsWith ("pt") ? size * 96 / 72 : size;
					break;
				case "font-family":
					string family = value.Split (',')[0].Trim (' ', '\'', '"');

					if (MailFontChoices.Families.Contains (family))
						target.FontFamily = new FontFamily (family);
					break;
				case "text-align" when target is Block block:
					if (Enum.TryParse<TextAlignment> (value, true, out var alignment) && Enum.IsDefined (alignment))
						block.TextAlignment = alignment;
					break;
				case "text-align" when target is TableCell cell:
					if (Enum.TryParse<TextAlignment> (value, true, out var cellAlignment) && Enum.IsDefined (cellAlignment))
						cell.TextAlignment = cellAlignment;
					break;
				case "border-width" when target is TableCell borderedCell && value.EndsWith ("px"):
					if (double.TryParse (value[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double width) && width is >= 0 and <= 100)
						borderedCell.BorderThickness = new Thickness (width);
					break;
				case "padding-left" when target is Section quote && element.LocalName == "blockquote" && DraftPixelLength (value, out double padding):
					quote.Padding = new Thickness (padding, 0, 0, 0);
					break;
				case "border-left" when target is Section quoted && element.LocalName == "blockquote":
					var edge = value.Split (' ', 3, StringSplitOptions.RemoveEmptyEntries);

					if (edge.Length == 3 && edge[1] == "solid" && DraftPixelLength (edge[0], out double thickness) && DraftBrush (edge[2]) is { } stroke) {
						quoted.BorderThickness = new Thickness (thickness, 0, 0, 0);
						quoted.BorderBrush = stroke;
					}
					break;
				case "color" or "background-color" when DraftBrush (value) is { } brush:
					if (pair[0].Equals ("color", StringComparison.OrdinalIgnoreCase))
						target.Foreground = brush;
					else
						target.Background = brush;
					break;
				}
			}

			if (target is Inline inline && (underline || strike)) {
				inline.TextDecorations = new TextDecorationCollection ();

				if (underline)
					inline.TextDecorations.Add (TextDecorations.Underline[0]);

				if (strike)
					inline.TextDecorations.Add (TextDecorations.Strikethrough[0]);
			}
		}
	}
}
