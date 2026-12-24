// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;
using MailKit.Search;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Evaluates rolling ages and MIME filters locally and delegates ordinary criteria to the offline index.
	/// </summary>
	/// <remarks>
	/// All pages use one reference instant, so the age boundary does not move during a scan.
	/// Unknown dates are not counted as evidence for either an age test or its negation.
	/// </remarks>
	internal static class CacheAgeSearch
	{
		readonly record struct Evidence (Guid Key, OfflineImapMessageSummary? Summary, IReadOnlyList<string>? Names);

		static bool NeedsLocalCheck (SearchQuery query)
		{
			return query switch {
				MimeSearchQuery or RegexSearchQuery or MailSearchPlan.ThreadQuery => true,
				BinarySearchQuery binary => NeedsLocalCheck (binary.Left) || NeedsLocalCheck (binary.Right),
				UnarySearchQuery unary => NeedsLocalCheck (unary.Operand),
				_ => query.Term is SearchTerm.Younger or SearchTerm.Older
			};
		}

		static Func<Evidence, bool> Confirmed (OfflineImapAccount cache, Guid folder, SearchQuery? query,
			bool negate, DateTimeOffset? reference, CancellationToken cancellationToken,
			IReadOnlyDictionary<MailSearchPlan.ThreadQuery, HashSet<Guid>>? threads)
		{
			if (query == null || query == SearchQuery.All)
				return _ => (query != null) != negate;

			if (!NeedsLocalCheck (query)) {
				// Negate before searching the index: absence from its definite hits can also mean unknown.
				var matches = cache.SearchIndex (folder, negate ? SearchQuery.Not (query) : query, cancellationToken: cancellationToken).Matches.ToHashSet ();
				return row => matches.Contains (row.Key);
			}

			if (query is MimeSearchQuery mime)
				return row => (row.Names != null ? row.Names.Any (mime.Matches) : mime.MatchesStructure (row.Summary)) == !negate;

			if (query is RegexSearchQuery regex)
				return row => MatchesRegex (cache, row.Summary!, regex, cancellationToken) == !negate;

			if (query is MailSearchPlan.ThreadQuery thread) {
				var matches = threads![thread];

				return row => matches.Contains (row.Key) != negate;
			}

			if (query is NumericSearchQuery age && reference is { } clock)
				return row => row.Summary?.InternalDate is { } date && MailSearchPlan.MatchesAge (age, clock, date) != negate;

			if (query is UnarySearchQuery { Term: SearchTerm.Not } not)
				return Confirmed (cache, folder, not.Operand, !negate, reference, cancellationToken, threads);

			if (query is BinarySearchQuery binary && binary.Term is SearchTerm.And or SearchTerm.Or) {
				var left = Confirmed (cache, folder, binary.Left, negate, reference, cancellationToken, threads);
				var right = Confirmed (cache, folder, binary.Right, negate, reference, cancellationToken, threads);

				return (binary.Term == SearchTerm.And) != negate ? row => left (row) && right (row) : row => left (row) || right (row);
			}

			throw new InvalidOperationException ("Cannot evaluate this combination of search operators in the offline cache.");
		}

		/// <summary>
		/// Tests one cached field on the search worker. Missing content is not evidence for either polarity.
		/// </summary>
		internal static bool? MatchesRegex (OfflineImapAccount cache, OfflineImapMessageSummary row, RegexSearchQuery regex, CancellationToken token)
		{
			token.ThrowIfCancellationRequested ();

			if (regex.HeaderName == null)
				return ImapInbox.MatchCachedBodyAsync (cache, row.Key, row.Body, regex.Pattern.IsMatch, token).GetAwaiter ().GetResult ();

			if (MatchesMetadata (row, regex) is { } match)
				return match;

			try {
				using var stream = cache.OpenContent (row.Key);
				var headers = MimeKit.HeaderList.Load (stream, token);

				return regex.MatchesHeaders (headers);
			} catch (System.IO.FileNotFoundException) {
				return null;
			}
		}

		/// <summary>
		/// Checks only the requested summary data. A cached header list can omit unrequested fields.
		/// </summary>
		internal static bool? MatchesMetadata (IMessageSummary? row, RegexSearchQuery regex)
		{
			if (regex.UsesEnvelope && row?.Envelope != null)
				return regex.MatchesEnvelope (row.Envelope);

			if (regex.HeaderName is { } name && row?.Headers != null &&
				(row is not OfflineImapMessageSummary cached || cached.FetchedHeaders.Contains (name)))
				return regex.MatchesHeaders (row.Headers);

			return null;
		}

		/// <summary>
		/// Publishes only definite matches. A missing internal date or body structure cannot prove a negated condition.
		/// </summary>
		/// <remarks>
		/// Filename-only filters use the decoded index without materializing each summary. Dates, MIME
		/// types and attachment presence need summaries. Negation is evaluated before collecting hits
		/// from the folder: a message with unknown metadata may satisfy neither test conclusively.
		/// </remarks>
		/// <param name="cache">Offline account whose summaries and index are consulted without network I/O.</param>
		/// <param name="folder">Persistent key of the cached folder.</param>
		/// <param name="with">Predicate for messages with attachments, or null if none can match.</param>
		/// <param name="without">Predicate for messages without attachments, or null if none can match.</param>
		/// <param name="reference">Single clock reading shared by all age comparisons, or null for searches without age tests.</param>
		/// <param name="progress">Receives the cumulative number examined and this page's matching cache keys, possibly empty.</param>
		/// <param name="cancellationToken">Cancels further scanning without retracting previously reported keys.</param>
		/// <param name="threads">Complete conversation matches keyed by inner condition, or null for an ordinary query.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The search combines a relative age with an operator the offline evaluator cannot apply.
		/// </exception>
		internal static void Scan (OfflineImapAccount cache, Guid folder, SearchQuery? with, SearchQuery? without, DateTimeOffset? reference,
			Action<int, IReadOnlyList<Guid>> progress, CancellationToken cancellationToken,
			IReadOnlyDictionary<MailSearchPlan.ThreadQuery, HashSet<Guid>>? threads)
		{
			const int batchSize = 256;
			var yes = Confirmed (cache, folder, with, false, reference, cancellationToken, threads);
			var no = with == without ? yes : Confirmed (cache, folder, without, false, reference, cancellationToken, threads);

			if (with == without && !reference.HasValue && threads == null && !MimeSearchQuery.ContainsFilter (with, typesOnly: true) &&
				!ImapSearchCriteria.RegexTerms (with).Any ()) {
				var batch = new List<Guid> ();
				int examined = 0;

				foreach (var (key, names) in cache.EnumerateCachedAttachmentNames (folder, cancellationToken)) {
					if (yes (new Evidence (key, null, names)))
						batch.Add (key);

					if (++examined % batchSize == 0) {
						progress (examined, batch);
						batch = new List<Guid> ();
					}
				}

				if (examined % batchSize != 0)
					progress (examined, batch);
				return;
			}

			for (int offset = 0; ; offset += batchSize) {
				cancellationToken.ThrowIfCancellationRequested ();

				var rows = cache.GetSummaries (folder, offset, batchSize, SortOrder.Ascending);
				var hits = new List<Guid> ();

				foreach (var row in rows) {
					var evidence = new Evidence (row.Key, row, null);
					bool present = yes (evidence);
					bool absent = with == without ? present : no (evidence);

					if (present == absent ? present : row.Body != null && row.Attachments.Any () == present)
						hits.Add (row.Key);
				}

				progress (offset + rows.Count, hits);

				if (rows.Count < batchSize)
					return;
			}
		}
	}
}
