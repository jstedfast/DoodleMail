// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Security.Cryptography;
using MailKit;
using MailKit.Search;
using MimeKit;

namespace DoodleMail.Desktop {
	internal static partial class AccountSignIn
	{
		/// <summary>
		/// Names the MIME header that carries the local email ID on a filing copy across IMAP retries.
		/// </summary>
		internal const string FilingHeader = "X-DoodleMail-Filing-Id";

		/// <summary>
		/// Removes only the qualified draft UID. Without UIDPLUS, leaves that UID marked deleted rather than expunging other mail.
		/// </summary>
		/// <remarks>
		/// The caller owns the client. A stale generation or absent UID requires no further cleanup.
		/// </remarks>
		/// <param name="folder">The mailbox that held the previous draft.</param>
		/// <param name="uid">The draft's APPENDUID, including the mailbox UIDVALIDITY.</param>
		/// <param name="supportsUidExpunge">Checks whether the current session allows expunging just this UID.</param>
		/// <param name="cancellationToken">Cancels mailbox operations without undoing a deletion already recorded by the server.</param>
		/// <returns>A task that completes after verifying deletion or determining the UID no longer applies.</returns>
		/// <exception cref="InvalidOperationException">
		/// The mailbox disallows deletion or the server still reports the draft without the expected deletion result.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cleanup was canceled.
		/// </exception>
		internal static async Task DeleteDraftAsync (IMailFolder folder, UniqueId uid, Func<bool> supportsUidExpunge, CancellationToken cancellationToken)
		{
			var access = await folder.OpenAsync (FolderAccess.ReadWrite, cancellationToken).ConfigureAwait (false);

			if (uid.Validity == 0 || folder.UidValidity != uid.Validity)
				return;

			if (access != FolderAccess.ReadWrite || !folder.PermanentFlags.HasFlag (MessageFlags.Deleted))
				throw new InvalidOperationException ("The old Drafts mailbox does not allow deleting messages.");

			await folder.AddFlagsAsync (uid, MessageFlags.Deleted, true, cancellationToken).ConfigureAwait (false);

			if (folder.UidValidity != uid.Validity)
				return;

			bool expunge = supportsUidExpunge ();

			if (expunge)
				await folder.ExpungeAsync (new[] { uid }, cancellationToken).ConfigureAwait (false);

			if (folder.UidValidity != uid.Validity)
				return;

			var rows = await folder.FetchAsync (new[] { uid }, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, cancellationToken).ConfigureAwait (false);
			var remaining = rows.FirstOrDefault (row => row.UniqueId.Id == uid.Id);

			if (remaining != null && folder.UidValidity == uid.Validity && (expunge || remaining.Flags?.HasFlag (MessageFlags.Deleted) != true))
				throw new InvalidOperationException ("The old Drafts mailbox did not confirm deletion of the captured UID.");
		}

		static byte[] FilingDigest (MimeMessage message, CancellationToken cancellationToken)
		{
			using var sha = SHA256.Create ();
			using var stream = new CryptoStream (Stream.Null, sha, CryptoStreamMode.Write);

			var options = FormatOptions.Default.Clone ();
			options.NewLineFormat = NewLineFormat.Dos;
			options.EnsureNewLine = true;

			message.WriteTo (options, stream, cancellationToken);
			stream.FlushFinalBlock ();

			return sha.Hash!;
		}

