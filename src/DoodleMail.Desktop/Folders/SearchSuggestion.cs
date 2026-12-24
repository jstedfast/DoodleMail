// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Captures a value prefix for a lookup in the folder tree, saved searches, cached contacts or loaded summaries.
	/// </summary>
	/// <param name="Start">The first character of the value to replace.</param>
	/// <param name="Field">The operator spelling without the colon, or null for a plain value input in Search options.</param>
	/// <param name="Prefix">The unquoted text between the start of the value and the caret.</param>
	/// <param name="Kind">The kind of cached value to suggest.</param>
	internal sealed record SearchValueRequest (int Start, string? Field, string Prefix, SearchValueKind Kind)
	{
		const StringComparison Comparison = StringComparison.OrdinalIgnoreCase;

		SearchSuggestion Suggest (string value, string description)
		{
			// The dialog quotes its own values when building the complete expression.
			if (Field == null)
				return new SearchSuggestion (Start, Start + Prefix.Length, value, value, description, string.Empty);

			var text = FolderQuery.FieldValue (value);

			return new SearchSuggestion (Start, Start + Prefix.Length, text, Field + ":" + text, description, string.Empty);
		}

		/// <summary>
		/// Suggests saved names in any scope, quoting the inserted name rather than expanding its query.
		/// </summary>
		/// <param name="searches">The definitions already loaded for the bookmark menu and smart folders.</param>
		/// <returns>Up to ten matching names, with prefix matches first.</returns>
		internal List<SearchSuggestion> SavedSearches (IEnumerable<SavedSearch> searches)
		{
			return searches.Where (item => item.Name.Contains (Prefix, Comparison) && !item.Name.Equals (Prefix, Comparison))
				.OrderByDescending (item => item.Name.StartsWith (Prefix, Comparison))
				.ThenBy (item => item.Name, StringComparer.CurrentCultureIgnoreCase)
				.Take (10)
				.Select (item => Suggest (item.Name, item.Text))
				.ToList ();
		}

		/// <summary>
		/// Suggests distinct account names, addresses, folder names or paths from the selected scope.
		/// </summary>
		internal List<SearchSuggestion> ScopeValues (IEnumerable<(string Value, string Description)> values)
		{
			return values.Where (item => item.Value.Contains (Prefix, Comparison) && !item.Value.Equals (Prefix, Comparison) &&
					!string.IsNullOrWhiteSpace (item.Value) && !item.Value.Any (char.IsControl))
				.DistinctBy (item => item.Value, StringComparer.OrdinalIgnoreCase)
				.OrderByDescending (item => item.Value.StartsWith (Prefix, Comparison))
				.ThenBy (item => item.Value, StringComparer.CurrentCultureIgnoreCase)
				.Take (10)
				.Select (item => Suggest (item.Value, item.Description))
				.ToList ();
		}

		/// <summary>
		/// Combines cached contacts and recent correspondents, preferring prefix matches and
		/// preserving contact ranking and message recency among equally good matches.
		/// </summary>
		/// <param name="contacts">Ranked contact results for the selected account scope.</param>
		/// <param name="recent">Mailboxes from resident summaries, newest first.</param>
		/// <returns>Up to ten distinct mailbox suggestions. Display names are never inserted.</returns>
		internal List<SearchSuggestion> Addresses (IEnumerable<ContactAddress> contacts, IEnumerable<MailboxAddress> recent)
		{
			var candidates = new List<ContactAddress> ();

			foreach (var contact in contacts) {
				if (MailboxAddress.TryParse (contact.Address, out var mailbox) && mailbox.Domain.Length > 0)
					candidates.Add (new ContactAddress (contact.Name, mailbox.Address));
			}

			foreach (var mailbox in recent) {
				var name = mailbox.Name ?? string.Empty;

				if (mailbox.Domain.Length > 0 && (mailbox.Address.Contains (Prefix, Comparison) || name.Contains (Prefix, Comparison)))
					candidates.Add (new ContactAddress (name, mailbox.Address));
			}

			return candidates.Where (item => !item.Address.Equals (Prefix, Comparison) && !item.Address.Any (char.IsControl))
				.OrderByDescending (item => item.Address.StartsWith (Prefix, Comparison) || item.Name.StartsWith (Prefix, Comparison))
				.DistinctBy (item => item.Address, StringComparer.OrdinalIgnoreCase)
				.Take (10)
				.Select (item => Suggest (item.Address, string.IsNullOrWhiteSpace (item.Name) || item.Name.Any (char.IsControl) ||
					item.Name.Equals (item.Address, Comparison) ? "Email address" : item.Name))
				.ToList ();
		}

		/// <summary>
		/// Suggests distinct RFC 2919 identifiers from cached headers, ignoring invalid fields.
		/// </summary>
		/// <param name="headers">List-Id header values in descending receipt order.</param>
		/// <returns>Up to ten matches, with prefix matches first.</returns>
		internal List<SearchSuggestion> ListIds (IEnumerable<string?> headers)
		{
			return headers.Select (MailingListId.FromHeader).OfType<string> ()
				.Where (id => id.Length > Prefix.Length && id.Contains (Prefix, Comparison))
				.Distinct (StringComparer.OrdinalIgnoreCase)
				.OrderByDescending (id => id.StartsWith (Prefix, Comparison))
				.Take (10)
				.Select (id => Suggest (id, "Mailing list"))
				.ToList ();
		}

		/// <summary>
		/// Suggests complete message identifiers from loaded messages and their thread ancestors.
		/// </summary>
		/// <param name="ids">Message-IDs and thread references in descending message receipt order.</param>
		/// <returns>Up to ten distinct identifiers, preferring prefix matches.</returns>
		internal List<SearchSuggestion> MessageIds (IEnumerable<string?> ids)
		{
			var prefix = Prefix.StartsWith ('<') ? Prefix[1..] : Prefix;

			return ids.Where (id => id != null && id.Contains (prefix, Comparison))
				.Select (MailSearchPlan.NormalizeMessageId).OfType<string> ()
				.Where (id => id.Length > prefix.Length)
				.Distinct (StringComparer.OrdinalIgnoreCase)
				.OrderByDescending (id => id.StartsWith (prefix, Comparison))
				.Take (10)
				.Select (id => Suggest (id, "Message-ID"))
				.ToList ();
		}
	}

	/// <summary>
	/// Describes an operator or value completion for one snapshot of the search box.
	/// </summary>
	/// <param name="Start">The first character of the operator or value to replace.</param>
	/// <param name="End">The exclusive end of the replacement, including any operator colon.</param>
	/// <param name="Text">The operator with its colon, or just the value to insert.</param>
	/// <param name="Label">The operator or complete field and value shown in the popup.</param>
	/// <param name="Description">What this choice matches and any server requirement.</param>
	/// <param name="Example">An example for an operator, or an empty string for a complete expression.</param>
	internal sealed record SearchSuggestion (int Start, int End, string Text, string Label, string Description, string Example)
	{
		static readonly string[] relativeDates = [
			"today", "yesterday", "this week", "last week", "this month", "last month", "this year", "last year"
		];

		/// <summary>
		/// Gets whether accepting this row opens the calendar instead of inserting text immediately.
		/// </summary>
		internal bool IsDatePicker { get; init; }

		static bool IsTermStart (ReadOnlySpan<char> before)
		{
			if (!before.IsEmpty && before[^1] == '-')
				before = before[..^1];

			return before.IsEmpty || char.IsWhiteSpace (before[^1]) || before[^1] is '(' or '{';
		}

		static MailSearchOperator? FieldBefore (ReadOnlySpan<char> text, out string name)
		{
			text = text.TrimEnd ();
			name = string.Empty;

			if (text.IsEmpty || text[^1] != ':')
				return null;

			int start = text.Length - 1;

			while (start > 0 && (char.IsAsciiLetterOrDigit (text[start - 1]) || text[start - 1] == '_'))
				start--;

			if (!IsTermStart (text[..start]))
				return null;

			name = text[start..^1].ToString ();

			return MailSearchOperator.Find (name);
		}

		// The parser requires a complete expression. Only track scopes that restrict
		// operators and values in the unfinished expression to the left of the caret.
		static bool CanSuggest (ReadOnlySpan<char> before, out bool fuzzy, out bool thread, out bool regex, out MailSearchOperator? group)
		{
			int depth = 0, valueDepth = 0, fuzzyDepth = 0, threadDepth = 0, regexDepth = 0;
			bool quoted = false;

			group = null;

			for (int i = 0; i < before.Length; i++) {
				char c = before[i];

				if (quoted && c == '\\' && i + 1 < before.Length && before[i + 1] is '\\' or '"') {
					i++;
				} else if (c == '"') {
					quoted = !quoted;
				} else if (!quoted && c == '(') {
					var field = FieldBefore (before[..i], out _);

					depth++;

					if (field?.ValueKind == SearchValueKind.FuzzyText) {
						if (fuzzyDepth == 0)
							fuzzyDepth = depth;
					} else if (field?.ValueKind == SearchValueKind.Regex) {
						if (regexDepth == 0)
							regexDepth = depth;
					} else if (field?.ValueKind == SearchValueKind.Thread) {
						if (threadDepth == 0)
							threadDepth = depth;
					} else if (group == null && field != null) {
						valueDepth = depth;
						group = field;
					}
				} else if (!quoted && c == ')' && depth > 0) {
					if (depth == valueDepth)
						group = null;

					if (depth == fuzzyDepth)
						fuzzyDepth = 0;

					if (depth == threadDepth)
						threadDepth = 0;

					if (depth == regexDepth)
						regexDepth = 0;

					depth--;
				}
			}

			fuzzy = fuzzyDepth > 0;
			thread = threadDepth > 0;
			regex = regexDepth > 0;

			return !quoted;
		}

		/// <summary>
		/// Gets the quick dates shared by search completion and the calendar in Search options.
		/// </summary>
		/// <param name="today">The local day when the choices are displayed.</param>
		/// <param name="syntax">The dialect used to format each fixed date.</param>
		/// <returns>Query values and their relative labels, starting with today.</returns>
		internal static IReadOnlyList<(string Value, string Description)> DatePresets (DateOnly today, SearchSyntax syntax)
		{
			return [
				(FolderQuery.FormatDate (today, syntax), "Today"),
				(FolderQuery.FormatDate (today.AddDays (-1), syntax), "Yesterday"),
				(FolderQuery.FormatDate (today.AddDays (-7), syntax), "A week ago"),
				(FolderQuery.FormatDate (today.AddMonths (-1), syntax), "A month ago")
			];
		}

		static void AddDates (List<SearchSuggestion> matches, string name, SearchSyntax syntax, int start, ReadOnlySpan<char> prefix)
		{
			if (prefix.IsEmpty || char.IsAsciiDigit (prefix[0]))
				AddFixedDates (matches, name, syntax, start, prefix);

			foreach (var period in relativeDates) {
				if (period.Length <= prefix.Length || !period.AsSpan ().StartsWith (prefix, StringComparison.OrdinalIgnoreCase))
					continue;

				var text = FolderQuery.FieldValue (period);
				var description = syntax == SearchSyntax.Gmail && period.Contains (' ') ? "Start of the period, updated each search" : "Updated each search";

				matches.Add (new SearchSuggestion (start, start + prefix.Length, text, name + ":" + text, description, string.Empty));
			}
		}

		static void AddFixedDates (List<SearchSuggestion> matches, string name, SearchSyntax syntax, int start, ReadOnlySpan<char> prefix)
		{
			var presets = DatePresets (DateOnly.FromDateTime (DateTime.Today), syntax);
			var example = presets[0].Value;

			if (prefix.Length >= example.Length)
				return;

			for (int i = 0; i < prefix.Length; i++) {
				if (char.IsAsciiDigit (example[i]) ? !char.IsAsciiDigit (prefix[i]) : prefix[i] != example[i])
					return;
			}

			AddValues (matches, presets, name, false, start, prefix);

			matches.Add (new SearchSuggestion (start, start + prefix.Length, string.Empty, "Choose a date...", name + ":", string.Empty) {
				IsDatePicker = true
			});
		}

		static void AddValues (List<SearchSuggestion> matches, IReadOnlyList<(string Value, string Description)> values, string name, bool gmailOnly,
			int start, ReadOnlySpan<char> prefix)
		{
			foreach (var (value, description) in values) {
				if (value.Length <= prefix.Length || !value.AsSpan ().StartsWith (prefix, StringComparison.OrdinalIgnoreCase))
					continue;

				var detail = gmailOnly ? description + " (Gmail only)" : description;

				matches.Add (new SearchSuggestion (start, start + prefix.Length, value, name + ":" + value, detail, string.Empty));
			}
		}

		/// <summary>
		/// Finds matching operators, aliases or values without evaluating the search.
		/// </summary>
		/// <param name="text">The entire editable query.</param>
		/// <param name="caret">The insertion point at the end of a possible operator or value prefix.</param>
		/// <param name="syntax">The selected query dialect.</param>
		/// <param name="remote">Whether the search scope can include IMAP folders.</param>
		/// <returns>Completions for the current field or value, or an empty list inside a quoted phrase.</returns>
		internal static List<SearchSuggestion> Find (string text, int caret, SearchSyntax syntax, bool remote)
		{
			return Find (text, caret, syntax, remote, out _);
		}

		/// <summary>
		/// Finds immediate completions and identifies values that need cached data.
		/// </summary>
		/// <param name="text">The entire editable query.</param>
		/// <param name="caret">The insertion point at the end of a possible operator or value prefix.</param>
		/// <param name="syntax">The selected query dialect.</param>
		/// <param name="remote">Whether the search scope can include IMAP folders.</param>
		/// <param name="request">The deferred lookup for this caret position, or null for static or ineligible input.</param>
		/// <returns>Matching static suggestions, without reading contacts or mail.</returns>
		internal static List<SearchSuggestion> Find (string text, int caret, SearchSyntax syntax, bool remote, out SearchValueRequest? request)
		{
			var matches = new List<SearchSuggestion> ();
			int start = caret;

			request = null;

			if (caret <= 0 || caret > text.Length ||
				(caret < text.Length && !char.IsWhiteSpace (text[caret]) && text[caret] is not (':' or ')' or '}')))
				return matches;

			while (start > 0 && !char.IsWhiteSpace (text[start - 1]) && text[start - 1] is not (':' or '(' or '{'))
				start--;

			var before = text.AsSpan (0, start);

			if (!CanSuggest (before, out bool fuzzy, out bool thread, out bool regex, out var group))
				return matches;

			var direct = FieldBefore (before, out var spelling);

			if (direct != null && MailSearchOperator.Find (spelling, syntax) == null)
				return matches;

			var owner = direct ?? group;
			bool colon = caret < text.Length && text[caret] == ':';

			if (owner != null) {
				if (colon || regex || (fuzzy && !owner.SupportsFuzzy) || (owner.Syntax != null && owner.Syntax != syntax) ||
					(!remote && owner.Requirement != SearchRequirement.None) ||
					(group != null && (!group.SupportsValueGroup || direct != null)))
					return matches;

				if (group != null && start < caret && text[start] == '-')
					start++;

				if (owner.ValueKind == SearchValueKind.Extension && start < caret && text[start] == '.')
					start++;

				var valuePrefix = text.AsSpan (start, caret - start);
				var key = direct == null ? owner.Name : spelling;

				if (owner.ValueKind is SearchValueKind.Date or SearchValueKind.DateRange) {
					AddDates (matches, key, syntax, start, valuePrefix);
					return matches;
				}

				if (owner.ValueKind is SearchValueKind.Address or SearchValueKind.ListId or SearchValueKind.MessageId or SearchValueKind.SavedSearch
					or SearchValueKind.Account or SearchValueKind.Folder) {
					if (!valuePrefix.Contains ('"') && (group == null || valuePrefix is not ("AND" or "OR" or "NOT")))
						request = new SearchValueRequest (start, key, valuePrefix.ToString (), owner.ValueKind);

					return matches;
				}

				AddValues (matches, owner.PortableSuggestions, key, false, start, valuePrefix);

				if (remote && !thread && owner.GmailOnlyValues.Count > 0)
					AddValues (matches, owner.GmailOnlyValues, key, true, start, valuePrefix);

				return matches;
			}

			if (start < caret && text[start] == '-')
				start++;

			if (start == caret || !IsTermStart (text.AsSpan (0, start)))
				return matches;

			string prefix = text[start..caret];
			int end = colon ? caret + 1 : caret;

			foreach (var field in MailSearchOperator.ForSyntax (syntax)) {
				if ((!remote && field.Requirement != SearchRequirement.None) || (fuzzy && !field.SupportsFuzzy) || (regex && !field.SupportsRegex) ||
					(thread && (field.ValueKind == SearchValueKind.Thread || field.Requirement == SearchRequirement.Gmail)))
					continue;

				var name = field.Name.StartsWith (prefix, StringComparison.OrdinalIgnoreCase) ? field.Name :
					field.Aliases.FirstOrDefault (alias => alias.StartsWith (prefix, StringComparison.OrdinalIgnoreCase) &&
						MailSearchOperator.Find (alias, syntax) != null);

				if (name == null)
					continue;

				var description = field.Requirement switch {
					SearchRequirement.Gmail => field.Description + " (Gmail only)",
					SearchRequirement.Fuzzy => field.Description + " (requires IMAP FUZZY)",
					_ => field.Description
				};
				var label = name + ":";
				var example = name + field.Example[field.Name.Length..];

				matches.Add (new SearchSuggestion (start, end, label, label, description, example));
			}

			return matches;
		}
	}
}
