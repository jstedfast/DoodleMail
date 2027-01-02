// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Nodes;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Executes authorized requests against desktop-owned caches. Only an individual message read
	/// can ask the desktop to download missing content.
	/// </summary>
	internal sealed class AgentMailbox
	{
		const int BodyLimit = 256 * 1024;
		const int ExcerptLimit = 512;

		readonly Func<Location, FolderQuery, FolderQuery> resolve;
		readonly Func<Location, IFolderSource> source;
		readonly Action<SearchHit, string> open;
		readonly AgentSession session;
		readonly LocalStore archive;

		/// <summary>
		/// Gets the desktop's queued downloader for an approved IMAP occurrence. It returns
		/// true if a download was needed. Without it this mailbox can only return cached text.
		/// </summary>
		internal Func<SearchHit, CancellationToken, Task<bool>>? DownloadMessageAsync { get; init; }

		/// <summary>
		/// Checks whether the local model is installed and enabled before a search can use it.
		/// </summary>
		internal Func<bool> SemanticEnabled { get; init; } = () => SemanticModel.SearchEnabled;

		/// <summary>
		/// Borrows the archive and desktop folder adapters for this operation only.
		/// </summary>
		internal AgentMailbox (AgentSession session, LocalStore archive, Func<Location, IFolderSource> source,
			Func<Location, FolderQuery, FolderQuery> resolve, Action<SearchHit, string> open)
		{
			this.session = session;
			this.archive = archive;
			this.source = source;
			this.resolve = resolve;
			this.open = open;
		}

		static string? Clip (string? value, int limit)
		{
			return value?.Length > limit ? value[..limit] : value;
		}

		JsonObject Summary (SearchHit hit)
		{
			return new JsonObject {
				["messageId"] = session.Remember (ReplicaSearch.Retain (hit)),
				["accountId"] = hit.Folder.Account?.Id.ToString ("N") ?? "local",
				["folder"] = Clip (hit.Path, 1024),
				["subject"] = Clip (hit.Subject, 1024),
				["from"] = Clip (hit.Sender, 1024),
				["to"] = Clip (hit.Entry is InboxRow remote ? remote.Headers.To : ((ArchiveRow) hit.Entry).To, 2048),
				["received"] = hit.Received?.ToString ("O"),
				["unread"] = hit.Unread
			};
		}

		JsonObject SearchResults (AgentRequest request, IEnumerable<(SearchHit Hit, string? Excerpt)> matches, bool more)
		{
			var results = new JsonArray ();

			foreach (var (hit, excerpt) in matches) {
				var item = Summary (hit);

				if (request.Excerpts)
					item["excerpt"] = Clip (excerpt ?? hit.Preview, ExcerptLimit);

				results.Add ((JsonNode) item);
			}

			return new JsonObject { ["cachedOnly"] = true, ["limited"] = more, ["messages"] = results };
		}

		async Task<JsonObject> SearchBodiesAsync (AgentRequest request, AgentFolder[] folders, CancellationToken cancellationToken)
		{
			var scope = folders.Select (folder => (folder.Target, folder.Path)).ToArray ();
			var search = new ScoutSearch (archive, source);
			var hits = await Task.Run (async () => {
				using var encoder = request.Mode == ScoutSearchMode.Hybrid && SemanticEnabled () ?
					await SemanticModel.OpenAsync (SemanticModel.FilePath, cancellationToken) : null;

				return await search.FindAsync (request.Query!, scope, encoder, request.Mode, ScoutSearchSort.Relevance, SearchSyntax.Gmail, request.Limit + 1, cancellationToken);
			}, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			var matches = hits.Take (request.Limit).Select (hit => (hit.Hit,
				request.Excerpts ? ScoutSearch.Excerpt (hit, request.Query!, request.Mode, ExcerptLimit) : null));

			return SearchResults (request, matches, hits.Length > request.Limit);
		}

		async Task<JsonObject> SearchAsync (AgentRequest request, AgentFolder[] folders, CancellationToken cancellationToken)
		{
			if (request.Mode is ScoutSearchMode.Hybrid or ScoutSearchMode.Exact)
				return await SearchBodiesAsync (request, folders, cancellationToken);

			var replicas = folders.Where (folder => folder.Target.Account != null).DistinctBy (folder => folder.AccountId)
				.Select (folder => source (folder.Target)).OfType<ReplicaFolderSource> ().Where (folder => folder.Account != null)
				.ToDictionary (folder => folder.Account!.Account.Id);
			var gmail = replicas.Values.Where (folder => folder.Account!.Account.Provider == MailHost.Gmail)
				.Select (folder => folder.Account!.Account.Id).ToHashSet ();
			var plan = request.Mode == ScoutSearchMode.Keyword && gmail.Count > 0 ?
				MailSearchPlan.ParseGmailReplica (request.Query!, SearchSyntax.Gmail, [], mixedAccounts: true) : null;
			var query = plan is { UsesReplicaLabels: true } ?
				FolderQuery.ForGmailReplica (gmail, plan, true, request.Query!, MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail, []) :
				request.CreateSearchQuery ();

			if (query.Natural != null && !SemanticEnabled ())
				return AgentSession.Error ("Enable semantic search and install MiniLM in Doodle Mail before searching by meaning.");

			if (query.SearchesThreads || query.ReplicaPlan?.Plan.ThreadQueries.Count > 0)
				return AgentSession.Error ("Thread filters are unavailable. Use get_conversation on a result instead.");

			var topic = query.Natural?.Topic;
			using var encoder = string.IsNullOrEmpty (topic) ? null :
				await Task.Run (() => SemanticModel.OpenAsync (SemanticModel.FilePath, cancellationToken), cancellationToken);
			var prompt = encoder == null ? null : await Task.Run (() => new SemanticPrompt (topic!, encoder, cancellationToken), cancellationToken);
			var ranking = new SemanticSearch ();
			var best = new List<(SearchHit Hit, float Score, string? Excerpt)> ();
			var scope = new List<(Location Target, string Path, FolderQuery Query)> ();
			bool more = false;

			foreach (var folder in folders) {
				cancellationToken.ThrowIfCancellationRequested ();

				var target = folder.Target;
				var scoped = resolve (target, query);

				if (!scoped.CanMatch)
					continue;

				if (!scoped.CanSearchCache)
					return AgentSession.Error ("This query requires an online search.");

				if (target.Account != null && replicas.ContainsKey (target.Account.Id)) {
					scope.Add ((target, folder.Path, scoped));
					continue;
				}

				var result = await source (target).QueryCachedAsync (scoped, cancellationToken);

				if (encoder != null && prompt != null) {
					var index = SemanticIndex.ForAccount (target.Account?.Id, encoder.Profile);
					var (matches, _) = await Task.Run (() => ranking.RankAsync (prompt, result.Count, result.ReadRangeAsync,
						encoder.Encode, new Progress<int> (), cancellationToken, index.Enabled ? index : null,
						(page, stop) => ReadPassagesAsync (target.Account, encoder, page, stop)), cancellationToken);

					foreach (var match in matches)
						best.Add ((new SearchHit (target, folder.Path, match.Row, null), match.Score, match.Excerpt));
				} else {
					var rows = await result.ReadRangeAsync (0, Math.Min (result.Count, request.Limit), cancellationToken);

					foreach (var row in rows.Values.OfType<IFolderEntry> ())
						best.Add ((new SearchHit (target, folder.Path, row, null), 0, null));

					more |= result.Count > request.Limit;
				}

				more |= best.Count > request.Limit;
				best = best.OrderByDescending (item => item.Score).ThenByDescending (item => item.Hit.Received).Take (request.Limit).ToList ();
			}

			foreach (var group in scope.GroupBy (item => item.Target.Account!.Id)) {
				var replica = replicas[group.Key];
				var owner = replica.Account!;
				var search = await Task.Run (() => new ReplicaSearch (owner, group.ToArray (), replica.HideDeleted, cancellationToken), cancellationToken);

				if (encoder != null && prompt != null) {
					var index = SemanticIndex.ForAccount (owner.Account.Id, encoder.Profile);
					var (matches, _) = await Task.Run (() => search.RankAsync (ranking, prompt, encoder, new Progress<int> (),
						cancellationToken, index.Enabled ? index : null, null), cancellationToken);

					foreach (var match in matches)
						best.Add (((SearchHit) match.Row, match.Score, match.Excerpt));
				} else {
					var hits = await Task.Run (() => search.ReadFirstHits (request.Limit, cancellationToken), cancellationToken);

					foreach (var hit in hits)
						best.Add ((hit, 0, null));

					more |= search.Snapshot.Count > request.Limit;
				}

				more |= best.Count > request.Limit;
				best = best.OrderByDescending (item => item.Score).ThenByDescending (item => item.Hit.Received).Take (request.Limit).ToList ();
			}

			return SearchResults (request, best.Select (item => (item.Hit, item.Excerpt)), more);
		}

		async Task<IEnumerable<(int Position, string Text)>> ReadPassagesAsync (MailAccount? account, ISemanticEncoder encoder,
			IReadOnlyDictionary<int, object> page, CancellationToken cancellationToken)
		{
			var bodies = await CachedBody.ReadAsync (archive, account, page, cancellationToken).ConfigureAwait (false);

			return bodies.Passages (encoder.Passages, cancellationToken);
		}

		async Task<SearchHit[]> ConversationAsync (SearchHit hit, AgentFolder[] folders, CancellationToken cancellationToken)
		{
			var query = FolderQuery.Parse (string.Empty, MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail, false);

			if (hit.Replica is { } binding && hit.Entry is InboxRow { ReplicaPosition: int position }) {
				var replica = ReplicaSource (hit, binding.Search.Owner);
				var scope = folders.Where (folder => folder.Target.Account == hit.Folder.Account)
					.Select (folder => (folder.Target, folder.Path, query)).ToArray ();

				return await Task.Run (() => {
					var search = new ReplicaSearch (binding.Search.Owner, scope, replica.HideDeleted, cancellationToken);
					var selected = new Dictionary<Guid, SearchHit> { [binding.Message] = hit };

					return search.ReadConversation (binding.Search.Snapshot, position, selected, cancellationToken);
				}, cancellationToken);
			}

			var inventory = new List<ConversationFolder> ();
			int anchor = Array.FindIndex (folders, folder => folder.Target == hit.Folder);

			foreach (var folder in folders) {
				var result = await source (folder.Target).QueryCachedAsync (query, cancellationToken);
				var rows = new List<IFolderEntry> (result.Count);

				for (int start = 0; start < result.Count; start += 200) {
					var page = await result.ReadRangeAsync (start, Math.Min (200, result.Count - start), cancellationToken);

					rows.AddRange (page.Values.OfType<IFolderEntry> ());
				}

				inventory.Add (new ConversationFolder (folder.Target.Account?.Id, rows, []));
			}

			var members = await Task.Run (() => ConversationFolder.Context (inventory, anchor,
				entry => ConversationRow.Key (entry) == ConversationRow.Key (hit.Entry), (_, _) => true, cancellationToken), cancellationToken);

			return members.Select (member => new SearchHit (folders[member.Folder].Target, folders[member.Folder].Path, member.Entry, null)).ToArray ();
		}

		ReplicaFolderSource ReplicaSource (SearchHit hit, ReplicaAccount owner)
		{
			if (source (hit.Folder) is not ReplicaFolderSource replica || replica.Account != owner)
				throw new MailboxPositionsChangedException ();

			return replica;
		}

		Task<CachedBody> ReadBodyAsync (SearchHit member, CancellationToken cancellationToken)
		{
			if (member.Replica is { } binding) {
				var replica = ReplicaSource (member, binding.Search.Owner);

				return Task.Run (() => replica.ReadCachedBody ((InboxRow) member.Entry, cancellationToken), cancellationToken);
			}

			var page = new Dictionary<int, object> { [0] = member.Entry };

			return Task.Run (() => CachedBody.ReadAsync (archive, member.Folder.Account, page, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Reads only authorized folders. Handles are revalidated against live cache membership before reading text.
		/// </summary>
		/// <remarks>
		/// A single-message read releases its cache lease before waiting for IMAP, then reads the
		/// downloaded original through the same attachment filter. A completed download remains cached.
		/// </remarks>
		internal async Task<JsonObject> ExecuteAsync (AgentRequest request, AgentFolder[] folders, SearchHit? selected, CancellationToken cancellationToken)
		{
			if (request.Tool == "search_messages")
				return await SearchAsync (request, folders, cancellationToken);

			if (selected == null || !folders.Any (folder => folder.Target == selected.Folder) ||
				await Task.Run (() => selected.Refresh (archive, cancellationToken), cancellationToken) is not { } hit)
				return AgentSession.Error ("Message no longer available. Search again.");

			SearchHit[] hits = request.Tool == "get_conversation" ? await ConversationAsync (hit, folders, cancellationToken) : [hit];
			var results = new JsonArray ();
			bool cachedOnly = true;
			int remaining = BodyLimit;

			foreach (var member in hits.Take (20)) {
				var body = await ReadBodyAsync (member, cancellationToken);

				if (request.Tool == "get_message" && body.MissingImapText && member.Entry is InboxRow && DownloadMessageAsync != null) {
					cancellationToken.ThrowIfCancellationRequested ();

					try {
						cachedOnly = !await DownloadMessageAsync (member, cancellationToken);
					} catch (Exception ex) when (!cancellationToken.IsCancellationRequested && (MainWindow.IsConnectionError (ex) ||
						ex is MailKit.FolderNotFoundException or MailKit.MessageNotFoundException)) {
						System.Diagnostics.Trace.TraceWarning ("Agent message download failed ({0}).", ex.GetType ().Name);
						return AgentSession.Error ("Could not download this message. Check the account connection or refresh the folder in Doodle Mail. Do not retry with get_conversation.");
					}

					if (await Task.Run (() => member.Refresh (archive, cancellationToken), cancellationToken) == null)
						return AgentSession.Error ("Message no longer available. Search again.");

					body = await ReadBodyAsync (member, cancellationToken);
				}

				var text = string.Join ("\n\n", body.Parts.Select (part => part.Text).Distinct ());

				cancellationToken.ThrowIfCancellationRequested ();

				if (request.Tool == "get_message" && text.Length == 0)
					return AgentSession.Error ("No readable message text is available. Attachments are not shared. Do not retry with get_conversation.");

				if (request.Tool == "open_message") {
					if (text.Length == 0)
						return AgentSession.Error ("No readable text is cached for this message.");

					open (member, text);
					return new JsonObject { ["opened"] = true };
				}

				var item = Summary (member);

				item["text"] = text.Length == 0 ? null : Clip (text, remaining);
				item["truncated"] = text.Length > remaining;
				results.Add ((JsonNode) item);
				remaining = Math.Max (0, remaining - text.Length);
			}

			return new JsonObject { ["cachedOnly"] = cachedOnly, ["limited"] = hits.Length > results.Count, ["messages"] = results };
		}
	}
}
