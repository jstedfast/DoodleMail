// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Runtime.InteropServices;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Counts matching memberships independently of paging, display order and conversation grouping.
	/// </summary>
	internal static class SearchRefinement
	{
		/// <summary>
		/// Identifies one group of alternative choices in the refinement pane.
		/// </summary>
		internal enum Field
		{
			Accounts, Senders, Attachments, Folders, Dates, Status, Domains, AddressedTo,
			Recipients, Size, Lists, Categories, Importance, Security, Contacts
		}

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
		internal sealed record Source (Choice Account, Choice Folder, People? People = null);

		/// <summary>
		/// Captures the owning account's sending aliases and cached address books for one search.
		/// </summary>
		internal sealed record People (IReadOnlySet<string> Identities, IReadOnlySet<string> Local, IReadOnlySet<string>? Contacts);

		/// <summary>
		/// Describes the roles of the account's addresses in a message. A sender can also be a recipient.
		/// </summary>
		[Flags]
		internal enum Role { None = 0, OnlyMe = 1, MeAndOthers = 2, Cc = 4, Sender = 8 }

		/// <summary>
		/// Describes a result without retaining the summary, body structure or attachment names.
		/// </summary>
		internal sealed record Row (Source Source, string? Sender, string[] Types, DateOnly? Received = null,
			bool? Seen = null, bool? Flagged = null, bool? Answered = null, long? Size = null, int? Importance = null,
			string? ListId = null, string? Protection = null, string[]? Domains = null, bool? Known = null,
			string[]? Recipients = null, Role? Roles = null);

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

		const string Missing = "Not cached";
		static readonly string[] Unknown = [Missing];
		static readonly string[] None = ["No attachments"];

		/// <summary>
		/// Maps an extension to its drill-down group without treating missing structure as an attachment.
		/// </summary>
		internal static string Category (string type)
		{
			return type switch {
				Missing or "No attachments" => type,
				"PDF" or "DOC" or "DOCX" or "DOCM" or "ODT" or "RTF" or "TXT" or "MD" or "PAGES" or
					"PPT" or "PPTX" or "ODP" or "KEY" or "EPUB" => "Documents",
				"JPG" or "JPEG" or "PNG" or "WEBP" or "GIF" or "TIFF" or "TIF" or "BMP" or "SVG" or
					"HEIC" or "HEIF" or "AVIF" => "Images",
				"XLS" or "XLSX" or "XLSM" or "ODS" or "CSV" or "TSV" or "NUMBERS" => "Spreadsheets",
				"ZIP" or "GZ" or "TGZ" or "TAR" or "7Z" or "RAR" or "XZ" or "BZ2" or "ZST" => "Archives",
				"MP3" or "M4A" or "FLAC" or "OGG" or "WAV" or "AAC" or "WMA" or "OPUS" => "Audio",
				"MP4" or "MOV" or "MKV" or "AVI" or "M4V" or "WEBM" or "WMV" or "MPG" or "MPEG" => "Video",
				_ => "Other files"
			};
		}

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
		/// Classifies the replica's named attachments, preserving an unnamed attachment as a file.
		/// </summary>
		internal static string[] ReplicaAttachmentTypes (ImapListRow item)
		{
			return item.Thread.HasAttachments && item.AttachmentNames.Count == 0 ? ["Other"] : AttachmentTypes (item.AttachmentNames);
		}

		/// <summary>
		/// Uses only the structure already present in the offline summary.
		/// </summary>
		internal static string[] CachedTypes (IMessageSummary summary)
		{
			return summary.Body == null ? Unknown : AttachmentTypes (VisibleAttachments.Names (summary.Body));
		}

		/// <summary>
		/// Reads visible MIME protection declarations, never decrypting content or verifying a signature.
		/// </summary>
		internal static string? CachedProtection (IMessageSummary summary)
		{
			if (summary.Body == null)
				return null;

			var child = summary.Body is BodyPartMultipart { BodyParts.Count: > 0 } parts ? parts.BodyParts[0].ContentType : null;

			return MimeSearchQuery.DeclaredProtection (summary.Body.ContentType, child);
		}

		/// <summary>
		/// Normalizes the mailing list choice, keeping missing and unfetched headers distinct.
		/// </summary>
		internal static string? ListId (string? header)
		{
			return header switch {
				null => null,
				"" => "Not a mailing list",
				_ => MailingListId.FromHeader (header)?.ToLowerInvariant () ?? "Invalid List-Id"
			};
		}

		static InternetAddressList? Addresses (string? header, Dictionary<string, InternetAddressList?> parsed)
		{
			if (header == null)
				return null;

			if (!parsed.TryGetValue (header, out var addresses)) {
				// The local index separates repeated address headers with a newline.
				if (header.Length == 0)
					addresses = new InternetAddressList ();
				else if (!InternetAddressList.TryParse (header.Replace ('\n', ','), out addresses))
					addresses = null;

				parsed.Add (header, addresses);
			}

			return addresses;
		}

		/// <summary>
		/// Adds address and recipient choices using this source's contacts and sending identities.
		/// </summary>
		internal static Row WithParticipants (Row row, InternetAddressList? from, InternetAddressList? to,
			InternetAddressList? cc, InternetAddressList? bcc)
		{
			var people = row.Source.People;
			var roles = Role.None;
			bool? known = null;
			string[]? domains = null;
			string[]? recipients = null;

			if (from != null) {
				var authors = from.Mailboxes.Where (mailbox => mailbox.Domain.Length > 0);

				domains = authors.Select (mailbox => mailbox.Domain.ToLowerInvariant ()).Distinct ().ToArray ();

				if (people != null && domains.Length > 0) {
					known = authors.Any (mailbox => people.Local.Contains (mailbox.Address) || people.Contacts?.Contains (mailbox.Address) == true);
					if (authors.Any (mailbox => people.Identities.Contains (mailbox.Address)))
						roles |= Role.Sender;
				}
			}

			if (to != null && cc != null && bcc != null) {
				recipients = to.Mailboxes.Concat (cc.Mailboxes).Concat (bcc.Mailboxes)
					.Select (mailbox => mailbox.Address.ToLowerInvariant ()).Distinct ().ToArray ();

				if (people != null) {
					if (to.Mailboxes.Any (mailbox => people.Identities.Contains (mailbox.Address)))
						roles |= recipients.All (people.Identities.Contains) ? Role.OnlyMe : Role.MeAndOthers;
					if (cc.Mailboxes.Any (mailbox => people.Identities.Contains (mailbox.Address)))
						roles |= Role.Cc;
				}
			}

			return row with {
				Domains = domains, Known = known, Recipients = recipients,
				Roles = people == null || people.Identities.Count == 0 || recipients == null || from == null ? null : roles
			};
		}

		/// <summary>
		/// Projects the effective flags and cached metadata of the displayed replica occurrence.
		/// </summary>
		internal static Row FromReplica (Source source, ImapListRow item)
		{
			var thread = item.Thread;
			var envelope = item.Envelope;
			var row = new Row (source, envelope.From.ToString (), ReplicaAttachmentTypes (item), ReceivedDay (thread.Received),
				(thread.Flags & MessageFlags.Seen) != 0, (thread.Flags & MessageFlags.Flagged) != 0,
				(thread.Flags & MessageFlags.Answered) != 0, item.Size, item.Importance, ListId (item.ListIdHeader), item.Protection);

			return WithParticipants (row, envelope.From, envelope.To, envelope.Cc, envelope.Bcc);
		}

		/// <summary>
		/// Projects a cached IMAP membership, preserving the difference between absent and unfetched headers.
		/// </summary>
		internal static Row FromSummary (Source source, IMessageSummary summary, bool? seen, bool flagsKnown, HeaderSet fetched)
		{
			var envelope = summary.Envelope;
			var flags = summary.Flags.GetValueOrDefault ();
			var list = fetched.Contains ("List-Id") ? summary.Headers?["List-Id"] ?? "" : null;
			int? importance = ImapSortCache.ImportanceHeaders.All (fetched.Contains) ? MailImportance.Parse (summary.Headers) : null;
			var row = new Row (source, envelope?.From.ToString (), CachedTypes (summary), ReceivedDay (summary.InternalDate),
				seen, (flags & MessageFlags.Flagged) != 0 ? true : flagsKnown ? false : null,
				(flags & MessageFlags.Answered) != 0 ? true : flagsKnown ? false : null,
				summary.Size, importance, ListId (list), CachedProtection (summary));

			return WithParticipants (row, envelope?.From, envelope?.To, envelope?.Cc, envelope?.Bcc);
		}

		/// <summary>
		/// Projects a provisional membership that cannot be read through a UID snapshot.
		/// </summary>
		internal static Row FromMembership (Source source, OfflineImapMessage item)
		{
			var summary = new MessageSummary (0) {
				Flags = item.Flags, Size = item.Size, InternalDate = item.InternalDate
			};
			var fetched = new HeaderSet ();

			if (item.Envelope != null && Envelope.TryParse (item.Envelope, out var envelope))
				summary.Envelope = envelope;
			if (item.BodyStructure != null && BodyPart.TryParse (item.BodyStructure, out var body))
				summary.Body = body;

			if (item.HeaderValues != null) {
				summary.Headers = new HeaderList ();
				foreach (var (name, values) in item.HeaderValues) {
					fetched.Add (name);
					foreach (var value in values)
						summary.Headers.Add (name, value);
				}
			}

			return FromSummary (source, summary, item.IsSeen, (item.Fields & MessageSummaryItems.Flags) != 0, fetched);
		}

		/// <summary>
		/// Extends the filter rows for an append-only scan in membership discovery order.
		/// </summary>
		/// <remarks>
		/// Only reuse a prefix from the same scan, never from a sorted UID snapshot. The caller
		/// owns the cache and retains the previous rows if reading the new batch is canceled.
		/// </remarks>
		internal static Row[] ReadMemberships (OfflineImapAccount cache, Guid folder, Source source,
			IReadOnlyList<Guid> keys, Row[]? prefix, CancellationToken cancellationToken)
		{
			var rows = new Row[keys.Count];
			int start = prefix?.Length ?? 0;

			prefix?.CopyTo (rows, 0);

			for (int i = start; i < keys.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (cache.GetCachedMembership (keys[i]) is not { } item || item.FolderKey != folder)
					throw new InvalidOperationException ("The folder changed. Refresh the search to update the filters.");

				rows[i] = FromMembership (source, item);
			}

			return rows;
		}

		/// <summary>
		/// Reads only indexed fields for the matching local UIDs. Each membership keeps its own
		/// receipt day even when the sender and attachment types are shared.
		/// </summary>
		internal static Row[] ReadLocal (LocalStore store, long mailbox, Source source, IReadOnlyList<long> uids, CancellationToken cancellationToken)
		{
			var rows = new Row[uids.Count];

			for (int start = 0; start < rows.Length; start += 2048) {
				cancellationToken.ThrowIfCancellationRequested ();

				var batch = new long[Math.Min (2048, rows.Length - start)];
				var parsed = new Dictionary<string, InternetAddressList?> ();

				for (int i = 0; i < batch.Length; i++)
					batch[i] = uids[start + i];

				foreach (var item in store.ReadRefinementDetails (mailbox, batch, cancellationToken)) {
					var row = new Row (source, item.Sender, AttachmentTypes (item.Names), ReceivedDay (item.Received),
						(item.Flags & MessageFlags.Seen) != 0, (item.Flags & MessageFlags.Flagged) != 0, (item.Flags & MessageFlags.Answered) != 0,
						item.Size, item.Importance, ListId (item.ListIds), item.Protection);

					rows[start + item.Position] = WithParticipants (row, Addresses (item.Sender, parsed), Addresses (item.To, parsed),
						Addresses (item.Cc, parsed), Addresses (item.Bcc, parsed));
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
		internal static Row[] ReadSnapshot (OfflineImapAccount cache, OfflineImapQuerySnapshot snapshot, Source source, CancellationToken cancellationToken)
		{
			var rows = new Row[snapshot.Count];
			var missing = new Row (source, null, Unknown);

			Array.Fill (rows, missing);

			for (int start = 0; start < rows.Length; start += OfflineImapAccount.SummaryFetchBatchSize) {
				cancellationToken.ThrowIfCancellationRequested ();

				var page = snapshot.GetCachedPage (cache, start, Math.Min (rows.Length - start, OfflineImapAccount.SummaryFetchBatchSize), cancellationToken);

				foreach (var hit in page.Rows) {
					var summary = hit.Summary;

					bool flagsKnown = summary.IsSeen.HasValue && (summary.Fields & MessageSummaryItems.Flags) != 0;

					rows[hit.ResultIndex] = FromSummary (source, summary, summary.IsSeen, flagsKnown, summary.FetchedHeaders);
				}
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
		/// Lays out the newest-first date choices in calendar order, leaving space for empty periods.
		/// </summary>
		/// <remarks>
		/// Undated messages belong only in the list. Group long year spans so even an outlying
		/// receipt date cannot create thousands of columns in the narrow filter pane.
		/// </remarks>
		internal static (Choice Choice, int Count, string Label)[] DateBars (KeyValuePair<Choice, int>[] dates)
		{
			int index = dates.Length - 1;

			if (index >= 0 && dates[index].Key.Range == null)
				index--;

			if (index < 1 || dates[index].Key.Range is not { } oldest || dates[0].Key.Range is not { } newest)
				return [];

			var bars = new List<(Choice, int, string)> ();
			var first = oldest.Start;
			var last = newest.End;
			var weekStart = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
			int years = (last.Year - first.Year) / 20 + 1;

			for (var start = first; ; ) {
				var end = years > 1 ? new DateOnly (Math.Min (start.Year + years - 1, last.Year), 12, 31) :
					DateBucket (start, first, last, weekStart).End;
				int count = 0;
				string label;

				if (end > last)
					end = last;

				if (first.Year != last.Year)
					label = start.Year.ToString (CultureInfo.CurrentCulture);
				else if (first.Month != last.Month)
					label = StringInfo.GetNextTextElement (start.ToString ("MMM"));
				else
					label = start == end ? $"{start.Day}" : $"{start.Day}\u2013{end.Day}";

				while (index >= 0 && dates[index].Key.Range is { } range && range.Start <= end)
					count += dates[index--].Value;

				bars.Add ((DateChoice (start, end, oldest.Parent), count, label));
				if (end == last)
					return bars.ToArray ();

				start = end.AddDays (1);
			}
		}

		static readonly string[] Sizes = ["Under 100 KB", "100 KB to < 1 MB", "1 to < 5 MB", "5 to < 10 MB", "10 MB or more", Missing];

		static string SizeGroup (long? size)
		{
			return size switch {
				null => Missing,
				< 100 * 1024 => Sizes[0],
				< 1024 * 1024 => Sizes[1],
				< 5 * 1024 * 1024 => Sizes[2],
				< 10 * 1024 * 1024 => Sizes[3],
				_ => Sizes[4]
			};
		}

		static void Choices (Row row, List<Choice> choices, string? category)
		{
			choices.Clear ();
			choices.Add (row.Source.Account);
			choices.Add (row.Source.Folder);
			choices.Add (new Choice (Field.Senders, row.Sender == null ? Missing : row.Sender.Length == 0 ? "No sender" : row.Sender));
			choices.Add (new Choice (Field.Size, SizeGroup (row.Size)));
			choices.Add (new Choice (Field.Lists, row.ListId ?? Missing));
			choices.Add (new Choice (Field.Importance, row.Importance switch { null => Missing, > 0 => "High", < 0 => "Low", _ => "Normal" }));
			choices.Add (new Choice (Field.Contacts, row.Known switch {
				true => "In contacts", false => "Not in contacts", _ => row.Sender == null ? Missing : "No sender address"
			}));

			if (row.Seen.HasValue)
				choices.Add (new Choice (Field.Status, row.Seen.Value ? "Read" : "Unread"));
			if (row.Flagged == true)
				choices.Add (new Choice (Field.Status, "Flagged"));
			if (row.Answered.HasValue)
				choices.Add (new Choice (Field.Status, row.Answered.Value ? "Replied" : "Unanswered"));
			if (row.Seen == null || row.Flagged == null || row.Answered == null)
				choices.Add (new Choice (Field.Status, Missing));

			if (row.Protection is "signed" or "signed+encrypted")
				choices.Add (new Choice (Field.Security, "Digitally signed"));
			if (row.Protection is "encrypted" or "signed+encrypted")
				choices.Add (new Choice (Field.Security, "Encrypted"));
			if (string.IsNullOrEmpty (row.Protection))
				choices.Add (new Choice (Field.Security, row.Protection == null ? Missing : "Neither"));

			if (row.Roles is { } roles) {
				if ((roles & Role.OnlyMe) != 0)
					choices.Add (new Choice (Field.AddressedTo, "Only me"));
				if ((roles & Role.MeAndOthers) != 0)
					choices.Add (new Choice (Field.AddressedTo, "Me and others"));
				if ((roles & Role.Cc) != 0)
					choices.Add (new Choice (Field.AddressedTo, "CC'd me"));
				if ((roles & Role.Sender) != 0)
					choices.Add (new Choice (Field.AddressedTo, "Sent by me"));
			}

			if (row.Domains is { Length: > 0 }) {
				foreach (var domain in row.Domains)
					choices.Add (new Choice (Field.Domains, domain));
			} else {
				choices.Add (new Choice (Field.Domains, row.Sender == null ? Missing : "No sender domain"));
			}

			if (row.Recipients is { Length: > 0 }) {
				foreach (var recipient in row.Recipients)
					choices.Add (new Choice (Field.Recipients, recipient));
			} else {
				choices.Add (new Choice (Field.Recipients, row.Recipients == null ? Missing : "No recipients"));
			}

			int start = choices.Count;

			foreach (var type in row.Types) {
				var group = new Choice (Field.Categories, Category (type));

				if (choices.IndexOf (group, start) < 0)
					choices.Add (group);
			}

			foreach (var type in row.Types) {
				if (category == null || Category (type) == category)
					choices.Add (new Choice (Field.Attachments, type));
			}
		}

		/// <summary>
		/// Keeps active filters removable, including when another field leaves them with no matches.
		/// Multi-valued groups can have several choices that all match every message.
		/// </summary>
		internal static bool CanNarrow (KeyValuePair<Choice, int>[] choices, int shown, HashSet<Choice> selected)
		{
			return choices.Any (pair => selected.Contains (pair.Key) || pair.Value > 0 && pair.Value < shown);
		}

		/// <summary>
		/// Applies OR within a checkbox group and AND between groups. Checkbox counts ignore
		/// that group's selections; date choices subdivide the one active receipt range.
		/// </summary>
		internal static Result Apply (Row[] rows, HashSet<Choice> selected, bool count, CancellationToken cancellationToken)
		{
			int fields = 0;
			var choices = new List<Choice> (24);
			var category = selected.SingleOrDefault (choice => choice.Field == Field.Categories).Label;
			var date = selected.SingleOrDefault (choice => choice.Field == Field.Dates);
			var days = new Dictionary<DateOnly, int> ();
			int unknownDates = 0;
			var counts = new Dictionary<Choice, int> ();
			var senderAccounts = new Dictionary<string, Guid?> ();
			var positions = selected.Count == 0 ? null : new List<int> ();
			bool partial = false;

			foreach (var choice in selected) {
				if (choice.Field != Field.Dates) {
					fields |= 1 << (int) choice.Field;
					counts.TryAdd (choice, 0);
				}
			}

			for (int i = 0; i < rows.Length; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				var row = rows[i];
				bool received = date.Field != Field.Dates || (date.Range is { } range ?
					row.Received >= range.Start && row.Received <= range.End : row.Received == null);
				int unmatched = fields;

				Choices (row, choices, category);

				// One bit per selected group. A row missing just one group still contributes
				// to that group's alternatives, but not to any other group's counts.
				if (unmatched != 0) {
					foreach (var choice in choices) {
						int bit = 1 << (int) choice.Field;

						if ((unmatched & bit) != 0 && selected.Contains (choice)) {
							unmatched &= ~bit;
							if (unmatched == 0)
								break;
						}
					}
				}

				if (received && unmatched == 0) {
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

				partial |= row.Received == null || row.Sender == null || row.Types == Unknown || row.Recipients == null ||
					row.Seen == null || row.Flagged == null || row.Answered == null || row.Size == null || row.ListId == null ||
					row.Protection == null || row.Importance == null;

				foreach (var choice in choices) {
					ref int value = ref CollectionsMarshal.GetValueRefOrAddDefault (counts, choice, out _);

					if (received && (unmatched & ~(1 << (int) choice.Field)) == 0)
						value++;
				}

				if (received && (unmatched & ~(1 << (int) Field.Senders)) == 0 && row.Sender is { Length: > 0 } header) {
					var id = row.Source.Account.Account;

					if (!senderAccounts.TryGetValue (header, out var previous))
						senderAccounts.Add (header, id);
					else if (previous.HasValue && previous != id)
						senderAccounts[header] = null;
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();

			// Keep selected choices on the first page, even when their count drops to zero.
			var groups = counts.GroupBy (pair => pair.Key.Field).ToDictionary (group => group.Key,
				group => group.OrderByDescending (pair => selected.Contains (pair.Key))
					.ThenBy (pair => group.Key == Field.Size ? Array.IndexOf (Sizes, pair.Key.Label) : -pair.Value)
					.ThenBy (pair => pair.Key.Label, StringComparer.CurrentCultureIgnoreCase).ToArray ());

			if (count)
				groups[Field.Dates] = DateChoices (days, unknownDates, date.Field == Field.Dates ? date : null).ToArray ();

			return new Result (positions, groups, senderAccounts, partial);
		}

	}
}
