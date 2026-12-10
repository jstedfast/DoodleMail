// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Windows;
using DoodleMail.Storage;
using MailKit;
using MailKit.Search;
using MimeKit;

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
		/// Gets the visibility of the reply toggle.
		/// </summary>
		/// <remarks>
		/// Leaves keep the space occupied by a parent's disclosure button.
		/// </remarks>
		/// <value>Visible for parents; hidden for leaves to preserve alignment.</value>
		public Visibility Disclosure {
			get {
				return HasReplies ? Visibility.Visible : Visibility.Hidden;
			}
		}

		/// <summary>
		/// Gets the glyph for the reply toggle.
		/// </summary>
		/// <remarks>
		/// The direction reflects whether replies are currently expanded, not whether this message is read.
		/// </remarks>
		/// <value>A down-pointing triangle when expanded, otherwise a right-pointing triangle.</value>
		public string Arrow {
			get {
				return Expanded ? "\u25be" : "\u25b8";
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
		/// <remarks>
		/// Collapsing a branch does not aggregate the unread state of its descendants.
		/// </remarks>
		/// <value>True if this message is unread, regardless of its replies.</value>
		public bool Unread {
			get {
				return ((IFolderEntry) Message).Unread;
			}
		}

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
		/// <returns>The visible rows in conversation order with depth and disclosure state.</returns>
		internal static List<ConversationRow> Build (object[] rows, HashSet<(Guid Id, long Uid)> collapsed)
		{
			var summaries = rows.Select ((row, index) => {
				var entry = (IFolderEntry) row;
				var chain = new MessageIdList ();

				foreach (var reference in entry.ThreadReferences) {
					try {
						chain.Add (reference);
					}
					catch (ArgumentException) {
						Trace.TraceWarning ("Ignoring malformed reply reference.");
					}
				}

				return new MessageSummary (index) {
					Envelope = new Envelope { MessageId = entry.MessageId, Subject = entry.Subject == "(no subject)" ? null : entry.Subject },
					References = chain
				};
			});
			var groups = new List<(int Newest, List<ConversationRow> Visible)> ();
			var seen = new HashSet<int> ();

			foreach (var root in summaries.Thread (ThreadingAlgorithm.References, [OrderBy.ReverseIndex])) {
				var group = new List<ConversationRow> ();
				int newest = int.MaxValue;
				var todo = new Stack<(MessageThread Thread, int Depth, bool Visible)> ();
				todo.Push ((root, 0, true));

				while (todo.TryPop (out var next)) {
					var (thread, depth, visible) = next;

					if (thread.Message is { } message) {
						int index = message.Index;

						if (!seen.Add (index))
							continue;

						newest = Math.Min (newest, index);
						bool expanded = !collapsed.Contains (Key (rows[index]));

						if (visible)
							group.Add (new ConversationRow (rows[index], depth, thread.Children.Count > 0, expanded));

						visible &= expanded;
						depth++;
					}

					for (int i = thread.Children.Count - 1; i >= 0; i--)
						todo.Push ((thread.Children[i], depth, visible));
				}

				groups.Add ((newest, group));
			}

			// Malformed reference cycles must never make a message disappear.
			for (int i = 0; i < rows.Length; i++)
				if (!seen.Contains (i))
					groups.Add ((i, [new ConversationRow (rows[i], 0, false, false)]));

			return groups.OrderBy (g => g.Newest).SelectMany (g => g.Visible).ToList ();
		}
	}
}
