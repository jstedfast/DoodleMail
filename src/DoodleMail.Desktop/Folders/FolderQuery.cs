// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Specifies which folders to search relative to the selected folder.
	/// </summary>
	/// <remarks>
	/// Scopes broader than <see cref="CurrentFolder"/> exclude Junk, Trash and their descendants
	/// unless <see cref="SearchArea.IncludeJunkAndTrash"/> is enabled.
	/// </remarks>
	internal enum SearchScope
	{
		/// <summary>
		/// Search only the selected folder, even if it is in Junk or Trash.
		/// </summary>
		CurrentFolder,

		/// <summary>
		/// Search the selected folder and all its descendants, including collapsed branches.
		/// </summary>
		Subfolders,

		/// <summary>
		/// Search all folders in the selected folder's account. Local Folders counts as one account.
		/// </summary>
		CurrentAccount,

		/// <summary>
		/// Search Local Folders and all listed IMAP folders without counting favorites or POP Inbox aliases twice.
		/// </summary>
		AllAccounts
	}

	/// <summary>
	/// Captures the scope and special-folder policy independently of the query language.
	/// </summary>
	internal readonly record struct SearchArea (SearchScope Scope, bool IncludeJunkAndTrash)
	{
		/// <summary>
		/// Gets the persistent identity of this scope for a saved search.
		/// </summary>
		/// <remarks>
		/// POP downloads belong to Local Folders for account-wide searches. The reserved IMAP
		/// Inbox name works even before a cached folder listing supplies a mailbox key.
		/// </remarks>
		/// <param name="account">The owning account, or null for Local Folders.</param>
		/// <param name="folder">The canonical mailbox name, using INBOX for the IMAP Inbox.</param>
		/// <param name="key">The stable tree row key, independent of the displayed folder path.</param>
		internal string Anchor (MailAccount? account, string folder, string key)
		{
			if (Scope == SearchScope.AllAccounts)
				return "all";

			if (Scope == SearchScope.CurrentAccount)
				return account is { Provider: not MailHost.Pop3 } ? account.Id.ToString ("N") : "local";

			if (account is { Provider: not MailHost.Pop3 } && folder == "INBOX")
				return $"{account.Id:N}/inbox";

			return key;
		}

		/// <summary>
		/// Determines whether the scope can include an IMAP mailbox and thus allow server-only operators.
		/// </summary>
		/// <param name="remoteFolder">Whether the selected folder belongs to an IMAP account.</param>
		/// <returns>True for an IMAP folder or a search across all accounts.</returns>
		internal bool CanSearchRemote (bool remoteFolder)
		{
			return remoteFolder || Scope == SearchScope.AllAccounts;
		}

		/// <summary>
		/// Tests a canonical mailbox against the selected tree branch and account.
		/// </summary>
		/// <remarks>
		/// Local Folders is one account. POP Inbox aliases share its canonical Inbox.
		/// Special-folder attributes include those inherited from parent folders.
		/// </remarks>
		/// <returns>True when this mailbox should be searched.</returns>
		internal bool Includes (bool current, bool descendant, bool sameAccount, FolderAttributes attributes)
		{
			if (Scope == SearchScope.CurrentFolder)
				return current;

			if (!IncludeJunkAndTrash && (attributes & (FolderAttributes.Junk | FolderAttributes.Trash)) != 0)
				return false;

			return Scope switch {
				SearchScope.Subfolders => current || descendant,
				SearchScope.CurrentAccount => sameAccount,
				SearchScope.AllAccounts => true,
				_ => throw new ArgumentOutOfRangeException (nameof (Scope))
			};
		}
	}

	/// <summary>
	/// Stores a named search definition, not its results or a parsed plan.
	/// </summary>
	/// <remarks>
	/// The anchor identifies the original folder or account independently of the selected tree row.
	/// Parse the expression again on each run so relative dates use the new search time.
	/// </remarks>
	internal sealed record SavedSearch (string Name, string Text, SearchSyntax Syntax, SearchArea Area, string Anchor,
		FolderFilter Filter, MailSortField Field, bool Descending) : ISavedSearch
	{
		/// <summary>
		/// Gets whether the search appears under Smart Folders in the folder tree.
		/// </summary>
		public bool Pinned { get; init; }

		/// <summary>
		/// Gets the Ctrl+Shift digit assigned to this smart folder, or zero for no shortcut.
		/// </summary>
		public int Shortcut { get; init; }

		/// <summary>
		/// Gets whether this search can supply a Boolean query: operand rather than a ranking.
		/// </summary>
		internal bool CanReference {
			get {
				try {
					return !MailSearchPlan.HasSemanticOperator (Text, Syntax);
				} catch (FormatException) {
					// Opening a malformed bookmark reports the full parser diagnostic.
					return false;
				}
			}
		}
	}

	/// <summary>
	/// Captures optional criteria that narrow an existing folder search.
	/// </summary>
	/// <remarks>
	/// Empty fields add no restriction. Size stays as entered until <see cref="FolderQuery.AddFilters"/>
	/// validates the number and translates the criteria into the selected search dialect.
	/// </remarks>
	/// <param name="From">Sender text.</param>
	/// <param name="To">Recipient text for the To header.</param>
	/// <param name="Subject">Subject phrase.</param>
	/// <param name="Include">Phrase to require in the subject, sender or body.</param>
	/// <param name="Exclude">Phrase to exclude.</param>
	/// <param name="Unread">Whether to require unread mail.</param>
	/// <param name="Attachments">Whether to require an attachment.</param>
	/// <param name="Size">Unsigned whole-number size, or blank for no limit.</param>
	/// <param name="Unit">Size unit (B, KB, MB or GB).</param>
	/// <param name="Smaller">Whether the size is an upper rather than a lower bound.</param>
	/// <param name="Date">Center received date, or null for unrestricted dates.</param>
	/// <param name="Days">Number of calendar days on either side of the center to include.</param>
	/// <param name="ListId">Mailing list identifier, without the optional display name.</param>
	internal sealed record FolderSearchOptions (string From = "", string To = "", string Subject = "", string Include = "", string Exclude = "",
		bool Unread = false, bool Attachments = false, string Size = "", string Unit = "MB", bool Smaller = false, DateTime? Date = null, int Days = 0,
		string ListId = "");

	/// <summary>
	/// Collects one mailing list per selected message, or its From mailboxes when it has no usable List-Id.
	/// </summary>
	/// <remarks>
	/// Repeated list IDs and sender addresses are combined case-insensitively. Distinct identifiers
	/// become alternatives so a search can match any of the selected messages.
	/// </remarks>
	internal sealed class SimilarMessageCriteria
	{
		readonly HashSet<string> lists = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
		readonly HashSet<string> senders = new HashSet<string> (StringComparer.OrdinalIgnoreCase);

		/// <summary>
		/// Adds the narrowest available identifier without using a display name as an address.
		/// </summary>
		/// <param name="listIdHeader">The message's List-Id header value, or null if absent.</param>
		/// <param name="fromHeader">The From header value to parse if there is no usable list ID, or null if absent.</param>
		internal void Add (string? listIdHeader, string? fromHeader)
		{
			if (MailingListId.FromHeader (listIdHeader) is { } id) {
				lists.Add (id);
			} else if (InternetAddressList.TryParse (fromHeader ?? string.Empty, out var from)) {
				foreach (var mailbox in from.Mailboxes)
					senders.Add (mailbox.Address);
			}
		}

		/// <summary>
		/// Seeds the individual dialog field for a single criterion or an editable OR expression for alternatives.
		/// </summary>
		/// <param name="syntax">Search dialect for formatting alternative list IDs and addresses.</param>
		/// <returns>The base query and initial field values, both empty if no identifier was collected.</returns>
		internal (string Query, FolderSearchOptions Options) ForDialog (SearchSyntax syntax)
		{
			var options = lists.Select (id => new FolderSearchOptions (ListId: id))
				.Concat (senders.Select (address => new FolderSearchOptions (From: address))).ToArray ();

			return options.Length == 1 ? (string.Empty, options[0]) :
				(string.Join (" OR ", options.Select (option => FolderQuery.AddFilters (string.Empty, option, syntax))), new FolderSearchOptions ());
		}
	}

	/// <summary>
	/// Captures a submitted search, its dialect, and the ordering and flag filter for the whole folder view.
	/// </summary>
	/// <remarks>
	/// The query describes how to obtain a result, not which memberships matched at submission time.
	/// A cached search needs a portable plan; a live Gmail search can use native predicates.
	/// </remarks>
	/// <param name="Text">Original search text, retained for editing and deferred Gmail searches.</param>
	/// <param name="Field">Primary sort key for matching memberships.</param>
	/// <param name="Descending">Whether to put larger sort keys first.</param>
	/// <param name="Filter">Membership flag filter applied in addition to the text.</param>
	/// <param name="Syntax">Dialect selected when the text was submitted.</param>
	internal sealed record FolderQuery (string Text, MailSortField Field, bool Descending, FolderFilter Filter, SearchSyntax Syntax)
	{
		/// <summary>
		/// Gets the original description, its local topic and the phrases used to filter cached mail.
		/// </summary>
		internal NaturalSearch? Natural { get; private init; }

		/// <summary>
		/// Gets the original description to display when refreshing a natural language search.
		/// </summary>
		internal string? Description => Natural?.Text;

		/// <summary>
		/// Resolves the search mode for desktop and agent requests. An explicit semantic:
		/// topic always uses the structured parser, even in natural-language mode.
		/// </summary>
		/// <remarks>
		/// Follow-ups add predicates to the original expression, never to a ranked shortlist.
		/// The topic and all candidate messages stay local.
		/// </remarks>
		internal static FolderQuery FromInput (string text, MailSortField field, bool descending, FolderFilter filter, SearchSyntax syntax,
			bool remote, bool byMeaning, IReadOnlyList<SavedSearch>? searches = null, IEnumerable<string>? followUps = null)
		{
			if (byMeaning && !MailSearchPlan.HasSemanticOperator (text, syntax))
				return ByMeaning (text, field, descending, filter, syntax, followUps: followUps);

			var query = Parse (text, field, descending, filter, syntax, remote, searches);

			if (query.Natural is not { } natural || followUps == null)
				return query;

			natural = natural.WithFollowUps (followUps, syntax);
			if (natural.FollowUps.Count == 0)
				return query;

			var extra = natural.Intent.Format (syntax, natural.Today);

			return Parse (text + " " + extra, field, descending, filter, syntax, false, searches) with { Natural = natural };
		}

		/// <summary>
		/// Creates a cache-only search. Only generated filter expressions enter the mail parser;
		/// the remaining topic is used exclusively for local ranking. Follow-ups constrain
		/// the full cache search rather than filtering an earlier shortlist.
		/// </summary>
		internal static FolderQuery ByMeaning (string description, MailSortField field, bool descending, FolderFilter filter, SearchSyntax syntax,
			DateOnly? today = null, IEnumerable<string>? followUps = null)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace (description);

			var day = today ?? DateOnly.FromDateTime (DateTime.Today);
			var natural = NaturalSearch.Parse (description, day);

			if (followUps != null)
				natural = natural.WithFollowUps (followUps, syntax);

			var text = natural.Intent.Format (syntax, day);

			return Parse (text, field, descending, filter, syntax, false) with { Natural = natural };
		}

		/// <summary>
		/// Gets the parsed criteria, or null when the entire expression must be sent to Gmail.
		/// </summary>
		/// <value>The portable plan, or <see langword="null"/> for a deferred Gmail expression.</value>
		internal MailSearchPlan? Plan { get; private init; }

		/// <summary>
		/// Gets the local Gmail interpretation of a mixed-account search. It is consumed only
		/// for opted-in Gmail accounts, before resolving each account's identities and folders.
		/// </summary>
		internal (IReadOnlySet<Guid> Accounts, MailSearchPlan Plan)? ReplicaPlan { get; init; }

		bool ExcludedAccount { get; init; }

		/// <summary>
		/// Keeps local label expressions, including saved searches, out of the native Gmail
		/// parser and server retry path. Other expressions retain their ordinary interpretation
		/// on accounts outside this replica.
		/// </summary>
		internal static FolderQuery ForGmailReplica (Guid account, MailSearchPlan plan, bool mixed, string text,
			MailSortField field, bool descending, FolderFilter filter, SearchSyntax syntax, IReadOnlyList<SavedSearch> searches)
		{
			return ForGmailReplica (new HashSet<Guid> { account }, plan, mixed, text, field, descending, filter, syntax, searches);
		}

		/// <summary>
		/// Restricts a local Gmail interpretation to the captured set of replica accounts.
		/// </summary>
		internal static FolderQuery ForGmailReplica (IReadOnlySet<Guid> accounts, MailSearchPlan plan, bool mixed, string text,
			MailSortField field, bool descending, FolderFilter filter, SearchSyntax syntax, IReadOnlyList<SavedSearch> searches)
		{
			if (!mixed)
				return new FolderQuery (text, field, descending, filter, syntax).WithPlan (plan);

			var query = plan.UsesReplicaLabels ? new FolderQuery (text, field, descending, filter, syntax) :
				Parse (text, field, descending, filter, syntax, true, searches);

			return query with { ReplicaPlan = (accounts, plan) };
		}

		/// <summary>
		/// Gets whether at least one attachment state can match, including a deferred native Gmail search.
		/// </summary>
		internal bool CanMatch {
			get { return !ExcludedAccount && Plan is not { WithAttachments: null, WithoutAttachments: null }; }
		}

		/// <summary>
		/// Gets whether any conversation condition remains after resolving the account.
		/// </summary>
		internal bool SearchesThreads {
			get { return Plan?.ThreadQueries.Count > 0; }
		}

		/// <summary>
		/// Gets the mailbox names captured from the tree for resolving each conversation
		/// condition separately, without narrowing the account's evidence to result folders.
		/// </summary>
		internal (string Name, string Path, string FullName)? ThreadFolder { get; init; }

		/// <summary>
		/// Gets whether the replica can evaluate this account's filters without a server
		/// search. A natural topic ranks the filtered candidates separately.
		/// </summary>
		internal bool CanSearchReplica => Plan is { RequiresFuzzy: false, RequiresGmail: false } &&
			(!Plan.RequiresScope || ThreadFolder != null && SearchesThreads);

		/// <summary>
		/// Determines whether a foreground search needs live evidence after checking
		/// the inventory. Descriptions and replica label expressions stay local.
		/// </summary>
		internal bool NeedsReplicaServer (ImapCapabilities? capabilities, bool incomplete)
		{
			return Natural == null && Plan?.UsesReplicaLabels != true &&
				(!CanSearchReplica || PrefersServer (capabilities) || incomplete && Plan?.HasImapTextFallback == true);
		}

		/// <summary>
		/// Keeps the original text, sort order and filter while applying a source-specific plan.
		/// </summary>
		internal FolderQuery WithPlan (MailSearchPlan plan)
		{
			return plan == Plan ? this : this with { Plan = plan, Unsupported = plan.RequiresGmail ? Unsupported : null };
		}

		/// <summary>
		/// Resolves a single message predicate against the captured mailbox, leaving other
		/// conditions free to match different folders in the conversation.
		/// </summary>
		internal MailSearchPlan ThreadCondition (MailSearchPlan operand)
		{
			return ThreadFolder is { } folder && operand.RequiresScope ? operand.ForFolder (folder.Name, folder.Path, folder.FullName) : operand;
		}

		/// <summary>
		/// Evaluates a conversation condition without the outer view's membership filter.
		/// </summary>
		internal FolderQuery ForThread (MailSearchPlan operand)
		{
			return WithPlan (ThreadCondition (operand)) with { Filter = FolderFilter.All, ThreadFolder = null };
		}

		/// <summary>
		/// Gets the sending identities captured once for this search, before selecting individual accounts.
		/// </summary>
		internal IReadOnlyList<SendingIdentity> Identities { get; init; } = [];

		/// <summary>
		/// Resolves account terms and sending addresses. Local Folders has no single owner.
		/// </summary>
		internal FolderQuery ForAccount (MailAccount? account)
		{
			if (ReplicaPlan is { } local) {
				var query = this with { ReplicaPlan = null };

				if (account != null && local.Accounts.Contains (account.Id))
					return query.WithPlan (local.Plan).ForAccount (account);

				if (local.Plan.UsesReplicaLabels)
					return query with { Plan = null, ExcludedAccount = true };

				return query.ForAccount (account);
			}

			if (Plan is not { RequiresScope: true } plan)
				return this;

			if (plan.RequiresIdentities) {
				var addresses = Identities.Where (identity => account == null || identity.Account.Id == account.Id)
					.SelectMany (identity => new[] { identity.Address, identity.Account.EmailAddress ?? identity.Account.Login });

				plan = plan.ForIdentities (account == null ? addresses : addresses.Append (account.EmailAddress ?? account.Login));
			}

			return WithPlan (plan.ForAccount (account));
		}

		/// <summary>
		/// Gets the operator diagnostic for a Gmail-only query.
		/// </summary>
		/// <value>The reason native evaluation is required, or <see langword="null"/> for a portable plan.</value>
		internal string? Unsupported { get; private init; }

		/// <summary>
		/// Gets whether cached mail can be searched without server-only criteria.
		/// </summary>
		internal bool CanSearchCache {
			get { return Plan is { RequiresScope: false, RequiresFuzzy: false, RequiresGmail: false }; }
		}

		/// <summary>
		/// Determines whether the connected server should decide the result even if the cache is complete.
		/// </summary>
		internal bool PrefersServer (ImapCapabilities? capabilities)
		{
			return capabilities?.Contains (ImapCapability.GMailExt1) == true && Plan?.PrefersGmail == true;
		}

		/// <summary>
		/// Gets whether search criteria, relevance ranking or a membership filter can exclude rows.
		/// </summary>
		internal bool IsFiltered {
			get { return Description != null || Text.Length != 0 || Filter != FolderFilter.All; }
		}

		/// <summary>
		/// Escapes a literal search value as one quoted phrase in either dialect.
		/// </summary>
		internal static string Quote (string value)
		{
			return "\"" + value.Replace ("\\", "\\\\").Replace ("\"", "\\\"") + "\"";
		}

		/// <summary>
		/// Formats a calendar day for insertion in a search expression, independent of the display culture.
		/// </summary>
		/// <param name="day">The selected calendar day.</param>
		/// <param name="syntax">The active search dialect.</param>
		/// <returns>A Gmail slash date or an Outlook ISO date.</returns>
		internal static string FormatDate (DateOnly day, SearchSyntax syntax)
		{
			return day.ToString (syntax == SearchSyntax.Gmail ? "yyyy'/'MM'/'dd" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
		}

		/// <summary>
		/// Formats an inclusive range of receipt dates, using an exclusive upper bound for Gmail.
		/// </summary>
		internal static string ReceivedRange (DateOnly start, DateOnly end, SearchSyntax syntax)
		{
			if (syntax == SearchSyntax.Gmail)
				return "after:" + FormatDate (start, syntax) + " before:" + FormatDate (end.AddDays (1), syntax);

			return "received:" + FormatDate (start, syntax) + ".." + FormatDate (end, syntax);
		}

		/// <summary>
		/// Quotes a field value when it could otherwise introduce another search operand.
		/// </summary>
		/// <param name="value">A nonempty literal, without query delimiters added by the editor.</param>
		/// <returns>One value token, with filename wildcards preserved.</returns>
		internal static string FieldValue (string value)
		{
			bool quote = value[0] is '-' or '+' || value.StartsWith ("//", StringComparison.Ordinal) ||
				value.Any (c => char.IsWhiteSpace (c) || c is '"' or '\\' or '(' or ')' or '{' or '}' or ':');

			return quote ? Quote (value) : value;
		}

		static string Negation (SearchSyntax syntax)
		{
			return syntax == SearchSyntax.Gmail ? "-" : "NOT ";
		}

		static bool CanEdit (MailSearchExpression operand, bool remote)
		{
			if (operand.Field?.ValueKind == SearchValueKind.Semantic)
				return false;

			if (operand.Operands.Count > 0)
				return operand.Operands.All (child => CanEdit (child, remote));

			if (operand.Value is not { Length: > 0 } value || value.Trim () != value || value.Contains ('\r') || value.Contains ('\n'))
				return false;

			return operand.Field is not { } field || remote || (field.Requirement == SearchRequirement.None &&
				!field.GmailOnlyValues.Any (item => item.Value.Equals (value, StringComparison.OrdinalIgnoreCase)));
		}

		/// <summary>
		/// Separates editable search rules from the text to retain in Current query.
		/// </summary>
		/// <remarks>
		/// Only an unnegated conjunction can be split between the two editors. An alternative
		/// or negated group containing a text-only operand must stay together. Invalid input
		/// stays in the text box for the usual preview validation to explain.
		/// </remarks>
		/// <returns>The remaining text and the root group to load, or null when no rules can be extracted.</returns>
		internal static (string Text, MailSearchExpression? Rules) SplitRules (string text, SearchSyntax syntax, bool remote)
		{
			MailSearchExpression root;

			try {
				root = MailSearchPlan.ParseExpression (text, syntax);
			} catch (FormatException) {
				return (text, null);
			}

			if (root.Operands.Count == 0) {
				if (!CanEdit (root, remote))
					return (text, null);

				return (string.Empty, new MailSearchExpression (text, null, null, false, false, [root]));
			}

			if (root.MatchAny || root.Negated || root.Field != null)
				return CanEdit (root, remote) ? (string.Empty, root) : (text, null);

			var rules = new List<MailSearchExpression> ();
			var remaining = new List<string> ();

			foreach (var operand in root.Operands) {
				if (CanEdit (operand, remote))
					rules.Add (operand);
				else
					remaining.Add (operand.Text);
			}

			if (rules.Count == 0)
				return (text, null);

			if (remaining.Count == 0)
				return (string.Empty, root);

			var current = string.Join (" AND ", remaining);
			var group = rules.Count == 1 && rules[0].Operands.Count > 0 ? rules[0] : root with { Operands = rules };

			return (current, group);
		}

		/// <summary>
		/// Formats one advanced condition. Only an explicit regex comparison treats the value as a pattern.
		/// </summary>
		/// <remarks>
		/// A null field represents Anywhere. Quote its entire value so that a word such as
		/// OR or a phrase containing field syntax cannot introduce another condition.
		/// </remarks>
		/// <returns>The formatted condition, or an empty string for a blank row in the preview.</returns>
		internal static string Condition (MailSearchOperator? field, string value, bool negate, SearchSyntax syntax, bool regex = false)
		{
			if (!regex)
				value = value.Trim ();

			if (value.Length == 0)
				return string.Empty;

			string term;

			if (regex) {
				var prefix = field == null ? string.Empty : field.Name + ":";

				term = "regex:(" + prefix + "\"" + value.Replace ("\"", "\\\"") + "\")";
			} else if (field is { ValueKind: SearchValueKind.Address or SearchValueKind.Text } && value.Contains ('*')) {
				term = field.Name + ":" + Quote (value);
			} else {
				term = field == null ? Quote (value) : field.Name + ":" + FieldValue (value);
			}

			return (negate ? Negation (syntax) : string.Empty) + term;
		}

		/// <summary>
		/// Groups complete conditions and subgroups as one operand for the containing search.
		/// </summary>
		/// <remarks>
		/// Blank conditions and empty subgroups add no operands, even when negated.
		/// </remarks>
		internal static string Group (IEnumerable<string> operands, bool any, bool negate, SearchSyntax syntax)
		{
			var text = string.Join (any ? " OR " : " ", operands.Where (operand => operand.Length > 0));

			return text.Length == 0 ? string.Empty : (negate ? Negation (syntax) : string.Empty) + "(" + text + ")";
		}

		/// <summary>
		/// Narrows the current search text with the fields selected in the search options dialog.
		/// </summary>
		/// <remarks>
		/// Keep ordinary input as a whole phrase; group structured input so that an existing OR
		/// cannot bypass the new filters. Native-only Gmail terms remain in the submitted text.
		/// </remarks>
		/// <param name="text">Existing search box text, which may be empty.</param>
		/// <param name="options">Text, state, size and date restrictions to add.</param>
		/// <param name="syntax">Dialect selected for this search.</param>
		/// <param name="rules">The grouped advanced conditions, or an empty string for none.</param>
		/// <param name="searches">Definitions available to query: references in the current search.</param>
		/// <returns>Editable search text in the selected dialect.</returns>
		/// <exception cref="FormatException">
		/// The existing expression cannot be parsed or a size or date interval cannot be represented.
		/// </exception>
		internal static string AddFilters (string text, FolderSearchOptions options, SearchSyntax syntax, string rules = "", IReadOnlyList<SavedSearch>? searches = null)
		{
			var terms = new List<string> ();
			bool gmail = syntax == SearchSyntax.Gmail;

			if (!string.IsNullOrWhiteSpace (options.From))
				terms.Add ("from:" + Quote (options.From.Trim ()));

			if (!string.IsNullOrWhiteSpace (options.ListId))
				terms.Add ("listid:" + Quote (options.ListId.Trim ()));

			if (!string.IsNullOrWhiteSpace (options.To))
				terms.Add ("to:" + Quote (options.To.Trim ()));

			if (!string.IsNullOrWhiteSpace (options.Subject))
				terms.Add ("subject:" + Quote (options.Subject.Trim ()));

			if (!string.IsNullOrWhiteSpace (options.Include))
				terms.Add (Quote (options.Include.Trim ()));

			if (!string.IsNullOrWhiteSpace (options.Exclude))
				terms.Add (Negation (syntax) + Quote (options.Exclude.Trim ()));

			if (options.Unread)
				terms.Add (gmail ? "is:unread" : "read:no");

			if (options.Attachments)
				terms.Add (gmail ? "has:attachment" : "hasattachment:yes");

			if (!string.IsNullOrWhiteSpace (options.Size)) {
				if (!long.TryParse (options.Size.Trim (), NumberStyles.None, CultureInfo.InvariantCulture, out long size))
					throw new FormatException ("Enter a whole number of bytes, KB, MB or GB.");

				var prefix = gmail ? (options.Smaller ? "smaller:" : "larger:") : (options.Smaller ? "messagesize:<" : "messagesize:>");

				// Gmail's native suffixes are K and M. Use bytes for GB so native-only
				// criteria elsewhere in the query can still be submitted unchanged.
				long unit = options.Unit switch { "B" => 1, "KB" => 1024, "MB" => 1048576, "GB" => 1073741824, _ => 0 };

				if (unit == 0 || size > long.MaxValue / unit)
					throw new FormatException ("The message size is outside the supported range.");

				var quantity = gmail && options.Unit == "GB" ? size * unit : size;
				var suffix = gmail ? (options.Unit is "KB" or "MB" ? options.Unit[..1] : string.Empty) : options.Unit;

				terms.Add (prefix + quantity.ToString (CultureInfo.InvariantCulture) + suffix);
			}

			if (options.Date is { } date) {
				var day = DateOnly.FromDateTime (date);

				if (options.Days < 0 || options.Days > day.DayNumber || options.Days >= DateOnly.MaxValue.DayNumber - day.DayNumber)
					throw new FormatException ("Choose a date interval within the supported calendar range.");

				var start = day.AddDays (-options.Days);
				var end = day.AddDays (options.Days);

				terms.Add (ReceivedRange (start, end, syntax));
			}

			if (rules.Length != 0)
				terms.Add (rules);

			if (terms.Count == 0)
				return text;

			text = text.Trim ();

			if (text.Length != 0) {
				try {
					var (plan, topic) = MailSearchPlan.ParseWithRanking (text, syntax, searches ?? []);

					// A ranking topic must stay outside groups and already excludes top-level OR.
					terms.Insert (0, topic != null ? text : plan.IsStructured ? "(" + text + ")" : Quote (text));
				} catch (UnsupportedSearchOperatorException) {
					terms.Insert (0, "(" + text + ")");
				}
			}

			return string.Join (" ", terms);
		}

		/// <summary>
		/// Parses a query before replacing the current view.
		/// </summary>
		/// <remarks>
		/// Parsing does not contact the server. A remote folder can defer a recognized Gmail-only
		/// expression until its capabilities are known; malformed input is never deferred.
		/// </remarks>
		/// <param name="text">Search box text in the selected dialect.</param>
		/// <param name="field">Primary sort key.</param>
		/// <param name="descending">Whether to sort in descending order.</param>
		/// <param name="filter">Additional folder membership filter.</param>
		/// <param name="syntax">Dialect in which to interpret the text, regardless of provider.</param>
		/// <param name="remote">True for an IMAP folder, even when currently offline; false for the local archive.</param>
		/// <param name="searches">Saved criteria to resolve in this search's scope, regardless of their original locations.</param>
		/// <returns>The view settings and either a parsed plan or a deferred Gmail diagnostic.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="text"/> is null.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="syntax"/> is not a supported dialect.
		/// </exception>
		/// <exception cref="UnsupportedSearchOperatorException">
		/// A local archive search uses a Gmail-only operator.
		/// </exception>
		/// <exception cref="FormatException">
		/// The expression is invalid for this dialect, exceeds parser limits, or requests fuzzy matching in a local archive.
		/// </exception>
		internal static FolderQuery Parse (string text, MailSortField field, bool descending, FolderFilter filter, SearchSyntax syntax, bool remote,
			IReadOnlyList<SavedSearch>? searches = null)
		{
			try {
				var (plan, topic) = MailSearchPlan.ParseWithRanking (text, syntax, searches ?? []);
				var unsupported = plan.RequiresGmail ? "This search requires an online Gmail folder." : null;
				var natural = topic == null ? null : new NaturalSearch (text, topic, [], DateOnly.FromDateTime (DateTime.Today)) { Structured = true };

				if (!remote && unsupported != null)
					throw new FormatException (unsupported);

				if (!remote && plan.RequiresFuzzy)
					throw new FormatException ("Fuzzy search requires an online IMAP server advertising SEARCH=FUZZY.");

				return new FolderQuery (text, field, descending, filter, syntax) { Plan = plan, Unsupported = unsupported, Natural = natural };
			} catch (UnsupportedSearchOperatorException ex) when (remote && syntax == SearchSyntax.Gmail) {
				return new FolderQuery (text, field, descending, filter, syntax) { Unsupported = ex.Message };
			}
		}

		/// <summary>
		/// Gets the membership flags required by the view before grouping or paging IMAP matches.
		/// </summary>
		/// <param name="hideDeleted">Exclude memberships marked for deletion but not yet expunged.</param>
		internal SearchQuery MembershipFlags (bool hideDeleted)
		{
			var flags = Filter switch {
				FolderFilter.All => SearchQuery.All,
				FolderFilter.Unread => SearchQuery.NotSeen,
				FolderFilter.Flagged => SearchQuery.Flagged,
				_ => throw new ArgumentOutOfRangeException (nameof (Filter))
			};

			if (hideDeleted)
				flags = flags == SearchQuery.All ? SearchQuery.NotDeleted : flags.And (SearchQuery.NotDeleted);

			return flags;
		}

		/// <summary>
		/// Builds folder-scoped IMAP predicates for messages with and without MIME attachments.
		/// </summary>
		/// <remarks>
		/// Only native-compatible expressions can use <c>X-GM-RAW</c> as a whole. On Gmail,
		/// individual Message-ID predicates can use it in either dialect.
		/// Portable relative ages use <c>WITHIN</c> when advertised and otherwise
		/// require exact internal-date refinement. Fuzzy matching has no cache or exact-match fallback.
		/// </remarks>
		/// <param name="hideDeleted">Whether to exclude memberships carrying the IMAP deleted flag.</param>
		/// <param name="capabilities">Capabilities advertised by the live connection, or null for cache-only evaluation.</param>
		/// <returns>The attachment branches with flag filters applied and any clock needed for refinement.</returns>
		/// <exception cref="InvalidOperationException">
		/// A required capability (<c>X-GM-EXT-1</c> or <c>SEARCH=FUZZY</c>) is unavailable,
		/// or a live server was supplied for a local ranking request.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The query contains an unknown membership filter.
		/// </exception>
		internal ImapSearchCriteria Criteria (bool hideDeleted, ImapCapabilities? capabilities = null)
		{
			if (ExcludedAccount || ReplicaPlan?.Plan.UsesReplicaLabels == true || Plan?.UsesReplicaLabels == true)
				throw new InvalidOperationException ("Local Gmail labels can only be searched in the selected replica.");

			if (Description != null && capabilities != null)
				throw new InvalidOperationException ("Semantic search only uses cached mail.");

			var flags = MembershipFlags (hideDeleted);
			bool gmail = capabilities?.Contains (ImapCapability.GMailExt1) == true;

			if (Plan == null) {
				if (!gmail || Syntax != SearchSyntax.Gmail)
					throw new InvalidOperationException (Unsupported + " This search requires an online Gmail folder.");

				var raw = AddFlags (SearchQuery.GMailRawSearch (Text), flags);
				return new ImapSearchCriteria (raw, raw);
			}

			if (Plan.RequiresScope)
				throw new InvalidOperationException ("Resolve the account and folder conditions before searching IMAP.");

			if (Plan.RequiresGmail && !gmail)
				throw new InvalidOperationException (Unsupported);

			if (Plan.RequiresFuzzy && capabilities?.Contains (ImapCapability.FuzzySearch) != true)
				throw new InvalidOperationException ("This search requires an online IMAP server advertising SEARCH=FUZZY.");

			var plan = gmail ? Plan.ForGmail () : Plan;
			var yes = AddFlags (plan.WithAttachments, flags);
			var no = plan.WithAttachments == plan.WithoutAttachments ? yes : AddFlags (plan.WithoutAttachments, flags);
			var threads = plan.ThreadQueries;

			return new ImapSearchCriteria (yes, no) {
				ThreadFilters = threads.Count == 0 ? null : threads.ToDictionary (group => group,
					group => ForThread (group.Operand).Criteria (hideDeleted, capabilities)),
				AgeReference = plan.RequiresWithin && capabilities?.Contains (ImapCapability.Within) != true ? plan.ReferenceTime : null
			};
		}

		static SearchQuery? AddFlags (SearchQuery? query, SearchQuery flags)
		{
			if (query == null || flags == SearchQuery.All)
				return query;

			return query == SearchQuery.All ? flags : flags.And (query);
		}
	}
}
