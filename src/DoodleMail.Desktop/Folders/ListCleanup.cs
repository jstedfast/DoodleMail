// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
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
		const string Policy = "DoodleMail.ListCleanup.v1";
		static readonly HeaderSet Fields = new HeaderSet (["List-Id", "List-Unsubscribe"]);

		/// <summary>
		/// Verifies a single list identifier or, only in its absence, the exact HTTPS cleanup URI.
		/// </summary>
		internal static bool Matches (HeaderList headers, ListUnsubscribe command)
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

		static string? IndexKey (string? listId, string? uri)
		{
			if (listId != null)
				return "id:" + listId.ToUpperInvariant ();

			// Never duplicate private unsubscribe links in the index. Recheck exact spelling on hits.
			return uri == null ? null : "uri:" + Convert.ToHexString (SHA256.HashData (Encoding.UTF8.GetBytes (uri)));
		}

		static string? Project (HeaderList headers)
		{
			return headers.Contains (HeaderId.ListId) ? IndexKey (ListUnsubscribe.ReadListId (headers), null) :
				IndexKey (null, ListUnsubscribe.FromHeaders (headers)?.CleanupUri);
		}

		/// <summary>
		/// Reads the durable number of checked UIDs and the token invalidated by a lost index entry.
		/// </summary>
		/// <returns>Coverage for this folder generation, not proof of a particular mailbox window.</returns>
		internal static (Guid Token, int Count) Coverage (OfflineImapAccount cache, Guid folder, uint validity, CancellationToken cancellationToken)
		{
			return cache.GetHeaderIndexCoverage (folder, validity, Policy, cancellationToken);
		}

		/// <summary>
		/// Fills missing list headers for a page of the background mailbox inventory.
		/// </summary>
		/// <remarks>
		/// Checked but absent headers are complete. Only missing UIDs need network work.
		/// Committed index entries survive cancellation, including nonmatches.
		/// </remarks>
		/// <param name="cache">Borrowed cache configured to fetch both list headers without previews.</param>
		/// <param name="client">The background worker's authenticated IMAP client.</param>
		/// <param name="folder">Cached folder key.</param>
		/// <param name="ids">A nonempty page of generation-qualified UIDs.</param>
		/// <param name="cancellationToken">Cancels the refresh without discarding committed headers.</param>
		/// <returns>A task that completes when all supplied UIDs are indexed.</returns>
		/// <exception cref="InvalidOperationException">
		/// A membership or its list header coverage could not be verified.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The background download was canceled.
		/// </exception>
		internal static async Task CachePageAsync (OfflineImapAccount cache, ImapClient client, Guid folder, UniqueId[] ids, CancellationToken cancellationToken)
		{
			var missing = cache.IndexCachedHeaders (folder, ids, Policy, Fields, Project, cancellationToken);

			foreach (var batch in missing.Chunk (256)) {
				await cache.RefreshCachedPageExtrasAsync (client, folder, batch, cancellationToken).ConfigureAwait (false);

				if (cache.IndexCachedHeaders (folder, batch, Policy, Fields, Project, cancellationToken).Count != 0)
					throw new InvalidOperationException ("Mailing list headers are incomplete. Refresh the folder and try again.");
			}
		}

		/// <summary>
		/// Matches list headers and current deletion flags entirely in the offline cache.
		/// </summary>
		/// <param name="cache">The caller's offline account.</param>
		/// <param name="folder">Cached folder key for the verified inventory.</param>
		/// <param name="validity">UIDVALIDITY of the verified window.</param>
		/// <param name="coverage">Loss token and total from the completed mailbox window.</param>
		/// <param name="command">List identity from the open message.</param>
		/// <param name="cancellationToken">Cancels the cache scan.</param>
		/// <returns>Undeleted matching UIDs qualified by mailbox generation.</returns>
		/// <exception cref="InvalidOperationException">
		/// The mailbox changed or the cache is incomplete.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The scan was canceled.
		/// </exception>
		internal static List<UniqueId> FindCached (OfflineImapAccount cache, Guid folder, uint validity, (Guid Token, int Count) coverage,
			ListUnsubscribe command, CancellationToken cancellationToken)
		{
			if (Coverage (cache, folder, validity, cancellationToken) != coverage)
				throw new InvalidOperationException ("Mailing list coverage changed. Refresh the folder and try again.");

			var key = IndexKey (command.ListId, command.CleanupUri) ??
				throw new ArgumentException ("This message does not identify a single mailing list.", nameof (command));
			var candidates = cache.FindIndexedHeaders (folder, validity, Policy, key, cancellationToken);
			var matches = new List<UniqueId> ();

			foreach (var batch in candidates.Chunk (256)) {
				var snapshot = cache.CreateQuerySnapshot (folder, validity, batch);
				var page = snapshot.GetCachedPage (cache, 0, snapshot.Count, cancellationToken);

				if (page.Rows.Count != snapshot.Count)
					throw new InvalidOperationException ("Mailing list headers are incomplete. Refresh the folder and try again.");

				foreach (var row in page.Rows) {
					var summary = row.Summary;

					if (!Fields.All (summary.FetchedHeaders.Contains))
						throw new InvalidOperationException ("Mailing list headers are incomplete. Refresh the folder and try again.");

					if ((summary.Flags & MessageFlags.Deleted) == 0 && summary.Headers is { } headers && Matches (headers, command))
						matches.Add (summary.UniqueId);
				}
			}

			if (Coverage (cache, folder, validity, cancellationToken) != coverage)
				throw new InvalidOperationException ("Mailing list coverage changed. Refresh the folder and try again.");

			return matches;
		}
	}
}
