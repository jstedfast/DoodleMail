// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop
{
	public partial class MainWindow
	{
		static readonly string transferPath = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData),
			"DoodleMail", "transfers.db");

		sealed record TransferSource (FilingSelection Selection, HitGroup? Group, ReplicaAccount? Owner,
			ImapTransferFolder? Binding, ReplicaFolderSource? Source, LocalFolder? Local);

		bool CaptureTransfer (FolderSearch state, FilingSelection selection, HitGroup? group, List<TransferSource> transfers)
		{
			var target = selection.Source;
			var owner = ReplicaFor (target.Account);

			if (owner == null) {
				if (target.Account is { Provider: not MailHost.Pop3 } || selection.Rows.Any (row => row is not ArchiveRow) ||
					selection.Result?.Replica != null || group?.Replica != null)
					return false;

				transfers.Add (new TransferSource (selection, group, null, null, null, GetLocalFolder (target)));
				return true;
			}

			var source = group == null && !state.Combined ? state.Folder as ReplicaFolderSource : null;

			if (DownloadFolder (target)?.Transfer is not { } binding || binding.Account != owner.Account.Id ||
				selection.Rows.Any (row => row is not InboxRow { ReplicaPosition: not null, ReplicaMessageKey: not null }) ||
				(group == null ? source?.Account != owner || source.Name != target.Folder || selection.View?.Replica == null ||
					!ReferenceEquals (state.Cached, selection.View) : group.Replica?.Owner != owner))
				return false;

			transfers.Add (new TransferSource (selection, group, owner, binding, source, null));
			return true;
		}

		static async Task<(ImapReplicaPage? Page, TransferMessage[] Items)> ResolveTransferAsync (TransferSource source, CancellationToken stop)
		{
			var selection = source.Selection;

			if (source.Local is { } local) {
				var uids = selection.Uids?.ToList () ??
					await ResolveMoveUidsAsync (local, selection.Result, selection.Ranges, selection.Rows, stop);
				var explicitRows = selection.Rows.Cast<ArchiveRow> ().ToDictionary (row => row.Uid);

				if (uids.Count == 0 || uids.Distinct ().Count () != uids.Count ||
					uids.Any (uid => !uid.IsValid || uid.Validity != local.UidValidity))
					throw new MailboxPositionsChangedException ();

				return (null, uids.Select (uid => new TransferMessage (uid, explicitRows.GetValueOrDefault (uid.Id)?.EmailId)).ToArray ());
			}

			ImapReplicaPage page;
			Guid[] keys;

			if (source.Group is { Replica: { } replica } group)
				(page, keys) = replica.Resolve (group.ReplicaSelection (), stop);
			else if (source.Source != null && selection.View != null)
				(_, page, keys) = await source.Source.ReadSelectionAsync (selection.View, selection.Ranges, selection.Rows.Cast<InboxRow> ().ToArray (), stop);
			else
				throw new MailboxPositionsChangedException ();

			var displayed = selection.Rows.Cast<InboxRow> ().ToDictionary (row => row.ReplicaPosition!.Value);

			if (displayed.Count != 0 && page.Messages.Any (message => message.Position is not { } slot ||
				!displayed.TryGetValue (slot, out var row) || row.ReplicaMessageKey != message.Key))
				throw new MailboxPositionsChangedException ();

			return (page, TransferMailbox.Resolve (source.Binding!, page, keys));
		}

		// The source session may be handed off between groups. Keep the destination
		// independent and never ask the legacy cache to resolve an opted-in account.
		async Task TransferAcrossAccountsAsync (List<TransferSource> sources, ReplicaAccount? receiver, ImapTransferFolder? binding,
			LocalFolder? local, bool move, int completed, int total, Action confirmed, CancellationToken stop)
		{
			using var journal = new TransferJournal (transferPath);
			var resolved = new List<(TransferSource Source, ImapReplicaPage? Page, TransferMessage[] Items)> ();

			if (journal.Current != null)
				throw new InvalidOperationException (Localization.Shell.TransferReviewRequired);

			foreach (var source in sources) {
				var (page, items) = await ResolveTransferAsync (source, stop);

				resolved.Add ((source, page, items));
			}

			if (completed + resolved.Sum (group => group.Items.Length) != total)
				throw new MailboxPositionsChangedException ();

			using var client = receiver == null ? null : new ReplicaImapClient ();
			TransferMailbox destination;

			if (local != null) {
				destination = new TransferMailbox (local);
			} else if (client != null && receiver != null && binding != null && binding.Account == receiver.Account.Id) {
				await AccountSignIn.ConnectIndependentClientAsync (book, receiver.Account, client, stop);
				destination = await TransferMailbox.OpenAsync (client, receiver.Store, binding, null, move, stop);
			} else {
				throw new MailboxPositionsChangedException ();
			}

			foreach (var (source, page, items) in resolved) {
				TransferMailbox sender;

				if (source.Local != null) {
					sender = new TransferMailbox (source.Local);
				} else if (source.Owner is { } owner && source.Binding != null && page != null) {
					var session = await owner.ClientAsync (stop);

					sender = await TransferMailbox.OpenAsync (session, owner.Store, source.Binding, page, move, stop);
				} else {
					throw new MailboxPositionsChangedException ();
				}

				foreach (var item in items) {
					await sender.TransferAsync (destination, item, move, journal, completed, total, stop);
					confirmed ();
					completed++;
				}
			}
		}

		async Task RefreshTransfersAsync (HashSet<Location> changed, HashSet<Location> refresh, CancellationToken stop)
		{
			foreach (var group in changed.GroupBy (target => ReplicaFor (target.Account))) {
				if (group.Key is not { } owner)
					continue;

				foreach (var target in group.Where (refresh.Contains)) {
					try {
						await Task.Run (() => owner.RefreshDeliveryAsync (target.Folder, stop), stop);
					} catch (Exception ex) when (!stop.IsCancellationRequested && (IsConnectionError (ex) || ex is FolderNotFoundException or ArgumentException)) {
						Status.Text = string.Format (Localization.Shell.TransferRefreshFailed, ex.Message);
					}
				}

				await RefreshReplicaFoldersAsync (owner, stop);
			}
		}

		string TransferName (TransferLocation folder)
		{
			var account = folder.Account is { } id ? notificationAccounts.FirstOrDefault (item => item.Id == id)?.Login ?? id.ToString ("N") :
				Localization.Common.LocalFolders;

			return $"{account} › {folder.Name} (UIDVALIDITY {folder.Validity})";
		}

		// Acknowledging does not resume the command which opened this warning.
		async Task<bool> ReviewInterruptedTransfersAsync ()
		{
			if (!File.Exists (transferPath))
				return false;

			try {
				using var journal = await Task.Run (() => new TransferJournal (transferPath));

				if (journal.Current is not { } receipt)
					return false;

				var detail = receipt.Finished ? string.Format (Localization.Shell.TransferReviewPrefix, receipt.Delivered) :
					receipt.Removing ? string.Format (Localization.Shell.TransferReviewRemoval, receipt.Delivered) :
					receipt.Delivered.HasValue ? string.Format (Localization.Shell.TransferReviewReceipt, receipt.Delivered) :
					Localization.Shell.TransferReviewAppend;
				var prompt = string.Format (Localization.Shell.TransferReview, receipt.Move ? Localization.Shell.Move : Localization.Shell.Copy,
					receipt.Completed, receipt.Total, TransferName (receipt.Source), receipt.Uid, TransferName (receipt.Destination), detail);

				if (await MessageBox.ShowAsync (this, prompt, Localization.Shell.TransferReviewTitle,
					MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
					await Task.Run (journal.Acknowledge);
			} catch (Exception ex) when (IsConnectionError (ex)) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.TransferReviewTitle, MessageBoxButton.OK, MessageBoxImage.Error);
			}

			return true;
		}
	}
}
