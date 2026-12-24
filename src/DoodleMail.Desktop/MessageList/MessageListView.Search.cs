// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using Avalonia.Controls;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class MessageListView
	{
		sealed record ExcerptRequest (ListBoxItem Row, object Item, MailAccount Account, Guid Key, MailSearchHighlights Highlights);

		readonly Dictionary<ListBoxItem, ExcerptRequest> pendingExcerpts = [];
		CancellationTokenSource? readingExcerpts;
		MailAccount? searchAccount;

		/// <summary>
		/// Replaces the current folder's search terms and discards any excerpts from the previous query.
		/// </summary>
		/// <remarks>
		/// Combined results supply their own account and terms. Excerpts belong to realized containers,
		/// not the underlying summaries, which can also appear in an unfiltered view.
		/// </remarks>
		internal void SetSearchHighlights (MailAccount? account, MailSearchHighlights? highlights)
		{
			CancelExcerpts ();
			searchAccount = account;
			SetValue (SearchTextBlock.HighlightsProperty, highlights);

			foreach (var row in preparedRows) {
				row.ClearValue (SearchTextBlock.ExcerptProperty);

				// Refreshes can retain current-folder rows without preparing them again.
				if (highlights != null && row.Tag is InboxRow)
					QueueExcerpt (row);
			}
		}

		void CancelExcerpts ()
		{
			pendingExcerpts.Clear ();
			readingExcerpts?.Cancel ();
			readingExcerpts = null;
		}

		void QueueExcerpt (ListBoxItem row)
		{
			if (row.Tag is not { } item || Classes.Contains ("previewOff") || row.GetValue (SearchTextBlock.ExcerptProperty) != null)
				return;

			var hit = item as SearchHit;
			var account = hit == null ? searchAccount : hit.Folder.Account;
			var highlights = hit == null ? GetValue (SearchTextBlock.HighlightsProperty) : hit.Highlights;

			if (account == null || highlights == null || (hit?.Entry ?? item) is not InboxRow remote ||
				remote.Headers.AccountId != account.Id || remote.MatchingAttachment != null || !highlights.NeedsBodyExcerpt (FormatListText (remote.Preview)))
				return;

			pendingExcerpts[row] = new ExcerptRequest (row, item, account, remote.Key, highlights);

			if (readingExcerpts == null)
				ReadExcerpts ();
		}

		async void ReadExcerpts ()
		{
			using var request = readingExcerpts = new CancellationTokenSource ();
			var token = request.Token;

			try {
				while (pendingExcerpts.Count > 0) {
					// Coalesce a layout pass and skip containers recycled during a fast scroll.
					await Task.Delay (100, token);

					token.ThrowIfCancellationRequested ();

					var batch = pendingExcerpts.Values.ToArray ();

					pendingExcerpts.Clear ();

					foreach (var group in batch.GroupBy (item => item.Account)) {
						var keys = group.Select (item => (item.Key, item.Highlights)).ToArray ();
						Dictionary<Guid, string> excerpts;

						try {
							excerpts = await Task.Run (() => ImapInbox.ReadCachedExcerptsAsync (group.Key, keys, token), token);
						} catch (Exception ex) when (MainWindow.IsConnectionError (ex)) {
							token.ThrowIfCancellationRequested ();
							Trace.TraceWarning ("Cannot read cached search excerpts: {0}", ex.GetType ().Name);
							continue;
						}

						token.ThrowIfCancellationRequested ();

						foreach (var item in group) {
							if (ReferenceEquals (item.Row.Tag, item.Item) && excerpts.TryGetValue (item.Key, out var text))
								item.Row.SetValue (SearchTextBlock.ExcerptProperty, text);
						}
					}
				}
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
				// Another search, layout or window lifetime superseded these containers.
			} finally {
				if (readingExcerpts == request)
					readingExcerpts = null;
			}
		}
	}
}
