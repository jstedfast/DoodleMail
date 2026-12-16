// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using DoodleMail.Desktop;
using MailKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class SummaryBackfillTests
	{
		[TestCase (true)]
		[TestCase (false)]
		public void PageSparseUidsAndInvalidateChangedWindows (bool descending)
		{
			var progress = new SummaryBackfill (descending);
			var next = new UniqueId (7, 51);
			Assert.That (progress.NeedsPage (7, 0, next), Is.False);
			Assert.That (progress.NeedsPage (7, 3, next), Is.True);
			progress.Capture ([new UniqueId (50), new UniqueId (2), new UniqueId (30)]);
			Assert.That (progress.Page (2).Select (id => id.Id), Is.EqualTo (descending ? new uint[] { 50, 30 } : new uint[] { 2, 30 }));
			progress.Advance (2);
			Assert.That (progress.NeedsPage (7, 3, next), Is.True);
			Assert.That (progress.Page (2).Single ().Id, Is.EqualTo (descending ? 2 : 50));
			progress.Advance (1);
			progress.PreviewOffset = 2;
			Assert.That (progress.NeedsPage (7, 3, next), Is.False);
			Assert.That (progress.PreviewOffset, Is.EqualTo (2));
			Assert.That (progress.NeedsPage (7, 3, new UniqueId (7, 52)), Is.True);
			Assert.That (progress.PreviewOffset, Is.Zero);
			Assert.That (progress.Offset, Is.Zero);
			Assert.That (progress.Snapshot, Is.Null);
		}

		[Test]
		public void SlowBackgroundFetchShrinksTheNextCommandAndFastFullBatchesRecover ()
		{
			var cursor = new SummaryBackfill ();
			int initial = cursor.FetchLimit;

			cursor.ObserveFetch (initial, TimeSpan.FromSeconds (6));
			int reduced = cursor.FetchLimit;
			Assert.That (reduced, Is.InRange (1, initial - 1));

			cursor.ObserveFetch (1, TimeSpan.FromMilliseconds (40));
			Assert.That (cursor.FetchLimit, Is.EqualTo (reduced));
			cursor.ObserveFetch (reduced, TimeSpan.FromMilliseconds (50));
			Assert.That (cursor.FetchLimit, Is.GreaterThan (reduced));
		}

		[Test]
		public void RejectIncompleteDuplicateOrStaleSearchResults ()
		{
			var progress = new SummaryBackfill ();
			progress.NeedsPage (7, 2, null);
			Assert.Throws<InvalidDataException> (() => progress.Capture ([new UniqueId (1)]));
			Assert.Throws<InvalidDataException> (() => progress.Capture ([new UniqueId (1), new UniqueId (1)]));
			Assert.Throws<InvalidDataException> (() => progress.Capture ([new UniqueId (7, 1), new UniqueId (8, 2)]));
			progress.NeedsPage (7, 3, null);
			Assert.Throws<InvalidDataException> (() => progress.Capture ([new UniqueId (3), new UniqueId (1), new UniqueId (3)]));
			Assert.That (progress.Snapshot, Is.Null);
		}

		[Test]
		public void CaptureOrderedUidsInLittleEndianFormat ()
		{
			var progress = new SummaryBackfill ();
			progress.NeedsPage (7, 2, null);
			progress.Capture ([new UniqueId (7, 0x01020304), new UniqueId (uint.MaxValue)]);
			Assert.That (progress.Snapshot, Is.EqualTo (new byte[] { 4, 3, 2, 1, 255, 255, 255, 255 }));
		}

		[Test, Explicit ("Measure snapshot packing separately from IMAP and SQLite.")]
		public void BenchmarkCapture ()
		{
			const int count = 674091;
			var ordered = new UniqueIdSet (7);
			for (uint i = 1; i <= count; i++)
				ordered.Add (new UniqueId (7, i + i / 32));
			var unordered = ordered.ToArray ();
			new Random (42).Shuffle (unordered.AsSpan ());

			var progress = new SummaryBackfill ();
			progress.NeedsPage (7, count, null);
			foreach (IList<UniqueId> input in new IList<UniqueId>[] { ordered, unordered }) {
				progress.Capture (input);
				var times = new double[9];
				long allocated = GC.GetAllocatedBytesForCurrentThread ();
				for (int i = 0; i < times.Length; i++) {
					long start = Stopwatch.GetTimestamp ();
					progress.Capture (input);
					times[i] = Stopwatch.GetElapsedTime (start).TotalMilliseconds;
				}
				allocated = GC.GetAllocatedBytesForCurrentThread () - allocated;
				Array.Sort (times);
				TestContext.Out.WriteLine ($"{(input == ordered ? "ordered" : "shuffled")}: median {times[4]:F2} ms, {allocated / times.Length} bytes/capture");
			}
		}
	}
}
