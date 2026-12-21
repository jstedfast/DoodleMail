// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Desktop {
	/// <summary>
	/// Tracks the latest viewport on the UI thread while one foreground fetch is in flight.
	/// </summary>
	/// <remarks>
	/// Scroll notifications wake the current wait so cached rows can appear without starting
	/// a second request on the same connection. The list owns cancellation of the fetch.
	/// </remarks>
	internal sealed class ViewportDemand
	{
		TaskCompletionSource? changed;

		/// <summary>
		/// Gets the smallest vertical scroll that reveals a message, leaving a row taller than the
		/// viewport alone when it already fills the viewport.
		/// </summary>
		/// <param name="top">Measured top of the message relative to the viewport.</param>
		/// <param name="height">Height of the message without any date heading.</param>
		/// <param name="viewport">Visible height of the list.</param>
		/// <param name="below">Which side an unrealized row came from, or null for an already measured row.</param>
		/// <returns>The change in vertical offset, positive to scroll down and negative to scroll up.</returns>
		internal static double RevealDelta (double top, double height, double viewport, bool? below)
		{
			double bottom = top + height - viewport;
			double lower = Math.Min (top, bottom);
			double upper = Math.Max (top, bottom);

			return below switch {
				true => lower,
				false => upper,
				null => Math.Clamp (0, lower, upper)
			};
		}

		/// <summary>
		/// Waits for a network-up notification or a retry deadline with an available interface.
		/// A deadline also covers a missed notification and DNS recovering after the interface is up.
		/// </summary>
		/// <param name="online">The caller's notification task, which remains active across timeouts.</param>
		/// <param name="delay">Interval between checks when no notification arrives.</param>
		/// <param name="isAvailable">Tests whether a network interface is available after a timeout.</param>
		/// <param name="cancellationToken">Cancellation for the wait, not the caller's notification task.</param>
		/// <returns>A task that completes when a notification or availability check permits another fetch attempt.</returns>
		/// <exception cref="OperationCanceledException">
		/// The retry wait was canceled.
		/// </exception>
		internal static async Task WaitForNetworkRetryAsync (Task online, TimeSpan delay, Func<bool> isAvailable, CancellationToken cancellationToken)
		{
			do {
				try {
					await online.WaitAsync (delay, cancellationToken);
					return;
				} catch (TimeoutException) {
					cancellationToken.ThrowIfCancellationRequested ();
				}
			} while (!isAvailable ());
		}

		/// <summary>
		/// Sizes a window around the visible rows, spending the remaining budget in the scroll direction.
		/// </summary>
		/// <param name="first">Zero-based index of the first visible row.</param>
		/// <param name="after">Exclusive end of the visible range.</param>
		/// <param name="count">Total number of rows in the current list projection.</param>
		/// <param name="upwards">True to favor earlier rows, false to favor later rows.</param>
		/// <returns>The inclusive start and exclusive end of the prefetch window, bounded by the list.</returns>
		internal static (int Start, int End) Window (int first, int after, int count, bool upwards)
		{
			int size = Math.Min (count, Math.Max (200, after - first));
			int start = Math.Clamp (upwards ? after - size : first, 0, count - size);

			return (start, start + size);
		}

		/// <summary>
		/// Restricts speculative network reads to the nearest screenful on either side of the viewport.
		/// Cache-only probes can still populate the entire prefetch window.
		/// </summary>
		/// <param name="from">Inclusive start of an offscreen range.</param>
		/// <param name="to">Exclusive end of that range.</param>
		/// <param name="first">Index of the first visible row.</param>
		/// <param name="after">Exclusive end of the visible range.</param>
		/// <returns>The nearest portion of the offscreen range, capped at 16 rows, with an exclusive end.</returns>
		internal static (int Start, int End) NetworkLookahead (int from, int to, int first, int after)
		{
			int budget = Math.Min (16, after - first);

			return to <= first ? (Math.Max (from, to - budget), to) : (from, from + Math.Min (budget, to - from));
		}

		/// <summary>
		/// Wakes a pending cache probe without interrupting an IMAP command.
		/// </summary>
		internal void Move ()
		{
			changed?.TrySetResult ();
		}

		/// <summary>
		/// Waits only before starting network work, returning false if a newer viewport needs a cache probe.
		/// </summary>
		/// <param name="elapsed">Time since the last scroll, credited toward the 100 millisecond pause.</param>
		/// <param name="cancellationToken">Cancellation for the remaining wait.</param>
		/// <returns>True if the pause elapsed, false if the viewport moved first.</returns>
		/// <exception cref="OperationCanceledException">
		/// The pending pause was canceled.
		/// </exception>
		internal async Task<bool> WaitForScrollPauseAsync (TimeSpan elapsed, CancellationToken cancellationToken)
		{
			var remaining = TimeSpan.FromMilliseconds (100) - elapsed;

			if (remaining <= TimeSpan.Zero)
				return true;

			changed = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			try {
				await changed.Task.WaitAsync (remaining, cancellationToken);
				return false;
			} catch (TimeoutException) {
				return true;
			} finally {
				changed = null;
			}
		}

		/// <summary>
		/// Services coalesced cache probes for newer viewports until the current network fetch finishes.
		/// </summary>
		/// <remarks>
		/// Only the caller starts network work. Drain it before returning, even if a cache probe fails,
		/// so the next viewport and folder teardown never race an unobserved request.
		/// </remarks>
		/// <typeparam name="T">Result type of the foreground page request.</typeparam>
		/// <param name="fetch">Starts the single network read for the original viewport.</param>
		/// <param name="probe">Reads only cached data for the latest viewport after one or more scroll notifications.</param>
		/// <returns>The result of the original fetch, not the data from intervening cache probes.</returns>
		/// <exception cref="OperationCanceledException">
		/// The fetch or a cache probe was canceled.
		/// </exception>
		internal async Task<T> FetchAsync<T> (Func<Task<T>> fetch, Func<Task> probe)
		{
			changed = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			try {
				var page = fetch ();
				T result;

				try {
					while (!page.IsCompleted) {
						await Task.WhenAny (page, changed.Task);

						if (page.IsCompleted)
							break;

						changed = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

						await probe ();
					}
				} finally {
					result = await page;
				}

				return result;
			} finally {
				changed = null;
			}
		}
	}
}
