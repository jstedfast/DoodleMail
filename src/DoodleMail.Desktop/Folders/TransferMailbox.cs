// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;
using MimeKit.IO;
using MimeKit.IO.Filters;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Captures one occurrence, not a MIME Message-Id or a search position. Local rows
	/// carry their archive identity; Gmail occurrences carry their account-local X-GM-MSGID.
	/// </summary>
	internal sealed record TransferMessage (UniqueId Uid, Guid? EmailId = null, ulong? GmailId = null, ulong? ModSeq = null);

	/// <summary>
	/// Binds a cross-store transfer to a selected mailbox and its original generation.
	/// </summary>
	/// <remarks>
	/// The serialized folder queue owns both clients. The destination uses a separate
	/// session so verifying APPEND cannot silently change the source selection.
	/// </remarks>
	internal sealed class TransferMailbox
	{
		readonly TransferLocation location;
		readonly IMailFolder folder;
		readonly IImapClient? client;
		readonly ImapTransferFolder? binding;
		readonly OfflineMailStore? store;
		readonly ImapReplicaPage? selection;
		uint lastAppend;

		/// <summary>
		/// Binds the original local handle, not another folder with the same display name.
		/// </summary>
		internal TransferMailbox (LocalFolder folder)
		{
			this.folder = folder;
			location = new TransferLocation (null, ((IMailFolder) folder).Id!, folder.FullName, folder.UidValidity);
		}

		TransferMailbox (IImapClient client, IMailFolder folder, OfflineMailStore store, ImapTransferFolder binding, ImapReplicaPage? selection)
		{
			this.client = client;
			this.folder = folder;
			this.store = store;
			this.binding = binding;
			this.selection = selection;
			location = new TransferLocation (binding.Account, binding.Key.ToString ("N"), binding.Name, binding.Validity);
		}

		/// <summary>
		/// Selects the exact replica mailbox on its authenticated client. A null page
		/// binds a destination; source pages must still describe the captured inventory.
		/// </summary>
		internal static async Task<TransferMailbox> OpenAsync (IImapClient client, OfflineMailStore store, ImapTransferFolder binding,
			ImapReplicaPage? selection, bool move, CancellationToken stop)
		{
			if (!store.IsImapTransferCurrent (binding, selection))
				throw new MailboxPositionsChangedException ();

			var folder = await client.GetFolderAsync (binding.Name, stop).ConfigureAwait (false);
			var endpoint = new TransferMailbox (client, folder, store, binding, selection);
			var access = selection != null && move ? FolderAccess.ReadWrite : FolderAccess.ReadOnly;

			await folder.OpenAsync (access, stop).ConfigureAwait (false);
			endpoint.Check (selection == null, move);

			return endpoint;
		}

		/// <summary>
		/// Maps the selected representative keys back to their exact occurrences.
		/// Pending edits must settle before a move could strand them on a retired UID.
		/// </summary>
		internal static TransferMessage[] Resolve (ImapTransferFolder source, ImapReplicaPage page, Guid[] keys)
		{
			if (!page.IsCurrent || !page.IsComplete || page.Incarnation != source.Incarnation || keys.Length == 0 ||
				keys.Length != page.Messages.Count || keys.Distinct ().Count () != keys.Length)
				throw new MailboxPositionsChangedException ();

			var items = new TransferMessage[keys.Length];

			for (int i = 0; i < keys.Length; i++) {
				var message = page.Messages[i];
				var member = message.Memberships.SingleOrDefault (item => item.Key == keys[i]);

				if (member == null || member.FolderKey != source.Key || member.UniqueId.Validity != source.Validity ||
					!member.UniqueId.IsValid || member.HasPendingEdits || source.Gmail != message.GmailMessageId.HasValue)
					throw new MailboxPositionsChangedException ();

				items[i] = new TransferMessage (member.UniqueId, GmailId: message.GmailMessageId, ModSeq: member.ModSeq);
			}

			return items;
		}

		/// <summary>
		/// Allows only verifiable APPEND destinations, targeted ordinary removal or
		/// removal of a single Gmail Inbox/user label. All Mail is copy-only as a source.
		/// </summary>
		internal static bool Eligible (ImapTransferFolder endpoint, bool destination, bool move)
		{
			if (endpoint.Validity == 0 || destination && !endpoint.UidPlus)
				return false;

			if (!endpoint.Gmail)
				return destination || !move || endpoint.UidPlus;

			return endpoint.Label == "\\Inbox" || endpoint.Label == "\\AllMail" && !destination && !move ||
				endpoint.Label is { } label && label == endpoint.Name && OfflineMailStore.IsGmailUserLabel (label);
		}

		void Check (bool destination, bool move)
		{
			if (!folder.Exists || !folder.IsOpen || folder.FullName != location.Name || folder.UidValidity != location.Validity ||
				(folder.Attributes & (FolderAttributes.NonExistent | FolderAttributes.NoSelect)) != 0 ||
				(!destination && move && folder.Access != FolderAccess.ReadWrite))
				throw new MailboxPositionsChangedException ();

			if (folder is LocalFolder local) {
				if (folder.Id != location.Key || local.Id == LocalMailbox.Outbox && (destination || move))
					throw new MailboxPositionsChangedException ();
				return;
			}

			if (binding == null || client == null || store == null || !Eligible (binding, destination, move) ||
				!store.IsImapTransferCurrent (binding, selection) || binding.Gmail != client.Capabilities.Contains (ImapCapability.GMailExt1) ||
				binding.MailboxId != null && (!client.Capabilities.Contains (ImapCapability.ObjectID) || folder.Id != binding.MailboxId) ||
				(destination || move && !binding.Gmail) && !client.Capabilities.Contains (ImapCapability.UidPlus) ||
				destination && (folder.Attributes & FolderAttributes.Drafts) != 0 ||
				!destination && move && !binding.Gmail && (folder.PermanentFlags & MessageFlags.Deleted) == 0)
				throw new MailboxPositionsChangedException ();

			if (binding.Gmail && ((folder.Attributes & (FolderAttributes.Trash | FolderAttributes.Drafts | FolderAttributes.Sent |
				FolderAttributes.Junk | FolderAttributes.Archive | FolderAttributes.Flagged | FolderAttributes.Important)) != 0 ||
				((folder.Attributes & FolderAttributes.All) != 0) != (binding.Label == "\\AllMail")))
				throw new MailboxPositionsChangedException ();
		}

		async Task<IMessageSummary> ReadAsync (UniqueId uid, bool deleted, CancellationToken stop)
		{
			var fields = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Size;

			if (folder is LocalFolder)
				fields |= MessageSummaryItems.EmailId;

			if (binding?.Gmail == true)
				fields |= MessageSummaryItems.GMailMessageId | MessageSummaryItems.GMailLabels;

			if (client != null && folder.Supports (FolderFeature.ModSequences))
				fields |= MessageSummaryItems.ModSeq;

			var rows = await folder.FetchAsync ([uid], fields, stop).ConfigureAwait (false);

			if (rows is not [var row] || row.UniqueId.Validity != uid.Validity || row.UniqueId.Id != uid.Id ||
				folder.UidValidity != uid.Validity || (row.Fields & fields) != fields || row.Size == null || row.InternalDate == null ||
				row.Flags == null || row.Flags.Value.HasFlag (MessageFlags.Deleted) != deleted ||
				binding is { Gmail: true } gmail && (row.GMailMessageId is null or 0 || row.GMailLabels == null ||
					gmail.Label != "\\AllMail" && !row.GMailLabels.Contains (gmail.Label!, StringComparer.Ordinal)))
				throw new MailboxPositionsChangedException ();

			return row;
		}

		/// <summary>
		/// Transfers exactly one membership. The journal is claimed before APPEND and
		/// the delivered UID and message bytes are checked before any removal.
		/// </summary>
		/// <remarks>
		/// Failure or cancellation leaves the last checkpoint available for review.
		/// Neither this method nor restart retries a partly executed command.
		/// </remarks>
		internal async Task TransferAsync (TransferMailbox destination, TransferMessage item, bool move, TransferJournal journal,
			int completed, int total, CancellationToken stop)
		{
			stop.ThrowIfCancellationRequested ();

			if (location.Account == destination.location.Account || item.Uid.Validity != location.Validity || !item.Uid.IsValid ||
				client != null && (selection == null || client == destination.client) || destination.selection != null)
				throw new MailboxPositionsChangedException ();

			if (folder is LocalFolder && (!folder.IsOpen || move && folder.Access != FolderAccess.ReadWrite))
				await folder.OpenAsync (move ? FolderAccess.ReadWrite : FolderAccess.ReadOnly, stop).ConfigureAwait (false);

			if (destination.folder is LocalFolder)
				await destination.folder.OpenAsync (FolderAccess.ReadWrite, stop).ConfigureAwait (false);

			Check (false, move);
			destination.Check (true, move);

			var row = await ReadAsync (item.Uid, false, stop).ConfigureAwait (false);
			var claim = new TransferReceipt (location, item.Uid.Id, destination.location, move, completed, total);
			UniqueId uid;

			if (item.GmailId != row.GMailMessageId || item.ModSeq.HasValue && item.ModSeq != row.ModSeq ||
				item.EmailId.HasValue && item.EmailId.Value.ToString ("N") != row.EmailId)
				throw new MailboxPositionsChangedException ();

			using (var original = await folder.GetStreamAsync (item.Uid, stop).ConfigureAwait (false)) {
				if (original.Length != row.Size)
					throw new MailboxPositionsChangedException ();

				Check (false, move);
				uid = await destination.AppendAsync (original, row, journal, claim, stop).ConfigureAwait (false);
				await destination.VerifyAsync (uid, original, move, stop).ConfigureAwait (false);
			}

			if (move) {
				var current = await ReadAsync (item.Uid, false, stop).ConfigureAwait (false);

				if (current.EmailId != row.EmailId || current.GMailMessageId != row.GMailMessageId ||
					current.ModSeq != row.ModSeq || current.Flags != row.Flags)
					throw new MailboxPositionsChangedException ();

				await destination.ReadAsync (uid, false, stop).ConfigureAwait (false);
				destination.Check (true, move);
				Check (false, move);

				stop.ThrowIfCancellationRequested ();

				journal.RecordCopy (uid.Id, removing: true);
				await RemoveAsync (current, destination, uid, stop).ConfigureAwait (false);
			}

			journal.Complete ();
		}

		async Task<UniqueId> AppendAsync (Stream original, IMessageSummary row, TransferJournal journal, TransferReceipt claim, CancellationToken stop)
		{
			var flags = row.Flags!.Value & (MessageFlags.Seen | MessageFlags.Flagged | MessageFlags.Answered);
			using var message = client == null ? null : await MimeMessage.LoadAsync (original, MimeContentStorage.Source, stop).ConfigureAwait (false);
			var next = folder.UidNext;
			UniqueId? assigned;

			if (next is not { IsValid: true })
				throw new MailboxPositionsChangedException ();

			Check (true, claim.Move);

			stop.ThrowIfCancellationRequested ();

			journal.Begin (claim);

			if (folder is LocalFolder local)
				assigned = local.ImportTransfer (original, flags, row.InternalDate!.Value, stop);
			else
				assigned = await folder.AppendAsync (new AppendRequest (message!, flags) { InternalDate = row.InternalDate }, stop).ConfigureAwait (false);

			if (assigned is not { IsValid: true } uid || uid.Validity != location.Validity || uid.Id < next.Value.Id || uid.Id <= lastAppend)
				throw new InvalidOperationException (Localization.Shell.TransferUnverified);

			lastAppend = uid.Id;
			journal.RecordCopy (uid.Id, removing: false);

			return uid;
		}

		async Task VerifyAsync (UniqueId uid, Stream original, bool move, CancellationToken stop)
		{
			if (client != null)
				await folder.OpenAsync (FolderAccess.ReadOnly, stop).ConfigureAwait (false);

			Check (true, move);

			var row = await ReadAsync (uid, false, stop).ConfigureAwait (false);
			using var copy = await folder.GetStreamAsync (uid, stop).ConfigureAwait (false);

			// APPEND uses CRLF and terminates the final line. A MIME rewrite that
			// changes anything else must not cost the user the original.
			original.Position = 0;
			using var canonical = new FilteredStream (original);

			if (client != null)
				canonical.Add (new Unix2DosFilter (ensureNewLine: true));

			var left = new byte[32768];
			var right = new byte[left.Length];

			if (copy.Length != row.Size)
				throw new InvalidOperationException (Localization.Shell.TransferUnverified);

			while (true) {
				stop.ThrowIfCancellationRequested ();

				int count = canonical.ReadAtLeast (left, left.Length, throwOnEndOfStream: false);

				if (count != copy.ReadAtLeast (right, right.Length, throwOnEndOfStream: false) ||
					!left.AsSpan (0, count).SequenceEqual (right.AsSpan (0, count)))
					throw new InvalidOperationException (Localization.Shell.TransferUnverified);

				if (count == 0)
					break;
			}

			Check (true, move);
		}

		async Task RemoveAsync (IMessageSummary row, TransferMailbox destination, UniqueId copy, CancellationToken stop)
		{
			var uid = row.UniqueId;

			stop.ThrowIfCancellationRequested ();

			if (folder is LocalFolder local) {
				local.RemoveTransferred (uid, Guid.ParseExact (row.EmailId!, "N"), stop);
				return;
			}

			if (binding is { Gmail: true } gmail) {
				// Gmail retains the original in All Mail and in unrelated labels.
				if (row.ModSeq is { } version) {
					if ((await folder.RemoveLabelsAsync ([uid], version, [gmail.Label!], true, stop).ConfigureAwait (false)).Count != 0)
						throw new MailboxPositionsChangedException ();
				} else {
					await folder.RemoveLabelsAsync (uid, [gmail.Label!], true, stop).ConfigureAwait (false);
				}
			} else {
				if (row.ModSeq is { } version) {
					if ((await folder.AddFlagsAsync ([uid], version, MessageFlags.Deleted, true, stop).ConfigureAwait (false)).Count != 0)
						throw new MailboxPositionsChangedException ();
				} else {
					await folder.AddFlagsAsync (uid, MessageFlags.Deleted, true, stop).ConfigureAwait (false);
				}

				await ReadAsync (uid, true, stop).ConfigureAwait (false);
				await destination.ReadAsync (copy, false, stop).ConfigureAwait (false);
				destination.Check (true, true);

				// Never let MailKit emulate UID EXPUNGE on a server without UIDPLUS.
				Check (false, true);
				await folder.ExpungeAsync ([uid], stop).ConfigureAwait (false);
			}

			var remaining = await folder.SearchAsync ([uid], SearchQuery.All, stop).ConfigureAwait (false);

			Check (false, true);

			if (remaining.Count != 0)
				throw new InvalidOperationException (Localization.Shell.TransferRemovalUnverified);
		}
	}
}
