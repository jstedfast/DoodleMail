// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes an attachment without retaining its MIME tree or decoded bytes.
	/// </summary>
	/// <remarks>
	/// A MimeKit part path identifies the part in the original message even if two attachments share a filename. The display name alone is not a reliable extraction key.
	/// </remarks>
	/// <param name="Name">Suggested leaf filename after sanitization.</param>
	/// <param name="MimeType">Media type declared by the part.</param>
	/// <param name="PartPath">MimeIterator path locating the part within this specific message.</param>
	internal sealed record ReaderAttachment (string Name, string MimeType, string PartPath)
	{
		/// <summary>
		/// Gets the encoding of a directly addressable IMAP attachment, or null when
		/// extraction must use the original MIME message.
		/// </summary>
		internal ContentEncoding? SectionEncoding { get; init; }

		/// <summary>
		/// Enumerates saveable attachments in MIME traversal order.
		/// </summary>
		/// <remarks>
		/// Named files can be inline. Related resources, detached signatures and encryption machinery are excluded.
		/// Attachments in the signed content keep their original part paths. Attached messages are listed as units, not traversed for nested attachments.
		/// </remarks>
		/// <param name="message">The parsed message to inspect.</param>
		/// <param name="cancellationToken">Cancellation token for traversing the parts.</param>
		/// <returns>Attachment descriptors with safe suggested filenames and reusable part paths.</returns>
		/// <exception cref="OperationCanceledException">
		/// Enumeration was canceled.
		/// </exception>
		public static List<ReaderAttachment> List (MimeMessage message, CancellationToken cancellationToken)
		{
			var result = new List<ReaderAttachment> ();

			foreach (var (part, name, path) in VisibleAttachments.Enumerate (message, cancellationToken)) {
				var fallback = part is MessagePart ? "Attached message.eml" : "Attachment";

				result.Add (new ReaderAttachment (SafeName (Path.GetFileName (name ?? string.Empty), fallback), part.ContentType.MimeType, path));
			}

			return result;
		}

		/// <summary>
		/// Suggests an .eml filename from the entire subject, treating path separators as invalid characters.
		/// </summary>
		/// <param name="subject">The message subject, without a file extension added by the caller.</param>
		/// <returns>A sanitized filename ending in .eml, or Message.eml if no usable stem remains.</returns>
		internal static string MessageFileName (string subject)
		{
			return ExportFileName (subject, "Message", ".eml");
		}

		/// <summary>
		/// Suggests a safe vCard filename, using the company when the list shows a placeholder or email address instead of a name.
		/// </summary>
		/// <param name="person">Contact whose display name, personal names and company are considered in turn.</param>
		/// <returns>A sanitized filename ending in .vcf, or Contact.vcf if no usable stem remains.</returns>
		internal static string ContactFileName (CachedContact person)
		{
			var name = person.Name;

			if (string.IsNullOrWhiteSpace (name) || name == "Unnamed contact" || person.Addresses.Contains (name, StringComparer.OrdinalIgnoreCase)) {
				name = (person.GivenName + " " + person.FamilyName).Trim ();

				if (name.Length == 0)
					name = person.Company;
			}

			return ExportFileName (name, "Contact", ".vcf");
		}

		/// <summary>
		/// Suggests a safe leaf name with room for the supplied extension, including its leading dot.
		/// </summary>
		/// <param name="name">Proposed filename stem to sanitize.</param>
		/// <param name="fallback">Safe replacement stem used verbatim if sanitizing leaves no name.</param>
		/// <param name="extension">File suffix including the dot, shorter than 255 UTF-16 code units.</param>
		/// <returns>A filename of at most 255 UTF-16 code units, truncating only the stem and preserving surrogate pairs.</returns>
		internal static string ExportFileName (string name, string fallback, string extension)
		{
			var stem = SafeName (name, fallback);
			int limit = 255 - extension.Length;

			if (stem.Length > limit)
				stem = stem[..(char.IsHighSurrogate (stem[limit - 1]) ? limit - 1 : limit)];

			return stem + extension;
		}

		static string SafeName (string leaf, string fallback)
		{
			var invalid = Path.GetInvalidFileNameChars ();

			leaf = string.Concat (leaf.Select (c => invalid.Contains (c) || char.GetUnicodeCategory (c) == UnicodeCategory.Format ? '_' : c)).Trim ().TrimEnd ('.');

			if (string.IsNullOrWhiteSpace (leaf))
				return fallback;

			if (Regex.IsMatch (leaf.Split ('.')[0].TrimEnd (), @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase))
				leaf = "_" + leaf;

			return leaf;
		}

		/// <summary>
		/// Reopens the identified part and writes it to the chosen destination.
		/// </summary>
		/// <remarks>
		/// MimePart content is transfer-decoded; an attached message is serialized as a message.
		/// The caller retains ownership of the source stream. The destination is replaced only after
		/// a sibling temporary file has been written.
		/// </remarks>
		/// <param name="source">Seekable stream positioned at the start of the same MIME message used to list the attachment.</param>
		/// <param name="destination">Destination file path, including its directory.</param>
		/// <exception cref="ArgumentException">
		/// The source stream does not support seeking.
		/// </exception>
		/// <exception cref="FormatException">
		/// The source cannot be parsed as a MIME message.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The stored part path does not exist in the supplied message.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O failure occurs reading the message or writing or replacing the destination.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the destination file or its directory is denied.
		/// </exception>
		public void Save (Stream source, string destination)
		{
			using var message = MimeMessage.Load (source, MimeContentStorage.Source);
			using var iter = new MimeIterator (message);

			if (!iter.MoveTo (PartPath))
				throw new InvalidDataException ("The attachment was not found in the cached message.");

			WriteFile (destination, output => {
				switch (iter.Current) {
				case MessagePart { Message: not null } attached:
					attached.Message.WriteTo (output);
					break;
				case MimePart { Content: not null } part:
					part.Content.DecodeTo (output);
					break;
				default:
					iter.Current.WriteTo (output);
					break;
				}
			});
		}

		/// <summary>
		/// Saves this exact attachment from its transfer-encoded section, or from the
		/// original when it has no independent section. The factory receives an empty
		/// path only for the original. The returned stream is disposed after extraction.
		/// </summary>
		internal async Task SaveAsync (Func<string, Task<Stream>> open, string destination)
		{
			using var source = await open (SectionEncoding.HasValue ? PartPath : string.Empty);

			await Task.Run (() => {
				if (SectionEncoding is { } encoding) {
					using var content = new MimeContent (source, encoding);

					WriteFile (destination, output => content.DecodeTo (output));
				} else {
					Save (source, destination);
				}
			});
		}

		static void WriteFile (string destination, Action<Stream> write)
		{
			var temp = Path.Combine (Path.GetDirectoryName (destination)!, Path.GetRandomFileName ());

			using (var output = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
				try {
					write (output);
					output.Close ();
					File.Move (temp, destination, true);
				} finally {
					output.Close ();
					File.Delete (temp);
				}
			}
		}
	}
}
