// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class UnifiedInboxIndexTests
	{
		[Test]
		public async Task InboxChecksOverlapAndReuseTheFirstAvailableSlot ()
		{
			var release = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var firstDone = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var queued = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			int started = 0;
			var work = UnifiedInboxIndex.LoadSourcesAsync ([1, 3, 5, 7, 9], source => {
				Interlocked.Increment (ref started);

				if (source == 9)
					queued.SetResult ();

				return source == 5 ? firstDone.Task : release.Task;
			}, default);

			try {
				Assert.That (started, Is.EqualTo (4));
				Assert.That (queued.Task.IsCompleted, Is.False);

				firstDone.SetResult ();
				await queued.Task.WaitAsync (TimeSpan.FromSeconds (5));
				Assert.That (work.IsCompleted, Is.False);
			} finally {
				firstDone.TrySetResult ();
				release.SetResult ();
				await work.WaitAsync (TimeSpan.FromSeconds (5));
			}

			Assert.That (started, Is.EqualTo (5));
		}

		[Test]
		public void CancelingInboxChecksDrainsActiveClientsWithoutStartingQueuedAccounts ()
		{
			using var stop = new CancellationTokenSource ();
			var release = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			int started = 0;
			var work = UnifiedInboxIndex.LoadSourcesAsync (Enumerable.Range (0, 7), source => {
				Interlocked.Increment (ref started);
				return release.Task;
			}, stop.Token);

			stop.Cancel ();
			bool draining = !work.IsCompleted;
			release.SetResult ();

			Assert.CatchAsync<OperationCanceledException> (async () => await work.WaitAsync (TimeSpan.FromSeconds (5)));
			Assert.That (draining, Is.True);
			Assert.That (started, Is.EqualTo (4));
		}

		[TestCase (false)]
		[TestCase (true)]
		public void EqualDatesAndOverlappingUidsKeepTheirSource (bool descending)
		{
			var index = new UnifiedInboxIndex ([
				[(9, 20, null), (1, 10, null), (3, 20, null)],
				[],
				[(1, 20, null), (4, 30, null)]
			], descending, default);
			(int, long)[] expected = descending ?
				[(2, 4), (0, 3), (0, 9), (2, 1), (0, 1)] :
				[(0, 1), (0, 3), (0, 9), (2, 1), (2, 4)];

			Assert.That (Enumerable.Range (0, index.Count).Select (i => index[i]), Is.EqualTo (expected));
		}

		[Test]
		public void DisjointRangesResolveUnloadedMembershipsByMailbox ()
		{
			var index = new UnifiedInboxIndex ([
				[(1, 0, "A"), (3, 0, "c"), (4, 0, "E")],
				[(1, 0, "b"), (3, 0, "D")]
			], false, default);
			var groups = index.SelectedUids ([(0, 2), (3, 5)]);

			Assert.That (groups[0], Is.EqualTo (new long[] { 1, 4 }));
			Assert.That (groups[1], Is.EqualTo (new long[] { 1, 3 }));
		}

		[Test]
		public async Task PageReadsOnlyRequestedUidsAndLeavesHolesForCacheMisses ()
		{
			var index = new UnifiedInboxIndex ([
				[(1, 10, null), (2, 30, null), (3, 50, null)],
				[(2, 20, null), (3, 40, null), (4, 60, null)]
			], false, default);
			var calls = new Dictionary<int, long[]> ();
			var page = await index.ReadPageAsync (1, 4, (source, uids, token) => {
				calls.Add (source, uids);
				var available = uids.Where (uid => source != 0 || uid != 2);

				return Task.FromResult<IReadOnlyDictionary<long, object>> (available.ToDictionary (uid => uid, uid => (object) (source, uid)));
			}, default);

			Assert.That (calls[0], Is.EqualTo (new long[] { 2, 3 }));
			Assert.That (calls[1], Is.EqualTo (new long[] { 2, 3 }));
			Assert.That (page.Keys, Is.EquivalentTo (new[] { 1, 3, 4 }));
			Assert.That (page[1], Is.EqualTo ((1, 2L)));
			Assert.That (page[3], Is.EqualTo ((1, 3L)));
			Assert.That (page[4], Is.EqualTo ((0, 3L)));
		}

		[Test]
		public void CancellationDuringAPageStopsBeforeTheNextMailbox ()
		{
			using var stop = new CancellationTokenSource ();
			var index = new UnifiedInboxIndex ([[(2, 10, null)], [(1, 20, null)]], false, stop.Token);
			int calls = 0;

			Assert.ThrowsAsync<OperationCanceledException> (async () => await index.ReadPageAsync (0, 2, (_, _, _) => {
				calls++;
				stop.Cancel ();

				return Task.FromResult<IReadOnlyDictionary<long, object>> (new Dictionary<long, object> ());
			}, stop.Token));
			Assert.That (calls, Is.EqualTo (1));
		}
	}
}
