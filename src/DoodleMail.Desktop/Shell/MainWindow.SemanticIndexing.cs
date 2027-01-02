// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly Dictionary<Guid, string> semanticProgress = [];
		event Action<Guid, string?>? semanticProgressChanged;
		CancellationTokenSource? semanticStop;
		Task semanticWork = Task.CompletedTask;

		void StartSemanticIndexing ()
		{
			semanticStop?.Cancel ();
			semanticStop?.Dispose ();
			semanticStop = null;

			foreach (var id in semanticProgress.Keys)
				semanticProgressChanged?.Invoke (id, null);

			semanticProgress.Clear ();

			if (archive == null || deliveryStop.IsCancellationRequested || !SemanticModel.SearchEnabled)
				return;

			var accounts = notificationAccounts.Where (account => account.Provider != MailHost.Pop3)
				.Cast<MailAccount?> ().Prepend (null).Where (account => SemanticIndex.ForAccount (account?.Id).Enabled).ToArray ();

			if (accounts.Length == 0)
				return;

			semanticStop = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			semanticWork = IndexSemanticMailAsync (semanticWork, archive, accounts, semanticStop.Token);
		}

		void ReportSemanticProgress (Guid id, string status, CancellationToken cancellationToken)
		{
			if (cancellationToken.IsCancellationRequested)
				return;

			semanticProgress[id] = status;
			semanticProgressChanged?.Invoke (id, status);
		}

		async Task IndexSemanticMailAsync (Task previous, LocalStore store, MailAccount?[] accounts, CancellationToken cancellationToken)
		{
			await previous;

			try {
				await Task.Delay (500, cancellationToken);

				using var model = await Task.Run (() => SemanticModel.OpenAsync (SemanticModel.FilePath, cancellationToken), cancellationToken);

				await Task.WhenAll (accounts.Select (account => IndexSemanticAccountAsync (store, account, model, cancellationToken)));
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			} catch (Exception ex) when (IsMailError (ex) || SemanticModel.IsRuntimeError (ex)) {
				foreach (var account in accounts)
					ReportSemanticProgress (account?.Id ?? Guid.Empty, "Cannot load the search model: " + ex.Message, cancellationToken);
			}
		}

		async Task IndexSemanticAccountAsync (LocalStore store, MailAccount? account, ISemanticEncoder model, CancellationToken cancellationToken)
		{
			var id = account?.Id ?? Guid.Empty;
			var owner = replicaAccount?.Account.Id == id ? replicaAccount : null;
			IProgress<int> progress = new Progress<int> (count => ReportSemanticProgress (id, $"Indexing: {count:N0} messages checked", cancellationToken));
			var worker = new SemanticIndexer (SemanticIndex.ForAccount (account?.Id, model.Profile), model.Encode, model.Passages, progress.Report);

			while (!cancellationToken.IsCancellationRequested) {
				try {
					if (account == null)
						await Task.Run (() => worker.UpdateLocalAsync (store, cancellationToken), cancellationToken);
					else if (owner != null)
						await Task.Run (() => worker.UpdateReplicaAsync (owner.Store, cancellationToken), cancellationToken);
					else
						await Task.Run (() => worker.UpdateImapAsync (ImapInbox.DirectoryFor (account), id, cancellationToken), cancellationToken);

					ReportSemanticProgress (id, "Complete.", cancellationToken);
				} catch (Exception ex) when (IsMailError (ex) || SemanticModel.IsRuntimeError (ex) || owner != null && ex is InvalidOperationException) {
					ReportSemanticProgress (id, "Indexing will retry: " + ex.Message, cancellationToken);
				}

				await Task.Delay (TimeSpan.FromMinutes (1), cancellationToken);
			}
		}
	}
}
