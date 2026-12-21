// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Identifies existing messages from one list in a single folder, independent of the visible filter.
	/// </summary>
	internal static class ListCleanup
	{
		static bool Matches (HeaderList headers, ListUnsubscribe command)
		{
			return command.ListId != null
				? string.Equals (ListUnsubscribe.ReadListId (headers), command.ListId, StringComparison.OrdinalIgnoreCase)
				: command.CleanupUri != null && string.Equals (ListUnsubscribe.FromHeaders (headers)?.CleanupUri, command.CleanupUri, StringComparison.Ordinal);
		}

		static List<UniqueId> FindLocal (LocalFolder folder, ListUnsubscribe command, CancellationToken cancellationToken)
		{
			var matches = new List<UniqueId> ();
			IEnumerable<long> candidates;

			if (command.ListId != null) {
				var plan = MailSearchPlan.Parse ($"listid:\"{command.ListId}\"", SearchSyntax.Gmail);

				candidates = folder.Query (plan, MailSortField.Index, false, FolderFilter.All, cancellationToken);
			} else {
				if (!folder.IsOpen)
					folder.Open (FolderAccess.ReadOnly, cancellationToken);

				candidates = folder.Search (SearchQuery.NotDeleted, cancellationToken).Select (uid => (long) uid.Id);
			}

			foreach (long id in candidates) {
				cancellationToken.ThrowIfCancellationRequested ();

				using var stream = folder.OpenMessage (id);
				var headers = HeaderList.Load (stream, cancellationToken);

				if (Matches (headers, command))
					matches.Add (new UniqueId (folder.UidValidity, checked ((uint) id)));
			}

			return matches;
		}

		/// <summary>
		/// Captures matching local archive memberships for the deletion confirmation.
		/// </summary>
		/// <remarks>
		/// Searches the supplied folder only. Check the actual List-Id field, or, when both messages
		/// lack that field, compare the complete HTTPS unsubscribe links locally. No messages are modified.
		/// </remarks>
		/// <param name="folder">The caller-owned local folder, left open if opened for the search.</param>
		/// <param name="command">List commands parsed from the displayed message.</param>
		/// <param name="cancellationToken">Cancels the search and header reads.</param>
		/// <returns>Source UIDs qualified by the mailbox generation, never sequence numbers.</returns>
		/// <exception cref="ArgumentException">
		/// No unambiguous cleanup identity is available.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The search was canceled.
		/// </exception>
		internal static Task<List<UniqueId>> FindAsync (LocalFolder folder, ListUnsubscribe command, CancellationToken cancellationToken)
		{
			if (command.ListId != null ? MailingListId.Normalize (command.ListId) != command.ListId : command.CleanupUri == null)
				throw new ArgumentException ("This message does not identify a single mailing list.", nameof (command));

			return Task.Run (() => FindLocal (folder, command, cancellationToken), cancellationToken);
		}

		static bool HasListHeaders (OfflineImapMessageSummary summary)
		{
			return summary.FetchedHeaders.Contains ("List-Id") && summary.FetchedHeaders.Contains ("List-Unsubscribe");
		}

		static void CheckPage (OfflineImapQueryPage page, int count)
		{
			if (page.Rows.Count != count || page.Rows.Any (row => !HasListHeaders (row.Summary)))
				throw new InvalidOperationException ("Mailing list headers are incomplete. Refresh the folder and try again.");
		}

		/// <summary>
		/// Fills missing list headers for a page of the background mailbox inventory.
		/// </summary>
		/// <remarks>
		/// A checked but absent header is complete. Retain only candidate UIDs, not private unsubscribe links.
		/// The caller must finish every page of the same inventory before publishing the candidates.
		/// </remarks>
		/// <param name="cache">Borrowed cache configured to fetch both list headers without previews.</param>
		/// <param name="client">The background worker's authenticated IMAP client.</param>
		/// <param name="folder">Cached folder key.</param>
		/// <param name="ids">A nonempty page of generation-qualified UIDs.</param>
		/// <param name="cancellationToken">Cancels the refresh without discarding committed headers.</param>
		/// <returns>UIDs with at least one list header, including currently deleted messages.</returns>
		/// <exception cref="InvalidOperationException">
		/// A membership or its list header coverage could not be verified.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The background download was canceled.
		/// </exception>
		internal static async Task<UniqueId[]> CachePageAsync (OfflineImapAccount cache, ImapClient client, Guid folder, UniqueId[] ids, CancellationToken cancellationToken)
		{
			var snapshot = cache.CreateQuerySnapshot (folder, ids[0].Validity, ids);
			var page = snapshot.GetCachedPage (cache, 0, snapshot.Count, cancellationToken);

			if (page.Rows.Any (row => !HasListHeaders (row.Summary))) {
				await cache.RefreshCachedPageExtrasAsync (client, folder, ids, cancellationToken).ConfigureAwait (false);
				page = snapshot.GetCachedPage (cache, 0, snapshot.Count, cancellationToken);
			}

			CheckPage (page, snapshot.Count);

			return page.Rows.Where (row => row.Summary.Headers is { } headers &&
				(headers.Contains (HeaderId.ListId) || headers.Contains (HeaderId.ListUnsubscribe))).Select (row => row.Summary.UniqueId).ToArray ();
		}

		/// <summary>
		/// Matches list headers and current deletion flags entirely in the offline cache.
		/// </summary>
		/// <param name="cache">The caller's offline account.</param>
		/// <param name="folder">Cached folder key for the verified inventory.</param>
		/// <param name="candidates">All list-bearing UIDs from the same completed mailbox window.</param>
		/// <param name="command">List identity from the open message.</param>
		/// <param name="cancellationToken">Cancels the cache scan.</param>
		/// <returns>Undeleted matching UIDs qualified by mailbox generation.</returns>
		/// <exception cref="InvalidOperationException">
		/// The mailbox changed or the cache is incomplete.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The scan was canceled.
		/// </exception>
		internal static List<UniqueId> FindCached (OfflineImapAccount cache, Guid folder, UniqueId[] candidates, ListUnsubscribe command, CancellationToken cancellationToken)
		{
			var matches = new List<UniqueId> ();

			foreach (var batch in candidates.Chunk (256)) {
				var snapshot = cache.CreateQuerySnapshot (folder, batch[0].Validity, batch);
				var page = snapshot.GetCachedPage (cache, 0, snapshot.Count, cancellationToken);

				CheckPage (page, snapshot.Count);

				foreach (var row in page.Rows) {
					var summary = row.Summary;

					if ((summary.Flags & MessageFlags.Deleted) == 0 && summary.Headers is { } headers && Matches (headers, command))
						matches.Add (summary.UniqueId);
				}
			}

			return matches;
		}
	}
}
