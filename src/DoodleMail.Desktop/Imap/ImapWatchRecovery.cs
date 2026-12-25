// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;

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
		/// Connects silently, renewing a cached access token once if IMAP rejects it.
		/// </summary>
		/// <remarks>
		/// The caller owns the client. Start a new connection after rejection because the server
		/// may have closed the first one. No mailbox commands are replayed.
		/// </remarks>
		/// <param name="client">The disconnected incoming mail client.</param>
		/// <param name="acquire">Obtains the login and token, bypassing the access token cache when requested.</param>
		/// <param name="connect">Connects and authenticates the client with the supplied login and token.</param>
		/// <param name="cancellationToken">Cancels recovery when the connection is no longer needed.</param>
		/// <returns>The login that authenticated the client.</returns>
		internal static async Task<string> ConnectWithOAuthAsync (MailService client, Func<bool, Task<(string Login, string Token, bool FromCache)>> acquire,
			Func<string, string, Task> connect, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();
			var access = await acquire (false).ConfigureAwait (false);

			try {
				await connect (access.Login, access.Token).ConfigureAwait (false);
			} catch (AuthenticationException) when (access.FromCache) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (client.IsConnected)
					await client.DisconnectAsync (false, cancellationToken).ConfigureAwait (false);

				access = await acquire (true).ConfigureAwait (false);
				cancellationToken.ThrowIfCancellationRequested ();
				await connect (access.Login, access.Token).ConfigureAwait (false);
			}

			return access.Login;
		}

		/// <summary>
		/// Ends the queue tail's watch gracefully and interrupts active commands only for non-optional work.
		/// </summary>
		/// <remarks>
		/// A preview may already be waiting behind IDLE. A later foreground request must still reach
		/// the command on the active connection, not just the watch queued after the preview.
		/// Canceling the queue tail can finish the watch inline, so look up the active command
		/// only after the watch has had a chance to clear and dispose it.
		/// </remarks>
		/// <param name="queueTail">The cancellation source for the last queued watch, if any.</param>
		/// <param name="getActiveCommand">Looks up the cancellation source of the command still using the connection, if any.</param>
		/// <param name="optional">True for work that can wait for an active command rather than interrupting it.</param>
		internal static void RequestHandoff (CancellationTokenSource? queueTail, Func<CancellationTokenSource?> getActiveCommand, bool optional)
		{
			queueTail?.Cancel ();

			if (!optional)
				getActiveCommand ()?.Cancel ();
		}

		/// <summary>
		/// Signals when the shared connection is free, independently of the outcome of the queued operation.
		/// </summary>
		/// <remarks>
		/// Cache work can fail or be canceled before the previous owner finishes. Drain both tasks
		/// and report unexpected failures once rather than passing them to every subsequent reader.
		/// </remarks>
		/// <param name="previous">The release task of the preceding connection owner.</param>
		/// <param name="operation">The queued operation, which may already have completed or been canceled.</param>
		/// <param name="reportFailure">Receives the base exception if the queued operation faulted.</param>
		/// <returns>A task signaling that the previous owner has released the connection and the queued operation has ended.</returns>
		internal static async Task WaitForReleaseAsync (Task previous, Task operation, Action<Exception> reportFailure)
		{
			await previous;
			await operation.ConfigureAwait (ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);

			if (operation.Exception is { } failure)
				reportFailure (failure.GetBaseException ());
		}

		/// <summary>
		/// Waits for mailbox changes and gives a canceled watch two seconds to release its connection gracefully.
		/// </summary>
		/// <remarks>
		/// The idle token also wakes the watch for previews and backfill. Only foreground work or shutdown cancels
		/// the stop token. If the server then ignores DONE or NOOP, disconnect without sending LOGOUT
		/// and drain the outstanding wait before handing off the folder queue.
		/// </remarks>
		/// <param name="client">The caller-owned connection to disconnect if the watch fails to yield.</param>
		/// <param name="session">The active IDLE session on that connection.</param>
		/// <param name="idleCancellationToken">Requests a graceful end to the current wait.</param>
		/// <param name="cancellationToken">Starts the grace period for a required handoff or shutdown.</param>
		/// <param name="forcingDisconnect">Optional notification immediately before forcing the connection closed.</param>
		/// <returns>The changes reported by the session, including a result obtained while draining the wait.</returns>
		/// <exception cref="OperationCanceledException">
		/// The wait was canceled, or disconnecting during cancellation interrupted the pending read.
		/// </exception>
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
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested before the command began or while it was running and the command reported cancellation.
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
				error is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError } ||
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
