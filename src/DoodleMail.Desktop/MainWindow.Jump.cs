// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;
using MailKit.Search;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly ConditionalWeakTable<FolderResult, Dictionary<DateTimeOffset, int>> knownJumps = new ConditionalWeakTable<FolderResult, Dictionary<DateTimeOffset, int>> ();
		CancellationTokenSource? jumping;

		void JumpToDate (DateTime day)
		{
			if (search is not { } state || Messages.SelectableResult is not { } result || archive == null)
				return;

			jumping?.Cancel ();

			var jumpPositions = knownJumps.GetOrCreateValue (result);

			var request = jumping = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var stop = request.Token;

			// No representable receipt is later than the last day the picker accepts.
			var before = day.Date == DateTime.MaxValue.Date ? DateTimeOffset.MaxValue : new DateTimeOffset (day.Date.AddDays (1));
			var store = archive;
			var timing = ActionTiming.Start ("folder.jump");

			Status.Text = $"Finding the latest message on or before {day:d}...";

			QueueFolderWork (async previous => {
				using var context = timing.Activate ();

				try {
					stop.ThrowIfCancellationRequested ();

					if (search != state || !ReferenceEquals (Messages.SelectableResult, result))
						return;

					int index;

					if (jumpPositions.TryGetValue (before, out index)) {
						timing.Mark ("known-position");
					} else if (result.LocalUids is { } local) {
						long mailbox = GetLocalFolder (state.Target).Id;
						index = await Task.Run (() => store.FindReceivedPosition (mailbox, local, before, stop), stop);
					} else if (await FindCachedDateAsync (result, state.Query, before, stop) is int cached) {
						index = cached;
						timing.Mark ("cached-position");
					} else {
						await previous;

						stop.ThrowIfCancellationRequested ();

						timing.Mark ("queue-acquired");

						var client = await SearchClientAsync (state.Target, stop);
						var folder = await client.GetFolderAsync (state.Target.Folder, stop);

						if (!folder.IsOpen)
							await folder.OpenAsync (FolderAccess.ReadOnly, stop);

						timing.Mark ("folder-open");
						index = await Task.Run (() => FindImapDateAsync (state.Target.Account!, folder, result, before, state.Query.Descending,
							() => Dispatcher.UIThread.InvokeAsync (() => ServicePendingReadAsync (state.Target)), stop), stop);
					}

					if (stop.IsCancellationRequested || search != state || !ReferenceEquals (Messages.SelectableResult, result))
						return;

					jumpPositions[before] = index;

					if (index >= 0 && Messages.IsThreaded) {
						var page = result.ReadCachedRangeAsync == null ? null : await result.ReadCachedRangeAsync (index, 1, stop);

						if (page == null || !page.ContainsKey (index)) {
							await previous;

							stop.ThrowIfCancellationRequested ();

							page = await result.ReadRangeAsync (index, 1, stop);
						}

						if (stop.IsCancellationRequested || search != state || !ReferenceEquals (Messages.SelectableResult, result))
							return;

						if (!page.TryGetValue (index, out var hit))
							throw new MailboxPositionsChangedException ();

						if (hit is InboxRow remote && Messages.ItemsSource is ObservableCollection<InboxRow> rows)
							AddThreadJump (state, rows, remote);
						else if (hit is ArchiveRow localRow && Messages.ItemsSource is ObservableCollection<ArchiveRow> localRows)
							AddThreadJump (state, localRows, localRow);

						Messages.JumpToConversation (hit);
					} else if (index >= 0) {
						Messages.JumpToPosition (index);
					}

					Status.Text = index < 0 ? $"No message in this view on or before {day:d}." : FolderListStatus (state);
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
					timing.Mark ("canceled");
				} catch (Exception ex) when (IsConnectionError (ex)) {
					if (!stop.IsCancellationRequested && search == state)
						Status.Text = $"Couldn't jump to {day:d}: {ex.Message}";
				} finally {
					if (jumping == request) {
						jumping = null;

						if (search == state && Messages.ItemsSource is VirtualMessageList current && ReferenceEquals (Messages.SelectableResult, result))
							QueueExtras (state, current.ResidentRows);
					}

					request.Dispose ();
					timing.Dispose ();

					// Even a cache hit must not release the shared queue while its predecessor is using IMAP.
					await previous;
				}
			});

			// Queue the jump first so any retried page goes behind it.
			loadingExtras?.Cancel ();

			if (Messages.ItemsSource is VirtualMessageList list)
				list.YieldViewport ();
		}

		static async Task<int?> FindCachedDateAsync (FolderResult result, FolderQuery query, DateTimeOffset before, CancellationToken cancellationToken)
		{
			if (result.ReadCachedRangeAsync is not { } read)
				return null;

			if (result.Count <= 128) {
				var rows = await read (0, result.Count, cancellationToken);
				var latest = DateTimeOffset.MinValue;
				int best = -1;

				for (int i = 0; i < result.Count; i++) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (!rows.TryGetValue (i, out var row) || row is not InboxRow { Received: { } date })
						return null;

					if (date < before && (best < 0 || date > latest)) {
						best = i;
						latest = date;
					}
				}

				return best;
			}

			// Binary search is valid only for an actual Received sort, not IMAP sequence or UID order.
			if (query.Field != MailSortField.Date || result.OrderedUids == null)
				return null;

			int low = 0, high = result.Count;

			while (low < high) {
				cancellationToken.ThrowIfCancellationRequested ();

				int mid = low + (high - low) / 2;
				var rows = await read (mid, 1, cancellationToken);

				if (!rows.TryGetValue (mid, out var row) || row is not InboxRow { Received: { } date })
					return null;

				if (query.Descending ? date >= before : date < before)
					low = mid + 1;
				else
					high = mid;
			}

			int index = query.Descending ? low : low - 1;

			return index < result.Count ? index : -1;
		}

		static void AddThreadJump<T> (FolderSearch state, ObservableCollection<T> rows, T hit) where T : class, IFolderEntry
		{
			var key = ConversationRow.Key (hit);

			if (!rows.Any (row => ConversationRow.Key (row) == key)) {
				rows.Add (hit);
				state.AheadOfPage.Add (key);
			}
		}

		static void AppendThreadPage<T> (FolderSearch state, ObservableCollection<T> rows, IEnumerable<T> page) where T : class, IFolderEntry
		{
			int at = rows.Count;

			while (at > 0 && state.AheadOfPage.Contains (ConversationRow.Key (rows[at - 1])))
				at--;

			foreach (var row in page) {
				var key = ConversationRow.Key (row);

				if (state.AheadOfPage.Remove (key)) {
					for (int i = at; i < rows.Count; i++) {
						if (ConversationRow.Key (rows[i]) == key) {
							rows.RemoveAt (i);
							break;
						}
					}
				}

				rows.Insert (at++, row);
			}
		}

		static async Task<int> FindImapDateAsync (MailAccount account, IMailFolder folder, FolderResult result, DateTimeOffset before, bool descending,
			Func<Task> serviceRead, CancellationToken cancellationToken)
		{
			var ids = result.OrderedUids;
			var generation = ids != null ? ids[0].Validity : result.MailboxOrder?.Next.Validity ?? result.ArrivalIds!.Read (0, 1, false)[0].Validity;
			var positions = ids == null ? null : new Dictionary<UniqueId, int> (ids.Count);
			var epoch = MailboxPositions.Epoch.Observe (folder);
			long revision = epoch.MembershipRevision;
			var cache = new ImapInbox.JumpCache (account, folder.FullName, generation, result, descending);

			if (folder.UidValidity != generation || (ids == null && folder.Count != result.Count))
				throw new MailboxPositionsChangedException ();

			if (ids != null) {
				for (int i = 0; i < ids.Count; i++) {
					cancellationToken.ThrowIfCancellationRequested ();
					positions!.Add (ids[i], i);
				}
			}

			// IMAP date searches ignore time and zone. Include the neighboring server days,
			// then compare actual INTERNALDATE instants. Never assume UID order is date order.
			var upper = before.UtcDateTime;
			int days = 1;

			while (upper > DateTime.MinValue) {
				var lower = upper.AddDays (-Math.Min (days, (upper.Date - DateTime.MinValue).Days));

				if (lower.Date == DateTime.MinValue)
					lower = DateTime.MinValue;

				var query = lower == DateTime.MinValue ? SearchQuery.All : SearchQuery.DeliveredAfter (lower.Date.AddDays (-1));

				if (upper.Date < DateTime.MaxValue.Date.AddDays (-1))
					query = query.And (SearchQuery.DeliveredBefore (upper.Date.AddDays (2)));

				// A small filtered result costs one metadata fetch regardless of the age of its hits.
				IEnumerable<UniqueId> candidates;

				if (ids is { Count: <= 128 }) {
					candidates = ids;
					lower = DateTime.MinValue;
				} else {
					using (ActionTiming.Measure ("imap.jump-search"))
						candidates = await folder.SearchAsync (query, cancellationToken).ConfigureAwait (false);
				}

				var best = DateTimeOffset.MinValue;
				var bestUid = UniqueId.Invalid;
				int index = -1;

				foreach (var batch in candidates.Where (uid => positions == null || positions.ContainsKey (uid)).Chunk (128)) {
					await serviceRead ().ConfigureAwait (false);

					var dated = cache.Read (batch, positions, cancellationToken);
					var missing = batch.Where (uid => !dated.ContainsKey (uid)).ToArray ();

					if (missing.Length > 0) {
						var wanted = missing.ToHashSet ();
						var summaries = await folder.FetchAsync (missing, MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate, cancellationToken).ConfigureAwait (false);

						foreach (var row in summaries) {
							if (wanted.Contains (row.UniqueId) && row.InternalDate is { } received)
								dated[row.UniqueId] = (received, positions != null ? positions[row.UniqueId] : descending ? result.Count - 1 - row.Index : row.Index);
						}
					}

					foreach (var (uid, (date, position)) in dated) {
						if (date.UtcDateTime < lower || date.UtcDateTime >= upper)
							continue;

						if (index < 0 || date > best || (date == best && position < index)) {
							best = date;
							bestUid = uid;
							index = position;
						}
					}
				}

				if (folder.UidValidity != generation || (ids == null && (epoch.MembershipRevision != revision || folder.Count != result.Count ||
					(result.MailboxOrder is { } order && folder.UidNext != order.Next))))
					throw new MailboxPositionsChangedException ();

				if (index >= 0) {
					if (ids == null) {
						var verified = await result.ReadUidsAsync! (folder, index, 1, cancellationToken).ConfigureAwait (false);

						if (verified.Length != 1 || verified[0].Validity != generation || verified[0] != bestUid)
							throw new MailboxPositionsChangedException ();
					}

					return index;
				}

				upper = lower;
				days = Math.Min (days * 4, 4000000);

				await serviceRead ().ConfigureAwait (false);
			}

			return -1;
		}
	}
}
