// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MailKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ConversationLayoutTests
	{
		/// <summary>
		/// A reader expansion preserves the original matches even after opening one changed its read flag.
		/// Equal UIDs in another folder do not make a reply a match.
		/// </summary>
		[Test]
		public void SearchContextSurroundsTheSelectedHitWithoutExpandingTheResult ()
		{
			var original = new ArchiveRow (1, Guid.CreateVersion7 (DateTimeOffset.UnixEpoch.AddHours (1)), "Plans", "Alice") { MessageId = "a@example.org" };
			var selected = new ArchiveRow (2, Guid.CreateVersion7 (DateTimeOffset.UnixEpoch.AddHours (2)), "Re: Plans", "Bob") {
				MessageId = "b@example.org", ThreadReferences = ["a@example.org"], Unread = false
			};
			var reply = new ArchiveRow (2, Guid.CreateVersion7 (DateTimeOffset.UnixEpoch.AddHours (3)), "Update", "Carol") {
				MessageId = "c@example.org", ThreadReferences = ["b@example.org"], Unread = true
			};
			var unrelated = new ArchiveRow (3, Guid.Empty, "Other", "Dana") { MessageId = "other@example.org" };
			var inbox = new ConversationFolder (null, [original, unrelated, selected], []);
			var sent = new ConversationFolder (null, [reply], []);
			var results = new HashSet<(int, long)> { (0, 1), (0, 2), (0, 3) };
			var cards = ConversationFolder.Context ([inbox, sent], 0, row => ReferenceEquals (row, selected),
				(folder, row) => results.Contains ((folder, ((ArchiveRow) row).Uid)), default);

			Assert.That (cards.Select (card => card.Entry), Is.EqualTo (new[] { reply, selected, original }));
			Assert.That (cards.Select (card => (card.Folder, card.Matched)), Is.EqualTo (new[] { (1, false), (0, true), (0, true) }));
			Assert.That (cards.Count (card => card.Matched), Is.EqualTo (2));
			Assert.That (ConversationFolder.Context ([inbox], 0, row => ReferenceEquals (row, selected), (_, _) => true, default), Has.Length.EqualTo (2));
		}

		/// <summary>
		/// Missing anchors and mixed accounts cannot establish a conversation around a confirmed hit.
		/// </summary>
		[Test]
		public void SearchContextRejectsMissingOrUnconfirmedAnchorsAndMixedAccounts ()
		{
			var row = new ArchiveRow (1, Guid.Empty, "Plans", "Alice") { MessageId = "a@example.org" };
			var folder = new ConversationFolder (Guid.NewGuid (), [row], []);
			var other = folder with { Account = Guid.NewGuid () };

			Assert.Throws<InvalidOperationException> (() => ConversationFolder.Context ([folder], 0, _ => false, (_, _) => true, default));
			Assert.Throws<InvalidOperationException> (() => ConversationFolder.Context ([folder], 0, _ => true, (_, _) => false, default));
			Assert.Throws<InvalidOperationException> (() => ConversationFolder.Context ([folder, other], 0, _ => true, (_, _) => true, default));
			Assert.Throws<OperationCanceledException> (() => ConversationFolder.Context ([folder], 0, _ => true, (_, _) => true, new CancellationToken (true)));
		}

		/// <summary>
		/// A shared subject alone cannot link folders, and conflicting server IDs override header links.
		/// </summary>
		[Test]
		public void AccountThreadLinksUseServerIdsCopiesAndReferences ()
		{
			var root = new ArchiveRow (1, Guid.Empty, "plans", "A") { MessageId = "root@example.org" };
			var original = ConversationLayout.Summary (root, 0);
			var other = ConversationLayout.Summary (root with { MessageId = "other@example.org" }, 1);
			var copy = ConversationLayout.Summary (root, 2);
			var reply = ConversationLayout.Summary (root with { Subject = "Follow up", MessageId = "reply@example.org", ThreadReferences = ["root@example.org"] }, 3);
			var related = ConversationLayout.Summary (root with { Subject = "New topic", MessageId = "related@example.org" }, 4);
			var conflict = ConversationLayout.Summary (root with { MessageId = "related@example.org" }, 5);
			var ambiguous = ConversationLayout.Summary (root with { MessageId = "related@example.org" }, 6);

			original.ThreadId = related.ThreadId = "gmail:42";
			conflict.ThreadId = "gmail:43";

			var threads = ConversationLayout.AccountThreads ([[original], [other], [copy], [reply], [related], [ambiguous], [conflict]], default);
			var index = new MailThreadIndex<int> ([0, 1, 2, 3, 4, 5, 6], threads, default);

			Assert.That (index.Expand ([3], default), Is.EquivalentTo (new[] { 0, 2, 3, 4 }));
			Assert.That (index.Expand ([6], default), Is.EqualTo (new[] { 6 }));
		}

		/// <summary>
		/// Checks that a server conversation can span unrelated subjects without losing the reply tree.
		/// </summary>
		[TestCase ("gmail:23", "23")]
		[TestCase ("Abc", "abc")]
		public void ServerThreadGroupsDisconnectedRootsAndKeepsReplyNesting (string threadId, string otherId)
		{
			var root = new ArchiveRow (1, Guid.Empty, "plans", "A") { MessageId = "a@example.org" };
			var branch = root with { Uid = 2, Subject = "new topic", MessageId = "b@example.org" };
			var reply = branch with { Uid = 3, MessageId = "c@example.org", ThreadReferences = ["b@example.org"] };
			var other = root with { Uid = 4, MessageId = "d@example.org", ThreadReferences = ["a@example.org"] };
			var rows = new[] { reply, other, branch, root };
			var summaries = rows.Select ((row, index) => ConversationLayout.Summary (row, index)).ToArray ();

			foreach (var summary in summaries) {
				summary.ThreadId = summary.Index == 1 ? otherId : threadId;
				summary.InternalDate = DateTimeOffset.UnixEpoch.AddHours (rows[summary.Index].Uid);
			}

			var layout = ConversationLayout.Build (summaries, rows.Length, default, true);
			var index = new MailThreadIndex<long> (rows.Select (row => row.Uid).ToArray (), ConversationLayout.Threads (summaries, default), default);

			Assert.That (index.Expand ([reply.Uid], default), Is.EquivalentTo (new[] { root.Uid, branch.Uid, reply.Uid }));
			Assert.That (layout.Nodes.Select (node => (node.Position, node.Depth, node.HasReplies)), Is.EqualTo (new[] {
				(3, 0, true), (2, 1, true), (0, 2, false), (1, 0, false)
			}));
			Assert.That (layout.FlatNodes.Select (node => node.Position), Is.EqualTo (new[] { 3, 0, 2, 1 }));
			Assert.That (layout.Visible ([3]).Select (node => node.Position), Is.EqualTo (new[] { 3, 1 }));
		}

		/// <summary>
		/// Checks that a partial cache refresh keeps explicitly linked messages together without inventing server IDs.
		/// </summary>
		[TestCase (0)]
		[TestCase (1)]
		public void ServerThreadIncludesHeaderOnlyRelativesUntilTheirSummariesRefresh (int refreshed)
		{
			var parent = new ArchiveRow (1, Guid.Empty, "plans", "A") { MessageId = "a@example.org" };
			var reply = parent with { Uid = 2, MessageId = "b@example.org", ThreadReferences = ["a@example.org"] };
			var summaries = new[] { ConversationLayout.Summary (parent, 0), ConversationLayout.Summary (reply, 1) };

			summaries[refreshed].ThreadId = "gmail:42";

			var layout = ConversationLayout.Build (summaries, summaries.Length, default, false);

			Assert.That (layout.Members (0, true), Is.EqualTo (new[] { 0, 1 }));
			Assert.That (summaries[1 - refreshed].ThreadId, Is.Null);

			var conflicting = ConversationLayout.Summary (reply with { Uid = 3, MessageId = "c@example.org" }, 2);

			conflicting.ThreadId = "other";
			layout = ConversationLayout.Build (summaries.Append (conflicting), 3, default, false);

			Assert.That (layout.Nodes.All (node => node.Depth == 0), Is.True);
		}

		/// <summary>
		/// Checks that a missing ancestor does not split a server conversation or absorb unrelated header-only threads.
		/// </summary>
		[Test]
		public void ServerThreadFoldsSiblingsAlongsideHeaderOnlyConversations ()
		{
			var first = new ArchiveRow (1, Guid.Empty, "plans", "A") { MessageId = "a@example.org", ThreadReferences = ["missing@example.org"] };
			var second = first with { Uid = 2, MessageId = "b@example.org" };
			var parent = first with { Uid = 3, MessageId = "c@example.org", ThreadReferences = [] };
			var reply = parent with { Uid = 4, MessageId = "d@example.org", ThreadReferences = ["c@example.org"] };
			var rows = new[] { first, parent, second, reply };
			var summaries = rows.Select ((row, index) => ConversationLayout.Summary (row, index)).ToArray ();

			summaries[0].ThreadId = summaries[2].ThreadId = "gmail:32";

			var layout = ConversationLayout.Build (summaries, rows.Length, default, false);

			Assert.That (layout.Members (0, true), Is.EqualTo (new[] { 0, 2 }));
			Assert.That (layout.Members (1, true), Is.EqualTo (new[] { 1, 3 }));
		}

		[Test]
		public void ViewportAnchorFollowsTheScannedMembershipNotAReusedUid ()
		{
			var index = new ConversationLayout.StatusIndex (100);
			var anchor = new UniqueId (5, 423);

			index.Observe (12, new UniqueId (4, 423), ConversationStatus.None);
			index.Observe (77, anchor, ConversationStatus.None);

			Assert.That (index.IndexOfUid (anchor, 50), Is.EqualTo (-1));
			Assert.That (index.IndexOfUid (anchor, 100), Is.EqualTo (77));
		}

		[Test]
		public void TimedThreadReadIncludesUnreadRepliesEvenWhenTheOpenCardIsRead ()
		{
			var root = new ArchiveRow (1, Guid.Empty, "plans", "A");
			var open = root with { Uid = 2 };
			var reply = root with { Uid = 3, Unread = true };
			var later = reply with { Uid = 4 };
			var thread = new AutoReadTarget ((root.EmailId, root.Uid), true);
			var single = new AutoReadTarget (thread.Key, false);

			Assert.That (thread.UnreadMembers (open, [root, open, reply, later]), Is.EqualTo (new[] { reply, later }));
			Assert.That (thread.UnreadMembers (open, [root, open, reply with { Unread = false }, later]), Is.EqualTo (new[] { later }));
			Assert.That (single.UnreadMembers (root, [root, reply, later]), Is.Empty);
			Assert.That (single, Is.Not.EqualTo (thread), "Expanding the same root must invalidate a pending thread timeout.");
		}

		[TestCase (true)]
		[TestCase (false)]
		public void DeleteCapturesOnlyRepliesHiddenByTheSelectedBranch (bool indented)
		{
			var root = new ArchiveRow (1, Guid.Empty, "plans", "A") { MessageId = "a@example.org" };
			var child = root with { Uid = 2, MessageId = "b@example.org", ThreadReferences = ["a@example.org"] };
			var grandchild = child with { Uid = 3, MessageId = "c@example.org", ThreadReferences = ["a@example.org", "b@example.org"] };
			var other = root with { Uid = 4, Subject = "other", MessageId = "d@example.org" };
			var rows = new[] { grandchild, other, root, child };
			var layout = ConversationLayout.Build (rows.Select ((row, i) => ConversationLayout.Summary (row, i)), rows.Length, default, false);
			var index = new ConversationLayout.StatusIndex (rows.Length);

			for (int i = 0; i < rows.Length; i++)
				index.Observe (i, new UniqueId (9, (uint) rows[i].Uid), ConversationStatus.None);

			Assert.That (index.CaptureReplyUids (layout, 2, indented, new UniqueId (9, 1)),
				Is.EquivalentTo (new[] { new UniqueId (9, 2), new UniqueId (9, 3) }));
			Assert.That (index.CaptureReplyUids (layout, 3, indented, new UniqueId (9, 2)),
				Is.EqualTo (indented ? new[] { new UniqueId (9, 3) } : Array.Empty<UniqueId> ()));
		}

		[Test]
		public void DeleteRejectsPartialOrReplacedConversationMemberships ()
		{
			var root = new ArchiveRow (1, Guid.Empty, "plans", "A") { MessageId = "a@example.org" };
			var child = root with { Uid = 2, MessageId = "b@example.org", ThreadReferences = ["a@example.org"] };
			var summaries = new[] { ConversationLayout.Summary (root, 0), ConversationLayout.Summary (child, 1) };
			var layout = ConversationLayout.Build (summaries, 2, default, false);
			var index = new ConversationLayout.StatusIndex (2);
			var uid = new UniqueId (9, 1);

			index.Observe (0, uid, ConversationStatus.None);
			Assert.That (index.CaptureReplyUids (layout, 0, true, uid), Is.Null);

			index.Observe (1, new UniqueId (10, 2), ConversationStatus.None);
			Assert.That (index.CaptureReplyUids (layout, 0, true, uid), Is.Null);

			index.Observe (1, new UniqueId (9, 2), ConversationStatus.None);
			Assert.That (index.CaptureReplyUids (layout, 0, true, new UniqueId (10, 1)), Is.Null);
			Assert.That (index.CaptureReplyUids (ConversationLayout.Build (summaries.Take (1), 1, default, false), 0, true, uid), Is.Null);
		}

		[TestCase (true)]
		[TestCase (false)]
		public void FoldedIndicatorsIncludeHiddenRepliesButNotOtherThreads (bool indented)
		{
			var root = new ArchiveRow (1, Guid.Empty, "plans", "A") { MessageId = "a@example.org" };
			var child = root with { Uid = 2, MessageId = "b@example.org", ThreadReferences = ["a@example.org"] };
			var grandchild = child with { Uid = 3, MessageId = "c@example.org", ThreadReferences = ["a@example.org", "b@example.org"] };
			var other = root with { Uid = 4, Subject = "other", MessageId = "d@example.org" };
			var rows = new[] { grandchild, other, root, child };
			var layout = ConversationLayout.Build (rows.Select ((row, i) => ConversationLayout.Summary (row, i)), rows.Length, default, false);
			var index = new ConversationLayout.StatusIndex (rows.Length);
			var replyUid = new UniqueId (9, 3);

			index.Observe (0, replyUid, ConversationStatus.Unread | ConversationStatus.Answered);
			index.Observe (1, new UniqueId (9, 4), ConversationStatus.All);
			index.Observe (2, new UniqueId (9, 1), ConversationStatus.All);
			index.Observe (3, new UniqueId (9, 2), ConversationStatus.Flagged);

			Assert.That (index.Replies (layout, 2, indented), Is.EqualTo (ConversationStatus.All));
			Assert.That (index.Replies (layout, 3, indented), Is.EqualTo (indented ? ConversationStatus.Unread | ConversationStatus.Answered : ConversationStatus.None));

			index.Update (replyUid, ConversationStatus.Unread, ConversationStatus.None);
			index.Update (new UniqueId (10, 3), ConversationStatus.Answered, ConversationStatus.None);
			index.Observe (0, replyUid, ConversationStatus.Unread | ConversationStatus.Answered);
			Assert.That (index.Replies (layout, 2, indented), Is.EqualTo (ConversationStatus.Answered | ConversationStatus.Flagged));

			index.Update (replyUid, ConversationStatus.Answered, ConversationStatus.None);
			index.Update (new UniqueId (9, 2), ConversationStatus.Flagged, ConversationStatus.None);
			Assert.That (index.Replies (layout, 2, indented), Is.EqualTo (ConversationStatus.None));
		}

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
