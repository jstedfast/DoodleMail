// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ConversationLayoutTests
	{
		[TestCase (true)]
		[TestCase (false)]
		public void CollapsedThreadFollowsItsRootWhenAnEarlierAncestorArrives (bool indented)
		{
			var middle = new ArchiveRow (1, Guid.Empty, "Re: plans", "B") { MessageId = "b@example.org", ThreadReferences = ["a@example.org"] };
			var reply = middle with { Uid = 2, MessageId = "c@example.org", ThreadReferences = ["a@example.org", "b@example.org"] };
			var root = middle with { Uid = 3, Subject = "plans", MessageId = "a@example.org", ThreadReferences = [] };
			var summaries = new[] { ConversationLayout.Summary (middle, 0), ConversationLayout.Summary (reply, 1), ConversationLayout.Summary (root, 2) };
			var prefix = ConversationLayout.Build (summaries.Take (2), 2, CancellationToken.None, false);
			var grown = ConversationLayout.Build (summaries, 3, CancellationToken.None, false);

			var folds = prefix.UpdatedFolds (null, [], indented);
			Assert.That (folds, Is.EquivalentTo (new[] { 0 }));
			var updated = grown.UpdatedFolds (prefix, folds, indented);
			int selection = grown.VisibleRepresentative (updated, 0, indented);
			Assert.That (selection, Is.EqualTo (2));
			Assert.That (grown.Visible (updated, indented).Select (n => n.Position), Is.EqualTo (new[] { 2 }));
			Assert.That (grown.UpdatedFolds (prefix, [], indented), Is.Empty, "A conversation the user opened should stay open as it grows.");
			Assert.That (grown.Members (selection, indented), Is.EquivalentTo (new[] { 0, 1, 2 }));
		}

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

		[TestCase (false)]
		[TestCase (true)]
		public async Task FlatConversationKeepsTheRootAndOrdersAllRepliesByReceiptTime (bool newestFirst)
		{
			var rows = new Dictionary<int, object> {
				[0] = new ArchiveRow (4, Guid.CreateVersion7 (DateTimeOffset.UnixEpoch.AddHours (4)), "Re: plans", "D") { MessageId = "d@example.org", ThreadReferences = ["a@example.org", "b@example.org"] },
				[1] = new ArchiveRow (3, Guid.CreateVersion7 (DateTimeOffset.UnixEpoch.AddHours (3)), "Re: plans", "C") { MessageId = "c@example.org", ThreadReferences = ["a@example.org"] },
				[2] = new ArchiveRow (1, Guid.Empty, "plans", "A") { MessageId = "a@example.org" },
				[3] = new ArchiveRow (2, Guid.CreateVersion7 (DateTimeOffset.UnixEpoch.AddHours (2)), "Re: plans", "B") { MessageId = "b@example.org", ThreadReferences = ["a@example.org"] }
			};
			var layout = await ConversationLayout.ReadAsync (4, (_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (rows), CancellationToken.None, newestFirst);

			Assert.That (layout.Nodes[layout.Index (0)].Depth, Is.EqualTo (2));
			var flat = layout.Visible ([3], indented: false);
			Assert.That (flat.Select (n => (n.Position, n.Depth, n.HasReplies)), Is.EqualTo (new[] {
				(2, 0, true), (newestFirst ? 0 : 3, 1, false), (1, 1, false), (newestFirst ? 3 : 0, 1, false)
			}));
			Assert.That (layout.Index (0, indented: false), Is.EqualTo (newestFirst ? 1 : 3));
			Assert.That (layout.Visible ([2], indented: false), Is.EqualTo (flat.Take (1)));
		}

		[Test]
		public async Task ReaderLoadsOnlySummariesInTheSelectedBranch ()
		{
			var rows = new Dictionary<int, object> {
				[0] = new ArchiveRow (1, Guid.Empty, "plans", "A") { MessageId = "a@example.org" },
				[1] = new ArchiveRow (2, Guid.Empty, "Re: plans", "B") { MessageId = "b@example.org", ThreadReferences = ["a@example.org"] },
				[2] = new ArchiveRow (3, Guid.Empty, "other", "C") { MessageId = "c@example.org" },
				[3] = new ArchiveRow (4, Guid.Empty, "Re: plans", "D") { MessageId = "d@example.org", ThreadReferences = ["a@example.org", "b@example.org"] }
			};
			var reads = new List<(int, int)> ();
			var layout = await ConversationLayout.ReadAsync (4, (_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (rows), CancellationToken.None);
			var members = await layout.ReadMembersAsync (0, false, (start, count, _) => {
				reads.Add ((start, count));
				return Task.FromResult<IReadOnlyDictionary<int, object>> (rows);
			}, CancellationToken.None);

			Assert.That (members, Is.EqualTo (new[] { rows[0], rows[1], rows[3] }));
			Assert.That (reads, Is.EqualTo (new[] { (0, 2), (3, 1) }));
			Assert.That (layout.Members (1, true), Is.EqualTo (new[] { 1, 3 }));
			Assert.ThrowsAsync<InvalidOperationException> (() => layout.ReadMembersAsync (0, false,
				(_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (new Dictionary<int, object> ()), CancellationToken.None));
		}

		[Test]
		public async Task PublishesKnownThreadsBeforeReadingTheTail ()
		{
			var parent = new ArchiveRow (1, Guid.Empty, "plans", "A") { MessageId = "a@example.org" };
			var reply = new ArchiveRow (2, Guid.Empty, "Re: plans", "B") { MessageId = "b@example.org", ThreadReferences = ["a@example.org"] };
			var later = reply with { MessageId = "c@example.org" };
			const int last = 2048;
			ConversationLayout? published = null;

			var final = await ConversationLayout.ReadAsync (last + 1, (start, count, _) => {
				Assert.That (start, Is.GreaterThanOrEqualTo (2), "Seed summaries must not be fetched again.");
				var rows = new Dictionary<int, object> ();
				if (start <= last && start + count > last) {
					Assert.That (published, Is.Not.Null, "The list should already show the first thread.");
					rows[last] = later;
				}
				return Task.FromResult<IReadOnlyDictionary<int, object>> (rows);
			}, CancellationToken.None, publishPrefix: layout => { published = layout; return Task.CompletedTask; },
				initial: [ConversationLayout.Summary (reply, 0), ConversationLayout.Summary (parent, 1)]);

			var visible = published!.Visible ([1], false);
			Assert.That (published.NodeAt (visible, 0).Position, Is.EqualTo (1));
			Assert.That (published.VisibleIndex (visible, 0, false), Is.EqualTo (-1));
			Assert.That (published.VisibleIndex (visible, last, false), Is.EqualTo (last - 1));
			Assert.That (published.NodeAt (visible, last - 1).Position, Is.EqualTo (last));
			Assert.That (final.Members (1, false), Is.EquivalentTo (new[] { 0, 1, last }));
			var collapsed = new HashSet<int> { 1 };
			Assert.That (final.VisibleRepresentative (final.UpdatedFolds (published, collapsed, false), last, false), Is.EqualTo (1),
				"Passive selection restoration must not reopen a collapsed conversation.");
			final.Reveal (collapsed, last, false);
			Assert.That (collapsed, Is.Empty, "An explicit jump to that message should still open its ancestors.");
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
