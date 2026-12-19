// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using SkiaSharp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Owns the decoded picture and the square source rectangle shared by the preview and saved portrait.
	/// </summary>
	internal sealed class ContactPictureCrop : IDisposable
	{
		const int OutputSize = 512;

		float centerX;
		float centerY;
		float zoom = 1;

		/// <summary>
		/// Gets the oriented, premultiplied BGRA pixels used for the preview.
		/// </summary>
		internal SKBitmap Pixels { get; }

		/// <summary>
		/// Gets the current crop in source pixels, including the corners outside the circular guide.
		/// </summary>
		internal SKRect Area {
			get {
				float side = Math.Min (Pixels.Width, Pixels.Height) / zoom;

				return SKRect.Create (centerX - side / 2, centerY - side / 2, side, side);
			}
		}

		ContactPictureCrop (SKBitmap pixels)
		{
			Pixels = pixels;
			centerX = pixels.Width / 2f;
			centerY = pixels.Height / 2f;
		}

		/// <summary>
		/// Reads a bounded local file without keeping it open while the user adjusts the crop.
		/// </summary>
		internal static ContactPictureCrop Open (string path)
		{
			using var file = File.OpenRead (path);

			if (file.Length > ComposerPicture.MaxBytes)
				throw new InvalidDataException ("Choose a picture no larger than 20 MiB.");

			var bytes = new byte[(int) file.Length];
			file.ReadExactly (bytes);
			return Decode (bytes);
		}

		/// <summary>
		/// Decodes a JPEG or PNG and applies its encoded orientation before defining crop coordinates.
		/// </summary>
		internal static ContactPictureCrop Decode (byte[] bytes)
		{
			using var data = SKData.CreateCopy (bytes);
			using var codec = SKCodec.Create (data);

			if (codec == null || codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png))
				throw new InvalidDataException ("Choose a JPEG or PNG picture.");

			if ((long) codec.Info.Width * codec.Info.Height > 40_000_000)
				throw new InvalidDataException ("Choose a picture no larger than 40 megapixels.");

			using var image = SKImage.FromEncodedData (data);

			if (image == null)
				throw new InvalidDataException ("The picture could not be decoded.");

			var pixels = new SKBitmap (new SKImageInfo (image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Premul));

			if (!image.ReadPixels (pixels.Info, pixels.GetPixels (), pixels.RowBytes, 0, 0)) {
				pixels.Dispose ();
				throw new InvalidDataException ("The picture could not be decoded.");
			}

			pixels.SetImmutable ();

			return new ContactPictureCrop (pixels);
		}

		/// <summary>
		/// Zooms about the current crop center, keeping the square inside the image.
		/// </summary>
		internal void SetZoom (double value)
		{
			zoom = (float) Math.Clamp (value, 1, 4);
			Pan (0, 0);
		}

		/// <summary>
		/// Moves the picture by fractions of the preview width and height, clamping at its edges.
		/// </summary>
		internal void Pan (double x, double y)
		{
			float side = Math.Min (Pixels.Width, Pixels.Height) / zoom;
			float half = side / 2;

			centerX = Math.Clamp (centerX - (float) x * side, half, Pixels.Width - half);
			centerY = Math.Clamp (centerY - (float) y * side, half, Pixels.Height - half);
		}

		/// <summary>
		/// Encodes just the displayed square as a JPEG usable by the local book, Google and Microsoft.
		/// </summary>
		internal byte[] Encode ()
		{
			var area = Area;
			var bounds = new SKRectI ((int) Math.Floor (area.Left), (int) Math.Floor (area.Top),
				(int) Math.Ceiling (area.Right), (int) Math.Ceiling (area.Bottom));
			using var framed = new SKBitmap ();
			using var portrait = new SKBitmap (OutputSize, OutputSize);
			using var canvas = new SKCanvas (portrait);

			// Limit linear filtering to pixels inside the frame, even when enlarging a small portrait.
			if (!Pixels.ExtractSubset (framed, bounds))
				throw new InvalidDataException ("Cannot crop the contact picture.");

			area.Offset (-bounds.Left, -bounds.Top);
			using var image = SKImage.FromBitmap (framed);
			canvas.Clear (SKColors.White);
			canvas.DrawImage (image, area, SKRect.Create (OutputSize, OutputSize), new SKSamplingOptions (SKFilterMode.Linear));
			using var jpeg = portrait.Encode (SKEncodedImageFormat.Jpeg, 90);

			return jpeg?.ToArray () ?? throw new InvalidDataException ("Cannot encode the contact picture.");
		}

		/// <summary>
		/// Releases the decoded source pixels.
		/// </summary>
		public void Dispose () => Pixels.Dispose ();
	}
}
