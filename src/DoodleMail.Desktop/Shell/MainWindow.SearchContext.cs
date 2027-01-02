// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		void CancelSearchContext ()
		{
			if (loadingContext == null)
				return;

			loadingContext.Cancel ();
			loadingContext = null;
			Body.SetSearchContext ("Show conversation");
		}

		void ToggleSearchContext ()
		{
			if (loadingContext != null) {
				CancelSearchContext ();
				return;
			}

			if (SearchContextSelected) {
				OnSelect ();
				return;
			}

			if (search is not { Text.Length: > 0 } state || Messages.SelectedItem is not IFolderEntry root ||
				ReaderEntry is not { } selected || FolderTree.SelectedLocation != state.Target || deliveryStop.IsCancellationRequested)
				return;

			var request = loadingContext = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);

			Body.SetSearchContext ("Cancel", "Loading conversation...");
			QueueFolderWork (async previous => {
				var token = request.Token;
				string? error = null;

				try {
					await previous;
					token.ThrowIfCancellationRequested ();

					if (search != state || FolderTree.SelectedLocation != state.Target)
						return;

					if (Messages.SelectableResult is not { } result || !ReferenceEquals (result, state.Result) ||
						(state.Combined ? !SearchHitsReady || state.IncompleteAccounts.Contains (MessageFolder.Account?.Id) :
						result.UnknownCount != 0 || (result.LocalUids == null && result.OrderedUids == null)))
						throw new InvalidOperationException ("Search results are incomplete. Finish or refresh the search first.");

					var folder = MessageFolder;
					var folders = state.Combined ? state.ContextFolders.Where (item => item.Target.Account?.Id == folder.Account?.Id).ToArray () :
						new[] { (Target: folder, Path: string.Empty) };
					var hits = Messages.ItemsSource as SearchHit[];
					(IFolderEntry[] Cards, HashSet<(Guid, long)> Matches) context;

					if (selected is SearchHit { Replica: { } binding } hit && hits != null) {
						bool hide = hideDeleted;

						context = await Task.Run (() => binding.Search.ReadContext (folders, hits, hit, hide, token), token);
					} else {
						var inventory = await ReadContextFoldersAsync (folders, token);

						context = await Task.Run (() => SearchContext (folders, inventory, result, hits, folder, selected, token), token);
					}

					token.ThrowIfCancellationRequested ();

					if (search != state || FolderTree.SelectedLocation != state.Target || !ReferenceEquals (Messages.SelectableResult, result) ||
						Messages.SelectedItem is not IFolderEntry current ||
						ConversationRow.Key (current) != ConversationRow.Key (root) || ReaderEntry is not { } displayed ||
						ConversationRow.Key (displayed) != ConversationRow.Key (selected))
						return;

					int active = Array.FindIndex (context.Cards, card => ConversationRow.Key (card) == ConversationRow.Key (displayed));

					if (active < 0)
						throw new MailboxPositionsChangedException ();

					refreshingMembers?.Cancel ();
					prefetchStop?.Cancel ();
					cardRoot = null;
					searchRoot = root;
					(cards, searchMatches) = context;
					cards[active] = displayed;
					activeCard = displayed;

					Body.SetSearchContext ("Hide conversation", $"{searchMatches.Count:N0} of {cards.Length:N0} matched");
					ShowReaderCards ();
					ScheduleAutoRead ();
				} catch (OperationCanceledException) when (token.IsCancellationRequested) {
				} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException) {
					error = $"Cannot show conversation: {ex.Message}";
				} finally {
					if (loadingContext == request) {
						loadingContext = null;

						if (searchRoot == null && search == state && Messages.SelectedItem is IFolderEntry)
							Body.SetSearchContext ("Show conversation", error);
					}

					request.Dispose ();
				}
			});
		}

		async Task<List<ConversationFolder>> ReadContextFoldersAsync ((Location Target, string Path)[] folders, CancellationToken cancellationToken)
		{
			var inventory = new List<ConversationFolder> (folders.Length);

			// The result already supplies the matches. Only threading summaries are needed here.
			foreach (var (target, _) in folders) {
				var source = await Task.Run (() => GetFolderSource (target), cancellationToken);

				if (source is LocalFolderSource local) {
					inventory.Add (await local.ReadConversationAsync ([], null, cancellationToken));
				} else {
					var remote = (ImapFolderSource) source;

					inventory.Add (await remote.CachedConversationAsync ([], null, cancellationToken) ??
						await remote.SearchConversationAsync ([], null, cancellationToken));
				}
			}

			return inventory;
		}

		static (IFolderEntry[] Cards, HashSet<(Guid, long)> Matches) SearchContext ((Location Target, string Path)[] folders,
			List<ConversationFolder> inventory, FolderResult result, SearchHit[]? hits, Location folder, IFolderEntry selected, CancellationToken cancellationToken)
		{
			var anchor = ConversationRow.Key (Membership (selected));
			var combined = hits?.Where (hit => hit.Folder.Account?.Id == folder.Account?.Id).ToDictionary (hit => hit.Identity);
			Func<int, IFolderEntry, bool> matchesResult;

			if (combined != null) {
				matchesResult = (i, row) => combined.ContainsKey ((folders[i].Target, ConversationRow.Key (row)));
			} else if (result.LocalUids != null) {
				var local = result.LocalUids.ToHashSet ();

				matchesResult = (_, row) => row is ArchiveRow archived && local.Contains (archived.Uid);
			} else if (result.OrderedUids != null) {
				var remote = result.OrderedUids.Select (uid => (uid.Validity, uid.Id)).ToHashSet ();

				matchesResult = (_, row) => row is InboxRow inbox && remote.Contains ((inbox.Uid.Validity, inbox.Uid.Id));
			} else {
				throw new InvalidOperationException ("Search results are incomplete. Refresh the search first.");
			}

			var members = ConversationFolder.Context (inventory, Array.FindIndex (folders, item => item.Target == folder),
				row => ConversationRow.Key (row) == anchor, matchesResult, cancellationToken);
			var cards = new IFolderEntry[members.Length];
			var matches = new HashSet<(Guid, long)> ();

			for (int i = 0; i < members.Length; i++) {
				var (index, row, matched) = members[i];
				var (target, path) = folders[index];
				var key = ConversationRow.Key (row);

				if (combined != null)
					cards[i] = matched ? combined[(target, key)] : new SearchHit (target, path, row, null);
				else
					cards[i] = row;

				if (matched)
					matches.Add (ConversationRow.Key (cards[i]));
			}

			return (cards, matches);
		}
	}
}
