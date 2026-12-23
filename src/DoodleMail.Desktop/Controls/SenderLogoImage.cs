// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using SkiaSharp;
using Svg.Skia;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Converts untrusted sender artwork to fixed-size pixels without loading referenced resources.
	/// </summary>
	internal static class SenderLogoImage
	{
		const int Size = 96;
		static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

		static bool IsSafeAttribute (XAttribute attribute)
		{
			if (attribute.IsNamespaceDeclaration || attribute.Name == XNamespace.Xml + "space")
				return true;

			if (attribute.Name.Namespace != XNamespace.None)
				return false;

			switch (attribute.Name.LocalName) {
			case "fill": case "stroke":
				if (attribute.Value.StartsWith ("url(#", StringComparison.Ordinal) && attribute.Value.EndsWith (')'))
					return attribute.Value.Length > 6 && attribute.Value[5..^1].All (c => char.IsAsciiLetterOrDigit (c) || c is '_' or '-');
				return !attribute.Value.Contains ("url", StringComparison.OrdinalIgnoreCase) && !attribute.Value.Contains ('\\');
			case "version": case "baseProfile": case "viewBox": case "preserveAspectRatio":
			case "id": case "class": case "d": case "points": case "transform": case "opacity":
			case "x": case "y": case "x1": case "x2": case "y1": case "y2":
			case "width": case "height": case "cx": case "cy": case "r": case "rx": case "ry":
			case "fill-rule": case "fill-opacity": case "stroke-width": case "stroke-opacity":
			case "stroke-linecap": case "stroke-linejoin": case "stroke-miterlimit":
			case "gradientUnits": case "gradientTransform": case "offset": case "stop-color": case "stop-opacity":
			case "fx": case "fy": case "spreadMethod": case "clip-rule":
				return true;
			default:
				return false;
			}
		}

		static void DrawBimi (Stream stream, SKCanvas canvas)
		{
			using var xml = XmlReader.Create (stream, new XmlReaderSettings {
				DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 32768
			});
			var document = XDocument.Load (xml);
			var root = document.Root;

			if (root?.Name != Svg + "svg" || (string?) root.Attribute ("version") != "1.2" ||
				(string?) root.Attribute ("baseProfile") != "tiny-ps" || string.IsNullOrWhiteSpace (root.Element (Svg + "title")?.Value) ||
				document.DescendantNodes ().OfType<XProcessingInstruction> ().Any ())
				throw new InvalidDataException ("Expected an SVG Tiny PS logo.");

			var box = ((string?) root.Attribute ("viewBox"))?.Split ([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

			if (box is not { Length: 4 } || !double.TryParse (box[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var width) ||
				!double.TryParse (box[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var height) ||
				!double.IsFinite (width) || width <= 0 || height != width || !IsCoordinate (box[0]) || !IsCoordinate (box[1]))
				throw new InvalidDataException ("Expected a square SVG viewBox.");

			// Accept only static shapes and local gradients. In particular, never pass stylesheets,
			// external references, embedded images, scripts or recursive <use> trees to the renderer.
			foreach (var element in root.DescendantsAndSelf ()) {
				if (element.Name.Namespace != Svg || element.Ancestors ().Skip (31).Any () ||
					element != root && element.Name.LocalName is not ("title" or "desc" or "g" or "path" or "rect" or
						"circle" or "ellipse" or "polygon" or "polyline" or "line" or "defs" or "linearGradient" or "radialGradient" or "stop") ||
					!element.Attributes ().All (IsSafeAttribute))
					throw new InvalidDataException ("Unsupported SVG logo content.");
			}

			root.SetAttributeValue ("width", Size);
			root.SetAttributeValue ("height", Size);

			using var reader = root.CreateReader ();
			using var svg = new SKSvg ();

			svg.Settings.EnableJavaScript = false;
			svg.Settings.EnableExternalJavaScript = false;

			var picture = svg.Load (reader) ?? throw new InvalidDataException ("Cannot render SVG logo.");

			canvas.Clear (SKColors.White);
			canvas.DrawPicture (picture);
		}

		static bool IsCoordinate (string text)
		{
			return double.TryParse (text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite (value);
		}

		/// <summary>
		/// Rasterizes one bounded logo response for both native and HTML badges.
		/// </summary>
		/// <param name="stream">Caller-owned response stream positioned at its start.</param>
		/// <param name="bimi">True for SVG Tiny PS, false for a website icon.</param>
		/// <returns>A square PNG thumbnail, never raw SVG or the original remote bytes.</returns>
		internal static byte[] Render (Stream stream, bool bimi)
		{
			using var bitmap = new SKBitmap (Size, Size);
			using var canvas = new SKCanvas (bitmap);

			if (bimi) {
				DrawBimi (stream, canvas);
			} else {
				using var codec = SKCodec.Create (stream);

				if (codec == null || codec.Info.Width is <= 0 or > 1024 || codec.Info.Height is <= 0 or > 1024)
					throw new InvalidDataException ("Invalid favicon dimensions.");

				using var icon = SKBitmap.Decode (codec) ?? throw new InvalidDataException ("Invalid favicon.");
				using var image = SKImage.FromBitmap (icon);

				canvas.Clear (SKColors.Transparent);
				canvas.DrawImage (image, new SKRect (0, 0, Size, Size), new SKSamplingOptions (SKFilterMode.Linear, SKMipmapMode.Linear));
			}

			var first = bitmap.GetPixel (0, 0);

			if (bitmap.Pixels.All (pixel => pixel == first))
				throw new InvalidDataException ("Empty sender image.");

			using var encoded = bitmap.Encode (SKEncodedImageFormat.Png, 100);

			return encoded.ToArray ();
		}
	}
}
