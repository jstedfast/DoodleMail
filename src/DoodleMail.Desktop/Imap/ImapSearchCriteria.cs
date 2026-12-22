// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Holds the IMAP predicates for each possible outcome of the local attachment test.
	/// </summary>
	/// <remarks>
	/// Evaluate <see cref="Candidates"/> first. If the two branches disagree for a UID,
	/// its MIME structure determines which branch applies. A null branch cannot match;
	/// it does not mean that attachment metadata is missing.
	/// </remarks>
	/// <param name="With">Predicate for messages with attachments, or null if none can match.</param>
	/// <param name="Without">Predicate for messages without attachments, or null if none can match.</param>
	internal sealed record ImapSearchCriteria (SearchQuery? With, SearchQuery? Without)
	{
		const int BatchSize = 256;

		/// <summary>
		/// Gets whether a message's body structure can change the outcome.
		/// </summary>
		/// <value>True when the two attachment branches differ.</value>
		internal bool NeedsAttachmentCheck {
			get { return With != Without; }
		}

		/// <summary>
		/// Gets the single clock reading used to evaluate relative INTERNALDATE predicates without WITHIN.
		/// </summary>
		/// <value>The plan's reference instant, or null when no local age check is required.</value>
		internal DateTimeOffset? AgeReference { get; init; }

		/// <summary>
		/// Gets whether the candidate UIDs need local age or attachment checks.
		/// </summary>
		/// <value>True if the candidate list alone is not guaranteed to be exact.</value>
		internal bool NeedsRefinement {
			get { return NeedsAttachmentCheck || AgeReference.HasValue; }
		}

		/// <summary>
		/// Gets a server predicate that includes every possible match without relying on MIME metadata.
		/// </summary>
		/// <remarks>
		/// When <see cref="AgeReference"/> is set, the predicate uses calendar-day bounds wide
		/// enough to include the cutoff in any message time zone, including under negation.
		/// </remarks>
		/// <value>A superset of the matching UIDs expressed as a search predicate; if neither branch can match, it matches nothing.</value>
		internal SearchQuery Candidates {
			get {
				var candidates = Combine (With, Without, false);

				if (AgeReference is { } reference)
					candidates = RewriteAge (candidates, reference, null);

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

		static SearchQuery? RewriteAge (SearchQuery? query, DateTimeOffset reference, DateTimeOffset? received, bool upper = true)
		{
			if (query is NumericSearchQuery age && age.Term is SearchTerm.Older or SearchTerm.Younger) {
				if (received.HasValue)
					return MailSearchPlan.MatchesAge (age, reference, received.Value) ? SearchQuery.All : null;

				// BEFORE/SINCE ignore the INTERNALDATE time and zone. Its calendar day may be
				// one day either side of the UTC cutoff; BEFORE also excludes its argument.
				var day = reference.UtcDateTime.AddSeconds (-(long) age.Value).Date;
				return age.Term == SearchTerm.Older ? SearchQuery.DeliveredBefore (day.AddDays (upper ? 2 : -1)) :
					SearchQuery.DeliveredAfter (day.AddDays (upper ? -1 : 2));
			}

			if (query is BinarySearchQuery binary) {
				var left = RewriteAge (binary.Left, reference, received, upper);
				var right = RewriteAge (binary.Right, reference, received, upper);

				return left == binary.Left && right == binary.Right ? binary : Combine (left, right, binary.Term == SearchTerm.And);
			}

			if (query is UnarySearchQuery unary) {
				bool not = unary.Term == SearchTerm.Not;
				var operand = RewriteAge (unary.Operand, reference, received, not ? !upper : upper);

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
		/// <param name="progress">Receives the cumulative number examined and newly confirmed cache message keys, not live UIDs.</param>
		/// <param name="cancellationToken">Cancels index lookup or iteration; prior callbacks are not withdrawn.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		internal void ScanCache (OfflineImapAccount cache, Guid folder,
			Action<int, IReadOnlyList<Guid>> progress, CancellationToken cancellationToken)
		{
			if (AgeReference is { } reference) {
				CacheAgeSearch.Scan (cache, folder, With, Without, reference, progress, cancellationToken);
				return;
			}

			if (!NeedsAttachmentCheck) {
				cache.SearchIndex (folder, Candidates, (checkedCount, keys, _) => progress (checkedCount, keys), cancellationToken);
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
				progress (examined, matches);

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
		/// <param name="progress">Receives the number examined and newly matched membership keys.</param>
		/// <param name="cancellationToken">Stops the scan without withdrawing earlier matches.</param>
		/// <param name="incomplete">Allows IMAP to start as soon as the index reports an undecidable predicate.</param>
		/// <returns>Whether all expected memberships were classified.</returns>
		internal bool SearchCached (OfflineImapAccount cache, Guid folder, int? expected, Action<int, IReadOnlyList<Guid>> progress,
			CancellationToken cancellationToken, Action? incomplete = null)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (!NeedsRefinement) {
				var index = cache.SearchIndex (folder, Candidates, (count, keys, unknown) => {
					if (unknown != 0 && incomplete != null) {
						incomplete ();
						incomplete = null;
					}

					progress (count, keys);
				}, cancellationToken);

				return index.Examined == expected && index.UnknownCount == 0;
			}

			var decided = new HashSet<Guid> ();
			int examined = 0;

			ScanCache (cache, folder, (count, keys) => {
				examined = count;
				decided.UnionWith (keys);
				progress (count, keys);
			}, cancellationToken);

			if (examined != expected)
				return false;

			var with = Negate (With);
			var inverse = this with { With = with, Without = With == Without ? with : Negate (Without) };
			int checkedAgain = 0;

			inverse.ScanCache (cache, folder, (count, keys) => {
				checkedAgain = count;
				decided.UnionWith (keys);
			}, cancellationToken);

			return checkedAgain == examined && decided.Count == examined;
		}

		static SearchQuery? Negate (SearchQuery? query)
		{
			if (query == null)
				return SearchQuery.All;

			return query == SearchQuery.All ? null : SearchQuery.Not (query);
		}

		static async Task<HashSet<UniqueId>?> ServerBranchAsync (IMailFolder folder, SearchQuery? branch, SearchQuery? other, CancellationToken cancellationToken)
		{
			if (branch == null)
				return [];

			if (other == null || branch == SearchQuery.All)
				return null;

			return (await folder.SearchAsync (branch, cancellationToken).ConfigureAwait (false)).ToHashSet ();
		}

		/// <summary>
		/// Refines an ordered UID snapshot using cached internal dates and MIME structures, fetching only missing metadata.
		/// </summary>
		/// <remarks>
		/// The caller owns the serialized IMAP connection. No message bodies are downloaded. A UID omitted
		/// from a requested metadata FETCH is treated as expunged. Cancellation, unusable metadata or a new
		/// UIDVALIDITY aborts the operation rather than publishing a partial result.
		/// </remarks>
		/// <param name="folder">The selected folder for this snapshot.</param>
		/// <param name="validity">The UIDVALIDITY observed when the candidates were collected.</param>
		/// <param name="candidates">Candidate UIDs in the requested display order.</param>
		/// <param name="readCache">Reads a range of snapshot positions without network I/O.</param>
		/// <param name="serviceRead">Services queued reader work between batches.</param>
		/// <param name="cancellationToken">Cancels refinement and pending IMAP operations.</param>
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
			Func<int, int, OfflineImapQueryPage> readCache, Func<Task> serviceRead, CancellationToken cancellationToken)
		{
			EnsureGeneration (folder, validity);

			HashSet<UniqueId>? yes = null, no = null;
			var result = new List<UniqueId> ();
			long[] cutoffs = [];

			if (AgeReference is { } clock) {
				var boundaries = new SortedSet<long> ();

				CollectCutoffs (With, clock.ToUnixTimeSeconds (), boundaries);

				if (With != Without)
					CollectCutoffs (Without, clock.ToUnixTimeSeconds (), boundaries);

				cutoffs = boundaries.ToArray ();
			} else {
				yes = await ServerBranchAsync (folder, With, Without, cancellationToken).ConfigureAwait (false);
				EnsureGeneration (folder, validity);
				no = await ServerBranchAsync (folder, Without, With, cancellationToken).ConfigureAwait (false);
			}

			for (int offset = 0; offset < candidates.Length; offset += BatchSize) {
				cancellationToken.ThrowIfCancellationRequested ();

				await serviceRead ().ConfigureAwait (false);
				EnsureGeneration (folder, validity);

				int count = Math.Min (BatchSize, candidates.Length - offset);
				var wanted = new Dictionary<UniqueId, bool> ();
				var accepted = new HashSet<UniqueId> ();
				OfflineImapQueryPage? page = null;

				if (AgeReference is { } reference) {
					page = readCache (offset, count);
					var dates = await GetDatesAsync (folder, validity, candidates[offset..(offset + count)], page, cancellationToken).ConfigureAwait (false);

					yes = [];
					no = With == Without ? yes : [];

					// All dates between the same two cutoffs specialize identically. A date
					// exactly at a cutoff has its own group (both OLDER and YOUNGER include it).
					foreach (var group in dates.GroupBy (pair => Array.BinarySearch (cutoffs, pair.Value.ToUnixTimeSeconds ()))) {
						var received = group.First ().Value;
						var scope = group.Select (pair => pair.Key).ToArray ();

						await MatchGroupAsync (folder, validity, scope, RewriteAge (With, reference, received), yes, cancellationToken).ConfigureAwait (false);

						if (With != Without)
							await MatchGroupAsync (folder, validity, scope, RewriteAge (Without, reference, received), no, cancellationToken).ConfigureAwait (false);
					}
				}

				for (int i = offset; i < offset + count; i++) {
					var uid = candidates[i];
					bool with = yes == null || yes.Contains (uid);
					bool without = no == null || no.Contains (uid);

					if (with != without)
						wanted.Add (uid, with);
					else if (with)
						accepted.Add (uid);
				}

				if (wanted.Count != 0) {
					page ??= readCache (offset, count);

					foreach (var row in page.Rows) {
						var summary = row.Summary;

						if (summary.Body != null && wanted.Remove (summary.UniqueId, out bool with) && summary.Attachments.Any () == with)
							accepted.Add (summary.UniqueId);
					}
				}

				if (wanted.Count != 0) {
					var fields = MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure;
					var rows = await folder.FetchAsync (wanted.Keys.ToArray (), fields, cancellationToken).ConfigureAwait (false);
					var incomplete = new HashSet<UniqueId> ();

					EnsureGeneration (folder, validity);

					foreach (var row in rows) {
						if (!wanted.TryGetValue (row.UniqueId, out bool with))
							continue;

						if ((row.Fields & MessageSummaryItems.BodyStructure) == 0 || row.Body == null) {
							incomplete.Add (row.UniqueId);
							continue;
						}

						wanted.Remove (row.UniqueId);
						incomplete.Remove (row.UniqueId);

						if (row.Attachments.Any () == with)
							accepted.Add (row.UniqueId);
					}

					if (incomplete.Count != 0)
						throw new ImapProtocolException ("The server did not return a usable BODYSTRUCTURE for an attachment search.");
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

		static async Task MatchGroupAsync (IMailFolder folder, uint validity, UniqueId[] scope, SearchQuery? branch,
			HashSet<UniqueId> matches, CancellationToken cancellationToken)
		{
			if (branch == SearchQuery.All) {
				matches.UnionWith (scope);
			} else if (branch != null) {
				var found = await folder.SearchAsync (scope, branch, cancellationToken).ConfigureAwait (false);

				EnsureGeneration (folder, validity);
				matches.UnionWith (scope.Intersect (found));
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
