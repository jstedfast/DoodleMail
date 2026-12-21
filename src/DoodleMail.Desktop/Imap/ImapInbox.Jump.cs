// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop {
	internal static partial class ImapInbox
	{
		/// <summary>
		/// Resolves server date-search candidates against the offline summaries and the displayed UID inventory.
		/// </summary>
		/// <remarks>
		/// Use one instance per jump. Mailbox-order reads reuse the captured ascending inventory across batches,
		/// but each read holds an offline cache lease only while resolving its candidates.
		/// </remarks>
		internal sealed class JumpCache
		{
			readonly MailAccount account;
			readonly string name;
			readonly uint validity;
			readonly FolderResult result;
			readonly bool descending;
			UniqueId[]? ascending;
			bool checkedInventory;

			/// <summary>
			/// Captures one jump's mailbox generation and result order without opening the cache.
			/// </summary>
			/// <remarks>
			/// The result and UIDVALIDITY must describe the same mailbox snapshot. A changed generation
			/// prevents cached dates from being associated with the new occupants of those UIDs.
			/// </remarks>
			/// <param name="account">Account owning the offline cache.</param>
			/// <param name="name">Full mailbox name.</param>
			/// <param name="validity">UID generation captured by the displayed result.</param>
			/// <param name="result">Snapshot whose positions the jump must use.</param>
			/// <param name="descending">Whether a mailbox-order view shows the last membership first.</param>
			internal JumpCache (MailAccount account, string name, uint validity, FolderResult result, bool descending)
			{
				this.account = account;
				this.name = name;
				this.validity = validity;
				this.result = result;
				this.descending = descending;
			}

			/// <summary>
			/// Returns only candidates with both a known receipt timestamp and a verified display position.
			/// </summary>
			/// <remarks>
			/// A cache index is not a mailbox sequence number. Mailbox-order views locate UIDs in their captured
			/// ascending inventory instead. Release the lease before a pending read or network command can run.
			/// </remarks>
			/// <param name="batch">Candidate UIDs in the captured mailbox generation.</param>
			/// <param name="positions">Display indexes for sorted or filtered results; null for mailbox order.</param>
			/// <param name="cancellationToken">Cancels this cache read.</param>
			/// <returns>Cached dates and display indexes, keyed by UID.</returns>
			/// <exception cref="OperationCanceledException">
			/// The cache lease request or summary page read was canceled.
			/// </exception>
			internal Dictionary<UniqueId, (DateTimeOffset, int)> Read (UniqueId[] batch, Dictionary<UniqueId, int>? positions, CancellationToken cancellationToken)
			{
				var dates = new Dictionary<UniqueId, (DateTimeOffset, int)> ();
				using var lease = Open (account, cancellationToken: cancellationToken);
				var local = Find (lease.Account, name);

				if (local == null || local.UidValidity != validity)
					return dates;

				if (positions == null && !checkedInventory) {
					if (result.ArrivalIds is { } arrivals)
						ascending = arrivals.Read (0, result.Count, false);
					else if (result.MailboxOrder is { } order)
						ascending = new MailboxPositions (DirectoryFor (account), local.Key, validity, result.Count, order.Next.Id)
							.ReadSnapshot (0, result.Count, false);

					checkedInventory = true;
				}

				if (positions == null && ascending == null)
					return dates;

				var snapshot = lease.Account.CreateQuerySnapshot (local.Key, validity, batch);

				foreach (var row in snapshot.GetCachedPage (lease.Account, 0, batch.Length, cancellationToken).Rows) {
					if (row.Summary.InternalDate is not { } received)
						continue;

					var uid = row.Summary.UniqueId;

					if (uid.Validity != validity)
						continue;

					if (positions != null) {
						if (positions.TryGetValue (uid, out int index))
							dates.Add (uid, (received, index));
					} else {
						int index = Array.BinarySearch (ascending!, uid);
						if (index >= 0)
							dates.Add (uid, (received, descending ? result.Count - 1 - index : index));
					}
				}

				return dates;
			}
		}
	}
}
