// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// The plain text covered by an inline OpenPGP block, separate from any surrounding unprotected text.
	/// </summary>
	internal sealed record InlinePgpText (string Text, IReadOnlyList<ReaderSignature> Signatures, string Before, string After);

	/// <summary>
	/// An armored block in the message's plain-text body, located before charset conversion or flowed-text processing.
	/// </summary>
	/// <remarks>
	/// Owns the transfer-decoded snapshot. Only the first complete message is processed; other blocks
	/// and gaps remain outside its protection.
	/// </remarks>
	internal sealed class InlineOpenPgp : IDisposable
	{
		const int MaxTextBytes = 16 * 1024 * 1024;
		static readonly OpenPgpScanOptions Options = new OpenPgpScanOptions { MaxDecodedBytes = MaxTextBytes, MaxOutputBytes = MaxTextBytes };
		static readonly OpenPgpScanOptions Detection = new OpenPgpScanOptions { Storage = OpenPgpScanStorage.DetectionOnly, MaxDecodedBytes = MaxTextBytes };
		readonly OpenPgpDocument document;
		readonly OpenPgpBlock block;
		readonly OpenPgpMessageInfo? info;
		readonly Encoding encoding;

		InlineOpenPgp (OpenPgpDocument document, OpenPgpBlock block, Encoding? charset, CancellationToken token)
		{
			this.document = document;
			this.block = block;
			encoding = charset == null || charset.CodePage == Encoding.ASCII.CodePage ? Encoding.UTF8 : charset;

			if (block.Kind == OpenPgpBlockKind.Message) {
				try {
					info = block.InspectMessage (token);
				} catch (Exception ex) when (IsInvalidMessage (ex)) {
					// Keep the original armor visible with a warning instead of selecting unrelated HTML.
					info = null;
				}
			}
		}

		/// <summary>
		/// Gets whether displaying the text requires an explicit unlock.
		/// </summary>
		internal bool IsEncrypted => info?.Kind == OpenPgpMessageKind.Encrypted;

		/// <summary>
		/// Gets the visible recipient key IDs from the encrypted packets, not the message headers.
		/// </summary>
		internal IReadOnlyList<long> RecipientKeyIds => info?.RecipientKeyIds ?? [];

		static bool IsInvalidMessage (Exception ex) => ex is FormatException or IOException or InvalidDataException or ArgumentException or
			PgpException or NotSupportedException or InvalidOperationException or ArithmeticException;

		static TextPart? PlainBody (MimeEntity? entity, CancellationToken token)
		{
			while (entity != null && !entity.IsAttachment) {
				token.ThrowIfCancellationRequested ();

				switch (entity) {
				case MultipartSigned or MultipartEncrypted:
					return null;
				case MultipartRelated related:
					entity = related.Root;
					break;
				case MultipartAlternative alternatives:
					for (int i = alternatives.Count - 1; i >= 0; i--) {
						if (PlainBody (alternatives[i], token) is { } text)
							return text;
					}
					return null;
				case Multipart mixed:
					entity = mixed.FirstOrDefault (p => !p.IsAttachment && p is TextPart or Multipart);
					break;
				default:
					return entity is TextPart { IsPlain: true, FileName: null } plain ? plain : null;
				}
			}

			return null;
		}

		/// <summary>
		/// Detects a complete inline message in the primary body, never in attached mail, HTML, or a later mixed sibling.
		/// </summary>
		/// <returns>A caller-owned snapshot, or null if no inline message was found.</returns>
		internal static InlineOpenPgp? Find (MimeMessage message, CancellationToken token)
		{
			var plain = PlainBody (message.Body, token);

			if (plain?.Content is not { Stream.Length: <= MaxTextBytes })
				return null;

			// Ordinary mail should not allocate a second copy of the entire plain-text alternative.
			using var scan = plain.ScanOpenPgp (Detection, token);

			if (!scan.Any (IsMessage))
				return null;

			var charset = plain.ContentType.CharsetEncoding;

			return Select (plain.ScanOpenPgp (Options, token), charset, token);
		}

		static bool IsMessage (OpenPgpBlock block) => block.Status == OpenPgpBlockStatus.Complete &&
			block.Kind is OpenPgpBlockKind.Message or OpenPgpBlockKind.SignedMessage;

		static InlineOpenPgp Select (OpenPgpDocument document, Encoding? charset, CancellationToken token)
		{
			try {
				var block = document.FirstOrDefault (IsMessage) ?? throw new InvalidDataException ("The inline OpenPGP message changed during scanning.");

				return new InlineOpenPgp (document, block, charset, token);
			} catch {
				document.Dispose ();
				throw;
			}
		}

		string ReadText (long offset, long length)
		{
			if (length == 0)
				return "";

			using var stream = document.OpenRead (offset, length);
			using var reader = new StreamReader (stream, encoding, detectEncodingFromByteOrderMarks: false);

			return reader.ReadToEnd ();
		}

		InlinePgpText Result (string text, IReadOnlyList<ReaderSignature> signatures)
		{
			long end = block.Offset + block.Length;
			var before = ReadText (0, block.Offset);
			var after = ReadText (end, document.Length - end);

			bool outside = !string.IsNullOrWhiteSpace (before) || !string.IsNullOrWhiteSpace (after);
			var scoped = signatures.Select (s => s with { Inline = true, HasUnsignedText = outside }).ToArray ();

			return new InlinePgpText (text, scoped, before, after);
		}

		string UnverifiedText (CancellationToken token)
		{
			// VerifyTo produces no payload for a damaged signature packet. Recover only display text,
			// never verification input, from the original cleartext armor.
			if (block.Kind == OpenPgpBlockKind.SignedMessage) {
				try {
					using var stream = new BufferedStream (block.OpenRead ());
					using var armor = new ArmoredInputStream (stream);
					using var text = new MemoryStream ();

					while (armor.IsClearText ()) {
						token.ThrowIfCancellationRequested ();
						int c = armor.ReadByte ();

						if (c < 0)
							break;
						if (!armor.IsClearText ())
							return encoding.GetString (text.GetBuffer (), 0, (int) text.Length).TrimEnd ('\r', '\n');

						text.WriteByte ((byte) c);
					}
				} catch (IOException) {
					// The framing itself is damaged. Show the original block.
				}
			}

			return ReadText (block.Offset, block.Length);
		}

		/// <summary>
		/// Checks the signed payload offline and displays the exact bytes extracted by MimeKit, never an HTML alternative.
		/// </summary>
		internal InlinePgpText ReadSigned (MimeMessage message, OpenPgpKeyStore keys, CancellationToken token)
		{
			try {
				using var context = OfflineOpenPgpContext.ForReading (message, keys, token);

				return ReadSigned (context, token);
			} catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException or IOException or InvalidDataException or PgpException) {
				return Result (UnverifiedText (token), [new ReaderSignature (SignatureMark.Warning, "Cannot read the local OpenPGP public keys.")]);
			}
		}

		InlinePgpText ReadSigned (OfflineOpenPgpContext context, CancellationToken token)
		{
			if (block.Kind == OpenPgpBlockKind.Message && info?.Kind != OpenPgpMessageKind.Signed)
				return Result (ReadText (block.Offset, block.Length), [new ReaderSignature (SignatureMark.Warning, "Malformed or unsupported inline OpenPGP message.")]);

			using var clear = new MemoryStream ();
			DigitalSignatureCollection signatures;

			try {
				signatures = block.VerifyTo (context, clear, token);
			} catch (Exception ex) when (IsInvalidMessage (ex)) {
				return Result (UnverifiedText (token), [new ReaderSignature (SignatureMark.Warning, "Cannot verify: malformed or unsupported OpenPGP signature.")]);
			}

			return Result (encoding.GetString (clear.GetBuffer (), 0, (int) clear.Length), IncomingOpenPgpSignature.CheckSignatures (signatures, context, token));
		}

		/// <summary>
		/// Decrypts literal data as plain text, not a MIME entity. No output is displayed before the integrity check succeeds.
		/// </summary>
		internal InlinePgpText Decrypt (OfflineOpenPgpContext context, CancellationToken token)
		{
			using var clear = new MemoryStream ();
			var embedded = block.DecryptTo (context, clear, token);
			var signatures = IncomingOpenPgpSignature.CheckSignatures (embedded, context, token);

			clear.Position = 0;
			using var scan = OpenPgpDocument.Scan (clear, Detection, token);

			if (scan is [{ Kind: OpenPgpBlockKind.SignedMessage, Status: OpenPgpBlockStatus.Complete }]) {
				clear.Position = 0;
				using var signed = Select (OpenPgpDocument.Scan (clear, Options, token), encoding, token);
				var inner = signed.ReadSigned (context, token);

				if (string.IsNullOrWhiteSpace (inner.Before) && string.IsNullOrWhiteSpace (inner.After))
					return Result (inner.Text, [..signatures, ..inner.Signatures]);
			}

			return Result (encoding.GetString (clear.GetBuffer (), 0, (int) clear.Length), signatures);
		}

		/// <summary>
		/// Releases the decoded snapshot without closing the original message or its source.
		/// </summary>
		public void Dispose () => document.Dispose ();
	}
}
