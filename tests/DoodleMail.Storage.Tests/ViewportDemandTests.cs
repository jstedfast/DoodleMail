// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ViewportDemandTests
	{
		[TestCase (35.5, 40, null, 0)]
		[TestCase (-7.5, 40, null, -7.5)]
		[TestCase (76, 40, null, 16)]
		[TestCase (135, 40, null, 75)]
		[TestCase (-15, 140, null, 0)]
		[TestCase (0, 40, true, -60)]
		[TestCase (60, 40, false, 60)]
		public void RevealingTheMoveNeighborUsesTheNearestViewportEdge (double top, double height, bool? below, double delta)
		{
			Assert.That (ViewportDemand.RevealDelta (top, height, 100, below), Is.EqualTo (delta));
		}

		[TestCase (500, 520, 674000, false, 500, 700)]
		[TestCase (500, 520, 674000, true, 320, 520)]
		[TestCase (10, 30, 674000, true, 0, 200)]
		[TestCase (950, 970, 1000, false, 800, 1000)]
		[TestCase (10, 20, 50, false, 0, 50)]
		[TestCase (500, 750, 674000, false, 500, 750)]
		public void PrefetchKeepsTheWholeViewportAndFavorsTheScrollDirection (int first, int after, int count,
			bool upwards, int start, int end)
		{
			Assert.That (ViewportDemand.Window (first, after, count, upwards), Is.EqualTo ((start, end)));
		}

		[Test]
		public void NetworkLookaheadOnlyFetchesTheNearestRowsOnEitherSide ()
		{
			Assert.That (ViewportDemand.NetworkLookahead (510, 700, 500, 510), Is.EqualTo ((510, 520)));
			Assert.That (ViewportDemand.NetworkLookahead (310, 500, 500, 510), Is.EqualTo ((490, 500)));
			Assert.That (ViewportDemand.NetworkLookahead (550, 700, 500, 550), Is.EqualTo ((550, 566)));
			Assert.That (ViewportDemand.NetworkLookahead (510, 513, 500, 510), Is.EqualTo ((510, 513)));
		}

		[Test]
		public async Task ReconnectWakesAStationaryViewportWithoutWaitingForTheRetryDeadline ()
		{
			var online = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var retry = ViewportDemand.WaitForNetworkRetryAsync (online.Task, TimeSpan.FromMinutes (1),
				() => throw new AssertionException ("Unexpected timeout"), CancellationToken.None);

			Assert.That (retry.IsCompleted, Is.False);
			online.SetResult ();
			await retry.WaitAsync (TimeSpan.FromSeconds (2));
		}

		[Test]
		public async Task RetryDeadlineSkipsOfflineAttemptsButRecoversWithoutANetworkEvent ()
		{
			var online = new TaskCompletionSource ();
			int checks = 0;
			await ViewportDemand.WaitForNetworkRetryAsync (online.Task, TimeSpan.FromMilliseconds (1),
				() => ++checks == 2, CancellationToken.None).WaitAsync (TimeSpan.FromSeconds (2));

			Assert.That (checks, Is.EqualTo (2));
		}

		[Test]
		public async Task MovingDuringScrollPauseSkipsTheObsoleteNetworkRequest ()
		{
			var demand = new ViewportDemand ();
			var waiting = demand.WaitForScrollPauseAsync (TimeSpan.Zero, CancellationToken.None);

			demand.Move ();
			Assert.That (await waiting, Is.False);
			Assert.That (await demand.WaitForScrollPauseAsync (TimeSpan.FromSeconds (1), CancellationToken.None), Is.True);
		}

		[Test]
		public async Task ScrollingDuringFetchProbesOnlyTheLatestDemandWithoutStartingAnotherFetch ()
		{
			var demand = new ViewportDemand ();
			var fetch = new TaskCompletionSource<int> ();
			var visited = new List<int> ();
			int position = 0, requests = 0;

			int result = await demand.FetchAsync (() => {
				requests++;
				position = 5000;
				demand.Move ();
				position = 6000;
				demand.Move ();
				return fetch.Task;
			}, () => {
				visited.Add (position);
				if (position == 6000) {
					position = 0;
					demand.Move ();
				} else {
					fetch.SetResult (42);
				}
				return Task.CompletedTask;
			}).WaitAsync (TimeSpan.FromSeconds (5));

			Assert.That (visited, Is.EqualTo (new[] { 6000, 0 }));
			Assert.That ((requests, result), Is.EqualTo ((1, 42)));
		}
	}
}
