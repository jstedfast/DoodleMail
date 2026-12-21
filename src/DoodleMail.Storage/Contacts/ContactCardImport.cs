// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using MimeKit;
using SkiaSharp;
using VCardKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Maps decoded vCards to new address book entries without adopting external identifiers.
	/// </summary>
	/// <remarks>
	/// Each top-level card becomes an unsaved contact, even when it has no email address.
	/// Embedded portraits are validated locally; the importer does not retrieve external photo URLs.
	/// </remarks>
	public static class ContactCardImport
	{
		/// <summary>
		/// Gets the largest encoded portrait accepted for vCard interchange.
		/// </summary>
		/// <value>The inclusive limit of 4 MiB for the image file after any Base64 decoding.</value>
		public static int MaxPhotoBytes => 4 * 1024 * 1024;

		/// <summary>
		/// Reads all top-level contacts before any are saved. The caller retains ownership of the stream.
		/// </summary>
		/// <remarks>
		/// Mailboxes are ordered by preference and duplicates are removed without regard to case.
		/// An error in any card rejects the batch rather than returning partial results.
		/// </remarks>
		/// <param name="source">The readable stream positioned at the start of the vCard data.</param>
		/// <param name="cancellationToken">A token for canceling parsing and contact conversion.</param>
		/// <returns>New contacts in input order, with empty IDs for the address book to assign.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="source"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The batch is empty, malformed or exceeds the reader's limits, including the 16 MiB input limit.
		/// A card with no supported fields, an invalid mailbox or an unusable embedded portrait also fails import.
		/// </exception>
		/// <exception cref="IOException">
		/// The source stream could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was observed before the complete batch was returned.
		/// </exception>
		public static IReadOnlyList<ContactChange> Read (Stream source, CancellationToken cancellationToken = default)
		{
			try {
				var cards = VCardReader.Read (source, cancellationToken);

				if (cards.Count == 0)
					throw new InvalidDataException ("The file contains no contacts.");

				var contacts = cards.Select (card => ToContact (card, cancellationToken)).ToArray ();

				cancellationToken.ThrowIfCancellationRequested ();

				return contacts;
			} catch (FormatException ex) {
				throw new InvalidDataException (ex.Message, ex);
			}
		}

		static string DateText (string value)
		{
			if (DateOnly.TryParseExact (value, ["yyyyMMdd", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
				return date.ToString ("yyyy-MM-dd", CultureInfo.InvariantCulture);

			if (value.StartsWith ("--", StringComparison.Ordinal) && DateOnly.TryParseExact ("2000" + value[2..],
				["yyyyMMdd", "yyyyMM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
				return date.ToString ("--MM-dd", CultureInfo.InvariantCulture);

			if (DateTimeOffset.TryParseExact (value, ["yyyyMMdd'T'HHmmsszzz", "yyyyMMdd'T'HHmmss'Z'", "yyyy-MM-dd'T'HH:mm:sszzz"],
				CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
				return timestamp.ToString ("O", CultureInfo.InvariantCulture);

			return value;
		}

		static byte[]? ReadPhoto (VCardProperty property)
		{
			var bytes = property.Binary;

			if (bytes == null) {
				var value = property.Value;

				if (!value.StartsWith ("data:", StringComparison.OrdinalIgnoreCase))
					return null;

				var comma = value.IndexOf (',');

				if (comma < 5 || !value.AsSpan (5, comma - 5).EndsWith (";base64", StringComparison.OrdinalIgnoreCase))
					throw new InvalidDataException ("Expected a base64-encoded vCard photo.");

				if (value.Length - comma - 1 > (MaxPhotoBytes + 2) / 3 * 4)
					throw new InvalidDataException ("The vCard photo exceeds 4 MiB.");

				bytes = Convert.FromBase64String (value[(comma + 1)..]);
			}

			return bytes;
		}

		/// <summary>
		/// Validates an embedded portrait and identifies its media type from the image bytes.
		/// </summary>
		/// <remarks>
		/// The image must decode completely, with each dimension at most 8192 pixels and at most
		/// 16,777,216 pixels in total. The original bytes are not replaced or re-encoded.
		/// </remarks>
		/// <param name="bytes">The encoded image file, without a data URI prefix or Base64 wrapping.</param>
		/// <returns><c>image/jpeg</c> or <c>image/png</c>, according to the decoded format.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="bytes"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The photo is damaged, exceeds the import limits, or is neither JPEG nor PNG.
		/// </exception>
		public static string GetPhotoMediaType (byte[] bytes)
		{
			ArgumentNullException.ThrowIfNull (bytes);

			if (bytes.Length > MaxPhotoBytes)
				throw new InvalidDataException ("The vCard photo exceeds 4 MiB.");

			using var stream = new MemoryStream (bytes, false);
			using var codec = SKCodec.Create (stream);

			if (codec == null || codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png))
				throw new InvalidDataException ("The vCard photo is not a JPEG or PNG image.");

			var info = codec.Info;

			if (info.Width is <= 0 or > 8192 || info.Height is <= 0 or > 8192 || (long) info.Width * info.Height > 16 * 1024 * 1024)
				throw new InvalidDataException ("The vCard photo dimensions are too large.");

			using var bitmap = new SKBitmap (info.Width, info.Height);

			if (codec.GetPixels (bitmap.Info, bitmap.GetPixels ()) != SKCodecResult.Success)
				throw new InvalidDataException ("The embedded vCard photo is damaged.");

			return codec.EncodedFormat == SKEncodedImageFormat.Jpeg ? "image/jpeg" : "image/png";
		}

		static ContactChange ToContact (VCard card, CancellationToken cancellationToken)
		{
			var emails = new List<(ContactField Field, int Preference)> ();
			var phones = new List<ContactField> ();
			var sites = new List<ContactField> ();
			var postal = new List<ContactField> ();
			var details = new ContactChange ("", []) { IsDeleted = false };

			foreach (var p in card.Properties) {
				cancellationToken.ThrowIfCancellationRequested ();

				var value = p.Value;
				var types = p.Parameters.GetValueOrDefault ("TYPE") ?? [];
				var label = types.Contains ("home", StringComparer.OrdinalIgnoreCase) ? "Home" :
					types.Contains ("work", StringComparer.OrdinalIgnoreCase) ? "Work" : null;

				switch (p.Name) {
				case "FN": details = details with { DisplayName = value }; break;
				case "N": details = details with { FamilyName = Component (p, 0), GivenName = Component (p, 1) }; break;
				case "ORG": details = details with { Company = value, Department = string.Join (" / ", p.Components.Skip (1).SelectMany (c => c)) }; break;
				case "TITLE": details = details with { JobTitle = value }; break;
				case "NOTE": details = details with { Notes = details.Notes.Length == 0 ? value : details.Notes + "\n" + value }; break;
				case "BDAY": details = details with { Birthday = DateText (value) }; break;
				case "ANNIVERSARY": details = details with { Anniversary = DateText (value) }; break;
				case "PHOTO" when details.Photo == null:
					details = details with { Photo = ReadPhoto (p) };
					break;
				case "EMAIL":
					value = value.Trim ();

					if (!MailboxAddress.TryParse (value, out var mailbox) || mailbox.Address != value || mailbox.Domain.Length == 0 || value.Any (char.IsControl))
						throw new InvalidDataException ("The vCard contains an invalid email address.");

					var pref = p.Parameters.GetValueOrDefault ("PREF")?.FirstOrDefault ();
					var rank = int.TryParse (pref, out int n) && n is >= 1 and <= 100 ? n : types.Contains ("pref", StringComparer.OrdinalIgnoreCase) ? 1 : 101;

					emails.Add ((new ContactField (label ?? "Other", value), rank));
					break;
				case "TEL":
					phones.Add (new ContactField (types.Contains ("cell", StringComparer.OrdinalIgnoreCase) ? "Mobile" : label ?? "Home",
						value.StartsWith ("tel:", StringComparison.OrdinalIgnoreCase) ? value[4..] : value));
					break;
				case "URL": case "X-WEBSITE":
					sites.Add (new ContactField (label ?? "Work", value));
					break;
				case "ADR":
					var lines = p.Components.Select (c => string.Join (" ", c)).ToArray ();
					var parts = new ContactAddressParts (string.Join ("\n", lines.Take (3).Where (s => s.Length > 0)),
						Component (p, 3), Component (p, 4), Component (p, 6), Component (p, 5));

					postal.Add (new ContactField (label ?? "Other", string.Join ("\n", lines.Where (s => s.Length > 0))) { Parts = parts });
					break;
				}
			}

			var fields = emails.OrderBy (p => p.Preference).Select (p => p.Field).DistinctBy (f => f.Value, StringComparer.OrdinalIgnoreCase).ToArray ();
			var display = string.IsNullOrWhiteSpace (details.DisplayName) ? (details.GivenName + " " + details.FamilyName).Trim () : details.DisplayName;

			if (display.Length == 0 && string.IsNullOrWhiteSpace (details.Company + details.Department + details.JobTitle + details.Notes +
				details.Birthday + details.Anniversary) && fields.Length == 0 && !phones.Concat (postal).Concat (sites).Any (p => !string.IsNullOrWhiteSpace (p.Value)))
				throw new InvalidDataException ("A vCard contains no supported contact fields.");

			return details with {
				DisplayName = display, EmailFields = fields, Addresses = fields.Select (p => new ContactAddress (display, p.Value)).ToArray (),
				Phones = phones, PostalAddresses = postal, Websites = sites
			};
		}

		static string Component (VCardProperty property, int index) => string.Join (" ", property.Components.ElementAtOrDefault (index) ?? []);
	}
}
