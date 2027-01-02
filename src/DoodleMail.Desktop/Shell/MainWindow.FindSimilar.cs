// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using MailKit;
using MimeKit;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		CancellationTokenSource? findingSimilar;

		/// <summary>
		/// Identifies the example message independently of the search box and result positions.
		/// </summary>
		/// <param name="Entry">The underlying archive or IMAP row, not a cross-folder display wrapper.</param>
		/// <param name="Account">The cache owner for an IMAP row, or null for local mail.</param>
		/// <param name="Replica">The original mailbox binding for a replica example, otherwise null.</param>
		internal sealed record SimilarMessage (IFolderEntry Entry, MailAccount? Account, ReplicaFolderSource? Replica)
		{
			/// <summary>
			/// Excludes the original archive content, replica message across Gmail placements,
			/// or legacy cache membership, not other messages sharing an Internet Message-Id.
			/// </summary>
			internal bool IsSource (IFolderEntry candidate)
			{
				return (Entry, Membership (candidate)) switch {
					(ArchiveRow source, ArchiveRow row) => source.EmailId == row.EmailId,
					(InboxRow { ReplicaMessageKey: Guid message } source, InboxRow row) =>
						source.Headers.AccountId == row.Headers.AccountId && message == row.ReplicaMessageKey,
					(InboxRow source, InboxRow row) => source.Headers.AccountId == row.Headers.AccountId && source.Key == row.Key,
					_ => false
				};
			}
		}

		void OnFindByMeaning (object? sender, RoutedEventArgs e)
		{
			const string description = "Similar to selected message";

			if (!singleContextMessage || !ModePicker.IsVisible || contextMessage is not { } row ||
				search?.Target != location || FolderTree.SelectedLocation != location || findingSimilar != null)
				return;

			var entry = Membership (row);
			var folder = (row as SearchHit)?.Folder ?? location;
			var replica = ReplicaContentTarget (row)?.Source;

			if (entry is InboxRow { ReplicaPosition: not null } && replica == null) {
				Status.Text = Localization.Shell.ReplicaSelectionChanged;
				return;
			}

			var example = new SimilarMessage (entry, entry is InboxRow ? folder.Account : null, replica);

			CloseSearchSuggestions ();
			SetSearchText (description, true);
			StartSortedList (description, submittedSyntax: searchSyntax, byMeaning: true, similarTo: example);
			SearchBox.SelectAll ();
		}

		async Task<SemanticPrompt> CreateMessagePromptAsync (SimilarMessage example, SemanticSearch ranking, ISemanticEncoder encoder,
			CancellationToken cancellationToken)
		{
			var bodies = example.Replica != null ? example.Replica.ReadCachedBody ((InboxRow) example.Entry, cancellationToken) :
				await ReadCachedBodiesAsync (example.Account, new Dictionary<int, object> { [0] = example.Entry }, cancellationToken).ConfigureAwait (false);
			var index = SemanticIndex.ForAccount (example.Account?.Id, encoder.Profile);

			return ranking.ForMessage ((IMessageListItem) example.Entry, bodies, encoder, cancellationToken, index.Enabled ? index : null);
		}

		void OnFindSimilar (object? sender, RoutedEventArgs e)
		{
			if (search is not { } state || state.Target != FolderTree.SelectedLocation || findingSimilar != null)
				return;

			var ranges = Messages.SelectedRanges;
			var result = ranges.Length > 0 ? Messages.SelectableResult : Messages.SelectedResult;
			var rows = result == null ? Messages.CaptureSelectedMessages () : [];

			if (result == null && (ranges.Length != 0 || rows.Length != Messages.SelectedCount || rows.Length == 0)) {
				Status.Text = Localization.Shell.TheSelectedMessagesAreNotAvailableRefreshThe;
				return;
			}

			if (ranges.Length == 0)
				ranges = [(0, result?.Count ?? rows.Length)];

			var request = findingSimilar = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var stop = request.Token;

			Status.Text = Localization.Shell.ReadingMailingListAndSenderHeaders;

			QueueFolderWork (async previous => {
				try {
					await previous;

					var criteria = new SimilarMessageCriteria ();

					foreach (var (start, length) in SelectionBatches (ranges, 100)) {
						stop.ThrowIfCancellationRequested ();

						var batch = result == null ? rows[start..(start + length)] : await ReadSimilarRowsAsync (result, start, length, stop);

						foreach (var group in batch.GroupBy (row => (row as SearchHit)?.Folder ?? state.Target, Membership)) {
							var source = state.Combined ? GetCachedFolderSource (group.Key) : state.Folder;
							var missing = await Task.Run (() => ReadSimilarHeaders (source, group.ToArray (), criteria, stop), stop);

							if (missing.Count > 0)
								await FetchSimilarHeadersAsync (group.Key, missing, criteria, stop);
						}
					}

					if (search == state && MailWorkspace.IsVisible && !stop.IsCancellationRequested) {
						var (query, options) = criteria.ForDialog (searchSyntax);

						Status.Text = FolderListStatus (state);
						OpenSearchOptions (query, options);
					}
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				} catch (Exception ex) when (IsConnectionError (ex)) {
					if (search == state && !stop.IsCancellationRequested)
						Status.Text = string.Format (Localization.Shell.CannotFindSimilarMessages, ex.Message);
				} finally {
					findingSimilar = null;
					request.Dispose ();
				}
			});
		}

		static async Task<IFolderEntry[]> ReadSimilarRowsAsync (FolderResult result, int start, int count, CancellationToken stop)
		{
			var page = result.ReadCachedRangeAsync == null ? null : await result.ReadCachedRangeAsync (start, count, stop);

			if (page == null || page.Count != count)
				page = await result.ReadRangeAsync (start, count, stop);

			var rows = new IFolderEntry[count];

			for (int i = 0; i < count; i++) {
				if (!page.TryGetValue (start + i, out var item) || item is not IFolderEntry row)
					throw new MailboxPositionsChangedException ();

				rows[i] = row;
			}

			return rows;
		}

		static List<UniqueId> ReadSimilarHeaders (IFolderSource folder, IFolderEntry[] rows, SimilarMessageCriteria criteria, CancellationToken stop)
		{
			var missing = new List<UniqueId> ();

			foreach (var row in rows) {
				stop.ThrowIfCancellationRequested ();
				if (row is InboxRow { ListIdHeader: { } listId } cached) {
					criteria.Add (listId, cached.Headers.From);
					continue;
				}

				try {
					using var stream = folder.OpenContent (row);
					var headers = HeaderList.Load (stream, stop);

					criteria.Add (headers[HeaderId.ListId], headers[HeaderId.From]);
				} catch (FileNotFoundException) when (row is InboxRow remote) {
					missing.Add (remote.Uid);
				}
			}

			return missing;
		}

		async Task FetchSimilarHeadersAsync (Location target, List<UniqueId> missing, SimilarMessageCriteria criteria, CancellationToken stop)
		{
			var client = ReplicaFor (target.Account) is { } owner ? await owner.ClientAsync (stop) : await SearchClientAsync (target, stop);
			var folder = await client.GetFolderAsync (target.Folder, stop);

			if (!folder.IsOpen)
				await folder.OpenAsync (FolderAccess.ReadOnly, stop);

			if (missing.Any (uid => !uid.IsValid || uid.Validity == 0 || uid.Validity != folder.UidValidity))
				throw new MailboxPositionsChangedException ();

			var fetch = new FetchRequest (MessageSummaryItems.UniqueId, [HeaderId.ListId, HeaderId.From]);
			var summaries = await folder.FetchAsync (missing, fetch, stop);
			var pending = missing.ToHashSet ();

			foreach (var summary in summaries) {
				if (summary.Headers is { } headers && pending.Remove (summary.UniqueId))
					criteria.Add (headers[HeaderId.ListId], headers[HeaderId.From]);
			}

			if (pending.Count != 0 || folder.UidValidity != missing[0].Validity)
				throw new MailboxPositionsChangedException ();
		}
	}
}
