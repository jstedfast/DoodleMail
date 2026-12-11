// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MimeKit;

namespace DoodleMail.Desktop {
	public partial class ComposerWindow
	{
		void OnInsertPicture (object sender, RoutedEventArgs e)
		{
			ChoosePicture (HtmlField, Status);
		}

		/// <summary>
		/// Inserts a local picture into the target editor or displays the decoding error without changing the selection.
		/// </summary>
		internal static void ChoosePicture (RichTextBox editor, TextBlock status)
		{
			var dialog = new OpenFileDialog { Title = "Insert picture", Filter = "Pictures|*.png;*.apng;*.jpg;*.jpeg;*.jpe;*.jfif;*.pjp;*.pjpeg;*.gif;*.bmp;*.ico;*.tif;*.tiff;*.webp" };

			if (dialog.ShowDialog (Window.GetWindow (editor)) != true)
				return;

			try {
				InsertPicture (editor, dialog.FileName);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException) {
				status.Text = "Cannot insert picture: " + ex.Message;
			}
		}

		static void InsertPicture (RichTextBox editor, string path)
		{
			using var file = File.OpenRead (path);
			var picture = ReadPictureFile (file, path);
			var image = PictureControl (picture);

			editor.BeginChange ();

			try {
				editor.Selection.Text = "";
				var container = new InlineUIContainer (image, editor.CaretPosition.GetInsertionPosition (LogicalDirection.Forward));
				editor.CaretPosition = container.ElementEnd.GetInsertionPosition (LogicalDirection.Forward);
			} finally {
				editor.EndChange ();
			}

			editor.Focus ();
		}

