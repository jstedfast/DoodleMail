// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MailKit.Net.Imap.Offline;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ImapCacheLeaseTests
	{
		[Test]
		public async Task OverlappingReadersShareTheWriterAndKeepItsLock ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				var policy = new OfflineImapSummaryPolicy (previews: true);
				using var writer = ImapCacheLease.Acquire (dir.FullName, "test", policy, true);
				using var reader = await Task.Run (() => ImapCacheLease.Acquire (dir.FullName, "test", new OfflineImapSummaryPolicy (), false));
				Assert.That (reader.Account, Is.SameAs (writer.Account));
				writer.Dispose ();
				Assert.That (reader.Account.GetFolders (), Is.Empty);
				Assert.Throws<IOException> (() => { using var competing = new OfflineImapAccount (dir.FullName, "test", true); });
				reader.Dispose ();
				using var reopened = new OfflineImapAccount (dir.FullName, "test", true);
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public void CancelPreviewWhileAnotherPolicyOwnsTheCache ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				using var reader = ImapCacheLease.Acquire (dir.FullName, "test", new OfflineImapSummaryPolicy (), false);
				using var stop = new CancellationTokenSource (TimeSpan.FromMilliseconds (100));

				var refresh = Task.Run (() => ImapCacheLease.Acquire (dir.FullName, "test",
					new OfflineImapSummaryPolicy (previews: true), true, stop.Token));

				Assert.CatchAsync<OperationCanceledException> (async () => {
					using var lease = await refresh.WaitAsync (TimeSpan.FromSeconds (5));
				});
				Assert.That (reader.Account.GetFolders (), Is.Empty);
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public async Task RefreshGetsItsRequestedPolicyAfterALocalRead ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				using var reader = ImapCacheLease.Acquire (dir.FullName, "test", new OfflineImapSummaryPolicy (), false);
				var refresh = Task.Run (() => ImapCacheLease.Acquire (dir.FullName, "test", new OfflineImapSummaryPolicy (previews: true), true));
				reader.Dispose ();
				using var writer = await refresh.WaitAsync (TimeSpan.FromSeconds (5));
				Assert.That (writer.Account.SummaryPolicy.Previews, Is.True);
			} finally {
				dir.Delete (true);
			}
		}
	}
}
