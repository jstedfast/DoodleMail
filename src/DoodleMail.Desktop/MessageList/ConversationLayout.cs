// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using DoodleMail.Storage;
using MailKit;
using MailKit.Search;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Identifies folder entries that can carry a server-assigned conversation identifier.
	/// </summary>
	/// <remarks>
	/// The identifier groups messages within a snapshot; it does not identify a mailbox membership.
	/// Entries without one can still be threaded by their message headers.
	/// </remarks>
	internal interface IServerThreadEntry
	{
		/// <summary>
		/// Gets the conversation identifier supplied by the server.
		/// </summary>
		/// <value>The opaque thread identifier, or null when none was cached.</value>
		string? ThreadId { get; }
	}

	/// <summary>
	/// Holds the visible inventory and unexpanded condition matches from one complete mailbox snapshot.
	/// </summary>
	/// <remarks>
	/// Convert UIDs or offline keys to row offsets before combining folders. Equal UIDs in different
	/// folders and separate memberships of the same archived message remain independent.
	/// </remarks>
	internal sealed record ConversationFolder (Guid? Account, IReadOnlyList<IFolderEntry> Rows, int[][] Matches)
	{
		/// <summary>
		/// Gets the row positions whose conditions depend on uncached message content.
		/// </summary>
		internal int[][]? Unknown { get; init; }

		/// <summary>
		/// Binds the complete condition results to their rows before releasing the mailbox snapshot.
		/// </summary>
		internal static ConversationFolder Create<TRow, TKey> (Guid? account, IReadOnlyList<TRow> rows,
			Func<TRow, TKey> key, IReadOnlyList<HashSet<TKey>> hits, CancellationToken cancellationToken, IReadOnlyList<HashSet<TKey>>? unknown = null)
			where TRow : class, IFolderEntry where TKey : notnull
		{
			var positions = new Dictionary<TKey, int> (rows.Count);

			for (int i = 0; i < rows.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!positions.TryAdd (key (rows[i]), i))
					throw new InvalidOperationException ("Duplicate membership in conversation search.");
			}

			return new ConversationFolder (account, rows, Bind (positions, hits, cancellationToken)) {
				Unknown = unknown == null ? null : Bind (positions, unknown, cancellationToken)
			};
		}

		static int[][] Bind<TKey> (Dictionary<TKey, int> positions, IReadOnlyList<HashSet<TKey>> hits, CancellationToken cancellationToken) where TKey : notnull
		{
			var matches = new int[hits.Count][];

			for (int i = 0; i < hits.Count; i++) {
				int offset = 0;

				matches[i] = new int[hits[i].Count];

				foreach (var hit in hits[i]) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (!positions.TryGetValue (hit, out int position))
						throw new InvalidOperationException ("The mailbox changed during conversation search.");

					matches[i][offset++] = position;
				}
			}

			return matches;
		}

		static MailThreadIndex<(int Folder, int Row)> BuildIndex (IReadOnlyList<ConversationFolder> folders,
			out List<(int Folder, int Row)> keys, CancellationToken cancellationToken)
		{
			var summaries = new List<MessageSummary[]> ();

			keys = new List<(int Folder, int Row)> ();

			for (int i = 0; i < folders.Count; i++) {
				var folder = folders[i];
				var rows = new MessageSummary[folder.Rows.Count];

				if (folder.Account != folders[0].Account)
					throw new InvalidOperationException ("Inconsistent conversation search scope.");

				for (int j = 0; j < rows.Length; j++) {
					cancellationToken.ThrowIfCancellationRequested ();

					rows[j] = ConversationLayout.Summary (folder.Rows[j], keys.Count);
					keys.Add ((i, j));
				}

				summaries.Add (rows);
			}

			return new MailThreadIndex<(int, int)> (keys, ConversationLayout.AccountThreads (summaries, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Returns just the selected conversation, newest first, with membership in the completed search result.
		/// </summary>
		/// <remarks>
		/// Use the original result rather than testing the query again: opening an unread hit may already
		/// have changed its flags. Each folder must supply its complete visible inventory.
		/// </remarks>
		internal static (int Folder, IFolderEntry Entry, bool Matched)[] Context (IReadOnlyList<ConversationFolder> folders,
			int folder, Func<IFolderEntry, bool> selected, Func<int, IFolderEntry, bool> matches, CancellationToken cancellationToken)
		{
			var index = BuildIndex (folders, out var keys, cancellationToken);
			int anchor = keys.FindIndex (key => key.Folder == folder && selected (folders[folder].Rows[key.Row]));

			if (anchor < 0 || !matches (folder, folders[folder].Rows[keys[anchor].Row]))
				throw new InvalidOperationException ("The selected message is no longer in the search. Refresh and try again.");

			var members = index.Expand ([keys[anchor]], cancellationToken);

			return members.Select (key => (key.Folder, Entry: folders[key.Folder].Rows[key.Row]))
				.OrderByDescending (item => ((IMessageListItem) item.Entry).Received)
				.Select (item => (item.Folder, item.Entry, matches (item.Folder, item.Entry))).ToArray ();
		}

		/// <summary>
		/// Expands conditions within one account's selected folders and returns the original folder and row offsets.
		/// </summary>
		internal static List<(int Folder, int Row)> Select (MailSearchPlan.ConversationFilter filter,
			IReadOnlyList<ConversationFolder> folders, CancellationToken cancellationToken, Action<int>? reportUnknown = null)
		{
			var hits = filter.Conditions.Select (_ => new HashSet<(int, int)> ()).ToArray ();
			var unknown = filter.Conditions.Select (_ => new HashSet<(int, int)> ()).ToArray ();

			for (int i = 0; i < folders.Count; i++) {
				var folder = folders[i];

				if (folder.Matches.Length != hits.Length || (folder.Unknown != null && folder.Unknown.Length != hits.Length))
					throw new InvalidOperationException ("Inconsistent conversation search scope.");

				for (int j = 0; j < hits.Length; j++) {
					foreach (int position in folder.Matches[j]) {
						cancellationToken.ThrowIfCancellationRequested ();
						hits[j].Add ((i, position));
					}

					if (folder.Unknown != null) {
						foreach (int position in folder.Unknown[j]) {
							cancellationToken.ThrowIfCancellationRequested ();
							unknown[j].Add ((i, position));
						}
					}
				}
			}

			var index = BuildIndex (folders, out var keys, cancellationToken);

			var result = filter.SelectConfirmed (index, keys, hits, unknown, cancellationToken);

			if (result.Unknown > 0 && reportUnknown == null)
				throw new InvalidOperationException ("Conversation matches depend on uncached message content.");

			reportUnknown?.Invoke (result.Unknown);
			return result.Matches;
		}
	}

	/// <summary>
	/// Independent indicators a message contributes to a collapsed branch.
	/// </summary>
	/// <remarks>
	/// A branch combines indicators across memberships. For example, the unread and flagged
	/// indicators can come from different replies.
	/// </remarks>
	[Flags]
	internal enum ConversationStatus : byte
	{
		/// <summary>
		/// No display indicators are set.
		/// </summary>
		None = 0,

		/// <summary>
		/// At least one represented message is unread.
		/// </summary>
		Unread = 1,

		/// <summary>
		/// At least one represented message is flagged.
		/// </summary>
		Flagged = 2,

		/// <summary>
		/// At least one represented message has been answered.
		/// </summary>
		Answered = 4,

		/// <summary>
		/// At least one represented message has a visible attachment.
		/// </summary>
		Attached = 8,

		/// <summary>
		/// All display indicators are present, so inspecting more replies cannot change the result.
		/// </summary>
		All = Unread | Flagged | Answered | Attached
	}

	/// <summary>
	/// Maps conversation positions to positions in one immutable folder result.
	/// </summary>
	/// <remarks>
	/// The layout retains positions and depths; its display status index retains only identities and flags.
	/// Neither retains rows or MIME bodies. Missing memberships keep their slots rather than shifting later messages.
	/// </remarks>
	internal sealed class ConversationLayout
	{
		/// <summary>
		/// Keeps only the UID and display flags of scanned memberships for one folder result.
		/// </summary>
		/// <remarks>
		/// Scanned flags are indexed by backing position, while edits are keyed by UID and validity.
		/// An in-flight scan cannot overwrite a live edit even if the display order changes.
		/// </remarks>
		internal sealed class StatusIndex
		{
			readonly (UniqueId Uid, ConversationStatus Status)[] rows;
			readonly Dictionary<(uint Validity, uint Id), (ConversationStatus Mask, ConversationStatus Value, Guid? JournalKey)> changes = [];

			/// <summary>
			/// Allocates one slot per backing result position, independent of expansion and sort projection.
			/// </summary>
			/// <remarks>
			/// Slots initially have no known UID. Reuse the index when folding the same result,
			/// but allocate a new one when replacing the folder snapshot.
			/// </remarks>
			/// <param name="count">Total number of result positions, including unscanned and hidden rows.</param>
			internal StatusIndex (int count)
			{
				rows = new (UniqueId, ConversationStatus)[count];
			}

			/// <summary>
			/// Records a summary already read from this snapshot without retaining the display row.
			/// </summary>
			/// <param name="position">Zero-based position in the original folder result.</param>
			/// <param name="uid">Membership UID including IMAP validity, or a local UID with validity zero.</param>
			/// <param name="status">Indicators from this message alone, before applying live edits.</param>
			internal void Observe (int position, UniqueId uid, ConversationStatus status)
			{
				rows[position] = (uid, status);
			}

			/// <summary>
			/// Locates an IMAP viewport anchor in the threaded prefix of this snapshot, or -1 if not yet known.
			/// </summary>
			/// <param name="uid">The top message's UID qualified by its mailbox generation.</param>
			/// <param name="prefixLength">Number of backing positions included in the current layout.</param>
			/// <returns>The zero-based backing position, or -1 if the UID is unqualified or absent from that prefix.</returns>
			internal int IndexOfUid (UniqueId uid, int prefixLength)
			{
				if (!uid.IsValid || uid.Validity == 0)
					return -1;

				return Array.FindIndex (rows, 0, prefixLength, row => row.Uid.Validity == uid.Validity && row.Uid.Id == uid.Id);
			}

			/// <summary>
			/// Captures the hidden replies of a folded branch for Delete or Archive, excluding its already selected root.
			/// </summary>
			/// <remarks>
			/// A partial layout can still gain replies. Return null rather than moving part of a conversation
			/// or using identifiers from a different mailbox generation. Local UIDs have validity zero here.
			/// </remarks>
			/// <param name="layout">Thread layout built from this result.</param>
			/// <param name="root">Backing position of the selected branch root.</param>
			/// <param name="indented">True for nested replies, false for the single-level conversation.</param>
			/// <param name="expected">Membership UID captured from the selected root row.</param>
			/// <returns>The descendant UIDs in branch order, or null for an incomplete layout, a mismatched root or unverified replies.</returns>
			internal UniqueId[]? CaptureReplyUids (ConversationLayout layout, int root, bool indented, UniqueId expected)
			{
				if (layout.Nodes.Length != rows.Length || !expected.IsValid ||
					rows[root].Uid.Validity != expected.Validity || rows[root].Uid != expected)
					return null;

				var replies = layout.Members (root, indented).Skip (1).Select (position => rows[position].Uid).ToArray ();

				return replies.All (uid => uid.IsValid && uid.Validity == expected.Validity) ? replies : null;
			}

			/// <summary>
			/// Updates only the supplied flag bits, even if the scan has not yet reached this UID.
			/// </summary>
			/// <param name="uid">Membership UID and validity used to match subsequent observations.</param>
			/// <param name="mask">Indicators to replace, leaving other edits intact.</param>
			/// <param name="value">New state of the masked indicators.</param>
			/// <param name="journalKey">IMAP cache key for reconciliation, or null to preserve any existing key.</param>
			internal void Update (UniqueId uid, ConversationStatus mask, ConversationStatus value, Guid? journalKey = null)
			{
				var key = (uid.Validity, uid.Id);
				var previous = changes.GetValueOrDefault (key);

				changes[key] = (previous.Mask | mask, (previous.Value & ~mask) | (value & mask), journalKey ?? previous.JournalKey);
			}

			/// <summary>
			/// Gets edited IMAP memberships whose cached flags may need reconciliation even when the row is hidden.
			/// </summary>
			/// <value>The cache key and generation-qualified UID for each edit with a journal key.</value>
			internal IEnumerable<(Guid Key, UniqueId Uid)> Journaled => changes.Where (pair => pair.Value.JournalKey.HasValue)
				.Select (pair => (pair.Value.JournalKey!.Value, new UniqueId (pair.Key.Validity, pair.Key.Id)));

			/// <summary>
			/// Combines the flags of hidden descendants without I/O. The root supplies its own live flags separately.
			/// </summary>
			/// <param name="layout">Layout built from the indexed snapshot.</param>
			/// <param name="root">Backing position of the collapsed message.</param>
			/// <param name="indented">True to follow the nested branch, false to use the flat conversation.</param>
			/// <returns>The union of descendant indicators after applying edits, or none if there are no replies.</returns>
			internal ConversationStatus Replies (ConversationLayout layout, int root, bool indented)
			{
				var status = ConversationStatus.None;

				foreach (int position in layout.Members (root, indented).Skip (1)) {
					var row = rows[position];
					var updated = changes.GetValueOrDefault ((row.Uid.Validity, row.Uid.Id));

					status |= (row.Status & ~updated.Mask) | updated.Value;
					if (status == ConversationStatus.All)
						break;
				}

				return status;
			}
		}

		/// <summary>
		/// Describes one membership's place in an expanded conversation.
		/// </summary>
		/// <remarks>
		/// Folding and changing the reply order can move the node's display index without changing
		/// its backing position. Neither index is a UID or a live IMAP sequence number.
		/// </remarks>
		/// <param name="Position">Zero-based position in the original folder result.</param>
		/// <param name="Depth">Number of displayed ancestors in this layout, zero for a root.</param>
		/// <param name="HasReplies">Whether the node has children that can be folded away.</param>
		internal readonly record struct Node (int Position, int Depth, bool HasReplies);
		/// <summary>
		/// The expanded layout with replies ordered by receipt time beneath one root per conversation.
		/// </summary>
		internal readonly Node[] FlatNodes;
		/// <summary>
		/// The expanded reply trees in depth-first order, with each parent preceding its descendants.
		/// </summary>
		internal readonly Node[] Nodes;
		readonly int[] flatIndexes;
		readonly int[] indexes;

		ConversationLayout (Node[] nodes, Node[] flat)
		{
			flatIndexes = new int[nodes.Length];
			indexes = new int[nodes.Length];
			FlatNodes = flat;
			Nodes = nodes;

			for (int i = 0; i < nodes.Length; i++) {
				indexes[nodes[i].Position] = i;
				flatIndexes[flat[i].Position] = i;
			}
		}

		/// <summary>
		/// Locates a backing result position in the fully expanded layout.
		/// </summary>
		/// <param name="position">Zero-based backing position within the scanned prefix.</param>
		/// <param name="indented">True for the nested layout, false for flat replies.</param>
		/// <returns>The zero-based index before applying any folds.</returns>
		internal int Index (int position, bool indented = true) => (indented ? indexes : flatIndexes)[position];

		/// <summary>
		/// Keeps known branches in their chosen state while folding newly discovered conversations.
		/// If two conversations merge, a collapsed root takes precedence.
		/// </summary>
		/// <param name="previous">Earlier layout for the same snapshot, or null for the initial scan.</param>
		/// <param name="collapsed">Backing positions folded in the previous layout.</param>
		/// <param name="indented">True to compare nested branches, false to compare flat conversations.</param>
		/// <returns>A new set of backing positions to fold in this layout.</returns>
		internal HashSet<int> UpdatedFolds (ConversationLayout? previous, HashSet<int> collapsed, bool indented)
		{
			var folds = new HashSet<int> ();
			var openRoots = new HashSet<int> ();
			var nodes = indented ? Nodes : FlatNodes;
			int root = 0;

			foreach (var node in nodes) {
				if (node.Depth == 0)
					root = node.Position;

				if (previous == null || node.Position >= previous.Nodes.Length)
					continue;

				var old = (indented ? previous.Nodes : previous.FlatNodes)[previous.Index (node.Position, indented)];

				if (collapsed.Contains (node.Position))
					folds.Add (old.Depth == 0 ? root : node.Position);
				else if (old.Depth == 0 && old.HasReplies)
					openRoots.Add (root);
			}

			foreach (var node in nodes) {
				if (node.Depth == 0 && node.HasReplies && !openRoots.Contains (node.Position))
					folds.Add (node.Position);
			}

			return folds;
		}

		/// <summary>
		/// Restores a selection on its visible representative without opening a folded ancestor.
		/// Unscanned positions keep their provisional slots.
		/// </summary>
		/// <param name="folds">Backing positions of collapsed nodes in this layout.</param>
		/// <param name="position">Backing position of the message to represent.</param>
		/// <param name="indented">True to follow nested ancestors, false to use the flat root.</param>
		/// <returns>The backing position of the outermost folded ancestor, or the original position if visible.</returns>
		internal int VisibleRepresentative (HashSet<int> folds, int position, bool indented)
		{
			if (position >= Nodes.Length || folds.Count == 0)
				return position;

			var nodes = indented ? Nodes : FlatNodes;
			int at = Index (position, indented), depth = nodes[at].Depth;

			for (int i = at - 1; depth > 0 && i >= 0; i--) {
				if (nodes[i].Depth >= depth)
					continue;

				depth = nodes[i].Depth;

				if (folds.Contains (nodes[i].Position))
					position = nodes[i].Position;
			}

			return position;
		}

		/// <summary>
		/// Maps a visible index through the threaded prefix. Unscanned rows follow it in backing order.
		/// </summary>
		/// <param name="visible">Scanned nodes remaining after folds were applied.</param>
		/// <param name="index">Zero-based display index, possibly beyond the scanned prefix.</param>
		/// <returns>The visible node or a provisional top-level node for an unscanned message.</returns>
		internal Node NodeAt (Node[] visible, int index) => index < visible.Length ? visible[index] : new Node (Nodes.Length + (index - visible.Length), 0, false);

		/// <summary>
		/// Finds a backing position in the visible prefix or unscanned tail; hidden replies have no index.
		/// </summary>
		/// <param name="visible">Scanned nodes remaining after folds were applied.</param>
		/// <param name="position">Zero-based position in the original result.</param>
		/// <param name="indented">Whether the supplied nodes use the nested layout rather than flat replies.</param>
		/// <returns>The zero-based display index, or -1 for a hidden reply.</returns>
		internal int VisibleIndex (Node[] visible, int position, bool indented) => position >= Nodes.Length ? visible.Length + (position - Nodes.Length) :
			visible.Length == Nodes.Length ? Index (position, indented) : Array.FindIndex (visible, n => n.Position == position);

		/// <summary>
		/// Opens ancestors of a backing position to keep a selected message visible when new replies join its thread.
		/// </summary>
		/// <param name="collapsed">Set of folded backing positions from which to remove ancestors in place.</param>
		/// <param name="position">Backing position to reveal. Unscanned positions need no changes.</param>
		/// <param name="indented">True to open nested ancestors, false to open only the flat root.</param>
		internal void Reveal (HashSet<int> collapsed, int position, bool indented)
		{
			if (collapsed.Count == 0 || position >= Nodes.Length)
				return;

			var full = indented ? Nodes : FlatNodes;
			int at = Index (position, indented);
			int depth = full[at].Depth;

			for (int i = at - 1; depth > 0 && i >= 0; i--) {
				if (full[i].Depth < depth) {
					collapsed.Remove (full[i].Position);
					depth = full[i].Depth;
				}
			}
		}

		/// <summary>
		/// Enumerates the backing positions represented by a collapsed row, including the row itself.
		/// </summary>
		/// <param name="position">Backing position of the branch root in the scanned prefix.</param>
		/// <param name="indented">True for the nested branch, false for the flat layout.</param>
		/// <returns>The root position followed by all descendant positions in expanded display order.</returns>
		internal IEnumerable<int> Members (int position, bool indented)
		{
			var nodes = indented ? Nodes : FlatNodes;
			int index = Index (position, indented);
			int depth = nodes[index].Depth;

			yield return position;

			for (int i = index + 1; i < nodes.Length && nodes[i].Depth > depth; i++)
				yield return nodes[i].Position;
		}

		/// <summary>
		/// Reads summaries for a single branch from its original snapshot, batching adjacent positions.
		/// </summary>
		/// <param name="position">Backing position of the branch root.</param>
		/// <param name="indented">Whether to resolve descendants using nested reply relationships.</param>
		/// <param name="read">Reads a backing start and length, returning summaries keyed by absolute result position.</param>
		/// <param name="cancellationToken">Cancellation for each range request and the checks between requests.</param>
		/// <returns>The root and descendant summaries in backing result order, not necessarily root first.</returns>
		/// <exception cref="InvalidOperationException">
		/// A requested position is missing from its page. The branch cannot be read as a complete snapshot.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The branch read was canceled.
		/// </exception>
		internal async Task<List<IFolderEntry>> ReadMembersAsync (int position, bool indented,
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read, CancellationToken cancellationToken)
		{
			var positions = Members (position, indented).Order ().ToArray ();
			var rows = new List<IFolderEntry> (positions.Length);

			for (int i = 0; i < positions.Length;) {
				int start = i++;

				while (i < positions.Length && positions[i] == positions[i - 1] + 1 && i - start < 256)
					i++;

				cancellationToken.ThrowIfCancellationRequested ();

				var page = await read (positions[start], i - start, cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				for (int j = start; j < i; j++) {
					if (!page.TryGetValue (positions[j], out var member))
						throw new InvalidOperationException ("The conversation changed. Refresh the folder to read it.");

					rows.Add ((IFolderEntry) member);
				}
			}

			return rows;
		}

		/// <summary>
		/// Copies the server thread identifier and threading headers without retaining the display row or loading its body.
		/// </summary>
		/// <param name="entry">Folder entry supplying the headers and receipt time.</param>
		/// <param name="index">Zero-based backing position to carry through threading, not a server sequence number.</param>
		/// <returns>A threading summary with malformed reply references omitted.</returns>
		internal static MessageSummary Summary (IFolderEntry entry, int index)
		{
			return Summary (index, ((IMessageListItem) entry).Received, (entry as IServerThreadEntry)?.ThreadId,
				entry.MessageId, entry.Subject, entry.ThreadReferences);
		}

		/// <summary>
		/// Gets the same account-scoped grouping key for a replica display row and its narrow thread projection.
		/// </summary>
		/// <remarks>
		/// Prefer Gmail's unsigned conversation identity when present. The colon keeps this
		/// namespace distinct from opaque IMAP OBJECTID values.
		/// </remarks>
		internal static string? ServerThreadId (ImapThreadRow row)
		{
			return row.GmailThreadId is ulong id ? FormattableString.Invariant ($"gmail:{id}") : row.ThreadId;
		}

		/// <summary>
		/// Projects one replica thread row at its original backing position without a display envelope.
		/// </summary>
		internal static MessageSummary Summary (ImapThreadRow row)
		{
			return Summary (row.Position, row.Received, ServerThreadId (row), row.MessageId, row.Subject, row.ParentChain);
		}

		static MessageSummary Summary (int index, DateTimeOffset? received, string? threadId, string? messageId,
			string? subject, IEnumerable<string> references)
		{
			var chain = new MessageIdList ();

			foreach (var reference in references) {
				try {
					chain.Add (reference);
				} catch (ArgumentException) {
					Trace.TraceWarning ("Ignoring malformed reply reference.");
				}
			}

			return new MessageSummary (index) {
				InternalDate = received,
				ThreadId = threadId,
				Envelope = new Envelope { MessageId = messageId, Subject = subject == "(no subject)" ? null : subject },
				References = chain
			};
		}

		/// <summary>
		/// Scans every range in the snapshot independently of viewport requests.
		/// </summary>
		/// <remarks>
		/// A published prefix is provisional: later references can regroup its messages. Missing
		/// summaries leave their backing positions intact in both partial and final layouts.
		/// </remarks>
		/// <param name="count">Total number of positions in the folder snapshot.</param>
		/// <param name="read">Reads a backing start and length, returning available rows by absolute position.</param>
		/// <param name="cancellationToken">Cancellation for page reads and layout construction.</param>
		/// <param name="newestFirst">Whether flat replies should be ordered from newest to oldest.</param>
		/// <param name="publishPrefix">Optional callback awaited after building each intermediate layout.</param>
		/// <param name="initial">Summaries for a contiguous prefix starting at zero, or null to read from the beginning.</param>
		/// <returns>The layout covering the entire snapshot, including positions with no summary.</returns>
		/// <exception cref="OperationCanceledException">
		/// The scan was canceled. Previously published layouts may still be visible.
		/// </exception>
		internal static Task<ConversationLayout> ReadAsync (int count,
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read, CancellationToken cancellationToken, bool newestFirst = false,
			Func<ConversationLayout, Task>? publishPrefix = null, IReadOnlyList<MessageSummary>? initial = null)
		{
			return ReadSummariesAsync (count, async (start, length, summaries, token) => {
				var rows = await read (start, length, token);

				await Task.Run (() => {
					for (int i = start; i < start + length; i++) {
						token.ThrowIfCancellationRequested ();

						if (rows.TryGetValue (i, out var row))
							summaries.Add (Summary ((IFolderEntry) row, i));
					}
				}, token);
			}, cancellationToken, newestFirst, publishPrefix, initial);
		}

		/// <summary>
		/// Builds progressive layouts from detached summaries indexed by absolute backing position.
		/// </summary>
		/// <remarks>
		/// Only the initial seed must be contiguous. Later pages can omit retired memberships;
		/// advance by the requested window, not by the number of summaries returned. The
		/// callback has exclusive use of the list until it completes, so even a large
		/// capacity increase can be handled on the worker thread.
		/// </remarks>
		internal static async Task<ConversationLayout> ReadSummariesAsync (int count,
			Func<int, int, List<MessageSummary>, CancellationToken, Task> append, CancellationToken cancellationToken, bool newestFirst,
			Func<ConversationLayout, Task>? publishPrefix, IReadOnlyList<MessageSummary>? initial)
		{
			var summaries = initial == null ? new List<MessageSummary> () : new List<MessageSummary> (initial);
			long nextPrefix = 1024;

			for (int start = summaries.Count; start < count;) {
				cancellationToken.ThrowIfCancellationRequested ();

				int length = Math.Min (256, count - start);

				await append (start, length, summaries, cancellationToken);
				start += length;

				if (publishPrefix != null && start >= nextPrefix && start < count) {
					var prefix = await Task.Run (() => Build (summaries, start, cancellationToken, newestFirst), cancellationToken);

					cancellationToken.ThrowIfCancellationRequested ();

					await publishPrefix (prefix);
					nextPrefix *= 4;
				}
			}

			return await Task.Run (() => Build (summaries, count, cancellationToken, newestFirst), cancellationToken);
		}

		static IEnumerable<string> HeaderIds (MessageSummary summary)
		{
			if (!string.IsNullOrEmpty (summary.Envelope?.MessageId))
				yield return summary.Envelope.MessageId;

			if (summary.References != null) {
				foreach (var reference in summary.References)
					yield return reference;
			}
		}

		static string? LinkedThreadId (MessageSummary summary, Dictionary<string, string?> links)
		{
			string? match = null;

			foreach (var id in HeaderIds (summary)) {
				if (!links.TryGetValue (id, out var threadId))
					continue;

				if (threadId == null || (match != null && match != threadId))
					return null;

				match = threadId;
			}

			return match;
		}

		/// <summary>
		/// Groups a complete set of folder summaries by server thread ID and reference headers.
		/// </summary>
		/// <returns>Conversation roots, including placeholders for absent parents.</returns>
		internal static IEnumerable<MessageThread> Threads (IEnumerable<MessageSummary> summaries, CancellationToken cancellationToken)
		{
			var rows = summaries as IReadOnlyList<MessageSummary> ?? summaries.ToArray ();
			OrderBy[] order = [OrderBy.ReverseIndex];

			if (!rows.Any (summary => summary.ThreadId != null)) {
				foreach (var root in rows.Thread (ThreadingAlgorithm.References, order))
					yield return root;
				yield break;
			}

			// Older cached rows can lack IDs. Use unambiguous header links for this layout only.
			var links = new Dictionary<string, string?> (StringComparer.OrdinalIgnoreCase);

			if (rows.Any (summary => summary.ThreadId == null)) {
				foreach (var row in rows) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (row.ThreadId == null)
						continue;

					foreach (var id in HeaderIds (row)) {
						if (!links.TryAdd (id, row.ThreadId) && links[id] != row.ThreadId)
							links[id] = null;
					}
				}
			}

			foreach (var group in rows.GroupBy (summary => summary.ThreadId ?? LinkedThreadId (summary, links), StringComparer.Ordinal)) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (group.Count () == 1) {
					yield return new MessageThread (group.First ());
					continue;
				}

				var roots = group.Thread (ThreadingAlgorithm.References, order);

				if (group.Key == null || (roots.Count == 1 && roots[0].Message != null)) {
					foreach (var root in roots)
						yield return root;
					continue;
				}

				// A server thread may contain disconnected branches or an absent parent.
				// Keep each reply tree intact under the earliest real top-level message.
				var branches = roots.SelectMany (root => root.Message == null ? root.Children : [root]).ToList ();
				var parent = branches.MinBy (branch => (branch.Message!.InternalDate, branch.Message.Index));

				if (parent == null)
					continue;

				foreach (var branch in branches) {
					if (branch != parent)
						parent.Children.Add (branch);
				}

				yield return parent;
			}
		}

		/// <summary>
		/// Links the selected folders of one account for search. Summary indexes span the entire inventory.
		/// </summary>
		/// <remarks>
		/// Keep subject-based grouping within each folder. Across folders only server identifiers,
		/// copies of a Message-ID and explicit reply chains can join roots. The trees are for
		/// membership tests only, not display nesting.
		/// </remarks>
		internal static IEnumerable<MessageThread> AccountThreads (IEnumerable<IReadOnlyList<MessageSummary>> folders, CancellationToken cancellationToken)
		{
			var servers = new Dictionary<string, int> (StringComparer.Ordinal);
			var links = new Dictionary<string, int> (StringComparer.OrdinalIgnoreCase);
			var headers = new Dictionary<string, int> (StringComparer.OrdinalIgnoreCase);
			var roots = new List<MessageThread> ();
			var parents = new List<int> ();
			var stack = new Stack<MessageThread> ();
			var references = new HashSet<string> (StringComparer.OrdinalIgnoreCase);

			foreach (var folder in folders) {
				foreach (var root in Threads (folder, cancellationToken)) {
					int group = roots.Count;
					string? server = null;

					references.Clear ();
					stack.Push (root);

					while (stack.TryPop (out var node)) {
						cancellationToken.ThrowIfCancellationRequested ();

						if (node.Message is MessageSummary row) {
							server ??= row.ThreadId;
							references.UnionWith (HeaderIds (row));
						}

						foreach (var child in node.Children)
							stack.Push (child);
					}

					roots.Add (root);
					parents.Add (group);

					if (server != null) {
						if (!servers.TryAdd (server, group))
							parents[group] = servers[server];

						foreach (var id in references) {
							if (!links.TryAdd (id, parents[group]) && links[id] != parents[group])
								links[id] = -1;
						}

						continue;
					}

					foreach (var id in references) {
						if (!headers.TryAdd (id, group)) {
							parents[group] = ThreadRoot (parents, headers[id]);
							group = parents[group];
						}
					}
				}
			}

			// Attach a header-only component only when all its links agree on one server thread.
			var targets = new Dictionary<int, int> ();

			foreach (var (id, group) in headers) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!links.TryGetValue (id, out int server))
					continue;

				int root = ThreadRoot (parents, group);

				if (!targets.TryAdd (root, server) && targets[root] != server)
					targets[root] = -1;
			}

			foreach (var (root, server) in targets) {
				if (server >= 0)
					parents[root] = server;
			}

			for (int i = 0; i < roots.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (parents[i] != i)
					roots[ThreadRoot (parents, i)].Children.Add (roots[i]);
			}

			return roots.Where ((_, i) => parents[i] == i);
		}

		static int ThreadRoot (List<int> parents, int group)
		{
			while (parents[group] != group) {
				parents[group] = parents[parents[group]];
				group = parents[group];
			}

			return group;
		}

		/// <summary>
		/// Orders each thread at its earliest member in the requested sort order.
		/// </summary>
		/// <remarks>
		/// Server identifiers delimit conversations within this folder snapshot. References supply
		/// reply nesting and link older cached rows to a conversation when the headers agree.
		/// These links never change the identifiers stored in the cache.
		/// </remarks>
		/// <param name="summaries">Available summaries indexed by their zero-based backing positions.</param>
		/// <param name="count">Length of the snapshot or scanned prefix, including gaps in the summaries.</param>
		/// <param name="cancellationToken">Cancellation for grouping messages and ordering the resulting threads.</param>
		/// <param name="newestFirst">True to order flat replies by descending receipt time, false for ascending time.</param>
		/// <returns>Nested and flat layouts in which each backing position occurs once, with gaps represented by standalone nodes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Layout construction was canceled.
		/// </exception>
		internal static ConversationLayout Build (IEnumerable<MessageSummary> summaries, int count, CancellationToken cancellationToken, bool newestFirst)
		{
			var stack = new Stack<(MessageThread Thread, int Depth)> ();
			var groups = new (int Start, int Length)[count];
			var nodes = new List<Node> (count);
			var seen = new bool[count];
			var received = new DateTimeOffset?[count];
			var replyOrder = Comparer<Node>.Create ((a, b) => {
				int order = Nullable.Compare (received[a.Position], received[b.Position]);

				return order == 0 ? a.Position.CompareTo (b.Position) : newestFirst ? -order : order;
			});

			foreach (var root in Threads (summaries, cancellationToken)) {
				int first = count, start = nodes.Count;

				stack.Push ((root, 0));

				while (stack.TryPop (out var next)) {
					cancellationToken.ThrowIfCancellationRequested ();

					var (thread, depth) = next;

					if (thread.Message is { } message) {
						int pos = message.Index;

						if (seen[pos])
							continue;

						seen[pos] = true;
						received[pos] = message.InternalDate;
						first = Math.Min (first, pos);
						nodes.Add (new Node (pos, depth++, thread.Children.Count > 0));
					}

					for (int i = thread.Children.Count - 1; i >= 0; i--)
						stack.Push ((thread.Children[i], depth));
				}

				if (first < count)
					groups[first] = (start, nodes.Count - start);
			}

			var ordered = new Node[count];
			var flat = new Node[count];
			int offset = 0;

			for (int i = 0; i < count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				var (start, length) = groups[i];

				if (!seen[i]) {
					flat[offset] = ordered[offset] = new Node (i, 0, false);
					offset++;
				} else if (length > 0) {
					nodes.CopyTo (start, ordered, offset, length);

					// A missing reference can leave several top-level messages under a dummy root.
					// Use the earliest of those as the visible parent, never a nested reply.
					int parent = start;

					for (int j = start + 1; j < start + length; j++) {
						if (nodes[j].Depth != 0)
							continue;

						int order = Nullable.Compare (received[nodes[j].Position], received[nodes[parent].Position]);

						if (order < 0 || (order == 0 && nodes[j].Position < nodes[parent].Position))
							parent = j;
					}

					flat[offset] = new Node (nodes[parent].Position, 0, length > 1);

					int child = offset + 1;

					for (int j = start; j < start + length; j++) {
						if (j != parent)
							flat[child++] = new Node (nodes[j].Position, 1, false);
					}

					if (length > 2)
						Array.Sort (flat, offset + 1, length - 1, replyOrder);

					offset += length;
				}
			}

			return new ConversationLayout (ordered, flat);
		}

		/// <summary>
		/// Returns the display positions remaining after hiding descendants of the collapsed messages.
		/// </summary>
		/// <remarks>
		/// With no folds the returned array belongs to this layout. Treat it as read-only so
		/// the reverse lookup from backing positions remains valid.
		/// </remarks>
		/// <param name="collapsed">Backing positions whose descendants should be omitted.</param>
		/// <param name="indented">True for nested replies, false for flat conversations.</param>
		/// <returns>The visible nodes of the scanned prefix in display order, including the collapsed roots.</returns>
		internal Node[] Visible (HashSet<int> collapsed, bool indented = true)
		{
			var nodes = indented ? Nodes : FlatNodes;

			if (collapsed.Count == 0)
				return nodes;

			int hiddenBelow = int.MaxValue;
			var visible = new List<Node> ();

			foreach (var node in nodes) {
				if (node.Depth > hiddenBelow)
					continue;

				visible.Add (node);
				hiddenBelow = collapsed.Contains (node.Position) ? node.Depth : int.MaxValue;
			}

			return visible.ToArray ();
		}
	}
}
