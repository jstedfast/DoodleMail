// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		async void OnInsertPicture (object? sender, RoutedEventArgs e)
		{
			await ChoosePictureAsync (HtmlField, Status);
		}

		/// <summary>
		/// Inserts a local picture into the target editor or displays the decoding error without changing the selection.
		/// </summary>
		/// <remarks>
		/// The editor retains the picture bytes, so the source file need not remain open after insertion.
		/// Canceling the picker or selecting a file without a local path leaves the editor unchanged.
		/// </remarks>
		/// <param name="editor">The editor whose selection receives the picture.</param>
		/// <param name="status">The status field for file access, format and size errors.</param>
		/// <returns>A task that completes when the picker and any insertion attempt have finished.</returns>
		internal static async Task ChoosePictureAsync (HtmlEditor editor, TextBlock status)
		{
			if (TopLevel.GetTopLevel (editor) is not { } top)
				return;

			var files = await top.StorageProvider.OpenFilePickerAsync (new FilePickerOpenOptions {
				Title = "Insert picture",
				FileTypeFilter = [new FilePickerFileType ("Pictures") {
					Patterns = ["*.png", "*.apng", "*.jpg", "*.jpeg", "*.jpe", "*.jfif", "*.pjp", "*.pjpeg", "*.gif", "*.bmp", "*.ico", "*.tif", "*.tiff", "*.webp"]
				}]
			});

			if (files.Count == 0 || files[0].TryGetLocalPath () is not { } path)
				return;

			try {
				using var file = File.OpenRead (path);
				var (picture, width) = ReadPictureFile (file, path);

				editor.InsertPicture (picture, width);
				editor.FocusEditor ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException or ArgumentException) {
				status.Text = "Cannot insert picture: " + ex.Message;
			}
		}

		/// <summary>
		/// Reads a picture file, converting formats that mail readers may not show to PNG.
		/// </summary>
		/// <returns>The picture to send and its width in pixels.</returns>
		static (ComposerPicture Picture, int Width) ReadPictureFile (FileStream file, string path)
		{
			if (file.Length > ComposerPicture.MaxBytes)
				throw new NotSupportedException ("Choose a picture no larger than 20 MiB.");

			Span<byte> header = stackalloc byte[21];
			var signature = header[..file.ReadAtLeast (header, header.Length, throwOnEndOfStream: false)];

			file.Position = 0;

			bool icon = signature.StartsWith ((ReadOnlySpan<byte>) [0, 0, 1, 0]);
			bool tiff = signature.StartsWith ("II*\0"u8) || signature.StartsWith ("MM\0*"u8);
			bool webp = signature.Length >= 12 && signature.StartsWith ("RIFF"u8) && signature[8..].StartsWith ("WEBP"u8);

			if (!icon && !tiff && !webp && !signature.StartsWith ("BM"u8)) {
				var original = ComposerPicture.Read (Guid.NewGuid (), file, path);

				return (original, PictureWidth (original.Bytes));
			}

			// Skia decodes only the first frame of an animation.
			if (webp && signature.Length >= 21 && signature[12..].StartsWith ("VP8X"u8) && (signature[20] & 2) != 0)
				throw new NotSupportedException ("Attach the animated WebP to keep its animation, or insert a still image.");

			if (tiff)
				throw new NotSupportedException ("TIFF pictures cannot be inserted. Convert the picture to PNG or attach the original file.");

			Bitmap bitmap;

			try {
				bitmap = new Bitmap (file);
			} catch (Exception ex) when (ex is not IOException) {
				throw new NotSupportedException ("This picture could not be decoded. Convert it to PNG or attach the original file.", ex);
			}

			using (bitmap) {
				CheckPictureDimensions (bitmap);

				using var png = new MemoryStream ();

				bitmap.Save (png, PngBitmapEncoderOptions.Default);

				if (png.Length > ComposerPicture.MaxBytes)
					throw new NotSupportedException ("The converted PNG exceeds 20 MiB. Resize the picture or attach the original file.");

				return (new ComposerPicture (Guid.NewGuid (), "png", png.ToArray (), Path.ChangeExtension (Path.GetFileName (path), ".png")), bitmap.PixelSize.Width);
			}
		}

		static int PictureWidth (byte[] bytes)
		{
			using var source = new MemoryStream (bytes, false);
			using var bitmap = new Bitmap (source);

			CheckPictureDimensions (bitmap);

			return bitmap.PixelSize.Width;
		}

		static void CheckPictureDimensions (Bitmap bitmap)
		{
			if ((long) bitmap.PixelSize.Width * bitmap.PixelSize.Height > 40_000_000)
				throw new NotSupportedException ("Pictures larger than 40 megapixels are not supported.");
		}
	}
}
