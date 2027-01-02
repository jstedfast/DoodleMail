// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using DoodleMail.Storage;
using Ganss.Xss;
using MailKit;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Holds formatted message headers for the reader and its print view.
	/// </summary>
	/// <remarks>
	/// An IMAP envelope supplies display headers before the body is downloaded. These formatted strings are intended for presentation, not reconstruction of the original MIME headers.
	/// </remarks>
	/// <param name="Subject">Display subject, including any fallback for a missing header.</param>
	/// <param name="Addresses">Structured From, To and Cc address lists from the envelope or MIME message.</param>
	/// <param name="Date">Message date with its offset, or null if unavailable.</param>
	internal sealed record MessageHeaders (string Subject, HeaderAddresses Addresses, DateTimeOffset? Date)
	{
		/// <summary>
		/// Gets the formatted sender list for display and printing.
		/// </summary>
		/// <value>The From list formatted by MimeKit, or an empty string if no authors are listed.</value>
		internal string From { get; } = Addresses.From.ToString ();

		/// <summary>
		/// Gets the formatted primary recipient list for the message list and print header.
		/// </summary>
		/// <value>The To list formatted by MimeKit, or an empty string if no primary recipients are listed.</value>
		internal string To { get; } = Addresses.To.ToString ();

		/// <summary>
		/// Identifies the mailbox that supplied these headers; local mail has no provider photo context.
		/// </summary>
		/// <value>The provider account identifier, or null when no account is associated with the headers.</value>
		internal Guid? AccountId { get; init; }

		/// <summary>
		/// Identifies the original message for per-message sender authentication.
		/// </summary>
		/// <value>The IMAP cache key or archive-wide local ID, or null without a backing message.</value>
		internal Guid? MessageKey { get; init; }

		/// <summary>
		/// Gets the receiving provider and a cache-only source for checking the original signed bytes.
		/// </summary>
		/// <remarks>
		/// A null provider identifies local mail. Open the stream on a worker thread and dispose it after verification.
		/// </remarks>
		internal (MailHost? Provider, Func<Stream> Open)? AuthenticationSource { get; init; }

		/// <summary>
		/// Gets the queued check for a newly downloaded display subtree. It supplies an owned
		/// original stream, or null only after checking the full headers for DKIM and ARC.
		/// </summary>
		internal (MailHost? Provider, Func<CancellationToken, Task<Stream?>> Open)? DeferredAuthentication { get; init; }

		/// <summary>
		/// Gets whether the original message has DKIM or ARC fields worth reopening it to check.
		/// </summary>
		internal bool HasAuthenticationHeaders { get; init; }

		/// <summary>
		/// Gets whether only an envelope and individual MIME sections were available.
		/// Missing signature or authentication fields then have no evidentiary value.
		/// </summary>
		internal bool IsBodyOnly { get; init; }

		/// <summary>
		/// Gets the mailing list actions supplied by the original message.
		/// </summary>
		/// <value>Unverified commands, or null for an envelope or a message without usable links.</value>
		internal ListUnsubscribe? Unsubscribe { get; init; }

		/// <summary>
		/// Gets the sender label used for a mailbox badge.
		/// </summary>
		/// <remarks>
		/// Envelope conversion derives this from the first From mailbox, rather than using the entire formatted address list.
		/// </remarks>
		/// <value>The badge name, or null if no name was derived.</value>
		internal string? SenderName { get; private init; }

		/// <summary>
		/// Gets the first From mailbox's address for sender badge coloring.
		/// </summary>
		/// <remarks>
		/// The address remains independent of the sender's display name.
		/// </remarks>
		/// <value>The bare mailbox address, or null if no sender mailbox was extracted.</value>
		internal string? SenderAddress { get; private init; }

		/// <summary>
		/// Formats display headers from an IMAP envelope without downloading MIME content.
		/// </summary>
		/// <remarks>
		/// Formats MailKit address lists for presentation; these strings are not the original header bytes.
		/// </remarks>
		/// <param name="envelope">Envelope returned with the summary, or null if not available.</param>
		/// <returns>Headers with a fallback subject and empty strings for unavailable address lists.</returns>
		public static MessageHeaders FromEnvelope (Envelope? envelope)
		{
			var from = envelope?.From;
			var mailbox = from is { Count: > 0 } ? from[0] as MailboxAddress ?? from.Mailboxes.FirstOrDefault () : null;

			return new MessageHeaders (envelope?.Subject ?? "(no subject)",
				new HeaderAddresses (from ?? [], envelope?.To ?? [], envelope?.Cc ?? []), envelope?.Date) {
				SenderName = mailbox == null ? null : SenderBadge.NameOf (mailbox),
				SenderAddress = mailbox?.Address
			};
		}

		/// <summary>
		/// Gets the nonempty header details in display order.
		/// </summary>
		/// <remarks>
		/// Dates are converted to local time for display. Omitted headers produce no empty detail rows.
		/// </remarks>
		/// <value>Each label and printable value, with its structured address list when applicable.</value>
		public IEnumerable<(string Label, string Value, InternetAddressList? Mailboxes)> Details {
			get {
				if (Addresses.From.Count > 0)
					yield return ("From", From, Addresses.From);

				if (Addresses.To.Count > 0)
					yield return ("To", To, Addresses.To);

				if (Addresses.Cc.Count > 0)
					yield return ("Cc", Addresses.Cc.ToString (), Addresses.Cc);

				if (Date is { } date)
					yield return ("Date", date.ToLocalTime ().ToString ("f"), null);
			}
		}
	}

	/// <summary>
	/// Contains the rendered message and the resources referenced by its reader document.
	/// </summary>
	/// <remarks>
	/// The reader keeps embedded images separate from external URLs so displaying a MIME body does not implicitly authorize network requests.
	/// </remarks>
	/// <param name="Headers">Formatted message headers.</param>
	/// <param name="Html">Reader HTML with print headers and opaque image keys.</param>
	/// <param name="Images">Decoded embedded images indexed by their keys in the document.</param>
	/// <param name="RemoteImages">Eligible remote image addresses indexed by document key, not fetched during rendering.</param>
	/// <param name="Attachments">Descriptions of parts that may be saved from the original message.</param>
	internal sealed record MessageContent (MessageHeaders Headers, string Html, IReadOnlyDictionary<string, ReaderImage> Images, IReadOnlyDictionary<string, Uri> RemoteImages, IReadOnlyList<ReaderAttachment> Attachments)
	{
		/// <summary>
		/// Gets whether the foreground reader just fetched a display subtree and can
		/// check the original headers after presentation. Cache hits never request IMAP.
		/// </summary>
		internal bool NeedsOriginalHeaders { get; init; }

		/// <summary>
		/// Gets the sanitized body fragment without the reader's print-only headers or fallback notice.
		/// </summary>
		/// <value>A slice of the prepared document, empty for missing or encrypted bodies, even after unlocking.</value>
		internal ReadOnlyMemory<char> BodyMarkup { get; private init; }

		/// <summary>
		/// Gets whether the displayed MIME body is plain text and can use the reader's colors.
		/// </summary>
		/// <value>True for a rendered plain-text part or inspected inline OpenPGP text.</value>
		internal bool IsPlainText { get; private init; }

		/// <summary>
		/// Gets the eligible incoming read-receipt request, if present in the full message.
		/// </summary>
		/// <value>The request awaiting a policy decision, or null if none was recognized.</value>
		internal ReadReceiptRequest? Receipt { get; init; }

		/// <summary>
		/// Gets each signature's local findings, including any unchecked embedded signature after decryption.
		/// </summary>
		/// <value>Findings in display order. An empty list on a locked message does not mean it is unsigned.</value>
		internal IReadOnlyList<ReaderSignature> Signatures { get; private init; } = [];

		/// <summary>
		/// Gets whether the reader must request an explicit unlock before rendering the body.
		/// </summary>
		/// <value>True when only the headers and receipt request are available pending decryption.</value>
		internal bool IsLocked { get; private init; }

		/// <summary>
		/// Gets whether OpenPGP encryption covers only inline text. Attachments still belong to the original message.
		/// </summary>
		/// <value>True for an inline encrypted block, both before and after unlocking it.</value>
		internal bool InlineEncryption { get; private init; }

		/// <summary>
		/// Parses a MIME message and prepares a standalone reader document and attachment list.
		/// </summary>
		/// <remarks>
		/// MimeKit's source-backed parsing avoids eagerly copying every attachment. The reader
		/// decodes referenced inline images but records attachment part paths so saving can reopen the source later.
		/// The caller owns the stream and can close it once preparation finishes.
		/// </remarks>
		/// <param name="source">Readable, seekable stream positioned at the start of the full MIME message.</param>
		/// <param name="cancellationToken">Cancellation token for parsing, traversal, and resource decoding.</param>
		/// <param name="progress">Optional receiver for parsing and preparation updates.</param>
		/// <param name="delivery">Known receiving account and stable delivery time of an incoming message, otherwise null.</param>
		/// <returns>The display headers, prepared HTML, image mappings, and attachment descriptors.</returns>
		/// <exception cref="ArgumentException">
		/// The stream does not support seeking for source-backed MIME content.
		/// </exception>
		/// <exception cref="IOException">
		/// The message or one of its referenced parts could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Message preparation was canceled.
		/// </exception>
		/// <exception cref="FormatException">
		/// The stream could not be parsed as a MIME message.
		/// </exception>
		public static MessageContent Read (Stream source, CancellationToken cancellationToken, MessageReadProgress? progress = null,
			(Guid AccountId, DateTimeOffset Received)? delivery = null)
		{
			progress?.Update ("Parsing cached message");

			using var measured = progress != null && source.CanSeek ? new MessageReadProgress.ParseStream (source, source.Length, progress) : null;
			MimeMessage parsed;

			using (ActionTiming.Measure ("mime.parse"))
				parsed = MimeMessage.Load (measured ?? source, MimeContentStorage.Source, cancellationToken);

			using var message = parsed;

			if (measured != null)
				measured.Parsing = false;

			progress?.Update ("Preparing message");

			var content = Prepare (message, IncomingAutocrypt.Keys, cancellationToken, retainBodyMarkup: true);

			if (delivery is { } incoming) {
				using var phase = ActionTiming.Measure ("reader.autocrypt");
				IncomingAutocrypt.Observe (incoming.AccountId, message, incoming.Received);
			}

			return content;
		}

		/// <summary>
		/// Prepares decrypted inline text or a MIME tree in memory. Only encrypted MIME attachments require a separate snapshot.
		/// </summary>
		/// <remarks>
		/// The caller retains ownership of the message and the decryption context. For encrypted MIME
		/// the original body is restored even if rendering or serialization fails. Keep any returned
		/// cleartext snapshot only as long as the reader needs it to extract attachments.
		/// </remarks>
		/// <param name="message">The original encrypted message, available for exclusive use during preparation.</param>
		/// <param name="context">Offline context providing the personal key and its passphrase.</param>
		/// <param name="keys">Local keys used when checking signatures in the decrypted content.</param>
		/// <param name="cancellationToken">Cancels decryption, rendering or attachment snapshot creation.</param>
		/// <returns>The unlocked content and a serialized decrypted message, or null for the snapshot when none is needed.</returns>
		/// <exception cref="FormatException">
		/// The message does not contain a valid OpenPGP envelope.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The encryption protocol is unsupported or the decrypted message contains another encrypted body.
		/// </exception>
		/// <exception cref="PrivateKeyNotFoundException">
		/// The context has no private key matching an encryption recipient.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// The supplied passphrase could not unlock the private key.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Decryption or preparation was canceled.
		/// </exception>
		internal static (MessageContent Content, byte[]? AttachmentMessage) Unlock (MimeMessage message, OfflineOpenPgpContext context, OpenPgpKeyStore keys, CancellationToken cancellationToken)
		{
			if (message.Body is not MultipartEncrypted { Count: 2 } encrypted) {
				using var inline = InlineOpenPgp.Find (message, cancellationToken);

				if (inline?.IsEncrypted != true)
					throw new FormatException ("Invalid OpenPGP envelope.");

				var text = inline.Decrypt (context, cancellationToken);
				return (Prepare (message, keys, cancellationToken, unlocked: text), null);
			}

			using var clear = encrypted.Decrypt (context, out var signatures, cancellationToken);

			if (clear is MultipartEncrypted)
				throw new NotSupportedException ("Nested encrypted messages are not supported.");

			try {
				message.Body = clear;

				var content = Prepare (message, keys, cancellationToken, hasEmbeddedSignature: signatures is { Count: > 0 });

				if (content.IsLocked)
					throw new NotSupportedException ("Nested encrypted messages are not supported.");

				if (content.Attachments.Count == 0)
					return (content, null);

				using var bytes = new MemoryStream ();

				message.WriteTo (bytes, cancellationToken);

				return (content, bytes.ToArray ());
			} finally {
				message.Body = encrypted;
			}
		}

		static MessageContent Prepare (MimeMessage message, OpenPgpKeyStore keys, CancellationToken cancellationToken,
			bool retainBodyMarkup = false, bool hasEmbeddedSignature = false, InlinePgpText? unlocked = null)
		{
			var headers = new MessageHeaders (message.Subject ?? "(no subject)", new HeaderAddresses (message.From, message.To, message.Cc),
				message.Date == DateTimeOffset.MinValue ? null : message.Date) {
				HasAuthenticationHeaders = MessageAuthentication.HasSignatures (message.Headers),
				Unsubscribe = ListUnsubscribe.FromHeaders (message.Headers)
			};
			using var inline = unlocked == null ? InlineOpenPgp.Find (message, cancellationToken) : null;

			if (inline?.IsEncrypted == true || message.Body is MultipartEncrypted encrypted && encrypted.ContentType.Parameters["protocol"]?.Trim () is { } protocol &&
				(protocol.Equals ("application/pgp-encrypted", StringComparison.OrdinalIgnoreCase) || protocol.Equals ("application/x-pgp-encrypted", StringComparison.OrdinalIgnoreCase)))
				return new MessageContent (headers, "", new Dictionary<string, ReaderImage> (), new Dictionary<string, Uri> (), []) {
					IsLocked = true, InlineEncryption = inline != null, Receipt = ReadReceiptRequest.FromMessage (message)
				};

			var preview = new HtmlPreview (cancellationToken, Preferences.User.Typography);
			IReadOnlyList<ReaderSignature> signatures;
			InlinePgpText? text;
			bool plainText;
			string? html;

			using (ActionTiming.Measure ("reader.signature")) {
				text = unlocked ?? inline?.ReadSigned (message, keys, cancellationToken);
				signatures = text?.Signatures ?? IncomingOpenPgpSignature.Check (message, keys, cancellationToken);
			}

			using (ActionTiming.Measure ("reader.render-body")) {
				plainText = text != null;
				html = text != null ? preview.RenderInline (text) : preview.Render (message, out plainText);
			}

			if (hasEmbeddedSignature)
				signatures = [..signatures, new ReaderSignature (SignatureMark.Warning, "Embedded OpenPGP signature not verified.")];

			return CreateDocument (message, headers, preview, html, plainText, signatures, retainBodyMarkup, cancellationToken) with {
				Receipt = ReadReceiptRequest.FromMessage (message),
				InlineEncryption = unlocked != null
			};
		}

		/// <summary>
		/// Renders a caller-owned display tree without interpreting its synthetic message headers.
		/// </summary>
		/// <returns>Sanitized content, or null for inline OpenPGP or an unsupported body.</returns>
		internal static MessageContent? PrepareBody (MimeMessage message, MessageHeaders headers, CancellationToken cancellationToken)
		{
			using var inline = InlineOpenPgp.Find (message, cancellationToken);

			if (inline != null)
				return null;

			var preview = new HtmlPreview (cancellationToken, Preferences.User.Typography);
			var html = preview.Render (message, out bool plainText);

			return html == null ? null : CreateDocument (message, headers, preview, html, plainText, [], true, cancellationToken);
		}

		static MessageContent CreateDocument (MimeMessage message, MessageHeaders headers, HtmlPreview preview, string? html, bool plainText,
			IReadOnlyList<ReaderSignature> signatures, bool retainBodyMarkup, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var printHeaders = "<h1>" + WebUtility.HtmlEncode (headers.Subject) + "</h1>" +
				string.Concat (headers.Details.Select (p => $"<div><b>{p.Label}:</b> {WebUtility.HtmlEncode (p.Value)}</div>"));

			foreach (var signature in signatures)
				printHeaders += "<div><b>OpenPGP:</b> " + WebUtility.HtmlEncode (signature.Summary) + "</div>";

			List<ReaderAttachment> attachments;

			using (ActionTiming.Measure ("reader.attachments"))
				attachments = ReaderAttachment.List (message, cancellationToken);

			var document = ReaderDocument.Body (html ?? "(No displayable message body.)", plainText, printHeaders);

			// ReaderDocument appends the fragment verbatim. Keep a view rather than a second copy.
			return new MessageContent (headers, document, preview.Images, preview.RemoteImages, attachments) {
				BodyMarkup = retainBodyMarkup && html != null ? document.AsMemory (document.Length - html.Length) : default,
				Signatures = signatures,
				IsPlainText = plainText
			};
		}
	}

	/// <summary>
	/// Selects a displayable MIME body and prepares HTML and image mappings for the reader.
	/// </summary>
	/// <remarks>
	/// For multipart/alternative the last supported child wins. For multipart/related only the root is a body candidate; siblings can supply inline resources.
	/// </remarks>
	internal sealed class HtmlPreview
	{
		static readonly HtmlSanitizer sanitizer = CreateSanitizer ();
		readonly CancellationToken stop;
		readonly MailTypography typography;

		/// <summary>
		/// Creates a renderer for a message and its embedded resources.
		/// </summary>
		/// <remarks>
		/// Use a fresh renderer per message: its image dictionaries accumulate the resources referenced by the resulting document.
		/// </remarks>
		/// <param name="cancellationToken">Cancellation token checked during traversal and image decoding.</param>
		/// <param name="typography">Preferred reader fonts and overrides for authored HTML.</param>
		public HtmlPreview (CancellationToken cancellationToken, MailTypography typography)
		{
			this.stop = cancellationToken;
			this.typography = typography;
		}

		/// <summary>
		/// Gets the embedded images prepared while rendering the body.
		/// </summary>
		/// <remarks>
		/// Keys correspond to image references substituted into the HTML, rather than arbitrary MIME attachment names.
		/// </remarks>
		/// <value>Decoded inline images indexed by reader document key.</value>
		internal Dictionary<string, ReaderImage> Images { get; } = new Dictionary<string, ReaderImage> ();
		/// <summary>
		/// Gets the external image locations referenced by the rendered body.
		/// </summary>
		/// <remarks>
		/// Rendering records eligible addresses without contacting them. Fetching a remote image is a separate reader operation.
		/// </remarks>
		/// <value>Eligible addresses indexed by reader document key.</value>
		internal Dictionary<string, Uri> RemoteImages { get; } = new Dictionary<string, Uri> ();

		/// <summary>
		/// Identifies the multipart/related context of a candidate message body.
		/// </summary>
		/// <remarks>
		/// Content-ID and location references are resolved against the enclosing related parts, so an unrelated image elsewhere in the message is not the first lookup target.
		/// </remarks>
		internal sealed class Scope
		{
			/// <summary>
			/// The related multipart whose content IDs and locations are searched first.
			/// </summary>
			public readonly MultipartRelated Group;
			/// <summary>
			/// The enclosing resource scope, or null at the outermost level.
			/// </summary>
			public readonly Scope? Outer;

			/// <summary>
			/// Nests a related MIME resource group inside its enclosing lookup scope.
			/// </summary>
			/// <remarks>
			/// References in the related root are looked up in this group before searching enclosing groups.
			/// </remarks>
			/// <param name="group">Multipart supplying resources for its root.</param>
			/// <param name="outer">Fallback scope for resources absent from this group.</param>
			public Scope (MultipartRelated group, Scope? outer)
			{
				Group = group;
				Outer = outer;
			}
		}

		/// <summary>
		/// Tracks body candidates during traversal of a MIME container.
		/// </summary>
		/// <remarks>
		/// In multipart/alternative the order expresses the sender's preference. A later supported representation can supersede an earlier one without selecting an attachment as the body.
		/// </remarks>
		sealed class Frame
		{
			/// <summary>
			/// Whether later supported alternatives supersede earlier candidates.
			/// </summary>
			public readonly bool PreferLast;
			/// <summary>
			/// The related multipart's root entity, or null if unavailable or not applicable.
			/// </summary>
			public readonly MimeEntity? Root;
			/// <summary>
			/// Whether traversal must restrict body selection to the related root.
			/// </summary>
			public readonly bool IsRelated;
			/// <summary>
			/// The resource scope inherited by body candidates in this multipart.
			/// </summary>
			public readonly Scope? Related;
			/// <summary>
			/// The selected text part and its lookup scope, or null until a usable body is found.
			/// </summary>
			public (TextPart Part, Scope? Related)? Candidate;

			/// <summary>
			/// Establishes body selection rules for a multipart during depth-first traversal.
			/// </summary>
			/// <remarks>
			/// A related container introduces a resource scope but only its root competes for the body; an alternative container prefers the last supported child.
			/// </remarks>
			/// <param name="container">Multipart being entered by the MIME iterator.</param>
			/// <param name="outer">Related resource scope inherited from its parent.</param>
			public Frame (Multipart container, Scope? outer)
			{
				PreferLast = container is MultipartAlternative;
				Root = (container as MultipartRelated)?.Root;
				IsRelated = container is MultipartRelated;
				Related = container is MultipartRelated group ? new Scope (group, outer) : outer;
			}
		}

		/// <summary>
		/// Selects a supported MIME body and produces HTML for the message reader.
		/// </summary>
		/// <remarks>
		/// Skips attachments and attached messages when selecting body text. HTML is sanitized and its eligible image references are mapped to reader resources.
		/// </remarks>
		/// <param name="message">Parsed MIME message to traverse.</param>
		/// <param name="plainText">True if the selected representation is plain text rather than authored HTML.</param>
		/// <returns>Rendered HTML, or null if no supported plain-text or HTML body was found.</returns>
		/// <exception cref="OperationCanceledException">
		/// Rendering was canceled through the renderer's token.
		/// </exception>
		internal string? Render (MimeMessage message, out bool plainText)
		{
			var selected = SelectBody (message, stop);

			plainText = selected?.Part.IsPlain == true;

			if (selected is not { } body)
				return null;

			var css = typography.ReaderCss (body.Part.IsHtml);
			var html = body.Part.IsHtml ? SanitizeHtml (body.Part.Text, body.Related, css) : PlainHtml (body.Part);

			return WithTypography (html, css);
		}

		/// <summary>
		/// Selects the display part and its enclosing related groups from metadata alone.
		/// The caller owns the MIME tree and need not have supplied any content streams yet.
		/// </summary>
		internal static (TextPart Part, Scope? Related)? SelectBody (MimeMessage message, CancellationToken cancellationToken)
		{
			(TextPart Part, Scope? Related)? selected = null;
			using var iter = new MimeIterator (message);
			var frames = new Stack<Frame> ();

			while (iter.MoveNext ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				while (frames.Count > iter.Depth)
					FinishFrame (frames, ref selected);

				var part = iter.Current;
				frames.TryPeek (out var parent);

				if (part.IsAttachment || part is MessagePart ||
					(parent != null && ((parent.IsRelated && part != parent.Root) || (!parent.PreferLast && parent.Candidate != null)))) {
					iter.SkipChildren ();
				} else if (part is Multipart multipart) {
					frames.Push (new Frame (multipart, parent?.Related));
				} else if (part is TextPart text && (text.IsHtml || text.IsPlain)) {
					if (parent == null)
						selected = (text, null);
					else
						parent.Candidate = (text, parent.Related);
				}
			}

			while (frames.Count > 0)
				FinishFrame (frames, ref selected);

			return selected;
		}

		/// <summary>
		/// Renders only the inspected plain-text representation, keeping text outside the block visually separate.
		/// The alternative HTML and its resources are never used for protected text.
		/// </summary>
		/// <param name="text">Inspected OpenPGP text and any unprotected text preceding or following it.</param>
		/// <returns>An HTML fragment with plain-text typography and labels separating any outside text.</returns>
		internal string RenderInline (InlinePgpText text)
		{
			var converter = new TextToHtml { OutputHtmlFragment = true };
			var html = converter.Convert (text.Text);

			if (!string.IsNullOrWhiteSpace (text.Before))
				html = "<strong>Outside OpenPGP block</strong>" + converter.Convert (text.Before) + "<hr><strong>OpenPGP text</strong>" + html;
			if (!string.IsNullOrWhiteSpace (text.After))
				html += "<hr><strong>Outside OpenPGP block</strong>" + converter.Convert (text.After);

			return WithTypography (html, typography.ReaderCss (false));
		}

		static string WithTypography (string html, string css)
		{
			if (css.Length == 0)
				return html;

			return "<style>.mail-body,.mail-body *{" + css + "}</style><article class=\"mail-body\">" + html + "</article>";
		}

		static void FinishFrame (Stack<Frame> frames, ref (TextPart Part, Scope? Related)? selected)
		{
			// In forward order alternatives retain the last supported child; mixed
			// containers stop considering siblings after their first usable child.
			var candidate = frames.Pop ().Candidate;

			if (candidate == null)
				return;

			if (frames.TryPeek (out var parent))
				parent.Candidate = candidate;
			else
				selected = candidate;
		}

		static MimePart? FindImage (string src, Scope? related)
		{
			if (!Uri.TryCreate (src, UriKind.RelativeOrAbsolute, out var uri))
				return null;

			for (var scope = related; scope != null; scope = scope.Outer) {
				var group = scope.Group;
				int index = group.IndexOf (uri);

				if (index < 0)
					continue;

				if (group[index] is MimePart part && part.ContentType.MimeType.ToLowerInvariant () is
					("image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif"))
					return part;

				break;
			}

			return null;
		}

		static HtmlSanitizer CreateSanitizer ()
		{
			var result = new HtmlSanitizer ();

			result.AllowedTags.Clear ();
			result.AllowedTags.UnionWith ("a abbr address article aside b big blockquote br caption center cite code col colgroup dd del dfn div dl dt em figcaption figure font footer h1 h2 h3 h4 h5 h6 header hr i ins kbd li main mark nav ol p pre q s samp section small span strike strong sub sup table tbody td tfoot th thead time tr tt u ul var wbr".Split (' '));
			result.AllowedAttributes.Clear ();
			result.AllowedAttributes.UnionWith ("align bgcolor border cellpadding cellspacing color colspan dir face height lang rowspan size start style valign width".Split (' '));
			result.AllowedTags.Add ("img");
			result.AllowedAttributes.UnionWith (["src", "alt", "href"]);
			result.AllowedSchemes.Add ("cid");
			result.AllowedSchemes.Add ("mailto");

			return result;
		}

		string SanitizeHtml (string html, Scope? related, string css)
		{
			AngleSharp.Html.Dom.IHtmlDocument sanitized;

			using (ActionTiming.Measure ("reader.sanitize-html"))
				sanitized = sanitizer.SanitizeDom (html);

			using var dom = sanitized;
			var names = new Dictionary<MimePart, string> ();
			var remoteNames = new Dictionary<Uri, string> ();

			// An inline !important declaration takes precedence over the reader stylesheet.
			if (css.Length != 0) {
				foreach (var element in dom.QuerySelectorAll ("[style]")) {
					stop.ThrowIfCancellationRequested ();

					var style = element.GetAttribute ("style")!;

					if (style.Contains ('!'))
						element.SetAttribute ("style", style + ";" + css);
				}
			}

			foreach (var element in dom.QuerySelectorAll ("img[src]")) {
				stop.ThrowIfCancellationRequested ();

				string src = element.GetAttribute ("src")!;
				var part = FindImage (src, related);

				if (part == null) {
					if (Uri.TryCreate (src, UriKind.Absolute, out var uri) && RemoteImageDownload.IsEligible (uri)) {
						if (!remoteNames.TryGetValue (uri, out var key) && remoteNames.Count < 64) {
							key = Guid.NewGuid ().ToString ("N");
							remoteNames.Add (uri, key);
							RemoteImages.Add (key, uri);
						}

						if (key != null) {
							element.SetAttribute ("src", key);
							continue;
						}
					}

					element.RemoveAttribute ("src");
					continue;
				}

				// An unavailable embedded image must never become a remote download.
				if (part.Content == null) {
					element.RemoveAttribute ("src");
					continue;
				}

				if (!names.TryGetValue (part, out var path)) {
					using var stream = new MemoryStream ();

					path = Guid.NewGuid ().ToString ("N");
					part.Content.DecodeTo (stream, stop);
					Images.Add (path, new ReaderImage (part.ContentType.MimeType.ToLowerInvariant (), stream.ToArray ()));
					names.Add (part, path);
				}

				element.SetAttribute ("src", path);
			}

			return dom.Body!.InnerHtml;
		}

		static string PlainHtml (TextPart part)
		{
			TextConverter converter = part.IsFlowed ? new FlowedToHtml {
				OutputHtmlFragment = true,
				DeleteSpace = string.Equals (part.ContentType.Parameters["delsp"], "yes", StringComparison.OrdinalIgnoreCase)
			} : new TextToHtml { OutputHtmlFragment = true };

			return converter.Convert (part.Text);
		}
	}
}
