// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using Texts = DoodleMail.Desktop.Localization.Settings;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Shows one existing IMAP replica's file and payload sizes and offers a one-time local trim.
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

		(ImapCacheUsage Usage, long DiskBytes) ReadUsage ()
		{
			if (!IsAvailable (account, directory))
				throw new FileNotFoundException (Texts.ReplicaCacheMissing);

			store ??= new OfflineMailStore (directory, account.Id);

			var current = store.ReadImapCacheUsage (DateTimeOffset.UtcNow);
			var path = Path.Combine (directory, "replica.db");
			var disk = new FileInfo (path).Length + SidecarBytes (path + "-wal") + SidecarBytes (path + "-shm");

			return (current, disk);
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

		async Task UpdateAsync ((OfflineMailStore Store, long Budget)? trim = null)
		{
			using var action = ActionTiming.Begin ("ReplicaCacheWindow.Update");
			using var request = new CancellationTokenSource ();
			string report = string.Empty;

			operation = request;
			usage = null;
			TrimButton.IsEnabled = RefreshButton.IsEnabled = TargetSize.IsEnabled = false;
			Status.Text = trim.HasValue ? Texts.TrimmingReplicaCache : Texts.ReadingReplicaCache;

			try {
				if (trim is { } target) {
					var result = await Task.Run (() => target.Store.TrimImapContent (target.Budget, DateTimeOffset.UtcNow, request.Token), request.Token);

					ContentRemoved |= result.RemovedBytes > 0;
					report = string.Format (Texts.ReplicaCacheTrimmed, Size (result.RemovedBytes));

					if (result.UnmetBytes > 0)
						report += " " + string.Format (Texts.ReplicaCacheOverTarget, Size (result.UnmetBytes));
				}

				var current = await Task.Run (ReadUsage, request.Token);

				usage = current.Usage;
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