		/// <summary>
		/// Files a new draft and returns only a server-issued APPENDUID as evidence for later deletion.
		/// </summary>
		/// <remarks>
		/// Only an interrupted attempt needs a search. A matching marker alone does not establish that a replacement exists;
		/// verify the complete filing copy before releasing its predecessor. A retry match never supplies a deletion UID.
		/// </remarks>
		/// <param name="folder">The Drafts mailbox on the caller's authenticated session.</param>
		/// <param name="message">The caller's filing copy, whose filing header is set in place.</param>
		/// <param name="emailId">The stable local identifier for this version of the draft.</param>
		/// <param name="retry">True to check for a previously appended, nondeleted copy before uploading.</param>
		/// <param name="cancellationToken">Cancels the search, comparison or append.</param>
		/// <returns>The UID assigned by APPEND, or null for a recovered copy or a server that supplied no UID.</returns>
		/// <exception cref="OperationCanceledException">
		/// Filing was canceled. The server may already have accepted the draft.
		/// </exception>
		internal static async Task<UniqueId?> AppendDraftAsync (IMailFolder folder, MimeMessage message, Guid emailId, bool retry, CancellationToken cancellationToken)
		{
			string marker = emailId.ToString ("N");

			message.Headers.Replace (FilingHeader, marker);

			if (retry) {
				await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

				var matches = await folder.SearchAsync (SearchQuery.NotDeleted.And (SearchQuery.HeaderContains (FilingHeader, marker)), cancellationToken).ConfigureAwait (false);
				byte[]? expected = null;

				foreach (var uid in matches) {
					using var candidate = await folder.GetMessageAsync (uid, cancellationToken).ConfigureAwait (false);

					expected ??= FilingDigest (message, cancellationToken);

					if (candidate.Headers[FilingHeader] == marker && FilingDigest (candidate, cancellationToken).AsSpan ().SequenceEqual (expected))
						return null;
				}
			}

			return await folder.AppendAsync (new AppendRequest (message, MessageFlags.Draft | MessageFlags.Seen), cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Adds the answered flag to the original UID without replacing any other flags.
		/// </summary>
		/// <remarks>
		/// The caller owns the connection. Replaying a completed write is safe; a changed UIDVALIDITY
		/// or expunged original is terminal and must not trigger a search for a different message.
		/// </remarks>
		/// <param name="folder">The original folder on the source account.</param>
		/// <param name="uid">The original UID qualified with its saved mailbox generation.</param>
		/// <param name="cancellationToken">Cancels mailbox access.</param>
		/// <returns>True if the original exists and is answered; false if the captured membership is gone.</returns>
		/// <exception cref="InvalidOperationException">
		/// The original is not already answered and the mailbox does not allow saving that flag.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The mailbox check or flag update was canceled.
		/// </exception>
		internal static async Task<bool> MarkAnsweredAsync (IMailFolder folder, UniqueId uid, CancellationToken cancellationToken)
		{
			var access = await folder.OpenAsync (FolderAccess.ReadWrite, cancellationToken).ConfigureAwait (false);

			if (uid.Validity == 0 || folder.UidValidity != uid.Validity)
				return false;

			var rows = await folder.FetchAsync (new[] { uid }, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, cancellationToken).ConfigureAwait (false);
			var original = rows.FirstOrDefault (row => row.UniqueId.Id == uid.Id);

			if (original == null || folder.UidValidity != uid.Validity)
				return false;

			if ((original.Flags & MessageFlags.Answered) == MessageFlags.Answered)
				return true;

			if (access != FolderAccess.ReadWrite || !folder.PermanentFlags.HasFlag (MessageFlags.Answered))
				throw new InvalidOperationException ("The source folder does not allow saving the answered flag.");

			await folder.AddFlagsAsync (uid, MessageFlags.Answered, true, cancellationToken).ConfigureAwait (false);

			return true;
		}

		/// <summary>
		/// Appends a filing copy unless the mailbox already contains its exact filing marker.
		/// </summary>
		/// <remarks>
		/// IMAP HEADER search matches substrings, so candidate headers are checked before skipping APPEND.
		/// Only the filing copy receives the marker; both draft and sent copies are marked seen.
		/// </remarks>
		/// <param name="folder">Destination folder on an authenticated IMAP connection.</param>
		/// <param name="filingCopy">MIME copy whose headers may be modified.</param>
		/// <param name="emailId">Local message identifier shared across filing attempts.</param>
		/// <param name="draft">Whether to also set the draft flag.</param>
		/// <param name="cancellationToken">Cancellation token for mailbox operations.</param>
		/// <returns>A task that completes when the copy exists in the mailbox.</returns>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		internal static async Task AppendCopyAsync (IMailFolder folder, MimeMessage filingCopy, Guid emailId, bool draft, CancellationToken cancellationToken)
		{
			var marker = emailId.ToString ("N");

			await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

			var matches = await folder.SearchAsync (SearchQuery.HeaderContains (FilingHeader, marker), cancellationToken).ConfigureAwait (false);

			// IMAP HEADER is a substring search. Confirm the actual value before suppressing APPEND.
			foreach (var uid in matches) {
				var headers = await folder.GetHeadersAsync (uid, cancellationToken).ConfigureAwait (false);
				if (headers.Any (h => h.Field.Equals (FilingHeader, StringComparison.OrdinalIgnoreCase) && h.Value == marker))
					return;
			}

			// The caller loads this copy exclusively for filing; the archived and SMTP versions remain untouched.
			filingCopy.Headers.Replace (FilingHeader, marker);

			var flags = draft ? MessageFlags.Seen | MessageFlags.Draft : MessageFlags.Seen;

			await folder.AppendAsync (new AppendRequest (filingCopy, flags), cancellationToken).ConfigureAwait (false);
		}
	}
}
