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
	/// The display text of an inline OpenPGP block, separate from any surrounding unprotected text.
	/// </summary>
	/// <remarks>
	/// The block may contain unverified text recovered for display after a failed check.
	/// Consult the findings before treating any of the text as signed.
	/// </remarks>
	/// <param name="Text">The decoded payload, recovered cleartext or original armor when decoding fails.</param>
	/// <param name="Signatures">The findings for this block only, empty for unsigned decrypted text.</param>
	/// <param name="Before">The unprotected portion of the plain-text part preceding the block.</param>
	/// <param name="After">The unprotected portion of the plain-text part following the block.</param>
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

		InlineOpenPgp (OpenPgpDocument document, OpenPgpBlock block, Encoding? charset, CancellationToken cancellationToken)
		{
			this.document = document;
			this.block = block;
			encoding = charset == null || charset.CodePage == Encoding.ASCII.CodePage ? Encoding.UTF8 : charset;

			if (block.Kind == OpenPgpBlockKind.Message) {
				try {
					info = block.InspectMessage (cancellationToken);
				} catch (Exception ex) when (IsInvalidMessage (ex)) {
					// Keep the original armor visible with a warning instead of selecting unrelated HTML.
					info = null;
				}
			}
		}

		/// <summary>
		/// Gets whether displaying the text requires an explicit unlock.
		/// </summary>
		/// <value><see langword="true"/> only if inspection identified an encrypted message.</value>
		internal bool IsEncrypted => info?.Kind == OpenPgpMessageKind.Encrypted;

		/// <summary>
		/// Gets the visible recipient key IDs from the encrypted packets, not the message headers.
		/// </summary>
		/// <value>The key IDs available from packet inspection, or an empty list when none are available.</value>
		internal IReadOnlyList<long> RecipientKeyIds => info?.RecipientKeyIds ?? [];

		static bool IsInvalidMessage (Exception ex) => ex is FormatException or IOException or InvalidDataException or ArgumentException or
			PgpException or NotSupportedException or InvalidOperationException or ArithmeticException;

		/// <summary>
		/// Identifies the plain alternative eligible for inline OpenPGP inspection without reading its bytes.
		/// </summary>
		internal static TextPart? PlainBody (MimeEntity? entity, CancellationToken cancellationToken)
		{
			while (entity != null && !entity.IsAttachment) {
				cancellationToken.ThrowIfCancellationRequested ();

				switch (entity) {
				case MultipartSigned or MultipartEncrypted:
					return null;
				case MultipartRelated related:
					entity = related.Root;
					break;
				case MultipartAlternative alternatives:
					for (int i = alternatives.Count - 1; i >= 0; i--) {
						if (PlainBody (alternatives[i], cancellationToken) is { } text)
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
		/// <remarks>
		/// The first scan detects armor without retaining a copy. A second scan captures the block and its
		/// surrounding text only if a complete message was found. Dispose the result after reading it.
		/// </remarks>
		/// <param name="message">The caller-owned message to inspect without changing its MIME structure.</param>
		/// <param name="cancellationToken">A token for canceling body selection and scanning.</param>
		/// <returns>A caller-owned snapshot, or <see langword="null"/> if the source exceeds 16 MiB or no eligible block is found.</returns>
		/// <exception cref="InvalidDataException">
		/// The decoded content exceeds a scan limit or the block disappears between scans.
		/// </exception>
		/// <exception cref="IOException">
		/// The plain-text part could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Body selection or scanning was canceled.
		/// </exception>
		internal static InlineOpenPgp? Find (MimeMessage message, CancellationToken cancellationToken)
		{
			var plain = PlainBody (message.Body, cancellationToken);

			if (plain?.Content is not { Stream.Length: <= MaxTextBytes })
				return null;

			// Ordinary mail should not allocate a second copy of the entire plain-text alternative.
			using var scan = plain.ScanOpenPgp (Detection, cancellationToken);

			if (!scan.Any (IsMessage))
				return null;

			var charset = plain.ContentType.CharsetEncoding;

			return Select (plain.ScanOpenPgp (Options, cancellationToken), charset, cancellationToken);
		}

		static bool IsMessage (OpenPgpBlock block) => block.Status == OpenPgpBlockStatus.Complete &&
			block.Kind is OpenPgpBlockKind.Message or OpenPgpBlockKind.SignedMessage;

		static InlineOpenPgp Select (OpenPgpDocument document, Encoding? charset, CancellationToken cancellationToken)
		{
			try {
				var block = document.FirstOrDefault (IsMessage) ?? throw new InvalidDataException ("The inline OpenPGP message changed during scanning.");

				return new InlineOpenPgp (document, block, charset, cancellationToken);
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

		string UnverifiedText (CancellationToken cancellationToken)
		{
			// VerifyTo produces no payload for a damaged signature packet. Recover only display text,
			// never verification input, from the original cleartext armor.
			if (block.Kind == OpenPgpBlockKind.SignedMessage) {
				try {
					using var stream = new BufferedStream (block.OpenRead ());
					using var armor = new ArmoredInputStream (stream);
					using var text = new MemoryStream ();

					while (armor.IsClearText ()) {
						cancellationToken.ThrowIfCancellationRequested ();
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
		/// Checks the signed payload offline and decodes it for display without substituting an HTML alternative.
		/// </summary>
		/// <remarks>
		/// If the keys are unavailable or the signature cannot be processed, the reader can still show
		/// recovered cleartext or the original armor with a warning.
		/// </remarks>
		/// <param name="message">The original message supplying the From address for identity checks.</param>
		/// <param name="keys">The local store of public certificates and mailbox decisions.</param>
		/// <param name="cancellationToken">A token for canceling key loading, verification or text recovery.</param>
		/// <returns>The display text, signature findings and any text outside the block.</returns>
		/// <exception cref="OperationCanceledException">
		/// The read or signature check was canceled.
		/// </exception>
		internal InlinePgpText ReadSigned (MimeMessage message, OpenPgpKeyStore keys, CancellationToken cancellationToken)
		{
			try {
				using var context = OfflineOpenPgpContext.ForReading (message, keys, cancellationToken);

				return ReadSigned (context, cancellationToken);
			} catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException or IOException or InvalidDataException or PgpException) {
				return Result (UnverifiedText (cancellationToken), [new ReaderSignature (SignatureMark.Warning, "Cannot read the local OpenPGP public keys.")]);
			}
		}

		InlinePgpText ReadSigned (OfflineOpenPgpContext context, CancellationToken cancellationToken)
		{
			if (block.Kind == OpenPgpBlockKind.Message && info?.Kind != OpenPgpMessageKind.Signed)
				return Result (ReadText (block.Offset, block.Length), [new ReaderSignature (SignatureMark.Warning, "Malformed or unsupported inline OpenPGP message.")]);

			using var clear = new MemoryStream ();
			DigitalSignatureCollection signatures;

			try {
				signatures = block.VerifyTo (context, clear, cancellationToken);
			} catch (Exception ex) when (IsInvalidMessage (ex)) {
				return Result (UnverifiedText (cancellationToken), [new ReaderSignature (SignatureMark.Warning, "Cannot verify: malformed or unsupported OpenPGP signature.")]);
			}

			return Result (encoding.GetString (clear.GetBuffer (), 0, (int) clear.Length), IncomingOpenPgpSignature.CheckSignatures (signatures, context, cancellationToken));
		}

		/// <summary>
		/// Decrypts literal data as plain text, not a MIME entity. No output is displayed before the integrity check succeeds.
		/// </summary>
		/// <remarks>
		/// If a single cleartext-signed block fills the decrypted text apart from whitespace, its findings
		/// are combined with any embedded signatures. Otherwise the entire decrypted text is retained.
		/// </remarks>
		/// <param name="context">The caller-owned context with the recipient's personal key and passphrase callback.</param>
		/// <param name="cancellationToken">A token for canceling decryption and signature checks.</param>
		/// <returns>The decrypted text and signature findings, separate from the original unencrypted surroundings.</returns>
		/// <exception cref="InvalidOperationException">
		/// The selected block is not an encrypted message.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The decoded snapshot has been disposed.
		/// </exception>
		/// <exception cref="PrivateKeyNotFoundException">
		/// The supplied personal key ring has no matching private key.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// The passphrase attempts did not unlock the personal key.
		/// </exception>
		/// <exception cref="PgpException">
		/// Decryption or integrity validation failed.
		/// </exception>
		/// <exception cref="FormatException">
		/// The encrypted message or its signature packets are malformed.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The message uses nested compression or the context cannot supply a requested passphrase.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A decoded or expanded payload exceeds the configured limits.
		/// </exception>
		/// <exception cref="IOException">
		/// The OpenPGP packet stream could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Decryption or signature checking was canceled.
		/// </exception>
		internal InlinePgpText Decrypt (OfflineOpenPgpContext context, CancellationToken cancellationToken)
		{
			using var clear = new MemoryStream ();
			var embedded = block.DecryptTo (context, clear, cancellationToken);
			var signatures = IncomingOpenPgpSignature.CheckSignatures (embedded, context, cancellationToken);

			clear.Position = 0;
			using var scan = OpenPgpDocument.Scan (clear, Detection, cancellationToken);

			if (scan is [{ Kind: OpenPgpBlockKind.SignedMessage, Status: OpenPgpBlockStatus.Complete }]) {
				clear.Position = 0;
				using var signed = Select (OpenPgpDocument.Scan (clear, Options, cancellationToken), encoding, cancellationToken);
				var inner = signed.ReadSigned (context, cancellationToken);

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
