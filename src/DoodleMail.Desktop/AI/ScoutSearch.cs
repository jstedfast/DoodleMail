// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text.RegularExpressions;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Binds a numbered passage to its original folder membership and search filters.
	/// </summary>
	/// <remarks>
	/// Sent is the calendar date in the verified original's Date header, not the mailbox arrival date.
	/// </remarks>
	internal sealed record ScoutSource (SearchHit Hit, string Passage, FolderQuery Query, DateOnly? Sent = null);

	/// <summary>
	/// Describes the local filters, source order, ranking inputs and cumulative message count for one search.
	/// Semantic queries include the context variants actually passed to the encoder.
	/// </summary>
	internal readonly record struct ScoutSearchProgress (string Filters, string[] Keywords, IReadOnlyList<string> SemanticQueries,
		int FolderCount, int Examined, ScoutSearchSort Sort);

	/// <summary>
	/// Selects how Scout interprets and ranks a cached body search.
	/// </summary>
	internal enum ScoutSearchMode
	{
		/// <summary>
		/// Interpret natural filters and combine lexical and available semantic rankings.
		/// </summary>
		Hybrid,

		/// <summary>
		/// Match one entire phrase or identifier, ignoring case and differences in whitespace.
		/// </summary>
		Exact,

		/// <summary>
		/// Rank literal words and adjacent pairs without inferring filters or using embeddings.
		/// </summary>
		Keyword,

		/// <summary>
		/// Compare the whole query vector to cached passages without lexical boosting or filters.
		/// </summary>
		Semantic
	}

	/// <summary>
	/// Orders matching Scout sources by relevance or by mailbox arrival time.
	/// </summary>
	internal enum ScoutSearchSort
	{
		/// <summary>
		/// Show the strongest matches first, using arrival time to break ties.
		/// </summary>
		Relevance,

		/// <summary>
		/// Show the most recently received matches first, with undated messages last.
		/// </summary>
		Newest,

		/// <summary>
		/// Show the earliest received matches first, with undated messages last.
		/// </summary>
		Oldest
	}

	/// <summary>
	/// Finds evidence in cached bodies without consulting a mail server or changing the message list.
	/// </summary>
	internal sealed class ScoutSearch
	{
		const int MaxSources = 5;
		const int PassageLength = ScoutMail.MaxText / MaxSources;
		const int MaxTerms = sizeof (uint) * 8;
		const float MinimumSemantic = 0.3f;
		const int FusionConstant = 60;
		// A perfect paraphrase with no literal overlap scores 0.75 in SemanticPrompt.
		const float RelativeCutoff = 0.75f;

		// Up to 32 distinct words and 31 adjacent pairs fit in one mask. Overlapping
		// passages and MIME alternatives count only once for document frequency.
		sealed record Candidate (SearchMembership Message, string Passage, ulong Matches, float Semantic, long? DateRank);
		sealed record Evidence (Candidate Candidate, float Lexical, float Confidence);

		static readonly Regex dateOrder = new Regex (@"\b(most\s+recent|newest|latest|oldest|earliest)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

		static readonly HashSet<string> stopWords = new HashSet<string> (StringComparer.OrdinalIgnoreCase) {
			"a", "about", "an", "and", "are", "at", "can", "could", "did", "do", "does", "email", "emails", "find",
			"for", "from", "has", "have", "how", "i", "in", "is", "it", "mail", "me", "message", "messages", "much",
			"my", "of", "on", "or", "our", "please", "say", "show", "tell", "that", "the", "this", "to", "was",
			"we", "were", "what", "when", "where", "which", "who", "why", "will", "with", "you"
		};
		readonly Func<Location, IFolderSource> source;
		readonly LocalStore archive;

		/// <summary>
		/// Gets the optional recipient of local query details and counts across all eligible folders.
		/// </summary>
		internal IProgress<ScoutSearchProgress>? Progress { get; init; }

		/// <summary>
		/// Selects the index for a mailbox and encoder without enabling persistence.
		/// </summary>
		internal Func<Guid?, EmbeddingProfile, SemanticIndex> IndexFor { get; init; } = SemanticIndex.ForAccount;

		/// <summary>
		/// Gets the memory-only cache shared by the window's queued searches.
		/// </summary>
		internal ScoutPassageCache Cache { get; init; } = new ScoutPassageCache ();

		/// <summary>
		/// Borrows the archive and folder adapters for the duration of a queued cache read.
		/// </summary>
		internal ScoutSearch (LocalStore archive, Func<Location, IFolderSource> source)
		{
			this.archive = archive;
			this.source = source;
		}

		/// <summary>
		/// Recognizes only the lowercase mode names advertised to agents. Each tool chooses its own default.
		/// </summary>
		internal static ScoutSearchMode? ParseMode (string? name)
		{
			return name switch {
				"hybrid" => ScoutSearchMode.Hybrid,
				"exact" => ScoutSearchMode.Exact,
				"keyword" => ScoutSearchMode.Keyword,
				"semantic" => ScoutSearchMode.Semantic,
				_ => null
			};
		}

		/// <summary>
		/// Infers the default order before a provider shortens the question to search terms.
		/// </summary>
		internal static ScoutSearchSort SortFor (string question)
		{
			return dateOrder.Match (question).Value.ToLowerInvariant () switch {
				"" => ScoutSearchSort.Relevance,
				"oldest" or "earliest" => ScoutSearchSort.Oldest,
				_ => ScoutSearchSort.Newest
			};
		}

		// Higher ranks come first. Missing arrival dates sort last in either direction.
		static long? DateRank (SearchMembership message, ScoutSearchSort sort)
		{
			return sort switch {
				ScoutSearchSort.Newest => message.Received?.UtcTicks,
				ScoutSearchSort.Oldest => -message.Received?.UtcTicks,
				_ => null
			};
		}

		static IEnumerable<string> Windows (string text, CancellationToken cancellationToken)
		{
			for (int start = 0; start < text.Length;) {
				cancellationToken.ThrowIfCancellationRequested ();

				int end = Math.Min (start + PassageLength, text.Length);

				if (end < text.Length && char.IsLowSurrogate (text[end]))
					end--;

				yield return text[start..end].Trim ();

				if (end == text.Length)
					yield break;

				start = end - 96;
				if (char.IsLowSurrogate (text[start]))
					start++;
			}
		}

		static string Normalize (string text)
		{
			return string.Join (' ', text.Split ((char[]?) null, StringSplitOptions.RemoveEmptyEntries));
		}

		static (string[] Terms, uint Identifiers) Keywords (string topic)
		{
			var terms = new List<string> ();
			uint identifiers = 0;

			foreach (Match match in Regex.Matches (topic, @"[\p{L}\p{N}]+(?:[._/+-][\p{L}\p{N}]+)*")) {
				var token = match.Value;
				int digits = token.Count (char.IsDigit);
				bool identifier = digits > 0 && (digits >= 5 || digits != token.Length || (match.Index > 0 && topic[match.Index - 1] == '#'));

				// Keep codes intact, but still search ordinary hyphenated words independently.
				foreach (var word in identifier ? new[] { token } : token.Split ('.', '_', '/', '+', '-')) {
					if (stopWords.Contains (word) || terms.Contains (word, StringComparer.OrdinalIgnoreCase))
						continue;

					if (identifier)
						identifiers |= 1u << terms.Count;

					terms.Add (word);
					if (terms.Count == MaxTerms)
						return (terms.ToArray (), identifiers);
				}
			}

			return (terms.ToArray (), identifiers);
		}

		static (uint Words, string Text)[] WordPairs (string topic, string[] terms)
		{
			var pairs = new List<(uint, string)> ();
			var normalized = Normalize (topic);

			// Don't invent phrases by removing intervening stop words or punctuation.
			for (int i = 1; i < terms.Length; i++) {
				var pair = terms[i - 1] + " " + terms[i];

				if (SemanticPrompt.IndexOfTerm (normalized, pair) >= 0)
					pairs.Add ((3u << (i - 1), pair));
			}

			return pairs.ToArray ();
		}

		static async Task<SearchMembership[]> LocalPageAsync (FolderResult result, Location target, string path, int start, int count, CancellationToken cancellationToken)
		{
			var page = await result.ReadRangeAsync (start, count, cancellationToken).ConfigureAwait (false);

			return page.Values.Cast<ArchiveRow> ().Select (row => new SearchMembership (target, path, row.EmailId, row.Received, row.Uid)).ToArray ();
		}

		/// <summary>
		/// Ranks only body passages, keeping a bounded shortlist across all eligible folders.
		/// </summary>
		/// <remarks>
		/// Run on a worker thread. The caller owns the optional encoder. Reuse enabled body
		/// indexes by text digest, never by message position. Reopen shortlisted originals
		/// so a hidden alternative, stale cache entry or encrypted body cannot become evidence.
		/// </remarks>
		internal Task<ScoutSource[]> FindAsync (string question, (Location Target, string Path)[] folders,
			ISemanticEncoder? encoder, CancellationToken cancellationToken)
		{
			return FindAsync (question, folders, encoder, ScoutSearchMode.Hybrid, SortFor (question), cancellationToken);
		}

		/// <summary>
		/// Searches the supplied cached folders with the selected matching strategy and verifies each returned passage.
		/// </summary>
		/// <remarks>
		/// Only hybrid searches infer mail filters. The caller owns the encoder, which is required for
		/// semantic searches and unused for exact and keyword searches.
		/// </remarks>
		internal Task<ScoutSource[]> FindAsync (string question, (Location Target, string Path)[] folders,
			ISemanticEncoder? encoder, ScoutSearchMode mode, CancellationToken cancellationToken)
		{
			return FindAsync (question, folders, encoder, mode, ScoutSearchSort.Relevance, cancellationToken);
		}

		/// <summary>
		/// Applies the requested source order before limiting the search to Scout's five results.
		/// </summary>
		internal Task<ScoutSource[]> FindAsync (string question, (Location Target, string Path)[] folders,
			ISemanticEncoder? encoder, ScoutSearchMode mode, ScoutSearchSort sort, CancellationToken cancellationToken)
		{
			return FindAsync (question, folders, encoder, mode, sort, Preferences.User.SearchSyntax, MaxSources, cancellationToken);
		}

		/// <summary>
		/// Ranks verified passages across the supplied folders using the caller's filter syntax and result budget.
		/// </summary>
		/// <remarks>
		/// The caller owns the encoder. MCP may request one extra verified result to detect truncation
		/// without changing the five-source budget used to build Scout prompts.
		/// </remarks>
		internal async Task<ScoutSource[]> FindAsync (string question, (Location Target, string Path)[] folders,
			ISemanticEncoder? encoder, ScoutSearchMode mode, ScoutSearchSort sort, SearchSyntax syntax, int limit, CancellationToken cancellationToken)
		{
			var description = question.Trim ();
			int shortlistLimit = Math.Max (SemanticSearch.Limit, limit);

			cancellationToken.ThrowIfCancellationRequested ();
			ArgumentOutOfRangeException.ThrowIfLessThan (limit, 1);
			ArgumentOutOfRangeException.ThrowIfGreaterThan (limit, SemanticSearch.Limit + 1);

			if (mode == ScoutSearchMode.Hybrid)
				description = description.TrimEnd ('?').TrimEnd ();

			if (sort != ScoutSearchSort.Relevance && mode is ScoutSearchMode.Hybrid or ScoutSearchMode.Keyword)
				description = Normalize (dateOrder.Replace (description, " "));

			if (description.Length == 0)
				return [];

			var query = mode == ScoutSearchMode.Hybrid ?
				FolderQuery.ByMeaning (description, MailSortField.Date, true, FolderFilter.All, syntax) :
				FolderQuery.Parse ("", MailSortField.Date, true, FolderFilter.All, syntax, false);
			var topic = query.Natural?.Topic ?? description;
			var (terms, identifiers) = mode switch {
				ScoutSearchMode.Exact => (new[] { Normalize (topic) }, 0u),
				ScoutSearchMode.Semantic => (Array.Empty<string> (), 0u),
				ScoutSearchMode.Hybrid or ScoutSearchMode.Keyword => Keywords (topic),
				_ => throw new ArgumentOutOfRangeException (nameof (mode))
			};

			if (mode == ScoutSearchMode.Semantic)
				ArgumentNullException.ThrowIfNull (encoder);
			else if (terms.Length == 0)
				return [];

			if (mode is ScoutSearchMode.Exact or ScoutSearchMode.Keyword)
				encoder = null;

			using var timing = ActionTiming.Start ("scout.search");
			var queries = new List<string> ();
			SemanticPrompt? prompt = null;

			if (encoder != null) {
				if (mode == ScoutSearchMode.Semantic) {
					queries.Add (topic);
					prompt = new SemanticPrompt (encoder.EncodeQuery (topic), encoder.Profile, null);
				} else {
					prompt = new SemanticPrompt (topic, text => {
						queries.Add (text);
						return encoder.EncodeQuery (text);
					}, cancellationToken, encoder.Profile);
				}
			}

			var progress = new ScoutSearchProgress (query.Text, terms, queries, folders.Length, 0, sort);

			// For date questions, all topic words suffice regardless of their order in a message.
			// A partial match still needs to qualify on relevance, not just on its arrival date.
			var pairs = sort == ScoutSearchSort.Relevance ? WordPairs (topic, terms) : [];
			ulong allWords = (1UL << terms.Length) - 1;
			var frequencies = new int[terms.Length + pairs.Length];
			var keywords = frequencies.Select (_ => new List<Candidate> ()).ToArray ();
			var semantic = new List<Candidate> ();
			var inventories = new Dictionary<Guid, Dictionary<Guid, ScoutPassageCache.Stamp>> ();
			var replicas = new Dictionary<Guid, ReplicaSearch> ();
			Func<string, CancellationToken, IEnumerable<string>> split = encoder == null ? Windows : encoder.Passages;
			TimeSpan pagesTime = default, bodiesTime = default, scanTime = default;
			int requested = 0, documents = 0, scanned = 0, encoded = 0, reused = 0, skipped = 0;

			timing.Mark ("prompt", requested: queries.Count);
			Progress?.Report (progress);

			foreach (var (target, path) in folders) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (target.Account != null && replicas.ContainsKey (target.Account.Id))
					continue;

				var started = Stopwatch.GetTimestamp ();
				Dictionary<Guid, ScoutPassageCache.Stamp>? originals = null;
				MailAccount? imap = null;
				FolderResult? local = null;
				ReplicaSearch? replica = null;
				var remote = new List<SearchMembership> ();

				try {
					var folder = source (target);

					if (folder is ReplicaFolderSource { Account: { } owner }) {
						// Filter before grouping so a deleted label cannot displace a visible one.
						var visible = query.WithPlan (query.Plan!.WithCondition (MailKit.Search.SearchQuery.NotDeleted)).ForAccount (owner.Account);
						var scope = folders.Where (item => item.Target.Account == owner.Account)
							.Select (item => (item.Target, item.Path, visible)).ToArray ();

						replica = new ReplicaSearch (owner, scope, false, cancellationToken, trackContent: true);
						replicas.Add (owner.Account.Id, replica);
					} else if (folder is ImapFolderSource cached && target.Account is { } account) {
						var arrivals = cached.CachedArrivals (query, cancellationToken);

						if (arrivals.Length == 0) {
							timing.MarkSince ("folder.query", started);
							continue;
						}

						imap = account;
						if (!inventories.TryGetValue (imap.Id, out originals))
							inventories[imap.Id] = originals = ScoutPassageCache.Originals (imap, cancellationToken);

						foreach (var (key, date, deleted) in arrivals) {
							cancellationToken.ThrowIfCancellationRequested ();

							if (deleted != true && originals.ContainsKey (key))
								remote.Add (new SearchMembership (target, path, key, date));
						}

						if (remote.Count < arrivals.Length) {
							skipped += arrivals.Length - remote.Count;
							progress = progress with { Examined = progress.Examined + arrivals.Length - remote.Count };
							Progress?.Report (progress);
						}
					} else {
						local = await folder.QueryCachedAsync (query, cancellationToken).ConfigureAwait (false);
					}
				} catch (Exception ex) when (ex is FolderNotFoundException or KeyNotFoundException or FileNotFoundException or DirectoryNotFoundException) {
					Trace.TraceWarning ("Scout folder unavailable ({0}).", ex.GetType ().Name);
					continue;
				}

				timing.MarkSince ("folder.query", started);

				var index = encoder == null ? null : IndexFor (replica?.Owner.Account.Id ?? imap?.Id, encoder.Profile);
				var passages = index?.Storage == SemanticStorage.Passages ? index.Bodies : null;
				int pageSize = local != null ? 32 : 128;
				int length = replica?.Snapshot.Count ?? local?.Count ?? remote.Count;

				for (int start = 0; start < length; start += pageSize) {
					int count = Math.Min (pageSize, length - start);
					var seen = new Dictionary<int, ulong> ();
					IEnumerable<(int Position, string Text)> texts;
					IReadOnlyList<SearchMembership> page;

					started = Stopwatch.GetTimestamp ();
					if (replica != null) {
						var rows = replica.Snapshot.ReadCachedOriginals (start, count, cancellationToken);

						page = rows.Select (item => replica.Hit (item.Row).Membership).ToArray ();
						skipped += count - page.Count;
						pagesTime += Stopwatch.GetElapsedTime (started);

						started = Stopwatch.GetTimestamp ();
						var batch = Cache.ReadReplica (replica, rows, encoder?.Profile, split, cancellationToken);

						texts = batch.Passages;
						reused += batch.Reused;
					} else {
						page = local == null ? remote.GetRange (start, count) :
							await LocalPageAsync (local, target, path, start, count, cancellationToken).ConfigureAwait (false);
						pagesTime += Stopwatch.GetElapsedTime (started);

						// Release the offline account before inference so a refresh can
						// change the summary policy between pages.
						started = Stopwatch.GetTimestamp ();
						using var lease = imap == null ? null : SemanticIndexer.OpenCache (ImapInbox.DirectoryFor (imap), imap.Id, cancellationToken);
						var batch = await Cache.ReadAsync (archive, imap?.Id, lease?.Account, originals, page,
							encoder?.Profile, split, cancellationToken).ConfigureAwait (false);

						texts = batch.Passages;
						reused += batch.Reused;
					}

					bodiesTime += Stopwatch.GetElapsedTime (started);
					requested += page.Count;

					started = Stopwatch.GetTimestamp ();
					encoded += ScanPassages (texts, encoder, prompt, passages, cancellationToken, (position, text, score) => {
						scanned++;
						ulong matches = MatchTerms (text, terms, identifiers, pairs, mode);

						seen[position] = seen.GetValueOrDefault (position) | matches;
						if (matches == 0 && score < MinimumSemantic)
							return;

						var message = page[position];
						var candidate = new Candidate (message, Normalize (text), matches, score, DateRank (message, sort));

						// Rarity isn't known until the last folder. Reserve space for each
						// keyword so common terms cannot crowd out a rare name on an early page.
						for (ulong bits = matches; bits != 0; bits &= bits - 1)
							Keep (keywords[BitOperations.TrailingZeroCount (bits)], candidate, shortlistLimit, byMeaning: false);

						if (score >= MinimumSemantic)
							Keep (semantic, candidate, shortlistLimit, byMeaning: true);
					});

					documents += seen.Count;
					foreach (ulong matches in seen.Values) {
						for (ulong bits = matches; bits != 0; bits &= bits - 1)
							frequencies[BitOperations.TrailingZeroCount (bits)]++;
					}

					scanTime += Stopwatch.GetElapsedTime (started);
					progress = progress with { Examined = progress.Examined + count };
					Progress?.Report (progress);
				}
			}

			timing.MarkScan ("summaries", pagesTime, requested + skipped, progress.Examined - skipped);
			timing.MarkScan ("bodies", bodiesTime, progress.Examined - skipped, documents);
			timing.Mark ("passage-cache", requested: progress.Examined - skipped, returned: reused);
			timing.MarkScan ("passages", scanTime, scanned, encoded);

			var ranking = new Ranking (frequencies, documents, terms.Length, identifiers);
			var candidates = keywords.SelectMany (list => list).Concat (semantic).Distinct ();
			var best = Ranked (candidates.Select (ranking.Score).OfType<Evidence> (), allWords)
				.Take (shortlistLimit).ToArray ();
			var verified = new List<Evidence> ();
			var hits = new Dictionary<SearchMembership, (SearchHit Hit, DateOnly? Sent)> ();
			var alternatives = new CachedBody ();
			var verification = Stopwatch.GetTimestamp ();

			for (int i = 0; i < best.Length; i++) {
				var candidate = best[i].Candidate;
				var evidence = await ReadBodyAsync (candidate.Message, query, cancellationToken).ConfigureAwait (false);

				if (evidence is not { } current || string.IsNullOrEmpty (current.Body))
					continue;

				hits[candidate.Message] = (current.Hit, current.Sent);

				if (ContainsPassage (current.Body, candidate.Passage, cancellationToken))
					verified.Add (best[i]);
				else
					alternatives.Parts.Add ((i, current.Body));

				// Partial and vector-only matches are still in relevance order. Check the
				// remaining shortlist before choosing the earliest or latest of those.
				if (verified.Count == limit && (sort == ScoutSearchSort.Relevance || allWords != 0 && candidate.Matches == allWords))
					break;
			}

			// Search sees every MIME alternative and image description. Only the reader's
			// visible text can supply a replacement passage, and it must earn its own score.
			if (alternatives.Parts.Count > 0) {
				var replacements = new Dictionary<int, Evidence> ();

				ScanPassages (alternatives.Passages (split, cancellationToken), encoder, prompt, null, cancellationToken, (position, text, similarity) => {
					ulong matches = MatchTerms (text, terms, identifiers, pairs, mode);
					var message = best[position].Candidate.Message;
					var candidate = new Candidate (message, Normalize (text), matches, similarity, DateRank (message, sort));
					var replacement = ranking.Score (candidate);

					if (replacement == null || (replacements.TryGetValue (position, out var previous) && previous.Confidence >= replacement.Confidence))
						return;

					replacements[position] = replacement;
				});

				verified.AddRange (replacements.Values);
			}

			timing.MarkScan ("verify", Stopwatch.GetElapsedTime (verification), best.Length, verified.Count);

			foreach (var replica in replicas.Values) {
				if (!replica.Snapshot.Read (0, 1, cancellationToken).IsCurrent)
					throw new MailboxPositionsChangedException ();
			}

			if (verified.Count == 0)
				return [];

			// Only evidence the reader can verify sets the bar for the other sources.
			float cutoff = verified.Max (item => item.Confidence) * RelativeCutoff;

			var results = Ranked (verified.Where (item => item.Confidence >= cutoff), allWords);

			if (sort != ScoutSearchSort.Relevance)
				results = results.OrderByDescending (item => item.Candidate.DateRank);

			return results.Take (limit).Select (item => {
				var (hit, sent) = hits[item.Candidate.Message];

				return new ScoutSource (ReplicaSearch.Retain (hit), item.Candidate.Passage, query, sent);
			}).ToArray ();
		}

		static int ScanPassages (IEnumerable<(int Position, string Text)> passages, ISemanticEncoder? encoder, SemanticPrompt? prompt,
			SemanticIndex? index, CancellationToken cancellationToken, Action<int, string, float> visit)
		{
			int encoded = 0;

			if (encoder != null && prompt != null) {
				SemanticSearch.Process (passages, index, text => {
					encoded++;
					return encoder.Encode (text);
				}, cancellationToken, (position, text, vector) => {
					if (text.Length <= PassageLength)
						visit (position, text, prompt.Score (vector, text).GetValueOrDefault ());
				});
			} else {
				foreach (var (position, text) in passages) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (!string.IsNullOrWhiteSpace (text))
						visit (position, text, 0);
				}
			}

			return encoded;
		}

		static bool Joined (ReadOnlySpan<char> text, int index, int direction)
		{
			if ((uint) index >= (uint) text.Length)
				return false;

			return char.IsLetterOrDigit (text[index]) ||
				(text[index] is '.' or '_' or '/' or '+' or '-' && (uint) (index + direction) < (uint) text.Length &&
					char.IsLetterOrDigit (text[index + direction]));
		}

		static int IndexOfIdentifier (ReadOnlySpan<char> text, ReadOnlySpan<char> term, bool allowVersionPrefix = true)
		{
			bool prefix = term[0] is 'v' or 'V';
			var number = prefix ? term[1..] : term;
			bool version = allowVersionPrefix && number.Length >= 3 && char.IsDigit (number[0]) && number.Contains ('.');

			// A leading v is conventional for dotted versions, not for arbitrary product codes.
			if (version)
				term = number;

			for (int start = 0; start < text.Length;) {
				int offset = text[start..].IndexOf (term, StringComparison.OrdinalIgnoreCase);

				if (offset < 0)
					break;

				int index = start + offset;
				int before = index - 1;

				if (version && before >= 0 && text[before] is 'v' or 'V')
					before--;

				if (!Joined (text, before, -1) && !Joined (text, index + term.Length, 1))
					return index;

				start = index + 1;
			}

			return -1;
		}

		/// <summary>
		/// Keeps the literal match or a topic term in a short excerpt of an already verified passage.
		/// </summary>
		internal static string Excerpt (ScoutSource source, string question, ScoutSearchMode mode, int limit)
		{
			var text = source.Passage;

			if (text.Length <= limit)
				return text;

			var topic = Normalize (source.Query.Natural?.Topic ?? question);
			int index = IndexOfIdentifier (text, topic, allowVersionPrefix: false);
			int length = topic.Length;

			if (index < 0 && mode == ScoutSearchMode.Hybrid) {
				foreach (var term in Keywords (topic).Terms) {
					index = SemanticPrompt.IndexOfTerm (text, term);
					if (index >= 0) {
						length = term.Length;
						break;
					}
				}
			}

			int start = Math.Clamp (index - Math.Max (0, limit - length) / 2, 0, text.Length - limit);
			int end = start + limit;

			if (char.IsLowSurrogate (text[start]))
				start++;
			if (end < text.Length && char.IsLowSurrogate (text[end]))
				end--;

			return text[start..end];
		}

		static ulong MatchTerms (string text, string[] terms, uint identifiers, (uint Words, string Text)[] pairs, ScoutSearchMode mode)
		{
			if (mode == ScoutSearchMode.Exact)
				return IndexOfIdentifier (Normalize (text), terms[0], allowVersionPrefix: false) >= 0 ? 1UL : 0;

			ulong matches = 0;

			for (int i = 0; i < terms.Length; i++) {
				if (((identifiers & (1u << i)) != 0 ? IndexOfIdentifier (text, terms[i]) : SemanticPrompt.IndexOfTerm (text, terms[i])) >= 0)
					matches |= 1u << i;
			}

			for (int i = 0; i < pairs.Length; i++) {
				var (words, pair) = pairs[i];

				if ((matches & words) == words && SemanticPrompt.IndexOfTerm (text, pair) >= 0)
					matches |= 1UL << (terms.Length + i);
			}

			return matches;
		}

		static void Keep (List<Candidate> candidates, Candidate candidate, int limit, bool byMeaning)
		{
			candidates.Add (candidate);
			if (candidates.Count < limit * 2)
				return;

			var best = candidates.OrderByDescending (item => byMeaning ? item.Semantic : BitOperations.PopCount (item.Matches))
				.ThenByDescending (item => item.DateRank)
				.ThenByDescending (item => item.Semantic).ThenByDescending (item => item.Message.Received)
				.DistinctBy (item => item.Message).DistinctBy (item => item.Passage).Take (limit).ToArray ();

			candidates.Clear ();
			candidates.AddRange (best);
		}

		sealed class Ranking
		{
			readonly float[] weights, idf;
			readonly float minimum, total;
			readonly uint identifiers;

			/// <summary>
			/// Captures mail-wide term statistics for both shortlisted and reader-visible passages.
			/// </summary>
			internal Ranking (int[] frequencies, int documents, int words, uint identifiers)
			{
				// Binary BM25 (k1 = 0): don't reward repetition, signatures or longer threads.
				idf = frequencies.Select (count => (float) Math.Log ((documents + 1d) / (count + 0.5d))).ToArray ();
				weights = frequencies.Select (count => 1 + MathF.Log ((documents + 1f) / (count + 1f))).ToArray ();

				// With no literal identifier, require coverage of the question's phrases
				// as well as its words. Never boost an unobserved pair in the denominator.
				minimum = weights.Take (identifiers == 0 ? words : weights.Length).Sum () * 0.5f;
				for (int i = words; i < weights.Length; i++) {
					if (frequencies[i] == 0)
						weights[i] = 0;
				}

				total = weights.Sum ();
				this.identifiers = identifiers;
			}

			/// <summary>
			/// Keeps confidence separate from rank: even an irrelevant result can rank first.
			/// </summary>
			internal Evidence? Score (Candidate candidate)
			{
				// A vector-only query has neither a lexical denominator nor a lexical admission threshold.
				if (weights.Length == 0)
					return candidate.Semantic >= MinimumSemantic ? new Evidence (candidate, 0, candidate.Semantic) : null;

				float matched = 0, lexical = 0;

				for (ulong bits = candidate.Matches; bits != 0; bits &= bits - 1) {
					int i = BitOperations.TrailingZeroCount (bits);

					matched += weights[i];
					lexical += idf[i];
				}

				// A weak incidental word must not give a semantic hit a second vote.
				if ((candidate.Matches & identifiers) == 0 && matched < minimum) {
					if (identifiers != 0 || candidate.Semantic < MinimumSemantic)
						return null;

					return new Evidence (candidate, 0, candidate.Semantic);
				}

				float confidence = matched / total;

				return new Evidence (candidate, lexical, identifiers == 0 ? Math.Max (confidence, candidate.Semantic) : confidence);
			}
		}

		static void AddRanks (Evidence[] candidates, Func<Evidence, float> score, Dictionary<Evidence, float> fused)
		{
			int position = 0, rank = 0;
			float previous = 0;

			// Equal scores share a rank. Arrival order must not manufacture a preference.
			foreach (var item in candidates.OrderByDescending (score)) {
				float value = score (item);

				if (value <= 0)
					break;

				position++;
				if (value != previous)
					rank = position;

				fused[item] = fused.GetValueOrDefault (item) + 1f / (FusionConstant + rank);
				previous = value;
			}
		}

		static IEnumerable<Evidence> Ranked (IEnumerable<Evidence> candidates, ulong allWords)
		{
			var items = candidates.ToArray ();
			var fused = new Dictionary<Evidence, float> ();

			AddRanks (items, item => item.Lexical, fused);
			AddRanks (items, item => item.Candidate.Semantic >= MinimumSemantic ? item.Candidate.Semantic : 0, fused);

			return items.OrderByDescending (item => allWords != 0 && item.Candidate.Matches == allWords ? item.Candidate.DateRank : null)
				.ThenByDescending (item => fused[item]).ThenByDescending (item => item.Confidence)
				.ThenByDescending (item => item.Candidate.DateRank)
				.ThenByDescending (item => item.Candidate.Message.Received)
				.DistinctBy (item => item.Candidate.Message).DistinctBy (item => item.Candidate.Passage);
		}

		static bool ContainsPassage (string body, string passage, CancellationToken cancellationToken)
		{
			return Normalize (CachedBody.WithoutQuotes (body, cancellationToken)).Contains (passage, StringComparison.Ordinal);
		}

		/// <summary>
		/// Rechecks the membership, filter, shared metadata and exact passage against the current cached original.
		/// </summary>
		/// <returns>Visible body text, or null if the evidence is no longer available.</returns>
		internal async Task<string?> ReadAsync (ScoutSource citation, CancellationToken cancellationToken)
		{
			var evidence = await ReadBodyAsync (citation.Hit.Membership, citation.Query, cancellationToken).ConfigureAwait (false);

			if (evidence is not { } current || current.Sent != citation.Sent || current.Hit.Subject != citation.Hit.Subject ||
				current.Hit.Received?.Date != citation.Hit.Received?.Date)
				return null;

			return ContainsPassage (current.Body, citation.Passage, cancellationToken) ? current.Body : null;
		}

		async Task<(SearchHit Hit, string Body, DateOnly? Sent)?> ReadBodyAsync (SearchMembership message, FolderQuery query, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			try {
				var hit = message.Resolve (archive, cancellationToken);

				if (hit == null || hit.Entry is InboxRow { Deleted: true })
					return null;

				var folder = source (hit.Folder);

				if (hit.Replica is { } binding && hit.Entry is InboxRow { ReplicaPosition: int position }) {
					if (folder is not ReplicaFolderSource replica || replica.Account != binding.Search.Owner)
						return null;

					var snapshot = binding.Search.Snapshot;

					if (query.Text.Length > 0 && !snapshot.Read (position, 1, cancellationToken).IsCurrent) {
						var current = await replica.QueryCachedAsync (query.ForAccount (hit.Folder.Account), cancellationToken).ConfigureAwait (false);

						if (current.Replica == null || current.Replica.FindPosition (snapshot, position) < 0)
							return null;
					}
				} else if (folder is ReplicaFolderSource) {
					return null;
				} else if (query.Text.Length > 0) {
					bool matches = hit.Entry switch {
						ArchiveRow local => (await folder.QueryCachedAsync (query, cancellationToken).ConfigureAwait (false)).LocalUids?.Contains (local.Uid) == true,
						InboxRow remote when folder is ImapFolderSource cached => cached.CachedArrivals (query, cancellationToken).Any (row => row.Key == remote.Key),
						_ => false
					};

					if (!matches)
						return null;
				}

				using var stream = folder.OpenContent (hit.Entry);
				var content = MessageContent.Read (stream, cancellationToken);
				DateOnly? sent = content.Headers.Date is { } date ? DateOnly.FromDateTime (date.Date) : null;

				return (hit, ScoutMail.BodyText (content), sent);
			} catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or MessageNotFoundException or
				FolderNotFoundException or KeyNotFoundException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Scout source unavailable ({0}).", ex.GetType ().Name);
				return null;
			}
		}
	}
}
