// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MimeKit;
using MimeKit.Utils;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Projects an IMAP body structure into a display-only tree for the existing MIME renderer.
	/// </summary>
	/// <remarks>
	/// Preserve sibling positions even for deferred files and unavailable related images.
	/// Never serialize this tree, verify it as an original, or use it for replies or receipts.
	/// </remarks>
	internal static class ReplicaMessage
	{
		static Multipart? CreateContainer (BodyPartMultipart container)
		{
			var type = container.ContentType;

			if (container.BodyParts.Count == 0)
				return null;

			// BODYSTRUCTURE has no Content-ID field for multipart children. An unresolved
			// explicit root must not silently turn the first resource into the body.
			if (type.IsMimeType ("multipart", "related") && type.Parameters["start"] is { } start) {
				var id = MimeUtils.EnumerateReferences (start).FirstOrDefault () ?? start.Trim ('<', '>');

				if (id.Length == 0 || container.BodyParts.OfType<BodyPartBasic> ().Count (p => p.ContentId?.Trim ('<', '>') == id) != 1)
					return null;
			}

			return type.MediaSubtype.ToLowerInvariant () switch {
				"mixed" => new Multipart ("mixed"),
				"related" => new MultipartRelated (),
				"alternative" => new MultipartAlternative (),
				_ => null
			};
		}

		/// <summary>
		/// Renders complete body alternatives and available embedded resources without opening attachments.
		/// </summary>
		/// <remarks>
		/// The section factory returns an owned, seekable stream of encoded octets for the selected
		/// occurrence. All streams are closed before returning. Protected or ambiguous bodies require
		/// the original instead of a projection.
		/// </remarks>
		/// <returns>The sanitized reader document, or null when the original is required.</returns>
		internal static MessageContent? Read (ImapReplicaSummary summary, IReadOnlyList<ImapMimeSection> sections,
			Func<string, Stream> open, CancellationToken cancellationToken)
		{
			using var message = new MimeMessage ();
			using var iter = new BodyPartIterator (summary.Body);
			var parents = new Stack<Multipart> ();
			var inventory = sections.ToDictionary (part => part.Section, StringComparer.Ordinal);
			var files = new Dictionary<string, ContentEncoding> (StringComparer.Ordinal);

			while (iter.MoveNext ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				while (parents.Count > iter.Depth)
					parents.Pop ();

				var type = iter.Current.ContentType;
				MimeEntity entity;

				if (iter.Current is BodyPartMultipart container) {
					if (CreateContainer (container) is not { } multipart)
						return null;

					multipart.ContentDisposition = container.ContentDisposition;
					multipart.ContentLocation = container.ContentLocation;
					entity = multipart;
				} else if (iter.Current is BodyPartBasic part) {
					var section = part.PartSpecifier.Length == 0 ? "1" : part.PartSpecifier;

					if (!inventory.TryGetValue (section, out var item) || item.Expected != part.Octets ||
						type.IsMimeType ("application", "pkcs7-mime") || type.IsMimeType ("application", "x-pkcs7-mime"))
						return null;

					iter.SkipChildren ();
					entity = part switch {
						BodyPartMessage => new MessagePart (type.MediaSubtype),
						BodyPartText when item.Kind == ImapSectionKind.BodyText => new TextPart (type.MediaSubtype),
						_ => new MimePart (type.MediaType, type.MediaSubtype)
					};

					entity.ContentDisposition = part.ContentDisposition;
					entity.ContentLocation = part.ContentLocation;

					if (!string.IsNullOrEmpty (part.ContentId))
						entity.Headers[HeaderId.ContentId] = "<" + part.ContentId.Trim ('<', '>') + ">";

					if (item.Kind == ImapSectionKind.Attachment) {
						if (MimeUtils.TryParse (part.ContentTransferEncoding, out ContentEncoding encoding))
							files.Add (section, encoding);
					} else if (item.Kind == ImapSectionKind.BodyText ||
						item is { Kind: ImapSectionKind.RelatedResource, IsComplete: true } && type.IsMimeType ("image", "*")) {
						if (!item.IsComplete || entity is not MimePart leaf || !MimeUtils.TryParse (part.ContentTransferEncoding, out ContentEncoding encoding))
							return null;

						leaf.Content = new MimeContent (open (section), encoding);
					}
				} else {
					return null;
				}

				if (parents.TryPeek (out var parent))
					parent.Add (entity);
				else
					message.Body = entity;

				foreach (var parameter in type.Parameters)
					entity.ContentType.Parameters[parameter.Name] = parameter.Value;

				if (entity is Multipart group)
					parents.Push (group);
			}

			var headers = MessageHeaders.FromEnvelope (summary.Envelope) with {
				IsBodyOnly = true,
				Unsubscribe = ListUnsubscribe.FromHeaders (summary.Headers)
			};
			var content = MessageContent.PrepareBody (message, headers, cancellationToken);

			if (content == null)
				return null;

			return content with {
				Attachments = content.Attachments.Select (file => files.TryGetValue (file.PartPath, out var encoding)
					? file with { SectionEncoding = encoding } : file).ToArray ()
			};
		}
	}
}
