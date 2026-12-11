// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class InboxArrivalTrackerTests
	{
		[Test]
		public void ImapOnlyNotifiesForAdvancesWithinOneAccountAndGeneration ()
		{
			var tracker = new InboxArrivalTracker ();
			var account = Guid.NewGuid ();

			Assert.That (tracker.ObserveImap (account, 1, 200), Is.False);
			Assert.That (tracker.ObserveImap (Guid.NewGuid (), 1, 201), Is.False);
			Assert.That (tracker.ObserveImap (account, 1, 202), Is.True);
			Assert.That (tracker.ObserveImap (account, 1, 202), Is.False);
			Assert.That (tracker.ObserveImap (account, 2, 300), Is.False);
		}

		[Test]
		public void PopDistinguishesArrivalsFromInitialSyncAndRemovals ()
		{
			var tracker = new InboxArrivalTracker ();
			var account = Guid.NewGuid ();

			Assert.That (tracker.ObservePop (account, ["a", "b"]), Is.False);
			Assert.That (tracker.ObservePop (account, ["b", "a"]), Is.False);
			Assert.That (tracker.ObservePop (account, ["b"]), Is.False);
			Assert.That (tracker.ObservePop (account, ["c"]), Is.True);
			Assert.That (tracker.ObservePop (account, ["c"]), Is.False);
		}
	}
}
