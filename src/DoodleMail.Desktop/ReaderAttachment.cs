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
		/// Enumerates saveable attachments in MIME traversal order.
		/// </summary>
		/// <remarks>
		/// Inline parts, non-root multipart/related resources, and the detached signature of a multipart/signed are excluded.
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
			var roots = new Dictionary<MultipartRelated, MimeEntity?> ();
			using var iter = new MimeIterator (message);

			while (iter.MoveNext ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var part = iter.Current;

				if (iter.Index == 1 && iter.Parent?.ContentType.IsMimeType ("multipart", "signed") == true) {
					iter.SkipChildren ();
					continue;
				}

				if (iter.Parent is MultipartRelated parent && part != roots[parent]) {
					// Related resources belong to the body, even if labeled "attachment".
					iter.SkipChildren ();
					continue;
				}

				if (part is MultipartRelated related)
					roots[related] = related.Root;

				if (string.Equals (part.ContentDisposition?.Disposition, ContentDisposition.Inline, StringComparison.OrdinalIgnoreCase)) {
					if (part is MessagePart)
						iter.SkipChildren ();

					continue;
				}

				string? name = part.ContentDisposition?.FileName ?? part.ContentType.Name;

				if (part.IsAttachment || part is MessagePart || (!string.IsNullOrEmpty (name) && iter.Parent is not MultipartRelated)) {
					var fallback = part is MessagePart ? "Attached message.eml" : "Attachment";

					result.Add (new ReaderAttachment (SafeName (Path.GetFileName (name ?? ""), fallback), part.ContentType.MimeType, iter.PathSpecifier));
					iter.SkipChildren ();
				}
			}

			return result;
		}

		/// <summary>
		/// Suggests an .eml filename from the entire subject, treating path separators as invalid characters.
		/// </summary>
		internal static string MessageFileName (string subject)
		{
			return ExportFileName (subject, "Message", ".eml");
		}

		/// <summary>
		/// Suggests a safe vCard filename, using the company when the list shows a placeholder or email address instead of a name.
		/// </summary>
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
		/// The destination is replaced only after a sibling temporary file has been written.
		/// </remarks>
		/// <param name="source">Stream containing the original full MIME message.</param>
		/// <param name="destination">Destination file path, including its directory.</param>
		/// <exception cref="InvalidDataException">
		/// The stored part path does not exist in the supplied message.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O failure occurs reading the message or writing or replacing the destination.
		/// </exception>
		public void Save (Stream source, string destination)
		{
			using var message = MimeMessage.Load (source, MimeContentStorage.Source);
			using var iter = new MimeIterator (message);

			if (!iter.MoveTo (PartPath))
				throw new InvalidDataException ("The attachment was not found in the cached message.");

			var temp = Path.Combine (Path.GetDirectoryName (destination)!, Path.GetRandomFileName ());

			using (var output = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
				try {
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
