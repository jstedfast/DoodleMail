// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Represents one IMAP folder membership in the message list.
	/// </summary>
	/// <remarks>
	/// The envelope can populate the sender and subject before a preview is available. Updating the preview notifies the bound list without requiring a replacement row.
	/// </remarks>
	/// <param name="Key">Offline cache key for this membership.</param>
	/// <param name="Uid">Server UID scoped to the mailbox and its UIDVALIDITY, or an invalid UID if not yet known.</param>
	/// <param name="Headers">Display headers derived from the envelope.</param>
	/// <param name="Received">Local-time representation of IMAP INTERNALDATE, if available.</param>
	/// <param name="Unread">Whether cached flags are known and do not contain Seen.</param>
	/// <param name="Preview">Initially available preview text, or null.</param>
	internal sealed record InboxRow (Guid Key, UniqueId Uid, MessageHeaders Headers, DateTimeOffset? Received, bool Unread, string? Preview) : IFolderEntry, IMessageListItem, IServerThreadEntry, INotifyPropertyChanged
	{
		/// <summary>
		/// Gets the original result slot before conversation folding, or null for legacy cache rows.
		/// A command must still match the membership key and qualified UID at this slot.
		/// </summary>
		internal int? ReplicaPosition { get; init; }

		/// <summary>
		/// Gets the replica's logical summary key, shared by Gmail placements. Payload access
		/// still requires this row's separate membership key and generation-qualified UID.
		/// </summary>
		internal Guid? ReplicaMessageKey { get; init; }

		/// <summary>
		/// Gets the projected unread state, including local flag edits not yet confirmed by the server.
		/// </summary>
		/// <value>True when the row should appear unread; false when read or the initial state is unknown.</value>
		public bool Unread { get; private set; } = Unread;

		bool deleted;

		/// <summary>
		/// Gets the visual preview of a pending move or deletion.
		/// </summary>
		/// <value>True to preview removal, false for a flag-only strikethrough, or null for no pending operation.</value>
		public bool? PendingMove {
			get;
			internal set {
				if (field != value) {
					field = value;
					PropertyChanged?.Invoke (this, new PropertyChangedEventArgs (nameof (PendingMove)));
				}
			}
		}

		/// <summary>
		/// Indicates that the message is flagged for deletion but still belongs to this mailbox.
		/// </summary>
		/// <value>True if the membership carries the deleted flag, not proof of expungement.</value>
		public bool Deleted {
			get {
				return deleted;
			}
			internal set {
				if (deleted != value) {
					deleted = value;
					PropertyChanged?.Invoke (this, new PropertyChangedEventArgs (nameof (Deleted)));
				}
			}
		}

		(bool Value, CancellationToken Owner)? followUpPreview;
		bool flagged;

		/// <summary>
		/// Gets whether this IMAP membership is flagged, including a pending user edit.
		/// </summary>
		/// <value>The pending follow-up preview when present, otherwise the latest stored flag state.</value>
		public bool Flagged {
			get {
				return followUpPreview?.Value ?? flagged;
			}

			internal set {
				if (flagged != value) {
					flagged = value;
					PropertyChanged?.Invoke (this, new PropertyChangedEventArgs (nameof (Flagged)));
				}
			}
		}

		/// <summary>
		/// Shows a flag edit before journaling, or reveals the latest stored state when that edit finishes.
		/// A superseded edit cannot clear a newer preview.
		/// </summary>
		/// <param name="value">Flagged state to display, or null to release this edit's preview.</param>
		/// <param name="cancellationToken">Token identifying the edit that owns the preview.</param>
		internal void PreviewFollowUp (bool? value, CancellationToken cancellationToken)
		{
			if (value == null && followUpPreview?.Owner != cancellationToken)
				return;

			var before = Flagged;

			followUpPreview = value.HasValue ? (value.Value, cancellationToken) : null;

			if (before != Flagged)
				PropertyChanged?.Invoke (this, new PropertyChangedEventArgs (nameof (Flagged)));
		}

		/// <summary>
		/// Gets whether this IMAP membership has been marked as answered.
		/// </summary>
		/// <value>True when the row reflects the IMAP answered flag.</value>
		public bool Answered {
			get;
			internal set {
				if (field != value) {
					field = value;
					PropertyChanged?.Invoke (this, new PropertyChangedEventArgs (nameof (Answered)));
				}
			}
		}

		/// <summary>
		/// Updates the read state without replacing the selected item or opening its body.
		/// </summary>
		/// <param name="unread">The state to display. This change alone does not journal or submit a flag edit.</param>
		internal void SetUnread (bool unread)
		{
			if (Unread != unread) {
				Unread = unread;
				PropertyChanged?.Invoke (this, new PropertyChangedEventArgs (nameof (Unread)));
			}
		}

		/// <summary>
		/// Gets the cached preview without downloading the message body.
		/// </summary>
		/// <remarks>
		/// Null is not a reliable indicator that a fetch is still needed: a completed request may have no preview.
		/// </remarks>
		/// <value>Preview text if available; otherwise null. It may arrive after the row is displayed.</value>
		public string? Preview { get; private set; } = Preview;

		/// <summary>
		/// Gets whether the MIME structure contains a visible attachment, or null until known.
		/// </summary>
		internal bool? HasAttachments { get; set; }

		/// <summary>
		/// Gets the matching attachment name for this result, independent of the cached body preview.
		/// </summary>
		internal string? MatchingAttachment { get; init; }

		/// <summary>
		/// Gets file types already learned by the search but not persisted in the summary cache.
		/// </summary>
		internal string[]? FetchedTypes { get; init; }

		/// <summary>
		/// Gets the declared protection learned alongside directly fetched attachment types.
		/// </summary>
		internal string? FetchedProtection { get; init; }

		/// <summary>
		/// Indicates whether this row's supplemental summary data has been loaded.
		/// </summary>
		/// <remarks>
		/// Tracked separately from the text so an unavailable preview need not trigger repeated loads.
		/// </remarks>
		/// <value>True when the row is considered up to date for extras.</value>
		internal bool ExtrasLoaded { get; set; }

		/// <summary>
		/// Gets the first cached List-Id header value for this message.
		/// </summary>
		/// <value>Null if not fetched, empty if the server returned no such field, otherwise the field value.</value>
		internal string? ListIdHeader { get; set; }

		/// <summary>
		/// Occurs when the displayed preview, flags or pending move state changes.
		/// </summary>
		/// <remarks>
		/// Loading an unchanged value does not notify bindings.
		/// </remarks>
		public event PropertyChangedEventHandler? PropertyChanged;

		/// <summary>
		/// Checks whether a fresh summary can update this membership without replacing the bound row.
		/// </summary>
		/// <remarks>
		/// Record equality also compares notification subscribers and array references. Compare the
		/// immutable summary data instead, including UIDVALIDITY, which UID equality alone ignores.
		/// </remarks>
		internal bool CanUpdateFrom (InboxRow row)
		{
			return Key == row.Key && Uid.Validity == row.Uid.Validity && Uid == row.Uid && Headers == row.Headers &&
				Received == row.Received && MessageId == row.MessageId && ThreadId == row.ThreadId && Size == row.Size &&
				Importance == row.Importance && MatchingAttachment == row.MatchingAttachment && FetchedProtection == row.FetchedProtection &&
				(FetchedTypes == row.FetchedTypes || FetchedTypes != null && row.FetchedTypes != null && FetchedTypes.SequenceEqual (row.FetchedTypes)) &&
				ThreadReferences.SequenceEqual (row.ThreadReferences);
		}

		/// <summary>
		/// Applies flags and preview data from a compatible summary without dropping pending UI edits.
		/// </summary>
		/// <param name="row">Fresh summary verified by <see cref="CanUpdateFrom"/>.</param>
		internal void UpdateFrom (InboxRow row)
		{
			SetUnread (row.Unread);
			Deleted = row.Deleted;
			Flagged = row.Flagged;
			Answered = row.Answered;

			if (row.HasAttachments.HasValue && HasAttachments != row.HasAttachments) {
				HasAttachments = row.HasAttachments;
				PropertyChanged?.Invoke (this, new PropertyChangedEventArgs (nameof (HasAttachments)));
			}

			ApplyExtras ((row.Preview, row.ListIdHeader, row.ExtrasLoaded));
		}

		/// <summary>
		/// Applies the result of a supplemental summary fetch.
		/// </summary>
		/// <remarks>
		/// The row is complete only when both the preview and requested headers are cached.
		/// </remarks>
		/// <param name="extras">Fetched preview text and the cached List-Id field, if requested.</param>
		internal void ApplyExtras ((string? Preview, string? ListId, bool Complete) extras)
		{
			ExtrasLoaded = extras.Complete;
			ListIdHeader = extras.ListId ?? ListIdHeader;

			if (Preview != extras.Preview) {
				Preview = extras.Preview;
				PropertyChanged?.Invoke (this, new PropertyChangedEventArgs (nameof (Preview)));
			}
		}

		// WPF may keep the row in a hash table while its preview is being filled.
		/// <summary>
		/// Computes a stable hash code for this mailbox row.
		/// </summary>
		/// <remarks>
		/// Only the offline key contributes, so filling in a preview does not change the hash.
		/// </remarks>
		/// <returns>The hash code of the offline membership key.</returns>
		public override int GetHashCode ()
		{
			return Key.GetHashCode ();
		}

		/// <summary>
		/// Gets the subject shown in the message list.
		/// </summary>
		/// <remarks>
		/// Uses the display subject derived from the cached envelope without opening the message body.
		/// </remarks>
		/// <value>The formatted subject from the row's display headers.</value>
		public string Subject {
			get {
				return Headers.Subject;
			}
		}

		/// <summary>
		/// Gets the sender text shown in the message list.
		/// </summary>
		/// <remarks>
		/// Displays the formatted From list; it is not necessarily a single mailbox address.
		/// </remarks>
		/// <value>The From text from the row's display headers.</value>
		public string Sender {
			get {
				return Headers.From;
			}
		}

		/// <summary>
		/// Gets the message identifier used for conversation matching.
		/// </summary>
		/// <remarks>
		/// Comes from the envelope's Message-ID header, not the mailbox UID or cache membership key.
		/// </remarks>
		/// <value>The Internet message identifier, or null if unavailable.</value>
		public string? MessageId { get; init; }

		/// <summary>
		/// Gets the cached OBJECTID or Gmail thread identifier, if supplied by the server.
		/// </summary>
		/// <remarks>
		/// Compare this opaque value only within the account. It identifies a conversation, not a parent message.
		/// </remarks>
		/// <value>The provider's conversation identifier, or null if unavailable.</value>
		public string? ThreadId { get; init; }

		/// <summary>
		/// Gets the size reported by the IMAP summary.
		/// </summary>
		/// <remarks>
		/// The server can supply this metadata even when the full message has never been downloaded.
		/// </remarks>
		/// <value>The message length in bytes, or null when not fetched.</value>
		public long? Size { get; init; }

		/// <summary>
		/// Gets the cached priority for comparing matches across mailboxes.
		/// </summary>
		internal int Importance { get; init; }

		/// <summary>
		/// Gets the ancestor message identifiers used to build the conversation.
		/// </summary>
		/// <remarks>
		/// These are message header identifiers, not mailbox UIDs; moving a message need not change its thread references.
		/// </remarks>
		/// <value>The References chain, falling back to In-Reply-To or an empty array.</value>
		public string[] ThreadReferences { get; init; } = [];
	}

	/// <summary>
	/// Bridges IMAP folder operations and the per-account offline cache for the desktop reader.
	/// </summary>
	/// <remarks>
	/// Cache membership keys identify local content; remote UIDs identify messages only within a particular mailbox generation.
	/// </remarks>
	internal static partial class ImapInbox
	{
		const int PageSize = 50;

		/// <summary>
		/// Builds the per-account path for the offline IMAP cache.
		/// </summary>
		/// <remarks>
		/// Uses the stable account ID rather than the login or server name. Resolving the path does not create the directory.
		/// </remarks>
		/// <param name="account">Owner of the cache.</param>
		/// <returns>The account's directory under local application data.</returns>
		internal static string DirectoryFor (MailAccount account)
		{
			return Path.Combine (
				Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Imap", account.Id.ToString ("N"));
		}

		static ImapCacheLease Open (MailAccount account, bool? previews = null, bool baseOnly = false, CancellationToken cancellationToken = default)
		{
			using var phase = ActionTiming.Measure ("cache.open");

			return ImapCacheLease.Acquire (DirectoryFor (account), account.Id.ToString ("N"), new OfflineImapSummaryPolicy (
				MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate | MessageSummaryItems.References | MessageSummaryItems.Size |
				MessageSummaryItems.EmailId | MessageSummaryItems.ThreadId | MessageSummaryItems.BodyStructure,
				previews == true, baseOnly ? null : new HeaderSet (CachedHeaders)), previews.HasValue || baseOnly, cancellationToken);
		}

		/// <summary>
		/// Prunes expunged memberships from the selected mailbox without refreshing survivors' summaries.
		/// </summary>
		/// <remarks>
		/// The caller keeps the connection selected. The cache lease is released even if the UID search is canceled.
		/// A deleted flag alone does not establish that a membership is gone.
		/// </remarks>
		/// <param name="account">The owner of the offline cache.</param>
		/// <param name="remote">The selected server folder to match by name, UIDVALIDITY and server ID when known.</param>
		/// <param name="cancellationToken">Cancels cache acquisition, UID discovery or removal.</param>
		/// <returns>True if reconciliation completed with the same generation still selected; false if the mailbox could not be confirmed.</returns>
		/// <exception cref="OperationCanceledException">
		/// Reconciliation was canceled.
		/// </exception>
		internal static async Task<bool> ReconcileRemovalsAsync (MailAccount account, IMailFolder remote, CancellationToken cancellationToken)
		{
			using var lease = Open (account, cancellationToken: cancellationToken);
			var folder = Find (lease.Account, remote.FullName);

			if (folder == null || !remote.IsOpen || remote.UidValidity != folder.UidValidity || folder.UidValidity == 0 ||
				(folder.ServerId != null && folder.ServerId != remote.Id))
				return false;

			await SummaryBackfill.PruneMissingAsync (lease.Account, folder, remote, cancellationToken).ConfigureAwait (false);

			return remote.IsOpen && remote.UidValidity == folder.UidValidity;
		}

		static OfflineImapFolder? Find (OfflineImapAccount cache, string name)
		{
			return cache.GetFolders ().SingleOrDefault (offlineFolder => offlineFolder.FullName.Equals (name, name.Equals ("INBOX", StringComparison.OrdinalIgnoreCase) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
		}

		/// <summary>
		/// Resolves search filter metadata from a captured UID generation or provisional cache keys only.
		/// </summary>
		/// <remarks>
		/// A provisional match may not have a server UID. It must still belong to the original folder.
		/// Neither path borrows the reader connection or requests missing structures.
		/// </remarks>
		internal static SearchRefinement.Row[] ReadRefinement (MailAccount account, string name, SearchRefinement.Source source,
			IReadOnlyList<UniqueId>? uids, IReadOnlyList<Guid>? keys, CancellationToken cancellationToken, SearchRefinement.Row[]? prefix = null)
		{
			using var lease = Open (account, cancellationToken: cancellationToken);
			var cache = lease.Account;
			var folder = Find (cache, name) ?? throw new InvalidOperationException ($"Unknown cached folder: {name}");

			if (uids is { Count: > 0 } && uids.All (id => id.IsValid && id.Validity == folder.UidValidity)) {
				var snapshot = cache.CreateQuerySnapshot (folder.Key, folder.UidValidity, uids.ToArray ());

				return SearchRefinement.ReadSnapshot (cache, snapshot, source, cancellationToken);
			}

			if (keys == null)
				throw new MailboxPositionsChangedException ();

			return SearchRefinement.ReadMemberships (cache, folder.Key, source, keys, prefix, cancellationToken);
		}

		/// <summary>
		/// Borrows the local cache for a sequence of flag edits without selecting a server folder.
		/// </summary>
		/// <param name="account">The account whose offline journal will receive the edits.</param>
		/// <param name="cancellationToken">Cancels acquisition of the lease, not subsequent edits.</param>
		/// <returns>A lease the caller must dispose after journaling, rather than disposing the shared account.</returns>
		/// <exception cref="OperationCanceledException">
		/// The lease request was canceled.
		/// </exception>
		internal static ImapCacheLease OpenFlagJournal (MailAccount account, CancellationToken cancellationToken)
		{
			return Open (account, cancellationToken: cancellationToken);
		}

		/// <summary>
		/// Refreshes changed memberships by UID and returns their read state with pending local edits applied.
		/// </summary>
		/// <remarks>
		/// Runs on the folder-work queue. Only the notified UIDs are refreshed; no message bodies or previews are requested.
		/// </remarks>
		/// <param name="account">The account owning the offline journal.</param>
		/// <param name="client">The authenticated client borrowed from the folder queue.</param>
		/// <param name="folder">The selected mailbox that produced the notifications.</param>
		/// <param name="changes">The coalesced notifications to resolve and update with refreshed flags.</param>
		/// <param name="validity">The mailbox UIDVALIDITY captured with the notifications.</param>
		/// <param name="cancellationToken">Cancels cache acquisition and refresh without undoing committed batches.</param>
		/// <returns>Unread states keyed by UID, empty when the captured generation cannot be matched.</returns>
		/// <exception cref="OperationCanceledException">
		/// The flag refresh was canceled.
		/// </exception>
		internal static async Task<Dictionary<UniqueId, bool>> RefreshSeenAsync (MailAccount account, ImapClient client, IMailFolder folder,
			ImapFlagChanges changes, uint validity, CancellationToken cancellationToken)
		{
			using var lease = Open (account, baseOnly: true, cancellationToken: cancellationToken);
			var local = Find (lease.Account, folder.FullName);

			return await changes.RefreshAsync (lease.Account, local, client, folder, validity, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Resolves a captured mailbox name to its stable local journal key.
		/// </summary>
		/// <param name="cache">The offline account borrowed under the flag journal lease.</param>
		/// <param name="name">The full mailbox name captured with the edits.</param>
		/// <returns>The persistent folder key, not a message membership key.</returns>
		/// <exception cref="MailboxPositionsChangedException">
		/// The captured mailbox name is no longer present in the cache.
		/// </exception>
		internal static Guid FlagFolder (OfflineImapAccount cache, string name)
		{
			return Find (cache, name)?.Key ?? throw new MailboxPositionsChangedException ();
		}

		/// <summary>
		/// Checks whether the legacy cache has journal entries awaiting replay.
		/// </summary>
		/// <remarks>
		/// An absent cache or a replica-only directory has no legacy journal. Check the replica
		/// separately before removing an account, even when the opt-in is no longer enabled.
		/// </remarks>
		/// <param name="account">Account whose journal to inspect.</param>
		/// <returns>True if the cache contains journal entries.</returns>
		/// <exception cref="IOException">
		/// The cache directory exists but its account database cannot be verified.
		/// </exception>
		internal static bool HasPendingChanges (MailAccount account)
		{
			string path = DirectoryFor (account);

			if (!Directory.Exists (path))
				return false;

			if (!File.Exists (Path.Combine (path, "account.db"))) {
				if (File.Exists (Path.Combine (path, "replica.db")))
					return false;

				throw new IOException ("Cannot verify the contents of the offline cache.");
			}

			using var cacheLease = Open (account);
			var cache = cacheLease.Account;

			return cache.HasJournalEntries;
		}

		/// <summary>
		/// Lists folders known to the offline cache without contacting the server.
		/// </summary>
		/// <remarks>
		/// Names are ordered ordinally. The list reflects past discovery, not necessarily the current server hierarchy.
		/// </remarks>
		/// <param name="account">The account whose cache to inspect.</param>
		/// <returns>Folders sorted by full name, or an empty array if no database exists.</returns>
		public static OfflineImapFolder[] Folders (MailAccount account)
		{
			if (!File.Exists (Path.Combine (DirectoryFor (account), "account.db")))
				return [];

			using var cacheLease = Open (account);
			var cache = cacheLease.Account;

			return cache.GetFolders ().OrderBy (offlineFolder => offlineFolder.FullName, StringComparer.Ordinal).ToArray ();
		}

		/// <summary>
		/// Reads search excerpts for a batch of displayed memberships sharing one account lease.
		/// </summary>
		/// <remarks>
		/// Run on a worker thread. Each membership uses the terms resolved for its own mailbox.
		/// Missing or unreadable content leaves the ordinary preview in place.
		/// </remarks>
		/// <returns>Available excerpts keyed by offline membership, never by mailbox position.</returns>
		internal static async Task<Dictionary<Guid, string>> ReadCachedExcerptsAsync (MailAccount account,
			IEnumerable<(Guid Key, MailSearchHighlights Highlights)> requests, CancellationToken cancellationToken)
		{
			using var lease = Open (account, cancellationToken: cancellationToken);
			var excerpts = new Dictionary<Guid, string> ();

			foreach (var (key, highlights) in requests) {
				try {
					if (await CachedExcerptAsync (lease.Account, key, highlights, cancellationToken).ConfigureAwait (false) is { } excerpt)
						excerpts[key] = excerpt;
				} catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or MessageNotFoundException) {
					Trace.TraceWarning ("Cannot read cached search excerpt: {0}", ex.GetType ().Name);
				}
			}

			return excerpts;
		}

		static string? CachedListIdHeader (OfflineImapMessageSummary summary)
		{
			return summary.FetchedHeaders.Contains ("List-Id") ? summary.Headers?["List-Id"] ?? "" : null;
		}

		static bool HasExtras (OfflineImapMessageSummary summary) =>
			(summary.Fields & MessageSummaryItems.PreviewText) != 0 && CachedHeaders.All (summary.FetchedHeaders.Contains);

		static InboxRow Row (MailAccount account, OfflineImapMessageSummary summary, ImapAttachmentMatches? attachments = null)
		{
			var (attached, nameMatch) = ImapAttachmentMatches.Find (summary, attachments);

			return new InboxRow (summary.Key, summary.UniqueId, MessageHeaders.FromEnvelope (summary.Envelope) with { AccountId = account.Id },
				summary.InternalDate?.ToLocalTime (), summary.IsSeen == false, summary.PreviewText) {
				Deleted = (summary.Flags & MessageFlags.Deleted) == MessageFlags.Deleted,
				Flagged = (summary.Flags & MessageFlags.Flagged) == MessageFlags.Flagged,
				Answered = (summary.Flags & MessageFlags.Answered) == MessageFlags.Answered,
				ExtrasLoaded = HasExtras (summary),
				HasAttachments = attached,
				MatchingAttachment = nameMatch,
				FetchedTypes = attachments?.FetchedTypes (summary.UniqueId),
				FetchedProtection = attachments?.FetchedProtection (summary.UniqueId),
				ListIdHeader = CachedListIdHeader (summary),
				Size = summary.Size,
				Importance = MailImportance.Parse (summary.Headers),
				MessageId = summary.Envelope?.MessageId,
				ThreadId = summary.ThreadId,
				ThreadReferences = References (summary.References, summary.Envelope)
			};
		}

		/// <summary>
		/// Empties a remote Junk or Trash mailbox and reconciles its offline summaries.
		/// </summary>
		/// <remarks>
		/// The caller serializes access to the authenticated reader connection. Refresh the cache
		/// from the server rather than assuming there were no arrivals during the expunge.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="client">Authenticated IMAP connection for the account.</param>
		/// <param name="name">Confirmed full mailbox name.</param>
		/// <param name="cancellationToken">Cancellation token for selection, deletion, and synchronization.</param>
		/// <returns>A task that completes after synchronization.</returns>
		/// <exception cref="InvalidOperationException">
		/// The mailbox is unknown or is not a writable Junk or Trash folder.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		internal static async Task EmptyFolderAsync (MailAccount account, ImapClient client, string name, CancellationToken cancellationToken)
		{
			using var lease = Open (account);
			var cache = lease.Account;
			var local = Find (cache, name) ?? throw new InvalidOperationException ($"Unknown cached folder: {name}");
			var folder = await client.GetFolderAsync (name, cancellationToken).ConfigureAwait (false);

			await FolderEmptying.EmptyAsync (folder, cancellationToken).ConfigureAwait (false);
			await cache.RefreshFolderAsync (client, local.Key, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Reconciles a server-side hierarchy or flag change with the offline cache.
		/// </summary>
		/// <remarks>
		/// Hierarchy edits rediscover mailbox names without fetching all their messages. Flag
		/// changes synchronize the affected folder before its cached rows are displayed again.
		/// </remarks>
		/// <param name="account">Owner of the affected mailbox.</param>
		/// <param name="client">Authenticated connection borrowed from the serialized folder queue.</param>
		/// <param name="name">Mailbox whose flags changed, or null for a hierarchy change.</param>
		/// <param name="cancellationToken">Cancellation for cache synchronization.</param>
		/// <returns>A task that completes once the updated cache is available.</returns>
		/// <exception cref="InvalidOperationException">
		/// The mailbox whose flags changed is not present in the cache.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		internal static async Task RefreshFolderCacheAsync (MailAccount account, ImapClient client, string? name, CancellationToken cancellationToken)
		{
			using var lease = Open (account);
			var cache = lease.Account;

			if (name == null) {
				await cache.DiscoverFoldersAsync (client, cancellationToken).ConfigureAwait (false);
			} else {
				var local = Find (cache, name) ?? throw new InvalidOperationException ($"Unknown cached folder: {name}");
				await cache.RefreshFolderAsync (client, local.Key, cancellationToken).ConfigureAwait (false);
			}
		}

		/// <summary>
		/// Updates only the acknowledged source memberships, without synchronizing the mailbox or opening Trash.
		/// </summary>
		/// <param name="account">Owner of the source mailbox cache.</param>
		/// <param name="client">The caller's authenticated client, used only for flag-only deletions.</param>
		/// <param name="name">The full source mailbox name.</param>
		/// <param name="batch">Acknowledged source UIDs qualified with that mailbox's UIDVALIDITY.</param>
		/// <param name="moved">True to remove expunged memberships; false to refresh the remaining rows' flags.</param>
		/// <param name="cancellationToken">Cancels local reconciliation without undoing the server operation.</param>
		/// <returns>A task that completes after the source cache reflects the acknowledged batch.</returns>
		/// <exception cref="InvalidOperationException">
		/// The source mailbox is unknown to the offline cache.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cache acquisition or reconciliation was canceled.
		/// </exception>
		internal static async Task UpdateDeletedBatchAsync (MailAccount account, ImapClient client, string name, UniqueId[] batch, bool moved, CancellationToken cancellationToken)
		{
			using var lease = Open (account, baseOnly: !moved, cancellationToken: cancellationToken);
			var cache = lease.Account;
			var folder = Find (cache, name) ?? throw new InvalidOperationException ($"Unknown cached folder: {name}");

			if (moved)
				cache.RemoveExpungedUids (folder.Key, batch, cancellationToken);
			else
				await cache.RefreshUidPageAsync (client, folder.Key, batch, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Refreshes supplemental summary fields for the specified mailbox rows.
		/// </summary>
		/// <remarks>
		/// MailKit uses the server's PREVIEW extension when available. Otherwise it generates missing
		/// previews for the requested rows from a bounded portion of a text or HTML body part.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="client">Authenticated IMAP client for this account.</param>
		/// <param name="name">Full mailbox name.</param>
		/// <param name="rows">Nonempty page of rows from the same mailbox generation.</param>
		/// <param name="cancellationToken">Cancels cache acquisition and the IMAP preview fetch.</param>
		/// <returns>Cached membership keys mapped to preview text and List-Id field values; null List-Id means not fetched.</returns>
		/// <exception cref="MailboxPositionsChangedException">
		/// The named mailbox is no longer present in the cache.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cache acquisition or the supplemental summary request was canceled.
		/// </exception>
		internal static async Task<Dictionary<Guid, (string? Preview, string? ListId, bool Complete)>> LoadExtrasAsync (MailAccount account, ImapClient client, string name, InboxRow[] rows, CancellationToken cancellationToken)
		{
			using var lease = Open (account, previews: true, cancellationToken: cancellationToken);
			var cache = lease.Account;
			var folder = Find (cache, name) ?? throw new MailboxPositionsChangedException ();
			var ids = rows.Select (row => row.Uid).Distinct ().ToArray ();

			return await RefreshExtrasAsync (cache, client, folder.Key, ids, cancellationToken).ConfigureAwait (false);
		}

		static async Task<Dictionary<Guid, (string? Preview, string? ListId, bool Complete)>> RefreshExtrasAsync (OfflineImapAccount cache,
			ImapClient client, Guid key, UniqueId[] ids, CancellationToken cancellationToken)
		{
			var snapshot = cache.CreateQuerySnapshot (key, ids[0].Validity, ids);

			await cache.RefreshCachedPageExtrasAsync (client, key, ids, cancellationToken).ConfigureAwait (false);

			return snapshot.GetCachedPage (cache, 0, ids.Length).Rows.ToDictionary (row => row.Summary.Key,
				row => (row.Summary.PreviewText, CachedListIdHeader (row.Summary), HasExtras (row.Summary)));
		}

		/// <summary>
		/// Restores list header coverage for an observed mailbox window without borrowing a client.
		/// </summary>
		/// <remarks>
		/// A caller without a completed UID inventory can reuse only an exact window. A count
		/// alone cannot distinguish an arrival paired with an expunge from an unchanged folder.
		/// </remarks>
		/// <returns>The verified prefix and cache identity, or null if the generation is not yet cached.</returns>
		internal static (Guid Folder, Guid Token, int Verified)? ReadListProgress (MailAccount account, string name,
			(uint Validity, int Count, UniqueId? Next) window, SummaryBackfill? inventory, CancellationToken cancellationToken)
		{
			using var lease = Open (account, cancellationToken: cancellationToken);
			var cache = lease.Account;
			var folder = Find (cache, name);

			if (window.Validity == 0 || folder == null || folder.UidValidity != window.Validity)
				return null;

			var coverage = ListCleanup.Coverage (cache, folder.Key, window.Validity, cancellationToken);
			var map = new MailboxPositions (DirectoryFor (account), folder.Key, window.Validity, window.Count, window.Next?.Id ?? 0);
			int verified = map.ReadListProgress (coverage.Token, inventory);

			if (verified > coverage.Count || verified == window.Count && coverage.Count != window.Count)
				verified = 0;

			return (folder.Key, coverage.Token, verified);
		}

		/// <summary>
		/// Synchronizes one page of the completed UID inventory before preview backfill.
		/// </summary>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="client">Borrowed background client with the folder selected.</param>
		/// <param name="remote">Selected folder defining the mailbox window.</param>
		/// <param name="progress">Completed core summary cursor for this window.</param>
		/// <param name="index">The folder, coverage token and number of oldest positions already checked.</param>
		/// <param name="cancellationToken">Cancels cache acquisition or header download.</param>
		/// <returns>The length of the verified prefix after this page.</returns>
		/// <exception cref="InvalidOperationException">
		/// The folder changed or the page could not be fully cached.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Synchronization was canceled.
		/// </exception>
		internal static async Task<int> CacheListPageAsync (MailAccount account, ImapClient client, IMailFolder remote,
			SummaryBackfill progress, (Guid Folder, Guid Token, int Verified) index, CancellationToken cancellationToken)
		{
			using var lease = Open (account, previews: false, cancellationToken: cancellationToken);
			var cache = lease.Account;
			uint validity = remote.UidValidity;
			int total = remote.Count;
			var next = remote.UidNext;
			var map = new MailboxPositions (DirectoryFor (account), index.Folder, validity, total, next?.Id ?? 0);
			int count = Math.Min (OfflineImapAccount.MembershipSeedBatchSize, total - index.Verified);
			int verified = index.Verified + count;
			var ids = progress.ReadNewest (map, total - verified, count);

			if (Find (cache, remote.FullName)?.Key != index.Folder)
				throw new MailboxPositionsChangedException ();

			await ListCleanup.CachePageAsync (cache, client, index.Folder, ids, cancellationToken).ConfigureAwait (false);

			var coverage = ListCleanup.Coverage (cache, index.Folder, validity, cancellationToken);

			if (coverage.Token != index.Token || coverage.Count < verified || verified == total && coverage.Count != total)
				throw new MailboxPositionsChangedException ();

			if (MailboxPositions.MatchesWindow (remote, validity, total, next))
				map.SaveListProgress (index.Token, verified);

			return verified;
		}

		/// <summary>
		/// Finds matching mailing list messages without borrowing an IMAP client.
		/// </summary>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="name">Full mailbox name.</param>
		/// <param name="index">Cached folder and loss token for the completed header index.</param>
		/// <param name="validity">UIDVALIDITY of the verified window.</param>
		/// <param name="total">Message count of the entire window, including filtered-out rows.</param>
		/// <param name="command">List identity of the displayed message.</param>
		/// <param name="cancellationToken">Cancels the local scan.</param>
		/// <returns>Matching undeleted UIDs in this mailbox generation.</returns>
		/// <exception cref="InvalidOperationException">
		/// The folder changed or a candidate is no longer cached.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The local scan was canceled.
		/// </exception>
		internal static List<UniqueId> FindCachedList (MailAccount account, string name, (Guid Folder, Guid Token) index, uint validity, int total,
			ListUnsubscribe command, CancellationToken cancellationToken)
		{
			using var lease = Open (account, cancellationToken: cancellationToken);

			if (Find (lease.Account, name)?.Key != index.Folder)
				throw new MailboxPositionsChangedException ();

			return ListCleanup.FindCached (lease.Account, index.Folder, validity, (index.Token, total), command, cancellationToken);
		}

		/// <summary>
		/// Finds missing extras in a newest-first page of the completed core inventory without issuing IMAP commands.
		/// </summary>
		/// <param name="account">The account owning the cached summaries.</param>
		/// <param name="remote">The selected mailbox defining the UIDVALIDITY, count and UIDNEXT window.</param>
		/// <param name="progress">The completed core summary cursor for this window.</param>
		/// <param name="offset">The number of newest positions to skip.</param>
		/// <param name="count">The positive number of positions to inspect within the window.</param>
		/// <param name="cancellationToken">Cancels cache acquisition or the page read.</param>
		/// <returns>The cached folder key and the UIDs whose envelopes are available but extras are incomplete.</returns>
		/// <exception cref="MailboxPositionsChangedException">
		/// The selected mailbox is no longer known to the cache.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The core summary pass is unfinished.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The required saved UID inventory was replaced.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The cache probe was canceled.
		/// </exception>
		internal static (Guid Folder, UniqueId[] Missing) FindMissingExtras (MailAccount account, IMailFolder remote, SummaryBackfill progress,
			int offset, int count, CancellationToken cancellationToken)
		{
			using var lease = Open (account, cancellationToken: cancellationToken);
			var cache = lease.Account;
			var folder = Find (cache, remote.FullName) ?? throw new MailboxPositionsChangedException ();
			var map = new MailboxPositions (DirectoryFor (account), folder.Key, remote.UidValidity, remote.Count, remote.UidNext?.Id ?? 0);
			var ids = progress.ReadNewest (map, offset, count);
			var snapshot = cache.CreateQuerySnapshot (folder.Key, ids[0].Validity, ids);
			var page = snapshot.GetCachedPage (cache, 0, count, cancellationToken);

			return (folder.Key, page.Rows.Where (row => row.Summary.Envelope != null && !HasExtras (row.Summary)).Select (row => row.Summary.UniqueId).ToArray ());
		}

		/// <summary>
		/// Fills missing previews and headers for a bounded page of an already cached mailbox.
		/// </summary>
		/// <remarks>
		/// Like the idle viewport reader, the worker lets MailKit skip committed extras and use
		/// non-marking body-part reads when the server does not supply snippets.
		/// </remarks>
		/// <param name="account">The account whose cache should receive the extras.</param>
		/// <param name="client">The caller-owned authenticated connection for summary requests.</param>
		/// <param name="key">The persistent key of the cached mailbox.</param>
		/// <param name="ids">A nonempty batch of UIDs from a single mailbox generation.</param>
		/// <param name="cancellationToken">Cancels the cache wait or supplemental fetch.</param>
		/// <returns>Preview text, List-Id and completeness by local membership key for rows available after refresh.</returns>
		/// <exception cref="OperationCanceledException">
		/// Backfill was canceled.
		/// </exception>
		internal static async Task<Dictionary<Guid, (string? Preview, string? ListId, bool Complete)>> BackfillExtrasAsync (MailAccount account,
			ImapClient client, Guid key, UniqueId[] ids, CancellationToken cancellationToken)
		{
			using var lease = Open (account, previews: true, cancellationToken: cancellationToken);
			return await RefreshExtrasAsync (lease.Account, client, key, ids, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Borrows the account cache for one offline search download batch on the background session.
		/// </summary>
		/// <remarks>
		/// The caller keeps the folder selected and the UID inventory stable until the batch returns.
		/// Releasing the lease between batches lets the cache-only indexer process new originals.
		/// </remarks>
		/// <returns>The number of new originals saved.</returns>
		internal static async Task<int> PrefetchOriginalsAsync (MailAccount account, ImapClient client, IMailFolder remote,
			SummaryBackfill progress, int offset, int count, long cacheMiB, CancellationToken cancellationToken)
		{
			using var lease = Open (account, cancellationToken: cancellationToken);
			var cache = lease.Account;
			var folder = Find (cache, remote.FullName) ?? throw new MailboxPositionsChangedException ();
			var map = new MailboxPositions (DirectoryFor (account), folder.Key, remote.UidValidity, remote.Count, remote.UidNext?.Id ?? 0);

			return await progress.PrefetchOriginalsAsync (cache, client, folder.Key, map, offset, count, cacheMiB, cancellationToken).ConfigureAwait (false);
		}

		static string[] References (IEnumerable<string>? ids, Envelope? envelope)
		{
			return ids?.ToArray () is { Length: > 0 } chain ? chain : envelope?.InReplyTo is { } parent ? [parent] : [];
		}

		static async Task ReadUnreadAsync (IMailFolder folder, Dictionary<string, int> counts, CancellationToken cancellationToken)
		{
			try {
				await folder.StatusAsync (StatusItems.Unread, cancellationToken).ConfigureAwait (false);
				counts[folder.FullName] = folder.Unread;
			} catch (Exception ex) when (ex is ImapCommandException or FolderNotFoundException) {
				// Keep the cached count if STATUS is denied or the folder disappeared.
			}
		}

		/// <summary>
		/// Collects available unread counts from selectable mailboxes and INBOX.
		/// </summary>
		/// <remarks>
		/// Uses LIST-STATUS when advertised, otherwise STATUS per mailbox. An unavailable count is omitted rather than reported as zero.
		/// </remarks>
		/// <param name="client">Authenticated client whose namespaces to enumerate.</param>
		/// <param name="cancellationToken">Cancellation token for IMAP commands.</param>
		/// <returns>Unread counts keyed by full mailbox name; empty if STATUS is unsupported.</returns>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public static async Task<Dictionary<string, int>> UnreadCountsAsync (ImapClient client, CancellationToken cancellationToken)
		{
			var counts = new Dictionary<string, int> (StringComparer.Ordinal);

			if (!client.Capabilities.Contains (ImapCapability.Status))
				return counts;

			bool batch = client.Capabilities.Contains (ImapCapability.ListStatus);

			foreach (var ns in client.PersonalNamespaces.Concat (client.SharedNamespaces).Concat (client.OtherNamespaces)) {
				IList<IMailFolder> folders;

				try {
					folders = await client.GetFoldersAsync (ns, batch ? StatusItems.Unread : StatusItems.None, false, cancellationToken).ConfigureAwait (false);
				} catch (ImapCommandException) {
					// Optional status discovery must not prevent opening a folder.
					continue;
				}

				foreach (var folder in folders) {
					if ((folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0)
						continue;

					if (batch)
						counts[folder.FullName] = folder.Unread;
					else if (!counts.ContainsKey (folder.FullName))
						await ReadUnreadAsync (folder, counts, cancellationToken).ConfigureAwait (false);
				}
			}

			// INBOX need not be under a listed namespace.
			if (!counts.ContainsKey (client.Inbox.FullName))
				await ReadUnreadAsync (client.Inbox, counts, cancellationToken).ConfigureAwait (false);

			return counts;
		}

		/// <summary>
		/// Refreshes unread counts only for the specified folders.
		/// </summary>
		/// <remarks>
		/// A missing entry means no count was obtained, not zero unread messages. Disappeared folders and denied STATUS commands are skipped.
		/// </remarks>
		/// <param name="client">Authenticated IMAP client.</param>
		/// <param name="names">Full mailbox names visible to the user.</param>
		/// <param name="cancellationToken">Cancellation token for the poll.</param>
		/// <returns>Counts successfully obtained, keyed by full name; deleted folders are omitted.</returns>
		/// <exception cref="OperationCanceledException">
		/// The poll was canceled.
		/// </exception>
		public static async Task<Dictionary<string, int>> VisibleUnreadAsync (ImapClient client, string[] names, CancellationToken cancellationToken)
		{
			var counts = new Dictionary<string, int> (StringComparer.Ordinal);

			if (!client.Capabilities.Contains (ImapCapability.Status))
				return counts;

			foreach (var name in names) {
				cancellationToken.ThrowIfCancellationRequested ();

				try {
					var folder = await client.GetFolderAsync (name, cancellationToken).ConfigureAwait (false);
					await ReadUnreadAsync (folder, counts, cancellationToken).ConfigureAwait (false);
				} catch (FolderNotFoundException) {
					// The folder tree can change between discovery and the next poll.
				}
			}

			return counts;
		}

		/// <summary>
		/// Reads a descending page of cached folder summaries.
		/// </summary>
		/// <remarks>
		/// Continuations exclude the anchor. If it disappears, do not interpret a restarted first page as the next page.
		/// </remarks>
		/// <param name="account">The account owning the cache.</param>
		/// <param name="name">Full folder name.</param>
		/// <param name="after">Exclusive cached membership anchor, or null to begin at the newest row.</param>
		/// <param name="contiguousOnly">Whether a continuation must stop at a gap in the cache.</param>
		/// <returns>Up to one page of rows; empty when the folder or continuation is unavailable.</returns>
		public static InboxRow[] Cached (MailAccount account, string name = "INBOX", Guid? after = null, bool contiguousOnly = false)
		{
			if (!File.Exists (Path.Combine (DirectoryFor (account), "account.db")))
				return [];

			using var cacheLease = Open (account);
			var cache = cacheLease.Account;
			var folder = Find (cache, name);

			if (folder == null)
				return [];

			if (after.HasValue && contiguousOnly)
				return cache.GetNextPage (folder.Key, after.Value, PageSize, SortOrder.Descending)
					.TakeWhile (summary => summary.Envelope != null).Select (summary => Row (account, summary)).ToArray ();

			var rows = new List<InboxRow> (PageSize);
			int available = cache.GetCachedEnvelopeCount (folder.Key);
			int remoteRows = 0;

			do {
				int skip = after.HasValue ? 1 : 0;
				var page = cache.GetSummaries (folder.Key, 0, PageSize + skip, SortOrder.Descending, after);

				// An expunged anchor makes GetSummaries restart at the beginning.
				if (page.Count <= skip || (after.HasValue && page[0].Key != after.Value))
					break;

				foreach (var summary in page.Skip (skip)) {
					if (summary.Envelope != null) {
						rows.Add (Row (account, summary));

						if (summary.UniqueId.IsValid)
							remoteRows++;
					}

					if (rows.Count == PageSize)
						break;
				}

				if (page.Count < PageSize + skip)
					break;

				after = page[^1].Key;
			} while (rows.Count < PageSize && remoteRows < available);

			return rows.ToArray ();
		}

		/// <summary>
		/// Searches the local message index rather than issuing an IMAP SEARCH.
		/// </summary>
		/// <remarks>
		/// Results identify cached memberships, not remote UIDs. Missing summaries or body text can leave a match unknown until the server responds.
		/// </remarks>
		/// <param name="account">The account owning the cache.</param>
		/// <param name="name">Full folder name.</param>
		/// <param name="query">MailKit search expression evaluated against indexed data.</param>
		/// <param name="field">Sort field for a complete result.</param>
		/// <param name="descending">Whether to reverse the primary sort order.</param>
		/// <param name="progress">Receives cumulative cache coverage and newly confirmed membership keys on the scanning thread.</param>
		/// <param name="incomplete">Signals an incomplete inventory, or null to request only a provisional preview.</param>
		/// <param name="cancellationToken">Cancellation token for the search.</param>
		/// <returns>A verified, ordered snapshot, or null when a server search is required.</returns>
		/// <exception cref="OperationCanceledException">
		/// The search was canceled.
		/// </exception>
		internal static (MailboxPositions Window, OfflineImapQuerySnapshot Snapshot, UniqueId[] Uids)? ScanCachedMatches (
			MailAccount account, string name, ImapSearchCriteria query, MailSortField field, bool descending,
			Action<CachedSearchProgress, IReadOnlyList<Guid>> progress, Action? incomplete, CancellationToken cancellationToken)
		{
			var directory = DirectoryFor (account);

			if (!File.Exists (Path.Combine (directory, "account.db")))
				return null;

			using var cacheLease = Open (account, cancellationToken: cancellationToken);
			var cache = cacheLease.Account;
			var folder = Find (cache, name);

			if (folder == null)
				return null;

			if (incomplete != null && folder.UidValidity != 0)
				return SearchCachedSnapshot (directory, cache, folder, query, field, descending, progress, incomplete, cancellationToken);

			incomplete?.Invoke ();
			query.ScanCache (cache, folder.Key, progress, cancellationToken);

			return null;
		}

		/// <summary>
		/// Searches the last synchronized mailbox inventory without borrowing an IMAP client.
		/// </summary>
		/// <remarks>
		/// A missing UID inventory, unknown predicate or missing matching envelope requires server completion.
		/// </remarks>
		/// <returns>True if every match was reported and a server search can be skipped.</returns>
		internal static bool SearchCachedFolder (MailAccount account, string name, ImapSearchCriteria query, Action<CachedSearchProgress, InboxRow[]> progress,
			CancellationToken cancellationToken, ImapAttachmentMatches? attachments)
		{
			var directory = DirectoryFor (account);

			if (!File.Exists (Path.Combine (directory, "account.db")))
				return false;

			using var lease = Open (account, cancellationToken: cancellationToken);
			var cache = lease.Account;
			var folder = Find (cache, name);

			if (folder == null || folder.UidValidity == 0)
				return false;

			int? expected = null;
			bool resolved = true;

			using (ActionTiming.Measure ("cache.inventory")) {
				var uids = cache.GetCachedServerUids (folder.Key, folder.UidValidity, cancellationToken);

				if (MailboxPositions.HasCompleteInventory (directory, folder.Key, folder.UidValidity, uids))
					expected = uids.Count;
			}

			using var phase = ActionTiming.Measure ("cache.search", expected);
			bool complete = query.SearchCached (cache, folder.Key, expected, (coverage, keys) => {
				cancellationToken.ThrowIfCancellationRequested ();

				var rows = ResolveCachedMatches (cache, folder, keys, cancellationToken).Select (summary => Row (account, summary, attachments)).ToArray ();

				resolved &= rows.Length == keys.Count;
				progress (coverage, rows);
			}, cancellationToken);

			return complete && resolved;
		}

		/// <summary>
		/// Counts cached envelopes for a specific mailbox generation.
		/// </summary>
		/// <remarks>
		/// A count from a previous UIDVALIDITY cannot establish backfill progress for the current mailbox.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="remote">Selected server folder defining the generation and live membership count.</param>
		/// <param name="cancellationToken">Cancellation for membership reconciliation.</param>
		/// <returns>The cached envelope count, or zero if the folder or generation does not match.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal static async Task<int> CachedEnvelopeCountAsync (MailAccount account, IMailFolder remote, CancellationToken cancellationToken)
		{
			using var lease = Open (account);
			var folder = Find (lease.Account, remote.FullName);

			return folder == null ? 0 : await SummaryBackfill.CountCachedAsync (lease.Account, folder, remote, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Fetches at most one batch of missing envelopes for a selected mailbox.
		/// </summary>
		/// <remarks>
		/// Skips already cached pages and checks UIDVALIDITY, count, and UIDNEXT before advancing after a fetch.
		/// An in-flight background command has a short grace period to finish before foreground work interrupts it.
		/// </remarks>
		/// <param name="account">Owner of the offline cache.</param>
		/// <param name="client">Authenticated client owning the selected folder.</param>
		/// <param name="remote">Open server folder whose summaries to backfill.</param>
		/// <param name="progress">Cursor retained across batches.</param>
		/// <param name="cancellationToken">Cancellation token checked between commands.</param>
		/// <param name="identitiesOnly">Whether to stop before envelope backfill and omit its coverage count.</param>
		/// <param name="dedicated">Whether this connection can fetch a larger envelope batch without occupying the folder queue.</param>
		/// <param name="indexed">Receives committed identity counts during mailbox indexing.</param>
		/// <returns>The total number of cached envelopes, or zero when only preparing the UID inventory.</returns>
		/// <exception cref="MailboxPositionsChangedException">
		/// A page cannot be read because the stored UID snapshot no longer matches the captured window.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The selected mailbox has not been discovered in the cache.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// A background search or fetch exceeded its deadline.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Backfill was canceled.
		/// </exception>
		internal static async Task<int> BackfillPageAsync (MailAccount account, ImapClient client, IMailFolder remote, SummaryBackfill progress, CancellationToken cancellationToken, bool identitiesOnly = false, bool dedicated = false, IProgress<int>? indexed = null)
		{
			int batch = dedicated ? progress.FetchLimit : OfflineImapAccount.SummaryFetchBatchSize;
			uint validity = remote.UidValidity;
			int total = remote.Count;
			var next = remote.UidNext;
			using var timing = ActionTiming.Begin ("folder.cache-summaries");
			using var cacheLease = Open (account, baseOnly: true, cancellationToken: cancellationToken);
			var cache = cacheLease.Account;
			var folder = Find (cache, remote.FullName) ?? throw new InvalidOperationException ("The folder is missing from the offline cache.");
			var epoch = MailboxPositions.Epoch.Observe (remote);
			long revision = epoch.Revision;
			var map = new MailboxPositions (DirectoryFor (account), folder.Key, validity, total, epoch.CanReuse ? next?.Id ?? 0 : 0);

			cancellationToken.ThrowIfCancellationRequested ();

			if (!progress.NeedsPage (remote))
				return cache.GetCachedEnvelopeCount (folder.Key);

			if (folder.UidValidity == 0) {
				await cache.OpenReadOnlyFolderAsync (client, folder.Key, cancellationToken).ConfigureAwait (false);

				if (remote.UidValidity != validity || remote.Count != total || remote.UidNext != next)
					return cache.GetCachedEnvelopeCount (folder.Key);

				revision = epoch.Revision;
			}

			long inventoryStart = Stopwatch.GetTimestamp ();
			bool starting = progress.Offset == 0;

			if (starting)
				timing.Mark ("sync.inventory-start");

			var seeded = await progress.DiscoverAsync (map,
				() => ActionTiming.MeasureAsync ("imap.search-all-uids", () => ImapWatchRecovery.WithDeadlineAsync (deadlineCancellationToken => remote.SearchAsync (SearchQuery.All, deadlineCancellationToken), cancellationToken),
					total, returned: values => values.Count),
				() => epoch.Revision == revision && remote.UidValidity == validity && remote.Count == total && remote.UidNext == next,
				ids => cache.SeedMessageUids (folder.Key, validity, ids, cancellationToken), cancellationToken, indexed).ConfigureAwait (false);

			if (starting || Stopwatch.GetElapsedTime (inventoryStart).TotalSeconds >= 1)
				timing.MarkSince ("sync.inventory-and-seed", inventoryStart);

			if (identitiesOnly || !seeded)
				return identitiesOnly ? 0 : cache.GetCachedEnvelopeCount (folder.Key);

			if (dedicated && progress.Offset == 0 && folder.UidValidity == validity && epoch.CanReuse && next.HasValue) {
				progress.ResumeCoverage (map, cache.GetEnvelopeCoverageToken (folder.Key));
				if (progress.Offset > 0)
					timing.Mark ("sync.resume-verified-prefix", total, returned: progress.Offset);
			}

			int scanned = 0, cachedRows = 0;
			var uidTime = TimeSpan.Zero;
			var probeTime = TimeSpan.Zero;
			long lastReport = Stopwatch.GetTimestamp ();

			while (progress.Offset < total) {
				cancellationToken.ThrowIfCancellationRequested ();

				long scanStart = Stopwatch.GetTimestamp ();
				var ids = progress.HasInventory ? progress.Page (batch) :
					map.ReadSnapshot (progress.Offset, Math.Min (batch, total - progress.Offset), progress.Descending) ?? throw new MailboxPositionsChangedException ();
				long probeStart = Stopwatch.GetTimestamp ();
				var snapshot = cache.CreateQuerySnapshot (folder.Key, validity, ids);
				var missing = snapshot.GetMissingEnvelopeUids (cache, cancellationToken);

				uidTime += Stopwatch.GetElapsedTime (scanStart, probeStart);
				probeTime += Stopwatch.GetElapsedTime (probeStart);
				scanned += ids.Length;
				cachedRows += ids.Length - missing.Count;

				bool slowScan = Stopwatch.GetElapsedTime (lastReport).TotalSeconds >= 5;

				if (slowScan || ((starting || scanned > ids.Length) && (missing.Count > 0 || progress.Offset + ids.Length == total))) {
					timing.MarkScan ("sync.scan-uid-pages", uidTime, scanned, scanned);
					timing.MarkScan ("sync.scan-cached-envelopes", probeTime, scanned, cachedRows);
					lastReport = Stopwatch.GetTimestamp ();
				}

				bool complete = missing.Count == 0;

				if (!complete) {
					cancellationToken.ThrowIfCancellationRequested ();

					long started = Stopwatch.GetTimestamp ();
					var connectionTiming = ActionTiming.Connection (client);
					using var fetchScope = connectionTiming.Activate ();

					connectionTiming.Mark ("sync.fetch-start", total, missing.Count);

					int fetched = await ImapWatchRecovery.WithDeadlineAsync (deadlineCancellationToken =>
						SummaryBackfill.FetchEnvelopesAsync (cache, client, folder.Key, validity, missing, deadlineCancellationToken), cancellationToken).ConfigureAwait (false);

					if (dedicated)
						progress.ObserveFetch (missing.Count, Stopwatch.GetElapsedTime (started));

					timing.Mark ("imap-cache.summary-page", total, missing.Count, fetched);

					if (remote.UidValidity != validity || remote.Count != total || remote.UidNext != next)
						break;

					progress.ObserveUidFetch (remote);
					complete = fetched == missing.Count;
				}

				if (epoch.CanReuse && remote.UidValidity == validity && remote.Count == total && remote.UidNext == next)
					progress.VerifyPage (map, ids.Length, complete);

				progress.Advance (ids.Length);

				if (missing.Count > 0)
					break;
			}

			return cache.GetCachedEnvelopeCount (folder.Key);
		}

		/// <summary>
		/// Resolves result keys to cached display rows in input order.
		/// </summary>
		/// <remarks>
		/// Missing memberships and keys belonging to another mailbox are omitted, so the result may be shorter than the input.
		/// </remarks>
		/// <param name="account">The account owning the cache.</param>
		/// <param name="name">Full name of the expected folder.</param>
		/// <param name="keys">Membership keys to resolve.</param>
		/// <param name="cancellationToken">Cancellation token for row lookup.</param>
		/// <param name="attachments">Filename filters for this provisional result, or null for ordinary rows.</param>
		/// <returns>Rows still present in the requested folder; missing or moved entries are skipped.</returns>
		/// <exception cref="OperationCanceledException">
		/// Lookup was canceled.
		/// </exception>
		public static InboxRow[] CachedHits (MailAccount account, string name, IEnumerable<Guid> keys, CancellationToken cancellationToken,
			ImapAttachmentMatches? attachments)
		{
			using var cacheLease = Open (account);
			var cache = cacheLease.Account;
			var folder = Find (cache, name);
			var rows = new List<InboxRow> ();

			foreach (var key in keys) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (cache.GetCachedMembership (key) is not { Envelope: not null } offlineMessage || folder == null || offlineMessage.FolderKey != folder.Key)
					continue;

				var envelope = offlineMessage.Envelope != null && Envelope.TryParse (offlineMessage.Envelope, out var env) ? env : null;
				var (attached, nameMatch) = ImapAttachmentMatches.FindCached (offlineMessage.BodyStructure, attachments);

				rows.Add (new InboxRow (offlineMessage.Key, offlineMessage.Uid == 0 ? UniqueId.Invalid : new UniqueId (folder.UidValidity, offlineMessage.Uid), MessageHeaders.FromEnvelope (envelope) with { AccountId = account.Id },
					offlineMessage.InternalDate?.ToLocalTime (), offlineMessage.IsSeen == false, offlineMessage.PreviewText) {
					Deleted = (offlineMessage.Flags & MessageFlags.Deleted) != 0,
					Flagged = (offlineMessage.Flags & MessageFlags.Flagged) == MessageFlags.Flagged,
					Answered = (offlineMessage.Flags & MessageFlags.Answered) == MessageFlags.Answered,
					HasAttachments = attached,
					MatchingAttachment = nameMatch,
					ListIdHeader = offlineMessage.HeaderValues?.TryGetValue ("LIST-ID", out var lists) == true ? lists.FirstOrDefault () ?? "" : null,
					Size = offlineMessage.Size,
					MessageId = envelope?.MessageId,
					ThreadId = offlineMessage.ThreadId,
					ThreadReferences = References (offlineMessage.References, envelope)
				});
			}

			return rows.ToArray ();
		}

		/// <summary>
		/// Opens a mailbox read-only and searches it on the server.
		/// </summary>
		/// <remarks>
		/// Returned UIDs are stamped with the verified UIDVALIDITY and ordered by decreasing numeric UID, not by the message's Date header.
		/// </remarks>
		/// <param name="client">Authenticated IMAP client.</param>
		/// <param name="name">Full server mailbox name.</param>
		/// <param name="query">MailKit search expression.</param>
		/// <param name="cancellationToken">Cancellation token for mailbox selection and search.</param>
		/// <returns>Matching UIDs in descending order, stamped with the selected mailbox's UIDVALIDITY.</returns>
		/// <exception cref="InvalidOperationException">
		/// The mailbox generation was unknown or changed during search.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public static async Task<UniqueId[]> ServerMatchesAsync (ImapClient client, string name, SearchQuery query, CancellationToken cancellationToken)
		{
			var folder = await client.GetFolderAsync (name, cancellationToken).ConfigureAwait (false);

			await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

			var validity = folder.UidValidity;
			var hits = await folder.SearchAsync (query, cancellationToken).ConfigureAwait (false);

			if (validity == 0 || folder.UidValidity != validity)
				throw new InvalidOperationException ("Mailbox identity changed during search.");

			return hits.OrderByDescending (uid => uid.Id).Select (uid => new UniqueId (validity, uid.Id)).ToArray ();
		}

		static MessageContent ReadCached (MailAccount account, Guid key, CancellationToken cancellationToken, ActionTiming timing, MessageReadProgress progress)
		{
			Stream content;
			DateTimeOffset? received = null;

			using (ActionTiming.Measure ("cache.body-open"))
			using (var lease = Open (account)) {
				var cache = lease.Account;
				var message = cache.GetCachedMembership (key);

				if (message is { Uid: > 0, InternalDate: not null } && (message.Fields & MessageSummaryItems.Flags) != 0 &&
					(message.Flags & (MessageFlags.Draft | MessageFlags.Deleted)) == 0 &&
					!message.Keywords.Contains ("$Junk", StringComparer.OrdinalIgnoreCase) && message.FolderKey == Find (cache, "INBOX")?.Key)
					received = message.InternalDate;

				content = cache.OpenRetainedContent (key, cancellationToken);
			}

			using var stream = content;
			timing.Mark ("body-open", returned: 1, messageBytes: stream.CanSeek ? stream.Length : null);

			using var phase = ActionTiming.Measure ("mime.read-parse");

			return MessageContent.Read (stream, cancellationToken, progress, received.HasValue ? (account.Id, received.Value) : null);
		}

		/// <summary>
		/// Opens a cached MIME message without making a network request.
		/// </summary>
		/// <remarks>
		/// A summary alone does not imply the content is present. Dispose the returned stream after parsing or extraction.
		/// </remarks>
		/// <param name="account">The account owning the cache.</param>
		/// <param name="key">Offline membership key.</param>
		/// <returns>A readable message stream owned by the caller.</returns>
		/// <exception cref="FileNotFoundException">
		/// The message content is not cached.
		/// </exception>
		public static Stream OpenCachedContent (MailAccount account, Guid key)
		{
			using var phase = ActionTiming.Measure ("cache.body-open");
			using var cacheLease = Open (account);
			var cache = cacheLease.Account;

			return cache.OpenRetainedContent (key);
		}

		/// <summary>
		/// Prepares the cached message for display, downloading its body on a cache miss.
		/// </summary>
		/// <remarks>
		/// A cache hit bypasses the IMAP queue. A miss tries the retained client before signing in noninteractively.
		/// </remarks>
		/// <param name="book">The account and credential store.</param>
		/// <param name="account">The account owning the message.</param>
		/// <param name="folder">Full server mailbox name.</param>
		/// <param name="key">Offline membership key.</param>
		/// <param name="connection">Owner of the reusable IMAP session reserved for this read.</param>
		/// <param name="cancellationToken">Cancellation token for waiting, downloading, and parsing.</param>
		/// <param name="timing">Receives cache and transfer milestones.</param>
		/// <param name="progress">Receives download and parse progress.</param>
		/// <param name="connectionReady">Signals when the shared connection may be used.</param>
		/// <returns>Display headers, rendered body, image references, and attachments.</returns>
		/// <exception cref="OperationCanceledException">
		/// Reading was canceled.
		/// </exception>
		public static async Task<MessageContent> ReadAsync (AccountBook book, MailAccount account, string folder, Guid key, ReaderConnection connection, CancellationToken cancellationToken, ActionTiming timing, MessageReadProgress progress, Task connectionReady)
		{
			try {
				var content = ReadCached (account, key, cancellationToken, timing, progress);

				timing.Mark ("cache-hit");
				return content;
			} catch (FileNotFoundException) {
				timing.Mark ("cache-miss");
				progress.Update ("Waiting for IMAP connection");
				// A missing body needs a download, not a new sign-in.
			}

			// Cached bodies do not need the shared IMAP connection. Only a miss joins the queue.
			await connectionReady.WaitAsync (cancellationToken).ConfigureAwait (false);

			cancellationToken.ThrowIfCancellationRequested ();

			timing.Mark ("reader-connection-granted");
			progress.Update ("Downloading message");

			if (connection.For (account.Id) is ImapClient client) {
				try {
					await DownloadAsync (account, client, folder, key, cancellationToken, progress).ConfigureAwait (false);
					timing.Mark ("downloaded");

					return ReadCached (account, key, cancellationToken, timing, progress);
				} catch (Exception ex) when (!client.IsConnected && !cancellationToken.IsCancellationRequested &&
					ex is IOException or ServiceNotConnectedException or ImapProtocolException or SocketException) {
					connection.Dispose (); // The server closed our idle connection. Retry this read once.
				}
			}

			var reader = await GetReaderAsync (book, account, connection, cancellationToken).ConfigureAwait (false);

			await DownloadAsync (account, reader, folder, key, cancellationToken, progress).ConfigureAwait (false);
			timing.Mark ("downloaded-after-connect");

			return ReadCached (account, key, cancellationToken, timing, progress);
		}

		/// <summary>
		/// Borrows an authenticated client for a known mailbox without rediscovering folders or loading a first page.
		/// </summary>
		/// <remarks>
		/// The caller serializes use of the connection. Switching accounts closes the old session;
		/// the connection owns the returned client until it is replaced or disposed.
		/// </remarks>
		internal static async Task<ImapClient> GetReaderAsync (AccountBook book, MailAccount account, ReaderConnection connection, CancellationToken cancellationToken)
		{
			if (connection.For (account.Id) is { } client)
				return client;

			connection.Dispose ();

			var reader = ImapDiagnostics.CreateClient ();

			try {
				await AccountSignIn.ConnectIndependentClientAsync (book, account, reader, cancellationToken).ConfigureAwait (false);
			} catch {
				reader.Dispose ();
				throw;
			}

			connection.Keep (account.Id, reader);
			return reader;
		}

		/// <summary>
		/// Downloads a message into the offline content store.
		/// </summary>
		/// <remarks>
		/// MailKit resolves the mailbox on the supplied session; the offline membership key, not a display index, identifies the body to cache.
		/// </remarks>
		/// <param name="account">The account owning the cache.</param>
		/// <param name="client">Authenticated IMAP client for that account.</param>
		/// <param name="folder">Full mailbox name to resolve before the download.</param>
		/// <param name="key">Offline membership key identifying the message.</param>
		/// <param name="cancellationToken">Cancellation token for resolving and downloading.</param>
		/// <param name="progress">Optional MailKit transfer progress receiver.</param>
		/// <returns>A task completing when the body is cached.</returns>
		/// <exception cref="OperationCanceledException">
		/// The download was canceled.
		/// </exception>
		public static async Task DownloadAsync (MailAccount account, ImapClient client, string folder, Guid key, CancellationToken cancellationToken, MessageReadProgress? progress)
		{
			using var cacheLease = Open (account);
			var cache = cacheLease.Account;

			using (ActionTiming.Measure ("imap.resolve-folder"))
				await client.GetFolderAsync (folder, cancellationToken).ConfigureAwait (false);

			using (ActionTiming.Measure ("imap-cache.download-body"))
				await cache.DownloadMessageAsync (client, key, cancellationToken, progress).ConfigureAwait (false);
		}

		/// <summary>
		/// Refreshes the leading rows of a known mailbox in reverse mailbox order.
		/// </summary>
		/// <remarks>
		/// Requests at least one standard page of base summaries; previews and extra headers can be loaded afterward.
		/// </remarks>
		/// <param name="account">The account owning the cache.</param>
		/// <param name="client">Authenticated IMAP client.</param>
		/// <param name="name">Full name of a previously discovered folder.</param>
		/// <param name="count">Number of rows requested; at least one standard page is requested.</param>
		/// <param name="cancellationToken">Cancellation token for fetching summaries.</param>
		/// <returns>Display rows for the refreshed first page.</returns>
		/// <exception cref="InvalidOperationException">
		/// The folder is unknown to the cache.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The refresh was canceled.
		/// </exception>
		public static async Task<InboxRow[]> RefreshVisibleAsync (MailAccount account, ImapClient client, string name, int count, CancellationToken cancellationToken)
		{
			using var cacheLease = Open (account, baseOnly: true, cancellationToken: cancellationToken);
			var cache = cacheLease.Account;
			var folder = Find (cache, name) ?? throw new InvalidOperationException ($"Unknown cached folder: {name}");
			var page = await cache.RefreshFirstPageAsync (client, folder.Key, [OrderBy.ReverseIndex], Math.Max (PageSize, count), cancellationToken).ConfigureAwait (false);

			return page.Select (summary => Row (account, summary)).ToArray ();
		}

		/// <summary>
		/// Refreshes the newest page or a continuation page of mailbox summaries.
		/// </summary>
		/// <remarks>
		/// A first-page refresh discovers folders before querying; a continuation uses the existing mailbox and its UID anchor.
		/// </remarks>
		/// <param name="account">The account owning the cache.</param>
		/// <param name="client">Authenticated IMAP client.</param>
		/// <param name="cancellationToken">Cancellation token for discovery and fetch.</param>
		/// <param name="name">Full mailbox name.</param>
		/// <param name="before">Exclusive UID anchor for an older page, or null to rediscover folders and fetch the first page.</param>
		/// <returns>Display rows for the requested page in descending mailbox order.</returns>
		/// <exception cref="InvalidOperationException">
		/// The named folder is absent from the cached folder list.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The refresh was canceled.
		/// </exception>
		public static async Task<InboxRow[]> RefreshAsync (MailAccount account, ImapClient client, CancellationToken cancellationToken, string name, UniqueId? before = null)
		{
			using var cacheLease = Open (account, baseOnly: true, cancellationToken: cancellationToken);
			var cache = cacheLease.Account;

			if (before.HasValue)
				await client.GetFolderAsync (name, cancellationToken).ConfigureAwait (false);
			else
				await cache.DiscoverFoldersAsync (client, cancellationToken).ConfigureAwait (false);

			var folder = Find (cache, name) ?? throw new InvalidOperationException ($"The IMAP server did not list {name}.");
			var page = before.HasValue ? await cache.RefreshNextPageAsync (client, folder.Key, before.Value, PageSize, SortOrder.Descending, cancellationToken).ConfigureAwait (false) :
				await cache.RefreshFirstPageAsync (client, folder.Key, [OrderBy.ReverseIndex], PageSize, cancellationToken).ConfigureAwait (false);

			return page.Select (summary => Row (account, summary)).ToArray ();
		}
	}
}
