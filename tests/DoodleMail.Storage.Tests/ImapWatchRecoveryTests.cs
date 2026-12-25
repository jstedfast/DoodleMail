// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ImapWatchRecoveryTests
	{
		[Test]
		public async Task RejectedCachedTokenIsReplacedBeforeRetryingImap ()
		{
			using var client = new ImapClient ();
			var attempts = new List<string> ();

			await ImapWatchRecovery.ConnectWithOAuthAsync (client,
				refresh => Task.FromResult (("user", refresh ? "renewed" : "cached", !refresh)),
				(_, token) => {
					attempts.Add (token);
					return token == "cached" ? Task.FromException (new AuthenticationException ()) : Task.CompletedTask;
				}, default);

			Assert.That (attempts, Is.EqualTo (new[] { "cached", "renewed" }));
		}

		[TestCase (false, 1)]
		[TestCase (true, 2)]
		public void RejectedFreshTokenIsNotRetried (bool cached, int expected)
		{
			using var client = new ImapClient ();
			var rejected = new AuthenticationException ();
			int requests = 0;

			var error = Assert.ThrowsAsync<AuthenticationException> (() => ImapWatchRecovery.ConnectWithOAuthAsync (client, refresh => {
				requests++;
				return Task.FromResult (("user", "token", cached && !refresh));
			}, (_, _) => Task.FromException (rejected), default));

			Assert.That (error, Is.SameAs (rejected));
			Assert.That (requests, Is.EqualTo (expected));
		}

		[Test]
		public void CanceledPollDoesNotRenewARejectedToken ()
		{
			using var client = new ImapClient ();
			using var stop = new CancellationTokenSource ();
			int requests = 0;

			Assert.CatchAsync<OperationCanceledException> (() => ImapWatchRecovery.ConnectWithOAuthAsync (client, refresh => {
				requests++;
				return Task.FromResult (("user", "cached", true));
			}, (_, _) => {
				stop.Cancel ();
				throw new AuthenticationException ();
			}, stop.Token));

			Assert.That (requests, Is.EqualTo (1));
		}

		[Test]
		public void ForegroundHandoffCanFinishTheWatchSynchronously ()
		{
			using var watch = new CancellationTokenSource ();
			using var command = new CancellationTokenSource ();
			CancellationTokenSource? active = command;
			using var registration = watch.Token.Register (() => {
				active = null;
				command.Dispose ();
			});

			ImapWatchRecovery.RequestHandoff (watch, () => active, optional: false);

			Assert.That (active, Is.Null);
		}

		[Test]
		public async Task FailedPollDoesNotBlockTheNextReader ()
		{
			var poll = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var error = new NullReferenceException ();
			var failures = new List<Exception> ();
			var released = ImapWatchRecovery.WaitForReleaseAsync (Task.CompletedTask, poll.Task, failures.Add);
			var reader = ImapWatchRecovery.WaitForReleaseAsync (released, Task.CompletedTask, failures.Add);

			Assert.That (reader.IsCompleted, Is.False);
			poll.SetException (error);
			await reader.WaitAsync (TimeSpan.FromSeconds (5));

			Assert.That (failures, Is.EqualTo (new[] { error }));
		}

		[Test]
		public async Task CanceledCacheWorkDoesNotReleaseAnActiveConnection ()
		{
			var owner = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var canceled = Task.FromCanceled (new CancellationToken (true));
			var released = ImapWatchRecovery.WaitForReleaseAsync (owner.Task, canceled, ex => Assert.Fail (ex.Message));

			Assert.That (released.IsCompleted, Is.False);
			owner.SetResult ();
			await released.WaitAsync (TimeSpan.FromSeconds (5));
		}

		[Test]
		public async Task ForegroundWorkInterruptsStalledBackgroundCommand ()
		{
			using var stop = new CancellationTokenSource ();
			bool released = false;
			var command = ImapWatchRecovery.WithDeadlineAsync (async cancellationToken => {
				try {
					await Task.Delay (Timeout.Infinite, cancellationToken);
					return 0;
				} finally {
					released = true;
				}
			}, stop.Token);

			stop.Cancel ();
			try {
				await command.WaitAsync (TimeSpan.FromSeconds (5));
				Assert.Fail ("The stalled command was not interrupted.");
			} catch (OperationCanceledException ex) {
				Assert.That (ex.CancellationToken, Is.EqualTo (stop.Token));
			}
			Assert.That (released, Is.True);
		}

		[Test]
		public async Task RestartsWatchAfterDisconnect ()
		{
			int attempts = 0, disconnects = 0;
			await ImapWatchRecovery.RunAsync (() => ++attempts == 1
				? Task.FromException (new ImapProtocolException ("Lost connection", ProtocolErrorType.UnexpectedDisconnect))
				: Task.CompletedTask, (_, _) => disconnects++, CancellationToken.None);
			Assert.That ((attempts, disconnects), Is.EqualTo ((2, 1)));
		}

		[Test]
		public void ForegroundCancellationStopsReconnect ()
		{
			using var stop = new CancellationTokenSource ();
			int attempts = 0;
			Assert.CatchAsync<OperationCanceledException> (() => ImapWatchRecovery.RunAsync (() => {
				attempts++;
				throw new TimeoutException ();
			}, (_, _) => stop.Cancel (), stop.Token));
			Assert.That (attempts, Is.EqualTo (1));
		}

		[Test]
		public void OAuthDnsFailureIsRetryableButRejectedCredentialsAreNot ()
		{
			Assert.That (ImapWatchRecovery.IsTransportFailure (new System.Net.Http.HttpRequestException (
				System.Net.Http.HttpRequestError.NameResolutionError)), Is.True);
			Assert.That (ImapWatchRecovery.IsTransportFailure (new System.Net.Http.HttpRequestException (
				System.Net.Http.HttpRequestError.UserAuthenticationError)), Is.False);
		}

		[Test]
		public void InvalidResponseIsNotRetried ()
		{
			var error = new ImapProtocolException ("Malformed reply", ProtocolErrorType.InvalidResponse);
			Assert.That (Assert.ThrowsAsync<ImapProtocolException> (() => ImapWatchRecovery.RunAsync (
				() => Task.FromException (error), (_, _) => Assert.Fail ("Unexpected retry"), CancellationToken.None)), Is.SameAs (error));
		}
	}
}
