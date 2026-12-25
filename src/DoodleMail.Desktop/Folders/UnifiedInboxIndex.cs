// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Desktop {
	/// <summary>
	/// Maps positions in one Unified Inbox snapshot to source mailboxes and folder-local UIDs.
	/// </summary>
	/// <remarks>
	/// Source numbers refer to the caller's captured mailbox generations, not account display
	/// names. Only the merge needs sort values; paging retains neither those values nor summaries.
	/// </remarks>
	internal sealed class UnifiedInboxIndex
	{
		const int MaxConcurrentSources = 4;
		readonly (int Source, long Uid)[] entries;

		/// <summary>
		/// Loads independent mailbox inventories with a bounded number of simultaneous cache reads or IMAP sessions.
		/// </summary>
		/// <remarks>
		/// Callbacks start on the caller's context and use the original source index, not completion order.
		/// Cancellation stops queued sources and waits for active callbacks to release their clients.
		/// </remarks>
		internal static async Task LoadSourcesAsync (IEnumerable<int> sources, Func<int, Task> load, CancellationToken token)
		{
			using var slots = new SemaphoreSlim (MaxConcurrentSources);

			await Task.WhenAll (sources.Select (async source => {
				await slots.WaitAsync (token);

				try {
					token.ThrowIfCancellationRequested ();
					await load (source);
				} finally {
					slots.Release ();
				}
			}));

			token.ThrowIfCancellationRequested ();
		}

		/// <summary>
		/// Orders memberships by the selected key, breaking ties by source and UID in either direction.
		/// </summary>
		internal UnifiedInboxIndex (IReadOnlyList<List<(long Uid, long Number, string? Text)>> sources, bool descending, CancellationToken token)
		{
			token.ThrowIfCancellationRequested ();

			var order = new (int Source, int Position)[sources.Sum (source => source.Count)];
			int next = 0;

			for (int i = 0; i < sources.Count; i++) {
				token.ThrowIfCancellationRequested ();

				for (int j = 0; j < sources[i].Count; j++)
					order[next++] = (i, j);
			}

			Array.Sort (order, (a, b) => {
				var x = sources[a.Source][a.Position];
				var y = sources[b.Source][b.Position];
				int comparison = x.Text == null ? x.Number.CompareTo (y.Number) : StringComparer.OrdinalIgnoreCase.Compare (x.Text, y.Text);

				if (comparison != 0)
					return descending ? -Math.Sign (comparison) : comparison;

				return a.Source == b.Source ? x.Uid.CompareTo (y.Uid) : a.Source.CompareTo (b.Source);
			});

			token.ThrowIfCancellationRequested ();

			entries = Array.ConvertAll (order, item => (item.Source, sources[item.Source][item.Position].Uid));
		}

		/// <summary>
		/// Gets the total number of memberships, including unloaded pages.
		/// </summary>
		internal int Count => entries.Length;

		/// <summary>
		/// Gets a source and UID without performing I/O or interpreting a list index as an IMAP sequence number.
		/// </summary>
		internal (int Source, long Uid) this[int index] => entries[index];

		/// <summary>
		/// Resolves disjoint, half-open selection ranges without loading any message summaries.
		/// </summary>
		/// <remarks>
		/// UIDs belong to the captured generation of their source, even when two Inboxes
		/// assign the same number to unrelated messages.
		/// </remarks>
		internal Dictionary<int, List<long>> SelectedUids ((int Start, int End)[] ranges)
		{
			var groups = new Dictionary<int, List<long>> ();

			foreach (var (start, end) in ranges) {
				foreach (var (source, uid) in entries.AsSpan (start, end - start)) {
					if (!groups.TryGetValue (source, out var ids))
						groups.Add (source, ids = new List<long> ());

					ids.Add (uid);
				}
			}

			return groups;
		}

		/// <summary>
		/// Reads each contributing mailbox once per range and restores absolute display positions.
		/// </summary>
		/// <remarks>
		/// The reader returns rows keyed by folder UID. Missing cached rows leave holes for the
		/// online reader, never shifting a different membership into a selected position.
		/// </remarks>
		internal async Task<IReadOnlyDictionary<int, object>> ReadPageAsync (int start, int count,
			Func<int, long[], CancellationToken, Task<IReadOnlyDictionary<long, object>>> read, CancellationToken token)
		{
			token.ThrowIfCancellationRequested ();

			var page = new Dictionary<int, object> (count);

			foreach (var group in Enumerable.Range (start, count).GroupBy (i => entries[i].Source)) {
				token.ThrowIfCancellationRequested ();

				var uids = group.Select (i => entries[i].Uid).ToArray ();
				var rows = await read (group.Key, uids, token).ConfigureAwait (false);

				token.ThrowIfCancellationRequested ();

				foreach (int i in group) {
					if (rows.TryGetValue (entries[i].Uid, out var row))
						page.Add (i, row);
				}
			}

			return page;
		}
	}
}