		static ComposerPicture ReadPictureFile (FileStream file, string path)
		{
			if (file.Length > ComposerPicture.MaxBytes)
				throw new NotSupportedException ("Choose a picture no larger than 20 MiB.");

			Span<byte> header = stackalloc byte[21];
			var signature = header[..file.ReadAtLeast (header, header.Length, throwOnEndOfStream: false)];

			file.Position = 0;

			bool icon = signature.StartsWith ((ReadOnlySpan<byte>) [0, 0, 1, 0]);
			bool tiff = signature.StartsWith ("II*\0"u8) || signature.StartsWith ("MM\0*"u8);
			bool webp = signature.Length >= 12 && signature.StartsWith ("RIFF"u8) && signature[8..].StartsWith ("WEBP"u8);

			if (!icon && !tiff && !webp && !signature.StartsWith ("BM"u8))
				return ComposerPicture.Read (Guid.NewGuid (), file, path);

			// Some WIC codecs expose only the first frame even when the WebP animation flag is set.
			if (webp && signature.Length >= 21 && signature[12..].StartsWith ("VP8X"u8) && (signature[20] & 2) != 0)
				throw new NotSupportedException ("Attach the animated WebP to keep its animation, or insert a still image.");

			BitmapDecoder decoder;

			try {
				decoder = BitmapDecoder.Create (file, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
			} catch (NotSupportedException ex) when (webp) {
				throw new NotSupportedException ("Windows could not decode this WebP. Check that WebP Image Extensions is installed, or convert the picture to PNG.", ex);
			}

			if (tiff && decoder.Frames.Count != 1)
				throw new NotSupportedException ("To insert a multipage TIFF, export the page you want or attach the original file.");

			var frame = icon ? decoder.Frames.MaxBy (f => (long) f.PixelWidth * f.PixelHeight)! : decoder.Frames[0];

			CheckPictureDimensions (frame);

			var encoder = new PngBitmapEncoder ();
			using var png = new MemoryStream ();

			encoder.Frames.Add (BitmapFrame.Create (frame, null, null, null));
			encoder.Save (png);

			if (png.Length > ComposerPicture.MaxBytes)
				throw new NotSupportedException ("The converted PNG exceeds 20 MiB. Resize the picture or attach the original file.");

			return new ComposerPicture (Guid.NewGuid (), "png", png.ToArray (), Path.ChangeExtension (Path.GetFileName (path), ".png"));
		}

		static void CheckPictureDimensions (BitmapFrame frame)
		{
			if ((long) frame.PixelWidth * frame.PixelHeight > 40_000_000)
				throw new NotSupportedException ("Pictures larger than 40 megapixels are not supported.");
		}

		static Image PictureControl (ComposerPicture picture)
		{
			using var source = new MemoryStream (picture.Bytes, false);
			var decoder = BitmapDecoder.Create (source, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
			var frame = decoder.Frames[0];

			CheckPictureDimensions (frame);

			source.Position = 0;

			var bitmap = new BitmapImage ();
			bitmap.BeginInit ();
			bitmap.CacheOption = BitmapCacheOption.OnLoad;
			bitmap.DecodePixelWidth = Math.Min (frame.PixelWidth, 800);
			bitmap.StreamSource = source;
			bitmap.EndInit ();
			bitmap.Freeze ();

			return new Image { Source = bitmap, Width = bitmap.PixelWidth, Tag = picture };
		}

		/// <summary>
		/// Enumerates matching text elements in document order, including nested elements.
		/// </summary>
		internal static IEnumerable<T> Elements<T> (FlowDocument document) where T : TextElement
		{
			for (var pos = document.ContentStart; pos != null; pos = pos.GetNextContextPosition (LogicalDirection.Forward)) {
				if (pos.GetPointerContext (LogicalDirection.Forward) == TextPointerContext.ElementStart &&
					pos.GetAdjacentElement (LogicalDirection.Forward) is T element)
					yield return element;
			}
		}

		/// <summary>
		/// Captures marker-based RTF, plain text and inline picture payloads without changing the live document.
		/// </summary>
		internal static (byte[] Rtf, string Text, ComposerPicture[] Pictures) CaptureRichBody (FlowDocument document)
		{
			var originals = Elements<InlineUIContainer> (document).ToArray ();
			var content = new TextRange (document.ContentStart, document.ContentEnd);
			using var stream = new MemoryStream ();

			content.Save (stream, DataFormats.Rtf);

			if (originals.Length == 0)
				return (stream.ToArray (), TrimFinalBreak (content.Text), []);

			// RtfToHtml skips embedded objects. Substitute unique text in a detached copy,
			// never in the live editor (including its caret, undo history and autosave tracking).
			var copy = new FlowDocument ();
			var range = new TextRange (copy.ContentStart, copy.ContentEnd);

			stream.Position = 0;
			range.Load (stream, DataFormats.Rtf);

			var containers = Elements<InlineUIContainer> (copy).ToArray ();
			var pictures = new ComposerPicture[originals.Length];

			if (containers.Length != originals.Length)
				throw new FormatException ("Cannot preserve the positions of all inline pictures.");

			for (int i = 0; i < pictures.Length; i++) {
				if (originals[i].Child is not Image { Tag: ComposerPicture source })
					throw new NotSupportedException ("This embedded object is not a composer picture.");

				pictures[i] = source with { Key = Guid.NewGuid () };

				new TextRange (containers[i].ElementStart, containers[i].ElementEnd).Text = pictures[i].Marker;
			}

			range = new TextRange (copy.ContentStart, copy.ContentEnd);
			stream.SetLength (0);
			range.Save (stream, DataFormats.Rtf);

			var text = range.Text;

			foreach (var picture in pictures)
				text = text.Replace (picture.Marker, "[Picture]", StringComparison.Ordinal);

			return (stream.ToArray (), TrimFinalBreak (text), pictures);
		}

		/// <summary>
		/// Replaces snapshot markers inside the supplied range with editable images carrying the original bytes.
		/// </summary>
		internal static void RestorePictures (TextRange content, IEnumerable<ComposerPicture> pictures)
		{
			foreach (var picture in pictures) {
				bool restored = false;

				for (var pos = content.Start; pos != null && pos.CompareTo (content.End) < 0; pos = pos.GetNextContextPosition (LogicalDirection.Forward)) {
					if (pos.GetPointerContext (LogicalDirection.Forward) != TextPointerContext.Text)
						continue;

					int index = pos.GetTextInRun (LogicalDirection.Forward).IndexOf (picture.Marker, StringComparison.Ordinal);
					if (index < 0 || pos.GetPositionAtOffset (index + picture.Marker.Length).CompareTo (content.End) > 0)
						continue;

					var start = pos.GetPositionAtOffset (index);
					var range = new TextRange (start, start.GetPositionAtOffset (picture.Marker.Length));

					// Replace the marker text with the actual inline picture.
					range.Text = "";
					_ = new InlineUIContainer (PictureControl (picture), range.Start);

					restored = true;
					break;
				}

				if (!restored)
					throw new FormatException ("An inline picture has no matching position in the editor snapshot.");
			}
		}
	}
}
