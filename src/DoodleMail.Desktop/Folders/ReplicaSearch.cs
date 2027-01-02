// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Binds one account's combined search to the exact folders and occurrence slots used for display.
	/// </summary>
	/// <remarks>
	/// The outer list can reorder or refine hits and interleave other accounts. Only the original
	/// replica positions address the snapshot. A Unified Inbox also retains the UID-to-slot mapping
	/// for selections that have never loaded a display row.
	/// </remarks>
	internal sealed class ReplicaSearch
	{
		readonly Dictionary<Guid, (Location Target, string Path, MailSearchHighlights Highlights)> folders = [];
		readonly Dictionary<Location, ReplicaFilingTargets> targets = [];
		readonly Dictionary<uint, int> inboxPositions = [];

		ReplicaSearch (ReplicaSearch original, int position)
		{
			Owner = original.Owner;
			Store = original.Store;
			folders = original.folders;
			Snapshot = original.Snapshot.SelectPositions ([position]);
		}

		/// <summary>
		/// Tests account coverage before folder predicates can hide a missing mailbox. An Inbox
		/// alone suffices for the Unified Inbox, but not for an account or subtree search.
		/// An explicit refresh also checks for new or removed mailboxes.
		/// </summary>
		internal static bool NeedsListing (MailAccount account, IReadOnlyList<ImapFolderInfo> saved, Location target,
			SearchArea area, FolderQuery query, bool refresh = false)
		{
			return (refresh || saved.FirstOrDefault ()?.HasListing != true) && (area.Scope == SearchScope.AllAccounts ||
				target.Account == account && area.Scope is SearchScope.CurrentAccount or SearchScope.Subfolders) &&
				query.ForAccount (account).CanMatch;
		}

		/// <summary>
		/// Captures a cache-only search on a worker thread. For conversation filters the tree
		/// supplies the names needed to resolve each operand independently on this thread.
		/// </summary>
		internal ReplicaSearch (ReplicaAccount owner, (Location Target, string Path, FolderQuery Query)[] scope,
			bool hideDeleted, CancellationToken cancellationToken, bool trackContent = false)
			: this (owner, scope, hideDeleted, cancellationToken, trackContent, null)
		{
		}

		/// <summary>
		/// Binds a foreground IMAP search to replica positions, preserving the local
		/// view filters, sort order and matching Gmail placements.
		/// </summary>
		internal static async Task<ReplicaSearch> QueryServerAsync (ReplicaAccount owner,
			(Location Target, string Path, FolderQuery Query)[] scope, bool hideDeleted, CancellationToken cancellationToken)
		{
			var answers = await owner.ResolveSearchAsync (scope, cancellationToken).ConfigureAwait (false);

			return new ReplicaSearch (owner, scope, hideDeleted, cancellationToken, false, answers);
		}

		ReplicaSearch (ReplicaAccount owner, (Location Target, string Path, FolderQuery Query)[] scope,
			bool hideDeleted, CancellationToken cancellationToken, bool trackContent, Dictionary<Guid, MailSearchPlan[]>? answers)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (scope.Length == 0 || scope.Any (item => item.Target.Account != owner.Account))
				throw new ArgumentException ("Select folders from one replica account.", nameof (scope));

			Owner = owner;
			Store = owner.Bind (scope[0].Target.Folder).Store;

			var inventory = ReplicaFilingTargets.CaptureSearch (owner.Account, Store, out long revision);
			var order = scope[0].Query;
			var conversation = order.Plan is { } submitted && order.SearchesThreads ? new MailSearchHighlights (submitted) : null;
			var evidence = new List<(Guid Key, FolderQuery Query, bool HideDeleted)> ();
			var plans = new Dictionary<Guid, MailSearchPlan> ();
			var filters = new Dictionary<(MailSearchPlan, FolderFilter, bool), (MailSearchPlan Plan, MailSearchHighlights Highlights)> ();

			foreach (var (target, path, query) in scope) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (answers == null && (!query.CanSearchReplica || query.Plan == null))
					throw new InvalidOperationException (query.Unsupported ?? "Resolve the query before searching the replica.");

				var key = owner.Bind (target.Folder).Key;
				var filing = inventory.GetValueOrDefault (key);
				bool hide = hideDeleted && filing?.MarkDeleted != true;

				if (filing != null)
					targets.Add (target, filing);

				if (conversation != null) {
					evidence.Add ((key, query, hide));
					folders.Add (key, (target, path, conversation));
					continue;
				}

				var predicate = answers == null ? query.Plan! : answers[key].Single ();
				var filter = (predicate, query.Filter, hide);

				if (!filters.TryGetValue (filter, out var resolved)) {
					var plan = predicate.WithCondition (query.MembershipFlags (hide));

					resolved = (plan, new MailSearchHighlights (query.Plan ?? plan));
					filters.Add (filter, resolved);
				}

				plans.Add (key, resolved.Plan);
				folders.Add (key, (target, path, resolved.Highlights));
			}

			Snapshot = conversation != null ? CaptureConversation (Store, evidence, cancellationToken, answers) :
				Store.CaptureImapSearch (plans, order.Field, order.Descending, trackContent || order.Natural?.Topic.Length > 0, cancellationToken);

			if (Snapshot.Revision != revision)
				throw new MailboxPositionsChangedException ();
		}

		/// <summary>
		/// Gets the account whose serialized folder queue owns synchronization and replay.
		/// </summary>
		internal ReplicaAccount Owner { get; }

		/// <summary>
		/// Gets the original replica for committing edits after validating all selected occurrences.
		/// </summary>
		internal OfflineMailStore Store { get; }

		/// <summary>
		/// Gets the original order and all matching occurrences, not just the displayed representative.
		/// </summary>
		internal OfflineMailStore.ImapResultSnapshot Snapshot { get; }

		/// <summary>
		/// Gets whether every selected inventory and logical match was decided at capture.
		/// </summary>
		internal bool Complete => Snapshot.IsComplete && Snapshot.Unconfirmed == 0;

		/// <summary>
		/// Gets the permitted filing commands for a displayed source, never an unverified label.
		/// </summary>
		internal ReplicaFilingTargets? Targets (Location folder)
		{
			return Complete ? targets.GetValueOrDefault (folder) : null;
		}

		/// <summary>
		/// Binds a projected row from this snapshot to its original mailbox and occurrence.
		/// </summary>
		internal SearchHit Hit (ImapListRow item)
		{
			var (target, path, highlights) = folders[item.FolderKey];
			var row = ReplicaFolderSource.Row (Store.AccountId, item, highlights) with {
				FetchedTypes = SearchRefinement.ReplicaAttachmentTypes (item),
				FetchedProtection = item.Protection
			};

			return new SearchHit (target, path, row, highlights) { Replica = (this, item.MessageKey), ReplicaBcc = item.Envelope.Bcc };
		}

		/// <summary>
		/// Materializes confirmed hits for the existing combined sort and refinement pipeline without opening bodies.
		/// </summary>
		internal SearchHit[] ReadHits (CancellationToken cancellationToken)
		{
			return ProjectRows (Snapshot, Hit, cancellationToken);
		}

		/// <summary>
		/// Keeps a single result slot for a citation or agent handle, without retaining the
		/// entire mailbox order or granting any filing targets.
		/// </summary>
		internal static SearchHit Retain (SearchHit hit)
		{
			if (hit.Replica is not { } binding)
				return hit;

			if (hit.Entry is not InboxRow { ReplicaPosition: int position } row)
				throw new MailboxPositionsChangedException ();

			var search = new ReplicaSearch (binding.Search, position);

			return new SearchHit (hit.Folder, hit.Path, row with { ReplicaPosition = 0 }, null) { Replica = (search, binding.Message) };
		}

		/// <summary>
		/// Reopens the exact occurrence with current flags. Another surviving Gmail placement
		/// cannot take over a citation or an already authorized message handle.
		/// </summary>
		internal SearchHit? Refresh (SearchHit hit, CancellationToken cancellationToken)
		{
			if (hit.Replica is not { } binding || binding.Search != this || hit.Folder.Account != Owner.Account ||
				hit.Entry is not InboxRow { ReplicaPosition: int position } row || row.Headers.AccountId != Store.AccountId ||
				row.ReplicaMessageKey != binding.Message)
				return null;

			var current = Snapshot.ReadRows (position, 1, cancellationToken).SingleOrDefault ();

			if (current == null || current.MessageKey != binding.Message || current.FolderKey != Owner.Bind (hit.Folder.Folder).Key ||
				current.Thread.MembershipKey != row.Key || current.Thread.UniqueId.Validity != row.Uid.Validity || current.Thread.UniqueId != row.Uid)
				return null;

			return Hit (current);
		}

		/// <summary>
		/// Reads at most the requested number of leading hits, keeping the original
		/// positions for agent handles without loading the rest of a large result.
		/// </summary>
		internal SearchHit[] ReadFirstHits (int limit, CancellationToken cancellationToken)
		{
			var positions = Enumerable.Range (0, Math.Min (limit, Snapshot.Count)).ToArray ();
			var first = Snapshot.SelectPositions (positions, cancellationToken);

			return ProjectRows (first, Hit, cancellationToken);
		}

		Task<IReadOnlyDictionary<int, object>> ReadCandidatesAsync (int start, int count, CancellationToken cancellationToken)
		{
			var rows = Snapshot.ReadRows (start, count, cancellationToken);

			if (rows.Count != count)
				throw new MailboxPositionsChangedException ();

			return Task.FromResult<IReadOnlyDictionary<int, object>> (rows.ToDictionary (row => row.Thread.Position, row => (object) Hit (row)));
		}

		CachedBody ReadBodies (IReadOnlyDictionary<int, object> page, CancellationToken cancellationToken)
		{
			var items = new List<(int, Guid, Guid, Guid, UniqueId)> (page.Count);

			foreach (var (position, item) in page) {
				if (item is not SearchHit { Replica: { } binding, Entry: InboxRow row } hit || binding.Search != this ||
					row.ReplicaPosition != position || row.ReplicaMessageKey != binding.Message || row.Headers.AccountId != Store.AccountId)
					throw new MailboxPositionsChangedException ();

				items.Add ((position, binding.Message, Owner.Bind (hit.Folder.Folder).Key, row.Key, row.Uid));
			}

			return CachedBody.ReadReplica (Store, items, cancellationToken);
		}

		/// <summary>
		/// Ranks confirmed logical messages on a worker thread, keeping the original search
		/// binding, representative and refinement fields on each shortlisted hit.
		/// </summary>
		/// <remarks>
		/// The caller owns the encoder. Read only complete cached parts after excluding the
		/// example, and release each page's database handles before encoding its passages.
		/// Reject a changed inventory or payload revision rather than mixing snapshots.
		/// </remarks>
		internal async Task<(SemanticMatch[] Matches, int Scored)> RankAsync (SemanticSearch ranking, SemanticPrompt prompt,
			ISemanticEncoder encoder, IProgress<int> progress, CancellationToken cancellationToken, SemanticIndex? index,
			Func<IFolderEntry, bool>? exclude)
		{
			if (!Snapshot.Read (0, 1, cancellationToken).IsCurrent)
				throw new MailboxPositionsChangedException ();

			var result = await ranking.RankAsync (prompt, Snapshot.Count, ReadCandidatesAsync, encoder.Encode, progress,
				cancellationToken, index, (page, stop) => {
					var bodies = ReadBodies (page, stop);

					return Task.FromResult (exclude == null ? bodies.Passages (encoder.Passages, stop) :
						bodies.SimilarityCandidates (encoder.Passages, stop));
				}, exclude).ConfigureAwait (false);

			if (!Snapshot.Read (0, 1, cancellationToken).IsCurrent)
				throw new MailboxPositionsChangedException ();

			return result;
		}

		/// <summary>
		/// Projects confirmed rows in bounded pages without retaining the original summaries.
		/// </summary>
		/// <remarks>
		/// Reject gaps and changes between pages rather than combining details from different
		/// revisions or shifting a later action to a different membership.
		/// </remarks>
		internal static T[] ProjectRows<T> (OfflineMailStore.ImapResultSnapshot snapshot, Func<ImapListRow, T> project,
			CancellationToken cancellationToken)
		{
			var results = new T[snapshot.Count];

			for (int start = 0; start < results.Length; start += 512) {
				int count = Math.Min (512, results.Length - start);
				var rows = snapshot.ReadRows (start, count, cancellationToken);

				if (rows.Count != count)
					throw new MailboxPositionsChangedException ();

				foreach (var row in rows) {
					cancellationToken.ThrowIfCancellationRequested ();
					results[row.Thread.Position] = project (row);
				}
			}

			if (!snapshot.Read (0, 1, cancellationToken).IsCurrent)
				throw new MailboxPositionsChangedException ();

			return results;
		}

		/// <summary>
		/// Expands thread operands across visible occurrences before applying the result filter
		/// and choosing a representative for each matching Gmail message.
		/// </summary>
		internal static OfflineMailStore.ImapResultSnapshot CaptureConversation (OfflineMailStore store,
			IReadOnlyList<(Guid Key, FolderQuery Query, bool HideDeleted)> scope, CancellationToken cancellationToken)
		{
			return CaptureConversation (store, scope, cancellationToken, null);
		}

		static OfflineMailStore.ImapResultSnapshot CaptureConversation (OfflineMailStore store,
			IReadOnlyList<(Guid Key, FolderQuery Query, bool HideDeleted)> scope, CancellationToken cancellationToken,
			Dictionary<Guid, MailSearchPlan[]>? answers)
		{
			var query = scope[0].Query;
			var plan = query.Plan ?? throw new InvalidOperationException (query.Unsupported);
			var filter = new MailSearchPlan.ConversationFilter (plan, query.Filter);
			var folders = new Dictionary<Guid, (MailSearchPlan[] Conditions, bool HideDeleted)> ();

			foreach (var (key, folder, hide) in scope) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (folder.Plan != plan || folder.Filter != query.Filter)
					throw new ArgumentException ("Resolve the same conversation query for every mailbox.", nameof (scope));

				folders.Add (key, (answers?[key] ?? filter.Conditions.Select (folder.ThreadCondition).ToArray (), hide));
			}

			return store.CaptureImapConversation (filter, folders, BuildThreadIndex, query.Field, query.Descending, cancellationToken);
		}

		static MailThreadIndex<int> BuildThreadIndex (IEnumerable<ImapThreadRow> rows, CancellationToken cancellationToken)
		{
			var summaries = new Dictionary<Guid, List<MessageSummary>> ();
			var positions = new List<int> ();

			foreach (var row in rows) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!summaries.TryGetValue (row.FolderKey, out var folder))
					summaries.Add (row.FolderKey, folder = []);

				positions.Add (row.Position);
				folder.Add (ConversationLayout.Summary (row));
			}

			return new MailThreadIndex<int> (positions, ConversationLayout.AccountThreads (summaries.Values, cancellationToken), cancellationToken);
		}

		IEnumerable<ImapThreadRow> ReadThreadRows (CancellationToken cancellationToken)
		{
			for (int start = 0; start < Snapshot.Count; start += 512) {
				int count = Math.Min (512, Snapshot.Count - start);
				var rows = Snapshot.ReadThreads (start, count, cancellationToken);

				if (rows.Count != count)
					throw new MailboxPositionsChangedException ();

				foreach (var row in rows)
					yield return row;
			}
		}

		/// <summary>
		/// Expands a combined hit across the original account scope without consulting the legacy cache.
		/// </summary>
		/// <remarks>
		/// The unfiltered inventory can choose a different Gmail representative. Keep the original
		/// filtered occurrence for matching cards and the unfiltered binding for other messages.
		/// </remarks>
		internal (IFolderEntry[] Cards, HashSet<(Guid, long)> Matches) ReadContext ((Location Target, string Path)[] scope,
			SearchHit[] matches, SearchHit selected, bool hideDeleted, CancellationToken cancellationToken)
		{
			var query = FolderQuery.Parse (string.Empty, MailSortField.Date, true, FolderFilter.All, SearchSyntax.Outlook, false);
			var inventory = new ReplicaSearch (Owner, scope.Select (item => (item.Target, item.Path, query)).ToArray (), hideDeleted, cancellationToken);

			if (!inventory.Complete || !Complete || inventory.Snapshot.Revision != Snapshot.Revision ||
				!Snapshot.Read (0, 1, cancellationToken).IsCurrent)
				throw new InvalidOperationException ("Search results are incomplete. Finish or refresh the search first.");

			if (selected.Replica?.Search != this || selected.Entry is not InboxRow { ReplicaPosition: int position } ||
				!matches.Contains (selected))
				throw new MailboxPositionsChangedException ();

			var filtered = matches.Where (hit => hit.Replica?.Search == this).ToDictionary (hit => hit.Replica!.Value.Message);
			var cards = inventory.ReadConversation (Snapshot, position, filtered, cancellationToken);

			if (!Snapshot.Read (0, 1, cancellationToken).IsCurrent)
				throw new MailboxPositionsChangedException ();

			return (cards, cards.Where (hit => hit.Replica?.Search == this).Select (ConversationRow.Key).ToHashSet ());
		}

		/// <summary>
		/// Expands an exact occurrence within this cached inventory, preserving the requested
		/// placements of matching messages even when another label would represent them.
		/// </summary>
		/// <remarks>
		/// A cache-only caller may use a partial inventory. Its revision must remain stable
		/// while resolving the thread, but the original handle may predate new replies.
		/// </remarks>
		internal SearchHit[] ReadConversation (OfflineMailStore.ImapResultSnapshot original, int position,
			IReadOnlyDictionary<Guid, SearchHit> filtered, CancellationToken cancellationToken)
		{
			int anchor = Snapshot.FindPosition (original, position);

			if (anchor < 0)
				throw new MailboxPositionsChangedException ();

			var index = BuildThreadIndex (ReadThreadRows (cancellationToken), cancellationToken);
			var positions = index.Expand ([anchor], cancellationToken);
			var cards = new List<SearchHit> (positions.Count);

			foreach (var (start, count) in Runs (positions.Order ().ToArray ())) {
				var rows = Snapshot.ReadRows (start, count, cancellationToken);

				if (rows.Count != count)
					throw new MailboxPositionsChangedException ();

				foreach (var row in rows)
					cards.Add (filtered.TryGetValue (row.MessageKey, out var hit) ? hit : Hit (row));
			}

			if (!Snapshot.Read (0, 1, cancellationToken).IsCurrent)
				throw new MailboxPositionsChangedException ();

			return cards.OrderByDescending (hit => hit.Received).ToArray ();
		}

		/// <summary>
		/// Captures the Inbox merge keys and retains the original slot for each generation-qualified UID.
		/// </summary>
		internal (uint Validity, List<(long Uid, long Number, string? Text)> Keys) ReadInboxKeys (CancellationToken cancellationToken)
		{
			var keys = new List<(long, long, string?)> (Snapshot.Count);
			var values = Snapshot.ReadMergeKeys (cancellationToken);
			uint validity = values.Count == 0 ? 0 : values[0].Uid.Validity;

			foreach (var (uid, number, text) in values) {
				cancellationToken.ThrowIfCancellationRequested ();
				inboxPositions[uid.Id] = keys.Count;
				keys.Add ((uid.Id, number, text));
			}

			return (validity, keys);
		}

		static IEnumerable<(int Start, int Count)> Runs (int[] positions)
		{
			for (int i = 0; i < positions.Length;) {
				int first = i++;

				while (i < positions.Length && positions[i] == positions[i - 1] + 1)
					i++;

				yield return (positions[first], i - first);
			}
		}

		/// <summary>
		/// Reads only the requested Unified Inbox slots. A retired UID leaves a gap, never a replacement hit.
		/// </summary>
		internal IReadOnlyDictionary<long, object> ReadInboxRows (long[] uids, CancellationToken cancellationToken)
		{
			var rows = new Dictionary<long, object> (uids.Length);
			var positions = uids.Select (uid => inboxPositions[checked ((uint) uid)]).Order ().ToArray ();

			foreach (var (start, count) in Runs (positions)) {
				foreach (var row in Snapshot.ReadRows (start, count, cancellationToken)) {
					var uid = row.Thread.UniqueId.Id;

					if (inboxPositions.TryGetValue (uid, out int position) && position == row.Thread.Position)
						rows.Add (uid, Hit (row));
				}
			}

			return rows;
		}

		/// <summary>
		/// Reads the effective labels for a displayed hit only while its original occurrence is current.
		/// </summary>
		internal IReadOnlyList<string>? ReadGmailLabels (SearchHit hit, CancellationToken cancellationToken)
		{
			if (hit.Replica?.Search != this || hit.Entry is not InboxRow row)
				throw new MailboxPositionsChangedException ();

			var (page, _) = Resolve ([(hit.Folder, row.Uid, row)], cancellationToken);

			return page.Messages.Single ().GmailLabels;
		}

		/// <summary>
		/// Resolves displayed representatives or unloaded Inbox UIDs before a single revision-checked journal commit.
		/// </summary>
		/// <remarks>
		/// A shared Gmail flag is edited once per logical message. A move acts on the displayed
		/// occurrence only. No UID from another mailbox or generation can substitute for it.
		/// </remarks>
		internal (ImapReplicaPage Page, Guid[] Keys) Resolve (IEnumerable<(Location Folder, UniqueId Uid, InboxRow? Row)> selection,
			CancellationToken cancellationToken)
		{
			if (!Complete)
				throw new InvalidOperationException (Localization.Shell.ReplicaSelectionChanged);

			var selected = new Dictionary<int, (Location Folder, UniqueId Uid, InboxRow? Row)> ();
			var messages = new List<ImapReplicaMessage> ();
			var keys = new List<Guid> ();
			ImapReplicaPage? page = null;

			foreach (var item in selection) {
				cancellationToken.ThrowIfCancellationRequested ();

				int slot = item.Row?.ReplicaPosition ?? inboxPositions.GetValueOrDefault (item.Uid.Id, -1);

				if (slot < 0 || item.Row != null && (item.Row.ReplicaPosition == null || item.Row.Headers.AccountId != Store.AccountId) ||
					!selected.TryAdd (slot, item))
					throw new MailboxPositionsChangedException ();
			}

			foreach (var (start, count) in Runs (selected.Keys.Order ().ToArray ())) {
				page = Snapshot.Read (start, count, cancellationToken);

				if (!page.IsCurrent || !page.IsComplete || page.Messages.Count != count)
					throw new MailboxPositionsChangedException ();

				foreach (var message in page.Messages) {
					var (target, uid, row) = selected[message.Position!.Value];
					var member = message.Memberships.FirstOrDefault (item => folders[item.FolderKey].Target == target &&
						item.UniqueId.Validity == uid.Validity && item.UniqueId.Id == uid.Id);

					if (member == null || row != null && row.Key != member.Key)
						throw new MailboxPositionsChangedException ();

					messages.Add (message);
					keys.Add (member.Key);
				}
			}

			if (page == null)
				throw new InvalidOperationException (Localization.Shell.ReplicaSelectionChanged);

			return (page with { Messages = messages }, keys.ToArray ());
		}
	}
}
