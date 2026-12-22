// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using DoodleMail.Storage;
using MailKit;
using MailKit.Search;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Wraps a folder entry with its position and disclosure state in a conversation tree.
	/// </summary>
	/// <remarks>
	/// MailKit can thread <see cref="MessageSummary"/> objects using message IDs, subjects,
	/// and references without downloading MIME bodies. Each summary's index maps the resulting
	/// thread node back to the original folder row.
	/// </remarks>
	/// <param name="Message">The original inbox or archive row.</param>
	/// <param name="Depth">Number of message ancestors; zero for a root message.</param>
	/// <param name="HasReplies">Whether the thread node has children.</param>
	/// <param name="Expanded">Whether the node permits its children to be shown.</param>
	/// <seealso cref="ThreadingAlgorithm.References"/>
	internal sealed record ConversationRow (object Message, int Depth, bool HasReplies, bool Expanded)
	{
		/// <summary>
		/// Gets the member summaries for a collapsed branch in a materialized folder result.
		/// Virtual results resolve positions against their own snapshot instead.
		/// </summary>
		/// <value>The root followed by its descendants in expanded display order, or null if the branch is not materialized here.</value>
		internal IFolderEntry[]? Members { get; init; }

		/// <summary>
		/// Reads reply flags from a virtual result's in-memory summary index for this folded branch.
		/// </summary>
		/// <value>A callback that combines current indicators for descendants only, or null when no virtual lookup is needed.</value>
		internal Func<ConversationStatus>? ReplyStatus { get; init; }

		/// <summary>
		/// Gets the indicators for every membership represented by this row. Expanded rows represent only themselves.
		/// </summary>
		/// <value>The message's own indicators combined with those of its hidden replies, if any.</value>
		internal ConversationStatus DisplayStatus {
			get {
				var status = StatusOf (Message);

				if (status == ConversationStatus.All || Expanded || !HasReplies)
					return status;

				if (ReplyStatus != null)
					return status | ReplyStatus ();

				if (Members != null) {
					for (int i = 1; i < Members.Length && status != ConversationStatus.All; i++)
						status |= StatusOf (Members[i]);
				}

				return status;
			}
		}

		/// <summary>
		/// Gets the indicators contributed by an individual local or IMAP membership.
		/// </summary>
		/// <param name="message">The underlying folder entry, without a conversation wrapper.</param>
		/// <returns>The entry's unread, flagged and answered indicators, or none for an unloaded slot.</returns>
		internal static ConversationStatus StatusOf (object? message)
		{
			if (message is SearchHit hit)
				message = hit.Entry;

			return (message is IFolderEntry { Unread: true } ? ConversationStatus.Unread : 0) |
				(message is InboxRow { Flagged: true } or ArchiveRow { Flagged: true } ? ConversationStatus.Flagged : 0) |
				(message is InboxRow { Answered: true } or ArchiveRow { Answered: true } ? ConversationStatus.Answered : 0);
		}

		/// <summary>
		/// Gets the horizontal offset of this message in the tree.
		/// </summary>
		/// <remarks>
		/// Deep threads stop shifting to the right so that the subject remains readable.
		/// </remarks>
		/// <value>Twelve device-independent units per level on the left, capped at eight levels.</value>
		public Thickness Indent {
			get {
				return new Thickness (Math.Min (Depth, 8) * 12, 0, 0, 0);
			}
		}

		/// <summary>
		/// Gets whether the reply toggle is shown.
		/// </summary>
		/// <remarks>
		/// Leaves keep the space occupied by a parent's disclosure button: the list draws a hidden toggle for them.
		/// </remarks>
		/// <value>True for parents; false for leaves.</value>
		public bool Disclosure {
			get {
				return HasReplies;
			}
		}

		/// <summary>
		/// Gets the label describing what activating the reply toggle will do.
		/// </summary>
		/// <remarks>
		/// The label names the next action rather than the current state of the replies.
		/// </remarks>
		/// <value>“Collapse replies” when expanded, otherwise “Expand replies”.</value>
		public string Action {
			get {
				return Expanded ? "Collapse replies" : "Expand replies";
			}
		}

		/// <summary>
		/// Gets the underlying row for bindings that need message data rather than tree state.
		/// </summary>
		/// <remarks>
		/// Message commands can use this object without depending on the presentation wrapper.
		/// </remarks>
		/// <value>The original inbox or archive entry, not a copy.</value>
		public object Content {
			get {
				return Message;
			}
		}

		/// <summary>
		/// Gets the sender text for the threaded list.
		/// </summary>
		/// <remarks>
		/// Each reply displays its own sender, even when grouped under another author.
		/// </remarks>
		/// <value>The sender as reported by the underlying folder entry.</value>
		public string Sender {
			get {
				return ((IFolderEntry) Message).Sender;
			}
		}

		/// <summary>
		/// Gets the message subject displayed on this thread node.
		/// </summary>
		/// <remarks>
		/// Grouping does not substitute an ancestor's subject for the reply's own text.
		/// </remarks>
		/// <value>The subject of the individual message, not the conversation root's subject.</value>
		public string Subject {
			get {
				return ((IFolderEntry) Message).Subject;
			}
		}

		/// <summary>
		/// Gets the read state used to style this row.
		/// </summary>
		/// <value>True if this message or any reply hidden beneath it is unread.</value>
		public bool Unread => (DisplayStatus & ConversationStatus.Unread) != 0;

		/// <summary>
		/// Gets the receipt timestamp used by the list's date column.
		/// </summary>
		/// <remarks>
		/// Grouping preserves the individual inbox or archive timestamp.
		/// </remarks>
		/// <value>The underlying message's receipt time, or null if unavailable.</value>
		public DateTimeOffset? Received {
			get {
				return Message is InboxRow r ? r.Received : ((ArchiveRow) Message).Received;
			}
		}

		/// <summary>
		/// Identifies a message across conversation rebuilds.
		/// </summary>
		/// <remarks>
		/// Inbox rows use their row key; archive rows use the email ID together with the UID.
		/// </remarks>
		/// <param name="row">Inbox or archive row, without a conversation wrapper.</param>
		/// <returns>The identifier pair used for selection and collapsed state.</returns>
		internal static (Guid Id, long Uid) Key (object row)
		{
			if (row is SearchHit hit)
				return (hit.Key, 0);

			return row is InboxRow r ? (r.Key, 0) : (((ArchiveRow) row).EmailId, ((ArchiveRow) row).Uid);
		}

		/// <summary>
		/// Projects inbox or archive rows into a list of visible conversation nodes.
		/// </summary>
		/// <remarks>
		/// Collapsed descendants are hidden, and threads are ordered by their earliest input position. Rows omitted by malformed reference chains remain visible as roots.
		/// </remarks>
		/// <param name="rows">Message rows in the folder's display order.</param>
		/// <param name="collapsed">Message keys whose replies should be hidden.</param>
		/// <param name="indented">Show the reply tree rather than chronological children of a single root.</param>
		/// <param name="newestFirst">Show newer replies first in flat conversations.</param>
		/// <param name="previousRoots">Previously collapsed conversation roots to follow if new rows reveal an ancestor.</param>
		/// <param name="openRoots">Roots the user opened. New conversations start collapsed unless building a fully expanded lookup.</param>
		/// <returns>The visible rows in conversation order with depth and disclosure state.</returns>
		internal static List<ConversationRow> Build (object[] rows, HashSet<(Guid Id, long Uid)> collapsed, bool indented, bool newestFirst,
			HashSet<(Guid Id, long Uid)>? previousRoots = null, HashSet<(Guid Id, long Uid)>? openRoots = null)
		{
			using var timing = ActionTiming.Measure ("conversation.build", requested: rows.Length);

			var layout = ConversationLayout.Build (rows.Select ((row, i) => ConversationLayout.Summary ((IFolderEntry) row, i)), rows.Length, CancellationToken.None, newestFirst);

			if (openRoots != null) {
				var nodes = indented ? layout.Nodes : layout.FlatNodes;
				var keepOpen = new HashSet<int> ();
				int root = 0;

				foreach (var node in nodes) {
					if (node.Depth == 0)
						root = node.Position;

					var key = Key (rows[node.Position]);

					if (previousRoots?.Contains (key) == true && collapsed.Remove (key))
						collapsed.Add (Key (rows[root]));

					if (openRoots.Contains (key))
						keepOpen.Add (root);
				}

				foreach (var node in nodes) {
					if (node.Depth == 0 && node.HasReplies && !keepOpen.Contains (node.Position))
						collapsed.Add (Key (rows[node.Position]));
				}
			}

			var hidden = layout.Nodes.Where (n => collapsed.Contains (Key (rows[n.Position]))).Select (n => n.Position).ToHashSet ();

			return layout.Visible (hidden, indented).Select (n => new ConversationRow (rows[n.Position], n.Depth, n.HasReplies, !hidden.Contains (n.Position)) {
				Members = n.HasReplies && hidden.Contains (n.Position) ? layout.Members (n.Position, indented).Select (i => (IFolderEntry) rows[i]).ToArray () : null
			}).ToList ();
		}
	}
}
