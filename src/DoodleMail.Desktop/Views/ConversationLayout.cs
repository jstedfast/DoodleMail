// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using DoodleMail.Storage;
using MailKit;
using MailKit.Search;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Maps conversation positions to positions in one immutable folder result.
	/// </summary>
	/// <remarks>
	/// Only indexes and depths survive the metadata pass. Rows and MIME bodies are
	/// not retained. Missing memberships keep their slots rather than shifting later messages.
	/// </remarks>
	internal sealed class ConversationLayout
	{
		internal readonly record struct Node (int Position, int Depth, bool HasReplies);
		internal readonly Node[] FlatNodes;
		internal readonly Node[] Nodes;
		readonly int[] flatIndexes;
		readonly int[] indexes;

		ConversationLayout (Node[] nodes, Node[] flat)
		{
			flatIndexes = new int[nodes.Length];
			indexes = new int[nodes.Length];
			FlatNodes = flat;
			Nodes = nodes;

			for (int i = 0; i < nodes.Length; i++) {
				indexes[nodes[i].Position] = i;
				flatIndexes[flat[i].Position] = i;
			}
		}

		/// <summary>
		/// Locates a backing result position in the fully expanded layout.
		/// </summary>
		internal int Index (int position, bool indented = true) => (indented ? indexes : flatIndexes)[position];

		/// <summary>
		/// Copies the threading headers without retaining the display row or loading its body.
		/// </summary>
		internal static MessageSummary Summary (IFolderEntry entry, int index)
		{
			var chain = new MessageIdList ();

			foreach (var reference in entry.ThreadReferences) {
				try {
					chain.Add (reference);
				} catch (ArgumentException) {
					Trace.TraceWarning ("Ignoring malformed reply reference.");
				}
			}

			return new MessageSummary (index) {
				InternalDate = ((IMessageListItem) entry).Received,
				Envelope = new Envelope { MessageId = entry.MessageId, Subject = entry.Subject == "(no subject)" ? null : entry.Subject },
				References = chain
			};
		}

		/// <summary>
		/// Scans every range in the snapshot independently of viewport requests.
		/// </summary>
		internal static async Task<ConversationLayout> ReadAsync (int count,
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read, CancellationToken cancellationToken, bool newestFirst = false)
		{
			var summaries = new List<MessageSummary> ();

			for (int start = 0; start < count;) {
				cancellationToken.ThrowIfCancellationRequested ();

				int length = Math.Min (256, count - start);
				var rows = await read (start, length, cancellationToken);

				await Task.Run (() => {
					for (int i = start; i < start + length; i++) {
						cancellationToken.ThrowIfCancellationRequested ();

						if (rows.TryGetValue (i, out var row))
							summaries.Add (Summary ((IFolderEntry) row, i));
					}
				}, cancellationToken);

				start += length;
			}

			return await Task.Run (() => Build (summaries, count, cancellationToken, newestFirst), cancellationToken);
		}

		/// <summary>
		/// Orders each thread at its earliest member in the requested sort order.
		/// </summary>
		internal static ConversationLayout Build (IEnumerable<MessageSummary> summaries, int count, CancellationToken cancellationToken, bool newestFirst)
		{
			var stack = new Stack<(MessageThread Thread, int Depth)> ();
			var groups = new (int Start, int Length)[count];
			var nodes = new List<Node> (count);
			var seen = new bool[count];
			var received = new DateTimeOffset?[count];
			var replyOrder = Comparer<Node>.Create ((a, b) => {
				int order = Nullable.Compare (received[a.Position], received[b.Position]);

				return order == 0 ? a.Position.CompareTo (b.Position) : newestFirst ? -order : order;
			});

			foreach (var root in summaries.Thread (ThreadingAlgorithm.References, [OrderBy.ReverseIndex])) {
				int first = count, start = nodes.Count;

				stack.Push ((root, 0));

				while (stack.TryPop (out var next)) {
					cancellationToken.ThrowIfCancellationRequested ();

					var (thread, depth) = next;

					if (thread.Message is { } message) {
						int pos = message.Index;

						if (seen[pos])
							continue;

						seen[pos] = true;
						received[pos] = message.InternalDate;
						first = Math.Min (first, pos);
						nodes.Add (new Node (pos, depth++, thread.Children.Count > 0));
					}

					for (int i = thread.Children.Count - 1; i >= 0; i--)
						stack.Push ((thread.Children[i], depth));
				}

				if (first < count)
					groups[first] = (start, nodes.Count - start);
			}

			var ordered = new Node[count];
			var flat = new Node[count];
			int offset = 0;

			for (int i = 0; i < count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				var (start, length) = groups[i];

				if (!seen[i]) {
					flat[offset] = ordered[offset] = new Node (i, 0, false);
					offset++;
				} else if (length > 0) {
					nodes.CopyTo (start, ordered, offset, length);

					// A missing reference can leave several top-level messages under a dummy root.
					// Use the earliest of those as the visible parent, never a nested reply.
					int parent = start;

					for (int j = start + 1; j < start + length; j++) {
						if (nodes[j].Depth != 0)
							continue;

						int order = Nullable.Compare (received[nodes[j].Position], received[nodes[parent].Position]);

						if (order < 0 || (order == 0 && nodes[j].Position < nodes[parent].Position))
							parent = j;
					}

					flat[offset] = new Node (nodes[parent].Position, 0, length > 1);

					int child = offset + 1;

					for (int j = start; j < start + length; j++) {
						if (j != parent)
							flat[child++] = new Node (nodes[j].Position, 1, false);
					}

					if (length > 2)
						Array.Sort (flat, offset + 1, length - 1, replyOrder);

					offset += length;
				}
			}

			return new ConversationLayout (ordered, flat);
		}

		/// <summary>
		/// Returns the display positions remaining after hiding descendants of the collapsed messages.
		/// </summary>
		internal Node[] Visible (HashSet<int> collapsed, bool indented = true)
		{
			var nodes = indented ? Nodes : FlatNodes;

			if (collapsed.Count == 0)
				return nodes;

			int hiddenBelow = int.MaxValue;
			var visible = new List<Node> ();

			foreach (var node in nodes) {
				if (node.Depth > hiddenBelow)
					continue;

				visible.Add (node);
				hiddenBelow = collapsed.Contains (node.Position) ? node.Depth : int.MaxValue;
			}

			return visible.ToArray ();
		}
	}
}
