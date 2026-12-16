// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ConversationLayoutTests
	{
		[Test]
		public async Task ThreadsAcrossPagesWithoutScrollingOrDroppingMissingSlots ()
		{
			const int last = 1000;
			var reply = new ArchiveRow (1, Guid.Empty, "Re: plans", "Alice") { MessageId = "reply@example.org", ThreadReferences = ["parent@example.org"] };
			var parent = new ArchiveRow (2, Guid.Empty, "plans", "Bob") { MessageId = "parent@example.org" };
			var layout = await ConversationLayout.ReadAsync (last + 1, (start, count, _) => {
				var rows = new Dictionary<int, object> ();
				if (start == 0)
					rows[0] = reply;
				if (start <= last && start + count > last)
					rows[last] = parent;
				return Task.FromResult<IReadOnlyDictionary<int, object>> (rows);
			}, CancellationToken.None);

			Assert.That (layout.Nodes.Select (n => n.Position), Is.EqualTo (new[] { last, 0 }.Concat (Enumerable.Range (1, last - 1))));
			Assert.That (layout.Nodes[layout.Index (0)].Depth, Is.EqualTo (1));
			Assert.That (layout.Nodes[layout.Index (last)].HasReplies, Is.True);
			Assert.That (layout.Visible ([last]).Select (n => n.Position), Is.EqualTo (new[] { last }.Concat (Enumerable.Range (1, last - 1))));
		}

		[Test]
		public void ReplacingSnapshotStopsScanWithoutPublishingPartialLayout ()
		{
			using var stop = new CancellationTokenSource ();
			int reads = 0;

			Assert.CatchAsync<OperationCanceledException> (async () => await ConversationLayout.ReadAsync (674000, (_, _, _) => {
				reads++;
				stop.Cancel ();
				return Task.FromResult<IReadOnlyDictionary<int, object>> (new Dictionary<int, object> ());
			}, stop.Token));
			Assert.That (reads, Is.EqualTo (1));
		}
	}
}
