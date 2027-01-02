// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MailKit;
using MailKit.Net.Imap;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	public sealed partial class OfflineMailStore
	{
		/// <summary>
		/// Synchronizes the selected Gmail folder first, yielding each completed mailbox key before
		/// starting the next requested inventory.
		/// </summary>
		/// <remarks>
		/// The caller supplies folders from one authenticated account and serializes access to its
		/// connection. New selections open read-only. Resume enumeration in background work after
		/// displaying the first result. The next inventory is All Mail if supplied, then Spam and
		/// Trash (which All Mail excludes), then the other requested labels. Roles come from LIST,
		/// not localized names. Omit folders outside the account's synchronization policy.
		///
		/// Each folder has its own UID namespace and checkpoint. A label observed in All Mail can
		/// be queried there, but does not supply an actionable UID in another mailbox. Stopping
		/// enumeration leaves later folders untouched. Cancellation within a folder preserves its
		/// committed pages and leaves an interrupted inventory incomplete until refreshed.
		/// </remarks>
		/// <param name="selectedFolderKey">The foreground mailbox key, included in <paramref name="folders"/>.</param>
		/// <param name="folders">The requested stable mailbox keys and their discovered IMAP folders.</param>
		/// <param name="capabilities">The authenticated connection's capabilities, including X-GM-EXT-1.</param>
		/// <param name="cancellationToken">Cancels the current inventory and prevents starting another.</param>
		/// <returns>Completed mailbox keys in synchronization order, with no active command between results.</returns>
		public async IAsyncEnumerable<Guid> SynchronizeGmailFoldersAsync (Guid selectedFolderKey,
			IReadOnlyDictionary<Guid, IMailFolder> folders, ImapCapabilities capabilities,
			[EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (folders);
			ArgumentNullException.ThrowIfNull (capabilities);

			cancellationToken.ThrowIfCancellationRequested ();

			if (GetImapIdentityModel (capabilities) != MessageIdentityModel.GmailMessage)
				throw new NotSupportedException ("Gmail synchronization requires X-GM-EXT-1.");

			if (!folders.TryGetValue (selectedFolderKey, out var selected) || selected == null)
				throw new ArgumentException ("Include the selected mailbox in the synchronization scope.", nameof (selectedFolderKey));

			var names = new HashSet<string> (StringComparer.Ordinal);
			var requests = folders.ToArray ();

			foreach (var (key, folder) in requests) {
				if (key == Guid.Empty || folder == null || !names.Add (folder.FullName))
					throw new ArgumentException ("Specify distinct Gmail folders with valid mailbox keys.", nameof (folders));

				if (!ReferenceEquals (selected.SyncRoot, folder.SyncRoot))
					throw new ArgumentException ("All Gmail folders must belong to the same IMAP connection.", nameof (folders));
			}

			foreach (var (key, folder) in requests.OrderBy (entry => entry.Key == selectedFolderKey ? 0 : GmailPriority (entry.Value))) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!folder.IsOpen)
					await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

				await SynchronizeImapFolderAsync (key, folder, capabilities, cancellationToken).ConfigureAwait (false);
				yield return key;
			}
		}

		static int GmailPriority (IMailFolder folder)
		{
			if ((folder.Attributes & FolderAttributes.All) != 0)
				return 1;

			if ((folder.Attributes & (FolderAttributes.Junk | FolderAttributes.Trash)) != 0)
				return 2;

			return 3;
		}

		static bool HasGmailMessages (SqliteConnection db)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT 1 FROM gmail LIMIT 1";
			return cmd.ExecuteScalar () != null;
		}

		// The first pass supplies the occurrence's date, flags and current Gmail state.
		// Fetch one immutable summary per unknown logical message, not per occurrence.
		static async Task<Dictionary<string, IMessageSummary>> FetchGmailSummariesAsync (SqliteConnection db, IMailFolder folder,
			ImapCapabilities capabilities, FolderVersion current, Selection selection, IMessageSummary[] page, CancellationToken cancellationToken)
		{
			var missing = new Dictionary<string, UniqueId> (StringComparer.Ordinal);
			var summaries = new Dictionary<string, IMessageSummary> (StringComparer.Ordinal);

			foreach (var row in page) {
				var remote = row.GMailMessageId!.Value.ToString ("X16", CultureInfo.InvariantCulture);

				missing.TryAdd (remote, row.UniqueId);
			}

			using (var cmd = db.CreateCommand ()) {
				cmd.CommandText = "SELECT remote FROM gmail WHERE remote IN (SELECT value FROM json_each($ids))";
				cmd.Parameters.AddWithValue ("$ids", JsonSerializer.Serialize (missing.Keys.ToArray (), StorageJson.Default.StringArray));
				using var reader = cmd.ExecuteReader ();

				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();
					missing.Remove (reader.GetString (0));
				}
			}

			if (missing.Count == 0)
				return summaries;

			var uids = missing.Values.OrderBy (uid => uid.Id).ToArray ();
			var request = SummaryRequest (MessageSummaryItems.UniqueId | MessageSummaryItems.GMailMessageId, capabilities);
			var fetched = await folder.FetchAsync (uids, request, cancellationToken).ConfigureAwait (false);

			selection.Check (current.Validity, current.Count);

			foreach (var row in fetched) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (row.GMailMessageId is not ulong id || !HasSummary (row, request) || row.UniqueId.Validity != current.Validity)
					throw new InvalidDataException ("Gmail did not return a complete summary and identity.");

				var remote = id.ToString ("X16", CultureInfo.InvariantCulture);

				if (!missing.Remove (remote, out var expected) || row.UniqueId.Id != expected.Id)
					throw new InvalidDataException ("The Gmail message identity changed during summary retrieval.");

				summaries.Add (remote, row);
			}

			if (missing.Count != 0)
				throw new InvalidDataException ("Gmail did not return all requested summaries.");

			return summaries;
		}
	}
}
