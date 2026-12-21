// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;
using MailKit.Search;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Evaluates rolling age bounds against cached INTERNALDATEs and delegates ordinary criteria to the offline index.
	/// </summary>
	/// <remarks>
	/// All pages use one reference instant, so the age boundary does not move during a scan.
	/// Unknown dates are not counted as evidence for either an age test or its negation.
	/// </remarks>
	internal static class CacheAgeSearch
	{
		static bool IncludesAge (SearchQuery query)
		{
			return query switch {
				BinarySearchQuery binary => IncludesAge (binary.Left) || IncludesAge (binary.Right),
				UnarySearchQuery unary => IncludesAge (unary.Operand),
				_ => query.Term is SearchTerm.Younger or SearchTerm.Older
			};
		}

		static Func<OfflineImapMessageSummary, bool> Confirmed (OfflineImapAccount cache, Guid folder, SearchQuery? query,
			bool negate, DateTimeOffset reference, CancellationToken cancellationToken)
		{
			if (query == null || query == SearchQuery.All)
				return _ => (query != null) != negate;

			if (!IncludesAge (query)) {
				// Negate before searching the index: absence from its definite hits can also mean unknown.
				var matches = cache.SearchIndex (folder, negate ? SearchQuery.Not (query) : query, cancellationToken: cancellationToken).Matches.ToHashSet ();
				return row => matches.Contains (row.Key);
			}

			if (query is NumericSearchQuery age)
				return row => row.InternalDate is { } date && MailSearchPlan.MatchesAge (age, reference, date) != negate;

			if (query is UnarySearchQuery { Term: SearchTerm.Not } not)
				return Confirmed (cache, folder, not.Operand, !negate, reference, cancellationToken);

			if (query is BinarySearchQuery binary && binary.Term is SearchTerm.And or SearchTerm.Or) {
				var left = Confirmed (cache, folder, binary.Left, negate, reference, cancellationToken);
				var right = Confirmed (cache, folder, binary.Right, negate, reference, cancellationToken);

				return (binary.Term == SearchTerm.And) != negate ? row => left (row) && right (row) : row => left (row) || right (row);
			}

			throw new InvalidOperationException ("Cannot evaluate this combination of search operators in the offline cache.");
		}

		/// <summary>
		/// Publishes only definite matches. A missing internal date or body structure cannot prove a negated condition.
		/// </summary>
		/// <remarks>
		/// Compares cached internal dates at whole-second precision and delegates age-free subexpressions
		/// to the offline index. Negation is evaluated by the index, not by subtracting known hits
		/// from the folder: a message with unknown metadata may satisfy neither test conclusively.
		/// </remarks>
		/// <param name="cache">Offline account whose summaries and index are consulted without network I/O.</param>
		/// <param name="folder">Persistent key of the cached folder.</param>
		/// <param name="with">Predicate for messages with attachments, or null if none can match.</param>
		/// <param name="without">Predicate for messages without attachments, or null if none can match.</param>
		/// <param name="reference">Single clock reading shared by all age comparisons in every page.</param>
		/// <param name="progress">Receives the cumulative number examined and this page's matching cache keys, possibly empty.</param>
		/// <param name="cancellationToken">Cancels further scanning without retracting previously reported keys.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The search combines a relative age with an operator the offline evaluator cannot apply.
		/// </exception>
		internal static void Scan (OfflineImapAccount cache, Guid folder, SearchQuery? with, SearchQuery? without, DateTimeOffset reference,
			Action<int, IReadOnlyList<Guid>> progress, CancellationToken cancellationToken)
		{
			const int batchSize = 256;
			var yes = Confirmed (cache, folder, with, false, reference, cancellationToken);
			var no = with == without ? yes : Confirmed (cache, folder, without, false, reference, cancellationToken);

			for (int offset = 0; ; offset += batchSize) {
				cancellationToken.ThrowIfCancellationRequested ();

				var rows = cache.GetSummaries (folder, offset, batchSize, SortOrder.Ascending);
				var hits = new List<Guid> ();

				foreach (var row in rows) {
					bool present = yes (row);
					bool absent = with == without ? present : no (row);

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
