// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Provides the size and page readers for a virtualized message list.
	/// </summary>
	/// <remarks>
	/// Positions belong to this snapshot, before conversation grouping. They are neither UIDs nor
	/// permanent IMAP sequence numbers. Resolve selections against this result before changing
	/// the mailbox. A missing row leaves a gap in its page rather than shifting later positions.
	/// </remarks>
	/// <param name="Count">The number of positions in the result.</param>
	/// <param name="ReadRangeAsync">Reads a zero-based start and length, returning available rows by absolute result position.</param>
	/// <param name="ReadCachedRangeAsync">Optional cache-only reader with the same range convention; missing rows are omitted.</param>
	/// <param name="ReadUidsAsync">Resolves a batch of selection identities against the open folder, without fetching message bodies. Absent on provisional results.</param>
	/// <param name="ReadKnownUidsAsync">Resolves only known, generation-qualified identities at the requested result positions, without using the network. Missing positions are omitted, never guessed.</param>
	internal sealed record FolderResult (int Count, Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> ReadRangeAsync,
		Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>>? ReadCachedRangeAsync = null,
		Func<IMailFolder, int, int, CancellationToken, Task<UniqueId[]>>? ReadUidsAsync = null,
		Func<int, int, CancellationToken, Task<IList<UniqueId>>>? ReadKnownUidsAsync = null)
	{
		/// <summary>
		/// Gets the operation that extends an unfiltered mailbox-order result after new arrivals.
		/// </summary>
		/// <remarks>
		/// The operation checks the original UID prefix against the caller's open folder.
		/// A null result requires an explicit refresh rather than shifting selections speculatively.
		/// </remarks>
		/// <value>A reader for the extended snapshot, or null when this result does not support incremental arrivals.</value>
		internal Func<IMailFolder, CancellationToken, Task<FolderResult?>>? AppendAsync { get; init; }

		/// <summary>
		/// Gets the verified ascending UID inventory shared with background summary backfill after an arrival.
		/// </summary>
		/// <value>The mailbox UID window in ascending order regardless of display direction, or null if unavailable.</value>
		internal InboxUidWindow? ArrivalIds { get; init; }

		/// <summary>
		/// Gets ordered, generation-qualified identities when the result is an IMAP UID snapshot.
		/// </summary>
		/// <remarks>
		/// An entry records membership at query time. It does not guarantee that the server
		/// still holds the message or that its summary or MIME body is cached.
		/// </remarks>
		/// <value>UIDs indexed by result position, or null if no UID snapshot was captured.</value>
		internal IReadOnlyList<UniqueId>? OrderedUids { get; init; }

		/// <summary>
		/// Gets the replica snapshot backing both the list and its conversation scan.
		/// </summary>
		/// <remarks>
		/// Resolve selections through this snapshot, not through the legacy cache's UID readers.
		/// A displayed Gmail row can represent several matching memberships.
		/// </remarks>
		internal OfflineMailStore.ImapResultSnapshot? Replica { get; init; }

		/// <summary>
		/// Gets the synchronized filing choices captured for this account and result, or null
		/// when the source is incomplete or cannot be used for offline filing.
		/// </summary>
		internal ReplicaFilingTargets? FilingTargets { get; init; }

		/// <summary>
		/// Resolves a complete range of replica selections, including every matching occurrence.
		/// </summary>
		/// <remarks>
		/// Positions are in the backing result, not the folded list. The journal must still verify
		/// the returned page's revision when committing the edit.
		/// </remarks>
		/// <exception cref="InvalidOperationException">
		/// This is not a complete replica result, the evidence changed or a position is missing.
		/// </exception>
		internal Task<ImapReplicaPage> ReadReplicaSelectionAsync (int start, int count, CancellationToken cancellationToken)
		{
			if (Replica is not { IsComplete: true, Unconfirmed: 0 } snapshot)
				throw new InvalidOperationException ("Select messages from a complete replica result.");

			return Task.Run (() => {
				var page = snapshot.Read (start, count, cancellationToken);

				if (!page.IsCurrent || !page.IsComplete || page.Messages.Count != count)
					throw new InvalidOperationException ("The message selection changed. Refresh the folder and try again.");

				return page;
			}, cancellationToken);
		}

		/// <summary>
		/// Gets the number of results excluded because the available evidence could not decide a match.
		/// </summary>
		internal int UnknownCount { get; init; }

		/// <summary>
		/// Describes incomplete coverage without presenting an undecided message as a miss.
		/// </summary>
		internal string? CoverageWarning {
			get {
				if (Replica is { IsComplete: false })
					return "Partial results. The mailbox inventory is incomplete.";

				if (UnknownCount == 0)
					return null;

				return Replica != null ? $"Partial results. {Count:N0} confirmed matches. {UnknownCount:N0} unconfirmed." :
					$"Partial results. {Count:N0} confirmed matches. {UnknownCount:N0} unconfirmed because message bodies aren't cached.";
			}
		}

		/// <summary>
		/// Locates a known server membership without fetching rows or matching a reused UID from a different generation.
		/// </summary>
		/// <param name="uid">The membership UID and UIDVALIDITY captured for this mailbox.</param>
		/// <returns>The zero-based result position, or -1 if the snapshot is unavailable or lacks that qualified UID.</returns>
		internal int IndexOfUid (UniqueId uid)
		{
			if (uid.Validity != 0 && uid.IsValid && OrderedUids is { } ids) {
				for (int i = 0; i < ids.Count; i++) {
					if (ids[i].Validity == uid.Validity && ids[i].Id == uid.Id)
						return i;
				}
			}

			return -1;
		}

		/// <summary>
		/// Gets the archive membership UIDs in result order for a local query.
		/// </summary>
		/// <remarks>
		/// Copies can share the same archived message bytes. Resolve these UIDs only in the
		/// originating folder so a flag edit affects the selected membership.
		/// </remarks>
		/// <value>Local folder UIDs indexed by result position, or null for other result types.</value>
		internal IReadOnlyList<long>? LocalUids { get; init; }

		/// <summary>
		/// Gets the IMAP cache membership keys in result order for an offline key snapshot.
		/// </summary>
		/// <remarks>
		/// These are not server UIDs. Recheck the originating folder and membership
		/// before using a key to open cached content.
		/// </remarks>
		internal IReadOnlyList<Guid>? CachedKeys { get; init; }

		/// <summary>
		/// Creates a virtual result over a subset of the original positions in display order.
		/// </summary>
		/// <remarks>
		/// Called off the UI thread. Page reads, date jumps and bulk selections must all use
		/// the same reduced membership inventory, never positions in the original view.
		/// </remarks>
		internal Func<List<int>, CancellationToken, FolderResult>? SelectPositions { get; init; }

		/// <summary>
		/// Reads filter fields from the captured IMAP keys without a server connection.
		/// </summary>
		/// <remarks>
		/// Only an append-only provisional result can reuse rows from a previous batch.
		/// A sorted UID snapshot always reads its own positions.
		/// </remarks>
		internal Func<SearchRefinement.Source, SearchRefinement.Row[]?, CancellationToken, SearchRefinement.Row[]>? ReadDetails { get; init; }

		/// <summary>
		/// Gets the exclusive UID bound and direction of a complete, unfiltered IMAP mailbox-order snapshot.
		/// </summary>
		/// <remarks>
		/// The bound separates the captured inventory from later arrivals within the same generation.
		/// Gaps in the UID sequence prevent deriving individual UIDs from row indexes.
		/// </remarks>
		/// <value>The captured UIDNEXT and sort direction, or null when the result cannot provide that bound.</value>
		internal (UniqueId Next, bool Descending)? MailboxOrder { get; init; }

		/// <summary>
		/// Indicates that the selected mailbox had no saved UID inventory for its current window.
		/// </summary>
		/// <remarks>
		/// Even a full cache of envelopes cannot establish their sequence positions. The background
		/// connection can collect the inventory before conversation grouping reads the whole folder.
		/// </remarks>
		internal bool NeedsUidInventory { get; init; }

		/// <summary>
		/// Gets the operation that removes known memberships from a Flagged view in the original sort order.
		/// </summary>
		/// <remarks>
		/// Invoke only after clearing the flags. The operation rejects UIDs from another mailbox
		/// generation and produces a new snapshot without changing any flags itself.
		/// </remarks>
		/// <value>A function that removes the supplied UIDs without another search, or null if the result does not support removal.</value>
		internal Func<HashSet<UniqueId>, CancellationToken, Task<FolderResult>>? WithoutFlagsAsync { get; init; }
	}

	/// <summary>
	/// Supplies folder rows and message content to the desktop reader.
	/// </summary>
	/// <remarks>
	/// Pass rows back to the source that produced them: local archive identifiers and IMAP cache keys are not interchangeable.
	/// </remarks>
	internal interface IFolderSource
	{
		/// <summary>
		/// Gets the folder name.
		/// </summary>
		/// <remarks>
		/// For an IMAP source this includes the server's hierarchy, not just the last path component.
		/// </remarks>
		/// <value>The local folder name or full IMAP mailbox name.</value>
		string Name { get; }

		/// <summary>
		/// Opens a paged view using locally available summaries.
		/// </summary>
		/// <remarks>
		/// A sparse cache can yield fewer matches than an online search. The result count describes the local view.
		/// </remarks>
		/// <param name="query">Filter and sort settings for the view.</param>
		/// <param name="cancellationToken">Cancellation token for preparing the result.</param>
		/// <returns>The cached result size and a reader for its pages.</returns>
		/// <exception cref="InvalidOperationException">
		/// The search needs capabilities available only on a live server.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The query was canceled.
		/// </exception>
		Task<FolderResult> QueryCachedAsync (FolderQuery query, CancellationToken cancellationToken);

		/// <summary>
		/// Loads a message and prepares its body and attachments for the reader.
		/// </summary>
		/// <remarks>
		/// Reading a summary row does not imply the complete MIME message is present locally. An IMAP source may need to download it.
		/// </remarks>
		/// <param name="row">An entry from this folder.</param>
		/// <param name="cancellationToken">Cancellation token for loading and parsing.</param>
		/// <param name="timing">The action to receive read milestones.</param>
		/// <param name="progress">Receives transfer and parsing updates.</param>
		/// <param name="connectionReady">Signals when queued folder work may proceed; an IMAP cache hit need not wait.</param>
		/// <returns>The prepared reader content.</returns>
		/// <exception cref="OperationCanceledException">
		/// The read was canceled.
		/// </exception>
		Task<MessageContent> ReadAsync (IFolderEntry row, CancellationToken cancellationToken, ActionTiming timing, MessageReadProgress progress, Task connectionReady);

		/// <summary>
		/// Opens the locally stored MIME source without fetching it from a server.
		/// </summary>
		/// <remarks>
		/// Use the original source to resolve attachment part paths; the rendered reader document does not contain the full MIME tree.
		/// </remarks>
		/// <param name="row">An entry from this folder whose content is available locally.</param>
		/// <returns>A readable message stream for the caller to dispose.</returns>
		Stream OpenContent (IFolderEntry row);
	}

	/// <summary>
	/// Adapts a local archive folder to the virtualized reader.
	/// </summary>
	/// <remarks>
	/// Rows come from the local archive index. Reading the original MIME stream is deferred until the reader needs the message content.
	/// </remarks>
	internal sealed class LocalFolderSource : IFolderSource
	{
		readonly LocalFolder folder;

		/// <summary>
		/// Selects the archive folder used for queries and message streams.
		/// </summary>
		/// <remarks>
		/// Construction binds the source to this folder; it does not query the index or open a message stream.
		/// </remarks>
		/// <param name="folder">The local folder backing this source.</param>
		public LocalFolderSource (LocalFolder folder)
		{
			this.folder = folder;
		}

		/// <summary>
		/// Gets the name of the local archive folder.
		/// </summary>
		/// <remarks>
		/// Reflects the backing archive folder's name rather than an IMAP mailbox path.
		/// </remarks>
		/// <value>The name of the folder that supplies these archive rows.</value>
		public string Name { get { return folder.Name; } }

		/// <summary>
		/// Reads all local memberships and the message-level evidence for a combined conversation search.
		/// </summary>
		internal Task<ConversationFolder> ReadConversationAsync (FolderQuery[] conditions, MailSearchHighlights? highlights, CancellationToken cancellationToken)
		{
			return Task.Run (() => {
				var plans = conditions.Select (condition => condition.Plan ?? throw new InvalidOperationException (condition.Unsupported)).ToArray ();
				var (rows, hits) = folder.QueryConversation (plans, highlights, cancellationToken);

				return ConversationFolder.Create (null, rows, row => row.Uid, hits, cancellationToken);
			}, cancellationToken);
		}

		/// <summary>
		/// Searches the archive index and prepares a paged view of matching messages.
		/// </summary>
		/// <remarks>
		/// Captures folder membership UIDs, not archive-wide message IDs, in display order.
		/// Page reads omit missing memberships without renumbering the remaining positions.
		/// </remarks>
		/// <param name="query">Filter text, sort field, and sort direction for the local view.</param>
		/// <param name="cancellationToken">Cancellation token for preparing the view.</param>
		/// <returns>The number of matching UIDs and a reader for ranges of archive rows.</returns>
		/// <exception cref="InvalidOperationException">
		/// The query has no search plan that can run against the local archive.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The archive query was canceled.
		/// </exception>
		public Task<FolderResult> QueryCachedAsync (FolderQuery query, CancellationToken cancellationToken)
		{
			return Task.Run (() => {
				var plan = query.Plan ?? throw new InvalidOperationException (query.Unsupported);
				var highlights = query.Text.Length == 0 ? null : new MailSearchHighlights (plan);
				IReadOnlyDictionary<long, string>? snippets = null;
				long[] ids;

				if (query.Text.Length == 0)
					ids = folder.Query (query.Text, query.Field, query.Descending, query.Filter, cancellationToken);
				else
					(ids, snippets) = folder.QueryWithSnippets (plan, query.Field, query.Descending, query.Filter, cancellationToken);

				return LocalResult (ids, highlights, snippets);
			}, cancellationToken);
		}

		FolderResult LocalResult (long[] ids, MailSearchHighlights? highlights, IReadOnlyDictionary<long, string>? snippets)
		{
			return new FolderResult (ids.Length, (start, count, operationCancellationToken) => Task.Run<IReadOnlyDictionary<int, object>> (() => {
				using var phase = ActionTiming.Measure ("cache.page");
				var rows = new Dictionary<int, object> ();
				int end = start + count;

				for (int pos = start; pos < end;) {
					operationCancellationToken.ThrowIfCancellationRequested ();

					int length = Math.Min (200, end - pos);
					var batch = folder.ReadRows (ids.AsSpan (pos, length), highlights).ToDictionary (r => r.Uid);

					for (int i = 0; i < length; i++) {
						if (batch.TryGetValue (ids[pos + i], out var row))
							rows.Add (pos + i, snippets != null && snippets.TryGetValue (row.Uid, out var snippet) ? row with { Preview = snippet } : row);
					}

					pos += length;
				}

				return rows;
			}, operationCancellationToken), ReadUidsAsync: (_, start, count, _) => Task.FromResult (
				Array.ConvertAll (ids[start..(start + count)], uid => new UniqueId (folder.UidValidity, checked ((uint) uid))))) {
				LocalUids = ids,
				SelectPositions = (positions, _) => LocalResult (positions.Select (i => ids[i]).ToArray (), highlights, snippets)
			};
		}

		/// <summary>
		/// Opens the original MIME content of an archived message.
		/// </summary>
		/// <remarks>
		/// The row must be an archive row belonging to this folder. Its folder membership UID,
		/// not its archive-wide message ID, locates the original message.
		/// </remarks>
		/// <param name="row">Archive row identifying the folder membership.</param>
		/// <returns>A read-only stream for the caller to dispose.</returns>
		/// <exception cref="KeyNotFoundException">
		/// This folder does not contain the row's UID.
		/// </exception>
		/// <exception cref="InvalidCastException">
		/// The supplied row is not an archive row.
		/// </exception>
		public Stream OpenContent (IFolderEntry row)
		{
			return folder.OpenMessage (((ArchiveRow) row).Uid);
		}

		/// <summary>
		/// Prepares an archived message for display in the reader.
		/// </summary>
		/// <remarks>
		/// Waits for queued work before opening the archive stream, then parses the MIME content off the calling thread.
		/// </remarks>
		/// <param name="row">Archive row identifying the message in this folder.</param>
		/// <param name="cancellationToken">Cancellation token for waiting and preparing the message.</param>
		/// <param name="timing">Action that records the body-open milestone.</param>
		/// <param name="progress">Receiver for parsing and preparation updates.</param>
		/// <param name="connectionReady">Task signaling that this queued read may proceed.</param>
		/// <returns>Display headers, rendered body, image mappings, and attachment descriptors.</returns>
		/// <exception cref="OperationCanceledException">
		/// Waiting or message preparation was canceled.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The archive row's UID is no longer in this folder.
		/// </exception>
		/// <exception cref="InvalidCastException">
		/// The supplied entry is not an archive row.
		/// </exception>
		/// <exception cref="FormatException">
		/// The stored content could not be parsed as a MIME message.
		/// </exception>
		public async Task<MessageContent> ReadAsync (IFolderEntry row, CancellationToken cancellationToken, ActionTiming timing, MessageReadProgress progress, Task connectionReady)
		{
			await connectionReady.WaitAsync (cancellationToken).ConfigureAwait (false);

			return await Task.Run (() => {
				Stream content;

				using (ActionTiming.Measure ("cache.body-open"))
					content = OpenContent (row);

				using var stream = content;

				timing.Mark ("body-open", returned: 1, messageBytes: stream.CanSeek ? stream.Length : null);

				using var phase = ActionTiming.Measure ("mime.read-parse");

				return MessageContent.Read (stream, cancellationToken, progress);
			}, cancellationToken).ConfigureAwait (false);
		}
	}

	/// <summary>
	/// Combines offline IMAP summaries with server-backed page and body retrieval.
	/// </summary>
	/// <remarks>
	/// The view can display cached IMAP summaries without fetching every MIME body. Opening a message is a separate operation from enumerating its row.
	/// </remarks>
	internal sealed class ImapFolderSource : IFolderSource
	{
		readonly Func<CancellationToken, Task<ImapClient>> getClient;
		readonly ReaderConnection connection;
		readonly Func<Task> serviceRead;
		readonly MailAccount account;
		readonly AccountBook book;
		readonly string name;

		/// <summary>
		/// Connects a mailbox view to its offline cache and serialized IMAP work queue.
		/// </summary>
		/// <remarks>
		/// Construction neither selects the mailbox nor initiates sign-in. The source borrows clients
		/// on demand; the caller retains ownership of the session and must serialize access to it.
		/// </remarks>
		/// <param name="account">The account owning the mailbox.</param>
		/// <param name="name">Full server mailbox name.</param>
		/// <param name="book">Credential store used if reading requires sign-in.</param>
		/// <param name="connection">The reusable session for reading messages.</param>
		/// <param name="getClient">Obtains an authenticated client for a query or page request.</param>
		/// <param name="serviceRead">Allows pending reader work between sort batches.</param>
		public ImapFolderSource (MailAccount account, string name, AccountBook book, ReaderConnection connection,
			Func<CancellationToken, Task<ImapClient>> getClient, Func<Task> serviceRead)
		{
			this.account = account;
			this.name = name;
			this.book = book;
			this.connection = connection;
			this.getClient = getClient;
			this.serviceRead = serviceRead;
		}

		/// <summary>
		/// Gets the full IMAP mailbox name.
		/// </summary>
		/// <remarks>
		/// Preserves the full server name used to locate the same mailbox in the offline cache.
		/// </remarks>
		/// <value>The mailbox name supplied when this source was created.</value>
		public string Name { get { return name; } }

		readonly bool preferHideDeleted = Preferences.User.Get<bool> ("hideDeleted");

		/// <summary>
		/// Reads cached arrival metadata for body ranking on a worker thread, applying the folder's normal search filters.
		/// </summary>
		internal (Guid Key, DateTimeOffset? InternalDate, bool? IsDeleted)[] CachedArrivals (FolderQuery query, CancellationToken cancellationToken)
		{
			return ImapInbox.CachedArrivals (account, name, query.Criteria (HideDeleted), cancellationToken);
		}

		/// <summary>
		/// Searches locally decidable predicates and reports whether the last synchronized inventory was covered.
		/// </summary>
		/// <returns>True when all matches have been reported on the scanning thread and no server query is necessary.</returns>
		internal Task<bool> SearchCachedAsync (FolderQuery query, Action<CachedSearchProgress, InboxRow[]> progress, CancellationToken cancellationToken)
		{
			var criteria = query.Criteria (HideDeleted);

			return Task.Run (() => ImapInbox.SearchCachedFolder (account, name, criteria, progress, cancellationToken, ImapAttachmentMatches.Create (query.Plan)), cancellationToken);
		}

		/// <summary>
		/// Reads a complete conversation inventory without connecting, or returns null for a partial cache.
		/// </summary>
		internal Task<ConversationFolder?> CachedConversationAsync (FolderQuery[] conditions, MailSearchPlan? plan, CancellationToken cancellationToken)
		{
			return Task.Run (() => ImapInbox.CachedConversation (account, name, conditions, HideDeleted, ImapAttachmentMatches.Create (plan), cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Captures the online condition matches and threading headers while the caller owns the reader queue.
		/// </summary>
		internal Task<ConversationFolder> SearchConversationAsync (FolderQuery[] conditions, MailSearchPlan? plan, CancellationToken cancellationToken)
		{
			return Task.Run (async () => {
				var client = await getClient (cancellationToken);

				return await ImapInbox.SearchConversationAsync (account, client, name, conditions, HideDeleted,
					ImapAttachmentMatches.Create (plan), serviceRead, cancellationToken);
			}, cancellationToken);
		}

		bool HideDeleted {
			get {
				return preferHideDeleted && connection.For (account.Id) is { } client && !FolderActions.MarksDeletedInPlace (client);
			}
		}

		/// <summary>
		/// Streams confirmed cached matches without borrowing the reader's IMAP connection.
		/// </summary>
		/// <remarks>
		/// Progress identifies cached memberships, not positions in the eventual server result.
		/// A sparse cache can confirm some matches without identifying the whole result.
		/// </remarks>
		/// <param name="query">Text and membership flags to match against locally available data.</param>
		/// <param name="progress">Callback on the scanning thread receiving cumulative coverage and newly confirmed membership keys.</param>
		/// <param name="incomplete">Notifies the caller that IMAP can start, or null to request a preview only.</param>
		/// <param name="cancellationToken">Cancels the cache scan independently of the server query.</param>
		/// <returns>The verified mailbox window and ordered result, or null for a provisional scan.</returns>
		/// <exception cref="InvalidOperationException">
		/// The query requires native Gmail or fuzzy search support unavailable in the cache.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The query specifies an unknown membership filter.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The scan was canceled. Previously reported matches may already have been displayed.
		/// </exception>
		internal Task<(MailboxPositions Window, FolderResult Result)?> ScanCachedAsync (FolderQuery query,
			Action<CachedSearchProgress, IReadOnlyList<Guid>> progress, Action? incomplete, CancellationToken cancellationToken)
		{
			var criteria = query.Criteria (HideDeleted);

			return Task.Run<(MailboxPositions, FolderResult)?> (() => {
				var result = ImapInbox.ScanCachedMatches (account, name, criteria, query.Field, query.Descending, progress, incomplete, cancellationToken);

				if (result is not { } cached)
					return null;

				return (cached.Window, SnapshotResult (cached.Snapshot, cached.Uids, null, query.Filter == FolderFilter.Flagged, ImapAttachmentMatches.Create (query.Plan)));
			}, cancellationToken);
		}

		/// <summary>
		/// Creates a paged mailbox view without querying the IMAP server.
		/// </summary>
		/// <remarks>
		/// Unfiltered mailbox order pages over cached summaries; other views first capture matching membership keys in the requested order.
		/// </remarks>
		/// <param name="query">Filter and ordering to apply to locally available summaries.</param>
		/// <param name="cancellationToken">Cancellation token for preparing the local view.</param>
		/// <returns>The local result count and a reader keyed by absolute result position.</returns>
		/// <exception cref="InvalidOperationException">
		/// The query requires native Gmail or fuzzy search support unavailable in the cache.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The cache query was canceled.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested sort field or membership filter is unsupported.
		/// </exception>
		public Task<FolderResult> QueryCachedAsync (FolderQuery query, CancellationToken cancellationToken)
		{
			return Task.Run (() => {
				if (!HideDeleted && !query.IsFiltered && query.Field == MailSortField.Index)
					return ImapInbox.CachedMailboxOrder (account, name, query.Descending, cancellationToken);

				var (key, validity, keys) = ImapInbox.CachedSorted (account, name, query.Criteria (HideDeleted), query.Field, query.Descending, cancellationToken);
				var attachments = ImapAttachmentMatches.Create (query.Plan);

				return CachedResult (keys, attachments) with {
					ReadKnownUidsAsync = (start, count, operationCancellationToken) => Task.Run (() =>
						ImapInbox.CachedHitUids (account, name, key, validity, keys[start..(start + count)], operationCancellationToken), operationCancellationToken)
				};
			}, cancellationToken);
		}

		/// <summary>
		/// Pages through confirmed offline matches without granting bulk selection on a partial search.
		/// </summary>
		internal FolderResult CachedResult (Guid[] keys, ImapAttachmentMatches? attachments)
		{
			return new FolderResult (keys.Length, (start, count, operationCancellationToken) => Task.Run<IReadOnlyDictionary<int, object>> (() => {
				using var phase = ActionTiming.Measure ("cache.page");

				if (count == 0)
					return new Dictionary<int, object> ();

				var rows = ImapInbox.CachedHits (account, name, keys[start..(start + count)], operationCancellationToken, attachments).ToDictionary (r => r.Key);
				var result = new Dictionary<int, object> ();

				for (int i = start; i < start + count; i++) {
					if (rows.TryGetValue (keys[i], out var row))
						result.Add (i, row);
				}

				return result;
			}, operationCancellationToken)) {
				CachedKeys = keys,
				ReadDetails = (source, prefix, cancellationToken) => ImapInbox.ReadRefinement (account, name, source, null, keys, cancellationToken, prefix),
				SelectPositions = (positions, _) => CachedResult (positions.Select (i => keys[i]).ToArray (), attachments)
			};
		}

		/// <summary>
		/// Opens a paged server view for the requested filter and order.
		/// </summary>
		/// <remarks>
		/// An unfiltered mailbox-index view can use server positions only while they still describe
		/// the captured mailbox. Other views page through an ordered UID snapshot. The caller must
		/// serialize online reads with other work on the shared IMAP session.
		/// </remarks>
		/// <param name="query">Filter and ordering for matching messages.</param>
		/// <param name="cancellationToken">Cancellation token for preparing the view.</param>
		/// <param name="refreshFirstPage">Whether a mailbox-order view needs a fresh leading page.</param>
		/// <param name="removed">Verified source removals that may account for the entire change in mailbox order.</param>
		/// <param name="progress">Reports completed and total undecided UIDs on the worker thread for each server text check.</param>
		/// <returns>The result size and both online and cache-only page readers.</returns>
		/// <exception cref="InvalidOperationException">
		/// The search requires a server capability that the session does not advertise.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The query specifies an unknown membership filter.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The query was canceled.
		/// </exception>
		public Task<FolderResult> QueryServerAsync (FolderQuery query, CancellationToken cancellationToken, bool refreshFirstPage = false,
			IReadOnlyList<UniqueId>? removed = null, Action<int, int>? progress = null)
		{
			return Task.Run (async () => {
				var client = await getClient (cancellationToken);

				if (!HideDeleted && !query.IsFiltered && query.Field == MailSortField.Index)
					return await ImapInbox.OpenMailboxOrderAsync (account, getClient, name, query.Descending, cancellationToken, refreshFirstPage, removed);

				var attachments = ImapAttachmentMatches.Create (query.Plan);
				int unknown = 0;
				var (snapshot, uids, current) = await ImapInbox.OpenSnapshotAsync (account, client, name, query, HideDeleted, serviceRead,
					cancellationToken, attachments, _ => unknown++, progress);

				return SnapshotResult (snapshot, uids, current, query.Filter == FolderFilter.Flagged, attachments, unknown);
			}, cancellationToken);
		}

		FolderResult SnapshotResult (OfflineImapQuerySnapshot snapshot, UniqueId[] uids, Func<bool>? current, bool flagged, ImapAttachmentMatches? attachments, int unknown = 0)
		{
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> readCached = (start, count, cancellationToken) =>
				Task.Run (() => ImapInbox.ReadCachedSnapshot (account, snapshot, start, count, cancellationToken, attachments), cancellationToken);

			// A cache-only snapshot must neither reconnect for paging nor seed a membership removed since the scan.
			return new FolderResult (snapshot.Count, current == null ? readCached : (start, count, cancellationToken) => Task.Run (async () =>
					await ImapInbox.ReadSnapshotAsync (account, await getClient (cancellationToken), snapshot, start, count, cancellationToken, attachments), cancellationToken),
					readCached,
					(_, start, count, _) => Task.FromResult (uids[start..(start + count)]),
					(start, count, cancellationToken) => Task.Run (() => ImapInbox.ResolveSnapshotUids (account, name, snapshot.FolderKey, snapshot.UidValidity,
						new ArraySegment<UniqueId> (uids, start, count), current?.Invoke () == true, cancellationToken), cancellationToken)) {
				OrderedUids = uids,
				UnknownCount = unknown,
				ReadDetails = (source, _, cancellationToken) => {
					using var lease = ImapInbox.OpenFlagJournal (account, cancellationToken);
					var rows = SearchRefinement.ReadSnapshot (lease.Account, snapshot, source, cancellationToken);

					if (attachments != null) {
						for (int i = 0; i < rows.Length; i++) {
							if (attachments.FetchedTypes (uids[i]) is { } types)
								rows[i] = rows[i] with { Types = types, Protection = attachments.FetchedProtection (uids[i]) };
						}
					}

					return rows;
				},
				SelectPositions = (positions, cancellationToken) => {
					var kept = positions.Select (i => uids[i]).ToArray ();
					using var lease = ImapInbox.OpenFlagJournal (account, cancellationToken);
					var subset = lease.Account.CreateQuerySnapshot (snapshot.FolderKey, snapshot.UidValidity, kept);

					return SnapshotResult (subset, kept, current, false, attachments, unknown);
				},
				WithoutFlagsAsync = !flagged ? null : (removed, cancellationToken) => Task.Run (() => {
					if (removed.Any (id => id.Validity != snapshot.UidValidity))
						throw new MailboxPositionsChangedException ();

					var kept = uids.Where (id => !removed.Contains (id)).ToArray ();
					using var lease = ImapInbox.OpenFlagJournal (account, cancellationToken);
					var subset = lease.Account.CreateQuerySnapshot (snapshot.FolderKey, snapshot.UidValidity, kept);

					return SnapshotResult (subset, kept, current, true, attachments, unknown);
				}, cancellationToken)
			};
		}

		/// <summary>
		/// Prepares an IMAP message for display, fetching its body on a cache miss.
		/// </summary>
		/// <remarks>
		/// Uses the offline membership key rather than a sequence position. Cached bodies do not require the shared IMAP connection.
		/// </remarks>
		/// <param name="row">IMAP row identifying the message in this mailbox.</param>
		/// <param name="cancellationToken">Cancellation token for waiting, fetching, and preparing the message.</param>
		/// <param name="timing">Action that records cache and download milestones.</param>
		/// <param name="progress">Receiver for transfer and preparation updates.</param>
		/// <param name="connectionReady">Task signaling that a cache miss may use the shared connection.</param>
		/// <returns>Display headers, rendered body, image mappings, and attachment descriptors.</returns>
		/// <exception cref="OperationCanceledException">
		/// Message retrieval or preparation was canceled.
		/// </exception>
		/// <exception cref="InvalidCastException">
		/// The supplied entry is not an IMAP inbox row.
		/// </exception>
		/// <exception cref="FormatException">
		/// The retrieved content could not be parsed as a MIME message.
		/// </exception>
		public Task<MessageContent> ReadAsync (IFolderEntry row, CancellationToken cancellationToken, ActionTiming timing, MessageReadProgress progress, Task connectionReady)
		{
			return Task.Run (() => ImapInbox.ReadAsync (book, account, name, ((InboxRow) row).Key, connection, cancellationToken, timing, progress, connectionReady), cancellationToken);
		}

		/// <summary>
		/// Opens a previously cached IMAP message as a MIME stream.
		/// </summary>
		/// <remarks>
		/// The IMAP row must identify a downloaded body. This path never requests the missing content from the server.
		/// </remarks>
		/// <param name="row">IMAP row whose membership key identifies the cached content.</param>
		/// <returns>A readable stream for the caller to dispose.</returns>
		/// <exception cref="FileNotFoundException">
		/// The message body is not cached.
		/// </exception>
		/// <exception cref="InvalidCastException">
		/// The supplied row is not an IMAP row.
		/// </exception>
		public Stream OpenContent (IFolderEntry row)
		{
			return ImapInbox.OpenCachedContent (account, ((InboxRow) row).Key);
		}
	}
}
