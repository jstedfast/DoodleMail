// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Resolves attachment names and file types for a single IMAP search snapshot.
	/// </summary>
	/// <remarks>
	/// A direct BODYSTRUCTURE fetch during refinement does not populate the offline summary.
	/// Keep the matching name, distinct extensions and declared protection for those UIDs, not the MIME tree.
	/// Cached rows use their own structure at page time.
	/// </remarks>
	internal sealed class ImapAttachmentMatches
	{
		readonly Dictionary<UniqueId, (string? Name, string[] Types, string? Protection)> fetched = [];
		readonly MailSearchHighlights highlights;

		ImapAttachmentMatches (MailSearchHighlights highlights)
		{
			this.highlights = highlights;
		}

		/// <summary>
		/// Creates a snapshot-local lookup for searches that may need a direct structure fetch.
		/// </summary>
		internal static ImapAttachmentMatches? Create (MailSearchPlan? plan)
		{
			if (plan == null || (plan.WithAttachments == plan.WithoutAttachments &&
				!MimeSearchQuery.ContainsFilter (plan.WithAttachments) && plan.ThreadQueries.Count == 0))
				return null;

			return new ImapAttachmentMatches (new MailSearchHighlights (plan));
		}

		string? Match (IMessageSummary summary)
		{
			return highlights.HasFilenameTerms ? highlights.MatchingAttachment (summary.Attachments.Select (part => part.FileName)) : null;
		}

		/// <summary>
		/// Captures attachment details from an accepted server UID before the batch is released.
		/// </summary>
		internal void Remember (IMessageSummary summary)
		{
			if (summary.Body != null)
				fetched[summary.UniqueId] = (Match (summary), SearchRefinement.CachedTypes (summary), SearchRefinement.CachedProtection (summary));
		}

		/// <summary>
		/// Gets the distinct types from a direct structure fetch, or null to consult the cache.
		/// </summary>
		internal string[]? FetchedTypes (UniqueId uid)
		{
			return fetched.GetValueOrDefault (uid).Types;
		}

		/// <summary>
		/// Gets the declared protection from a direct structure fetch, or null to consult the cache.
		/// </summary>
		internal string? FetchedProtection (UniqueId uid)
		{
			return fetched.GetValueOrDefault (uid).Protection;
		}

		/// <summary>
		/// Gets the matching name for a row in this snapshot without fetching additional metadata.
		/// </summary>
		internal string? Find (IMessageSummary summary)
		{
			return fetched.GetValueOrDefault (summary.UniqueId).Name ?? Match (summary);
		}

		/// <summary>
		/// Reads a provisional cached membership's serialized structure without needing its mailbox index.
		/// </summary>
		internal string? FindCached (string? structure)
		{
			if (!highlights.HasFilenameTerms || structure == null || !BodyPart.TryParse (structure, out var body))
				return null;

			return Match (new MessageSummary (0) { Body = body });
		}
	}

	/// <summary>
	/// Counts cached memberships examined for one query, not all messages on the server.
	/// </summary>
	/// <param name="Examined">Number of memberships visited so far, including undecided ones.</param>
	/// <param name="Unknown">Number that could neither be confirmed nor ruled out, or null until known.</param>
	internal readonly record struct CachedSearchProgress (int Examined, int? Unknown)
	{
		/// <summary>
		/// Describes local coverage without claiming that the cached inventory is complete.
		/// </summary>
		internal string Summary {
			get {
				if (Unknown is > 0)
					return $"{Examined:N0} checked · {Unknown:N0} still unconfirmed";

				return $"{Examined:N0} cached {(Examined == 1 ? "message" : "messages")} checked";
			}
		}
	}

	/// <summary>
	/// Holds the IMAP predicates for each possible outcome of the local attachment test.
	/// </summary>
	/// <remarks>
	/// Evaluate <see cref="Candidates"/> first. If the two branches disagree for a UID or
	/// contain MIME filters, refine the result using its structure. A null branch cannot match;
	/// it does not mean that attachment metadata is missing.
	/// </remarks>
	/// <param name="With">Predicate for messages with attachments, or null if none can match.</param>
	/// <param name="Without">Predicate for messages without attachments, or null if none can match.</param>
	internal sealed record ImapSearchCriteria (SearchQuery? With, SearchQuery? Without)
	{
		const int BatchSize = 256;

		readonly record struct TextDecisions (UniqueIdSet Matches, UniqueIdSet NonMatches);

		Dictionary<SearchQuery, TextDecisions>? CachedText { get; init; }

		/// <summary>
		/// Enumerates locally evaluated patterns, leaving conversation operands to their own search.
		/// </summary>
		internal static IEnumerable<FieldSearchQuery> FieldTerms (SearchQuery? query)
		{
			if (query is FieldSearchQuery field) {
				yield return field;
			} else if (query is BinarySearchQuery binary) {
				foreach (var term in FieldTerms (binary.Left))
					yield return term;

				foreach (var term in FieldTerms (binary.Right))
					yield return term;
			} else if (query is UnarySearchQuery unary) {
				foreach (var term in FieldTerms (unary.Operand))
					yield return term;
			}
		}

		IEnumerable<FieldSearchQuery> Patterns {
			get { return With == Without ? FieldTerms (With) : FieldTerms (With).Concat (FieldTerms (Without)); }
		}

		/// <summary>
		/// Gets the conversation operands to evaluate over the entire mailbox before applying result filters.
		/// </summary>
		internal IReadOnlyDictionary<MailSearchPlan.ThreadQuery, ImapSearchCriteria>? ThreadFilters { get; init; }

		/// <summary>
		/// Gets expanded conversations with missing evidence. A confirmed member takes precedence.
		/// </summary>
		internal IReadOnlyDictionary<MailSearchPlan.ThreadQuery, HashSet<UniqueId>>? UnknownThreads { get; init; }

		static bool IsText (SearchQuery query)
		{
			return query.Term is SearchTerm.BodyContains or SearchTerm.MessageContains or SearchTerm.HeaderContains or SearchTerm.SubjectContains or
				SearchTerm.FromContains or SearchTerm.ToContains or SearchTerm.CcContains or SearchTerm.BccContains;
		}

		static bool ContainsResolvedText (SearchQuery query, Dictionary<SearchQuery, HashSet<UniqueId>> text)
		{
			if (text.ContainsKey (query))
				return true;

			return query switch {
				BinarySearchQuery binary => ContainsResolvedText (binary.Left, text) || ContainsResolvedText (binary.Right, text),
				UnarySearchQuery unary => ContainsResolvedText (unary.Operand, text),
				_ => false
			};
		}

		/// <summary>
		/// Gets whether live membership must be reconciled with definite local substring results.
		/// </summary>
		internal bool HasCachedText {
			get { return CachedText != null; }
		}

		static bool IsTextExpression (SearchQuery query)
		{
			return query switch {
				BinarySearchQuery binary => IsTextExpression (binary.Left) && IsTextExpression (binary.Right),
				UnarySearchQuery { Term: SearchTerm.Not } not => IsTextExpression (not.Operand),
				_ => IsText (query)
			};
		}

		static IEnumerable<SearchQuery> TextExpressions (SearchQuery? query)
		{
			if (query == null)
				yield break;

			// Keep plain searches (subject OR sender OR body) together so a known subject
			// hit never requires a body search. Leave mutable flags to the selected mailbox.
			if (IsTextExpression (query)) {
				yield return query;
			} else if (query is BinarySearchQuery binary) {
				foreach (var term in TextExpressions (binary.Left))
					yield return term;

				foreach (var term in TextExpressions (binary.Right))
					yield return term;
			} else if (query is UnarySearchQuery { Term: SearchTerm.Not } not) {
				foreach (var term in TextExpressions (not.Operand))
					yield return term;
			}
		}

		/// <summary>
		/// Captures definite text decisions for one selected mailbox generation before requesting live candidates.
		/// </summary>
		/// <remarks>
		/// The returned plan owns no cache lease. Its candidate query omits locally decided text,
		/// so SEARCH or SORT can verify membership without overriding the cache's substring matches.
		/// </remarks>
		internal ImapSearchCriteria WithCachedText (OfflineImapAccount cache, Guid folder, uint validity, CancellationToken token)
		{
			var expressions = TextExpressions (With);
			var decisions = new Dictionary<SearchQuery, TextDecisions> ();

			if (With != Without)
				expressions = expressions.Concat (TextExpressions (Without));

			foreach (var term in expressions.Distinct ()) {
				var (matches, nonMatches) = cache.SearchCachedUids (folder, validity, term, token);

				if (matches.Count != 0 || nonMatches.Count != 0)
					decisions.Add (term, new TextDecisions (matches, nonMatches));
			}

			return WithCachedPatterns (cache, folder, validity, token, decisions);
		}

		/// <summary>
		/// Records only definite matches and misses from the current UID generation. Unlike literal
		/// text, missing body decisions can never be delegated to IMAP SEARCH.
		/// </summary>
		internal ImapSearchCriteria WithCachedPatterns (OfflineImapAccount cache, Guid folder, uint validity, CancellationToken token)
		{
			return WithCachedPatterns (cache, folder, validity, token, []);
		}

		ImapSearchCriteria WithCachedPatterns (OfflineImapAccount cache, Guid folder, uint validity, CancellationToken token,
			Dictionary<SearchQuery, TextDecisions> decisions)
		{
			var patterns = Patterns.Distinct ().ToArray ();

			if (patterns.Length != 0) {
				foreach (var pattern in patterns)
					decisions.Add (pattern, new TextDecisions (new UniqueIdSet (validity, SortOrder.Ascending), new UniqueIdSet (validity, SortOrder.Ascending)));

				for (int offset = 0; ; offset += BatchSize) {
					token.ThrowIfCancellationRequested ();

					var page = cache.GetSummaries (folder, offset, BatchSize, SortOrder.Ascending);

					foreach (var row in page) {
						if (!row.UniqueId.IsValid || row.UniqueId.Validity != validity)
							continue;

						foreach (var pattern in patterns) {
							if (CacheAgeSearch.MatchesField (cache, row, pattern, token) is { } match) {
								var sets = decisions[pattern];

								(match ? sets.Matches : sets.NonMatches).Add (row.UniqueId);
							}
						}
					}

					if (page.Count < BatchSize)
						break;
				}
			}

			return decisions.Count == 0 ? this : this with { CachedText = decisions };
		}

		/// <summary>
		/// Gets whether a message's body structure can change the outcome.
		/// </summary>
		/// <value>True when the two attachment branches differ or a MIME filter remains.</value>
		internal bool NeedsAttachmentCheck {
			get { return With != Without || MimeSearchQuery.ContainsFilter (With); }
		}

		/// <summary>
		/// Gets the single clock reading used to evaluate relative INTERNALDATE predicates without WITHIN.
		/// </summary>
		/// <value>The plan's reference instant, or null when no local age check is required.</value>
		internal DateTimeOffset? AgeReference { get; init; }

		/// <summary>
		/// Gets whether the candidate UIDs need local text, conversation, age or attachment checks.
		/// </summary>
		/// <value>True if the candidate list alone is not guaranteed to be exact.</value>
		internal bool NeedsRefinement {
			get { return CachedText != null || ThreadFilters != null || NeedsAttachmentCheck || AgeReference.HasValue || Patterns.Any (); }
		}

		/// <summary>
		/// Gets a server predicate that includes every possible match without overriding local text decisions.
		/// </summary>
		/// <remarks>
		/// When <see cref="AgeReference"/> is set, the predicate uses calendar-day bounds wide
		/// enough to include the cutoff in any message time zone, including under negation.
		/// </remarks>
		/// <value>A superset of the matching UIDs expressed as a search predicate; if neither branch can match, it matches nothing.</value>
		internal SearchQuery Candidates {
			get {
				var candidates = Rewrite (With, AgeReference, null);

				if (With != Without)
					candidates = Combine (candidates, Rewrite (Without, AgeReference, null), false);

				return candidates ?? SearchQuery.Not (SearchQuery.All);
			}
		}

		static SearchQuery? Combine (SearchQuery? left, SearchQuery? right, bool and)
		{
			if (left == right)
				return left;

			if (left == null || right == null)
				return and ? null : left ?? right;

			if (left == SearchQuery.All || right == SearchQuery.All)
				return and ? (left == SearchQuery.All ? right : left) : SearchQuery.All;

			return and ? left.And (right) : left.Or (right);
		}

		// Without a known date, build a wire bound (the opposite bound under NOT).
		// With a date, resolve ages exactly and leave MIME tests for local refinement.
		SearchQuery? Rewrite (SearchQuery? query, DateTimeOffset? reference, DateTimeOffset? received, bool upper = true)
		{
			if (!received.HasValue && query != null && (query is MimeSearchQuery or FieldSearchQuery or MailSearchPlan.ThreadQuery || CachedText?.ContainsKey (query) == true))
				return upper ? SearchQuery.All : null;

			if (reference is { } clock && query is NumericSearchQuery age && age.Term is SearchTerm.Older or SearchTerm.Younger) {
				if (received.HasValue)
					return MailSearchPlan.MatchesAge (age, clock, received.Value) ? SearchQuery.All : null;

				// BEFORE/SINCE ignore the INTERNALDATE time and zone. Its calendar day may be
				// one day either side of the UTC cutoff; BEFORE also excludes its argument.
				var day = clock.UtcDateTime.AddSeconds (-(long) age.Value).Date;

				return age.Term == SearchTerm.Older ? SearchQuery.DeliveredBefore (day.AddDays (upper ? 2 : -1)) :
					SearchQuery.DeliveredAfter (day.AddDays (upper ? -1 : 2));
			}

			if (query is BinarySearchQuery binary) {
				var left = Rewrite (binary.Left, reference, received, upper);
				var right = Rewrite (binary.Right, reference, received, upper);

				return left == binary.Left && right == binary.Right ? binary : Combine (left, right, binary.Term == SearchTerm.And);
			}

			if (query is UnarySearchQuery unary) {
				bool not = unary.Term == SearchTerm.Not;
				var operand = Rewrite (unary.Operand, reference, received, not ? !upper : upper);

				if (operand == unary.Operand)
					return unary;

				if (!not && !received.HasValue)
					return upper ? SearchQuery.All : null; // FUZZY calendar bounds are server-defined.

				if (operand == null)
					return not ? SearchQuery.All : null;

				if (operand == SearchQuery.All)
					return not ? null : SearchQuery.All;

				return not ? SearchQuery.Not (operand) : SearchQuery.Fuzzy (operand);
			}

			return query;
		}

		static HashSet<Guid>? CachedBranch (OfflineImapAccount cache, Guid folder, SearchQuery? branch, CancellationToken cancellationToken)
		{
			if (branch == SearchQuery.All)
				return null;

			return branch == null ? [] : cache.SearchIndex (folder, branch, cancellationToken: cancellationToken).Matches.ToHashSet ();
		}

		/// <summary>
		/// Reports definite matches from the local cache without treating missing INTERNALDATE or BODYSTRUCTURE as a negative result.
		/// </summary>
		/// <remarks>
		/// This scan never opens a connection. If both branches confirm a match, no attachment
		/// information is needed. A missing key in the results need not be a confirmed nonmatch.
		/// </remarks>
		/// <param name="cache">Offline account containing the folder's index and cached summaries.</param>
		/// <param name="folder">Persistent cache folder key, not an IMAP UID.</param>
		/// <param name="progress">Receives cumulative coverage and newly confirmed cache message keys, not live UIDs.</param>
		/// <param name="cancellationToken">Cancels index lookup or iteration; prior callbacks are not withdrawn.</param>
		/// <param name="threads">Conversation matches from a complete inventory. Without them a thread search cannot publish provisional hits.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal void ScanCache (OfflineImapAccount cache, Guid folder,
			Action<CachedSearchProgress, IReadOnlyList<Guid>> progress, CancellationToken cancellationToken,
			IReadOnlyDictionary<MailSearchPlan.ThreadQuery, HashSet<Guid>>? threads = null)
		{
			if (ThreadFilters != null && threads == null) {
				cancellationToken.ThrowIfCancellationRequested ();
				progress (new CachedSearchProgress (0, null), []);
				return;
			}

			if (threads != null || AgeReference.HasValue || MimeSearchQuery.ContainsFilter (With) || MimeSearchQuery.ContainsFilter (Without) || Patterns.Any ()) {
				CacheAgeSearch.Scan (cache, folder, With, Without, AgeReference,
					(count, keys) => progress (new CachedSearchProgress (count, null), keys), cancellationToken, threads);
				return;
			}

			if (!NeedsAttachmentCheck) {
				cache.SearchIndex (folder, Candidates, (count, keys, unknown) => progress (new CachedSearchProgress (count, unknown), keys), cancellationToken);
				return;
			}

			var yes = CachedBranch (cache, folder, With, cancellationToken);
			var no = CachedBranch (cache, folder, Without, cancellationToken);
			int examined = 0;

			while (true) {
				cancellationToken.ThrowIfCancellationRequested ();

				var page = cache.GetSummaries (folder, examined, BatchSize, SortOrder.Ascending);
				var matches = new List<Guid> ();

				foreach (var row in page) {
					bool with = yes == null || yes.Contains (row.Key);
					bool without = no == null || no.Contains (row.Key);

					if (with == without ? with : row.Body != null && row.Attachments.Any () == with)
						matches.Add (row.Key);
				}

				examined += page.Count;
				progress (new CachedSearchProgress (examined, null), matches);

				if (page.Count < BatchSize)
					return;
			}
		}

		/// <summary>
		/// Finds definite matches and determines whether the index could decide every membership in a known inventory.
		/// </summary>
		/// <remarks>
		/// For locally refined predicates, count definite nonmatches by evaluating the complement.
		/// Missing body structures or dates may leave both predicates undecided, even under negation.
		/// </remarks>
		/// <param name="cache">The caller's offline account.</param>
		/// <param name="folder">The persistent mailbox key.</param>
		/// <param name="expected">Verified inventory size, or null if the inventory is incomplete.</param>
		/// <param name="progress">Receives cumulative coverage and new match keys. The final update may report coverage alone.</param>
		/// <param name="cancellationToken">Stops the scan without withdrawing earlier matches.</param>
		/// <param name="incomplete">Allows IMAP to start as soon as the index reports an undecidable predicate.</param>
		/// <returns>Whether all expected memberships were classified.</returns>
		internal bool SearchCached (OfflineImapAccount cache, Guid folder, int? expected, Action<CachedSearchProgress, IReadOnlyList<Guid>> progress,
			CancellationToken cancellationToken, Action? incomplete = null)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (!NeedsRefinement) {
				var index = cache.SearchIndex (folder, Candidates, (count, keys, unknown) => {
					if (unknown != 0 && incomplete != null) {
						incomplete ();
						incomplete = null;
					}

					progress (new CachedSearchProgress (count, unknown), keys);
				}, cancellationToken);

				return index.Examined == expected && index.UnknownCount == 0;
			}

			Dictionary<MailSearchPlan.ThreadQuery, HashSet<Guid>>? threads = null;

			if (ThreadFilters != null) {
				if (expected == null || (threads = CachedThreads (cache, folder, expected.Value, cancellationToken)) == null) {
					incomplete?.Invoke ();
					progress (new CachedSearchProgress (0, null), []);
					return false;
				}
			}

			var decided = new HashSet<Guid> ();
			int examined = 0;

			ScanCache (cache, folder, (coverage, keys) => {
				examined = coverage.Examined;
				decided.UnionWith (keys);
				progress (coverage, keys);
			}, cancellationToken, threads);

			if (examined != expected)
				return false;

			var with = Negate (With);
			var inverse = this with { With = with, Without = With == Without ? with : Negate (Without) };
			int checkedAgain = 0;

			inverse.ScanCache (cache, folder, (coverage, keys) => {
				checkedAgain = coverage.Examined;
				decided.UnionWith (keys);
			}, cancellationToken, threads);

			if (checkedAgain != examined || decided.Count > examined)
				return false;

			progress (new CachedSearchProgress (examined, examined - decided.Count), []);

			return decided.Count == examined;
		}

		Dictionary<MailSearchPlan.ThreadQuery, HashSet<Guid>>? CachedThreads (OfflineImapAccount cache, Guid folder, int expected, CancellationToken token)
		{
			long revision = cache.Revision;
			var keys = new List<Guid> (expected);
			var summaries = new List<MessageSummary> (expected);

			for (int start = 0; start < expected; start += BatchSize) {
				token.ThrowIfCancellationRequested ();

				foreach (var row in cache.GetSummaries (folder, start, BatchSize, SortOrder.Ascending)) {
					if (row.Envelope == null || row.References == null || !row.UniqueId.IsValid)
						return null;

					summaries.Add (ImapInbox.ThreadSummary (row, keys.Count));
					keys.Add (row.Key);
				}
			}

			if (keys.Count != expected || cache.Revision != revision)
				return null;

			var results = CachedConditions (cache, folder, expected, ThreadFilters!.Values, token);

			if (results == null || cache.Revision != revision)
				return null;

			var index = new MailThreadIndex<Guid> (keys, ConversationLayout.Threads (summaries, token), token);
			var matches = new Dictionary<MailSearchPlan.ThreadQuery, HashSet<Guid>> ();
			int i = 0;

			foreach (var group in ThreadFilters.Keys)
				matches.Add (group, index.Expand (results[i++], token));

			return matches;
		}

		/// <summary>
		/// Searches every condition against a verified inventory without expanding its matches.
		/// </summary>
		/// <returns>Offline membership keys per condition, or null if even one result is uncertain.</returns>
		internal static List<HashSet<Guid>>? CachedConditions (OfflineImapAccount cache, Guid folder, int expected,
			IEnumerable<ImapSearchCriteria> conditions, CancellationToken token)
		{
			long revision = cache.Revision;
			var matches = new List<HashSet<Guid>> ();

			foreach (var filter in conditions) {
				var hits = new HashSet<Guid> ();

				if (!filter.SearchCached (cache, folder, expected, (_, batch) => hits.UnionWith (batch), token) || cache.Revision != revision)
					return null;

				matches.Add (hits);
			}

			return matches;
		}

		static SearchQuery? Negate (SearchQuery? query)
		{
			if (query == null)
				return SearchQuery.All;

			return query == SearchQuery.All ? null : SearchQuery.Not (query);
		}

		static bool IsProven (SearchQuery? candidates, SearchQuery branch)
		{
			return candidates == branch || (candidates is BinarySearchQuery { Term: SearchTerm.And } both &&
				(IsProven (both.Left, branch) || IsProven (both.Right, branch)));
		}

		// A null scope asks the server to search once instead of repeatedly searching
		// a mostly uncached folder whose UID gaps don't fit in one command.
		static IEnumerable<UniqueIdSet?> SearchBatches (List<UniqueId> unknown, uint validity, int folderCount, CancellationToken token)
		{
			var batch = new UniqueIdSet (validity, SortOrder.Ascending);
			int ranges = 0;
			uint previous = 0;

			unknown.Sort ();

			foreach (var uid in unknown) {
				token.ThrowIfCancellationRequested ();

				if (previous == 0 || uid.Id != previous + 1) {
					if (ranges == 128) {
						if (unknown.Count > BatchSize && unknown.Count > folderCount / 2) {
							yield return null;
							yield break;
						}

						yield return batch;

						batch = new UniqueIdSet (validity, SortOrder.Ascending);
						ranges = 0;
					}

					ranges++;
				}

				batch.Add (uid);
				previous = uid.Id;
			}

			if (batch.Count > 0)
				yield return batch;
		}

		static async Task<Dictionary<SearchQuery, HashSet<UniqueId>>> ResolveTextAsync (IMailFolder folder, uint validity,
			UniqueId[] candidates, Dictionary<SearchQuery, TextDecisions> decisions, Func<Task> serviceRead, CancellationToken token,
			Action<int, int>? progress)
		{
			var resolved = new Dictionary<SearchQuery, HashSet<UniqueId>> ();

			foreach (var (term, local) in decisions) {
				if (local.Matches.Validity != validity)
					throw new InvalidOperationException ("Mailbox identity changed during search.");

				if (term is FieldSearchQuery)
					continue;

				var hits = new HashSet<UniqueId> ();
				var unknown = new List<UniqueId> ();

				foreach (var uid in candidates) {
					token.ThrowIfCancellationRequested ();

					if (local.Matches.Contains (uid))
						hits.Add (uid);
					else if (!local.NonMatches.Contains (uid))
						unknown.Add (uid);
				}

				int completed = 0;

				foreach (var batch in SearchBatches (unknown, validity, folder.Count, token)) {
					await serviceRead ().ConfigureAwait (false);

					EnsureGeneration (folder, validity);
					progress?.Invoke (completed, unknown.Count);

					var found = batch == null ? await folder.SearchAsync (term, token).ConfigureAwait (false) :
						await folder.SearchAsync (batch, term, token).ConfigureAwait (false);

					EnsureGeneration (folder, validity);

					foreach (var uid in found) {
						token.ThrowIfCancellationRequested ();
						if (batch?.Contains (uid) ?? (unknown.BinarySearch (uid) >= 0))
							hits.Add (uid);
					}

					completed += batch?.Count ?? unknown.Count;
				}

				if (completed > 0)
					progress?.Invoke (completed, unknown.Count);

				resolved.Add (term, hits);
			}

			return resolved;
		}

		// Resolve each maximal server-only subtree once. Keep local filters in the
		// Boolean tree instead of enumerating every combination of matching parts.
		async Task<Func<UniqueId, IMessageSummary?, bool?>> ServerBranchAsync (IMailFolder folder, uint validity,
			SearchQuery? branch, SearchQuery? proven, UniqueId[]? scope, Dictionary<SearchQuery, HashSet<UniqueId>>? text, CancellationToken cancellationToken)
		{
			if (branch == null)
				return (_, _) => false;

			if (branch == SearchQuery.All || IsProven (proven, branch))
				return (_, _) => true;

			if (branch is MimeSearchQuery mime)
				return (_, summary) => mime.MatchesStructure (summary);

			if (branch is FieldSearchQuery field) {
				if (CachedText != null && CachedText.TryGetValue (field, out var sets))
					return (uid, summary) => sets.Matches.Contains (uid) ? true : sets.NonMatches.Contains (uid) ? false : CacheAgeSearch.MatchesMetadata (summary, field);

				return (_, summary) => CacheAgeSearch.MatchesMetadata (summary, field);
			}

			if (text != null && text.TryGetValue (branch, out var matches)) {
				if (branch is MailSearchPlan.ThreadQuery thread && UnknownThreads?.TryGetValue (thread, out var undecided) == true)
					return (uid, _) => matches.Contains (uid) ? true : undecided.Contains (uid) ? null : false;

				return (uid, _) => matches.Contains (uid);
			}

			if (MimeSearchQuery.ContainsFilter (branch) || FieldTerms (branch).Any () || (text != null && ContainsResolvedText (branch, text))) {
				if (branch is UnarySearchQuery { Term: SearchTerm.Not } not) {
					var operand = await ServerBranchAsync (folder, validity, not.Operand, proven, scope, text, cancellationToken).ConfigureAwait (false);

					return (uid, summary) => !operand (uid, summary);
				}

				if (branch is not BinarySearchQuery binary)
					throw new InvalidOperationException ("Cannot send a MIME filter to the IMAP server.");

				var left = await ServerBranchAsync (folder, validity, binary.Left, proven, scope, text, cancellationToken).ConfigureAwait (false);
				var right = await ServerBranchAsync (folder, validity, binary.Right, proven, scope, text, cancellationToken).ConfigureAwait (false);

				return binary.Term == SearchTerm.And ?
					(uid, summary) => left (uid, summary) & right (uid, summary) :
					(uid, summary) => left (uid, summary) | right (uid, summary);
			}

			var found = scope == null ? await folder.SearchAsync (branch, cancellationToken).ConfigureAwait (false) :
				await folder.SearchAsync (scope, branch, cancellationToken).ConfigureAwait (false);
			var hits = found.ToHashSet ();

			EnsureGeneration (folder, validity);
			return (uid, _) => hits.Contains (uid);
		}

		async Task<Func<UniqueId, IMessageSummary?, bool?>> ServerPredicateAsync (IMailFolder folder, uint validity,
			SearchQuery? with, SearchQuery? without, SearchQuery? proven, UniqueId[]? scope, Dictionary<SearchQuery, HashSet<UniqueId>>? text, CancellationToken cancellationToken)
		{
			var yes = await ServerBranchAsync (folder, validity, with, proven, scope, text, cancellationToken).ConfigureAwait (false);

			if (with == without)
				return yes;

			var no = await ServerBranchAsync (folder, validity, without, proven, scope, text, cancellationToken).ConfigureAwait (false);

			return (uid, summary) => {
				if (summary?.Body != null)
					return summary.Attachments.Any () ? yes (uid, summary) : no (uid, summary);

				var present = yes (uid, summary);

				return present == no (uid, summary) ? present : null;
			};
		}

		static void Classify (UniqueId uid, Func<UniqueId, IMessageSummary?, bool?> predicate, HashSet<UniqueId> accepted,
			Dictionary<UniqueId, Func<UniqueId, IMessageSummary?, bool?>> wanted)
		{
			switch (predicate (uid, null)) {
			case true: accepted.Add (uid); break;
			case null: wanted.Add (uid, predicate); break;
			}
		}

		/// <summary>
		/// Finds the members satisfying one conversation condition before expanding it to other UIDs.
		/// </summary>
		/// <remarks>
		/// The caller owns the selected client and checks that the full inventory stays current.
		/// Reuse that inventory for unrestricted candidates instead of issuing another SEARCH ALL.
		/// </remarks>
		internal async Task<UniqueId[]> SearchMembersAsync (IMailFolder folder, uint validity, UniqueId[] inventory,
			Func<UniqueId[], OfflineImapQueryPage> readCache, Func<Task> serviceRead, CancellationToken token, ImapAttachmentMatches? attachments,
			Action<UniqueId>? unknown = null)
		{
			EnsureGeneration (folder, validity);

			var predicate = Candidates;
			var candidates = predicate == SearchQuery.All ? inventory :
				(await folder.SearchAsync (predicate, token).ConfigureAwait (false)).ToArray ();

			EnsureGeneration (folder, validity);

			if (!NeedsRefinement || candidates.Length == 0)
				return candidates;

			return await RefineAsync (folder, validity, candidates, (start, count) => readCache (candidates[start..(start + count)]),
				serviceRead, token, attachments, unknown: unknown).ConfigureAwait (false);
		}

		/// <summary>
		/// Refines an ordered UID snapshot using cached text decisions, conversation matches, internal dates and MIME structures.
		/// </summary>
		/// <remarks>
		/// The caller owns the serialized IMAP connection. Server text matches are used only for
		/// undecided live UIDs, even after a folder-wide search. No bodies are downloaded. A UID omitted
		/// from a requested metadata FETCH is treated as expunged. Cancellation, unusable metadata or a new
		/// UIDVALIDITY aborts the operation rather than publishing a partial result.
		/// </remarks>
		/// <param name="folder">The selected folder for this snapshot.</param>
		/// <param name="validity">The UIDVALIDITY observed when the candidates were collected.</param>
		/// <param name="candidates">Candidate UIDs in the requested display order.</param>
		/// <param name="readCache">Reads a range of snapshot positions without network I/O.</param>
		/// <param name="serviceRead">Services queued reader work between batches.</param>
		/// <param name="cancellationToken">Cancels refinement and pending IMAP operations.</param>
		/// <param name="attachments">Optional destination for names from newly fetched structures in this snapshot.</param>
		/// <param name="threads">Expanded conversation memberships for the selected mailbox generation.</param>
		/// <param name="unknown">Receives undecided UIDs. Without a receiver, incomplete results cannot be published.</param>
		/// <param name="progress">Reports completed and total undecided UIDs for each server text check.</param>
		/// <returns>The matching UIDs, in their original order.</returns>
		/// <exception cref="InvalidOperationException">
		/// The folder is no longer open or its UIDVALIDITY is zero or differs from the snapshot's.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// A FETCH response for a requested UID does not supply usable INTERNALDATE or BODYSTRUCTURE metadata.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested before refinement completed.
		/// </exception>
		internal async Task<UniqueId[]> RefineAsync (IMailFolder folder, uint validity, UniqueId[] candidates,
			Func<int, int, OfflineImapQueryPage> readCache, Func<Task> serviceRead, CancellationToken cancellationToken,
			ImapAttachmentMatches? attachments = null, IReadOnlyDictionary<MailSearchPlan.ThreadQuery, HashSet<UniqueId>>? threads = null,
			Action<UniqueId>? unknown = null, Action<int, int>? progress = null)
		{
			EnsureGeneration (folder, validity);

			Func<UniqueId, IMessageSummary?, bool?>? predicate = null;
			var text = CachedText == null ? null : await ResolveTextAsync (folder, validity, candidates, CachedText, serviceRead, cancellationToken, progress).ConfigureAwait (false);
			var result = new List<UniqueId> ();
			var metadata = Patterns.Where (term => term.HeaderName != null).Distinct ().ToArray ();
			long[] cutoffs = [];

			if (ThreadFilters != null) {
				text ??= [];

				foreach (var group in ThreadFilters.Keys) {
					if (threads == null || !threads.TryGetValue (group, out var matches))
						throw new InvalidOperationException ("Missing conversation matches for this mailbox.");

					text.Add (group, matches);
				}
			}

			if (AgeReference is { } clock) {
				var boundaries = new SortedSet<long> ();

				CollectCutoffs (With, clock.ToUnixTimeSeconds (), boundaries);

				if (With != Without)
					CollectCutoffs (Without, clock.ToUnixTimeSeconds (), boundaries);

				cutoffs = boundaries.ToArray ();
			} else {
				predicate = await ServerPredicateAsync (folder, validity, With, Without, Candidates, null, text, cancellationToken).ConfigureAwait (false);
			}

			for (int offset = 0; offset < candidates.Length; offset += BatchSize) {
				cancellationToken.ThrowIfCancellationRequested ();

				await serviceRead ().ConfigureAwait (false);
				EnsureGeneration (folder, validity);

				int count = Math.Min (BatchSize, candidates.Length - offset);
				var wanted = new Dictionary<UniqueId, Func<UniqueId, IMessageSummary?, bool?>> ();
				var accepted = new HashSet<UniqueId> ();
				OfflineImapQueryPage? page = null;

				if (AgeReference is { } reference) {
					page = readCache (offset, count);
					var dates = await GetDatesAsync (folder, validity, candidates[offset..(offset + count)], page, cancellationToken).ConfigureAwait (false);

					// All dates between the same two cutoffs specialize identically. A date
					// exactly at a cutoff has its own group (both OLDER and YOUNGER include it).
					foreach (var group in dates.GroupBy (pair => Array.BinarySearch (cutoffs, pair.Value.ToUnixTimeSeconds ()))) {
						var received = group.First ().Value;
						var scope = group.Select (pair => pair.Key).ToArray ();

						var with = Rewrite (With, reference, received);
						var without = With == Without ? with : Rewrite (Without, reference, received);
						var match = await ServerPredicateAsync (folder, validity, with, without, null, scope, text, cancellationToken).ConfigureAwait (false);

						foreach (var uid in scope)
							Classify (uid, match, accepted, wanted);
					}
				} else if (predicate != null) {
					for (int i = offset; i < offset + count; i++)
						Classify (candidates[i], predicate, accepted, wanted);
				}

				bool structure = NeedsAttachmentCheck;
				var fields = structure ? MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure : MessageSummaryItems.UniqueId;
				var headers = new HeaderSet ();

				// A batch may mix arrivals needing ENVELOPE with cached rows missing only
				// body text. A metadata fetch cannot settle the latter.
				foreach (var uid in wanted.Keys) {
					bool missing = false;

					foreach (var term in metadata) {
						if (CachedText != null && CachedText.TryGetValue (term, out var sets) && (sets.Matches.Contains (uid) || sets.NonMatches.Contains (uid)))
							continue;

						missing = true;
						if (term.UsesEnvelope)
							fields |= MessageSummaryItems.Envelope;
						else
							headers.Add (term.HeaderName!);
					}

					if (!missing && !structure) {
						ReportUnknown (uid, unknown);
						wanted.Remove (uid);
					}
				}

				if (wanted.Count != 0) {
					page ??= readCache (offset, count);

					foreach (var row in page.Rows) {
						var summary = row.Summary;

						if (wanted.TryGetValue (summary.UniqueId, out var match) && match (summary.UniqueId, summary) is { } decision) {
							wanted.Remove (summary.UniqueId);

							if (decision)
								accepted.Add (summary.UniqueId);
						}
					}
				}

				if (wanted.Count != 0) {
					var request = headers.Count > 0 ? new FetchRequest (fields, headers) : new FetchRequest (fields);
					var rows = await folder.FetchAsync (wanted.Keys.ToArray (), request, cancellationToken).ConfigureAwait (false);
					var incomplete = new HashSet<UniqueId> ();

					EnsureGeneration (folder, validity);

					foreach (var row in rows) {
						if (!wanted.TryGetValue (row.UniqueId, out var match))
							continue;

						if ((fields.HasFlag (MessageSummaryItems.BodyStructure) && ((row.Fields & MessageSummaryItems.BodyStructure) == 0 || row.Body == null)) ||
							(fields.HasFlag (MessageSummaryItems.Envelope) && row.Envelope == null) || (headers.Count > 0 && row.Headers == null)) {
							incomplete.Add (row.UniqueId);
							continue;
						}

						wanted.Remove (row.UniqueId);
						incomplete.Remove (row.UniqueId);

						var decision = match (row.UniqueId, row);

						if (decision == null) {
							ReportUnknown (row.UniqueId, unknown);
						} else if (decision.Value) {
							accepted.Add (row.UniqueId);
							attachments?.Remember (row);
						}
					}

					if (incomplete.Count != 0)
						throw new ImapProtocolException ("The server did not return the required search metadata (ENVELOPE, headers or BODYSTRUCTURE).");
				}

				for (int i = offset; i < offset + count; i++) {
					if (accepted.Contains (candidates[i]))
						result.Add (candidates[i]);
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();

			EnsureGeneration (folder, validity);

			return result.ToArray ();
		}

		static void ReportUnknown (UniqueId uid, Action<UniqueId>? unknown)
		{
			if (unknown == null)
				throw new InvalidOperationException ("Some message bodies are not cached. Conversation matches cannot be determined.");

			unknown (uid);
		}

		static void CollectCutoffs (SearchQuery? query, long reference, SortedSet<long> cutoffs)
		{
			if (query is NumericSearchQuery age && age.Term is SearchTerm.Older or SearchTerm.Younger) {
				cutoffs.Add (reference - (long) age.Value);
			} else if (query is BinarySearchQuery binary) {
				CollectCutoffs (binary.Left, reference, cutoffs);
				CollectCutoffs (binary.Right, reference, cutoffs);
			} else if (query is UnarySearchQuery unary) {
				CollectCutoffs (unary.Operand, reference, cutoffs);
			}
		}

		static async Task<Dictionary<UniqueId, DateTimeOffset>> GetDatesAsync (IMailFolder folder, uint validity, UniqueId[] batch,
			OfflineImapQueryPage page, CancellationToken cancellationToken)
		{
			var dates = new Dictionary<UniqueId, DateTimeOffset> ();
			var missing = batch.ToHashSet ();

			foreach (var row in page.Rows) {
				if (row.Summary.InternalDate is { } date && missing.Remove (row.Summary.UniqueId))
					dates.Add (row.Summary.UniqueId, date);
			}

			if (missing.Count != 0) {
				var fields = MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate;
				var rows = await folder.FetchAsync (missing.ToArray (), fields, cancellationToken).ConfigureAwait (false);
				var incomplete = new HashSet<UniqueId> ();

				EnsureGeneration (folder, validity);

				foreach (var row in rows) {
					if (!missing.Contains (row.UniqueId))
						continue;

					if (row.InternalDate is { } date) {
						missing.Remove (row.UniqueId);
						incomplete.Remove (row.UniqueId);
						dates.Add (row.UniqueId, date);
					} else {
						incomplete.Add (row.UniqueId);
					}
				}

				if (incomplete.Count != 0)
					throw new ImapProtocolException ("The server did not return a usable INTERNALDATE for an age search.");
			}

			return dates;
		}

		static void EnsureGeneration (IMailFolder folder, uint validity)
		{
			if (!folder.IsOpen || validity == 0 || folder.UidValidity != validity)
				throw new InvalidOperationException ("Mailbox identity changed during search.");
		}
	}
}
