// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class OutlookCsvImportTests
	{
		[Test]
		public void PreviewsAndMapsLocalizedColumnsFromTheSameSnapshot ()
		{
			using var stream = new MemoryStream (Encoding.UTF8.GetBytes ("Adresse,Nom,Pr\u00e9nom,Unused\npat@example.org,Doe,Pat,ignored\nlee@example.org,Li,Lee,x"));
			var csv = OutlookCsvImport.Open (stream);
			stream.Close ();

			Assert.That (csv.Headers[2], Is.EqualTo ("Pr\u00e9nom"));
			Assert.That (csv.Sample[0], Is.EqualTo ("pat@example.org"));
			var contacts = csv.ReadContacts (["E-mail Address", "Last Name", "First Name", null]);

			Assert.That (contacts.Select (contact => contact.DisplayName), Is.EqualTo (new[] { "Pat Doe", "Lee Li" }));
			Assert.That (contacts[1].Addresses.Single ().Address, Is.EqualTo ("lee@example.org"));
		}

		[Test]
		public void RequiresDistinctSupportedDestinations ()
		{
			using var stream = new MemoryStream ("one,two\nx,y"u8.ToArray ());
			var csv = OutlookCsvImport.Open (stream);

			Assert.Throws<InvalidDataException> (() => csv.ReadContacts (["First Name", "First Name"]));
			Assert.Throws<InvalidDataException> (() => csv.ReadContacts ([null, null]));
			Assert.Throws<InvalidDataException> (() => csv.ReadContacts (["Unknown", null]));
		}

		[TestCase (" EMAIL 2 ADDRESS ", "E-mail 2 Address")]
		[TestCase ("Pr\u00e9nom", null)]
		public void SuggestsKnownHeadersOnly (string header, string? expected)
		{
			Assert.That (OutlookCsvImport.SuggestField (header), Is.EqualTo (expected));
		}

		[Test]
		public void ImportsByHeaderWithBomAndMultilineQuotedValues ()
		{
			using var stream = new MemoryStream (Encoding.UTF8.GetBytes ("\uFEFFNotes,E-mail 2 Address,Last Name,First Name,E-mail Address,Home City,Mobile Phone,Ignored\r\n" +
				"\"Met at \"\"Open House\"\",\r\nin May\",second@example.com,Doe,Ren\u00e9e,first@example.com,Paris,123,x\r\n" +
				",,Lee,Chris,,,,\r\n"));
			var contacts = OutlookCsvImport.Read (stream);
			var first = contacts[0];

			Assert.That (contacts, Has.Count.EqualTo (2));
			Assert.That (first.DisplayName, Is.EqualTo ("Ren\u00e9e Doe"));
			Assert.That (first.Notes.ReplaceLineEndings ("\n"), Is.EqualTo ("Met at \"Open House\",\nin May"));
			Assert.That (first.Addresses.Select (a => a.Address), Is.EqualTo (new[] { "first@example.com", "second@example.com" }));
			Assert.That (first.PostalAddresses.Single ().Parts!.City, Is.EqualTo ("Paris"));
			Assert.That (first.Phones.Single (), Is.EqualTo (new ContactField ("Mobile", "123")));
			Assert.That (contacts[1].IsDeleted, Is.False);
			Assert.That (stream.CanRead, Is.True);
		}

		[TestCase ("First Name,Notes\nPat,hello\nSam,\"unterminated")]
		[TestCase ("First Name,Notes\nPat,hello\nSam,too,many")]
		[TestCase ("E-mail Address\nvalid@example.com\nnot an address")]
		[TestCase ("Pr\u00e9nom\nPierre")]
		[TestCase ("First Name,Last Name\n")]
		public void RejectsUnusableBatches (string csv)
		{
			using var stream = new MemoryStream (Encoding.UTF8.GetBytes (csv));

			Assert.Throws<InvalidDataException> (() => OutlookCsvImport.Read (stream));
		}

		[Test]
		public void RejectsInvalidUtf8RatherThanReplacingCharacters ()
		{
			using var stream = new MemoryStream ([.. "First Name\nRen"u8, 0xe9]);

			Assert.Throws<InvalidDataException> (() => OutlookCsvImport.Read (stream));
		}
	}
}
