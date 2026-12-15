// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Text;
using Org.BouncyCastle.Bcpg.OpenPgp;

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
	/// Captures an inline picture independently of the original file or editor control.
	/// </summary>
	internal sealed record ComposerPicture (Guid Key, string Subtype, byte[] Bytes, string? Name)
	{
		/// <summary>
		/// Limits the size of an inline picture, including pictures converted for sending.
		/// </summary>
		internal const int MaxBytes = 20 * 1024 * 1024;

		/// <summary>
		/// Gets the placeholder used only in the detached editor snapshot.
		/// </summary>
		internal string Marker => $"DoodleMailPicture{Key:N}";

		/// <summary>
		/// Gets the MIME identity linking the HTML rendering and draft snapshot to the same bytes.
		/// </summary>
		internal string ContentId => $"{Key:N}@pictures.doodlemail";

		/// <summary>
		/// Copies a PNG, JPEG, or GIF from the current stream position without retaining the caller's stream.
		/// </summary>
		internal static ComposerPicture Read (Guid key, Stream source, string? fileName)
		{
			using var copy = new MemoryStream ();
			var buffer = new byte[81920];
			int count;

			while ((count = source.Read (buffer, 0, buffer.Length)) != 0) {
				if (copy.Length + count > MaxBytes)
					throw new NotSupportedException ("Choose a picture no larger than 20 MiB.");

				copy.Write (buffer, 0, count);
			}

			var bytes = copy.ToArray ();
			var name = Path.GetFileName (fileName);

			if (bytes.AsSpan ().StartsWith ((ReadOnlySpan<byte>) [137, 80, 78, 71, 13, 10, 26, 10]))
				return new ComposerPicture (key, "png", bytes, name);

			if (bytes.AsSpan ().StartsWith ((ReadOnlySpan<byte>) [255, 216, 255]))
				return new ComposerPicture (key, "jpeg", bytes, name);

			if (bytes.AsSpan ().StartsWith ("GIF87a"u8) || bytes.AsSpan ().StartsWith ("GIF89a"u8))
				return new ComposerPicture (key, "gif", bytes, name);

			throw new FormatException ("Expected PNG, JPEG, or GIF picture data.");
		}
	}

	/// <summary>
	/// Specifies whether an outgoing message follows account policy, requires OpenPGP encryption or disables it.
	/// </summary>
	internal enum PgpEncryptionMode
	{
		Automatic,
		Require,
		Off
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

		static string CardText (string value)
		{
			return value.Replace ("\\", "\\\\").ReplaceLineEndings ("\\n").Replace (";", "\\;").Replace (",", "\\,");
		}

		static void AppendCardLine (StringBuilder card, string line)
		{
			// Fold at 75 UTF-8 octets without splitting a character; the continuation space counts.
			int length = 0;

			foreach (var rune in line.EnumerateRunes ()) {
				if (Rune.IsControl (rune) && rune.Value != '\t')
					continue;

				if (length + rune.Utf8SequenceLength > 75) {
					card.Append ("\r\n ");
					length = 1;
				}

				card.Append (rune.ToString ());
				length += rune.Utf8SequenceLength;
			}

			card.Append ("\r\n");
		}

		/// <summary>
		/// Creates one message with a To mailbox for each contact address, in the supplied order.
		/// </summary>
		/// <returns>The initial message, owned by the caller until the composer closes.</returns>
		internal static MimeMessage CreateContactMessage (IReadOnlyList<ContactAddress> recipients)
		{
			var addresses = new InternetAddressList ();

			foreach (var (name, address) in recipients) {
				if (!MailboxAddress.TryParse (address, out var mailbox) || string.IsNullOrEmpty (mailbox.Domain) || name.IndexOfAny (['\r', '\n']) >= 0)
					throw new FormatException ("A contact has an invalid email address or name.");

				mailbox.Name = name == address ? "" : name;
				addresses.Add (mailbox);
			}

			var message = new MimeMessage ();
			message.To.AddRange (addresses);
			return message;
		}

		/// <summary>
		/// Creates an unaddressed message with one UTF-8 vCard file containing only the contacts' cached names, companies and email addresses.
		/// </summary>
		/// <returns>The initial message, owned by the caller until the composer closes.</returns>
		internal static MimeMessage CreateContactShare (IReadOnlyList<CachedContact> contacts)
		{
			ArgumentOutOfRangeException.ThrowIfZero (contacts.Count);

			var body = new BodyBuilder { TextBody = string.Empty };
			var fileName = contacts.Count == 1 ? "contact.vcf" : "contacts.vcf";

			body.Attachments.Add (fileName, SerializeContactCards (contacts, includeDetails: false), new ContentType ("text", "vcard") { Charset = "utf-8" });

			return new MimeMessage { Body = body.ToMessageBody () };
		}

		/// <summary>
		/// Serializes a single .vcf file with a separate card for each contact in the supplied order.
		/// </summary>
		internal static byte[] SerializeContactCards (IReadOnlyList<CachedContact> contacts, bool includeDetails)
		{
			using var cards = new MemoryStream ();

			foreach (var person in contacts)
				cards.Write (SerializeContactCard (person, includeDetails));

			return cards.ToArray ();
		}

		/// <summary>
		/// Serializes a UTF-8 vCard from the offline contact. File exports include personal details;
		/// mail attachments omit them so sharing does not disclose notes or birthdays.
		/// </summary>
		internal static byte[] SerializeContactCard (CachedContact person, bool includeDetails)
		{
			var card = new StringBuilder ("BEGIN:VCARD\r\nVERSION:4.0\r\n");

			AppendCardLine (card, "FN:" + CardText (person.Name));

			if (person.FamilyName.Length > 0 || person.GivenName.Length > 0)
				AppendCardLine (card, $"N:{CardText (person.FamilyName)};{CardText (person.GivenName)};;;");

			if (includeDetails && person.Department.Length > 0)
				AppendCardLine (card, $"ORG:{CardText (person.Company)};{CardText (person.Department)}");
			else if (person.Company.Length > 0)
				AppendCardLine (card, "ORG:" + CardText (person.Company));

			foreach (var address in person.Addresses)
				AppendCardLine (card, "EMAIL:" + CardText (address));

			if (includeDetails) {
				foreach (var phone in person.Phones)
					AppendCardLine (card, "TEL;VALUE=text:" + CardText (phone.Value));

				foreach (var address in person.PostalAddresses)
					AppendCardLine (card, "ADR:;;" + CardText (address.Value) + ";;;;");

				foreach (var site in person.Websites) {
					if ((Uri.TryCreate (site.Value, UriKind.Absolute, out var uri) || Uri.TryCreate ("https://" + site.Value, UriKind.Absolute, out uri)) &&
						uri.Scheme is "http" or "https" && uri.Host.Length > 0)
						AppendCardLine (card, "URL:" + uri.AbsoluteUri);
					else
						AppendCardLine (card, "X-WEBSITE:" + CardText (site.Value));
				}

				if (person.JobTitle.Length > 0)
					AppendCardLine (card, "TITLE:" + CardText (person.JobTitle));

				if (person.Birthday.Length > 0)
					AppendCardLine (card, BirthdayCardLine (person.Birthday));

				if (person.Notes.Length > 0)
					AppendCardLine (card, "NOTE:" + CardText (person.Notes));
			}

			card.Append ("END:VCARD\r\n");

			return Encoding.UTF8.GetBytes (card.ToString ());
		}

		static string BirthdayCardLine (string birthday)
		{
			if (DateOnly.TryParseExact (birthday, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
				return "BDAY:" + date.ToString ("yyyyMMdd", CultureInfo.InvariantCulture);

			if (birthday.StartsWith ("--", StringComparison.Ordinal) && DateOnly.TryParseExact ("2000" + birthday[1..], "yyyy-MM-dd",
				CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
				return "BDAY:--" + date.ToString ("MMdd", CultureInfo.InvariantCulture);

			if (DateTimeOffset.TryParseExact (birthday, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
				return "BDAY:" + timestamp.ToString ("yyyyMMdd'T'HHmmsszzz", CultureInfo.InvariantCulture).Replace (":", "");

			return "BDAY;VALUE=text:" + CardText (birthday);
		}

		/// <summary>
		/// Records the editor's encryption choice on editable drafts only.
		/// </summary>
		internal const string EncryptionDraftHeader = "X-DoodleMail-Encrypt";

		/// <summary>
		/// Gets whether sending or scheduling must S/MIME-encrypt the body and attachments before queueing.
		/// </summary>
		internal bool Encrypt { get; init; }

		/// <summary>
		/// Records the OpenPGP policy independently of the S/MIME choice, only on editable drafts.
		/// </summary>
		internal const string PgpEncryptionDraftHeader = "X-DoodleMail-OpenPGP-Encryption";

		/// <summary>
		/// Gets the user's OpenPGP encryption policy to preserve across draft saves.
		/// </summary>
		internal PgpEncryptionMode EncryptionMode { get; init; }

		/// <summary>
		/// Gets whether the resolved account and recipient policy calls for OpenPGP encryption on submission.
		/// </summary>
		internal bool EncryptWithOpenPgp { get; init; }

		/// <summary>
		/// Gets the original envelope protocol of a reopened draft: true for OpenPGP, false for S/MIME, or null for no envelope.
		/// </summary>
		internal bool? OriginalDraftUsesPgp { get; init; }

		/// <summary>
		/// Encrypts the complete draft body to its owner using OpenPGP when true, or S/MIME when false.
		/// </summary>
		internal Func<bool, MimeEntity, CancellationToken, MimeEntity>? ProtectDraftBody { get; init; }

		/// <summary>
		/// Replaces an encrypted body in the in-memory draft only after decryption and editability checks succeed.
		/// </summary>
		/// <remarks>
		/// The caller owns the message and context. Restore the matching required-encryption mode
		/// on the in-memory message; the stored folder revision is unchanged.
		/// Signed content cannot be edited without invalidating the signature.
		/// </remarks>
		internal static void DecryptDraft (MimeMessage draft, CryptographyContext context, CancellationToken token)
		{
			var envelope = draft.Body;
			MimeEntity body;

			if (envelope is MultipartEncrypted pgp && context is OpenPgpContext pgpContext) {
				body = pgp.Decrypt (pgpContext, out var signatures, token);

				if (signatures != null) {
					body.Dispose ();
					throw new NotSupportedException ("Cannot edit a signed draft without invalidating its signature.");
				}
			} else if (envelope is ApplicationPkcs7Mime cms && context is SecureMimeContext smime) {
				body = cms.Decrypt (smime, token);
			} else {
				throw new NotSupportedException ("Unsupported encrypted draft format.");
			}

			draft.Body = body;

			try {
				token.ThrowIfCancellationRequested ();

				if (!CanEditDraft (draft))
					throw new NotSupportedException ("The decrypted draft has a MIME body the editor cannot preserve.");
			} catch {
				draft.Body = envelope;
				body.Dispose ();
				throw;
			}

			envelope.Dispose ();

			// Restore send protection from the actual envelope, not stale or absent draft preferences.
			bool openPgp = context is OpenPgpContext;

			draft.Headers[EncryptionDraftHeader] = openPgp ? "no" : "yes";
			draft.Headers[PgpEncryptionDraftHeader] = openPgp ? "require" : "off";

			if (draft.Headers[SigningDraftHeader] is "yes" or "openpgp")
				draft.Headers[SigningDraftHeader] = openPgp ? "openpgp" : "yes";
			else if (openPgp)
				draft.Headers[SigningDraftHeader] = "no";
		}

		/// <summary>
		/// Reads a draft's explicit encryption policy. Older drafts follow account policy; unknown modes require encryption.
		/// </summary>
		internal static PgpEncryptionMode ReadEncryptionMode (MimeMessage? draft) => draft?.Headers[PgpEncryptionDraftHeader] switch {
			null or "automatic" => PgpEncryptionMode.Automatic,
			"off" => PgpEncryptionMode.Off,
			_ => PgpEncryptionMode.Require
		};

		/// <summary>
		/// Records the digital signing choice on editable drafts only.
		/// </summary>
		internal const string SigningDraftHeader = "X-DoodleMail-Sign";

		/// <summary>
		/// Gets whether sending or scheduling must digitally sign the complete MIME body.
		/// </summary>
		internal bool Sign { get; init; }

		/// <summary>
		/// Gets whether to sign using the sending account's personal OpenPGP key instead of S/MIME.
		/// </summary>
		internal bool SignWithOpenPgp { get; init; }

		static readonly Regex attachmentMention = new Regex (@"\b(?:see|find)\s+(?:the\s+)?attach(?:ed|ments?)\b|\b(?:I|we)(?:['\u2019]ve|\s+have)?\s+attached\b|\battached\s+(?:is|are|please\s+find)\b",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

		/// <summary>
		/// Detects common English attachment phrases outside quoted reply lines and forwarded message history.
		/// </summary>
		internal static bool MentionsAttachment (string text)
		{
			using var reader = new StringReader (text);

			while (reader.ReadLine () is { } line) {
				var trimmed = line.Trim ();

				if (trimmed.Equals ("-----Original Message-----", StringComparison.OrdinalIgnoreCase) ||
					trimmed.Equals ("---------- Forwarded message ---------", StringComparison.OrdinalIgnoreCase))
					break;

				if (!trimmed.StartsWith ('>') && !trimmed.EndsWith (" wrote:", StringComparison.OrdinalIgnoreCase) && attachmentMention.IsMatch (trimmed))
					return true;
			}

			return false;
		}

		/// <summary>
		/// Gets the original HTML to preserve when the draft body has not been edited.
		/// </summary>
		/// <value>The draft's editable HTML, or null to generate the body from the normal editor.</value>
		internal string? DraftHtml { get; init; }

		/// <summary>
		/// Gets the HTML body produced by the HTML editor.
		/// </summary>
		/// <remarks>
		/// Takes precedence over <see cref="Rtf"/>. Pictures are referenced as <c>cid:</c> URLs of their
		/// <see cref="ComposerPicture.ContentId"/>; <see cref="Text"/> remains the plain-text alternative.
		/// </remarks>
		/// <value>A complete HTML document, or null to use <see cref="Rtf"/> or <see cref="Text"/>.</value>
		internal string? Html { get; init; }

		/// <summary>
		/// Gets the pictures present in this editor snapshot, excluding removed pictures and ordinary attachments.
		/// </summary>
		/// <remarks>
		/// The body references each picture either by its <see cref="ComposerPicture.Marker"/> text, which is replaced by an
		/// image element, or directly by a <c>cid:</c> URL of its <see cref="ComposerPicture.ContentId"/>.
		/// </remarks>
		internal IReadOnlyList<ComposerPicture> Pictures { get; init; } = [];

		/// <summary>
		/// Gets the importance communicated to recipients, independent of delivery scheduling.
		/// </summary>
		internal MessageImportance Importance { get; init; } = MessageImportance.Normal;

		/// <summary>
		/// Gets the advisory Sensitivity header value, or null for an unmarked message.
		/// </summary>
		internal string? Sensitivity { get; init; }

		/// <summary>
		/// Gets whether to request a disposition notification addressed to the selected sender.
		/// </summary>
		internal bool RequestReadReceipt { get; init; }

		/// <summary>
		/// Gets whether submission should request SMTP delivery notifications if the server advertises DSN.
		/// </summary>
		internal bool RequestDeliveryReceipt { get; init; }

		const string PendingReadReceipt = "X-DoodleMail-Request-Read-Receipt";

		/// <summary>
		/// Reads the requested state from a draft, without reusing its notification address.
		/// </summary>
		internal static bool RequestsReadReceipt (MimeMessage draft)
		{
			return draft.Headers.Contains (HeaderId.DispositionNotificationTo) || draft.Headers[PendingReadReceipt] == "yes";
		}

		/// <summary>
		/// Gets line heights, alignments, reading directions, and divider borders in editor paragraph order.
		/// </summary>
		internal IReadOnlyList<(double? Spacing, string? Alignment, bool RightToLeft, bool Divider)> ParagraphFormats { get; init; } = [];

		static bool IsPictureBody (MimeEntity body)
		{
			if (body is not MultipartRelated { Count: > 1 } related || related.Root != related[0] ||
				related[0] is not TextPart { IsHtml: true, IsAttachment: false })
				return false;

			var ids = new HashSet<Guid> ();

			foreach (var resource in related.Skip (1)) {
				if (resource is not MimePart { Content: not null, IsAttachment: false, ContentId: { } id } ||
					!(resource.ContentType.IsMimeType ("image", "png") || resource.ContentType.IsMimeType ("image", "jpeg") || resource.ContentType.IsMimeType ("image", "gif")) ||
					!id.EndsWith ("@pictures.doodlemail", StringComparison.Ordinal) ||
					!Guid.TryParseExact (id[..id.IndexOf ('@')], "N", out var key) || !ids.Add (key))
					return false;
			}

			return true;
		}

		/// <summary>
		/// Reads the CID resources accompanying a supported draft's HTML body or rich-text snapshot, never external URLs.
		/// </summary>
		internal static IEnumerable<ComposerPicture> ReadDraftPictures (MimeMessage draft)
		{
			var body = draft.Body is Multipart mixed && mixed.ContentType.IsMimeType ("multipart", "mixed") ? mixed.FirstOrDefault () : draft.Body;

			if (body is not MultipartAlternative { Count: 2 or 3 } parts || parts[^1] is not MultipartRelated related || !IsPictureBody (related))
				yield break;

			foreach (var resource in related.Skip (1).Cast<MimePart> ()) {
				using var bytes = resource.Content!.Open ();
				yield return ComposerPicture.Read (Guid.ParseExact (resource.ContentId![..32], "N"), bytes, resource.ContentType.Name ?? resource.FileName);
			}
		}

		/// <summary>
		/// Gets the optional editor snapshot in a rich draft's alternative body, excluding attachments.
		/// </summary>
		internal static MimePart? DraftRichText (MimeMessage draft)
		{
			var body = draft.Body is Multipart mixed && mixed.ContentType.IsMimeType ("multipart", "mixed") ? mixed.FirstOrDefault () : draft.Body;

			return body is MultipartAlternative { Count: 3 } parts && parts[0] is MimePart { IsAttachment: false } rtf &&
				rtf.ContentType.IsMimeType ("text", "rtf") && parts[1] is TextPart { IsPlain: true, IsAttachment: false } &&
				(parts[2] is TextPart { IsHtml: true, IsAttachment: false } || IsPictureBody (parts[2])) ? rtf : null;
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
		/// Refuse signed bodies, unfamiliar resource trees and alternatives rather than losing them on save.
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
					(alternative[1] is TextPart { IsHtml: true, IsAttachment: false } || IsPictureBody (alternative[1]));
			}

			return body == null || body is TextPart { IsAttachment: false } text && (text.IsHtml || text.IsPlain);
		}

		/// <summary>
		/// Parses a complete recipient field using the same address rules for editor chips and submission.
		/// </summary>
		internal static bool TryParseRecipients (string value, [System.Diagnostics.CodeAnalysis.NotNullWhen (true)] out InternetAddressList? addresses)
		{
			addresses = null;

			return !value.Contains ('\r') && !value.Contains ('\n') &&
				InternetAddressList.TryParse (strict, value, out addresses) && addresses.Count > 0 &&
				addresses.Mailboxes.All (mailbox => mailbox.Domain.Length > 0);
		}

		/// <summary>
		/// Gets all distinct envelope recipients for the encryption preflight, including members of address groups.
		/// </summary>
		internal List<MailboxAddress> EncryptionRecipients ()
		{
			var recipients = new List<MailboxAddress> ();

			foreach (var field in new[] { To, Cc, Bcc }) {
				if (string.IsNullOrWhiteSpace (field))
					continue;

				if (!TryParseRecipients (field, out var parsed))
					throw new FormatException ("Enter a complete email address for each recipient.");

				recipients.AddRange (parsed.Mailboxes);
			}

			return recipients.DistinctBy (address => address.Address).ToList ();
		}

		static int SetRecipients (MimeMessage message, HeaderId header, InternetAddressList recipients, string value, bool draft)
		{
			if (string.IsNullOrWhiteSpace (value))
				return 0;

			if (TryParseRecipients (value, out var parsed)) {
				recipients.AddRange (parsed);
				return parsed.Mailboxes.Count ();
			}

			// Preserve an unfinished address as typed locally, but never submit it.
			if (draft && !value.Contains ('\r') && !value.Contains ('\n')) {
				message.Headers[header] = value;
				return 0;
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
		/// <param name="cancellationToken">Cancellation token for attachment processing and serialization.</param>
		/// <param name="encryptionContext">Optional caller-owned certificate context; defaults to the current Windows user's certificates.</param>
		/// <param name="pgpSigner">Signs the complete MIME body for an OpenPGP submission; never called for drafts.</param>
		/// <param name="pgpRecipientKeys">Exact approved encryption key for each parsed From, To and Cc mailbox address; ignored for drafts.</param>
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
		internal void WriteTo (Stream stream, bool draft, CancellationToken cancellationToken, SecureMimeContext? encryptionContext = null,
			Func<MimeEntity, CancellationToken, MultipartSigned>? pgpSigner = null, IReadOnlyDictionary<string, PgpPublicKey>? pgpRecipientKeys = null)
		{
			using var message = new MimeMessage { Importance = Importance };

			if (draft) {
				message.Headers[EncryptionDraftHeader] = Encrypt ? "yes" : "no";

				message.Headers[PgpEncryptionDraftHeader] = EncryptionMode switch {
					PgpEncryptionMode.Automatic => "automatic",
					PgpEncryptionMode.Off => "off",
					PgpEncryptionMode.Require => "require",
					_ => throw new InvalidOperationException ("Unknown OpenPGP encryption policy.")
				};

				message.Headers[SigningDraftHeader] = SignWithOpenPgp ? "openpgp" : Sign ? "yes" : "no";
			}

			if (Sensitivity != null)
				message.Headers[HeaderId.Sensitivity] = Sensitivity;

			if (RequestDeliveryReceipt)
				message.Headers[AccountSignIn.DeliveryReceiptHeader] = "yes";

			if (!draft && Account == null)
				throw new FormatException ("Choose a sending account before sending this message.");

			if (Account != null) {
				if (MailboxAddress.TryParse (strict, Account.EmailAddress ?? Account.Login, out var sender) && sender.Domain.Length > 0) {
					message.From.Add (new MailboxAddress (Account.DisplayName, sender.Address));

					if (RequestReadReceipt)
						message.Headers[HeaderId.DispositionNotificationTo] = sender.Address;
				} else if (!draft) {
					throw new FormatException ("The selected account needs a valid sender email address.");
				}
			} else if (draft && Initial != null) {
				message.From.AddRange (Initial.From);
			}

			if (draft && RequestReadReceipt && !message.Headers.Contains (HeaderId.DispositionNotificationTo))
				message.Headers[PendingReadReceipt] = "yes";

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
			} else if (Format == TextFormat.Html && Html != null) {
				builder.HtmlBody = Html;
			} else if (Format == TextFormat.Html && Rtf != null) {
				using var source = new MemoryStream (Rtf, false);
				using var writer = new StringWriter ();

				var converter = new RtfToHtml { OutputHtmlFragment = DefaultFamily != null };
				bool aligned = ParagraphFormats.Any (format => format.Alignment is not (null or "left") || format.RightToLeft);

				if (aligned || ParagraphFormats.Any (format => format.Spacing.HasValue || format.Divider)) {
					int paragraph = 0;

					converter.HtmlTagCallback = (tag, output) => {
						if (tag.IsEndTag || tag.TagId != HtmlTagId.Div || paragraph >= ParagraphFormats.Count) {
							tag.WriteTag (output);
							return;
						}

						var (spacing, alignment, rightToLeft, divider) = ParagraphFormats[paragraph++];

						if (!spacing.HasValue && !aligned && !divider) {
							tag.WriteTag (output);
							return;
						}

						tag.WriteTag (output, false);

						if (rightToLeft)
							output.WriteAttribute (HtmlAttributeId.Dir, "rtl");

						var style = spacing.HasValue ? "line-height:" + spacing.Value.ToString (CultureInfo.InvariantCulture) + ";" : "";

						if (divider)
							style += "border-bottom:1px solid gray;";

						foreach (var attribute in tag.Attributes) {
							if (attribute.Id == HtmlAttributeId.Style) {
								if (attribute.Value is string css && (!aligned || alignment == null || !css.StartsWith ("text-align:", StringComparison.Ordinal)))
									style += css;
							} else {
								output.WriteAttribute (attribute);
							}
						}

						if (aligned && alignment != null)
							style += "text-align: " + alignment + ";";

						output.WriteAttribute (HtmlAttributeId.Style, style);
					};
				}

				converter.Convert (source, writer);

				// MimeKit emits explicit sizes except for the RTF default of 12 pt.
				builder.HtmlBody = DefaultFamily == null ? writer.ToString () :
					"<html><body><div style=\"font-family:" + WebUtility.HtmlEncode (MailFont.CssFamily (DefaultFamily)) +
					";font-size:12pt\">" + writer + "</div></body></html>";
			} else if (Format == TextFormat.Html) {
				builder.HtmlBody = new TextToHtml { PreserveWhitespace = true }.Convert (Text);
			} else if (Format != TextFormat.Plain) {
				throw new NotSupportedException ($"Unsupported message format: {Format}.");
			}

			foreach (var picture in Pictures) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (builder.HtmlBody?.Contains (picture.Marker, StringComparison.Ordinal) == true)
					builder.HtmlBody = builder.HtmlBody.Replace (picture.Marker, $"<img src=\"cid:{picture.ContentId}\" alt=\"Picture\">", StringComparison.Ordinal);
				else if (builder.HtmlBody?.Contains ("cid:" + picture.ContentId, StringComparison.OrdinalIgnoreCase) != true)
					throw new FormatException ("An inline picture is missing from the formatted body.");

				string fileName = string.IsNullOrWhiteSpace (picture.Name) ? $"picture.{picture.Subtype}" : picture.Name;

				builder.LinkedResources.Add (new MimePart ("image", picture.Subtype) {
					ContentDisposition = new ContentDisposition (ContentDisposition.Inline),
					ContentId = picture.ContentId,
					FileName = fileName,
					ContentTransferEncoding = ContentEncoding.Base64,
					Content = new MimeContent (new MemoryStream (picture.Bytes, false))
				});
			}

			message.Body = builder.ToMessageBody ();

			if (draft && Format == TextFormat.Html && Html == null && Rtf != null && message.Body is MultipartAlternative alternatives) {
				alternatives.Insert (0, new MimePart ("text", "rtf") {
					Content = new MimeContent (new MemoryStream (Rtf, false)),
					ContentTransferEncoding = ContentEncoding.Base64
				});
			}

			if (Attachments.Count == 0) {
				WritePreparedMessage (message, stream, draft, encryptionContext, pgpSigner, pgpRecipientKeys, cancellationToken);
				return;
			}

			var mixed = new Multipart ("mixed") { message.Body };
			message.Body = mixed;

			try {
				foreach (var item in Attachments) {
					cancellationToken.ThrowIfCancellationRequested ();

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

				WritePreparedMessage (message, stream, draft, encryptionContext, pgpSigner, pgpRecipientKeys, cancellationToken);
			} finally {
				// Forwarded entities belong to the caller, including on a failed save/retry.
				foreach (var item in Attachments) {
					if (item.Original != null)
						mixed.Remove (item.Original);
				}
			}
		}

		/// <summary>
		/// Signs the complete MIME entity with an explicitly selected personal key. The passphrase is borrowed
		/// for this operation only; a failed unlock never produces unsigned output.
		/// </summary>
		internal static MultipartSigned SignOpenPgp (MimeEntity body, PgpSecretKey key, char[] passphrase, CancellationToken token)
		{
			var password = new string (passphrase);
			using var context = new OfflineOpenPgpContext (password: _ => password);

			try {
				return MultipartSigned.Create (context, key, DigestAlgorithm.Sha256, body, token);
			} catch (UnauthorizedAccessException ex) {
				throw new InvalidOperationException ("The OpenPGP passphrase did not unlock the signing key.", ex);
			}
		}

		static List<PgpPublicKey> GetRecipientKeys (MimeMessage message, IReadOnlyDictionary<string, PgpPublicKey>? pgpRecipientKeys)
		{
			if (message.Bcc.Count != 0)
				throw new InvalidOperationException ("To protect blind recipients, send encrypted messages to Bcc recipients separately.");

			// A caller's case-insensitive comparer must not authorize a different local part.
			var provided = pgpRecipientKeys?.ToDictionary (entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
			var result = new List<PgpPublicKey> ();
			var fingerprints = new HashSet<string> (StringComparer.Ordinal);

			foreach (var mailbox in message.From.Mailboxes.Concat (message.To.Mailboxes).Concat (message.Cc.Mailboxes)) {
				if (provided == null || !provided.TryGetValue (mailbox.Address, out var key) || key == null || !key.IsEncryptionKey)
					throw new InvalidOperationException ($"No approved OpenPGP encryption key for {mailbox.Address}.");

				if (fingerprints.Add (Convert.ToHexString (key.GetFingerprint ())))
					result.Add (key);
			}

			return result;
		}

		/// <summary>
		/// Encrypts the whole MIME entity to the explicitly selected public keys without consulting an ambient keyring.
		/// </summary>
		internal static MultipartEncrypted EncryptOpenPgp (MimeEntity body, List<PgpPublicKey> keys, CancellationToken token)
		{
			using var context = new OfflineOpenPgpContext ();

			return MultipartEncrypted.Encrypt (context, EncryptionAlgorithm.Aes128, keys, body, token);
		}

		void WritePreparedMessage (MimeMessage message, Stream stream, bool draft, SecureMimeContext? encryptionContext,
			Func<MimeEntity, CancellationToken, MultipartSigned>? pgpSigner, IReadOnlyDictionary<string, PgpPublicKey>? pgpRecipientKeys, CancellationToken cancellationToken)
		{
			if (draft) {
				bool? pgp = EncryptionMode == PgpEncryptionMode.Require ? true : Encrypt ? false : OriginalDraftUsesPgp;
				var clear = message.Body!;

				if (pgp == null) {
					message.WriteTo (stream, cancellationToken);
					return;
				}

				using var protectedBody = ProtectDraftBody?.Invoke (pgp.Value, clear, cancellationToken) ?? throw new InvalidOperationException ("Cannot encrypt the draft.");

				try {
					message.Body = protectedBody;
					message.WriteTo (stream, cancellationToken);
				} finally {
					message.Body = clear;
				}

				return;
			}

			bool pgpEncrypt = EncryptionMode switch {
				PgpEncryptionMode.Require => true,
				PgpEncryptionMode.Automatic => EncryptWithOpenPgp,
				PgpEncryptionMode.Off when !EncryptWithOpenPgp => false,
				_ => throw new InvalidOperationException ("Conflicting OpenPGP encryption settings.")
			};

			if (pgpEncrypt || SignWithOpenPgp) {
				if (Sign || Encrypt)
					throw new InvalidOperationException ("OpenPGP protection cannot be combined with S/MIME.");

				var keys = pgpEncrypt ? GetRecipientKeys (message, pgpRecipientKeys) : null;
				var body = message.Body!;

				using var signed = SignWithOpenPgp ? pgpSigner?.Invoke (body, cancellationToken)
					?? throw new InvalidOperationException ("OpenPGP signing requires a personal signing key.") : null;
				using var encrypted = keys != null ? EncryptOpenPgp (signed ?? body, keys, cancellationToken) : null;

				message.Body = (MimeEntity?) encrypted ?? signed;

				try {
					message.WriteTo (stream, cancellationToken);
				} finally {
					message.Body = body;
				}

				return;
			}

			if (!Encrypt && !Sign) {
				message.WriteTo (stream, cancellationToken);
				return;
			}

			if (Encrypt && message.Bcc.Count != 0)
				throw new InvalidOperationException ("To protect blind recipients, send encrypted messages to Bcc recipients separately.");

			using var defaultContext = encryptionContext == null ? MailSecurity.CreateContext () : null;
			var context = encryptionContext ?? defaultContext!;
			var original = message.Body;

			try {
				if (Sign && Encrypt)
					message.SignAndEncrypt (context, DigestAlgorithm.Sha256, cancellationToken);
				else if (Sign)
					message.Sign (context, DigestAlgorithm.Sha256, cancellationToken);
				else
					message.Encrypt (context, cancellationToken);

				message.WriteTo (stream, cancellationToken);
			} catch (CertificateNotFoundException ex) {
				throw new InvalidOperationException ($"{ex.Mailbox.Address}: {ex.Message} Check your Windows email certificates.", ex);
			} catch (System.Security.Cryptography.CryptographicException ex) {
				throw new InvalidOperationException ("S/MIME failed: " + ex.Message, ex);
			} finally {
				if (message.Body != original) {
					message.Body?.Dispose ();
					message.Body = original;
				}
			}
		}

		/// <summary>
		/// Writes the current draft as an email message file without filing or queuing it.
		/// </summary>
		/// <remarks>
		/// An incomplete draft is valid. The destination is replaced only after serialization succeeds.
		/// </remarks>
		internal void ExportTo (string destination, CancellationToken cancellationToken)
		{
			var temp = Path.Combine (Path.GetDirectoryName (Path.GetFullPath (destination))!, Path.GetRandomFileName ());
			using var output = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);

			try {
				WriteTo (output, true, cancellationToken);
				output.Close ();
				cancellationToken.ThrowIfCancellationRequested ();
				File.Move (temp, destination, true);
			} catch {
				output.Close ();
				File.Delete (temp);
				throw;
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
		/// <param name="cancellationToken">Cancellation token for preparing the message.</param>
		/// <param name="scheduled">Earliest submission instant, or null to send immediately. Ignored for drafts.</param>
		/// <param name="target">Original membership for a reply or reply-all, independent of the selected sending account.</param>
		/// <param name="previous">Exact draft revision superseded only if the new message commits.</param>
		/// <param name="pgpSigner">One-submission OpenPGP signer, required only when queuing OpenPGP-signed mail.</param>
		/// <param name="pgpRecipientKeys">One-submission mapping of parsed From, To and Cc mailbox addresses to approved OpenPGP encryption keys.</param>
		/// <returns>The newly committed local Drafts or Outbox membership.</returns>
		/// <exception cref="FormatException">
		/// Required filing or address information is missing or invalid, or the scheduled time has passed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Preparation was canceled before the durable handoff.
		/// </exception>
		internal ArchiveRow Save (LocalStore store, bool draft, string spoolDirectory, CancellationToken cancellationToken, DateTimeOffset? scheduled = null,
			ReplyTarget? target = null, DraftRevision? previous = null, Func<MimeEntity, CancellationToken, MultipartSigned>? pgpSigner = null,
			IReadOnlyDictionary<string, PgpPublicKey>? pgpRecipientKeys = null)
		{
			var folder = FilingFolder.For (Account, draft);

			Directory.CreateDirectory (spoolDirectory);

			// The archive accepts an input stream. Spool privately rather than buffering large attachments in RAM.
			using var spool = new FileStream (Path.Combine (spoolDirectory, Path.GetRandomFileName ()),
				FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.SequentialScan);

			WriteTo (spool, draft, cancellationToken, pgpSigner: pgpSigner, pgpRecipientKeys: pgpRecipientKeys);

			cancellationToken.ThrowIfCancellationRequested ();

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
