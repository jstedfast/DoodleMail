// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MimeKit;
using MimeKit.Utils;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Identifies the files a reader can save separately, using only MIME structure and headers.
	/// </summary>
	/// <remarks>
	/// Attached messages and attached multiparts are single files. Names come from the message,
	/// never from the fallback filenames suggested when saving unnamed attachments.
	/// </remarks>
	public static class VisibleAttachments
	{
		enum Role { Body, Attachment, Resource, Ignore }

		static Role Classify (ContentType type, ContentDisposition? disposition, ContentType? parent, int index,
			bool resource, ref bool foundBody, out string? name)
		{
			name = string.IsNullOrWhiteSpace (disposition?.FileName) ? type.Name : disposition.FileName;
			name = string.IsNullOrWhiteSpace (name) ? null : name.Trim ();

			if (resource || parent?.IsMimeType ("multipart", "encrypted") == true ||
				(index == 1 && parent?.IsMimeType ("multipart", "signed") == true))
				return Role.Ignore;

			if (disposition?.IsAttachment == true || type.IsMimeType ("message", "rfc822") || type.IsMimeType ("message", "global"))
				return Role.Attachment;

			// The reader selects the first renderable body, but every alternative represents that body.
			if (!foundBody && (type.IsMimeType ("text", "plain") || type.IsMimeType ("text", "html"))) {
				foundBody = true;
				return Role.Body;
			}

			if (parent?.IsMimeType ("multipart", "alternative") == true || parent?.IsMimeType ("multipart", "related") == true)
				return Role.Body;

			if (name != null || (parent?.IsMimeType ("multipart", "mixed") == true &&
				!type.IsMimeType ("text", "*") && !type.IsMimeType ("multipart", "*") && !type.IsMimeType ("message", "*")))
				return Role.Attachment;

			return Role.Body;
		}

		/// <summary>
		/// Enumerates visible attachments and their original MimeIterator paths in message order.
		/// </summary>
		/// <remarks>
		/// The caller owns the message and any backing stream. No content is decoded.
		/// </remarks>
		/// <returns>The borrowed part, its declared filename or null, and its path within this message.</returns>
		public static IEnumerable<(MimeEntity Part, string? FileName, string Path)> Enumerate (MimeMessage message, CancellationToken cancellationToken)
		{
			return Walk (message, Role.Attachment, cancellationToken);
		}

		/// <summary>
		/// Enumerates searchable text outside attachment and embedded resource subtrees.
		/// The caller keeps the message and its backing stream open during enumeration.
		/// </summary>
		public static IEnumerable<TextPart> BodyText (MimeMessage message, CancellationToken cancellationToken)
		{
			return Walk (message, Role.Body, cancellationToken).Select (item => item.Part).OfType<TextPart> ();
		}

		static IEnumerable<(MimeEntity Part, string? FileName, string Path)> Walk (MimeMessage message, Role target, CancellationToken cancellationToken)
		{
			using var iter = new MimeIterator (message);
			Dictionary<Multipart, int>? roots = null;
			bool foundBody = false;

			while (iter.MoveNext ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var part = iter.Current;
				bool resource = iter.Parent is Multipart parent && roots != null && roots.TryGetValue (parent, out int root) && iter.Index != root;
				var role = Classify (part.ContentType, part.ContentDisposition, iter.Parent?.ContentType, iter.Index, resource, ref foundBody, out var name);

				if (role != Role.Body || part is MessagePart)
					iter.SkipChildren ();
				else if (part is Multipart related && part.ContentType.IsMimeType ("multipart", "related"))
					(roots ??= [])[related] = RelatedRoot (related.ContentType, related.Select (child => (child.ContentType, child.ContentId)));

				if (role == target)
					yield return (part, name, role == Role.Attachment ? iter.PathSpecifier : string.Empty);
			}
		}

		static int RelatedRoot (ContentType related, IEnumerable<(ContentType Type, string? ContentId)> children)
		{
			var start = related.Parameters["start"];
			var id = start == null ? null : MimeUtils.EnumerateReferences (start).FirstOrDefault () ?? start.Trim ('<', '>');
			var type = related.Parameters["type"];
			int index = 0;

			if (id == null && type == null)
				return 0;

			foreach (var child in children) {
				if (id != null ? child.ContentId?.Trim ('<', '>') == id : child.Type.MimeType.Equals (type, StringComparison.OrdinalIgnoreCase))
					return index;

				index++;
			}

			return 0;
		}

		/// <summary>
		/// Enumerates one declared filename per visible attachment in an IMAP BODYSTRUCTURE.
		/// </summary>
		/// <remarks>
		/// A null entry counts for attachment presence but cannot match a name or extension.
		/// Callers must distinguish missing structure from an empty result before negating a test.
		/// </remarks>
		public static IEnumerable<string?> Names (BodyPart body)
		{
			return Walk (body, default).Where (item => item.Role == Role.Attachment).Select (item => item.FileName);
		}

		/// <summary>
		/// Enumerates searchable text sections from IMAP structure without opening or fetching them.
		/// </summary>
		public static IEnumerable<BodyPartText> BodyText (BodyPart body, CancellationToken cancellationToken)
		{
			return Walk (body, cancellationToken).Where (item => item.Role == Role.Body).Select (item => item.Part).OfType<BodyPartText> ();
		}

		/// <summary>
		/// Counts eligible alternatives and identifies attachments and opaque body wrappers.
		/// An outer S/MIME envelope can itself have an attachment disposition.
		/// </summary>
		internal static (int Count, bool Opaque, bool Attached) BodyInventory (BodyPart body, CancellationToken cancellationToken)
		{
			int count = 0;
			bool opaque = false, attached = false;

			foreach (var (part, _, role) in Walk (body, cancellationToken)) {
				var type = part.ContentType;

				attached |= role == Role.Attachment;

				if (role == Role.Body && part is BodyPartText)
					count++;
				else if ((role == Role.Body || part == body) && (type.IsMimeType ("multipart", "encrypted") ||
					type.IsMimeType ("application", "pkcs7-mime") || type.IsMimeType ("application", "x-pkcs7-mime")))
					opaque = true;
			}

			return (count, opaque, attached);
		}

		static IEnumerable<(BodyPart Part, string? FileName, Role Role)> Walk (BodyPart body, CancellationToken cancellationToken)
		{
			using var iter = new BodyPartIterator (body);
			Dictionary<BodyPartMultipart, int>? roots = null;
			bool foundBody = false;

			while (iter.MoveNext ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var part = iter.Current;
				var disposition = part is BodyPartBasic basic ? basic.ContentDisposition : ((BodyPartMultipart) part).ContentDisposition;
				bool resource = iter.Parent is BodyPartMultipart parent && roots != null && roots.TryGetValue (parent, out int root) && iter.Index != root;
				var role = Classify (part.ContentType, disposition, iter.Parent?.ContentType, iter.Index, resource, ref foundBody, out var name);

				if (role != Role.Body || part is BodyPartMessage)
					iter.SkipChildren ();
				else if (part is BodyPartMultipart related && part.ContentType.IsMimeType ("multipart", "related"))
					(roots ??= [])[related] = RelatedRoot (related.ContentType, related.BodyParts.Select (child => (child.ContentType, (child as BodyPartBasic)?.ContentId)));

				yield return (part, name, resource ? Role.Resource : role);
			}
		}

		/// <summary>
		/// Enumerates downloadable BODY sections using the same attachment and related-root rules as the reader.
		/// </summary>
		/// <remarks>
		/// Multipart containers have no octet count. Their leaves inherit an excluded subtree's role.
		/// A message/rfc822 section includes its embedded message, whose root may reuse the same specifier.
		/// </remarks>
		internal static IEnumerable<(BodyPartBasic Part, ImapSectionKind Kind)> Sections (BodyPart body, CancellationToken cancellationToken)
		{
			foreach (var (part, _, role) in Walk (body, cancellationToken)) {
				var kind = role switch {
					Role.Attachment => ImapSectionKind.Attachment,
					Role.Resource => ImapSectionKind.RelatedResource,
					Role.Body when part is BodyPartText => ImapSectionKind.BodyText,
					_ => ImapSectionKind.Other
				};

				if (part is BodyPartBasic basic) {
					yield return (basic, kind);
				} else if (role != Role.Body) {
					using var iter = new BodyPartIterator (part);

					while (iter.MoveNext ()) {
						cancellationToken.ThrowIfCancellationRequested ();

						if (iter.Current is BodyPartBasic leaf) {
							iter.SkipChildren ();
							yield return (leaf, kind);
						}
					}
				}
			}
		}
	}
}
