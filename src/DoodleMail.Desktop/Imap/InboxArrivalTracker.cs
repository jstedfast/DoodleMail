// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Desktop {
	/// <summary>
	/// Compares consecutive Inbox samples per account during a desktop notification session.
	/// </summary>
	/// <remarks>
	/// Baselines live only in this tracker. The first sample for each account seeds the comparison
	/// without notifying the user about mail already present at startup.
	/// </remarks>
	internal sealed class InboxArrivalTracker
	{
		readonly Dictionary<Guid, (uint Validity, uint Next)> imap = new Dictionary<Guid, (uint, uint)> ();
		readonly Dictionary<Guid, HashSet<string>> pop = new Dictionary<Guid, HashSet<string>> ();

		/// <summary>
		/// Reports an advance in UIDNEXT within the same mailbox generation, never the first observation.
		/// </summary>
		/// <param name="account">The local account ID for this Inbox.</param>
		/// <param name="validity">The sampled Inbox UIDVALIDITY. A change establishes a new baseline.</param>
		/// <param name="next">The sampled UIDNEXT, not the UID of the newest message.</param>
		/// <returns>True if UIDNEXT increased since the previous sample in this generation.</returns>
		internal bool ObserveImap (Guid account, uint validity, uint next)
		{
			bool arrived = imap.TryGetValue (account, out var previous) && previous.Validity == validity && next > previous.Next;
			imap[account] = (validity, next);
			return arrived;
		}

		/// <summary>
		/// Reports new maildrop IDs after the first sample, ignoring deletions and reordering.
		/// </summary>
		/// <param name="account">The local account ID for this maildrop.</param>
		/// <param name="ids">The complete current set of POP3 unique identifiers.</param>
		/// <returns>True if a previous sample exists and at least one current identifier was absent from it.</returns>
		internal bool ObservePop (Guid account, IEnumerable<string> ids)
		{
			var current = new HashSet<string> (ids, StringComparer.Ordinal);
			bool arrived = pop.TryGetValue (account, out var previous) && !current.IsSubsetOf (previous);
			pop[account] = current;
			return arrived;
		}
	}
}
