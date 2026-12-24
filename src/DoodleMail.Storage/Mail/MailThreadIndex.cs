// SPDX-License-Identifier: GPL-3.0-only

using MailKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Maps the memberships of one search scope to their conversations for thread searches.
	/// </summary>
	/// <remarks>
	/// Build once before filtering the result rows. A missing parent can be the root of a real
	/// conversation, so group by the tree rather than any particular message's Message-ID.
	/// </remarks>
	/// <typeparam name="T">Membership keys unique within the scope, never MIME Message-IDs or unqualified UIDs across folders.</typeparam>
	public sealed class MailThreadIndex<T> where T : notnull
	{
		readonly Dictionary<T, int> groups;

		/// <summary>
		/// Indexes the supplied MailKit trees without retaining message summaries or MIME content.
		/// </summary>
		/// <param name="keys">Membership keys in the same order as the input summary indexes.</param>
		/// <param name="threads">Conversation roots for the entire searchable folder.</param>
		/// <param name="token">Cancels traversal before the index is returned.</param>
		public MailThreadIndex (IReadOnlyList<T> keys, IEnumerable<MessageThread> threads, CancellationToken token)
		{
			var stack = new Stack<MessageThread> ();
			int group = 0;

			groups = new Dictionary<T, int> (keys.Count);

			foreach (var root in threads) {
				stack.Push (root);

				while (stack.TryPop (out var node)) {
					token.ThrowIfCancellationRequested ();

					if (node.Message != null)
						groups.Add (keys[node.Message.Index], group);

					foreach (var child in node.Children)
						stack.Push (child);
				}

				group++;
			}

			if (groups.Count != keys.Count)
				throw new InvalidOperationException ("The conversation index does not cover the entire folder.");
		}

		/// <summary>
		/// Finds all memberships whose conversation contains a match for one inner expression.
		/// </summary>
		/// <returns>Membership keys from this snapshot only, independent of display order.</returns>
		public HashSet<T> Expand (IEnumerable<T> matches, CancellationToken token)
		{
			var selected = new HashSet<int> ();
			var result = new HashSet<T> ();

			foreach (var key in matches) {
				token.ThrowIfCancellationRequested ();
				selected.Add (groups[key]);
			}

			foreach (var (key, group) in groups) {
				token.ThrowIfCancellationRequested ();

				if (selected.Contains (group))
					result.Add (key);
			}

			return result;
		}
	}
}
