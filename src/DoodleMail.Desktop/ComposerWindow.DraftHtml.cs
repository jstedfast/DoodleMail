// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace DoodleMail.Desktop {
	public partial class ComposerWindow
	{
		// Note: AngleSharp's HTML parser exposes <DIV> and <div> alike as LocalName "div",
		// so both sets can compare lowercase HTML names with StringComparer.Ordinal.
		// This goes for both DraftBlockElements and IgnoredDraftElements.
		static readonly HashSet<string> DraftBlockElements = new HashSet<string> (StringComparer.Ordinal) {
			"p", "div", "blockquote", "li", "ul", "ol",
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

		static void AddDraftBlocks (BlockCollection blocks, IElement parent, int depth)
		{
			Paragraph? paragraph = null;

			foreach (var child in parent.ChildNodes) {
				if (child is IElement element && DraftBlockElements.Contains (element.LocalName)) {
					if (depth >= 100)
						throw new NotSupportedException ("This draft is nested too deeply to edit safely.");

					var section = new Section ();
					ApplyDraftStyle (section, element);
					AddDraftBlocks (section.Blocks, element, depth + 1);

					if (section.Blocks.Count == 0)
						section.Blocks.Add (new Paragraph ());

					blocks.Add (section);
					paragraph = null;
				} else {
					if (paragraph == null && child is IText text && string.IsNullOrWhiteSpace (text.Data))
						continue;

					if (DraftInline (child, depth) is not { } inline)
						continue;

					if (paragraph == null) {
						paragraph = new Paragraph ();
						blocks.Add (paragraph);
					}

					paragraph.Inlines.Add (inline);
				}
			}
		}

		static Inline? DraftInline (INode node, int depth)
		{
			if (node is IText text)
				return new Run (text.Data);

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

			foreach (var child in element.ChildNodes) {
				if (DraftInline (child, depth + 1) is { } inline)
					span.Inlines.Add (inline);
			}

			return span;
		}

		static void ApplyDraftStyle (TextElement target, IElement element)
		{
			bool underline = element.LocalName == "u", strike = element.LocalName is "s" or "del" or "strike";

			if (element.LocalName is "strong" or "b" or "h1" or "h2" or "h3")
				target.FontWeight = FontWeights.Bold;

			if (element.LocalName is "em" or "i")
				target.FontStyle = FontStyles.Italic;

			foreach (var declaration in (element.GetAttribute ("style") ?? "").Split (';')) {
				var pair = declaration.Split (':', 2, StringSplitOptions.TrimEntries);

				if (pair.Length != 2)
					continue;

				string value = pair[1];

				switch (pair[0].ToLowerInvariant ()) {
				case "font-weight" when value is "bold" or "700": target.FontWeight = FontWeights.Bold; break;
				case "font-style" when value == "italic": target.FontStyle = FontStyles.Italic; break;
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
				case "color" or "background-color" when value.Length == 7 && value[0] == '#' &&
					int.TryParse (value.AsSpan (1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb):
					var brush = new SolidColorBrush (Color.FromRgb ((byte) (rgb >> 16), (byte) (rgb >> 8), (byte) rgb));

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
