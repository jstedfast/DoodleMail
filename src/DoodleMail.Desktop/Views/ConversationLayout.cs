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
		/// Keeps known branches in their chosen state while folding newly discovered conversations.
		/// If two conversations merge, a collapsed root takes precedence.
		/// </summary>
		internal HashSet<int> UpdatedFolds (ConversationLayout? previous, HashSet<int> collapsed, bool indented)
		{
			var folds = new HashSet<int> ();
			var openRoots = new HashSet<int> ();
			var nodes = indented ? Nodes : FlatNodes;
			int root = 0;

			foreach (var node in nodes) {
				if (node.Depth == 0)
					root = node.Position;

				if (previous == null || node.Position >= previous.Nodes.Length)
					continue;

				var old = (indented ? previous.Nodes : previous.FlatNodes)[previous.Index (node.Position, indented)];

				if (collapsed.Contains (node.Position))
					folds.Add (old.Depth == 0 ? root : node.Position);
				else if (old.Depth == 0 && old.HasReplies)
					openRoots.Add (root);
			}

			foreach (var node in nodes) {
				if (node.Depth == 0 && node.HasReplies && !openRoots.Contains (node.Position))
					folds.Add (node.Position);
			}

			return folds;
		}

		/// <summary>
		/// Restores a selection on its visible representative without opening a folded ancestor.
		/// Unscanned positions keep their provisional slots.
		/// </summary>
		internal int VisibleRepresentative (HashSet<int> folds, int position, bool indented)
		{
			if (position >= Nodes.Length || folds.Count == 0)
				return position;

			var nodes = indented ? Nodes : FlatNodes;
			int at = Index (position, indented), depth = nodes[at].Depth;

			for (int i = at - 1; depth > 0 && i >= 0; i--) {
				if (nodes[i].Depth >= depth)
					continue;

				depth = nodes[i].Depth;

				if (folds.Contains (nodes[i].Position))
					position = nodes[i].Position;
			}

			return position;
		}

		/// <summary>
		/// Maps a visible index through the threaded prefix. Unscanned rows follow it in backing order.
		/// </summary>
		internal Node NodeAt (Node[] visible, int index) => index < visible.Length ? visible[index] : new Node (Nodes.Length + (index - visible.Length), 0, false);

		/// <summary>
		/// Finds a backing position in the visible prefix or unscanned tail; hidden replies have no index.
		/// </summary>
		internal int VisibleIndex (Node[] visible, int position, bool indented) => position >= Nodes.Length ? visible.Length + (position - Nodes.Length) :
			visible.Length == Nodes.Length ? Index (position, indented) : Array.FindIndex (visible, n => n.Position == position);

		/// <summary>
		/// Opens ancestors of a backing position to keep a selected message visible when new replies join its thread.
		/// </summary>
		internal void Reveal (HashSet<int> collapsed, int position, bool indented)
		{
			if (collapsed.Count == 0 || position >= Nodes.Length)
				return;

			var full = indented ? Nodes : FlatNodes;
			int at = Index (position, indented);
			int depth = full[at].Depth;

			for (int i = at - 1; depth > 0 && i >= 0; i--) {
				if (full[i].Depth < depth) {
					collapsed.Remove (full[i].Position);
					depth = full[i].Depth;
				}
			}
		}

		/// <summary>
		/// Enumerates the backing positions represented by a collapsed row, including the row itself.
		/// </summary>
		internal IEnumerable<int> Members (int position, bool indented)
		{
			var nodes = indented ? Nodes : FlatNodes;
			int index = Index (position, indented);
			int depth = nodes[index].Depth;

			yield return position;

			for (int i = index + 1; i < nodes.Length && nodes[i].Depth > depth; i++)
				yield return nodes[i].Position;
		}

		/// <summary>
		/// Reads summaries for a single branch from its original snapshot, batching adjacent positions.
		/// </summary>
		internal async Task<List<IFolderEntry>> ReadMembersAsync (int position, bool indented,
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read, CancellationToken cancellationToken)
		{
			var positions = Members (position, indented).Order ().ToArray ();
			var rows = new List<IFolderEntry> (positions.Length);

			for (int i = 0; i < positions.Length;) {
				int start = i++;

				while (i < positions.Length && positions[i] == positions[i - 1] + 1 && i - start < 256)
					i++;

				cancellationToken.ThrowIfCancellationRequested ();

				var page = await read (positions[start], i - start, cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				for (int j = start; j < i; j++) {
					if (!page.TryGetValue (positions[j], out var member))
						throw new InvalidOperationException ("The conversation changed. Refresh the folder to read it.");

					rows.Add ((IFolderEntry) member);
				}
			}

			return rows;
		}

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
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read, CancellationToken cancellationToken, bool newestFirst = false,
			Func<ConversationLayout, Task>? publishPrefix = null, IReadOnlyList<MessageSummary>? initial = null)
		{
			var summaries = initial == null ? new List<MessageSummary> () : new List<MessageSummary> (initial);
			long nextPrefix = 1024;

			for (int start = summaries.Count; start < count;) {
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

				if (publishPrefix != null && start >= nextPrefix && start < count) {
					var prefix = await Task.Run (() => Build (summaries, start, cancellationToken, newestFirst), cancellationToken);

					cancellationToken.ThrowIfCancellationRequested ();

					await publishPrefix (prefix);
					nextPrefix *= 4;
				}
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
