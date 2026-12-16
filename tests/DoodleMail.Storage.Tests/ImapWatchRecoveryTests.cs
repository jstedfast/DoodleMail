// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ImapWatchRecoveryTests
	{
		[Test]
		public async Task PageReadRetriesLostSelectionOnlyOnce ()
		{
			var closed = new FolderNotOpenException ("INBOX", FolderAccess.ReadOnly);
			int attempts = 0;
			var row = await ImapWatchRecovery.ReadPageAsync (() => ++attempts == 1 ?
				Task.FromException<int> (closed) : Task.FromResult (42), CancellationToken.None);

			Assert.That (row, Is.EqualTo (42));
			attempts = 0;
			Assert.ThrowsAsync<FolderNotOpenException> (() => ImapWatchRecovery.ReadPageAsync (() => {
				attempts++;
				return Task.FromException<int> (closed);
			}, CancellationToken.None));
			Assert.That (attempts, Is.EqualTo (2));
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
		public void InvalidResponseIsNotRetried ()
		{
			var error = new ImapProtocolException ("Malformed reply", ProtocolErrorType.InvalidResponse);
			Assert.That (Assert.ThrowsAsync<ImapProtocolException> (() => ImapWatchRecovery.RunAsync (
				() => Task.FromException (error), (_, _) => Assert.Fail ("Unexpected retry"), CancellationToken.None)), Is.SameAs (error));
		}
	}
}
