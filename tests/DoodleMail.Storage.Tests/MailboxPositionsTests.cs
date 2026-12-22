// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MailKit;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class MailboxPositionsTests
	{
		/// <summary>
		/// An empty cache alone cannot distinguish an unopened mailbox from a verified empty one.
		/// </summary>
		[Test]
		public void EmptySearchRequiresAnEmptyInventoryInTheRightGeneration ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			var folder = Guid.NewGuid ();
			var map = new MailboxPositions (dir.FullName, folder, 7, 0, 11);

			try {
				Assert.That (MailboxPositions.HasCompleteInventory (dir.FullName, folder, 7, []), Is.False);
				map.SaveSnapshot ([]);
				Assert.That (MailboxPositions.HasCompleteInventory (dir.FullName, folder, 7, []), Is.True);
				Assert.That (MailboxPositions.HasCompleteInventory (dir.FullName, folder, 8, []), Is.False);
			} finally {
				MailboxPositions.ReleasePool (dir.FullName);
				dir.Delete (true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public void SummaryRestartSkipsOnlyVerifiedPagesInTheSameWindow (bool descending)
		{
			var directory = Directory.CreateTempSubdirectory ();
			var folder = Guid.NewGuid ();
			var token = Guid.NewGuid ();
			var next = new UniqueId (7, 10001);
			var map = new MailboxPositions (directory.FullName, folder, 7, 9000, next.Id);
			var cursor = new SummaryBackfill (descending);

			try {
				cursor.NeedsPage (7, 9000, next);
				cursor.ResumeCoverage (map, token);
				cursor.VerifyPage (map, 4096, true);
				cursor.Advance (4096);
				cursor.VerifyPage (map, 100, true);
				cursor.Advance (100);
				cursor.VerifyPage (map, 100, false);
				cursor.Advance (100);
				cursor.VerifyPage (map, 4704, true);

				var restarted = new SummaryBackfill (descending);
				restarted.NeedsPage (7, 9000, next);
				restarted.ResumeCoverage (map, token);
				Assert.That (restarted.Offset, Is.EqualTo (4196));
				Assert.That (map.ReadSummaryProgress (!descending, token), Is.Zero);
				Assert.That (map.ReadSummaryProgress (descending, Guid.NewGuid ()), Is.Zero);
				Assert.That (new MailboxPositions (directory.FullName, folder, 7, 9000, next.Id + 1).ReadSummaryProgress (descending, token), Is.Zero);
			} finally {
				MailboxPositions.ReleasePool (directory.FullName);
				directory.Delete (true);
			}
		}

		[Test]
		public void AccountCacheCanBeMovedAfterReadingMailboxPositions ()
		{
			var root = Directory.CreateTempSubdirectory ();
			var account = root.CreateSubdirectory ("account");
			var staged = Path.Combine (root.FullName, "staged");

			try {
				var positions = new MailboxPositions (account.FullName, Guid.NewGuid (), 1, 100, 101);
				positions.SaveSeedProgress (10);
				Assert.That (positions.ReadSeedProgress (), Is.EqualTo (10));

				MailboxPositions.ReleasePool (account.FullName);
				Directory.Move (account.FullName, staged);
				Assert.That (File.Exists (Path.Combine (staged, "positions.db")), Is.True);
			} finally {
				SqliteConnection.ClearAllPools ();
				root.Delete (true);
			}
		}

		[Test]
		public async Task DiscoveryResumesOnlyCommittedSeedBatchesAndReusesCompletedWindow ()
		{
			var dir = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N")));
			try {
				var folder = Guid.NewGuid ();
				var ids = Enumerable.Range (0, 2500).Select (i => new UniqueId (7, (uint) (2 * i + 1))).ToArray ();
				var next = new UniqueId (7, 5001);
				var map = new MailboxPositions (dir.FullName, folder, 7, ids.Length, next.Id);
				var cursor = new SummaryBackfill ();
				using var cancel = new CancellationTokenSource ();
				var seeded = new List<UniqueId> ();
				var indexed = new TaskCompletionSource<int> (TaskCreationOptions.RunContinuationsAsynchronously);
				var progress = new Progress<int> (count => indexed.TrySetResult (count));

				cursor.NeedsPage (7, ids.Length, next);
				Assert.ThrowsAsync<OperationCanceledException> (async () => await cursor.DiscoverAsync (map,
					() => Task.FromResult<IList<UniqueId>> (ids.Reverse ().ToArray ()), () => true, page => {
						seeded.AddRange (page);
						cancel.Cancel ();
					}, cancel.Token, progress));
				Assert.That (seeded.Count, Is.InRange (1, ids.Length - 1));
				Assert.That (await indexed.Task.WaitAsync (TimeSpan.FromSeconds (5)), Is.EqualTo (seeded.Count));
				Assert.That (map.ReadSeedProgress (), Is.EqualTo (seeded.Count));
				Assert.That (MailboxPositions.FindSeededPreview (dir.FullName, folder, 7, ids.Length, ids[^1]), Is.Null);
				Assert.That (MailboxPositions.HasCompleteInventory (dir.FullName, folder, 7, ids), Is.False);

				for (int i = 0; i < 2; i++) {
					var reopened = new SummaryBackfill ();
					reopened.NeedsPage (7, ids.Length, next);
					Assert.That (await reopened.DiscoverAsync (map, () => throw new AssertionException ("Repeated UID SEARCH ALL."),
						() => true, seeded.AddRange, CancellationToken.None), Is.True);
				}

				Assert.That (seeded, Is.EqualTo (ids));
				Assert.That (MailboxPositions.HasCompleteInventory (dir.FullName, folder, 7, ids), Is.True);
				var ranges = new UniqueIdSet (7, MailKit.Search.SortOrder.Ascending);
				ranges.AddRange (ids);
				Assert.That (MailboxPositions.HasCompleteInventory (dir.FullName, folder, 7, ranges), Is.True);
				var replaced = ids.ToArray ();

				replaced[1] = new UniqueId (7, 2);
				Assert.That (MailboxPositions.HasCompleteInventory (dir.FullName, folder, 7, replaced), Is.False);
				replaced[1] = new UniqueId (8, ids[1].Id);
				Assert.That (MailboxPositions.HasCompleteInventory (dir.FullName, folder, 7, replaced), Is.False);
				replaced[1] = new UniqueId (8, ids[1].Id);
				Assert.That (MailboxPositions.HasCompleteInventory (dir.FullName, folder, 7, replaced), Is.False);
				var preview = MailboxPositions.FindSeededPreview (dir.FullName, folder, 7, ids.Length, ids[^1]);
				Assert.That (preview?.ReadSnapshot (225, 2, false), Is.EqualTo (ids[225..227]));
				Assert.That (MailboxPositions.FindSeededPreview (dir.FullName, folder, 7, ids.Length, new UniqueId (7, 5005)), Is.Null);
				Assert.That (new MailboxPositions (dir.FullName, folder, 7, ids.Length, 5002).ReadSeedProgress (), Is.Zero);
			} finally {
				SqliteConnection.ClearAllPools ();
				dir.Delete (true);
			}
		}

		[Test]
		public async Task SearchFinishingAfterMailboxChurnDoesNotPublishOrSeed ()
		{
			var dir = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N")));
			try {
				var map = new MailboxPositions (dir.FullName, Guid.NewGuid (), 3, 2, 10);
				var cursor = new SummaryBackfill ();
				cursor.NeedsPage (3, 2, new UniqueId (3, 10));

				Assert.That (await cursor.DiscoverAsync (map, () => Task.FromResult<IList<UniqueId>> ([new UniqueId (3), new UniqueId (9)]),
					() => false, _ => Assert.Fail ("Stale membership was seeded."), CancellationToken.None), Is.False);
				Assert.That (map.ReadSnapshot (0, 2, false), Is.Null);
				Assert.That (map.ReadSeedProgress (), Is.Zero);
			} finally {
				SqliteConnection.ClearAllPools ();
				dir.Delete (true);
			}
		}

		[Test]
		public void SnapshotMapsUncachedRowsInBothOrdersOnlyInTheCapturedWindow ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				var folder = Guid.NewGuid ();
				var progress = new SummaryBackfill ();
				progress.NeedsPage (9, 4, new UniqueId (93));
				progress.Capture ([new UniqueId (3), new UniqueId (41), new UniqueId (78), new UniqueId (92)]);
				var map = new MailboxPositions (dir.FullName, folder, 9, 4, 93);
				map.SaveSnapshot (progress.Snapshot!);
				var reopened = new MailboxPositions (dir.FullName, folder, 9, 4, 93);
				Assert.Throws<InvalidOperationException> (() => progress.ReadNewest (reopened, 0, 2));
				progress.Advance (4);
				Assert.That (progress.ReadNewest (reopened, 0, 2).Select (u => u.Id), Is.EqualTo (new uint[] { 92, 78 }));
				var resumed = new SummaryBackfill ();
				resumed.NeedsPage (9, 4, new UniqueId (93));
				resumed.Advance (4);
				Assert.That (resumed.ReadNewest (reopened, 2, 2).Select (u => u.Id), Is.EqualTo (new uint[] { 41, 3 }));
				Assert.That (resumed.NeedsPage (9, 4, new UniqueId (93)), Is.False);
				Assert.That (reopened.ReadSnapshot (0, 2, false)!.Select (u => u.Id), Is.EqualTo (new uint[] { 3, 41 }));
				Assert.That (reopened.ReadSnapshot (1, 2, true)!.Select (u => u.Id), Is.EqualTo (new uint[] { 78, 41 }));
				Assert.That (new MailboxPositions (dir.FullName, folder, 9, 4, 94).ReadSnapshot (0, 1, false), Is.Null);
				Assert.That (new MailboxPositions (dir.FullName, folder, 10, 4, 93).ReadSnapshot (0, 1, false), Is.Null);
				Assert.That (new MailboxPositions (dir.FullName, folder, 9, 3, 93).ReadSnapshot (0, 1, false), Is.Null);
			} finally {
				SqliteConnection.ClearAllPools ();
				dir.Delete (true);
			}
		}

		[Test]
		public void MoveRequiresAnExactRemovalOnlyWindow ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			var folder = Guid.NewGuid ();
			var progress = new SummaryBackfill ();
			var original = new MailboxPositions (directory.FullName, folder, 7, 6, 20);
			var current = new MailboxPositions (directory.FullName, folder, 7, 4, 20);
			UniqueId[] removed = [new UniqueId (7, 5), new UniqueId (7, 17)];

			try {
				progress.NeedsPage (7, 6, new UniqueId (7, 20));
				progress.Capture ([new UniqueId (2), new UniqueId (5), new UniqueId (8), new UniqueId (11), new UniqueId (17), new UniqueId (19)]);
				original.SaveSnapshot (progress.Snapshot!);

				Assert.That (current.ReadAfterMove (removed, 2, false)!.Select (uid => uid.Id), Is.EqualTo (new uint[] { 2, 8 }));
				Assert.That (current.ReadAfterMove (removed, 2, true)!.Select (uid => uid.Id), Is.EqualTo (new uint[] { 19, 11 }));
				Assert.That (current.ReadAfterMove ([removed[0], removed[0]], 2, false), Is.Null);
				Assert.That (current.ReadAfterMove ([removed[0], new UniqueId (8, 17)], 2, false), Is.Null);
				Assert.That (current.ReadAfterMove ([removed[0], new UniqueId (7, 18)], 4, true), Is.Null);
				Assert.That (new MailboxPositions (directory.FullName, folder, 7, 4, 21).ReadAfterMove (removed, 2, true), Is.Null);
				Assert.That (new MailboxPositions (directory.FullName, folder, 7, 3, 20).ReadAfterMove (removed, 2, true), Is.Null);
			} finally {
				MailboxPositions.ReleasePool (directory.FullName);
				directory.Delete (true);
			}
		}

		[Test]
		public void SparsePositionsSurviveReopenButNotAMailboxChange ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				var folder = Guid.NewGuid ();
				var map = new MailboxPositions (dir.FullName, folder, 1, 1000, 2000);
				var first = new MailboxPositions.Entry (120, 1300, Guid.NewGuid ());
				var third = new MailboxPositions.Entry (122, 1400, Guid.NewGuid ());
				map.Save ([first, third]);

				var reopened = new MailboxPositions (dir.FullName, folder, 1, 1000, 2000);
				Assert.That (reopened.Read (120, 3, false), Is.EquivalentTo (new[] { first, third }));
				Assert.That (reopened.Read (877, 3, true), Is.EquivalentTo (new[] { first with { Index = 879 }, third with { Index = 877 } }));
				Assert.That (new MailboxPositions (dir.FullName, folder, 1, 1001, 2001).Read (120, 3, false), Is.Empty);
				Assert.That (new MailboxPositions (dir.FullName, folder, 1, 1000, 2001).Read (120, 3, false), Is.Empty);
				Assert.That (new MailboxPositions (dir.FullName, folder, 2, 1000, 2000).Read (120, 3, false), Is.Empty);
				Assert.That (new MailboxPositions (dir.FullName, folder, 1, 1000, 0).Read (120, 3, false), Is.Empty);
				Assert.That (new MailboxPositions (dir.FullName, Guid.NewGuid (), 1, 1000, 2000).Read (120, 3, false), Is.Empty);
			} finally {
				SqliteConnection.ClearAllPools ();
				dir.Delete (true);
			}
		}
	}
}
