// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Text.Json;
using DoodleMail.Desktop;
using MailKit;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	/// <summary>
	/// One membership in a fixed folder result. Position is absolute, not a UID or a page offset.
	/// </summary>
	/// <remarks>
	/// Null references mean unknown; an empty array means checked with no usable chain.
	/// The archive already folds a fallback parent into its stored chain.
	/// </remarks>
	internal readonly record struct ThreadRow<TKey> (int Position, TKey Key, UniqueId Uid, ConversationStatus Status,
		string? MessageId, string? Subject, string[]? References, string? InReplyTo, DateTimeOffset? Received, string? ThreadId)
	{
		/// <summary>
		/// Adapts only the grouping fields to MailKit, leaving the source coverage unchanged.
		/// </summary>
		internal MessageSummary Summary (int folderOffset)
		{
			var chain = new MessageIdList ();

			if (References is { Length: > 0 })
				chain.AddRange (References);
			else if (InReplyTo != null)
				chain.Add (InReplyTo);

			return new MessageSummary (folderOffset + Position) {
				Envelope = new Envelope { MessageId = MessageId, Subject = Subject },
				References = chain,
				InternalDate = Received,
				ThreadId = ThreadId
			};
		}
	}

	/// <summary>
	/// Supplies thread metadata in the order of one captured result, independent of the backing store.
	/// </summary>
	internal interface IThreadSnapshot<TKey>
	{
		/// <summary>
		/// Gets the original result length, including positions whose memberships have disappeared.
		/// </summary>
		int Count { get; }

		/// <summary>
		/// Reads surviving positions in the requested range without shifting rows across gaps.
		/// </summary>
		IEnumerable<ThreadRow<TKey>> Read (int start, int length, CancellationToken token);
	}

	/// <summary>
	/// Joins a page of captured UIDs to a narrow projection in a caller-owned SQLite read transaction.
	/// </summary>
	internal abstract class SqliteThreadSnapshot<TKey> : IThreadSnapshot<TKey>
	{
		readonly SqliteTransaction transaction;
		readonly long[] uids;
		readonly object folder;
		readonly uint validity;

		/// <summary>
		/// Captures the result order and mailbox generation for all subsequent batches.
		/// </summary>
		protected SqliteThreadSnapshot (SqliteTransaction transaction, object folder, uint validity, IEnumerable<long> uids)
		{
			this.transaction = transaction;
			this.folder = folder;
			this.validity = validity;
			this.uids = uids.ToArray ();
		}

		/// <summary>
		/// Gets the result length before any gaps in the backing data.
		/// </summary>
		public int Count => uids.Length;

		/// <summary>
		/// Gets the page-driven lookup, returning the zero-based page ordinal in column zero.
		/// </summary>
		protected abstract string Query { get; }

		/// <summary>
		/// Extracts a detached row with its absolute result position and generation-qualified UID.
		/// </summary>
		protected abstract ThreadRow<TKey> Project (SqliteDataReader reader, int position, UniqueId uid);

		/// <summary>
		/// Resolves one batch by folder, generation and UID, using the input ordinal even after a missing row.
		/// </summary>
		public IEnumerable<ThreadRow<TKey>> Read (int start, int length, CancellationToken token)
		{
			token.ThrowIfCancellationRequested ();
			using var cmd = transaction.Connection!.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = Query;
			cmd.Parameters.AddWithValue ("$folder", folder);
			cmd.Parameters.AddWithValue ("$validity", validity);
			cmd.Parameters.AddWithValue ("$uids", JsonSerializer.Serialize (new ArraySegment<long> (uids, start, length)));

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				token.ThrowIfCancellationRequested ();
				int position = start + reader.GetInt32 (0);

				yield return Project (reader, position, new UniqueId (validity, checked((uint) uids[position])));
			}
		}

		/// <summary>
		/// Reads ordered message identifiers from a known, non-null chain.
		/// </summary>
		protected static string[] DecodeChain (string json)
		{
			return JsonSerializer.Deserialize<string[]> (json) ?? throw new InvalidDataException ("Invalid thread references.");
		}
	}

	/// <summary>
	/// Times the same three-folder workload for the archive and the IMAP cache.
	/// </summary>
	internal static class ThreadSnapshotBenchmark
	{
		/// <summary>
		/// Measures provisional and complete layouts, then expands one Sent reply across the captured memberships.
		/// </summary>
		/// <remarks>
		/// These benchmark inventories are complete. Refuse to build an account search index over gaps.
		/// The display layout can use partial rows and the original count independently.
		/// </remarks>
		internal static (ThreadRow<TKey>[] Rows, ConversationLayout Layout) Measure<TKey> (string label,
			IReadOnlyList<IThreadSnapshot<TKey>> folders, ConversationStatus expectedReplies, CancellationToken token) where TKey : notnull
		{
			int count = folders[0].Count;
			var rows = new ThreadRow<TKey>[folders.Sum (folder => folder.Count)];
			var summaries = new List<List<MessageSummary>> ();
			var status = new ConversationLayout.StatusIndex (count);
			int offset = 0;
			var read = Stopwatch.StartNew ();

			foreach (var folder in folders) {
				var messages = new List<MessageSummary> (folder.Count);

				for (int start = 0; start < folder.Count; start += 200) {
					int length = Math.Min (200, folder.Count - start);

					foreach (var row in folder.Read (start, length, token)) {
						if (row.Position != messages.Count || row.References == null)
							throw new InvalidDataException ("Incomplete thread inventory or unknown References.");

						rows[offset + row.Position] = row;
						messages.Add (row.Summary (offset));
						if (offset == 0)
							status.Observe (row.Position, row.Uid, row.Status);
					}

					if (messages.Count != start + length)
						throw new InvalidDataException ("Missing membership in a complete benchmark page.");

					if (offset == 0 && start == 0) {
						read.Stop ();
						var fold = Stopwatch.StartNew ();
						var prefix = ConversationLayout.Build (messages, length, token, newestFirst: true);
						var visible = prefix.Visible (prefix.UpdatedFolds (null, [], true));
						fold.Stop ();

						TestContext.Progress.WriteLine ($"{label}: first 50 roots {(read.Elapsed + fold.Elapsed).TotalMilliseconds:F2} ms " +
							$"(read {read.Elapsed.TotalMilliseconds:F2}, fold {fold.Elapsed.TotalMilliseconds:F2})");
						Assert.That (visible, Has.Length.EqualTo (50));
						Assert.That (status.Replies (prefix, 0, true), Is.EqualTo (expectedReplies));
						read.Start ();
					}
				}

				offset += folder.Count;
				summaries.Add (messages);
			}
			read.Stop ();

			var timer = Stopwatch.StartNew ();
			var layout = ConversationLayout.Build (summaries[0], count, token, newestFirst: true);
			var build = timer.Elapsed;

			timer.Restart ();
			var keys = rows.Select (row => row.Key).ToArray ();
			var threads = ConversationLayout.AccountThreads (summaries, token);
			var index = new MailThreadIndex<TKey> (keys, threads, token);
			var grouping = timer.Elapsed;

			timer.Restart ();
			var hits = index.Expand ([keys[^1]], token);
			timer.Stop ();
			TestContext.Progress.WriteLine ($"{label}: read + project {read.Elapsed.TotalMilliseconds:F2} ms, " +
				$"Inbox layout {build.TotalMilliseconds:F2} ms, account grouping {grouping.TotalMilliseconds:F2} ms, " +
				$"expand Sent {timer.Elapsed.TotalMilliseconds:F2} ms");

			Assert.That (hits, Is.EquivalentTo (keys.Take (4).Append (keys[^2]).Append (keys[^1])));
			Assert.That (rows[0].Status, Is.EqualTo (ConversationStatus.Unread));
			Assert.That (rows[^2].Status, Is.EqualTo (ConversationStatus.None));
			Assert.That (layout.Nodes.Count (node => node.Depth == 0), Is.EqualTo (count / 4));
			Assert.That (status.Replies (layout, 0, false), Is.EqualTo (expectedReplies));
			return (rows, layout);
		}
	}
}
