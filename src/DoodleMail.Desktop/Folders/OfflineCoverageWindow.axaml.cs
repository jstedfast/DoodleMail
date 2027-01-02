// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Texts = DoodleMail.Desktop.Localization.Folders;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Measures the unfiltered search scope on demand without opening a server connection or
	/// adding a second inventory scan to every foreground search.
	/// </summary>
	internal partial class OfflineCoverageWindow : Window
	{
		CancellationTokenSource? scan;

		/// <summary>
		/// Captures each account's selected folders before starting the cancellable local scan.
		/// </summary>
		internal OfflineCoverageWindow (string? label, SearchArea area, Location[] folders, ReplicaAccount[] owners)
		{
			InitializeComponent ();

			Scope.Text = label;
			CloseButton.Click += (_, _) => Close ();
			Closed += (_, _) => scan?.Cancel ();
			Opened += async (_, _) => {
				using var request = scan = new CancellationTokenSource ();
				var token = request.Token;
				var reports = new List<string> ();

				try {
					foreach (var owner in owners) {
						var names = folders.Where (target => target.Account == owner.Account).Select (target => target.Folder).ToArray ();
						bool unlisted = area.Scope != SearchScope.CurrentFolder && owner.PublishedFolders.FirstOrDefault ()?.HasListing != true;

						try {
							var text = await Task.Run (() => ReadCoverage (owner, names, unlisted, token), token);

							if (text != null)
								reports.Add (text);
						} catch (Exception ex) when (MainWindow.IsConnectionError (ex)) {
							token.ThrowIfCancellationRequested ();
							reports.Add (string.Format (Texts.OfflineCoverageError, owner.Account.Label, ex.Message));
						}
					}

					token.ThrowIfCancellationRequested ();

					Report.Text = reports.Count == 0 ? Texts.OfflineCoverageEmpty : string.Join (Environment.NewLine + Environment.NewLine, reports);
				} catch (OperationCanceledException) when (token.IsCancellationRequested) {
				} finally {
					scan = null;
				}
			};
		}

		/// <summary>
		/// Counts logical messages once across the selected mailboxes of one account. A missing
		/// listing is not evidence that the account contains no messages.
		/// </summary>
		internal static string? ReadCoverage (ReplicaAccount owner, string[] names, bool unlisted, CancellationToken cancellationToken)
		{
			var account = owner.Account.Label;

			if (names.Length == 0)
				return unlisted ? $"{account}: {Localization.Shell.FolderListsUnavailable}" : null;

			var keys = names.Select (name => owner.Bind (name).Key).ToArray ();
			var coverage = owner.Store.ReadImapBodyCoverage (keys, cancellationToken);
			var scope = names.Length == 1 ? $"{account} - {names[0]}" : string.Format (Texts.OfflineCoverageFolders, account, names.Length);

			return OfflineDownloadsWindow.FormatCoverage (scope, unlisted ? coverage with { IsInventoryComplete = false } : coverage);
		}
	}
}
