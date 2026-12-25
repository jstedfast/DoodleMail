// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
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
		internal enum Field { Accounts, Senders, Attachments, Folders, Dates }

		/// <summary>
		/// Identifies a refinement. Account and folder labels need not be unique across accounts.
		/// </summary>
		internal readonly record struct Choice (Field Field, string Label, Guid? Account = null, string? Group = null, ReceivedRange? Range = null);

		/// <summary>
		/// An inclusive interval of local receipt days. The parent restores the previous drill-down step.
		/// </summary>
		internal sealed record ReceivedRange (DateOnly Start, DateOnly End, Choice? Parent);

		/// <summary>
		/// Holds the metadata shared by hits from one mailbox.
		/// </summary>
		internal sealed record Source (Choice Account, Choice Folder);

		/// <summary>
		/// Describes a result without retaining the summary, body structure or attachment names.
		/// </summary>
		internal sealed record Row (Source Source, string? Sender, string[] Types, DateOnly? Received = null);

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
		/// Reads only indexed fields for the matching local UIDs. Each membership keeps its own
		/// receipt day even when the sender and attachment types are shared.
		/// </summary>
		internal static Row[] ReadLocal (LocalStore store, long mailbox, Source source, IReadOnlyList<long> uids, CancellationToken token)
		{
			var rows = new Row[uids.Count];

			for (int start = 0; start < rows.Length; start += 2048) {
				token.ThrowIfCancellationRequested ();

				var batch = new long[Math.Min (2048, rows.Length - start)];

				for (int i = 0; i < batch.Length; i++)
					batch[i] = uids[start + i];

				foreach (var (positions, sender, names, ticks) in store.ReadDatedSearchDetails (mailbox, batch, token)) {
					var types = AttachmentTypes (names);

					for (int i = 0; i < positions.Length; i++) {
						var received = new DateTimeOffset (ticks[i], TimeSpan.Zero);

						rows[start + positions[i]] = new Row (source, sender, types, ReceivedDay (received));
					}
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
					rows[hit.ResultIndex] = new Row (source, hit.Summary.Envelope?.From.ToString (), CachedTypes (hit.Summary), ReceivedDay (hit.Summary.InternalDate));
			}

			return rows;
		}

		/// <summary>
		/// Gets the local calendar day displayed in the message list, without substituting a sent date.
		/// </summary>
		internal static DateOnly? ReceivedDay (DateTimeOffset? received)
		{
			return received.HasValue ? DateOnly.FromDateTime (received.Value.LocalDateTime) : null;
		}

		/// <summary>
		/// Creates one date filter covering both endpoints, optionally within a broader selection.
		/// </summary>
		internal static Choice DateChoice (DateOnly start, DateOnly end, Choice? parent = null)
		{
			if (end < start)
				throw new ArgumentOutOfRangeException (nameof (end));

			string label;

			if (start == end)
				label = start.ToString ("d");
			else if (start.Year == end.Year && start.DayOfYear == 1 && end is { Month: 12, Day: 31 })
				label = start.Year.ToString (CultureInfo.CurrentCulture);
			else if (start.Year == end.Year && start.Month == end.Month && start.Day == 1 && end.Day == DateTime.DaysInMonth (end.Year, end.Month))
				label = start.ToString ("Y");
			else
				label = $"{start:d} \u2013 {end:d}";

			return new Choice (Field.Dates, label, Range: new ReceivedRange (start, end, parent));
		}

		static int WeekStart (DateOnly day, DayOfWeek first)
		{
			return day.Day - ((int) day.DayOfWeek - (int) first + 7) % 7;
		}

		static (DateOnly Start, DateOnly End) DateBucket (DateOnly day, DateOnly first, DateOnly last, DayOfWeek weekStart)
		{
			if (first.Year != last.Year)
				return (new DateOnly (day.Year, 1, 1), new DateOnly (day.Year, 12, 31));

			int length = DateTime.DaysInMonth (day.Year, day.Month);

			if (first.Month != last.Month)
				return (new DateOnly (day.Year, day.Month, 1), new DateOnly (day.Year, day.Month, length));

			if (WeekStart (first, weekStart) == WeekStart (last, weekStart))
				return (day, day);

			// Clip partial weeks so a choice never reaches into a neighboring month.
			int start = WeekStart (day, weekStart);

			return (new DateOnly (day.Year, day.Month, Math.Max (1, start)), new DateOnly (day.Year, day.Month, Math.Min (length, start + 6)));
		}

		static IEnumerable<KeyValuePair<Choice, int>> DateChoices (Dictionary<DateOnly, int> days, int unknown, Choice? parent)
		{
			if (parent?.Range is { } range && range.Start == range.End)
				yield break;

			if (days.Count > 0) {
				var first = days.Keys.Min ();
				var last = days.Keys.Max ();
				var weekStart = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
				var groups = days.GroupBy (pair => DateBucket (pair.Key, first, last, weekStart));

				foreach (var group in groups.OrderByDescending (group => group.Key.Start)) {
					var (start, end) = group.Key;

					if (parent?.Range is { } bounds) {
						start = start < bounds.Start ? bounds.Start : start;
						end = end > bounds.End ? bounds.End : end;
					}

					yield return new KeyValuePair<Choice, int> (DateChoice (start, end, parent), group.Sum (pair => pair.Value));
				}
			}

			if (unknown > 0 && parent == null)
				yield return new KeyValuePair<Choice, int> (new Choice (Field.Dates, "Not cached"), unknown);
		}

		/// <summary>
		/// Applies OR within a checkbox group and AND between groups. Checkbox counts ignore
		/// that group's selections; date choices subdivide the one active receipt range.
		/// </summary>
		internal static Result Apply (Row[] rows, HashSet<Choice> selected, bool count, CancellationToken token)
		{
			var fields = selected.Select (choice => choice.Field).ToHashSet ();
			var date = selected.SingleOrDefault (choice => choice.Field == Field.Dates);
			var days = new Dictionary<DateOnly, int> ();
			int unknownDates = 0;
			var counts = new Dictionary<Choice, int> ();
			var senderAccounts = new Dictionary<string, Guid?> ();
			var positions = selected.Count == 0 ? null : new List<int> ();
			bool partial = false;

			foreach (var choice in selected) {
				if (choice.Field != Field.Dates)
					counts.TryAdd (choice, 0);
			}

			for (int i = 0; i < rows.Length; i++) {
				token.ThrowIfCancellationRequested ();

				var row = rows[i];
				var sender = new Choice (Field.Senders, row.Sender == null ? "Not cached" : row.Sender.Length == 0 ? "No sender" : row.Sender);
				bool received = date.Field != Field.Dates || (date.Range is { } range ?
					row.Received >= range.Start && row.Received <= range.End : row.Received == null);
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

				if (received && account && folder && from && attachment) {
					positions?.Add (i);

					if (count) {
						if (row.Received is { } day)
							days[day] = days.GetValueOrDefault (day) + 1;
						else
							unknownDates++;
					}
				}

				if (!count)
					continue;

				partial |= row.Sender == null || row.Types == Unknown || row.Received == null;
				Add (counts, row.Source.Account, received && folder && from && attachment);
				Add (counts, row.Source.Folder, received && account && from && attachment);
				Add (counts, sender, received && account && folder && attachment);

				if (received && account && folder && attachment && row.Sender is { Length: > 0 } header) {
					var id = row.Source.Account.Account;

					if (!senderAccounts.TryGetValue (header, out var previous))
						senderAccounts.Add (header, id);
					else if (previous.HasValue && previous != id)
						senderAccounts[header] = null;
				}

				foreach (var type in row.Types)
					Add (counts, new Choice (Field.Attachments, type), received && account && folder && from);
			}

			token.ThrowIfCancellationRequested ();

			// Keep selected choices on the first page, even when their count drops to zero.
			var groups = counts.GroupBy (pair => pair.Key.Field).ToDictionary (group => group.Key,
				group => group.OrderByDescending (pair => selected.Contains (pair.Key)).ThenByDescending (pair => pair.Value)
					.ThenBy (pair => pair.Key.Label, StringComparer.CurrentCultureIgnoreCase).ToArray ());

			if (count)
				groups[Field.Dates] = DateChoices (days, unknownDates, date.Field == Field.Dates ? date : null).ToArray ();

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
