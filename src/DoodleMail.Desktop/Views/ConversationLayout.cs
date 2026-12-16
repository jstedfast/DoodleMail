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
		internal readonly Node[] Nodes;
		readonly int[] indexes;

		ConversationLayout (Node[] nodes)
		{
			Nodes = nodes;
			indexes = new int[nodes.Length];

			for (int i = 0; i < nodes.Length; i++)
				indexes[nodes[i].Position] = i;
		}

		/// <summary>
		/// Locates a backing result position in the fully expanded layout.
		/// </summary>
		internal int Index (int position) => indexes[position];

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
				Envelope = new Envelope { MessageId = entry.MessageId, Subject = entry.Subject == "(no subject)" ? null : entry.Subject },
				References = chain
			};
		}

		/// <summary>
		/// Scans every range in the snapshot independently of viewport requests.
		/// </summary>
		internal static async Task<ConversationLayout> ReadAsync (int count,
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read, CancellationToken cancellationToken)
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

			return await Task.Run (() => Build (summaries, count, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Orders each thread at its earliest member in the requested sort order.
		/// </summary>
		internal static ConversationLayout Build (IEnumerable<MessageSummary> summaries, int count, CancellationToken cancellationToken)
		{
			var stack = new Stack<(MessageThread Thread, int Depth)> ();
			var groups = new (int Start, int Length)[count];
			var nodes = new List<Node> (count);
			var seen = new bool[count];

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
			int offset = 0;

			for (int i = 0; i < count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				var (start, length) = groups[i];

				if (!seen[i]) {
					ordered[offset++] = new Node (i, 0, false);
				} else if (length > 0) {
					nodes.CopyTo (start, ordered, offset, length);
					offset += length;
				}
			}

			return new ConversationLayout (ordered);
		}

		/// <summary>
		/// Returns the display positions remaining after hiding descendants of the collapsed messages.
		/// </summary>
		internal Node[] Visible (HashSet<int> collapsed)
		{
			if (collapsed.Count == 0)
				return Nodes;

			int hiddenBelow = int.MaxValue;
			var visible = new List<Node> ();

			foreach (var node in Nodes) {
				if (node.Depth > hiddenBelow)
					continue;

				visible.Add (node);
				hiddenBelow = collapsed.Contains (node.Position) ? node.Depth : int.MaxValue;
			}

			return visible.ToArray ();
		}
	}
}
