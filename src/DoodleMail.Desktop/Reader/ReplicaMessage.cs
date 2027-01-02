// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MimeKit;
using MimeKit.IO;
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
		/// <summary>
		/// Opens the transfer-encoded bytes of a deferred attachment from a subsequently cached
		/// original. The caller owns both the original stream and the independent result.
		/// </summary>
		internal static Stream OpenAttachment (Stream original, string section, CancellationToken cancellationToken)
		{
			using var message = MimeMessage.Load (original, MimeContentStorage.Source, cancellationToken);
			using var iter = new MimeIterator (message);

			if (!iter.MoveTo (section))
				throw new InvalidDataException ("The attachment was not found in the cached message.");

			var stream = new MemoryBlockStream ();

			try {
				if (iter.Current is MimePart { Content: { } content })
					content.WriteTo (stream, cancellationToken);
				else if (iter.Current is MessagePart { Message: { } attached })
					attached.WriteTo (stream, cancellationToken);
				else
					throw new InvalidDataException ("The requested section is not an attachment.");

				stream.Position = 0;
				return stream;
			} catch {
				stream.Dispose ();
				throw;
			}
		}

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

		static IEnumerable<MimeEntity> DisplayParts (MimeMessage message, TextPart body, HtmlPreview.Scope? scope, CancellationToken cancellationToken)
		{
			var remaining = new Stack<MimeEntity> ();

			// Inline OpenPGP in the primary plain alternative takes precedence over HTML.
			if (InlineOpenPgp.PlainBody (message.Body, cancellationToken) is { } plain && plain != body)
				yield return plain;

			for (; body.IsHtml && scope != null; scope = scope.Outer) {
				var root = scope.Group.Root;

				foreach (var child in scope.Group) {
					if (child != root)
						remaining.Push (child);
				}
			}

			while (remaining.TryPop (out var entity)) {
				if (entity is Multipart multipart) {
					foreach (var child in multipart)
						remaining.Push (child);
				} else {
					yield return entity;
				}
			}

			// Publish the selected body last. An interrupted foreground download must
			// not turn into a text-only cache hit before its resources arrive.
			yield return body;
		}

		/// <summary>
		/// Renders the selected alternative and its available resources without opening attachments.
		/// </summary>
		/// <remarks>
		/// The section factory returns an owned, seekable stream of encoded octets for the selected
		/// occurrence. All streams are closed before returning. Protected or ambiguous bodies require
		/// the original instead of a projection.
		/// </remarks>
		/// <param name="summary">Stored envelope and IMAP body structure.</param>
		/// <param name="sections">Committed prefixes for the same logical message.</param>
		/// <param name="open">Opens only complete, occurrence-checked sections.</param>
		/// <param name="cancellationToken">Cancels traversal, opening or rendering.</param>
		/// <param name="missing">Sections needed for first render, empty for a cache hit or original-only fallback.</param>
		/// <returns>The sanitized document, or null if a download is needed.</returns>
		internal static MessageContent? Read (ImapReplicaSummary summary, IReadOnlyList<ImapMimeSection> sections,
			Func<string, Stream> open, CancellationToken cancellationToken, out ImapMimeSection[] missing)
		{
			using var message = new MimeMessage ();
			using var iter = new BodyPartIterator (summary.Body);
			var parents = new Stack<Multipart> ();
			var inventory = sections.ToDictionary (part => part.Section, StringComparer.Ordinal);
			var files = new Dictionary<string, ContentEncoding> (StringComparer.Ordinal);
			var leaves = new Dictionary<MimeEntity, (ImapMimeSection Part, ContentEncoding Encoding)> ();

			missing = [];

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

					if (MimeUtils.TryParse (part.ContentTransferEncoding, out ContentEncoding encoding)) {
						if (item.Kind == ImapSectionKind.Attachment)
							files.Add (section, encoding);
						else if (item.Kind is ImapSectionKind.BodyText or ImapSectionKind.RelatedResource)
							leaves.Add (entity, (item, encoding));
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

			if (HtmlPreview.SelectBody (message, cancellationToken) is not { } selected || !leaves.TryGetValue (selected.Part, out var body))
				return null;

			var needed = new List<ImapMimeSection> ();
			bool missingText = false;

			foreach (var entity in DisplayParts (message, selected.Part, selected.Related, cancellationToken)) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!leaves.TryGetValue (entity, out var leaf))
					return null;

				if (!leaf.Part.IsComplete) {
					missingText |= entity is TextPart;
					needed.Add (leaf.Part);
				} else if (body.Part.IsComplete && entity is MimePart part && (part is TextPart || part.ContentType.IsMimeType ("image", "*"))) {
					part.Content = new MimeContent (open (leaf.Part.Section), leaf.Encoding);
				}
			}

			if (missingText) {
				missing = needed.ToArray ();
				return null;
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
