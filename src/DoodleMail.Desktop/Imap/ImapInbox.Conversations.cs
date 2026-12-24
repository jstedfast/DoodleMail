// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;

namespace DoodleMail.Desktop {
	internal static partial class ImapInbox
	{
		/// <summary>
		/// Reads a complete folder for account-wide threading without borrowing the IMAP client.
		/// </summary>
		/// <returns>Null if any membership, threading header or condition needs server confirmation.</returns>
		internal static ConversationFolder? CachedConversation (MailAccount account, string name, FolderQuery[] conditions,
			bool hideDeleted, ImapAttachmentMatches? attachments, CancellationToken token)
		{
			var directory = DirectoryFor (account);

			if (!File.Exists (Path.Combine (directory, "account.db")) || conditions.Any (query => !query.CanSearchCache))
				return null;

			using var lease = Open (account, cancellationToken: token);
			var cache = lease.Account;
			var folder = Find (cache, name);
			long revision = cache.Revision;

			if (folder == null || folder.UidValidity == 0)
				return null;

			var inventory = cache.GetCachedServerUids (folder.Key, folder.UidValidity, token);

			if (!MailboxPositions.HasCompleteInventory (directory, folder.Key, folder.UidValidity, inventory))
				return null;

			var criteria = conditions.Select (query => query.Criteria (hideDeleted));
			var hits = ImapSearchCriteria.CachedConditions (cache, folder.Key, inventory.Count, criteria, token);

			if (hits == null)
				return null;

			var rows = new List<InboxRow> (inventory.Count);
			int examined = 0;

			while (examined < inventory.Count) {
				token.ThrowIfCancellationRequested ();

				var page = cache.GetSummaries (folder.Key, examined, MetadataBatchSize, SortOrder.Ascending);

				if (page.Count == 0)
					return null;

				foreach (var summary in page) {
					if (summary.Envelope == null || summary.References == null || !summary.UniqueId.IsValid || (hideDeleted && summary.Flags == null))
						return null;

					if (!hideDeleted || (summary.Flags & MessageFlags.Deleted) == 0)
						rows.Add (Row (account, summary, attachments));
				}

				examined += page.Count;
			}

			if (examined != inventory.Count || cache.Revision != revision)
				return null;

			return ConversationFolder.Create (account.Id, rows, row => row.Key, hits, token);
		}

		/// <summary>
		/// Searches a selected mailbox for unexpanded conversation evidence and captures its visible rows.
		/// </summary>
		/// <remarks>
		/// The caller serializes access to the authenticated client. All searches and summary pages
		/// must belong to the same mailbox generation; no sequence positions escape this method.
		/// </remarks>
		internal static async Task<ConversationFolder> SearchConversationAsync (MailAccount account, ImapClient client, string name,
			FolderQuery[] conditions, bool hideDeleted, ImapAttachmentMatches? attachments, Func<Task> serviceRead, CancellationToken token)
		{
			var hits = new List<HashSet<uint>> ();
			var unknown = new List<HashSet<uint>> ();
			IMailFolder folder;
			Guid key;

			using (var lease = Open (account, baseOnly: true, cancellationToken: token)) {
				var cache = lease.Account;
				var cached = Find (cache, name) ?? throw new InvalidOperationException ($"Unknown cached folder: {name}");

				key = cached.Key;
				folder = await cache.OpenReadOnlyFolderAsync (client, key, token).ConfigureAwait (false);
			}

			var current = ObserveSnapshot (client, folder);
			uint validity = folder.UidValidity;
			var visible = hideDeleted ? SearchQuery.NotDeleted : SearchQuery.All;
			var ids = await folder.SearchAsync (visible, token).ConfigureAwait (false);
			var inventory = ids.Select (uid => new UniqueId (validity, uid.Id)).OrderBy (uid => uid.Id).ToArray ();
			var rows = new List<InboxRow> (inventory.Length);

			CheckValidity (folder, validity);

			if (!current () || (!hideDeleted && inventory.Length != folder.Count))
				throw new MailboxPositionsChangedException ();

			foreach (var query in conditions) {
				var filter = query.Criteria (hideDeleted, client.Capabilities);
				var pending = new HashSet<uint> ();
				var members = await SearchConditionAsync (account, client, folder, key, validity, inventory, current,
					query, filter, hideDeleted, serviceRead, token, attachments, uid => pending.Add (uid.Id)).ConfigureAwait (false);

				hits.Add (members.Select (uid => uid.Id).ToHashSet ());
				unknown.Add (pending);
			}

			foreach (var batch in inventory.Chunk (OfflineImapAccount.SummaryFetchBatchSize)) {
				await serviceRead ().ConfigureAwait (false);

				if (!current ())
					throw new MailboxPositionsChangedException ();

				using var lease = Open (account, baseOnly: true, cancellationToken: token);
				var snapshot = lease.Account.CreateQuerySnapshot (key, validity, batch);
				var page = await snapshot.GetPageAsync (lease.Account, client, 0, batch.Length, token).ConfigureAwait (false);

				if (!current () || page.Rows.Count != batch.Length)
					throw new MailboxPositionsChangedException ();

				foreach (var row in page.Rows) {
					if (row.Summary.Envelope == null || row.Summary.References == null)
						throw new ImapProtocolException ("The server omitted threading headers needed for conversation search.");

					rows.Add (Row (account, row.Summary, attachments));
				}
			}

			return ConversationFolder.Create (account.Id, rows, row => row.Uid.Id, hits, token, unknown);
		}
	}
}
