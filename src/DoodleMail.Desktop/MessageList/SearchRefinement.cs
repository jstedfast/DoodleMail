// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Counts matching memberships independently of paging, display order and conversation grouping.
	/// </summary>
	internal static class SearchRefinement
	{
		/// <summary>
		/// Identifies one group of alternative choices in the refinement pane.
		/// </summary>
		internal enum Field { Accounts, Senders, Attachments, Folders }

		/// <summary>
		/// Identifies a refinement. Account and folder labels need not be unique across accounts.
		/// </summary>
		internal readonly record struct Choice (Field Field, string Label, Guid? Account = null, string? Group = null);

		/// <summary>
		/// Holds the metadata shared by hits from one mailbox.
		/// </summary>
		internal sealed record Source (Choice Account, Choice Folder);

		/// <summary>
		/// Describes a result without retaining the summary, body structure or attachment names.
		/// </summary>
		internal sealed record Row (Source Source, string? Sender, string[] Types);

		/// <summary>
		/// Holds matching positions in original snapshot order and the counts for the next choice.
		/// A null position list retains the entire snapshot.
		/// </summary>
		/// <remarks>
		/// A sender can span accounts. Only use an account's photo permissions when it alone
		/// contributes to the sender's contextual count.
		/// </remarks>
		internal sealed record Result (List<int>? Positions, Dictionary<Field, KeyValuePair<Choice, int>[]> Groups,
			Dictionary<string, Guid?> SenderAccounts, bool Partial);

		static readonly string[] Unknown = ["Not cached"];
		static readonly string[] None = ["No attachments"];

		/// <summary>
		/// Classifies each distinct final extension once per message. A missing structure is not
		/// evidence of a message without attachments.
		/// </summary>
		internal static string[] AttachmentTypes (IEnumerable<string?>? names)
		{
			if (names == null)
				return Unknown;

			HashSet<string>? types = null;

			foreach (var name in names) {
				int dot = name?.LastIndexOf ('.') ?? -1;
				var type = name == null || dot < 0 || dot == name.Length - 1 ? "Other" : name[(dot + 1)..].ToUpperInvariant ();

				types ??= new HashSet<string> (StringComparer.Ordinal);
				types.Add (type);
			}

			return types?.ToArray () ?? None;
		}

		/// <summary>
		/// Uses only the structure already present in the offline summary.
		/// </summary>
		internal static string[] CachedTypes (IMessageSummary summary)
		{
			return summary.Body == null ? Unknown : AttachmentTypes (summary.Attachments.Select (part => part.FileName));
		}

		/// <summary>
		/// Reads only indexed fields for the matching local UIDs. Shared groups retain one row
		/// per distinct combination, while each membership still contributes to the count.
		/// </summary>
		internal static Row[] ReadLocal (LocalStore store, long mailbox, Source source, IReadOnlyList<long> uids, CancellationToken token)
		{
			var rows = new Row[uids.Count];

			for (int start = 0; start < rows.Length; start += 2048) {
				token.ThrowIfCancellationRequested ();

				var batch = new long[Math.Min (2048, rows.Length - start)];

				for (int i = 0; i < batch.Length; i++)
					batch[i] = uids[start + i];

				foreach (var (positions, sender, names) in store.ReadSearchDetails (mailbox, batch, token)) {
					var row = new Row (source, sender, AttachmentTypes (names));

					foreach (int position in positions)
						rows[start + position] = row;
				}
			}

			if (Array.IndexOf (rows, null) >= 0)
				throw new InvalidOperationException ("The folder changed. Refresh the search to update the filters.");

			return rows;
		}

		/// <summary>
		/// Reads cached summaries in bounded pages, preserving holes at their exact result positions.
		/// </summary>
		/// <remarks>
		/// The caller owns the cache. No server connection is needed, even for a completely cold result.
		/// </remarks>
		internal static Row[] ReadSnapshot (OfflineImapAccount cache, OfflineImapQuerySnapshot snapshot, Source source, CancellationToken token)
		{
			var rows = new Row[snapshot.Count];
			var missing = new Row (source, null, Unknown);

			Array.Fill (rows, missing);

			for (int start = 0; start < rows.Length; start += OfflineImapAccount.SummaryFetchBatchSize) {
				token.ThrowIfCancellationRequested ();

				var page = snapshot.GetCachedPage (cache, start, Math.Min (rows.Length - start, OfflineImapAccount.SummaryFetchBatchSize), token);

				foreach (var hit in page.Rows)
					rows[hit.ResultIndex] = new Row (source, hit.Summary.Envelope?.From.ToString (), CachedTypes (hit.Summary));
			}

			return rows;
		}

		/// <summary>
		/// Applies OR within a group and AND between groups, ignoring each group's own selections
		/// when computing its counts. Zero-count options remain available for deselection.
		/// </summary>
		internal static Result Apply (Row[] rows, HashSet<Choice> selected, bool count, CancellationToken token)
		{
			var fields = selected.Select (choice => choice.Field).ToHashSet ();
			var counts = new Dictionary<Choice, int> ();
			var senderAccounts = new Dictionary<string, Guid?> ();
			var positions = selected.Count == 0 ? null : new List<int> ();
			bool partial = false;

			foreach (var choice in selected)
				counts.TryAdd (choice, 0);

			for (int i = 0; i < rows.Length; i++) {
				token.ThrowIfCancellationRequested ();

				var row = rows[i];
				var sender = new Choice (Field.Senders, row.Sender == null ? "Not cached" : row.Sender.Length == 0 ? "No sender" : row.Sender);
				bool account = !fields.Contains (Field.Accounts) || selected.Contains (row.Source.Account);
				bool folder = !fields.Contains (Field.Folders) || selected.Contains (row.Source.Folder);
				bool from = !fields.Contains (Field.Senders) || selected.Contains (sender);
				bool attachment = !fields.Contains (Field.Attachments);

				if (!attachment) {
					foreach (var type in row.Types) {
						if (selected.Contains (new Choice (Field.Attachments, type))) {
							attachment = true;
							break;
						}
					}
				}

				if (account && folder && from && attachment)
					positions?.Add (i);

				if (!count)
					continue;

				partial |= row.Sender == null || row.Types == Unknown;
				Add (counts, row.Source.Account, folder && from && attachment);
				Add (counts, row.Source.Folder, account && from && attachment);
				Add (counts, sender, account && folder && attachment);

				if (account && folder && attachment && row.Sender is { Length: > 0 } header) {
					var id = row.Source.Account.Account;

					if (!senderAccounts.TryGetValue (header, out var previous))
						senderAccounts.Add (header, id);
					else if (previous.HasValue && previous != id)
						senderAccounts[header] = null;
				}

				foreach (var type in row.Types)
					Add (counts, new Choice (Field.Attachments, type), account && folder && from);
			}

			token.ThrowIfCancellationRequested ();

			// Keep selected choices on the first page, even when their count drops to zero.
			var groups = counts.GroupBy (pair => pair.Key.Field).ToDictionary (group => group.Key,
				group => group.OrderByDescending (pair => selected.Contains (pair.Key)).ThenByDescending (pair => pair.Value)
					.ThenBy (pair => pair.Key.Label, StringComparer.CurrentCultureIgnoreCase).ToArray ());

			return new Result (positions, groups, senderAccounts, partial);
		}

		static void Add (Dictionary<Choice, int> counts, Choice choice, bool matches)
		{
			if (matches)
				counts[choice] = counts.GetValueOrDefault (choice) + 1;
			else
				counts.TryAdd (choice, 0);
		}
	}
}
