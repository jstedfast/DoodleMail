// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using NUnit.Framework;
using VCardKit;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class VCardKitTests
	{
		sealed class CancelOnReadStream : MemoryStream
		{
			readonly CancellationTokenSource stop;

			public CancelOnReadStream (CancellationTokenSource stop) : base ("BEGIN:VCARD\r\n"u8.ToArray ())
			{
				this.stop = stop;
			}

			/// <summary>
			/// Cancels after consuming the first chunk; the reader must not request another.
			/// </summary>
			public override int Read (byte[] buffer, int offset, int count)
			{
				Assert.That (stop.IsCancellationRequested, Is.False);
				int read = base.Read (buffer, offset, count);
				stop.Cancel ();
				return read;
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public void ImportStopsBeforeReadingAnotherChunk (bool cancelBeforeRead)
		{
			using var stop = new CancellationTokenSource ();
			using var stream = new CancelOnReadStream (stop);

			if (cancelBeforeRead)
				stop.Cancel ();

			var error = Assert.Throws<OperationCanceledException> (() => ContactCardImport.Read (stream, stop.Token));

			Assert.That (error!.CancellationToken, Is.EqualTo (stop.Token));
			Assert.That (stream.Position, Is.EqualTo (cancelBeforeRead ? 0 : stream.Length));
		}

		static IEnumerable<VCard> CancelAfterCard (CancellationTokenSource stop)
		{
			var card = new VCard (VCardVersion.V4_0);

			card.Add ("FN", "Example");
			yield return card;
			stop.Cancel ();
		}

		[Test]
		public void CancellationAfterStagingDoesNotTouchTheDestination ()
		{
			using var stop = new CancellationTokenSource ();
			using var stream = new MemoryStream ();

			stream.WriteByte (42);
			Assert.Throws<OperationCanceledException> (() => VCardWriter.Write (stream, CancelAfterCard (stop), cancellationToken: stop.Token));
			Assert.That (stream.ToArray (), Is.EqualTo (new byte[] { 42 }));
		}

		[TestCase ("2.1", VCardVersion.V2_1)]
		[TestCase ("3.0", VCardVersion.V3_0)]
		[TestCase ("4.0", VCardVersion.V4_0)]
		public void ReadsContactsWithoutFlatteningEmbeddedAgents (string version, VCardVersion expected)
		{
			using var file = File.OpenRead (Path.Combine (TestContext.CurrentContext.TestDirectory, "TestData", "VCardNet", $"contacts-{version}.vcf"));
			var cards = VCardReader.Read (file);
			var person = cards[0];

			Assert.That (cards, Has.Count.EqualTo (2));
			Assert.That (person.Version, Is.EqualTo (expected));
			Assert.That (person.Properties.Single (p => p.Name == "FN").Value, Is.EqualTo ("John Doe"));
			Assert.That (person.Properties.Single (p => p.Name == "ORG").Components[1], Is.EqualTo (new[] { "Software Division" }));
			Assert.That (person.Properties.Single (p => p.Name == "CATEGORIES").Components.Single (), Is.EqualTo (new[] { "Friends", "Colleagues" }));
			if (expected != VCardVersion.V4_0)
				Assert.That (person.Properties.Single (p => p.Name == "AGENT").Agent!.Properties.Single (p => p.Name == "FN").Value, Is.EqualTo ("Jane Doe"));

			file.Position = 0;
			Assert.That (ContactCardImport.Read (file)[0].Phones, Has.Count.EqualTo (2));
		}

		[Test]
		public void ReadsLegacyTransferEncodingsBeforeCharacterDecoding ()
		{
			using var file = new MemoryStream (Encoding.ASCII.GetBytes ("BEGIN:VCARD\r\nVERSION:2.1\r\n" +
				"FN;CHARSET=ISO-8859-1;ENCODING=QUOTED-PRINTABLE:Andr=\r\n=E9\r\n" +
				"PHOTO;JPEG;ENCODING=BASE64:\r\n AQID\r\n BAU=\r\n\r\nEND:VCARD\r\n"));
			var card = VCardReader.Read (file).Single ();

			Assert.That (card.Properties[0].Value, Is.EqualTo ("Andr\u00e9"));
			Assert.That (card.Properties[1].Binary, Is.EqualTo (new byte[] { 1, 2, 3, 4, 5 }));
		}

		[Test]
		public void UnfoldsOctetsBeforeDecodingUtf8 ()
		{
			using var file = new MemoryStream ();
			file.Write (Encoding.ASCII.GetBytes ("BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Andr"));
			file.Write ([0xc3, 13, 10, 32, 0xa9]);
			file.Write (Encoding.ASCII.GetBytes ("\r\nEND:VCARD\r\n"));
			file.Position = 0;

			Assert.That (VCardReader.Read (file).Single ().Properties[0].Value, Is.EqualTo ("Andr\u00e9"));
		}

		[TestCase (VCardVersion.V3_0)]
		[TestCase (VCardVersion.V4_0)]
		public void RoundTripsComponentsListsAndUtf8Folds (VCardVersion version)
		{
			var card = new VCard (version);
			var name = string.Concat (Enumerable.Repeat ("\U0001f600", 30)) + ", Jr.";

			card.Add ("FN", name);
			var n = card.Add ("N", "A;B", "Jane", "", "", "");
			n.Components[0].Add ("West, East");
			card.Add ("NOTE", "A\\B\nsecond line");
			card.Add ("URL", "https://example.test/a;b?q=1,2");
			using var file = new MemoryStream ();
			VCardWriter.Write (file, [card]);
			var text = new UTF8Encoding (false, true).GetString (file.ToArray ());

			Assert.That (text, Does.Contain ("\r\n ").And.Contain ("A\\;B,West\\, East;Jane;;;"));
			Assert.That (text.Split ("\r\n").All (line => Encoding.UTF8.GetByteCount (line) <= 75), Is.True);
			file.Position = 0;
			var decoded = VCardReader.Read (file).Single ();
			Assert.That (decoded.Properties.Single (p => p.Name == "FN").Value, Is.EqualTo (name));
			Assert.That (decoded.Properties.Single (p => p.Name == "N").Components[0], Is.EqualTo (n.Components[0]));
			Assert.That (decoded.Properties.Single (p => p.Name == "NOTE").Value, Is.EqualTo ("A\\B\nsecond line"));
			Assert.That (decoded.Properties.Single (p => p.Name == "URL").Value, Is.EqualTo ("https://example.test/a;b?q=1,2"));
		}

		[Test]
		public void RoundTripsQuotedParametersWithoutChangingTextEscapes ()
		{
			var card = new VCard (VCardVersion.V4_0);
			card.Add ("FN", "Example");
			var tel = card.Add ("TEL", "tel:+1555");
			tel.Group = "item1";
			tel.Parameters["VALUE"] = ["uri"];
			tel.Parameters["X-LABEL"] = ["Desk: \"A\"; floor 1, east\ncaret^"];
			using var file = new MemoryStream ();
			VCardWriter.Write (file, [card]);

			file.Position = 0;
			var actual = VCardReader.Read (file).Single ().Properties.Single (p => p.Name == "TEL");
			Assert.That (actual.Group, Is.EqualTo ("item1"));
			Assert.That (actual.Parameters["X-LABEL"], Is.EqualTo (tel.Parameters["X-LABEL"]));
		}

		[Test]
		public void LegacyBinaryCanBeSavedAsV3WithoutChangingBytes ()
		{
			using var file = new MemoryStream (Encoding.ASCII.GetBytes ("BEGIN:VCARD\r\nVERSION:2.1\r\nFN:Example\r\n" +
				"PHOTO;JPEG;ENCODING=BASE64:/9gA\r\n /w==\r\n\r\nEND:VCARD\r\n"));
			var cards = VCardReader.Read (file);
			using var modern = new MemoryStream ();
			VCardWriter.Write (modern, cards, VCardVersion.V3_0);

			modern.Position = 0;
			var result = VCardReader.Read (modern).Single ();
			Assert.That (result.Version, Is.EqualTo (VCardVersion.V3_0));
			Assert.That (result.Properties.Single (p => p.Name == "PHOTO").Binary, Is.EqualTo (new byte[] { 255, 216, 0, 255 }));
		}

		[Test]
		public void IncompatibleBirthdayInSecondCardDoesNotPartiallyWriteExport ()
		{
			var good = new VCard (VCardVersion.V4_0);
			var incompatible = new VCard (VCardVersion.V4_0);
			using var file = new MemoryStream ();

			good.Add ("FN", "First");
			incompatible.Add ("FN", "Second");
			incompatible.Add ("BDAY", "--0229");
			Assert.Catch<NotSupportedException> (() => VCardWriter.Write (file, [good, incompatible], VCardVersion.V3_0));
			Assert.That (file.Length, Is.Zero);
		}
	}
}
