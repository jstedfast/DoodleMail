// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using Microsoft.VisualBasic.FileIO;
using MimeKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Maps columns from a comma-delimited Outlook export to contact fields.
	/// </summary>
	/// <remarks>
	/// Use <see cref="Read"/> for recognized English column names. For other exports, call
	/// <see cref="Open"/> to preview a snapshot, then <see cref="ReadContacts"/> with the chosen
	/// mapping. Neither path writes to the address book.
	/// </remarks>
	public sealed class OutlookCsvImport
	{
		readonly byte[] bytes;
		readonly int length;

		OutlookCsvImport (byte[] bytes, int length, string[] headers, string[] sample)
		{
			this.bytes = bytes;
			this.length = length;
			Headers = Array.AsReadOnly (headers);
			Sample = Array.AsReadOnly (sample);
		}

		/// <summary>
		/// Gets the contact fields available as mapping destinations.
		/// </summary>
		/// <value>The canonical names accepted by <see cref="ReadContacts"/>, including numbered address and phone slots.</value>
		public static IReadOnlyList<string> Fields { get; } = Array.AsReadOnly (new[] {
			"Display Name", "First Name", "Middle Name", "Last Name", "E-mail Address", "E-mail 2 Address", "E-mail 3 Address",
			"Company", "Department", "Job Title", "Mobile Phone", "Business Phone", "Business Phone 2", "Home Phone", "Home Phone 2",
			"Other Phone", "Web Page", "Notes"
		}.Concat (new[] { "Business", "Home", "Other" }.SelectMany (prefix =>
			new[] { "Street", "Street 2", "Street 3", "City", "State", "Country/Region", "Postal Code" }.Select (suffix => prefix + " " + suffix))).ToArray ());

		/// <summary>
		/// Gets the source column names in file order.
		/// </summary>
		/// <value>The original header cells. Their positions identify columns even when names repeat.</value>
		public IReadOnlyList<string> Headers { get; }

		/// <summary>
		/// Gets the first contact's values in the same order as the headers, for previewing a mapping.
		/// </summary>
		/// <value>The first nonblank data row, with one cell per source column.</value>
		public IReadOnlyList<string> Sample { get; }

		/// <summary>
		/// Suggests a destination for an English Outlook header, or null to leave it unmapped.
		/// </summary>
		/// <remarks>
		/// Matching ignores case and surrounding whitespace and accepts both <c>Email</c> and
		/// <c>E-mail</c> at the start of a mailbox column name.
		/// </remarks>
		/// <param name="header">The source column name from the export.</param>
		/// <returns>The matching name in <see cref="Fields"/>, or <see langword="null"/> for an unknown header.</returns>
		public static string? SuggestField (string header)
		{
			var name = header.Trim ();

			if (name.StartsWith ("Email ", StringComparison.OrdinalIgnoreCase))
				name = "E-mail " + name["Email ".Length..];

			return Fields.FirstOrDefault (field => field.Equals (name, StringComparison.OrdinalIgnoreCase));
		}

		/// <summary>
		/// Reads and validates the entire batch before returning any contacts.
		/// </summary>
		/// <remarks>
		/// The caller retains ownership of the stream. Input must be UTF-8, with or without a BOM.
		/// Cancellation and malformed records do not return a partial batch.
		/// </remarks>
		/// <param name="source">A readable stream positioned at the CSV header.</param>
		/// <param name="cancellationToken">A token for canceling the snapshot or row conversion.</param>
		/// <returns>Unsaved contacts in file order, using the suggested mappings for recognized headers.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="source"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The export exceeds 16 MiB or 256 columns, has no contacts, contains malformed data, or its
		/// headers map to no fields or to duplicate destinations.
		/// </exception>
		/// <exception cref="IOException">
		/// The source stream could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was observed before the batch was returned.
		/// </exception>
		public static IReadOnlyList<ContactChange> Read (Stream source, CancellationToken cancellationToken = default)
		{
			var csv = Open (source, cancellationToken);

			return csv.ReadContacts (csv.Headers.Select (SuggestField).ToArray (), cancellationToken);
		}

		/// <summary>
		/// Captures a bounded UTF-8 snapshot and previews its columns before any mapping is applied.
		/// </summary>
		/// <remarks>
		/// The caller retains ownership of the stream, which need not support seeking.
		/// Only the header and first nonblank record are parsed for preview. Later records and
		/// mapped field values are validated by <see cref="ReadContacts"/>.
		/// </remarks>
		/// <param name="source">The UTF-8 CSV stream to read from its current position to the end.</param>
		/// <param name="cancellationToken">A token for canceling the read and preview.</param>
		/// <returns>A reusable snapshot independent of the source stream.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="source"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The export exceeds 16 MiB or 256 columns, lacks a header or sample, or invalid UTF-8,
		/// CSV quoting or an inconsistent column count is encountered while reading the preview.
		/// </exception>
		/// <exception cref="IOException">
		/// The source stream could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was observed while capturing or previewing the export.
		/// </exception>
		public static OutlookCsvImport Open (Stream source, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (source);

			using var buffer = new MemoryStream ();
			var chunk = new byte[8192];

			while (true) {
				cancellationToken.ThrowIfCancellationRequested ();

				int count = source.Read (chunk, 0, chunk.Length);

				if (count == 0)
					break;

				if (buffer.Length + count > 16 * 1024 * 1024)
					throw new InvalidDataException ("The Outlook CSV exceeds 16 MiB.");

				buffer.Write (chunk, 0, count);
			}

			cancellationToken.ThrowIfCancellationRequested ();

			var bytes = buffer.GetBuffer ();
			int length = (int) buffer.Length;

			return Parse (bytes, length, parser => {
				var header = parser.ReadFields () ?? throw new InvalidDataException ("The CSV has no header.");

				if (header.Length > 256)
					throw new InvalidDataException ("The Outlook CSV exceeds 256 columns.");

				if (ReadRow (parser, header.Length, cancellationToken, out _) is { } sample)
					return new OutlookCsvImport (bytes, length, header, sample);

				throw new InvalidDataException ("The CSV contains no contacts.");
			});
		}

		/// <summary>
		/// Reads the captured batch with one destination field per source column. Null skips a column.
		/// Duplicate destinations are rejected rather than silently discarding data.
		/// </summary>
		/// <remarks>
		/// Each call starts from the beginning of the snapshot and includes the sample row.
		/// Blank rows are skipped. An invalid mapping can be corrected without reopening the stream.
		/// </remarks>
		/// <param name="mapping">A name from <see cref="Fields"/> or <see langword="null"/> for each entry in <see cref="Headers"/>.</param>
		/// <param name="cancellationToken">A token checked before mapping, between rows and before returning the batch.</param>
		/// <returns>All converted contacts in source order, including contacts without mailboxes.</returns>
		/// <exception cref="InvalidDataException">
		/// The mapping has the wrong length, selects no fields or uses an unknown or repeated field.
		/// Alternatively, a row is malformed, has no mapped data or contains an invalid mapped email address.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was observed before the batch was returned.
		/// </exception>
		public IReadOnlyList<ContactChange> ReadContacts (IReadOnlyList<string?> mapping, CancellationToken cancellationToken = default)
		{
			var columns = new Dictionary<string, int> (StringComparer.OrdinalIgnoreCase);

			cancellationToken.ThrowIfCancellationRequested ();

			if (mapping.Count != Headers.Count)
				throw new InvalidDataException ("The mapping must cover every CSV column.");

			for (int i = 0; i < mapping.Count; i++) {
				if (mapping[i] is not { } target)
					continue;

				if (!Fields.Contains (target) || !columns.TryAdd (target, i))
					throw new InvalidDataException ("Choose a distinct contact field for each mapped column.");
			}

			if (columns.Count == 0)
				throw new InvalidDataException ("Map at least one CSV column to a contact field.");

			return Parse (bytes, length, parser => {
				var contacts = new List<ContactChange> ();

				parser.ReadFields ();

				while (ReadRow (parser, Headers.Count, cancellationToken, out long line) is { } row)
					contacts.Add (ToContact (columns, row, line));

				cancellationToken.ThrowIfCancellationRequested ();

				return contacts;
			});
		}

		static string[]? ReadRow (TextFieldParser parser, int width, CancellationToken cancellationToken, out long line)
		{
			while (true) {
				cancellationToken.ThrowIfCancellationRequested ();

				line = parser.LineNumber;

				var row = parser.ReadFields ();

				if (row == null)
					return null;

				if (row.All (string.IsNullOrWhiteSpace))
					continue;

				if (row.Length != width)
					throw new InvalidDataException ($"CSV line {line} has a different number of fields than the header.");

				return row;
			}
		}

		static T Parse<T> (byte[] bytes, int length, Func<TextFieldParser, T> read)
		{
			try {
				using var stream = new MemoryStream (bytes, 0, length, false);
				using var parser = new TextFieldParser (stream, new UTF8Encoding (true, true), false) { TrimWhiteSpace = false };

				parser.SetDelimiters (",");

				return read (parser);
			} catch (MalformedLineException ex) {
				throw new InvalidDataException ($"Invalid CSV quoting at line {ex.LineNumber}.", ex);
			} catch (DecoderFallbackException ex) {
				throw new InvalidDataException ("Save the Outlook CSV as UTF-8 and try again.", ex);
			}
		}

		static string Field (Dictionary<string, int> columns, string[] row, string name)
		{
			return columns.TryGetValue (name, out int index) ? row[index] : "";
		}

		static ContactChange ToContact (Dictionary<string, int> columns, string[] row, long line)
		{
			var given = Field (columns, row, "First Name");
			var family = Field (columns, row, "Last Name");
			var display = Field (columns, row, "Display Name");
			var emails = new List<ContactField> ();
			var phones = new List<ContactField> ();
			var postal = new List<ContactField> ();

			if (string.IsNullOrWhiteSpace (display))
				display = string.Join (" ", new[] { given, Field (columns, row, "Middle Name"), family }.Where (s => !string.IsNullOrWhiteSpace (s)));

			foreach (var name in new[] { "E-mail Address", "E-mail 2 Address", "E-mail 3 Address" }) {
				var email = Field (columns, row, name).Trim ();

				if (email.Length == 0)
					continue;

				if (!MailboxAddress.TryParse (email, out var mailbox) || mailbox.Address != email || mailbox.Domain.Length == 0 || email.Any (char.IsControl))
					throw new InvalidDataException ($"CSV line {line} contains an invalid {name}.");

				if (!emails.Any (f => f.Value.Equals (email, StringComparison.OrdinalIgnoreCase)))
					emails.Add (new ContactField ("Other", email));
			}

			foreach (var (name, label) in new[] { ("Business Phone", "Work"), ("Business Phone 2", "Work"), ("Mobile Phone", "Mobile"),
				("Home Phone", "Home"), ("Home Phone 2", "Home"), ("Other Phone", "Other") }) {
				var phone = Field (columns, row, name);

				if (!string.IsNullOrWhiteSpace (phone))
					phones.Add (new ContactField (label, phone));
			}

			foreach (var prefix in new[] { "Home", "Business", "Other" }) {
				var street = string.Join ("\n", new[] { " Street", " Street 2", " Street 3" }.Select (suffix => Field (columns, row, prefix + suffix))
					.Where (s => !string.IsNullOrWhiteSpace (s)));
				var parts = new ContactAddressParts (street, Field (columns, row, prefix + " City"), Field (columns, row, prefix + " State"),
					Field (columns, row, prefix + " Country/Region"), Field (columns, row, prefix + " Postal Code"));
				var address = string.Join ("\n", new[] { street, parts.City, parts.Region, parts.PostalCode, parts.Country }.Where (s => !string.IsNullOrWhiteSpace (s)));

				if (address.Length != 0)
					postal.Add (new ContactField (prefix == "Business" ? "Work" : prefix, address) { Parts = parts });
			}

			var site = Field (columns, row, "Web Page");
			var contact = new ContactChange ("", emails.Select (f => new ContactAddress (display, f.Value)).ToArray ()) {
				IsDeleted = false, DisplayName = display, GivenName = given, FamilyName = family,
				Company = Field (columns, row, "Company"), Department = Field (columns, row, "Department"), JobTitle = Field (columns, row, "Job Title"),
				Notes = Field (columns, row, "Notes"), EmailFields = emails, Phones = phones, PostalAddresses = postal,
				Websites = string.IsNullOrWhiteSpace (site) ? [] : [new ContactField ("Work", site)]
			};

			if (emails.Count + phones.Count + postal.Count + contact.Websites.Count == 0 &&
				string.IsNullOrWhiteSpace (display + contact.Company + contact.Department + contact.JobTitle + contact.Notes))
				throw new InvalidDataException ($"CSV line {line} has no values in the mapped contact fields.");

			return contact;
		}
	}
}
