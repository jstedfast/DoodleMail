// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Desktop {
	/// <summary>
	/// Tracks the latest viewport on the UI thread while one foreground fetch is in flight.
	/// </summary>
	internal sealed class ViewportDemand
	{
		TaskCompletionSource? changed;

		/// <summary>
		/// Sizes a window around the visible rows, spending the remaining budget in the scroll direction.
		/// </summary>
		internal static (int Start, int End) Window (int first, int after, int count, bool upwards)
		{
			int size = Math.Min (count, Math.Max (200, after - first));
			int start = Math.Clamp (upwards ? after - size : first, 0, count - size);

			return (start, start + size);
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
