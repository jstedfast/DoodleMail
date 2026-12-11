// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Desktop {
	/// <summary>
	/// Compares consecutive Inbox samples per account during a desktop notification session.
	/// </summary>
	internal sealed class InboxArrivalTracker
	{
		readonly Dictionary<Guid, (uint Validity, uint Next)> imap = new Dictionary<Guid, (uint, uint)> ();
		readonly Dictionary<Guid, HashSet<string>> pop = new Dictionary<Guid, HashSet<string>> ();

		/// <summary>
		/// Reports an advance in UIDNEXT within the same mailbox generation, never the first observation.
		/// </summary>
		internal bool ObserveImap (Guid account, uint validity, uint next)
		{
			bool arrived = imap.TryGetValue (account, out var previous) && previous.Validity == validity && next > previous.Next;
			imap[account] = (validity, next);
			return arrived;
		}

		/// <summary>
		/// Reports new maildrop IDs after the first sample, ignoring deletions and reordering.
		/// </summary>
		internal bool ObservePop (Guid account, IEnumerable<string> ids)
		{
			var current = new HashSet<string> (ids, StringComparer.Ordinal);
			bool arrived = pop.TryGetValue (account, out var previous) && !current.IsSubsetOf (previous);
			pop[account] = current;
			return arrived;
		}
	}
}
