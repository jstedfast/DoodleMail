// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Applies folder-menu commands through MailKit's local or remote mailbox interface.
	/// </summary>
	/// <remarks>
	/// Folder structure changes do not depend on which message rows are loaded in the UI.
	/// </remarks>
	internal static class FolderActions
	{
		/// <summary>
		/// Enumerates an archive snapshot with parents before their children, preserving sibling order.
		/// </summary>
		/// <remarks>
		/// A moved folder can have a lower archive ID than its new parent.
		/// </remarks>
		/// <param name="folders">Archive folders in the desired order within each sibling group.</param>
		/// <returns>The folders reachable from top-level entries, in breadth-first order.</returns>
		internal static IEnumerable<LocalFolder> ParentsFirst (IReadOnlyList<LocalFolder> folders)
		{
			var children = folders.ToLookup (folder => folder.ParentId);
			var pending = new Queue<LocalFolder> (children[null]);

			while (pending.TryDequeue (out var folder)) {
				yield return folder;

				foreach (var child in children[folder.Id])
					pending.Enqueue (child);
			}
		}

		/// <summary>
		/// Indicates whether Delete should leave flagged messages in place because the server lacks both MOVE and UIDPLUS.
		/// </summary>
		/// <param name="client">The IMAP session advertising the server's capabilities.</param>
		/// <returns>True when Delete should set the Deleted flag without expunging any messages.</returns>
		internal static bool MarksDeletedInPlace (ImapClient client)
		{
			var capabilities = client.Capabilities;

			return !capabilities.Contains (ImapCapability.Move) && !capabilities.Contains (ImapCapability.UidPlus);
		}

		/// <summary>
		/// Finds the selected archive mailbox, the server-designated destination or an existing folder in the personal namespace.
		/// </summary>
		/// <remarks>
		/// An explicit Archive choice never falls back to another folder. In automatic mode Gmail can use All Mail.
		/// Only Delete can return null to request flagging in place.
		/// </remarks>
		/// <param name="client">The caller's authenticated IMAP session for the source account.</param>
		/// <param name="role">Archive for archiving or Trash for deletion.</param>
		/// <param name="cancellationToken">Cancellation for mailbox lookups.</param>
		/// <param name="configuredArchive">Full name of the chosen Archive mailbox, or null for automatic discovery. Ignored for Trash.</param>
		/// <returns>The destination on the same session, or null to mark messages deleted in place.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested role is neither Archive nor Trash.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The server lacks the capabilities required to perform the requested move safely.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The configured Archive is missing or unsuitable, or automatic discovery needs a personal namespace but none exists.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// No special-use mailbox was found and the named fallback folder does not exist.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// A mailbox lookup was canceled.
		/// </exception>
		internal static async Task<IMailFolder?> ResolveMoveDestinationAsync (ImapClient client, SpecialFolder role, CancellationToken cancellationToken, string? configuredArchive = null)
		{
			var capabilities = client.Capabilities;

			if (role is not (SpecialFolder.Archive or SpecialFolder.Trash))
				throw new ArgumentOutOfRangeException (nameof (role));

			if (role == SpecialFolder.Trash && MarksDeletedInPlace (client))
				return null;

			bool gmail = capabilities.Contains (ImapCapability.GMailExt1);

			if (!capabilities.Contains (ImapCapability.Move) && (gmail || !capabilities.Contains (ImapCapability.UidPlus)))
				throw new NotSupportedException ($"This server does not support moving messages safely to {role}.");

			if (role == SpecialFolder.Archive && configuredArchive != null) {
				try {
					var selected = await client.GetFolderAsync (configuredArchive, cancellationToken).ConfigureAwait (false);

					if ((selected.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent | FolderAttributes.Trash | FolderAttributes.Junk)) != 0)
						throw new InvalidOperationException ("This mailbox cannot be used for Archive. Choose another in Account settings → Review filing folders.");

					return selected;
				} catch (FolderNotFoundException ex) {
					throw new InvalidOperationException ("The chosen Archive folder was not found. Choose another in Account settings → Review filing folders.", ex);
				}
			}

			if (capabilities.Contains (ImapCapability.SpecialUse) || capabilities.Contains (ImapCapability.XList)) {
				var destination = client.GetFolder (role);

				if (destination == null && gmail && role == SpecialFolder.Archive)
					destination = client.GetFolder (SpecialFolder.All);

				if (destination != null)
					return destination;
			}

			if (client.PersonalNamespaces.Count == 0)
				throw new InvalidOperationException ($"No {role} folder was found for this account.");

			return await client.GetFolder (client.PersonalNamespaces[0]).GetSubfolderAsync (role.ToString (), cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Moves captured UIDs to the destination, or marks them for deletion without expunging when the destination is null.
		/// </summary>
		/// <remarks>
		/// A failed or interrupted batch must not be retried blindly.
		/// A rejected IMAP move can still remove source memberships. Report verified removals to
		/// the cache without treating them as proof of delivery to the destination.
		/// </remarks>
		/// <param name="folder">Source mailbox, opened for writing if necessary and left open for the caller.</param>
		/// <param name="destination">Another mailbox in the store, or null for deletion in place.</param>
		/// <param name="ids">Selected source UIDs qualified by the captured UIDVALIDITY, not row indexes.</param>
		/// <param name="cancellationToken">Cancellation for opening, checking and updating the source.</param>
		/// <param name="acknowledged">Optional callback for successful batches and for UIDs found missing during verification, even on failure.</param>
		/// <returns>A task that completes after all batches and their acknowledgments have finished.</returns>
		/// <exception cref="InvalidOperationException">
		/// The destination is unsuitable, the source disallows the change, the selection is empty or stale,
		/// or the source check cannot confirm the expected memberships before or after the move.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// A mailbox operation was canceled. Earlier batches may already have taken effect.
		/// </exception>
		internal static async Task MoveSelectionAsync (IMailFolder folder, IMailFolder? destination, List<UniqueId> ids, CancellationToken cancellationToken,
			Func<UniqueId[], Task>? acknowledged = null)
		{
			if (folder == destination || destination == null && (folder.Attributes & FolderAttributes.Trash) != 0)
				throw new InvalidOperationException ("These messages are already in the destination folder.");

			if (destination != null && (destination.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0)
				throw new InvalidOperationException ("The destination folder cannot hold messages.");

			if (folder.Access != FolderAccess.ReadWrite && await folder.OpenAsync (FolderAccess.ReadWrite, cancellationToken).ConfigureAwait (false) != FolderAccess.ReadWrite)
				throw new InvalidOperationException ("The selected folder is read-only.");

			if (ids.Count == 0 || ids.Any (id => !id.IsValid || id.Validity == 0 || id.Validity != folder.UidValidity))
				throw new InvalidOperationException ("The selection no longer identifies messages in this folder.");

			if (destination == null && (folder.PermanentFlags & MessageFlags.Deleted) == 0)
				throw new InvalidOperationException ("This folder does not allow marking messages for deletion.");

			foreach (var batch in ids.Chunk (200)) {
				if (folder.UidValidity != batch[0].Validity)
					throw new InvalidOperationException ("The mailbox generation changed during the move.");

				if (destination == null) {
					await folder.AddFlagsAsync (batch, MessageFlags.Deleted, true, cancellationToken).ConfigureAwait (false);
				} else {
					if (folder is IImapFolder)
						await VerifyMoveBatchAsync (folder, batch, acknowledged, beforeMove: true, cancellationToken).ConfigureAwait (false);

					try {
						await folder.MoveToAsync (batch, destination, cancellationToken).ConfigureAwait (false);
					} catch (ImapCommandException ex) when (ex.Response == ImapCommandResponse.No && folder is IImapFolder &&
						folder.IsOpen && folder.UidValidity == batch[0].Validity && !cancellationToken.IsCancellationRequested) {
						await VerifyMoveBatchAsync (folder, batch, acknowledged, beforeMove: false, cancellationToken, ex).ConfigureAwait (false);
						throw;
					}

					if (folder is IImapFolder)
						await VerifyMoveBatchAsync (folder, batch, acknowledged, beforeMove: false, cancellationToken).ConfigureAwait (false);
				}

				if (acknowledged != null)
					await acknowledged (batch).ConfigureAwait (false);
			}
		}

		/// <summary>
		/// Copies selected memberships within a store, or transfers messages between stores by APPEND.
		/// </summary>
		/// <remarks>
		/// Across stores an acknowledged append precedes removal of that UID. A failure can leave
		/// a partial transfer; never retry it automatically or expunge unrelated deleted messages.
		/// The caller retains both folders. Each downloaded message is disposed after its transfer attempt.
		/// </remarks>
		/// <param name="source">Mailbox containing the selected memberships.</param>
		/// <param name="destination">Mailbox that will receive the copies under its own UIDs.</param>
		/// <param name="ids">Nonempty list of UIDs qualified by the source mailbox generation.</param>
		/// <param name="move">Whether to remove each source membership after appending its message.</param>
		/// <param name="append">True to read and append each message, false to use a same-store copy.</param>
		/// <param name="removed">Optional callback for each verified removal, identified by its source UID.</param>
		/// <param name="cancellationToken">Cancellation for reading, copying and removing messages.</param>
		/// <returns>A task that completes after all copies and any requested removals have finished.</returns>
		/// <exception cref="ArgumentException">
		/// A move was requested without appending. Use <see cref="MoveSelectionAsync"/> for a same-store move.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The destination cannot receive messages, the source disallows removal, the selection is empty or stale,
		/// or removal could not be verified.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// A transfer operation was canceled. An appended message may still be present in both mailboxes.
		/// </exception>
		internal static async Task TransferAsync (IMailFolder source, IMailFolder destination, List<UniqueId> ids,
			bool move, bool append, Func<UniqueId[], Task>? removed, CancellationToken cancellationToken)
		{
			if (move && !append)
				throw new ArgumentException ("Use the verified move operation within a store.", nameof (move));

			if (!destination.Exists || (destination.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0)
				throw new InvalidOperationException ("The destination cannot hold messages.");

			if (destination is LocalFolder { Access: FolderAccess.ReadOnly })
				await destination.OpenAsync (FolderAccess.ReadWrite, cancellationToken).ConfigureAwait (false);

			var access = move ? FolderAccess.ReadWrite : FolderAccess.ReadOnly;

			if (!source.IsOpen || move && source.Access != access)
				await source.OpenAsync (access, cancellationToken).ConfigureAwait (false);

			if (move && (source.Access != access || (source.PermanentFlags & MessageFlags.Deleted) == 0))
				throw new InvalidOperationException ("The source does not permit removing messages. Use Copy instead.");

			if (ids.Count == 0 || ids.Any (id => !id.IsValid || id.Validity == 0 || id.Validity != source.UidValidity))
				throw new InvalidOperationException ("The selection no longer identifies messages in this folder.");

			foreach (var batch in ids.Chunk (200)) {
				var summaries = await source.FetchAsync (batch, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate, cancellationToken).ConfigureAwait (false);
				var selected = summaries.Where (item => item.UniqueId.IsValid).ToDictionary (item => item.UniqueId);

				if (source.UidValidity != batch[0].Validity || !batch.All (selected.ContainsKey))
					throw new InvalidOperationException ("Some selected messages are no longer in the source folder.");

				if (!append) {
					await source.CopyToAsync (batch, destination, cancellationToken).ConfigureAwait (false);
					continue;
				}

				foreach (var uid in batch) {
					var summary = selected[uid];
					var flags = summary.Flags.GetValueOrDefault () & (destination is LocalFolder ? MessageFlags.Seen | MessageFlags.Flagged :
						MessageFlags.Seen | MessageFlags.Flagged | MessageFlags.Draft | MessageFlags.Answered);

					if (source.UidValidity != uid.Validity)
						throw new InvalidOperationException ("The source mailbox generation changed.");

					using var message = await source.GetMessageAsync (uid, cancellationToken).ConfigureAwait (false);

					var request = destination is not LocalFolder && summary.Keywords != null ?
						new AppendRequest (message, flags, summary.Keywords) : new AppendRequest (message, flags);

					request.InternalDate = summary.InternalDate;

					await destination.AppendAsync (request, cancellationToken).ConfigureAwait (false);

					if (!move)
						continue;

					if (source.UidValidity != uid.Validity)
						throw new InvalidOperationException ("The source mailbox changed after the copy.");

					await source.AddFlagsAsync (uid, MessageFlags.Deleted, true, cancellationToken).ConfigureAwait (false);
					await source.ExpungeAsync (new[] { uid }, cancellationToken).ConfigureAwait (false);
					await VerifyMoveBatchAsync (source, [uid], null, false, cancellationToken).ConfigureAwait (false);

					if (removed != null)
						await removed ([uid]).ConfigureAwait (false);
				}
			}
		}

		static async Task VerifyMoveBatchAsync (IMailFolder folder, UniqueId[] batch, Func<UniqueId[], Task>? acknowledged, bool beforeMove,
			CancellationToken cancellationToken, ImapCommandException? rejection = null)
		{
			IList<UniqueId> present;

			try {
				present = await folder.SearchAsync (batch, SearchQuery.All, cancellationToken).ConfigureAwait (false);
			} catch (Exception ex) when (rejection != null && ex is CommandException or ProtocolException or System.IO.IOException or InvalidOperationException) {
				throw new InvalidOperationException ($"{rejection.Message} The source could not be checked: {ex.Message} Check both folders before retrying.", rejection);
			}

			if (folder.UidValidity != batch[0].Validity) {
				throw new InvalidOperationException (beforeMove ? "The mailbox generation changed before the move." :
					"The mailbox generation changed before the move could be verified.", rejection);
			}

			if (!beforeMove && rejection == null && present.Count == 0)
				return;

			var missing = batch.Except (present).ToArray ();

			if ((beforeMove || rejection != null) && missing.Length == 0)
				return;

			if (missing.Length != 0 && acknowledged != null)
				await acknowledged (missing).ConfigureAwait (false);

			if (rejection != null) {
				var detail = batch.Length == 1 ? "The message is no longer in the source folder." :
					$"{missing.Length:N0} of {batch.Length:N0} messages in this batch are no longer in the source folder.";

				throw new InvalidOperationException ($"{rejection.Message} {detail} Check the destination before retrying.", rejection);
			}

			throw new InvalidOperationException (beforeMove ? "Some selected messages are no longer in this folder. No move was sent for this batch." :
				"The server still lists selected messages in the source folder after MOVE. They have not been removed from the cache.");
		}

		/// <summary>
		/// Reads the total and unread message counts for a folder menu.
		/// </summary>
		/// <remarks>
		/// IMAP STATUS is for unselected mailboxes. For the selected mailbox, use its EXISTS count
		/// and search for unseen messages; ESEARCH can return just the count instead of all unread UIDs.
		/// </remarks>
		/// <param name="folder">The actual mailbox, independent of any filtered message list.</param>
		/// <param name="cancellationToken">Cancellation for the status or search request.</param>
		/// <param name="client">Owning IMAP session, or null for the local store.</param>
		/// <returns>A menu label containing the total and unread count.</returns>
		/// <exception cref="OperationCanceledException">
		/// The count request was canceled.
		/// </exception>
		internal static async Task<string> CountsAsync (IMailFolder folder, CancellationToken cancellationToken, ImapClient? client = null)
		{
			int unread = await ReadUnreadCountAsync (folder, cancellationToken, client).ConfigureAwait (false);

			return FormatCounts (folder.Count, unread);
		}

		/// <summary>
		/// Formats mailbox-wide totals for the folder menu independently of the active search.
		/// </summary>
		internal static string FormatCounts (int total, int unread)
		{
			return $"{total:N0} {(total == 1 ? "item" : "items")} ({unread:N0} unread)";
		}

		/// <summary>
		/// Reads the mailbox-wide unread count without changing the selected mailbox or reading messages.
		/// </summary>
		/// <param name="folder">Mailbox to count, regardless of the current list filter.</param>
		/// <param name="cancellationToken">Cancellation for the status or unseen search request.</param>
		/// <param name="client">The folder's IMAP session, or null for a local status query.</param>
		/// <returns>The number of unseen messages in the mailbox.</returns>
		/// <exception cref="OperationCanceledException">
		/// The count request was canceled.
		/// </exception>
		internal static async Task<int> ReadUnreadCountAsync (IMailFolder folder, CancellationToken cancellationToken, ImapClient? client)
		{
			if (folder.IsOpen && client != null) {
				if (client.Capabilities.Contains (ImapCapability.ESearch)) {
					var result = await folder.SearchAsync (SearchOptions.Count, SearchQuery.NotSeen, cancellationToken).ConfigureAwait (false);
					return result.Count;
				}

				var unseen = await folder.SearchAsync (SearchQuery.NotSeen, cancellationToken).ConfigureAwait (false);
				return unseen.Count;
			}

			await folder.StatusAsync (StatusItems.Count | StatusItems.Unread, cancellationToken).ConfigureAwait (false);

			return folder.Unread;
		}

		/// <summary>
		/// Checks whether the mailbox attributes allow moving, renaming, or deleting it.
		/// </summary>
		/// <remarks>
		/// Callers must also protect application-specific roles such as Outbox and configured filing destinations.
		/// </remarks>
		/// <param name="attributes">Attributes of the mailbox itself.</param>
		/// <returns>True for an ordinary selectable mailbox.</returns>
		internal static bool CanChangeHierarchy (FolderAttributes attributes)
		{
			const FolderAttributes protectedRoles = FolderAttributes.Inbox | FolderAttributes.Sent | FolderAttributes.Drafts |
				FolderAttributes.Junk | FolderAttributes.Trash | FolderAttributes.Archive | FolderAttributes.All |
				FolderAttributes.Flagged | FolderAttributes.Important | FolderAttributes.NoSelect | FolderAttributes.NonExistent;

			return (attributes & protectedRoles) == 0;
		}

		/// <summary>
		/// Applies a confirmed mailbox operation and identifies the resulting folder.
		/// </summary>
		/// <remarks>
		/// A move is a rename under a new parent, not a message copy. Deletion is restricted to
		/// leaf mailboxes. Marking read adds Seen without replacing other flags.
		/// </remarks>
		/// <param name="folder">Mailbox identified by the clicked row.</param>
		/// <param name="action">Command identifier from the folder menu.</param>
		/// <param name="name">New leaf name for creation or renaming. For a move, an optional child to create under the destination before moving.</param>
		/// <param name="parent">Destination for a move, or null for other commands.</param>
		/// <param name="cancellationToken">Cancellation for mailbox operations.</param>
		/// <returns>The created, renamed, moved, or updated folder; null after deletion.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The action is not create, read, delete, move or rename.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The mailbox is protected, the requested hierarchy is invalid, or write access was refused.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal static async Task<IMailFolder?> ApplyAsync (IMailFolder folder, string action, string name, IMailFolder? parent, CancellationToken cancellationToken)
		{
			if (action == "create") {
				return await folder.CreateAsync (name, true, cancellationToken).ConfigureAwait (false) ??
					throw new InvalidOperationException ("The store did not create the subfolder.");
			}

			if (action == "read") {
				var access = await folder.OpenAsync (FolderAccess.ReadWrite, cancellationToken).ConfigureAwait (false);

				try {
					if (access != FolderAccess.ReadWrite || (folder.PermanentFlags & MessageFlags.Seen) == 0)
						throw new InvalidOperationException ("This folder does not allow changing the read status.");

					if (folder.Count > 0)
						await folder.AddFlagsAsync (UniqueIdRange.All, MessageFlags.Seen, true, cancellationToken).ConfigureAwait (false);
				} finally {
					if (folder.IsOpen)
						await folder.CloseAsync (false, CancellationToken.None).ConfigureAwait (false);
				}

				return folder;
			}

			if (folder.IsNamespace || !CanChangeHierarchy (folder.Attributes))
				throw new InvalidOperationException ("This folder is protected.");

			switch (action) {
			case "delete":
				if ((await folder.GetSubfoldersAsync (false, cancellationToken).ConfigureAwait (false)).Count != 0)
					throw new InvalidOperationException ("Move or delete the subfolders first.");

				await folder.DeleteAsync (cancellationToken).ConfigureAwait (false);
				return null;
			case "move":
			case "rename":
				if (action == "rename")
					parent = folder.ParentFolder;

				if (parent == null)
					throw new InvalidOperationException ("No destination parent folder is available.");

				for (var ancestor = parent; ancestor != null; ancestor = ancestor.ParentFolder) {
					if (ancestor == folder)
						throw new InvalidOperationException ("A folder cannot be moved inside itself.");
				}

				if (action == "move" && name.Length != 0) {
					parent = await parent.CreateAsync (name, true, cancellationToken).ConfigureAwait (false) ??
						throw new InvalidOperationException ("The store did not create the destination folder.");
				}

				string leaf = action == "move" ? folder.Name : name;

				if (parent != folder.ParentFolder || leaf != folder.Name)
					await folder.RenameAsync (parent, leaf, cancellationToken).ConfigureAwait (false);

				return folder;
			default:
				throw new ArgumentOutOfRangeException (nameof (action));
			}
		}
	}
}
