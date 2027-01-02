// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MimeKit;
using MimeKit.IO;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Presents one explicitly selected replica mailbox to the virtual list and reader.
	/// </summary>
	/// <remarks>
	/// Paging and opening cached content never borrow an IMAP connection. An attached account
	/// uses the folder queue for synchronization, replay and missing payloads only.
	/// </remarks>
	internal sealed class ReplicaFolderSource : IFolderSource
	{
		const int MinimumOriginalBytes = 512 * 1024;
		readonly Lazy<(OfflineMailStore Store, Guid Key)> binding;
		readonly bool hideDeleted;

		/// <summary>
		/// Binds the source to a stable mailbox key, independent of its display name.
		/// </summary>
		internal ReplicaFolderSource (OfflineMailStore store, Guid folderKey, string name, bool hideDeleted)
		{
			ArgumentNullException.ThrowIfNull (store);
			ArgumentOutOfRangeException.ThrowIfEqual (folderKey, Guid.Empty);
			ArgumentException.ThrowIfNullOrEmpty (name);

			binding = new Lazy<(OfflineMailStore, Guid)> ((store, folderKey));
			this.hideDeleted = hideDeleted;
			Name = name;
		}

		/// <summary>
		/// Creates a source whose first worker-thread read resolves the saved mailbox binding.
		/// </summary>
		internal ReplicaFolderSource (ReplicaAccount account, string name, bool hideDeleted)
		{
			ArgumentException.ThrowIfNullOrEmpty (name);

			Account = account;
			binding = new Lazy<(OfflineMailStore, Guid)> (() => account.Bind (name));
			this.hideDeleted = hideDeleted;
			Name = name;
		}

		/// <summary>
		/// Gets the serialized account owner, or null for a disconnected reader.
		/// </summary>
		internal ReplicaAccount? Account { get; }

		/// <summary>
		/// Gets the view's deletion preference before applying mailbox-specific filing rules.
		/// </summary>
		internal bool HideDeleted => hideDeleted;

		/// <summary>
		/// Gets the full IMAP mailbox name supplied by the caller.
		/// </summary>
		public string Name { get; }

		/// <summary>
		/// Captures the resolved folder query and supplies sparse, position-keyed display pages.
		/// </summary>
		/// <remarks>
		/// Apply the view's flag filter after conversation expansion but before Gmail grouping.
		/// The snapshot retains all confirmed placements even though the list displays only one
		/// representative per message.
		/// </remarks>
		/// <exception cref="InvalidOperationException">
		/// The query needs scope resolution or server evaluation.
		/// </exception>
		public Task<FolderResult> QueryCachedAsync (FolderQuery query, CancellationToken cancellationToken)
		{
			return Task.Run (() => {
				if (!query.CanSearchReplica || query.Plan == null)
					throw new InvalidOperationException (query.Unsupported ?? "Resolve the query to portable message conditions before searching the replica.");

				var (store, folderKey) = binding.Value;
				var targets = Account == null ? null : ReplicaFilingTargets.Capture (Account.Account, store, folderKey);
				bool hide = hideDeleted && targets?.MarkDeleted != true;
				var snapshot = query.SearchesThreads ? ReplicaSearch.CaptureConversation (store, [(folderKey, query, hide)], cancellationToken) :
					store.CaptureImapResults ([folderKey], query.Field, query.Descending, query.Plan.WithCondition (query.MembershipFlags (hide)), cancellationToken);
				var highlights = new MailSearchHighlights (query.Plan);

				return SnapshotResult (store.AccountId, snapshot, highlights, targets);
			}, cancellationToken);
		}

		/// <summary>
		/// Runs a foreground search after the preceding reader releases the connection.
		/// The returned list and every subsequent selection use only replica identities.
		/// </summary>
		internal async Task<FolderResult> QueryServerAsync (FolderQuery query, CancellationToken cancellationToken)
		{
			var owner = Account ?? throw new InvalidOperationException ("This search requires an online IMAP account.");
			var target = new Location (Destination.Account, owner.Account, Name);
			var search = await ReplicaSearch.QueryServerAsync (owner, [(target, Name, query)], hideDeleted, cancellationToken).ConfigureAwait (false);
			var targets = ReplicaFilingTargets.Capture (owner.Account, search.Store, binding.Value.Key);

			return SnapshotResult (search.Store.AccountId, search.Snapshot, query.Plan == null ? null : new MailSearchHighlights (query.Plan), targets);
		}

		static FolderResult SnapshotResult (Guid accountId, OfflineMailStore.ImapResultSnapshot snapshot, MailSearchHighlights? highlights,
			ReplicaFilingTargets? targets)
		{
			return new FolderResult (snapshot.Count, (start, count, cancellationToken) => Task.Run<IReadOnlyDictionary<int, object>> (() => {
				using var phase = ActionTiming.Measure ("cache.page");
				var rows = new Dictionary<int, object> ();

				if (count == 0)
					return rows;

				foreach (var row in snapshot.ReadRows (start, count, cancellationToken)) {
					cancellationToken.ThrowIfCancellationRequested ();
					rows.Add (row.Thread.Position, Row (accountId, row, highlights));
				}

				return rows;
			}, cancellationToken)) {
				Replica = snapshot,
				UnknownCount = snapshot.Unconfirmed,
				FilingTargets = snapshot.IsComplete && snapshot.Unconfirmed == 0 && targets?.Revision == snapshot.Revision ? targets : null,
				ReadDetails = (source, _, cancellationToken) => ReplicaSearch.ProjectRows (snapshot, item => SearchRefinement.FromReplica (source, item), cancellationToken),
				SelectPositions = (positions, cancellationToken) => SnapshotResult (accountId, snapshot.SelectPositions (positions, cancellationToken), highlights, targets)
			};
		}

		/// <summary>
		/// Projects the representative occurrence without replacing its original result position or UID.
		/// </summary>
		internal static InboxRow Row (Guid accountId, ImapListRow row, MailSearchHighlights? highlights)
		{
			var thread = row.Thread;
			var headers = MessageHeaders.FromEnvelope (row.Envelope) with { AccountId = accountId };

			return new InboxRow (thread.MembershipKey, thread.UniqueId, headers, thread.Received.ToLocalTime (),
				(thread.Flags & MessageFlags.Seen) == 0, row.PreviewText) {
				ReplicaPosition = thread.Position,
				ReplicaMessageKey = row.MessageKey,
				Deleted = (thread.Flags & MessageFlags.Deleted) != 0,
				Flagged = (thread.Flags & MessageFlags.Flagged) != 0,
				Answered = (thread.Flags & MessageFlags.Answered) != 0,
				HasAttachments = thread.HasAttachments,
				MatchingAttachment = highlights?.MatchingAttachment (row.AttachmentNames),
				ListIdHeader = row.ListIdHeader,
				ExtrasLoaded = true,
				Size = row.Size,
				Importance = row.Importance,
				MessageId = thread.MessageId,
				ThreadId = ConversationLayout.ServerThreadId (thread),
				ThreadReferences = thread.ParentChain.ToArray ()
			};
		}

		/// <summary>
		/// Commits a selection of read-state or follow-up changes without requiring a connection.
		/// </summary>
		/// <remarks>
		/// Supply either half-open backing ranges or explicit rows, including rows from a folded
		/// conversation. Resolve all of them before one revision-checked commit. Gmail read state
		/// and stars are shared, so each logical result needs only one verified occurrence.
		/// </remarks>
		/// <returns>The durable edit identifiers, in backing result order.</returns>
		internal async Task<IReadOnlyList<Guid>> QueueFlagsAsync (FolderResult result, (int Start, int End)[] ranges,
			InboxRow[] rows, MessageFlags flag, bool present, CancellationToken cancellationToken)
		{
			if (flag is not (MessageFlags.Seen or MessageFlags.Flagged))
				throw new ArgumentOutOfRangeException (nameof (flag));

			var (store, page, keys) = await ReadSelectionAsync (result, ranges, rows, cancellationToken).ConfigureAwait (false);

			return store.QueueImapFlagBatch (page, keys, flag, present, cancellationToken);
		}

		/// <summary>
		/// Reads the clicked message's effective labels without fetching them for every display row.
		/// </summary>
		/// <returns>Shared labels including queued changes, or null for an ordinary IMAP message.</returns>
		internal async Task<IReadOnlyList<string>?> ReadGmailLabelsAsync (FolderResult result, InboxRow row, CancellationToken cancellationToken)
		{
			var (_, page, _) = await ReadSelectionAsync (result, [], [row], cancellationToken).ConfigureAwait (false);

			return page.Messages.Single ().GmailLabels;
		}

		/// <summary>
		/// Commits one user label delta per selected logical Gmail message, leaving unrelated
		/// labels and the verified mailbox occurrences intact.
		/// </summary>
		/// <returns>The journal keys in backing result order, available for replay after restart.</returns>
		internal async Task<IReadOnlyList<Guid>> QueueGmailLabelAsync (FolderResult result, (int Start, int End)[] ranges,
			InboxRow[] rows, string label, bool present, CancellationToken cancellationToken)
		{
			var (store, page, keys) = await ReadSelectionAsync (result, ranges, rows, cancellationToken).ConfigureAwait (false);

			return store.QueueGmailLabelBatch (page, keys, label, present, cancellationToken);
		}

		/// <summary>
		/// Finds the open message and its undeleted list peers, including those hidden by
		/// the current search. The returned page is the complete selection for confirmation.
		/// </summary>
		internal ImapReplicaPage CaptureList (FolderResult view, InboxRow row, ListUnsubscribe command, CancellationToken cancellationToken)
		{
			var (store, folder, message) = ContentTarget (row);

			if (command.ListId != null ? MailingListId.Normalize (command.ListId) != command.ListId : command.CleanupUri == null)
				throw new ArgumentException ("This message does not identify a single mailing list.", nameof (command));

			var page = store.CaptureImapList (folder, command.ListId, headers => ListCleanup.Matches (headers, command), cancellationToken);

			if (view.FilingTargets?.Special (SpecialFolder.Trash) is not { } filing || filing.Source.Key != folder ||
				filing.Source.Name != Name || view.Replica?.Revision != page.Revision ||
				!page.Messages.Any (item => item.Key == message && item.Memberships.Any (member =>
					member.Key == row.Key && member.UniqueId.Validity == row.Uid.Validity && member.UniqueId.Id == row.Uid.Id)))
				throw new MailboxPositionsChangedException ();

			return page;
		}

		/// <summary>
		/// Commits only the previously confirmed list matches to the original Trash action.
		/// The journal rejects a changed inventory, even after a successful unsubscribe POST.
		/// </summary>
		internal Guid? QueueListCleanup (FolderResult view, ImapReplicaPage page, ReplicaFiling filing, CancellationToken cancellationToken)
		{
			var (store, folder) = binding.Value;

			if (view.FilingTargets?.Special (SpecialFolder.Trash) != filing || filing.Source.Key != folder ||
				filing.Source.Name != Name || view.Replica?.Revision != page.Revision ||
				page.Messages.Any (item => item.Memberships.Any (member => member.FolderKey != folder)))
				throw new MailboxPositionsChangedException ();

			// Gmail Trash changes one shared label even if several UIDs matched in this folder.
			var keys = filing.Source.Gmail ? page.Messages.Select (item => item.Memberships[0].Key).ToArray () :
				page.Messages.SelectMany (item => item.Memberships).Select (member => member.Key).ToArray ();

			return QueueFiling (store, page, keys, filing, cancellationToken);
		}

		/// <summary>
		/// Commits one complete selection for filing. Hidden replies must be identified by both
		/// their original backing position and their generation-qualified UID.
		/// </summary>
		/// <remarks>
		/// No server command is sent here. Ordinary moves without MOVE leave the verified copy,
		/// mark and targeted expunge steps to the journal. Flag-only deletion never queues expunge.
		/// </remarks>
		/// <returns>The durable filing operation key, or null for flag-only deletion.</returns>
		internal async Task<Guid?> QueueFilingAsync (FolderResult result, (int Start, int End)[] ranges, InboxRow[] rows,
			(int Position, UniqueId Uid)[] replies, ReplicaFiling filing, CancellationToken cancellationToken)
		{
			if (result.FilingTargets is not { } targets || !targets.Contains (filing) || filing.Source.Key != binding.Value.Key || filing.Source.Name != Name)
				throw new InvalidOperationException ("The filing source no longer matches this mailbox.");

			var (store, page, keys) = await ReadSelectionAsync (result, ranges, rows, cancellationToken, replies).ConfigureAwait (false);

			return QueueFiling (store, page, keys, filing, cancellationToken);
		}

		/// <summary>
		/// Journals a validated selection with a common destination, including occurrences from several mailboxes.
		/// </summary>
		internal static Guid? QueueFiling (OfflineMailStore store, ImapReplicaPage page, Guid[] keys, ReplicaFiling filing, CancellationToken cancellationToken)
		{
			if (filing.GmailAction is { } action)
				return store.QueueGmailFiling (page, keys, action, filing.Destination?.Key, cancellationToken);

			if (filing.Destination is { } destination)
				return store.QueueImapFiling (page, keys, destination.Key, filing.Move, cancellationToken);

			store.QueueImapDeleted (page, keys, true, cancellationToken);

			return null;
		}

		/// <summary>
		/// Checks this operation's receipts after replay, independently of other outstanding edits.
		/// </summary>
		/// <returns>A warning for pending, discarded or unverified items, or null for a fully verified selection.</returns>
		internal string? FilingWarning (ReplicaFiling filing, Guid operation, int count)
		{
			var store = binding.Value.Store;

			if (filing.Source.Gmail) {
				var items = store.ReadGmailFiling (operation);

				if (items.Count != count || items.Any (item => item.Discarded))
					return Localization.Shell.ReplicaFilingObsolete;

				if (items.FirstOrDefault (item => item.State != null) is { } pending)
					return pending.Problem ?? Localization.Shell.ReplicaFilingQueued;
			} else {
				var items = store.ReadImapFiling (operation);

				if (items.Count != count || items.Any (item => item.Discarded))
					return Localization.Shell.ReplicaFilingObsolete;

				if (items.FirstOrDefault (item => item.State != null || !item.Delivered || item.Move && item.SourceRemoved != true) is { } pending)
					return pending.Problem ?? Localization.Shell.ReplicaFilingQueued;
			}

			return null;
		}

		/// <summary>
		/// Resolves captured replica ranges or displayed representatives to exact membership
		/// keys in page order. The caller must revalidate the page before committing a change.
		/// </summary>
		internal async Task<(OfflineMailStore Store, ImapReplicaPage Page, Guid[] Keys)> ReadSelectionAsync (FolderResult result,
			(int Start, int End)[] ranges, InboxRow[] rows, CancellationToken cancellationToken, (int Position, UniqueId Uid)[]? replies = null)
		{
			if ((ranges.Length == 0) == (rows.Length == 0) || rows.Length == 0 && replies is { Length: > 0 })
				throw new ArgumentException ("Specify either selected replica rows or result ranges.");

			var (store, folderKey) = binding.Value;
			var selected = rows.Select (row => (Position: row.ReplicaPosition, row.Uid, Key: (Guid?) row.Key))
				.Concat ((replies ?? []).Select (reply => (Position: (int?) reply.Position, reply.Uid, Key: (Guid?) null)))
				.OrderBy (row => row.Position).ToArray ();
			var messages = new List<ImapReplicaMessage> ();
			ImapReplicaPage? page = null;

			if (rows.Any (row => row.Headers.AccountId != store.AccountId))
				throw new InvalidOperationException ("The selection belongs to a different account.");

			if (selected.Length != 0) {
				var runs = new List<(int Start, int End)> ();

				foreach (var row in selected) {
					if (row.Position is not int position)
						throw new InvalidOperationException ("The message is not a replica result.");

					if (runs.Count > 0 && runs[^1].End == position)
						runs[^1] = (runs[^1].Start, position + 1);
					else
						runs.Add ((position, position + 1));
				}

				ranges = runs.ToArray ();
			}

			int previous = 0;

			foreach (var (start, end) in ranges) {
				if (start < previous || end <= start || end > result.Count)
					throw new ArgumentException ("The selected ranges overlap or fall outside the result.", nameof (ranges));

				page = await result.ReadReplicaSelectionAsync (start, end - start, cancellationToken).ConfigureAwait (false);
				messages.AddRange (page.Messages);
				previous = end;
			}

			var keys = new Guid[messages.Count];

			for (int i = 0; i < messages.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				var members = messages[i].Memberships;

				if (members.Count == 0 || members.Any (member => member.FolderKey != folderKey))
					throw new InvalidOperationException ("The selection belongs to a different mailbox.");

				if (selected.Length != 0) {
					var row = selected[i];
					var member = members.FirstOrDefault (m => m.UniqueId.Validity == row.Uid.Validity && m.UniqueId.Id == row.Uid.Id);

					if (row.Position != messages[i].Position || member == null || row.Key.HasValue && member.Key != row.Key)
						throw new InvalidOperationException ("The selected message changed. Refresh the folder and try again.");

					keys[i] = member.Key;
				} else {
					// A grouped Gmail slot displays its newest matching occurrence, not the lowest UID.
					keys[i] = members.Count == 1 ? members[0].Key : members.MaxBy (member => member.Received)!.Key;
				}
			}

			if (page == null)
				throw new InvalidOperationException ("Select at least one message.");

			return (store, page with { Messages = messages }, keys);
		}

		(OfflineMailStore Store, Guid Folder, Guid Message) ContentTarget (InboxRow row)
		{
			var (store, folder) = binding.Value;

			if (row.Headers.AccountId != store.AccountId || row.ReplicaMessageKey is not Guid message)
				throw new InvalidOperationException (Localization.Shell.ReplicaSelectionChanged);

			return (store, folder, message);
		}

		/// <summary>
		/// Reads only the selected message's cached text, rechecking its occurrence even
		/// if the reader downloaded more content since the list was captured.
		/// </summary>
		internal CachedBody ReadCachedBody (InboxRow row, CancellationToken cancellationToken)
		{
			var (store, folder, message) = ContentTarget (row);

			return CachedBody.ReadReplica (store, [(0, message, folder, row.Key, row.Uid)], cancellationToken);
		}

		/// <summary>
		/// Reads the user's pin for a single displayed occurrence without opening its body or connecting.
		/// </summary>
		internal bool IsContentPinned (InboxRow row)
		{
			var (store, folder, message) = ContentTarget (row);

			return store.IsImapContentPinned (message, folder, row.Key, row.Uid);
		}

		/// <summary>
		/// Protects or releases cached content across all placements of the selected logical message.
		/// </summary>
		/// <remarks>
		/// Revalidates the displayed membership even if another Gmail placement still exists.
		/// This local operation neither journals a server edit nor initiates a download or trim.
		/// </remarks>
		internal void SetContentPinned (InboxRow row, bool pinned)
		{
			var (store, folder, message) = ContentTarget (row);

			store.SetImapContentPinned (message, folder, row.Key, row.Uid, pinned);
		}

		/// <summary>
		/// Opens the complete cached original for a currently active membership in this mailbox.
		/// </summary>
		/// <returns>A detached, seekable stream owned by the caller.</returns>
		/// <exception cref="FileNotFoundException">
		/// The membership disappeared or only partial content is available.
		/// </exception>
		public Stream OpenContent (IFolderEntry row)
		{
			return OpenCachedSection (row, string.Empty, CancellationToken.None);
		}

		/// <summary>
		/// Renders a cached original or the reader's selected complete MIME alternative.
		/// Never borrows the client, observes authentication headers or marks the message read.
		/// </summary>
		/// <exception cref="FileNotFoundException">
		/// The occurrence is gone or the cached sections cannot reproduce the visible body.
		/// </exception>
		internal MessageContent ReadCachedContent (InboxRow row, CancellationToken cancellationToken)
		{
			Stream original;

			try {
				original = OpenCachedSection (row, string.Empty, cancellationToken);
			} catch (FileNotFoundException) {
				if (ReadParts (row, cancellationToken, out _) is { } content)
					return content;

				throw;
			}

			using (original)
				return MessageContent.Read (original, cancellationToken);
		}

		Stream OpenCachedSection (IFolderEntry row, string section, CancellationToken cancellationToken)
		{
			var (store, folderKey) = binding.Value;

			if (row is not InboxRow message || message.Headers.AccountId != store.AccountId)
				throw new ArgumentException ("The selected row does not belong to this IMAP account.", nameof (row));

			var stream = new MemoryBlockStream ();

			try {
				store.CopyImapSectionTo (folderKey, message.Key, message.Uid, section, stream, cancellationToken);
				stream.Position = 0;
				return stream;
			} catch {
				stream.Dispose ();
				throw;
			}
		}

		/// <summary>
		/// Prefers a complete original, then tries verified cached MIME parts before requesting IMAP.
		/// </summary>
		/// <remarks>
		/// A cache hit never waits for IMAP. Only a miss on an attached source waits for the
		/// queue's connection grant. Each verified range survives cancellation and the final
		/// local read rechecks the exact membership and UID before exposing the bytes.
		/// For large misses, download just the selected body and its resources when doing
		/// so avoids significant transfer without adding round trips before display.
		/// </remarks>
		/// <exception cref="FileNotFoundException">
		/// Neither an original nor a renderable body is available offline.
		/// </exception>
		public Task<MessageContent> ReadAsync (IFolderEntry row, CancellationToken cancellationToken, ActionTiming timing, MessageReadProgress progress, Task connectionReady)
		{
			return Task.Run (async () => {
				Stream original;

				try {
					original = OpenCachedSection (row, string.Empty, cancellationToken);
				} catch (FileNotFoundException) {
					var message = (InboxRow) row;

					if (ReadParts (message, cancellationToken, out var missing) is { } content) {
						timing.Mark ("body-sections", returned: 1);
						return content;
					}

					if (Account == null)
						throw;

					progress.Update ("Waiting for IMAP connection");
					await connectionReady.WaitAsync (cancellationToken).ConfigureAwait (false);

					if (missing.Length > 0) {
						foreach (var part in missing)
							await DownloadSectionAsync (Account, message, part.Section, progress, cancellationToken).ConfigureAwait (false);

						cancellationToken.ThrowIfCancellationRequested ();

						if (ReadParts (message, cancellationToken, out _) is { } projected) {
							timing.Mark ("body-first", requested: missing.Length, messageBytes: missing.Sum (part => part.Expected - part.Available));
							return projected with { NeedsOriginalHeaders = true };
						}
					}

					original = await OpenSectionAsync (row, string.Empty, cancellationToken, progress).ConfigureAwait (false);
				}

				using var stream = original;
				var received = ((InboxRow) row).Received;

				timing.Mark ("body-open", returned: 1, messageBytes: stream.Length);
				return MessageContent.Read (stream, cancellationToken, progress, received.HasValue ? (binding.Value.Store.AccountId, received.Value) : null);
			}, cancellationToken);
		}

		static long Requests (ImapMimeSection part)
		{
			int range = ReplicaImapClient.MaximumRangeSize;

			return Math.Max (1, (part.Expected - part.Available + range - 1) / range);
		}

		static bool PreferParts (ImapMimeSection original, ImapMimeSection[] missing)
		{
			// At 40 ms / 4 MiB/s three small FETCHes lost at 256 KiB but won at
			// 512 KiB. Count actual remaining ranges, including resumed originals.
			long remaining = original.Expected - original.Available;
			long bytes = missing.Sum (part => part.Expected - part.Available);

			return remaining >= MinimumOriginalBytes && bytes <= remaining / 2 && missing.Sum (Requests) <= Requests (original);
		}

		IReadOnlyList<ImapMimeSection> Sections (InboxRow message, Guid key)
		{
			var (store, folderKey) = binding.Value;
			var parts = store.ReadImapSections (key, folderKey, message.Key, message.Uid);

			if (parts.Count == 0)
				throw new FileNotFoundException ("The selected message no longer belongs to this mailbox.");

			return parts;
		}

		MessageContent? ReadParts (InboxRow message, CancellationToken cancellationToken, out ImapMimeSection[] missing)
		{
			missing = [];

			if (message.ReplicaMessageKey is not Guid key)
				return null;

			var parts = Sections (message, key);
			var original = parts.Single (part => part.Kind == ImapSectionKind.Original);

			bool large = Account != null && original.Expected - original.Available >= MinimumOriginalBytes;

			if (!parts.Any (part => part.Kind == ImapSectionKind.BodyText && (part.IsComplete || large)) ||
				binding.Value.Store.ReadImapSummary (key) is not { } summary)
				return null;

			try {
				var content = ReplicaMessage.Read (summary, parts, section => OpenCachedSection (message, section, cancellationToken), cancellationToken, out var needed);

				if (needed.Length > 0 && PreferParts (original, needed))
					missing = needed;

				return content;
			} catch (FileNotFoundException) {
				// An eviction or a retired occurrence invalidated the coverage snapshot.
				return null;
			}
		}

		async Task<IMailFolder> SelectAsync (ReplicaAccount account, InboxRow message, CancellationToken cancellationToken)
		{
			var client = await account.ClientAsync (cancellationToken).ConfigureAwait (false);
			var folder = await client.GetFolderAsync (Name, cancellationToken).ConfigureAwait (false);

			if (!folder.IsOpen)
				await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

			if (folder.FullName != Name || folder.UidValidity != message.Uid.Validity)
				throw new InvalidOperationException ("The selected message no longer belongs to this mailbox generation.");

			return folder;
		}

		async Task<HeaderList> GetHeadersAsync (ReplicaAccount account, InboxRow message, Guid key, CancellationToken cancellationToken)
		{
			try {
				var folder = await SelectAsync (account, message, cancellationToken).ConfigureAwait (false);
				var headers = await folder.GetHeadersAsync (message.Uid, cancellationToken).ConfigureAwait (false);

				cancellationToken.ThrowIfCancellationRequested ();
				Sections (message, key);

				if (headers.Count == 0)
					throw new InvalidDataException ("The server returned no message headers.");

				return headers;
			} catch (Exception ex) when (ex is FolderNotFoundException or MessageNotFoundException) {
				throw new FileNotFoundException (ex.Message, ex);
			}
		}

		/// <summary>
		/// Checks the actual message headers after a foreground section download and obtains the
		/// byte-exact original if authentication or a read receipt requires it.
		/// </summary>
		/// <remarks>
		/// Run on the serialized folder queue. A null stream means the complete header
		/// block contained neither signatures nor a receipt request, never a failed fetch.
		/// The caller owns any returned stream. Cancellation leaves verified prefixes resumable.
		/// </remarks>
		internal async Task<(Stream? Original, ReadReceiptRequest? Receipt)> OpenForChecksAsync (InboxRow message, CancellationToken cancellationToken)
		{
			if (Account == null || message.Headers.AccountId != binding.Value.Store.AccountId || message.ReplicaMessageKey is not Guid key)
				throw new InvalidOperationException ("The message is not bound to this IMAP account.");

			cancellationToken.ThrowIfCancellationRequested ();
			bool cached = Sections (message, key).Any (part => part.Kind == ImapSectionKind.Original && part.IsComplete);

			if (!cached) {
				var headers = await GetHeadersAsync (Account, message, key, cancellationToken).ConfigureAwait (false);
				using var headerOnly = new MimeMessage (headers);

				if (message.Received is { } received)
					IncomingAutocrypt.Observe (Account.Account.Id, headerOnly, received);

				if (!headers.Contains (HeaderId.DispositionNotificationTo)) {
					if (!MessageAuthentication.HasSignatures (headers))
						return (null, null);

					return (await OpenSectionAsync (message, string.Empty, cancellationToken).ConfigureAwait (false), null);
				}
			}

			var stream = await OpenSectionAsync (message, string.Empty, cancellationToken).ConfigureAwait (false);

			try {
				using var original = MimeMessage.Load (stream, MimeContentStorage.Source, cancellationToken);
				var receipt = ReadReceiptRequest.FromMessage (original);

				if (cached && message.Received is { } received)
					IncomingAutocrypt.Observe (Account.Account.Id, original, received);

				stream.Position = 0;
				return (stream, receipt);
			} catch {
				stream.Dispose ();
				throw;
			}
		}

		/// <summary>
		/// Opens one attachment section or the complete original for an explicit reader action.
		/// </summary>
		/// <remarks>
		/// Only call on the serialized folder queue. A miss can select a mailbox and resume
		/// a verified prefix. If the original arrived after first render, extract the attachment
		/// locally instead. The caller owns the detached, transfer-encoded stream.
		/// </remarks>
		/// <exception cref="FileNotFoundException">
		/// The section is unavailable offline or the server no longer has the folder or message.
		/// </exception>
		internal async Task<Stream> OpenSectionAsync (IFolderEntry row, string section, CancellationToken cancellationToken, MessageReadProgress? progress = null)
		{
			try {
				return OpenCachedSection (row, section, cancellationToken);
			} catch (FileNotFoundException) {
				var message = (InboxRow) row;

				if (section.Length > 0 && message.ReplicaMessageKey is Guid key &&
					Sections (message, key).Any (part => part.Kind == ImapSectionKind.Original && part.IsComplete)) {
					using var original = OpenCachedSection (message, string.Empty, cancellationToken);

					return ReplicaMessage.OpenAttachment (original, section, cancellationToken);
				}

				if (Account == null)
					throw;

				await DownloadSectionAsync (Account, message, section, progress, cancellationToken).ConfigureAwait (false);
				return OpenCachedSection (row, section, cancellationToken);
			}
		}

		/// <summary>
		/// Caches an approved message original without copying its attachments into a reader stream.
		/// </summary>
		/// <remarks>
		/// Run on the serialized folder queue. Check the exact occurrence before borrowing
		/// the account client. Cancellation leaves completed ranges available for resume.
		/// </remarks>
		/// <returns>True if a download was needed, false if the original was already cached.</returns>
		internal async Task<bool> DownloadOriginalAsync (InboxRow message, CancellationToken cancellationToken)
		{
			var (_, _, key) = ContentTarget (message);

			cancellationToken.ThrowIfCancellationRequested ();

			if (Sections (message, key).Any (part => part.Kind == ImapSectionKind.Original && part.IsComplete))
				return false;

			if (Account == null)
				throw new FileNotFoundException ("The message is unavailable offline.");

			await DownloadSectionAsync (Account, message, string.Empty, null, cancellationToken).ConfigureAwait (false);
			return true;
		}

		async Task DownloadSectionAsync (ReplicaAccount account, InboxRow message, string section, MessageReadProgress? progress, CancellationToken cancellationToken)
		{
			try {
				var folder = await SelectAsync (account, message, cancellationToken).ConfigureAwait (false);
				var store = binding.Value.Store;
				ImapMimeSection part;

				progress?.Update ("Downloading message");

				do {
					part = await store.DownloadImapSectionAsync (store.AccountId, message.Key, folder, section, int.MaxValue, cancellationToken).ConfigureAwait (false);
					progress?.Report (part.Available, part.Expected);
				} while (!part.IsComplete);
			} catch (Exception ex) when (ex is FolderNotFoundException or MessageNotFoundException) {
				throw new FileNotFoundException (ex.Message, ex);
			}
		}
	}
}
