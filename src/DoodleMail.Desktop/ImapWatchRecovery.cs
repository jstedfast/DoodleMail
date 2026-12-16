// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Bounds background IMAP command time and retries watches interrupted by transport failures.
	/// </summary>
	/// <remarks>
	/// Protocol disconnects are retryable; an arbitrary IMAP protocol error is not.
	/// </remarks>
	internal static class ImapWatchRecovery
	{
		/// <summary>
		/// Re-enters a read-only page loader once if the mailbox closed during its first attempt.
		/// </summary>
		/// <remarks>
		/// The caller retains the folder queue slot. Each attempt must obtain the current client
		/// and verify its mailbox snapshot before trusting message positions.
		/// </remarks>
		internal static async Task<T> ReadPageAsync<T> (Func<Task<T>> read, CancellationToken cancellationToken, Action? retrying = null)
		{
			try {
				return await read ().ConfigureAwait (false);
			} catch (FolderNotOpenException ex) when (ex.FolderAccess == FolderAccess.ReadOnly) {
				cancellationToken.ThrowIfCancellationRequested ();

				retrying?.Invoke ();

				return await read ().ConfigureAwait (false);
			}
		}

		/// <summary>
		/// Waits for mailbox changes and gives a canceled watch two seconds to release its connection gracefully.
		/// </summary>
		/// <remarks>
		/// The idle token also wakes the watch for backfill. Only foreground work or shutdown cancels
		/// the stop token. If the server then ignores DONE or NOOP, disconnect without sending LOGOUT
		/// and drain the outstanding wait before handing off the folder queue.
		/// </remarks>
		internal static async Task<ImapIdleChanges> WaitForChangesAsync (ImapClient client, ImapIdleSession session,
			CancellationToken idleCancellationToken, CancellationToken cancellationToken, Action? forcingDisconnect = null)
		{
			// A blocking socket read wakes on disconnect even if the async receive completion
			// handler has already been detached. Only the active folder has a watch.
			var wait = Task.Run (() => session.WaitForChanges (idleCancellationToken), idleCancellationToken);

			try {
				return await wait.WaitAsync (cancellationToken).ConfigureAwait (false);
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !wait.IsCompleted) {
				if (await Task.WhenAny (wait, Task.Delay (TimeSpan.FromSeconds (2))).ConfigureAwait (false) != wait) {
					forcingDisconnect?.Invoke ();
					client.Disconnect (false);
				}
			}

			try {
				return await wait.ConfigureAwait (false);
			} catch (Exception ex) when (cancellationToken.IsCancellationRequested && !client.IsConnected &&
				(ex is IOException or ObjectDisposedException || IsTransportFailure (ex))) {
				throw new OperationCanceledException (cancellationToken);
			}
		}

		// Foreground work waits for an in-flight batch, but not indefinitely for a dead socket.
		/// <summary>
		/// Runs a background IMAP command with a two-minute cancellation deadline.
		/// </summary>
		/// <remarks>
		/// When foreground work interrupts the watch, allow a short reply to finish without disconnecting.
		/// Always await the command before handing the shared connection to the next request.
		/// </remarks>
		/// <typeparam name="T">Type of the command result.</typeparam>
		/// <param name="command">Operation to run with the deadline token.</param>
		/// <param name="cancellationToken">Signals that the background work is no longer needed.</param>
		/// <returns>The command's result.</returns>
		/// <exception cref="TimeoutException">
		/// The command reported cancellation after the deadline expired.
		/// </exception>
		internal static async Task<T> WithDeadlineAsync<T> (Func<CancellationToken, Task<T>> command, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			using var deadline = new CancellationTokenSource (TimeSpan.FromMinutes (2));
			using var interrupt = cancellationToken.Register (() => deadline.CancelAfter (TimeSpan.FromSeconds (1)));

			try {
				return await command (deadline.Token).ConfigureAwait (false);
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				throw new OperationCanceledException (cancellationToken);
			} catch (OperationCanceledException ex) when (deadline.IsCancellationRequested) {
				throw new TimeoutException ("The background IMAP command timed out.", ex);
			}
		}

		/// <summary>
		/// Checks whether an error warrants reconnecting the IMAP watch.
		/// </summary>
		/// <remarks>
		/// Recognizes disconnects, socket and host-resolution failures, and timeouts. A protocol error unrelated to disconnection is not retryable here.
		/// </remarks>
		/// <param name="error">Failure observed while watching the mailbox.</param>
		/// <returns>True for a recognized transport failure.</returns>
		internal static bool IsTransportFailure (Exception error)
		{
			return error is ServiceNotConnectedException or SocketException or TimeoutException ||
				error is ProtocolException { ErrorType: ProtocolErrorType.UnexpectedDisconnect or ProtocolErrorType.ServerDisconnected } ||
				error is IOException io && (io.InnerException is SocketException || io.Message.StartsWith ("Failed to resolve host:", StringComparison.Ordinal));
		}

		/// <summary>
		/// Restarts a mailbox watch after recognized transport failures.
		/// </summary>
		/// <remarks>
		/// A normal return ends the watch. On disconnection the retry delay doubles from two seconds up to one minute; other failures propagate.
		/// </remarks>
		/// <param name="watch">Operation that runs one watch session and handles its own in-session cancellation.</param>
		/// <param name="disconnected">Callback receiving the failure and proposed retry delay.</param>
		/// <param name="cancellationToken">Cancellation token checked before attempts and during backoff.</param>
		/// <returns>A task that completes when the watch returns normally.</returns>
		/// <exception cref="OperationCanceledException">
		/// The watch or a retry wait was canceled.
		/// </exception>
		internal static async Task RunAsync (Func<Task> watch, Action<Exception, TimeSpan> disconnected, CancellationToken cancellationToken)
		{
			int seconds = 2;

			while (true) {
				cancellationToken.ThrowIfCancellationRequested ();

				try {
					await watch ();
					return;
				} catch (Exception ex) when (IsTransportFailure (ex)) {
					var delay = TimeSpan.FromSeconds (seconds);

					disconnected (ex, delay);
					await Task.Delay (delay, cancellationToken);
					seconds = Math.Min (seconds * 2, 60);
				}
			}
		}
	}
}
