// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using NUnit.Framework;
using SkiaSharp;

namespace DoodleMail.Storage.Tests {
	public class ContactPictureCropTests
	{
		[TestCase (true)]
		[TestCase (false)]
		public void ZoomAndPanSaveOnlyTheFramedPixels (bool portrait)
		{
			using var bitmap = new SKBitmap (portrait ? 60 : 120, portrait ? 120 : 60);
			using var canvas = new SKCanvas (bitmap);
			using var mark = new SKPaint { Color = SKColors.Green };

			canvas.Clear (SKColors.Red);
			canvas.DrawRect (SKRect.Create (bitmap.Width - 30, bitmap.Height - 30, 30, 30), mark);
			using var png = bitmap.Encode (SKEncodedImageFormat.Png, 100);
			using var crop = ContactPictureCrop.Decode (png.ToArray ());

			Assert.That (crop.Area, Is.EqualTo (SKRect.Create ((bitmap.Width - 60) / 2, (bitmap.Height - 60) / 2, 60, 60)));
			crop.SetZoom (2);
			crop.Pan (-10, -10);
			Assert.That (crop.Area, Is.EqualTo (SKRect.Create (bitmap.Width - 30, bitmap.Height - 30, 30, 30)));

			using var result = SKBitmap.Decode (crop.Encode ());
			Assert.That ((result.Width, result.Height), Is.EqualTo ((512, 512)));
			foreach (var pixel in new[] { result.GetPixel (2, 2), result.GetPixel (256, 256), result.GetPixel (509, 509) })
				Assert.That (pixel.Green, Is.GreaterThan (pixel.Red + 80));

			crop.SetZoom (1);
			Assert.That (crop.Area, Is.EqualTo (SKRect.Create (bitmap.Width - 60, bitmap.Height - 60, 60, 60)));
		}

		[Test]
		public void CameraRotationIsAppliedBeforeFraming ()
		{
			using var bitmap = new SKBitmap (80, 40);
			using var jpeg = bitmap.Encode (SKEncodedImageFormat.Jpeg, 90);
			var bytes = jpeg.ToArray ();
			// A JPEG APP1 EXIF segment with orientation 6 (rotate 90 degrees clockwise).
			var exif = Convert.FromHexString ("FFE1002245786966000049492A0008000000010012010300010000000600000000000000");
			using var crop = ContactPictureCrop.Decode ([.. bytes[..2], .. exif, .. bytes[2..]]);

			Assert.That ((crop.Pixels.Width, crop.Pixels.Height), Is.EqualTo ((40, 80)));
			Assert.That (crop.Area, Is.EqualTo (SKRect.Create (0, 20, 40, 40)));
		}
	}
}
