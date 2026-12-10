// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Resolves the account folder required for sending or saving a draft.
	/// </summary>
	/// <remarks>
	/// An unassigned IMAP role is an error, not permission to silently file locally. Accounts without server folders use the local archive instead.
	/// </remarks>
	internal static class FilingFolder
	{
		/// <summary>
		/// Gets the remote destination required for this filing operation.
		/// </summary>
		/// <remarks>
		/// Check the mapping before queuing mail. A missing IMAP destination is different from a POP3 account, which deliberately files locally.
		/// </remarks>
		/// <param name="account">The selected profile, or null for an accountless draft.</param>
		/// <param name="draft">True for Drafts; false for Sent.</param>
		/// <returns>The configured full mailbox name, or null for local filing.</returns>
		/// <exception cref="FormatException">
		/// The selected IMAP account has no mapping for the required role.
		/// </exception>
		internal static string? For (MailAccount? account, bool draft)
		{
			if (account == null || account.Provider == MailHost.Pop3)
				return null;

			var name = draft ? account.Drafts : account.Sent;

			if (string.IsNullOrWhiteSpace (name))
				throw new FormatException ($"Choose a remote {(draft ? "Drafts" : "Sent")} folder for {account.Label} in Account settings → Review filing folders.");

			return name;
		}
	}

	/// <summary>
	/// Resolves a calendar selection and local clock time to a scheduled send instant.
	/// </summary>
	/// <remarks>
	/// Rejecting skipped and repeated times at daylight-saving transitions avoids sending at an instant the user did not unambiguously select.
	/// </remarks>
	internal static class ComposerSchedule
	{
		/// <summary>
		/// Converts the selected local minute into a future send instant.
		/// </summary>
		/// <remarks>
		/// The calendar date carries no UTC offset. Resolve it in the supplied zone rather than using today's offset,
		/// which may differ from the offset on the scheduled day.
		/// </remarks>
		/// <param name="date">Selected calendar day.</param>
		/// <param name="time">Selected local clock time.</param>
		/// <param name="zone">Time zone in which to interpret the selection.</param>
		/// <param name="now">Current instant for the future-time check.</param>
		/// <returns>The scheduled instant with the selected day's offset.</returns>
		/// <exception cref="FormatException">
		/// The selection is incomplete, ambiguous, nonexistent or not in the future.
		/// </exception>
		internal static DateTimeOffset Resolve (DateTime? date, TimeOnly? time, TimeZoneInfo zone, DateTimeOffset now)
		{
			if (!date.HasValue)
				throw new FormatException ("Select a date on the calendar.");

			if (!time.HasValue)
				throw new FormatException ("Select a time.");

			DateTime local = DateOnly.FromDateTime (date.Value).ToDateTime (time.Value, DateTimeKind.Unspecified);

			if (zone.IsInvalidTime (local))
				throw new FormatException ("That time does not exist because the clocks move forward. Choose another time.");

			if (zone.IsAmbiguousTime (local))
				throw new FormatException ("That time occurs twice because the clocks move back. Choose another time.");

			DateTimeOffset instant = new DateTimeOffset (local, zone.GetUtcOffset (local));

			if (instant <= now)
				throw new FormatException ("Choose a date and time in the future.");

			return instant;
		}
	}

	/// <summary>
	/// Describes a file or a MIME entity to include after the message body in a multipart/mixed container.
	/// </summary>
	/// <remarks>
	/// The composer borrows existing entities so that forwarding a message does not dispose its parts after the first save.
	/// </remarks>
	/// <param name="Name">Display name of the attachment.</param>
	/// <param name="Path">File to open when serializing a new attachment; null for an existing entity.</param>
	/// <param name="Original">Existing MIME entity to serialize without decoding or rebuilding it; null for a file.</param>
	/// <param name="Size">Known byte count, or null if no size was supplied.</param>
	internal sealed record ComposerAttachment (string Name, string? Path, MimeEntity? Original, long? Size)
	{
		/// <summary>
		/// Gets the size or type label shown beside the attachment name.
		/// </summary>
		/// <remarks>
		/// Uses known metadata without opening the file or decoding the MIME part merely to draw the attachment card.
		/// </remarks>
		/// <value>A size in B, KB, MB, or GB; if unknown, the original MIME type or “File”.</value>
		public string Detail {
			get {
				return Size switch {
					null or < 0 => Original?.ContentType.MimeType ?? "File",
					< 1024 => $"{Size} B",
					< 1048576 => $"{Size / 1024d:0.#} KB",
					< 1073741824 => $"{Size / 1048576d:0.#} MB",
					_ => $"{Size / 1073741824d:0.#} GB"
				};
			}
		}

		/// <summary>
		/// Creates an attachment descriptor from a file's current name and size.
		/// </summary>
		/// <remarks>
		/// The descriptor retains the path, not the file contents. The file must still be readable when the composer serializes the message.
		/// </remarks>
		/// <param name="path">Path to the file to attach.</param>
		/// <returns>A file-backed attachment descriptor.</returns>
		/// <exception cref="FileNotFoundException">
		/// The file does not exist when its size is read.
		/// </exception>
		internal static ComposerAttachment FromFile (string path)
		{
			var info = new FileInfo (path);
			return new ComposerAttachment (info.Name, path, null, info.Length);
		}

		/// <summary>
		/// Enumerates attachments in a prepopulated composer message.
		/// </summary>
		/// <remarks>
		/// The first child of the composer's multipart/mixed body is the message body.
		/// Subsequent children are borrowed intact; the caller retains ownership of their MIME content.
		/// </remarks>
		/// <param name="message">Source message, if any.</param>
		/// <returns>Descriptors in MIME order, or an empty sequence if there is no mixed body.</returns>
		internal static IEnumerable<ComposerAttachment> FromMessage (MimeMessage? message)
		{
			if (message?.Body is not Multipart mixed || !mixed.ContentType.IsMimeType ("multipart", "mixed"))
				yield break;

			foreach (var part in mixed.Skip (1)) {
				var name = part.ContentDisposition?.FileName ?? part.ContentType.Name;

				yield return new ComposerAttachment (name ?? (part is MessagePart ? "Forwarded message.eml" : "Attachment"), null, part, part.ContentDisposition?.Size);
			}
		}
	}

	/// <summary>
	/// Captures the editor fields used to serialize a draft or a queued message.
	/// </summary>
	/// <remarks>
	/// <see cref="BodyBuilder"/> produces the body and its plain-text alternative before
	/// attachments are added. This keeps alternative renderings together as one child of multipart/mixed.
	/// </remarks>
	/// <param name="Account">Sender identity; may be absent for local drafts.</param>
	/// <param name="To">Primary recipients as entered in the editor.</param>
	/// <param name="Cc">Carbon-copy recipient text.</param>
	/// <param name="Bcc">Blind-copy recipient text.</param>
	/// <param name="Subject">Subject line.</param>
	/// <param name="Text">Plain-text body, also used as the alternative to HTML.</param>
	/// <param name="Format">Plain text or HTML.</param>
	/// <param name="Attachments">Files and borrowed MIME parts in display order.</param>
	/// <param name="Initial">Optional source of message identity, reply addresses, and threading headers.</param>
	/// <param name="Rtf">Optional serialized rich-text editor content for HTML conversion.</param>
	/// <param name="DefaultFamily">Optional font family for the generated HTML body.</param>
	internal sealed record ComposerMessage (MailAccount? Account, string To, string Cc, string Bcc,
		string Subject, string Text, TextFormat Format, IReadOnlyList<ComposerAttachment> Attachments, MimeMessage? Initial, byte[]? Rtf = null, string? DefaultFamily = null)
	{
		static readonly ParserOptions strict = new ParserOptions () { AddressParserComplianceMode = RfcComplianceMode.Strict };

		/// <summary>
		/// Gets the original HTML to preserve when the draft body has not been edited.
		/// </summary>
		/// <value>The draft's editable HTML, or null to generate the body from the normal editor.</value>
		internal string? DraftHtml { get; init; }

		/// <summary>
		/// Gets the optional editor snapshot in a rich draft's alternative body, excluding attachments.
		/// </summary>
		internal static MimePart? DraftRichText (MimeMessage draft)
		{
			var body = draft.Body is Multipart mixed && mixed.ContentType.IsMimeType ("multipart", "mixed") ? mixed.FirstOrDefault () : draft.Body;

			return body is MultipartAlternative { Count: 3 } parts && parts[0] is MimePart { IsAttachment: false } rtf &&
				rtf.ContentType.IsMimeType ("text", "rtf") && parts[1] is TextPart { IsPlain: true, IsAttachment: false } &&
				parts[2] is TextPart { IsHtml: true, IsAttachment: false } ? rtf : null;
		}

		/// <summary>
		/// Gets the MIME Message-Id shared by successive saves and submission of this composition.
		/// </summary>
		/// <value>An editor-assigned ID, or null to use the initial message or MimeKit's generated ID.</value>
		internal string? CompositionId { get; init; }

		/// <summary>
		/// Removes all internal filing markers and returns the archive ID only when there was one unambiguous marker.
		/// </summary>
		/// <remarks>
		/// This is not a reply target: callers must look up the ID under the account that owns the remote draft.
		/// </remarks>
		/// <param name="draft">Message whose filing headers are removed in place.</param>
		/// <returns>The single valid archive ID, or null for missing, repeated, or invalid markers.</returns>
		internal static Guid? TakeFilingId (MimeMessage draft)
		{
			var markers = draft.Headers.Where (header => header.Field.Equals (AccountSignIn.FilingHeader, StringComparison.OrdinalIgnoreCase)).ToArray ();

			draft.Headers.RemoveAll (AccountSignIn.FilingHeader);

			return markers.Length == 1 && Guid.TryParseExact (markers[0].Value, "N", out var id) ? id : null;
		}

		/// <summary>
		/// Reads a draft's address field, including unfinished text that is not present in the parsed address list.
		/// </summary>
		/// <param name="draft">Message supplying the original recipient headers.</param>
		/// <param name="field">Recipient header to read, such as To, Cc, or Bcc.</param>
		/// <returns>Comma-separated field values, preserving unparseable text for editing; empty if the field is absent.</returns>
		internal static string DraftAddresses (MimeMessage draft, HeaderId field)
		{
			return string.Join (", ", draft.Headers.Where (header => header.Id == field).Select (header =>
				InternetAddressList.TryParse (strict, header.RawValue, out var addresses) && addresses.Count != 0
					? addresses.ToString () : header.Value));
		}

		/// <summary>
		/// Checks whether the editor can represent the complete draft body and all its attachments.
		/// </summary>
		/// <remarks>
		/// Only the leading body of multipart/mixed is edited. Other children are borrowed intact.
		/// Refuse signed bodies, inline resource trees and unfamiliar alternatives rather than losing them on save.
		/// </remarks>
		/// <param name="draft">Message whose MIME structure is inspected without modification.</param>
		/// <returns>True if the editor supports the body structure and can preserve the remaining parts.</returns>
		internal static bool CanEditDraft (MimeMessage draft)
		{
			var body = draft.Body;

			if (body is Multipart mixed && mixed.ContentType.IsMimeType ("multipart", "mixed"))
				body = mixed.FirstOrDefault ();

			if (body?.IsAttachment == true)
				return false;

			if (body is MultipartAlternative alternative) {
				return DraftRichText (draft) != null || alternative.Count == 2 && alternative[0] is TextPart { IsPlain: true, IsAttachment: false } &&
					alternative[1] is TextPart { IsHtml: true, IsAttachment: false };
			}

			return body == null || body is TextPart { IsAttachment: false } text && (text.IsHtml || text.IsPlain);
		}

		static int SetRecipients (MimeMessage message, HeaderId header, InternetAddressList recipients, string value, bool draft)
		{
			if (string.IsNullOrWhiteSpace (value))
				return 0;

			if (!value.Contains ('\r') && !value.Contains ('\n')) {
				if (InternetAddressList.TryParse (strict, value, out var parsed) && parsed.Count > 0 &&
					parsed.Mailboxes.All (m => m.Domain.Length > 0)) {
					recipients.AddRange (parsed);
					return parsed.Mailboxes.Count ();
				}

				// Preserve an unfinished address as typed locally, but never submit it.
				if (draft) {
					message.Headers[header] = value;
					return 0;
				}
			}

			throw new FormatException ($"Check the {header} address list. Separate addresses with commas.");
		}

		/// <summary>
		/// Serializes the current editor fields and attachments as a MIME message.
		/// </summary>
		/// <remarks>
		/// Drafts may retain unfinished recipient text. Submission requires a valid sender and at least one recipient.
		/// The destination stream and borrowed MIME entities remain owned by the caller.
		/// </remarks>
		/// <param name="stream">Writable destination at the desired starting position.</param>
		/// <param name="draft">Whether to permit an incomplete draft.</param>
		/// <param name="token">Cancellation token for attachment processing and serialization.</param>
		/// <exception cref="FormatException">
		/// An address field is invalid for the selected operation.
		/// </exception>
		/// <exception cref="IOException">
		/// An attachment cannot be read or the message cannot be written.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The selected body format is neither plain text nor HTML.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Attachment processing or serialization was canceled.
		/// </exception>
		internal void WriteTo (Stream stream, bool draft, CancellationToken token)
		{
			using var message = new MimeMessage ();

			if (!draft && Account == null)
				throw new FormatException ("Choose a sending account before sending this message.");

			if (Account != null) {
				if (MailboxAddress.TryParse (strict, Account.EmailAddress ?? Account.Login, out var sender) && sender.Domain.Length > 0)
					message.From.Add (new MailboxAddress (Account.DisplayName, sender.Address));
				else if (!draft)
					throw new FormatException ("The selected account needs a valid sender email address.");
			} else if (draft && Initial != null) {
				message.From.AddRange (Initial.From);
			}

			var count = SetRecipients (message, HeaderId.To, message.To, To, draft);
			count += SetRecipients (message, HeaderId.Cc, message.Cc, Cc, draft);
			count += SetRecipients (message, HeaderId.Bcc, message.Bcc, Bcc, draft);

			if (!draft && count == 0)
				throw new FormatException ("Enter at least one recipient in To, Cc or Bcc.");

			message.Subject = Subject;

			if (CompositionId != null)
				message.MessageId = CompositionId;

			if (Initial != null) {
				if (Initial.Headers[HeaderId.InReplyTo] is string parent)
					message.Headers[HeaderId.InReplyTo] = parent;

				if (Initial.Headers[HeaderId.References] is string references)
					message.Headers[HeaderId.References] = references;

				message.ReplyTo.AddRange (Initial.ReplyTo);

				if (Initial.MessageId != null)
					message.MessageId = Initial.MessageId;
			}

			var builder = new BodyBuilder { TextBody = Text };

			if (DraftHtml != null) {
				builder.HtmlBody = DraftHtml;
				builder.TextBody = Initial?.HtmlBody == DraftHtml ? Initial.TextBody : new HtmlToText ().Convert (DraftHtml);
			} else if (Format == TextFormat.Html && Rtf != null) {
				using var source = new MemoryStream (Rtf, false);
				using var writer = new StringWriter ();

				new RtfToHtml { OutputHtmlFragment = DefaultFamily != null }.Convert (source, writer);

				// MimeKit emits explicit sizes except for the RTF default of 12 pt.
				builder.HtmlBody = DefaultFamily == null ? writer.ToString () :
					"<html><body><div style=\"font-family:" + WebUtility.HtmlEncode (MailFont.CssFamily (DefaultFamily)) +
					";font-size:12pt\">" + writer + "</div></body></html>";
			} else if (Format == TextFormat.Html) {
				builder.HtmlBody = new TextToHtml { PreserveWhitespace = true }.Convert (Text);
			} else if (Format != TextFormat.Plain) {
				throw new NotSupportedException ($"Unsupported message format: {Format}.");
			}

			message.Body = builder.ToMessageBody ();
			if (draft && Format == TextFormat.Html && Rtf != null && message.Body is MultipartAlternative alternatives) {
				alternatives.Insert (0, new MimePart ("text", "rtf") {
					Content = new MimeContent (new MemoryStream (Rtf, false)),
					ContentTransferEncoding = ContentEncoding.Base64
				});
			}

			if (Attachments.Count == 0) {
				message.WriteTo (stream, token);
				return;
			}

			var mixed = new Multipart ("mixed") { message.Body };
			message.Body = mixed;

			try {
				foreach (var item in Attachments) {
					token.ThrowIfCancellationRequested ();

					if (item.Original != null) {
						mixed.Add (item.Original);
					} else {
						var part = new MimePart (MimeTypes.GetMimeType (item.Name)) {
							ContentDisposition = new ContentDisposition (ContentDisposition.Attachment),
							ContentTransferEncoding = ContentEncoding.Base64,
							FileName = item.Name
						};

						mixed.Add (part);
						part.Content = new MimeContent (File.OpenRead (item.Path!));
					}
				}

				message.WriteTo (stream, token);
			} finally {
				// Forwarded entities belong to the caller, including on a failed save/retry.
				foreach (var item in Attachments) {
					if (item.Original != null)
						mixed.Remove (item.Original);
				}
			}
		}

		/// <summary>
		/// Persists a draft or queues a message for immediate or scheduled delivery.
		/// </summary>
		/// <remarks>
		/// Serialization uses a temporary file so large attachments need not be buffered in memory.
		/// Success records local work; it does not imply SMTP acceptance or a completed IMAP append.
		/// </remarks>
		/// <param name="store">Archive that owns the draft or queue entry.</param>
		/// <param name="draft">True to save a draft rather than submit mail.</param>
		/// <param name="spoolDirectory">Directory for the temporary MIME stream.</param>
		/// <param name="token">Cancellation token for preparing the message.</param>
		/// <param name="scheduled">Earliest submission instant, or null to send immediately. Ignored for drafts.</param>
		/// <param name="target">Original membership for a reply or reply-all, independent of the selected sending account.</param>
		/// <param name="previous">Exact draft revision superseded only if the new message commits.</param>
		/// <returns>The newly committed local Drafts or Outbox membership.</returns>
		/// <exception cref="FormatException">
		/// Required filing or address information is missing or invalid, or the scheduled time has passed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Preparation was canceled before the durable handoff.
		/// </exception>
		internal ArchiveRow Save (LocalStore store, bool draft, string spoolDirectory, CancellationToken token, DateTimeOffset? scheduled = null,
			ReplyTarget? target = null, DraftRevision? previous = null)
		{
			var folder = FilingFolder.For (Account, draft);
			Directory.CreateDirectory (spoolDirectory);

			// The archive accepts an input stream. Spool privately rather than buffering large attachments in RAM.
			using var spool = new FileStream (Path.Combine (spoolDirectory, Path.GetRandomFileName ()),
				FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.SequentialScan);

			WriteTo (spool, draft, token);

			token.ThrowIfCancellationRequested ();

			spool.Position = 0;

			if (draft)
				return store.SaveReplyDraft (Account?.Id ?? Guid.Empty, spool, folder != null, target, previous, folder);

			var now = DateTimeOffset.UtcNow;

			if (scheduled <= now)
				throw new FormatException ("The scheduled time has passed. Choose a new time.");

			return store.Queue (Account!.Id, spool, scheduled ?? now, target, previous);
		}
	}
}
