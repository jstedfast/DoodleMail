// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly HashSet<CancellationTokenSource> manualMarks = new HashSet<CancellationTokenSource> ();
		readonly HashSet<Location> acknowledgedFolders = new HashSet<Location> ();
		readonly PendingReadMarks queuedMarks = new PendingReadMarks ();
		CancellationTokenSource? marking;
		int pendingFollowUps;

		static bool IsFlagged (IFolderEntry row)
		{
			return Membership (row) is InboxRow { Flagged: true } or ArchiveRow { Flagged: true };
		}

		void OnContextFlag (object sender, RoutedEventArgs e)
		{
			if (HasMarkableSelection)
				SetFollowUp (null, sender == FlagToggleButton ? Messages.SelectedMarkActions ().Flag : sender == ContextFlag);
		}

		void UpdateMarkContextActions ()
		{
			var (read, unread, flag, clear) = Messages.SelectedMarkActions ();

			ContextMarkRead.IsVisible = read;
			ContextMarkUnread.IsVisible = unread;
			ContextFlag.IsVisible = flag;
			ContextClearFlag.IsVisible = clear;
			ContextMarkRead.IsEnabled = ContextMarkUnread.IsEnabled = ContextFlag.IsEnabled = ContextClearFlag.IsEnabled = HasMarkableSelection;
		}

		/// <summary>
		/// Changes only the clicked membership, or the captured context-menu selection when no row is supplied.
		/// </summary>
		/// <remarks>
		/// Remote edits are journaled by membership key for replay after reconnect. Range positions
		/// belong to the captured result; never reinterpret them in a freshly selected mailbox.
		/// </remarks>
		void SetFollowUp (IFolderEntry? clicked, bool flagged)
		{
			if (FolderTree.SelectedLocation != location || archive == null)
				return;

			if (clicked is SearchHit || clicked == null && search is { Combined: true }) {
				MarkSearchHits (SelectedHits (clicked is SearchHit hit ? [hit] : null), MessageFlags.Flagged, flagged, clicked != null);
				return;
			}

			if (search is { Combined: false, Folder: ReplicaFolderSource } || clicked is InboxRow { ReplicaPosition: not null }) {
				MarkReplica (MessageFlags.Flagged, flagged, clicked == null ? null : [clicked], false);
				return;
			}

			var target = location;
			var editedView = search;
			var remote = IsRemote;
			var ranges = clicked == null ? Messages.SelectedRanges : [];
			var result = clicked != null ? null : ranges.Length != 0 ? Messages.SelectableResult : Messages.SelectedResult;
			IFolderEntry[] rows = clicked != null ? [clicked] : result == null ? Messages.CaptureSelectedMessages () : [];

			if (ranges.Length == 0)
				ranges = [(0, result?.Count ?? rows.Length)];

			var preview = clicked is InboxRow single ? [single] : remote ? Messages.CaptureDeletePreview () : Array.Empty<InboxRow> ();
			var previewRows = preview.ToDictionary (row => row.Key);
			int total = ranges.Sum (range => range.End - range.Start);

			// A fully resident selection already names exact memberships, even if it was Shift-selected.
			bool resident = remote && total > 0 && preview.Length == total;

			if (resident) {
				rows = preview;
				result = null;
				ranges = [(0, total)];
			}

			var request = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var stop = request.Token;
			var timing = ActionTiming.Start ("message.follow-up");
			bool writeEarly = resident && pendingFollowUps == 0;

			pendingFollowUps++;

			foreach (var row in preview) {
				row.PreviewFollowUp (flagged, stop);
				Messages.UpdateConversationStatus (row.Uid, flagged: row.Flagged);
			}

			timing.Mark ("preview-shown", requested: total, returned: preview.Length);

			if (clicked == null) {
				manualMarks.Add (request);
				UpdateFilingButtons ();
				marking = request;
				MarkPanel.IsVisible = true;
				MarkProgress.Text = writeEarly ? Localization.Shell.SavingFollowUpFlagsLocally : Localization.Shell.WaitingToUpdateFollowUpFlags;
				StopMark.Content = Localization.Common.Cancel;
				StopMark.IsEnabled = true;
			}

			QueueFolderWork (async previous => {
				var removed = !flagged && remote && editedView?.Target == target && editedView.Server?.WithoutFlagsAsync != null ? new HashSet<UniqueId> () : null;
				int saved = 0;

				try {
					if (!writeEarly)
						await previous.WaitAsync (stop);

					stop.ThrowIfCancellationRequested ();
					timing.Mark ("write-started");

					using var lease = remote ? await Task.Run (() => ImapInbox.OpenFlagJournal (target.Account!, stop), stop) : null;
					var cache = lease?.Account;
					var folderKey = cache != null ? await Task.Run (() => ImapInbox.FlagFolder (cache, target.Folder), stop) : Guid.Empty;
					var local = remote ? null : GetLocalFolder (target);

					foreach (var (start, length) in SelectionBatches (ranges, OfflineImapAccount.SummaryFetchBatchSize)) {
						// An early cache-only writer must not lend out another owner's connection.
						if (previous.IsCompletedSuccessfully)
							await ServicePendingReadAsync (target);

						stop.ThrowIfCancellationRequested ();

						if (cache != null) {
							var batch = result == null ? rows[start..(start + length)].Cast<InboxRow> ().ToArray () : null;
							var ids = batch != null ? batch.Select (row => row.Uid).ToArray () : await result!.ReadKnownUidsAsync! (start, length, stop);

							if (ids.Count != length || ids.Any (id => !id.IsValid || id.Validity == 0 || id.Validity != ids[0].Validity))
								throw new InvalidOperationException ("Some selected messages no longer have known UIDs.");

							var keys = await Task.Run (() => {
								var members = QueueMembershipFlags (cache, folderKey, ids, batch, flagged, MessageFlags.Flagged, stop);

								return members.Zip (ids).ToDictionary (pair => pair.First, pair => pair.Second);
							}, stop);

							removed?.UnionWith (ids);

							if (location == target) {
								foreach (var (key, id) in keys) {
									if (previewRows.TryGetValue (key, out var row))
										row.Flagged = flagged;

									Messages.UpdateConversationStatus (id, flagged: flagged, journalKey: key);
								}

								foreach (var row in Messages.CaptureLoadedInboxRows ().Where (row => keys.ContainsKey (row.Key))) {
									row.Flagged = flagged;
									Messages.UpdateConversationStatus (row.Uid, flagged: row.Flagged);
								}
							}
						} else {
							var folder = local!;
							var ids = result == null ? rows[start..(start + length)].Cast<ArchiveRow> ().Select (row => new UniqueId (folder.UidValidity, checked ((uint) row.Uid))).ToArray () :
								await result.ReadUidsAsync! (folder, start, length, stop);

							if (folder.Access != FolderAccess.ReadWrite)
								await folder.OpenAsync (FolderAccess.ReadWrite, stop);

							if (flagged)
								await folder.AddFlagsAsync (ids, MessageFlags.Flagged, true, stop);
							else
								await folder.RemoveFlagsAsync (ids, MessageFlags.Flagged, true, stop);

							if (location == target)
								Messages.SetArchiveRowsFlagged (ids, flagged);
						}

						saved += length;

						if (marking == request)
							MarkProgress.Text = string.Format (Localization.Shell.Processed, saved);
					}

					timing.Mark ("saved", returned: saved);
					FinishMark ($"{saved:N0} {(flagged ? "flagged" : "unflagged")}.", marking != request, true);
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
					timing.Mark ("canceled", returned: saved);
					FinishMark ($"Canceled. {saved:N0} processed.", marking != request, false);
				} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or FolderNotFoundException) {
					timing.Mark ("failed", returned: saved);
					FinishMark ($"Could not finish changing flags. {saved:N0} processed. {ex.Message}", marking != request, false);
				} finally {
					foreach (var row in preview) {
						row.PreviewFollowUp (null, stop);

						if (location == target)
							Messages.UpdateConversationStatus (row.Uid, flagged: row.Flagged);
					}

					EndMark (request);
					timing.Dispose ();

					try {
						if (saved > 0 && !(removed != null && editedView == search && await RemoveUnflaggedAsync (editedView!, removed)))
							RefreshMembershipFilter (target, FolderFilter.Flagged);
					} finally {
						pendingFollowUps--;

						// The journal does not use IMAP. Replay and later connection owners still wait their turn.
						await previous;
					}
				}
			});
		}

		async Task<bool> RemoveUnflaggedAsync (FolderSearch state, HashSet<UniqueId> removed)
		{
			var original = state.Server;
			var source = Messages.ItemsSource;

			if (state.Busy || original?.WithoutFlagsAsync == null || source is not (VirtualMessageList or ObservableCollection<InboxRow>))
				return false;

			FolderResult subset;

			try {
				subset = await original.WithoutFlagsAsync (removed, deliveryStop.Token);
			} catch (OperationCanceledException) when (deliveryStop.IsCancellationRequested) {
				return true;
			} catch (Exception ex) when (IsConnectionError (ex)) {
				return false;
			}

			if (search != state || state.Server != original || state.Busy || Messages.ItemsSource != source)
				return false;

			Messages.RememberFilterSelection ();
			state.Server = subset;

			if (source is VirtualMessageList list) {
				var loaded = list.ResidentRows.OfType<InboxRow> ().ToDictionary (row => row.Uid);
				var seed = new Dictionary<int, object> ();
				var ids = subset.OrderedUids!;

				for (int i = 0; i < ids.Count; i++) {
					if (loaded.TryGetValue (ids[i], out var row))
						seed.Add (i, row);
				}

				ShowVirtualResults (state, seed);
			} else {
				var rows = (ObservableCollection<InboxRow>) source;

				state.Offset -= original.OrderedUids!.Take (state.Offset).Count (removed.Contains);
				Messages.ItemsSource = new ObservableCollection<InboxRow> (rows.Where (row => !removed.Contains (row.Uid)));

				if (state.Offset < subset.Count && state.Offset < PageSize)
					QueueSearch (state, first: false);
			}

			Messages.SetSelectableResult (subset);

			if (state.Text.Length > 0) {
				state.FullResult = subset;
				state.Details = null;
				RefreshRefinements (state);
			}

			Messages.SetSearchFeedback (subset.Count == 0 ? "No matches in this folder." : null);
			Status.Text = FolderListStatus (state);
			UpdateFilingButtons ();

			return true;
		}

		void RefreshMembershipFilter (Location target, FolderFilter filter, bool automatic = false)
		{
			if (deliveryStop.IsCancellationRequested || location != target || FolderTree.SelectedLocation != target || search is not { } current)
				return;

			if (!automatic && current.Query.Filter == filter)
				StartSortedList (current.Text);
			else
				RefreshRefinementStatus (automatic);
		}

		void ShowJournalUnread (InboxRow row, bool unread)
		{
			row.SetUnread (queuedMarks.Observe (row.Key, unread));
		}

		void EndMark (CancellationTokenSource request)
		{
			ScheduleSmartFolderCounts ();

			if (marking == request)
				marking = null;

			manualMarks.Remove (request);
			UpdateFilingButtons ();
			request.Dispose ();
		}

		void ShowFolderUnread (Location target, int unread)
		{
			FolderTree.SetUnread (target, unread);
			SetFolderTotals (target, unread: unread);
		}

		/// <summary>
		/// Checks whether the selection is eligible for commands that must wait for manual flag edits.
		/// </summary>
		/// <value>True when there are markable rows and no pending manual edit.</value>
		bool CanMarkSelection {
			get {
				return manualMarks.Count == 0 && HasMarkableSelection;
			}
		}

		/// <summary>
		/// Checks whether a flag edit can capture the current selection without waiting for earlier edits.
		/// </summary>
		/// <value>True for selected rows in the active folder, or a logical selection whose result can resolve membership UIDs.</value>
		bool HasMarkableSelection {
			get {
				if (archive == null || FolderTree.SelectedLocation != location)
					return false;

				if (search is { Combined: true } combined) {
					if (Messages.SelectedResult == null && Messages.SelectedCount == 0)
						return false;

					return replicas.Count == 0 || SelectedHitFolders ().All (folder => ReplicaFor (folder.Account) is not { } owner ||
						combined.Replicas.TryGetValue (owner.Account.Id, out var replica) && replica.Owner == owner && combined.CanEditReplica (replica));
				}

				if (search is { Folder: ReplicaFolderSource } state) {
					return Messages.SelectableResult is { Replica: not null } result && ReferenceEquals (state.Cached, result) &&
						(Messages.SelectedResult != null || Messages.SelectedCount > 0);
				}

				if (Messages.SelectedResult == null && Messages.SelectedRanges.Length == 0)
					return Messages.SelectedCount > 0;

				return IsRemote ? Messages.SelectableResult?.ReadKnownUidsAsync != null : Messages.SelectableResult?.ReadUidsAsync != null;
			}
		}

		void OnStopMark (object sender, RoutedEventArgs e)
		{
			if (marking == null) {
				MarkPanel.IsVisible = false;
			} else {
				marking.Cancel ();
				StopMark.IsEnabled = false;
			}
		}

		void OnMarkSelection (object sender, RoutedEventArgs e)
		{
			if (!HasMarkableSelection)
				return;

			CancelAutoRead ();
			MarkSelection (sender == ReadToggleButton ? Messages.SelectedMarkActions ().MarkRead : sender == ContextMarkRead, automatic: false);
		}

		void ToggleRowRead (IFolderEntry row)
		{
			if (archive == null || changingFolder || movingSelection || FolderTree.SelectedLocation != location)
				return;

			if (Messages.SelectedItem is IFolderEntry selected && ConversationRow.Key (selected) == ConversationRow.Key (row))
				CancelAutoRead ();

			MarkSelection (row.Unread, automatic: false, explicitRows: [row]);
		}

		void MarkSelection (bool read, bool automatic, IFolderEntry[]? explicitRows = null)
		{
			if (explicitRows is [SearchHit, ..] || explicitRows == null && search is { Combined: true }) {
				MarkSearchHits (SelectedHits (explicitRows?.Cast<SearchHit> ().ToArray ()), MessageFlags.Seen, read, automatic || explicitRows != null, automatic);
				return;
			}

			if (search is { Combined: false, Folder: ReplicaFolderSource } || explicitRows is [InboxRow { ReplicaPosition: not null }, ..]) {
				MarkReplica (MessageFlags.Seen, read, explicitRows, automatic);
				return;
			}

			var target = location;
			var result = explicitRows == null ? Messages.SelectedResult : null;
			IFolderEntry[] items = explicitRows ?? (result == null ? Messages.CaptureSelectedMessages () : []);
			var ranges = explicitRows == null ? Messages.SelectedRanges : [];

			if (ranges.Length > 0)
				result = Messages.SelectableResult;

			bool remote = IsRemote;
			int total = ranges.Length > 0 ? Messages.SelectedCount : result?.Count ?? items.Length;

			if (ranges.Length == 0)
				ranges = [(0, total)];

			var shutdown = deliveryStop.Token;
			var request = CancellationTokenSource.CreateLinkedTokenSource (shutdown);

			if (!automatic && explicitRows == null) {
				manualMarks.Add (request);
				UpdateFilingButtons ();
				marking = request;
				MarkPanel.IsVisible = true;
				MarkProgress.Text = string.Format (Localization.Shell.WaitingToMarkSelected, total);
				StopMark.Content = Localization.Common.Cancel;
				StopMark.IsEnabled = true;
			}

			if (remote) {
				var loaded = Messages.CaptureLoadedInboxRows ();
				var current = loaded.ToDictionary (row => (row.Key, row.Uid.Validity, row.Uid.Id));
				var rows = explicitRows != null || Messages.SelectedResult == null ? items.Cast<InboxRow> ().Select (row => current.GetValueOrDefault ((row.Key, row.Uid.Validity, row.Uid.Id), row)).ToArray () : loaded;

				foreach (var row in rows) {
					queuedMarks.Preview (row.Key, request.Token, !read, row.Unread);
					row.SetUnread (!read);
					Messages.UpdateConversationStatus (row.Uid, unread: !read);
				}

				UpdateMarkMenu ();

				QueueFolderWork (previous => JournalMarkSelectionAsync (previous, target, result, ranges, rows, total, read, automatic, request));
				return;
			}

			QueueFolderWork (async previous => {
				int changed = 0;
				string outcome;
				bool background;

				try {
					await previous;

					request.Token.ThrowIfCancellationRequested ();

					var folder = GetLocalFolder (target);
					int processed = 0;

					foreach (var (start, length) in SelectionBatches (ranges, 200)) {
						request.Token.ThrowIfCancellationRequested ();

						UniqueId[] ids = result?.ReadUidsAsync is { } resolve ? await resolve (folder, start, length, request.Token) :
							Array.ConvertAll (items[start..(start + length)], item =>
								new UniqueId (folder.UidValidity, checked ((uint) ((ArchiveRow) item).Uid)));
						request.Token.ThrowIfCancellationRequested ();

						changed += await Task.Run (() => archive!.SetSelectionUnread (folder.Id, ids, !read), shutdown);

						if (FolderTree.SelectedLocation == target && location == target) {
							Messages.SetArchiveRowsUnread (ids, !read);

							if (cards.Length > 0)
								UpdateLocalCardReadState (ids.Select (id => (long) id.Id).ToHashSet (), !read);
						}

						processed += length;

						if (marking == request)
							MarkProgress.Text = string.Format (Localization.Shell.OfCheckedChanged, processed, total, changed);
					}

					outcome = "Done";
				} catch (OperationCanceledException) when (request.IsCancellationRequested) {
					outcome = "Canceled";
				} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException or ArgumentException) {
					outcome = ex.Message;
				} finally {
					background = marking != request;
					EndMark (request);
				}

				if (shutdown.IsCancellationRequested)
					return;

				FinishMark ($"{outcome}. {changed:N0} marked {(read ? "read" : "unread")}.", background, outcome == "Done");
				FolderTree.SetUnread (target, GetLocalFolder (target).UnreadCount);
				UpdateLocalCounts ();

				if (changed > 0)
					RefreshMembershipFilter (target, FolderFilter.Unread, automatic);
			});
		}

		void MarkSearchHits (HitGroup[] hits, MessageFlags flag, bool set, bool background, bool automatic = false, string? label = null)
		{
			if (hits.Length == 0)
				return;

			var state = search;
			bool provisional = state is { Combined: true, Busy: true };
			var selections = hits.Where (group => group.Replica != null).GroupBy (group => group.Replica!).ToArray ();

			if (hits.Any (group => group.Replica?.Owner != ReplicaFor (group.Folder.Account) ||
				group.Replica == null && (label != null || group.Folder.Account != null && replicas.ContainsKey (group.Folder.Account.Id) ||
					group.Hits.Any (hit => hit.Entry is InboxRow { ReplicaPosition: not null }))) ||
				label != null && selections.Length != 1 || selections.Any (group => state == null || !group.Key.Complete ||
					!state.Replicas.TryGetValue (group.Key.Owner.Account.Id, out var current) || !state.CanEditReplica (current) ||
					current != group.Key && !automatic)) {
				Status.Text = Localization.Shell.ReplicaSelectionChanged;
				return;
			}

			int total = hits.Sum (group => group.Count);
			var request = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var stop = request.Token;

			if (!background) {
				manualMarks.Add (request);
				marking = request;
				MarkPanel.IsVisible = StopMark.IsEnabled = true;
				StopMark.Content = Localization.Common.Cancel;
				MarkProgress.Text = label != null ? Localization.Shell.SavingLabelsLocally : string.Format (Localization.Shell.WaitingToUpdateMessages, total);
				UpdateFilingButtons ();
			}

			QueueFolderWork (async previous => {
				var accounts = new Dictionary<Guid, Location> ();
				var savedOwners = new List<ReplicaAccount> ();
				var failures = new List<string> ();
				int saved = 0;

				try {
					await previous;

					if (provisional && search == state && Messages.ItemsSource is SearchHit[] current) {
						var displayed = current.ToDictionary (hit => hit.Identity);

						hits = Array.ConvertAll (hits, group => group with {
							Hits = Array.ConvertAll (group.Hits, hit => displayed.GetValueOrDefault (hit.Identity, hit))
						});
					}

					foreach (var groups in selections) {
						var replica = groups.Key;

						if (ReplicaFor (replica.Owner.Account) != replica.Owner)
							throw new MailboxPositionsChangedException ();

						var edits = await Task.Run (() => {
							var (page, keys) = replica.Resolve (groups.SelectMany (group => group.ReplicaSelection ()), stop);

							return label != null ? replica.Store.QueueGmailLabelBatch (page, keys, label, set, stop) :
								replica.Store.QueueImapFlagBatch (page, keys, flag, set, stop);
						}, stop);

						savedOwners.Add (replica.Owner);
						saved += edits.Count;

						if (search == state && state != null) {
							state.IncompleteAccounts.Add (replica.Owner.Account.Id);
							UpdateFilingButtons ();
						}

						if (label == null) {
							foreach (var group in groups)
								UpdateReplicaFlags (group, state, flag, set);
						}
					}

					foreach (var group in hits.Where (group => group.Replica == null)) {
						var target = group.Folder;
						var local = target.Account == null ? GetLocalFolder (target) : null;
						using var lease = target.Account == null ? null : await Task.Run (() => ImapInbox.OpenFlagJournal (target.Account, stop), stop);

						foreach (var (start, length) in SelectionBatches ([(0, group.Count)], OfflineImapAccount.SummaryFetchBatchSize)) {
							stop.ThrowIfCancellationRequested ();

							var selected = group.Uids == null ? group.Hits[start..(start + length)] : [];
							var batch = group.Uids?[start..(start + length)] ?? Array.ConvertAll (selected, hit => hit.Entry is InboxRow row ? row.Uid :
								new UniqueId (local!.UidValidity, checked ((uint) ((ArchiveRow) hit.Entry).Uid)));

							if (local != null) {
								if (flag == MessageFlags.Seen) {
									await Task.Run (() => archive!.SetSelectionUnread (local.Id, batch, !set), stop);
								} else {
									if (local.Access != FolderAccess.ReadWrite)
										await local.OpenAsync (FolderAccess.ReadWrite, stop);

									if (set)
										await local.AddFlagsAsync (batch, flag, true, stop);
									else
										await local.RemoveFlagsAsync (batch, flag, true, stop);
								}
							} else {
								await Task.Run (() => {
									var cache = lease!.Account;
									var folder = ImapInbox.FlagFolder (cache, target.Folder);
									var rows = group.Uids == null ? Array.ConvertAll (selected, hit => (InboxRow) hit.Entry) : null;

									QueueMembershipFlags (cache, folder, batch, rows, set, flag, stop);
								}, stop);

								accounts[target.Account!.Id] = target;
							}

							if (search == state && Messages.ItemsSource is VirtualMessageList) {
								var changed = batch.Select (id => id.Id).ToHashSet ();

								selected = ResidentHits ().Where (hit => hit.Folder == target && (hit.Entry is InboxRow remote ?
									remote.Uid.Validity == batch[0].Validity && changed.Contains (remote.Uid.Id) :
									changed.Contains (checked ((uint) ((ArchiveRow) hit.Entry).Uid)))).ToArray ();
							}

							foreach (var hit in selected)
								hit.UpdateFlags (unread: flag == MessageFlags.Seen ? !set : null, flagged: flag == MessageFlags.Flagged ? set : null);

							saved += batch.Length;

							if (marking == request)
								MarkProgress.Text = string.Format (Localization.Shell.OfSaved, saved, total);
						}

						if (local != null)
							ShowFolderUnread (target, local.UnreadCount);
					}

					if (flag == MessageFlags.Seen && hits.Any (hit => hit.Folder.Account == null))
						UpdateLocalCounts ();

					foreach (var owner in savedOwners) {
						try {
							if (ReplicaFor (owner.Account) != owner)
								throw new MailboxPositionsChangedException ();

							var pending = await Task.Run (() => owner.ReplayCombinedAsync (stop), stop);

							if (pending != null)
								failures.Add ($"{owner.Account.Label}: {pending.Problem ?? Localization.Shell.ReplicaChangesQueued}");
						} catch (Exception ex) when (!stop.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
							failures.Add ($"{owner.Account.Label}: {ex.Message}");
						}
					}

					foreach (var target in accounts.Values) {
						try {
							var client = await SearchClientAsync (target, stop);
							var warning = await ReplayFlagChangesAsync (target, client, stop);

							if (warning != null)
								failures.Add (warning);
						} catch (Exception ex) when (!stop.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException)) {
							failures.Add (ex.Message);
						}
					}

					FinishMark (failures.Count == 0 ? $"{saved:N0} messages updated." : $"Some changes could not be synchronized. {failures[0]}", marking != request, failures.Count == 0);
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
					FinishMark ($"Canceled. {saved:N0} saved locally.", marking != request, false);
				} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or FolderNotFoundException) {
					FinishMark ($"{saved:N0} saved locally. Could not finish updating messages: {ex.Message}", marking != request, false);
				} finally {
					EndMark (request);

					if (saved > 0 && state?.Combined == true && search == state && !deliveryStop.IsCancellationRequested) {
						if (savedOwners.Count != 0) {
							foreach (var owner in savedOwners)
								await RefreshReplicaFoldersAsync (owner, deliveryStop.Token);

							if (search == state)
								StartSortedList (state.Text, preserveViewport: true);
						} else if (flag == MessageFlags.Flagged && !set && state.Query.Filter == FolderFilter.Flagged ||
							flag == MessageFlags.Seen && set && !automatic && state.Query.Filter == FolderFilter.Unread)
							StartSortedList (state.Text);
						else
							RefreshRefinementStatus (automatic);
					}
				}
			});
		}

		void UpdateReplicaFlags (HitGroup group, FolderSearch? state, MessageFlags flag, bool set)
		{
			var selected = group.Hits.AsEnumerable ();

			if (group.Uids != null && search == state) {
				var changed = group.Uids.Select (id => (id.Validity, id.Id)).ToHashSet ();

				selected = ResidentHits ().Where (hit => hit.Folder == group.Folder && hit.Entry is InboxRow row &&
					changed.Contains ((row.Uid.Validity, row.Uid.Id)));
			}

			foreach (var hit in selected)
				hit.UpdateFlags (unread: flag == MessageFlags.Seen ? !set : null, flagged: flag == MessageFlags.Flagged ? set : null);
		}

		static IList<Guid> QueueMembershipFlags (OfflineImapAccount cache, Guid folder, IList<UniqueId> ids, InboxRow[]? rows,
			bool set, MessageFlags flag, CancellationToken stop)
		{
			if (ids.Any (id => !id.IsValid || id.Validity == 0 || id.Validity != ids[0].Validity))
				throw new MailboxPositionsChangedException ();

			var keys = cache.SeedMessageUids (folder, ids[0].Validity, ids, stop);

			if (rows != null && !keys.SequenceEqual (rows.Select (row => row.Key)))
				throw new MailboxPositionsChangedException ();

			stop.ThrowIfCancellationRequested ();
			cache.QueueFlagDelta (keys, set ? StoreAction.Add : StoreAction.Remove, flag);

			return keys;
		}

		static IEnumerable<(int Start, int Length)> SelectionBatches ((int Start, int End)[] ranges, int limit)
		{
			foreach (var range in ranges) {
				for (int start = range.Start; start < range.End;) {
					int length = Math.Min (limit, range.End - start);

					yield return (start, length);

					start += length;
				}
			}
		}

		/// <summary>
		/// Records read-state changes for known mailbox UIDs without waiting for the server to accept them.
		/// </summary>
		/// <remarks>
		/// Journal entries use cache membership keys, not positions in the list. Cancellation leaves
		/// committed batches available for replay; only uncommitted previews need to be rolled back.
		/// </remarks>
		/// <param name="previous">Preceding folder work that must finish before this edit is journaled.</param>
		/// <param name="target">Account and mailbox captured when the edit was requested.</param>
		/// <param name="result">Snapshot used to resolve logical ranges, or null for explicitly selected rows.</param>
		/// <param name="ranges">Zero-based, half-open ranges in the captured result or explicit row array.</param>
		/// <param name="rows">Resident memberships whose unread state was previewed.</param>
		/// <param name="total">Number of selected positions, including any whose UID cannot be resolved.</param>
		/// <param name="read">True to add the Seen flag; false to remove it.</param>
		/// <param name="automatic">True for a reader-timer edit rather than a user command.</param>
		/// <param name="request">Cancellation source owned and disposed by this operation.</param>
		/// <returns>A task that completes after local processing and preview reconciliation, without waiting for server replay.</returns>
		async Task JournalMarkSelectionAsync (Task previous, Location target, FolderResult? result, (int Start, int End)[] ranges, InboxRow[] rows,
			int total, bool read, bool automatic, CancellationTokenSource request)
		{
			var stop = request.Token;
			int saved = 0, unknown = 0;
			bool savedAll = false;
			bool background;
			string outcome;

			try {
				await previous;

				using (var lease = await Task.Run (() => ImapInbox.OpenFlagJournal (target.Account!, stop), stop)) {
					var cache = lease.Account;
					var folder = await Task.Run (() => ImapInbox.FlagFolder (cache, target.Folder), stop);
					int processed = 0;

					foreach (var (start, length) in SelectionBatches (ranges, OfflineImapAccount.SummaryFetchBatchSize)) {
						await ServicePendingReadAsync (target);

						stop.ThrowIfCancellationRequested ();

						var explicitRows = result == null ? rows[start..(start + length)].Where (row => row.Uid.IsValid && row.Uid.Validity != 0).ToArray () : null;
						var ids = explicitRows != null ? explicitRows.Select (row => row.Uid).ToArray () :
							await result!.ReadKnownUidsAsync! (start, length, stop);

						if (ids.Count > 0) {
							var keys = await Task.Run (() => QueueMembershipFlags (cache, folder, ids, explicitRows, read, MessageFlags.Seen, stop), stop);

							var updated = keys.ToDictionary (key => key, key => queuedMarks.Observe (key, !read));
							saved += keys.Count;

							if (location == target && FolderTree.SelectedLocation == target) {
								int index = 0;

								// Index only the journal keys. Indexed access to a UniqueIdSet rescans its ranges.
								foreach (var uid in ids) {
									var key = keys[index++];

									Messages.UpdateConversationStatus (uid, unread: updated[key], journalKey: key);
								}

								foreach (var row in Messages.CaptureLoadedInboxRows ()) {
									if (updated.TryGetValue (row.Key, out bool unread))
										row.SetUnread (unread);
								}
							}
						}

						unknown += length - ids.Count;
						processed += length;

						if (marking == request)
							MarkProgress.Text = string.Format (Localization.Shell.SavedLocallyOfChecked, saved, processed, total);
					}
				}

				// The folder watcher replays durable edits after foreground page requests.
				outcome = saved > 0 ? "Queued for synchronization." : "No known UIDs to update.";
				savedAll = saved == total;
			} catch (OperationCanceledException) when (request.IsCancellationRequested) {
				outcome = "Canceled. Saved edits will synchronize later.";
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException or FolderNotFoundException) {
				outcome = $"Could not finish: {ex.Message}";
			} finally {
				var loaded = location == target && FolderTree.SelectedLocation == target ? Messages.CaptureLoadedInboxRows ().ToDictionary (row => row.Key) : null;

				foreach (var entry in rows) {
					if (queuedMarks.Complete (entry.Key, stop) is bool unread) {
						entry.SetUnread (unread);

						if (loaded != null)
							Messages.UpdateConversationStatus (entry.Uid, unread: unread);

						if (loaded != null && loaded.TryGetValue (entry.Key, out var row) && row.Uid.Validity == entry.Uid.Validity && row.Uid == entry.Uid)
							row.SetUnread (unread);
					}
				}

				background = marking != request;
				EndMark (request);
			}

			if (!deliveryStop.IsCancellationRequested)
				FinishMark ($"{saved:N0} saved locally. {outcome}" + (unknown != 0 ? $" Skipped {unknown:N0} without known UIDs." : ""), background, savedAll);

			if (saved > 0)
				RefreshMembershipFilter (target, FolderFilter.Unread, automatic);
		}

		/// <summary>
		/// Synchronizes locally previewed flags before a server filter or a move that can remove the source UIDs.
		/// </summary>
		/// <remarks>
		/// Call on the folder queue before resolving folders. Replay can lend the connection to the
		/// reader and return with a different authenticated client. Before a move, leave acknowledged
		/// folders for the watcher to count once the source and destination have settled.
		/// Parallel Inbox checks reserve their clients exclusively and never service shared reader work.
		/// </remarks>
		async Task<ImapClient> SynchronizeFlagChangesAsync (Location target, ImapClient client, CancellationToken cancellationToken,
			bool deferCounts = false, bool dedicated = false)
		{
			if (!await Task.Run (() => ImapInbox.HasPendingChanges (target.Account!), cancellationToken))
				return client;

			var pending = await ReplayFlagChangesAsync (target, client, cancellationToken, deferCounts, dedicated);

			if (pending != null && await Task.Run (() => ImapInbox.HasPendingChanges (target.Account!), cancellationToken))
				throw new InvalidOperationException (pending);

			return dedicated ? client : connection.For (target.Account!.Id) ?? client;
		}

		/// <summary>
		/// Sends journaled flag edits on the borrowed IMAP connection and optionally refreshes counts for confirmed batches.
		/// </summary>
		/// <returns>A status message if edits were rejected or remain pending; otherwise null.</returns>
		async Task<string?> ReplayFlagChangesAsync (Location target, ImapClient client, CancellationToken cancellationToken,
			bool deferCounts = false, bool dedicated = false)
		{
			if (!dedicated) {
				await ServicePendingReadAsync (target);
				client = connection.For (target.Account!.Id) ?? client;
			}

			cancellationToken.ThrowIfCancellationRequested ();

			using var lease = await Task.Run (() => ImapInbox.OpenFlagJournal (target.Account!, cancellationToken), cancellationToken);
			var cache = lease.Account;

			if (!cache.HasJournalEntries) {
				if (!deferCounts)
					await RefreshFolderUnreadCountsAsync (target, client, cancellationToken, dedicated);

				return null;
			}

			int? rejected = null;

			try {
				int totalRejected = 0;
				bool yielded;

				do {
					yielded = false;
					totalRejected += await Task.Run (() => cache.ReplayFlagChangesAsync (client,
						folder => Dispatcher.UIThread.InvokeAsync (() => acknowledgedFolders.Add (target with { Folder = folder.FullName })).GetTask (),
						() => yielded = !dedicated && Volatile.Read (ref pendingRead) != null, cancellationToken), cancellationToken);

					// DownloadMessageAsync needs the same cache gate that replay holds inside its callbacks.
					if (yielded) {
						await ServicePendingReadAsync (location);
						cancellationToken.ThrowIfCancellationRequested ();
						client = connection.For (target.Account!.Id) ?? client;
					}
				} while (yielded && cache.HasJournalEntries);

				rejected = totalRejected;
			} finally {
				// A foreground selection also interrupts the watcher. Lend the released connection
				// to that reader before reconciling visible flags or querying mailbox-wide counts.
				if (!dedicated && !deliveryStop.IsCancellationRequested)
					await ServicePendingReadAsync (target);

				// Successful replay confirms the state already projected by the journal. Only
				// rejected, interrupted or blocked edits may require a correction on screen.
				if ((rejected != 0 || cache.HasJournalEntries) && !deliveryStop.IsCancellationRequested && search is { Combined: true }) {
					var affected = ResidentHits ().Where (hit => hit.Folder.Account?.Id == target.Account!.Id && hit.Entry is InboxRow).ToArray ();
					var states = await Task.Run (() => affected.Select (hit => cache.GetCachedMembership (((InboxRow) hit.Entry).Key)).ToArray ());

					for (int i = 0; i < affected.Length; i++) {
						if (states[i] is { } item && item.Uid == ((InboxRow) affected[i].Entry).Uid.Id)
							affected[i].UpdateFlags (item.IsSeen == false, (item.Flags & MessageFlags.Flagged) != 0);
					}

					UpdateMarkMenu ();
				} else if ((rejected != 0 || cache.HasJournalEntries) && !deliveryStop.IsCancellationRequested && location.Account?.Id == target.Account!.Id) {
					var shown = location;
					var members = Messages.CaptureLoadedInboxRows ().Select (row => (row.Key, row.Uid))
						.Concat (Messages.JournaledConversationMembers).DistinctBy (member => member.Key).ToArray ();
					var states = await Task.Run (() => members.Select (member => cache.GetCachedMembership (member.Key)).ToArray ());

					if (location == shown) {
						var loaded = Messages.CaptureLoadedInboxRows ().ToDictionary (row => row.Key);

						for (int i = 0; i < members.Length; i++) {
							var uid = members[i].Uid;

							if (states[i] is not { } item || uid.Id != item.Uid)
								continue;

							bool unread = queuedMarks.Observe (item.Key, item.IsSeen == false);
							bool flagged = (item.Flags & MessageFlags.Flagged) == MessageFlags.Flagged;

							if (loaded.TryGetValue (item.Key, out var row) && row.Uid == uid && row.Uid.Validity == uid.Validity) {
								row.SetUnread (unread);
								row.Flagged = flagged;
								flagged = row.Flagged;
							}

							Messages.UpdateConversationStatus (uid, unread, flagged);
						}

						UpdateMarkMenu ();
					}
				}
			}

			if (!deferCounts && client.IsConnected && !cancellationToken.IsCancellationRequested)
				await RefreshFolderUnreadCountsAsync (target, client, cancellationToken, dedicated);

			if (rejected > 0 && search is { Query.Filter: FolderFilter.Flagged } filtered && filtered.Target.Account?.Id == target.Account?.Id)
				RefreshMembershipFilter (filtered.Target, FolderFilter.Flagged);

			return (rejected == 0, cache.HasJournalEntries) switch {
				(true, false) => null,
				(true, true) => "Journal still pending; synchronization is unconfirmed or blocked.",
				(false, false) => $"Mailbox is read-only; {rejected:N0} edits reverted.",
				(false, true) => $"{rejected:N0} read-only edits reverted; journal still pending."
			};
		}

		async Task RefreshFolderUnreadCountsAsync (Location target, ImapClient client, CancellationToken cancellationToken, bool dedicated = false)
		{
			foreach (var changed in acknowledgedFolders.Where (entry => entry.Account!.Id == target.Account!.Id).ToArray ()) {
				try {
					if (!dedicated) {
						await ServicePendingReadAsync (target);
						client = connection.For (target.Account!.Id) ?? client;
					}

					cancellationToken.ThrowIfCancellationRequested ();

					var folder = await client.GetFolderAsync (changed.Folder, cancellationToken);
					// Interrupting an unread SEARCH disconnects the reader, which in turn
					// schedules another count when the watcher reopens the same mailbox.
					int count = activeWatchCommand?.Token == cancellationToken
						? await ImapWatchRecovery.WithDeadlineAsync (stop => FolderActions.ReadUnreadCountAsync (folder, stop, client), cancellationToken)
						: await FolderActions.ReadUnreadCountAsync (folder, cancellationToken, client);

					book.SetFolderUnreadCount (changed.Account!.Id, changed.Folder, count);
					ShowFolderUnread (changed, count);
					acknowledgedFolders.Remove (changed);
				} catch (FolderNotFoundException) {
					acknowledgedFolders.Remove (changed);
				} catch (Exception ex) when (ex is ImapCommandException or Microsoft.Data.Sqlite.SqliteException) {
					Status.Text = string.Format (Localization.Shell.CouldNotRefreshTheUnreadCountFor, changed.Folder, ex.Message);
				}
			}
		}

		void UpdateMarkMenu ()
		{
			if (MessageMenu.IsOpen)
				UpdateMarkContextActions ();
		}

		void FinishMark (string text, bool automatic, bool success)
		{
			UpdateMarkMenu ();

			if (automatic) {
				if (!success)
					Status.Text = text;
				return;
			}

			MarkProgress.Text = text;
			StopMark.IsEnabled = true;
			StopMark.Content = Localization.Shell.Dismiss;
		}
	}
}
