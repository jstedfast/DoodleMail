// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using Texts = DoodleMail.Desktop.Localization.Settings;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Reviews pending changes and storage usage for one existing IMAP replica.
	/// </summary>
	/// <remarks>
	/// The account need not be connected or selected for synchronization. Keep the verified
	/// store across confirmation so a replacement database cannot inherit the user's consent.
	/// </remarks>
	internal partial class ReplicaCacheWindow : Window
	{
		const long MiB = 1024 * 1024;
		readonly MailAccount account;
		readonly string directory;

		IReadOnlyDictionary<Guid, string> folders = new Dictionary<Guid, string> ();
		IReadOnlyList<PendingImapEdit> edits = [];
		CancellationTokenSource? operation;
		OfflineMailStore? store;
		ImapCacheUsage? usage;

		/// <summary>
		/// Binds the dialog to the saved account and its private IMAP directory without opening SQLite on the UI thread.
		/// </summary>
		internal ReplicaCacheWindow (MailAccount account, string directory)
		{
			InitializeComponent ();

			this.account = account;
			this.directory = directory;
			AccountLabel.Text = account.Label;
			TargetSize.Maximum = long.MaxValue / MiB;
			TargetSize.ValueChanged += (_, _) => UpdateTrimButton ();
			PendingChanges.SelectionChanged += (_, _) => ShowEdit ();
			DiscardButton.Click += async (_, _) => await ConfirmDiscardAsync ();
			SyncButton.Click += async (_, _) => await ConfirmSyncAsync ();
			TrimButton.Click += async (_, _) => await ConfirmTrimAsync ();
			RefreshButton.Click += async (_, _) => await UpdateAsync ();
			CloseButton.Click += (_, _) => Close ();
			Opened += async (_, _) => await UpdateAsync ();
			Closing += (_, e) => {
				if (operation != null) {
					e.Cancel = true;
					operation.Cancel ();
				}
			};
		}

		/// <summary>
		/// Gets whether a committed trim removed content during this visit, even if a subsequent refresh failed.
		/// </summary>
		internal bool ContentRemoved { get; private set; }

		/// <summary>
		/// Gets whether a discard or sync may have changed this account's visible memberships or flags.
		/// </summary>
		internal bool EditsChanged { get; private set; }

		/// <summary>
		/// Gets or sets the host's serialized synchronization callback, absent for inactive replicas.
		/// </summary>
		internal Func<OfflineMailStore, CancellationToken, Task>? SyncChangesAsync { get; init; }

		/// <summary>
		/// Checks for a saved IMAP replica without creating a database or opening the legacy cache.
		/// </summary>
		internal static bool IsAvailable (MailAccount account, string directory)
		{
			return account.Provider != MailHost.Pop3 && File.Exists (Path.Combine (directory, "replica.db"));
		}

		static long SidecarBytes (string path)
		{
			try {
				return new FileInfo (path).Length;
			} catch (FileNotFoundException) {
				// SQLite can remove either sidecar as the last connection closes.
				return 0;
			}
		}

		(ImapCacheUsage Usage, long DiskBytes, IReadOnlyList<PendingImapEdit> Edits, Dictionary<Guid, string> Names) ReadUsage ()
		{
			if (!IsAvailable (account, directory))
				throw new FileNotFoundException (Texts.ReplicaCacheMissing);

			store ??= new OfflineMailStore (directory, account.Id);

			var current = store.ReadImapCacheUsage (DateTimeOffset.UtcNow);
			var pending = store.ReadPendingImapEdits ();
			var names = pending.Count == 0 ? new Dictionary<Guid, string> () :
				store.ReadImapHierarchy ().ToDictionary (folder => folder.Key, folder => folder.FullName);
			var path = Path.Combine (directory, "replica.db");
			var disk = new FileInfo (path).Length + SidecarBytes (path + "-wal") + SidecarBytes (path + "-shm");

			return (current, disk, pending, names);
		}

		string FolderName (Guid key)
		{
			return folders.TryGetValue (key, out var name) ? name : key.ToString ();
		}

		string DescribeEdit (PendingImapEdit edit)
		{
			var state = edit.State switch {
				ImapEditState.Conflict => Texts.ReplicaConflict,
				ImapEditState.Uncertain => Texts.ReplicaUncertain,
				_ => Texts.ReplicaQueued
			};
			var folder = FolderName (edit.FolderKey);
			var source = edit.UniqueId.IsValid ? string.Format (Texts.ReplicaEditUid, folder, edit.UniqueId.Id, edit.UniqueId.Validity) :
				string.Format (Texts.ReplicaEditUnbound, folder);
			string action;

			if (edit.Filing is { } filing) {
				action = string.Format (Texts.ReplicaEditDestination, filing.Move ? Localization.Shell.Move : Localization.Shell.Copy,
					FolderName (filing.DestinationFolderKey));
			} else if (edit.GmailFiling is { } gmail) {
				action = gmail.Action switch {
					GmailFilingAction.Archive => Localization.Common.Archive,
					GmailFilingAction.Trash => Texts.ReplicaEditTrash,
					_ => string.Format (Texts.ReplicaEditDestination, gmail.Action == GmailFilingAction.Move ? Localization.Shell.Move : Localization.Shell.Copy,
						gmail.DestinationFolderKey is Guid key ? FolderName (key) : gmail.AddLabel)
				};
			} else if (edit.RemovalStep != ImapRemovalStep.None) {
				action = edit.RemovalStep == ImapRemovalStep.Expunge ? Texts.ReplicaEditExpunge : Texts.ReplicaEditMarkDeleted;
			} else {
				action = string.Format (edit.Present ? Texts.ReplicaEditAdd : Texts.ReplicaEditRemove, edit.GmailLabel ?? "\\" + edit.Flag);
			}

			return $"{state}: {action} - {source}";
		}

		void ShowEdit ()
		{
			int index = PendingChanges.SelectedIndex;

			DiscardButton.IsEnabled = false;
			EditDetails.Text = string.Empty;

			if ((uint) index >= (uint) edits.Count)
				return;

			var edit = edits[index];
			var details = new List<string> { DescribeEdit (edit) };

			if (edit.Filing is { Delivered: true } || edit.GmailFiling?.ResultUid != null)
				details.Add (Texts.ReplicaEditVerified);

			if (edit.Filing != null && edit.RemovalStep is ImapRemovalStep.MarkDeleted or ImapRemovalStep.Expunge)
				details.Add (edit.RemovalStep == ImapRemovalStep.Expunge ? Texts.ReplicaEditExpunge : Texts.ReplicaEditMarkDeleted);

			if (!string.IsNullOrWhiteSpace (edit.Problem))
				details.Add (edit.Problem);

			details.Add (edit.State switch {
				ImapEditState.Conflict => Texts.ReplicaConflictHelp,
				ImapEditState.Uncertain => Texts.ReplicaUncertainHelp,
				_ => Texts.ReplicaQueuedHelp
			});
			EditDetails.Text = string.Join (Environment.NewLine, details);
			DiscardButton.IsEnabled = index == 0 || edit.State != ImapEditState.Queued;
		}

		async Task ConfirmDiscardAsync ()
		{
			if (operation != null || !DiscardButton.IsEnabled || store == null || PendingChanges.SelectedIndex < 0)
				return;

			var reviewed = edits[PendingChanges.SelectedIndex];
			var warning = string.Format (Texts.ConfirmDiscardReplicaEdit, account.Label, EditDetails.Text);

			if (await MessageBox.ShowAsync (this, warning, Texts.DiscardReplicaEdit, MessageBoxButton.YesNo, MessageBoxImage.Warning,
				MessageBoxResult.No) == MessageBoxResult.Yes)
				await UpdateAsync (discard: reviewed);
		}

		async Task ConfirmSyncAsync ()
		{
			if (operation != null || SyncChangesAsync == null || store == null)
				return;

			if (await MessageBox.ShowAsync (this, string.Format (Texts.ConfirmSyncReplicaEdits, account.Label), Texts.SyncReplicaEdits,
				MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
				await UpdateAsync (sync: true);
		}

		static string Size (long bytes)
		{
			return bytes switch {
				< 1024 => string.Format (Texts.ReplicaBytes, bytes),
				< MiB => string.Format (Texts.ReplicaKiB, bytes / 1024d),
				< 1024 * MiB => string.Format (Texts.ReplicaMiB, bytes / (double) MiB),
				_ => string.Format (Texts.ReplicaGiB, bytes / (1024d * MiB))
			};
		}

		long? TargetBytes ()
		{
			if (TargetSize.Value is not decimal target || target < 0 || target > long.MaxValue / MiB || target != decimal.Truncate (target))
				return null;

			return (long) target * MiB;
		}

		void UpdateTrimButton ()
		{
			TrimButton.IsEnabled = usage is { ReclaimableBytes: > 0 } && TargetBytes () < usage.StoredBytes;
		}

		async Task ConfirmTrimAsync ()
		{
			if (!TrimButton.IsEnabled || store == null || TargetBytes () is not long bytes)
				return;

			var warning = string.Format (Texts.ConfirmReplicaTrim, account.Label, bytes / MiB);

			if (await MessageBox.ShowAsync (this, warning, Texts.ReplicaCache, MessageBoxButton.YesNo, MessageBoxImage.Warning,
				MessageBoxResult.No) == MessageBoxResult.Yes)
				await UpdateAsync ((store, bytes));
		}

		async Task UpdateAsync ((OfflineMailStore Store, long Budget)? trim = null, PendingImapEdit? discard = null, bool sync = false)
		{
			using var action = ActionTiming.Begin ("ReplicaCacheWindow.Update");
			using var request = new CancellationTokenSource ();
			string report = string.Empty;

			operation = request;
			usage = null;
			ReviewPanel.IsVisible = false;
			PendingChanges.ItemsSource = null;
			PendingSummary.Text = string.Empty;
			TrimButton.IsEnabled = RefreshButton.IsEnabled = TargetSize.IsEnabled = false;
			Status.Text = sync ? Texts.SyncingReplicaEdits : trim.HasValue ? Texts.TrimmingReplicaCache : Texts.ReadingReplicaCache;

			try {
				if (sync && SyncChangesAsync != null && store != null) {
					// A failed or canceled pass may already have committed verified steps.
					EditsChanged = true;

					try {
						await SyncChangesAsync (store, request.Token);
					} catch (Exception ex) when (MainWindow.IsConnectionError (ex) || ex is MailKit.FolderNotFoundException) {
						request.Token.ThrowIfCancellationRequested ();
						report = string.Format (Localization.Shell.ReplicaSyncFailed, ex.Message);
					}
				} else if (discard != null && store != null) {
					await Task.Run (() => store.DiscardImapEdit (discard), request.Token);
					EditsChanged = true;
				} else if (trim is { } target) {
					var result = await Task.Run (() => target.Store.TrimImapContent (target.Budget, DateTimeOffset.UtcNow, request.Token), request.Token);

					ContentRemoved |= result.RemovedBytes > 0;
					report = string.Format (Texts.ReplicaCacheTrimmed, Size (result.RemovedBytes));

					if (result.UnmetBytes > 0)
						report += " " + string.Format (Texts.ReplicaCacheOverTarget, Size (result.UnmetBytes));
				}

				var current = await Task.Run (ReadUsage, request.Token);

				usage = current.Usage;
				edits = current.Edits;
				folders = current.Names;
				PendingSummary.Text = string.Format (Texts.ReplicaPendingSummary, edits.Count (edit => edit.State == ImapEditState.Queued),
					edits.Count (edit => edit.State == ImapEditState.Conflict), edits.Count (edit => edit.State == ImapEditState.Uncertain));
				ReviewPanel.IsVisible = edits.Count > 0;
				SyncButton.IsVisible = SyncChangesAsync != null && edits.Any (edit => edit.State != ImapEditState.Conflict);
				PendingChanges.ItemsSource = edits.Select (DescribeEdit).ToArray ();
				PendingChanges.SelectedIndex = edits.Count == 0 ? -1 : 0;
				DiskUsage.Text = string.Format (Texts.ReplicaDiskUsage, Size (current.DiskBytes));
				ContentUsage.Text = string.Format (Texts.ReplicaContentUsage, Size (usage.StoredBytes), Size (usage.ReclaimableBytes),
					Size (usage.PinnedBytes), Size (usage.PolicyBytes));
				Status.Text = report;
			} catch (OperationCanceledException) when (request.IsCancellationRequested) {
				// Wait for rollback or a committed result before returning to the account page.
			} catch (Exception ex) when (ex is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException or
				InvalidOperationException or NotSupportedException or FormatException) {
				DiskUsage.Text = ContentUsage.Text = string.Empty;
				Status.Text = (report.Length == 0 ? string.Empty : report + " ") + string.Format (Texts.ReplicaCacheError, ex.Message);
				return;
			} finally {
				operation = null;
				RefreshButton.IsEnabled = TargetSize.IsEnabled = true;
				UpdateTrimButton ();
			}

			if (request.IsCancellationRequested)
				Close ();
		}
	}
}
