// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MailKit.Search;
using MimeKit;
using MimeKit.Utils;

namespace DoodleMail.Storage {
	/// <summary>
	/// Selects the field and value vocabulary used in a mail search.
	/// </summary>
	/// <remarks>
	/// The dialect follows the user's preference, not the mailbox provider. See Google's
	/// <see href="https://support.google.com/mail/answer/7190?hl=en">Gmail search operators</see>,
	/// Microsoft's <see href="https://support.microsoft.com/en-us/outlook/getstarted/how-to-search-in-outlook">Outlook search reference</see>,
	/// and the <see href="https://support.microsoft.com/en-us/outlook/search-mail-and-people-in-outlook-com">Outlook.com AQS reference</see>.
	/// These describe the providers' search boxes, not an IMAP wire grammar.
	/// <see cref="MailSearchPlan.Parse"/> implements a subset and adds the explicit <c>fuzzy:</c> operator.
	/// </remarks>
	public enum SearchSyntax
	{
		/// <summary>
		/// Use Gmail operators such as is:unread and has:attachment.
		/// </summary>
		Gmail,

		/// <summary>
		/// Use Outlook operators such as isread:no and hasattachments:yes.
		/// </summary>
		Outlook
	}

	/// <summary>
	/// Supplies the criteria of a named search independently of its original scope and sort order.
	/// </summary>
	public interface ISavedSearch
	{
		/// <summary>
		/// Gets the case-insensitively unique name used by the query: operator.
		/// </summary>
		string Name { get; }

		/// <summary>
		/// Gets the original expression, including any relative dates or nested references.
		/// </summary>
		string Text { get; }

		/// <summary>
		/// Gets the dialect in which the expression was saved.
		/// </summary>
		SearchSyntax Syntax { get; }

		/// <summary>
		/// Gets the membership filter that must match alongside the saved expression.
		/// </summary>
		FolderFilter Filter { get; }
	}

	/// <summary>
	/// Indicates that a well-formed native Gmail expression requires the Gmail search engine.
	/// </summary>
	/// <remarks>
	/// Unlike a general <see cref="FormatException"/>, this signals that the caller may submit the
	/// original expression unchanged if the server advertises <c>X-GM-EXT-1</c>. Omitting the
	/// unsupported term would change the result, particularly under negation.
	/// </remarks>
	public sealed class UnsupportedSearchOperatorException : FormatException
	{
		/// <summary>
		/// Creates an exception describing the unsupported operator.
		/// </summary>
		/// <remarks>
		/// The message is diagnostic text, not the expression to submit to Gmail. Retain the original
		/// search text separately if native evaluation is available.
		/// </remarks>
		/// <param name="message">The explanation to present to the caller.</param>
		public UnsupportedSearchOperatorException (string message) : base (message)
		{
		}
	}

	/// <summary>
	/// Describes an operand before the search planner specializes it by attachment state.
	/// </summary>
	/// <remarks>
	/// A leaf with a value but no field searches the subject, sender or body. A leaf without
	/// a value must be kept as text, such as a proximity search. Values inside a field group
	/// inherit the enclosing field.
	/// </remarks>
	/// <param name="Text">Original spelling of this operand, including any grouping and negation.</param>
	/// <param name="Field">The resolved field for a condition or field-scoped group, or null for other operands.</param>
	/// <param name="Value">The literal phrase or decoded field value, including any separate size unit, or null for other operands.</param>
	/// <param name="Negated">Whether the operand is negated.</param>
	/// <param name="MatchAny">Whether a group combines its children with OR rather than AND.</param>
	/// <param name="Operands">The group's children in source order, or an empty list for a leaf.</param>
	public sealed record MailSearchExpression (string Text, MailSearchOperator? Field, string? Value, bool Negated,
		bool MatchAny, IReadOnlyList<MailSearchExpression> Operands)
	{
		/// <summary>
		/// Gets whether the editor must preserve the leaf's value as a regular expression.
		/// </summary>
		public bool IsRegex { get; init; }
	}

	/// <summary>
	/// Describes a message search as portable MailKit predicates for messages with and without attachments.
	/// </summary>
	/// <remarks>
	/// A null predicate means no message in that branch can match. When both properties refer to the
	/// same predicate, the caller does not need to determine whether a message has an attachment.
	/// Either branch can contain <see cref="MimeSearchQuery"/> or <see cref="FieldSearchQuery"/>
	/// filters that must be resolved locally rather than sent to IMAP.
	/// Resolve <c>me</c> with <see cref="ForIdentities"/> before <see cref="ForAccount"/> to include sending
	/// aliases. For multi-folder conversation searches, construct a <see cref="ConversationFilter"/>
	/// before calling <see cref="ForFolder"/> on the individual conditions.
	/// Apply the selected branch to the same folder membership, not to all copies of the MIME
	/// message: flags and internal dates can differ. The plan does not open a folder or negotiate
	/// server capabilities.
	/// </remarks>
	public sealed class MailSearchPlan
	{
		readonly string? gmailText;

		MailSearchPlan (SearchQuery? with, SearchQuery? without, bool structured, bool canUseGmailRaw = false, string? gmailText = null)
		{
			WithAttachments = with;
			WithoutAttachments = without;
			IsStructured = structured;
			CanUseGmailRaw = canUseGmailRaw;
			this.gmailText = gmailText;
		}

		/// <summary>
		/// Gets the predicate remaining when a message has at least one attachment.
		/// </summary>
		/// <value>The MailKit search predicate, or null if a match is impossible.</value>
		public SearchQuery? WithAttachments { get; }

		/// <summary>
		/// Gets the predicate remaining when a message has no attachment.
		/// </summary>
		/// <value>The MailKit search predicate, or null if a match is impossible.</value>
		public SearchQuery? WithoutAttachments { get; }

		/// <summary>
		/// Gets whether the text was interpreted as a search expression.
		/// </summary>
		/// <value>False for empty or ordinary whole-phrase searches.</value>
		public bool IsStructured { get; }

		/// <summary>
		/// Gets whether a Gmail-capable server can interpret the original text as a native expression.
		/// </summary>
		/// <remarks>
		/// This applies to the original text only. Use <see cref="ForGmail"/> on an
		/// <c>X-GM-EXT-1</c> connection to translate portable Message-ID conditions as well.
		/// </remarks>
		/// <value>False for plain text, Outlook syntax, and expressions using portable-only syntax.</value>
		public bool CanUseGmailRaw { get; }

		/// <summary>
		/// Gets whether Gmail's native AROUND result should supersede portable cache matches.
		/// </summary>
		public bool PrefersGmail {
			get { return gmailText != null && ContainsTerm (query => query is ProximitySearchQuery); }
		}

		/// <summary>
		/// Identifies a conversation condition that must be evaluated before filtering individual results.
		/// </summary>
		/// <remarks>
		/// This is not an IMAP FILTER. Evaluate the operand against visible memberships in the
		/// selected folders of one account, then extend its matches to the rest of each conversation.
		/// </remarks>
		public sealed class ThreadQuery : FilterSearchQuery
		{
			/// <summary>
			/// Gets the independent message predicate, including its own attachment branches.
			/// </summary>
			public MailSearchPlan Operand { get; }

			/// <summary>
			/// Captures the complete expression inside one thread group.
			/// </summary>
			internal ThreadQuery (MailSearchPlan operand) : base ("thread")
			{
				Operand = operand;
			}
		}

		/// <summary>
		/// Gets the independent conversation conditions, counting a condition shared by both attachment branches once.
		/// </summary>
		public IReadOnlyList<ThreadQuery> ThreadQueries {
			get {
				var groups = new List<ThreadQuery> ();

				CollectThreads (WithAttachments, groups);

				if (WithoutAttachments != WithAttachments)
					CollectThreads (WithoutAttachments, groups);

				return groups;
			}
		}

		static void CollectThreads (SearchQuery? query, List<ThreadQuery> groups)
		{
			if (query is ThreadQuery group) {
				if (!groups.Contains (group))
					groups.Add (group);
			} else if (query is BinarySearchQuery binary) {
				CollectThreads (binary.Left, groups);
				CollectThreads (binary.Right, groups);
			} else if (query is UnarySearchQuery unary) {
				CollectThreads (unary.Operand, groups);
			}
		}

		/// <summary>
		/// Separates a conversation expression into independent message searches for a multi-folder scope.
		/// </summary>
		/// <remarks>
		/// Resolve account identities first, but resolve folder names on each condition separately.
		/// A folder inside a thread group restricts its evidence, not where the results may appear.
		/// </remarks>
		public sealed class ConversationFilter
		{
			readonly List<MailSearchPlan> conditions = [];
			readonly HashSet<int> expand = [];
			readonly Dictionary<SearchQuery, int> positions = [];
			readonly Func<bool?[], bool?> matches;
			readonly DateTimeOffset reference;
			readonly bool replicaLabels;

			/// <summary>
			/// Compiles the Boolean combinations, leaving each complete message predicate to the folder's search engine.
			/// </summary>
			public ConversationFilter (MailSearchPlan plan, FolderFilter filter)
			{
				ArgumentNullException.ThrowIfNull (plan);

				reference = plan.ReferenceTime;
				replicaLabels = plan.UsesReplicaLabels;

				if (filter != FolderFilter.All) {
					var flag = filter switch {
						FolderFilter.Unread => SearchQuery.NotSeen,
						FolderFilter.Flagged => SearchQuery.Flagged,
						_ => throw new ArgumentOutOfRangeException (nameof (filter))
					};

					plan = Combine (plan, Both (flag), true);
				}

				var with = Compile (plan.WithAttachments);

				if (SamePredicate (plan.WithAttachments, plan.WithoutAttachments)) {
					matches = with;
				} else {
					var without = Compile (plan.WithoutAttachments);
					int attached = conditions.Count;

					conditions.Add (new MailSearchPlan (SearchQuery.All, null, true) { ReferenceTime = reference });
					matches = values => values[attached] switch {
						true => with (values),
						false => without (values),
						null => with (values) == without (values) ? with (values) : null
					};
				}

				Conditions = conditions.AsReadOnly ();
			}

			/// <summary>
			/// Gets the message searches to run on every selected folder. The view filter is
			/// included as a per-result condition, never as a restriction on conversation evidence.
			/// </summary>
			public IReadOnlyList<MailSearchPlan> Conditions { get; }

			Func<bool?[], bool?> Compile (SearchQuery? query)
			{
				if (query == null || query == SearchQuery.All)
					return _ => query != null;

				if (positions.TryGetValue (query, out int position))
					return values => values[position];

				if (query is ThreadQuery group) {
					expand.Add (conditions.Count);
					conditions.Add (group.Operand);
				} else {
					var plan = new MailSearchPlan (query, query, true) { ReferenceTime = reference, UsesReplicaLabels = replicaLabels };

					if (!plan.ContainsTerm (term => term is ThreadQuery)) {
						conditions.Add (plan);
					} else if (query is BinarySearchQuery binary) {
						var left = Compile (binary.Left);
						var right = Compile (binary.Right);

						return binary.Term == SearchTerm.And ? values => left (values) & right (values) : values => left (values) | right (values);
					} else if (query is UnarySearchQuery { Term: SearchTerm.Not } not) {
						var operand = Compile (not.Operand);

						return values => !operand (values);
					} else {
						throw new InvalidOperationException ("Unexpected conversation expression.");
					}
				}

				position = conditions.Count - 1;
				positions.Add (query, position);
				return values => values[position];
			}

			/// <summary>
			/// Applies the complete condition results to the candidate memberships of one account.
			/// </summary>
			/// <remarks>
			/// Keys must distinguish copies in different folders. Never supply incomplete results:
			/// absence from a set is evidence for negation. Candidates may be narrowed by the view filter.
			/// </remarks>
			/// <returns>Matching candidates in input order.</returns>
			public List<T> Select<T> (MailThreadIndex<T> index, IEnumerable<T> candidates,
				IReadOnlyList<HashSet<T>> hits, CancellationToken token) where T : notnull
			{
				return SelectConfirmed (index, candidates, hits, null, token).Matches;
			}

			/// <summary>
			/// Selects confirmed memberships and counts results that depend on unavailable evidence.
			/// </summary>
			/// <remarks>
			/// A conversation with a confirmed hit satisfies its thread condition even if another
			/// member is unknown. Without a hit, missing evidence cannot prove the negated condition.
			/// </remarks>
			public (List<T> Matches, int Unknown) SelectConfirmed<T> (MailThreadIndex<T> index, IEnumerable<T> candidates,
				IReadOnlyList<HashSet<T>> hits, IReadOnlyList<HashSet<T>>? unknown, CancellationToken token) where T : notnull
			{
				return SelectConfirmed (index, candidates, hits, unknown, null, token);
			}

			/// <summary>
			/// Reports undecided occurrences individually so a confirmed Gmail placement can
			/// take precedence over an undecided placement of the same logical message.
			/// </summary>
			internal (List<T> Matches, int Unknown) SelectConfirmed<T> (MailThreadIndex<T> index, IEnumerable<T> candidates,
				IReadOnlyList<HashSet<T>> hits, IReadOnlyList<HashSet<T>>? unknown, Action<T>? undecided,
				CancellationToken cancellationToken) where T : notnull
			{
				if (hits.Count != conditions.Count || (unknown != null && unknown.Count != hits.Count))
					throw new ArgumentException ("Expected a complete result for every condition.", nameof (hits));

				var sets = hits.ToArray ();
				var pending = unknown?.ToArray ();
				var values = new bool?[sets.Length];
				var result = new List<T> ();
				int unresolved = 0;

				foreach (int i in expand) {
					sets[i] = index.Expand (sets[i], cancellationToken);

					if (pending != null && pending[i].Count > 0)
						pending[i] = index.Expand (pending[i], cancellationToken);
				}

				foreach (var key in candidates) {
					cancellationToken.ThrowIfCancellationRequested ();

					for (int i = 0; i < sets.Length; i++)
						values[i] = sets[i].Contains (key) ? true : pending?[i].Contains (key) == true ? null : false;

					switch (matches (values)) {
					case true: result.Add (key); break;
					case null:
						undecided?.Invoke (key);
						unresolved++;
						break;
					}
				}

				return (result, unresolved);
			}
		}

		internal sealed class GmailLabelQuery : FilterSearchQuery
		{
			/// <summary>
			/// Captures an exact label name for evaluation against shared Gmail state, not IMAP keywords.
			/// </summary>
			internal GmailLabelQuery (string label) : base (label)
			{
			}
		}

		sealed class ScopeQuery : FilterSearchQuery
		{
			readonly Regex? pattern;

			/// <summary>
			/// Gets the scope field whose literal value is stored in the filter name.
			/// </summary>
			public SearchValueKind Kind { get; }

			/// <summary>
			/// Captures a scope condition for evaluation before opening any mailbox.
			/// </summary>
			public ScopeQuery (SearchValueKind kind, string value, Regex? pattern = null) : base (value)
			{
				Kind = kind;
				this.pattern = pattern;
			}

			/// <summary>
			/// Tests a single name, path or account address without expanding the search scope.
			/// </summary>
			public bool Matches (string? candidate)
			{
				if (candidate == null)
					return false;

				return pattern?.IsMatch (candidate) ?? (Kind == SearchValueKind.Account ?
					candidate.Contains (Name, StringComparison.OrdinalIgnoreCase) : candidate.Equals (Name, StringComparison.OrdinalIgnoreCase));
			}
		}

		/// <summary>
		/// Gets whether account, identity or folder conditions still need to be resolved before searching mail.
		/// </summary>
		public bool RequiresScope {
			get { return ContainsTerm (query => query is ScopeQuery); }
		}

		/// <summary>
		/// Gets whether an address field uses the current account's sending identities.
		/// </summary>
		public bool RequiresIdentities {
			get { return ContainsTerm (query => query is ScopeQuery { Kind: SearchValueKind.Address }); }
		}

		static SearchQuery? ResolveScope (SearchQuery? query, SearchValueKind kind, Func<ScopeQuery, SearchQuery?> resolve)
		{
			if (query is ScopeQuery scope && scope.Kind == kind)
				return resolve (scope);

			if (query is ThreadQuery group) {
				var inner = group.Operand.ResolveScope (kind, resolve);

				if (inner.WithAttachments == inner.WithoutAttachments && (inner.WithAttachments == null || inner.WithAttachments == SearchQuery.All))
					return inner.WithAttachments;

				return inner == group.Operand ? group : new ThreadQuery (inner);
			}

			if (query is BinarySearchQuery binary) {
				var left = ResolveScope (binary.Left, kind, resolve);
				var right = ResolveScope (binary.Right, kind, resolve);

				if (left != binary.Left || right != binary.Right)
					return Combine (left, right, binary.Term == SearchTerm.And);
			} else if (query is UnarySearchQuery { Term: SearchTerm.Not } unary) {
				var operand = ResolveScope (unary.Operand, kind, resolve);

				if (operand != unary.Operand)
					return Negate (operand);
			}

			return query;
		}

		MailSearchPlan ResolveScope (SearchValueKind kind, Func<ScopeQuery, SearchQuery?> resolve)
		{
			var with = ResolveScope (WithAttachments, kind, resolve);
			var without = WithAttachments == WithoutAttachments ? with : ResolveScope (WithoutAttachments, kind, resolve);

			if (with == WithAttachments && without == WithoutAttachments)
				return this;

			return new MailSearchPlan (with, SamePredicate (with, without) ? with : without, IsStructured) {
				ReferenceTime = ReferenceTime, UsesReplicaLabels = UsesReplicaLabels
			};
		}

		/// <summary>
		/// Requires an additional predicate on the same membership in both attachment branches.
		/// </summary>
		/// <remarks>
		/// Use this for view filters before grouping matching occurrences. The original clock
		/// still governs relative dates. A restricted plan cannot be replaced by its original
		/// Gmail search text because that text does not include the added condition.
		/// </remarks>
		/// <param name="condition">A predicate supported by the target store, such as unread or flagged.</param>
		/// <returns>The conjunction, or this plan for an unrestricted view.</returns>
		public MailSearchPlan WithCondition (SearchQuery condition)
		{
			ArgumentNullException.ThrowIfNull (condition);

			if (condition == SearchQuery.All)
				return this;

			var plan = Combine (this, Both (condition), true);

			plan.ReferenceTime = ReferenceTime;
			plan.UsesReplicaLabels = UsesReplicaLabels;

			return plan;
		}

		/// <summary>
		/// Binds the resolved attachment branches to the submitted search's clock. The
		/// resulting predicates are local evidence, never a new native Gmail expression.
		/// </summary>
		internal static MailSearchPlan FromImapResults (SearchQuery? with, SearchQuery? without, DateTimeOffset reference)
		{
			return new MailSearchPlan (with, without, true) { ReferenceTime = reference };
		}

		/// <summary>
		/// Resolves account conditions and uses the configured address for <c>me</c> when no aliases were supplied.
		/// </summary>
		/// <remarks>
		/// Resolve accounts first so excluded accounts need no folder lookup. The original plan
		/// remains reusable for other accounts with the same reference time.
		/// </remarks>
		/// <param name="account">The owning IMAP account, or null for Local Folders, including POP downloads.</param>
		/// <returns>The remaining plan, with both attachment branches null if this account cannot match.</returns>
		public MailSearchPlan ForAccount (MailAccount? account)
		{
			var plan = RequiresIdentities ? ForIdentities (account == null ? [] : [account.EmailAddress ?? account.Login]) : this;

			if (account?.Provider == MailHost.Pop3)
				account = null;

			var address = account?.EmailAddress ?? account?.Login;
			var label = account == null ? "Local Folders" : account.Description.Trim ();

			return plan.ResolveScope (SearchValueKind.Account, scope => scope.Matches (label) || scope.Matches (address) ? SearchQuery.All : null);
		}

		static SearchQuery AddressCondition (string field, string value)
		{
			switch (field) {
			case "from": return SearchQuery.FromContains (value);
			case "to": return SearchQuery.ToContains (value);
			case "cc": return SearchQuery.CcContains (value);
			case "bcc": return SearchQuery.BccContains (value);
			case "recipient" or "participant":
				var recipients = SearchQuery.ToContains (value).Or (SearchQuery.CcContains (value)).Or (SearchQuery.BccContains (value));

				return field == "participant" ? SearchQuery.FromContains (value).Or (recipients) : recipients;
			case "replyto": return SearchQuery.HeaderContains ("Reply-To", value);
			case "sender": return SearchQuery.HeaderContains ("Sender", value);
			default: throw new ArgumentOutOfRangeException (nameof (field));
			}
		}

		/// <summary>
		/// Replaces <c>me</c> in address fields with alternatives for the supplied sending addresses.
		/// </summary>
		/// <remarks>
		/// Call before <see cref="ForAccount"/> to include aliases. Only mailbox addresses are used,
		/// not display names or bare login names. With no usable addresses a positive condition cannot match.
		/// </remarks>
		public MailSearchPlan ForIdentities (IEnumerable<string> addresses)
		{
			var mailboxes = new HashSet<string> (StringComparer.OrdinalIgnoreCase);

			foreach (var address in addresses) {
				if (MailboxAddress.TryParse (address, out var mailbox) && mailbox.Address.Contains ('@'))
					mailboxes.Add (mailbox.Address);
			}

			return ResolveScope (SearchValueKind.Address, field => {
				SearchQuery? result = null;

				foreach (var mailbox in mailboxes)
					result = Combine (result, AddressCondition (field.Name, mailbox), false);

				return result;
			});
		}

		/// <summary>
		/// Resolves folder conditions against a leaf name or full path, using equality unless a pattern was specified.
		/// </summary>
		/// <remarks>
		/// Apply to every eligible folder after resolving the account. Identical names in different
		/// branches match independently, without changing the source membership of any result.
		/// </remarks>
		/// <param name="name">The displayed folder name without any parents.</param>
		/// <param name="path">The slash-separated display path relative to the account root.</param>
		/// <param name="fullName">The native mailbox path, which may use another delimiter or escaping.</param>
		/// <returns>The remaining plan, with both attachment branches null if this folder cannot match.</returns>
		public MailSearchPlan ForFolder (string name, string path, string fullName)
		{
			return ResolveScope (SearchValueKind.Folder, scope => scope.Matches (name) || scope.Matches (path) || scope.Matches (fullName) ? SearchQuery.All : null);
		}

		/// <summary>
		/// Marks complete identifiers so a header: substring search never becomes an exact ID lookup.
		/// </summary>
		internal sealed class IdentifierSearchQuery : HeaderSearchQuery
		{
			/// <summary>
			/// Searches the specified header for a validated identifier including its angle brackets.
			/// </summary>
			internal IdentifierSearchQuery (string field, string bracketed) : base (field, bracketed)
			{
			}
		}

		static string? GmailMessageId (string bracketed)
		{
			var id = bracketed.AsSpan ()[1..^1];

			// Never expose a search delimiter in an identifier as Gmail query syntax.
			if (id.ContainsAny ('"', '\\'))
				return null;

			return id.ContainsAny ("(){}:") ? $"rfc822msgid:\"{id}\"" : $"rfc822msgid:{id}";
		}

		[return: NotNullIfNotNull (nameof (query))]
		static SearchQuery? TranslateMessageIds (SearchQuery? query)
		{
			if (query is IdentifierSearchQuery { Field: "Message-Id" } header && GmailMessageId (header.Value) is { } term)
				return SearchQuery.GMailRawSearch (term);

			if (query is BinarySearchQuery binary) {
				var left = TranslateMessageIds (binary.Left);
				var right = TranslateMessageIds (binary.Right);

				if (left != binary.Left || right != binary.Right)
					return new BinarySearchQuery (binary.Term, left, right);
			} else if (query is UnarySearchQuery unary) {
				var operand = TranslateMessageIds (unary.Operand);

				if (operand != unary.Operand)
					return new UnarySearchQuery (unary.Term, operand);
			}

			return query;
		}

		/// <summary>
		/// Selects the search plan to execute on a server advertising X-GM-EXT-1.
		/// </summary>
		/// <remarks>
		/// Native Gmail expressions use X-GM-RAW. In other expressions, including expanded saved
		/// searches, only individual Message-ID predicates are translated to rfc822msgid:.
		/// The portable predicates remain available for the cache and other accounts.
		/// </remarks>
		/// <returns>A plan with the same reference time, or this plan if no translation is needed.</returns>
		public MailSearchPlan ForGmail ()
		{
			var with = gmailText != null ? SearchQuery.GMailRawSearch (gmailText) : TranslateMessageIds (WithAttachments);
			var without = gmailText != null || WithAttachments == WithoutAttachments ? with : TranslateMessageIds (WithoutAttachments);

			if (with == WithAttachments && without == WithoutAttachments)
				return this;

			return new MailSearchPlan (with, without, IsStructured) { ReferenceTime = ReferenceTime };
		}

		/// <summary>
		/// Gets the UTC instant captured once when this plan was parsed.
		/// </summary>
		/// <remarks>
		/// Reuse this instant for every local comparison, including later fetch batches. A server
		/// evaluating native <c>OLDER</c> or <c>YOUNGER</c> uses its own clock instead.
		/// </remarks>
		/// <value>The reference for local calendar periods and relative age comparisons across folder sources.</value>
		public DateTimeOffset ReferenceTime { get; private set; }

		/// <summary>
		/// Evaluates an RFC 5032 age predicate against a message's internal date.
		/// </summary>
		/// <remarks>
		/// Both directions include the cutoff. The comparison uses UTC instants at whole-second
		/// precision, independent of the offsets and fractional seconds in the input dates.
		/// </remarks>
		/// <param name="age">A MailKit OLDER or YOUNGER predicate with its interval in seconds.</param>
		/// <param name="reference">The reference time for the entire query.</param>
		/// <param name="internalDate">The message's receipt instant, not its sender's Date header.</param>
		/// <returns>True when the internal date meets the age criterion.</returns>
		/// <exception cref="ArgumentNullException">
		/// The age predicate is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The predicate is not OLDER or YOUNGER.
		/// </exception>
		public static bool MatchesAge (NumericSearchQuery age, DateTimeOffset reference, DateTimeOffset internalDate)
		{
			ArgumentNullException.ThrowIfNull (age);

			long seconds = reference.ToUnixTimeSeconds () - internalDate.ToUnixTimeSeconds ();

			return age.Term switch {
				SearchTerm.Older => seconds >= 0 && (ulong) seconds >= age.Value,
				SearchTerm.Younger => seconds < 0 || (ulong) seconds <= age.Value,
				_ => throw new ArgumentException ("Expected an OLDER or YOUNGER predicate.", nameof (age))
			};
		}

		/// <summary>
		/// Gets whether either possible attachment state requires fuzzy matching.
		/// </summary>
		/// <remarks>
		/// A true value requires <c>SEARCH=FUZZY</c> for IMAP execution. Exact matching is not a
		/// fallback: the server decides what counts as an approximate match.
		/// </remarks>
		/// <value>True if a remaining predicate contains FUZZY, including within Boolean expressions.</value>
		public bool RequiresFuzzy {
			get { return ContainsTerm (query => query.Term == SearchTerm.Fuzzy); }
		}

		/// <summary>
		/// Gets whether IMAP BODY or HEADER can supply missing substring evidence.
		/// </summary>
		public bool HasImapTextFallback {
			get { return ContainsTerm (CanCompleteImapText); }
		}

		/// <summary>
		/// Checks whether a live substring search can settle this operand. Exact identifiers
		/// and local patterns cannot be decided by a server substring match.
		/// </summary>
		internal static bool CanCompleteImapText (SearchQuery query)
		{
			return query.Term == SearchTerm.BodyContains || query is HeaderSearchQuery and not IdentifierSearchQuery;
		}

		/// <summary>
		/// Gets whether a search requires native Gmail evaluation.
		/// </summary>
		/// <remarks>
		/// A query: operand sends only the referenced expression, never the saved name.
		/// </remarks>
		public bool RequiresGmail {
			get { return ContainsTerm (query => query.Term == SearchTerm.GMailRaw); }
		}

		/// <summary>
		/// Gets whether the original expression used local Gmail labels, even if a branch
		/// was simplified away. Its original text must stay in the selected replica.
		/// </summary>
		public bool UsesReplicaLabels { get; private set; }

		/// <summary>
		/// Gets whether the result message requires a relative internal-date comparison.
		/// </summary>
		/// <remarks>
		/// Without <c>WITHIN</c>, a calendar-date search can select candidates but cannot settle
		/// a rolling interval. Compare their internal dates using <see cref="MatchesAge"/>.
		/// Check each conversation operand separately: its dates belong to other messages.
		/// </remarks>
		/// <value>True if a remaining predicate contains an RFC 5032 OLDER or YOUNGER term.</value>
		public bool RequiresWithin {
			get { return ContainsTerm (query => query.Term is SearchTerm.Older or SearchTerm.Younger, false); }
		}

		/// <summary>
		/// Gets whether this scan needs draft metadata. Conversation operands run their own scans.
		/// </summary>
		internal bool TestsDraft {
			get { return ContainsTerm (query => query.Term is SearchTerm.Draft or SearchTerm.NotDraft, false); }
		}

		bool ContainsTerm (Func<SearchQuery, bool> matches, bool includeThreads = true)
		{
			return ContainsTerm (WithAttachments, matches, includeThreads) ||
				(WithoutAttachments != WithAttachments && ContainsTerm (WithoutAttachments, matches, includeThreads));
		}

		static bool ContainsTerm (SearchQuery? query, Func<SearchQuery, bool> matches, bool includeThreads)
		{
			if (query == null)
				return false;

			if (matches (query))
				return true;

			return query switch {
				ThreadQuery group => includeThreads && group.Operand.ContainsTerm (matches),
				BinarySearchQuery binary => ContainsTerm (binary.Left, matches, includeThreads) || ContainsTerm (binary.Right, matches, includeThreads),
				UnarySearchQuery unary => ContainsTerm (unary.Operand, matches, includeThreads),
				_ => false
			};
		}

		/// <summary>
		/// Validates a complete message identifier for a messageid: or references: search.
		/// </summary>
		/// <param name="value">A bare identifier or a single identifier in angle brackets.</param>
		/// <returns>The identifier without brackets, or null for incomplete or multiple identifiers.</returns>
		public static string? NormalizeMessageId (string? value)
		{
			var id = value?.Trim (' ', '\t');

			if (string.IsNullOrEmpty (id))
				return null;

			if (id[0] == '<' && id[^1] == '>')
				id = id[1..^1];

			int at = id.IndexOf ('@');

			if (at <= 0 || at == id.Length - 1 || at != id.LastIndexOf ('@') ||
				id.Any (c => c is '<' or '>' || char.IsWhiteSpace (c) || char.IsControl (c)))
				return null;

			// MimeKit also accepts a leading identifier followed by other header text.
			return MimeUtils.ParseMessageId (id) == id ? id : null;
		}

		/// <summary>
		/// Parses a Gmail or Outlook expression without contacting a mail store.
		/// </summary>
		/// <remarks>
		/// Plain text matches the entire phrase in subject, sender or body. Use <c>body:</c>
		/// in either syntax to search only the body. Outlook also accepts <c>content:</c>.
		/// Structured searches support quoted phrases, parentheses, negation, implicit or explicit
		/// AND, and OR, in descending precedence. Write Boolean keywords in uppercase to distinguish
		/// them from prose.
		/// Gmail after/before compare the received calendar date (inclusive/exclusive); Outlook
		/// sent/received accept a period or an inclusive <c>start..end</c> range with either end optional.
		/// A year, year-month or named period such as <c>"last week"</c> selects the entire period
		/// in Outlook syntax and its first day as a boundary in Gmail syntax. Relative dates use
		/// the local day at parse time and the current culture's first day of the week.
		/// Full dates use year-month-day or US month/day/year; Gmail also accepts year/month/day. Size comparisons
		/// are strict, use the whole message size in bytes, and use powers of 1024 for unit suffixes.
		/// Outlook permits a space between the quantity and unit. Gmail exact-word (+word)
		/// searches require Gmail server evaluation. NEAR/n and ADJ/n allow up to n intervening
		/// words in either order or in the given order, respectively. Gmail AROUND searches
		/// use native evaluation when available and the same word-gap rules otherwise.
		/// In either syntax an unquoted word can have a leading or trailing asterisk or both.
		/// Address fields also accept <c>*@example.org</c> for an exact mailbox domain.
		/// Gmail newer_than/older_than accept positive day counts as fixed 24-hour durations;
		/// months, years and day counts beyond the portable seconds limit require Gmail.
		/// In both dialects, <c>recipient:</c> searches To, Cc and Bcc, and <c>participant:</c>
		/// also searches From. Only <c>sender:</c> and <c>replyto:</c> search the corresponding
		/// Sender and Reply-To headers; neither falls back to From.
		/// <c>header:Name:text</c> searches for a substring in any occurrence of the named
		/// message header. Quote the text or the whole name and value to include spaces.
		/// <c>messageid:</c> matches the complete MIME Message-ID. Gmail syntax also accepts
		/// <c>rfc822msgid:</c> as an alias. <c>references:</c> looks
		/// for that identifier in either References or In-Reply-To, not the message's own ID.
		/// Both dialects accept <c>listid:</c>, which matches a complete bracketed identifier
		/// in the List-Id header rather than searching its display name.
		/// Both also support <c>filename:</c> or <c>attachment:</c> for attachment name substrings or whole-name
		/// patterns containing asterisks, <c>ext:</c> for final extensions and <c>mimetype:</c>
		/// for body parts including inline parts, such as <c>image/*</c>.
		/// Answered and draft searches check membership state. Forwarded searches check
		/// the IMAP <c>$Forwarded</c> keyword. Signed and encrypted searches
		/// check the outer MIME wrapper without verifying signatures or decrypting content.
		/// In either dialect, <c>fuzzy:</c> applies IMAP fuzzy matching to a word, quoted
		/// phrase or parenthesized text expression. Non-text criteria may be combined outside
		/// the fuzzy group. Fuzzy expressions cannot be sent as native Gmail syntax.
		/// In <c>regex:(...)</c>, each pattern uses culture-invariant, case-insensitive,
		/// non-backtracking matching. A regex group cannot contain fuzzy or nested regex groups.
		/// A <c>thread:(...)</c> group tests for at least one matching member in the selected folders of one account.
		/// Different groups may match different messages in the same conversation.
		/// </remarks>
		/// <param name="text">The search box text. Empty input matches every message.</param>
		/// <param name="syntax">The selected field vocabulary.</param>
		/// <returns>The predicates to execute for the two attachment states.</returns>
		/// <exception cref="ArgumentNullException">
		/// The text is null.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The syntax is not a defined dialect.
		/// </exception>
		/// <exception cref="UnsupportedSearchOperatorException">
		/// A recognized Gmail operator or value in a native expression requires server evaluation.
		/// </exception>
		/// <exception cref="FormatException">
		/// The expression is malformed, mixes dialects, or exceeds the size or nesting limits.
		/// </exception>
		/// <example>
		/// <code>
		/// var gmail = MailSearchPlan.Parse ("subject:\"release notes\" has:attachment", SearchSyntax.Gmail);
		/// var outlook = MailSearchPlan.Parse ("subject:\"release notes\" hasattachment:yes", SearchSyntax.Outlook);
		/// </code>
		/// Both plans require a subject match when an attachment is present and cannot match
		/// a message without attachments.
		/// </example>
		public static MailSearchPlan Parse (string text, SearchSyntax syntax)
		{
			return ParseWithSavedSearches (text, syntax, []);
		}

		/// <summary>
		/// Parses a folder search for the Gmail replica, including exact tag: names in either
		/// dialect and label: names in Gmail syntax.
		/// </summary>
		/// <remarks>
		/// Only the replica understands these local label predicates. Resolve account and folder
		/// conditions before evaluating them. Never submit a plan using local labels as an IMAP search.
		/// In a mixed-account scope, never fall back to sending a label to a different account.
		/// </remarks>
		/// <returns>A local plan, or null to use the ordinary parser for ranked or server searches.</returns>
		/// <exception cref="FormatException">
		/// The expression is invalid or a mixed-account label search cannot run locally.
		/// </exception>
		public static MailSearchPlan? ParseGmailReplica (string text, SearchSyntax syntax, IReadOnlyList<ISavedSearch> searches, bool mixedAccounts = false)
		{
			ArgumentNullException.ThrowIfNull (searches);

			var now = DateTimeOffset.UtcNow;
			var references = new References (searches) { GmailReplica = true };
			var parser = CreateParser (text, syntax, now.LocalDateTime.Date, references);
			MailSearchPlan? plan;

			try {
				plan = parser.Parse ();
			} catch (UnsupportedSearchOperatorException) {
				plan = null;
			}

			if (plan == null || parser.Topic != null || plan.RequiresGmail || plan.RequiresFuzzy) {
				if (mixedAccounts && references.UsesReplicaLabels)
					throw new FormatException ("A cross-account Gmail label search requires filters that can be evaluated offline.");
				return null;
			}

			plan.ReferenceTime = now;
			plan.UsesReplicaLabels = references.UsesReplicaLabels;

			foreach (var group in plan.ThreadQueries) {
				group.Operand.ReferenceTime = now;
				group.Operand.UsesReplicaLabels = references.UsesReplicaLabels;
			}

			return plan;
		}

		/// <summary>
		/// Detects explicit search syntax while editing, without building predicates,
		/// expanding saved searches or evaluating regular expressions.
		/// </summary>
		/// <remarks>
		/// An unfinished field or group still indicates structured input. Submit the text
		/// to the normal parser for validation before executing it.
		/// </remarks>
		/// <param name="text">The current search box text.</param>
		/// <param name="syntax">The dialect used to recognize operators.</param>
		/// <returns>False for empty input or an ordinary unquoted phrase.</returns>
		/// <exception cref="FormatException">
		/// The text exceeds the input limits or contains a malformed quoted value.
		/// </exception>
		public static bool HasExplicitSyntax (string text, SearchSyntax syntax)
		{
			return CreateParser (text, syntax, DateTime.Today).Tokenize ();
		}

		/// <summary>
		/// Detects a semantic: field while editing, ignoring quoted text and other fields' values.
		/// </summary>
		/// <remarks>
		/// An unfinished value still selects structured search. Parse the full expression before use.
		/// </remarks>
		/// <exception cref="FormatException">
		/// The input exceeds the parser limits or contains an invalid value before the field.
		/// </exception>
		public static bool HasSemanticOperator (string text, SearchSyntax syntax)
		{
			ArgumentNullException.ThrowIfNull (text);

			if (!text.Contains ("semantic:", StringComparison.OrdinalIgnoreCase))
				return false;

			return CreateParser (text, syntax, DateTime.Today).Tokenize (semanticOnly: true);
		}

		/// <summary>
		/// Parses an expression with named searches available as query: operands.
		/// </summary>
		/// <remarks>
		/// Each reference matches its own expression and flag filter as one operand. Nested searches
		/// share the outer query's clock and parsing limits. No saved folder or sort order is applied.
		/// </remarks>
		/// <param name="text">The expression to evaluate.</param>
		/// <param name="syntax">The outer expression's dialect.</param>
		/// <param name="searches">Saved definitions with case-insensitively unique names.</param>
		/// <returns>The combined predicates for both attachment states.</returns>
		/// <exception cref="FormatException">
		/// A reference is missing or circular, the expression is malformed, or expansion exceeds parser limits.
		/// </exception>
		public static MailSearchPlan ParseWithSavedSearches (string text, SearchSyntax syntax, IReadOnlyList<ISavedSearch> searches)
		{
			var (plan, topic) = ParseWithRanking (text, syntax, searches);

			if (topic != null)
				throw new FormatException ("The semantic: operator requires a search that ranks cached mail.");

			return plan;
		}

		/// <summary>
		/// Parses mail filters and an optional semantic: topic for local ranking.
		/// </summary>
		/// <remarks>
		/// Apply the predicates first, then rank the matching cached messages by the returned topic.
		/// Only one top-level topic is allowed. It cannot be negated, used as an alternative or
		/// expanded from a query: reference. Never submit a ranked expression to a server.
		/// </remarks>
		/// <param name="text">The complete search expression.</param>
		/// <param name="syntax">The dialect of the outer expression.</param>
		/// <param name="searches">Saved predicates available to query: references.</param>
		/// <returns>The candidate predicates and the unquoted topic, or null for an ordinary search.</returns>
		/// <exception cref="FormatException">
		/// The expression is invalid or the topic cannot be applied to the entire set of matches.
		/// </exception>
		public static (MailSearchPlan Plan, string? Topic) ParseWithRanking (string text, SearchSyntax syntax, IReadOnlyList<ISavedSearch> searches)
		{
			ArgumentNullException.ThrowIfNull (searches);

			var now = DateTimeOffset.UtcNow;
			var parser = CreateParser (text, syntax, now.LocalDateTime.Date, searches.Count == 0 ? null : new References (searches));
			var plan = parser.Parse ();

			if (parser.Topic != null && (plan.RequiresGmail || plan.RequiresFuzzy || plan.ThreadQueries.Count != 0))
				throw new FormatException ("The semantic: operator cannot be combined with server-only or thread filters.");

			plan.ReferenceTime = now;
			foreach (var group in plan.ThreadQueries)
				group.Operand.ReferenceTime = now;

			return (plan, parser.Topic);
		}

		/// <summary>
		/// Parses a query for editing, retaining its Boolean structure and original field values.
		/// </summary>
		/// <remarks>
		/// Unlike an executable search plan, this tree can also describe valid Gmail-only terms.
		/// Parsing for execution does not allocate an editing tree.
		/// </remarks>
		/// <param name="text">The complete search text.</param>
		/// <param name="syntax">The dialect used to interpret the expression.</param>
		/// <returns>The expression tree, or a single literal leaf for plain or empty text.</returns>
		/// <exception cref="ArgumentNullException">
		/// The search text is null.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The syntax is not a defined dialect.
		/// </exception>
		/// <exception cref="FormatException">
		/// The expression is malformed, mixes dialects or exceeds the parser limits.
		/// </exception>
		public static MailSearchExpression ParseExpression (string text, SearchSyntax syntax)
		{
			return CreateParser (text, syntax, DateTime.Today).ParseExpression ();
		}

		static Parser CreateParser (string text, SearchSyntax syntax, DateTime today, References? references = null)
		{
			ArgumentNullException.ThrowIfNull (text);

			if (syntax is not (SearchSyntax.Gmail or SearchSyntax.Outlook))
				throw new ArgumentOutOfRangeException (nameof (syntax));

			if (text.Length > 16384)
				throw new FormatException ("The search text is too long.");

			if (text.Any (c => char.IsControl (c) && !char.IsWhiteSpace (c)))
				throw new FormatException ("Control characters are not allowed in search text.");

			return new Parser (text, syntax, today, references);
		}

		static MailSearchPlan Both (SearchQuery query, bool structured = true)
		{
			return new MailSearchPlan (query, query, structured);
		}

		static SearchQuery Phrase (string text)
		{
			return SearchQuery.SubjectContains (text).Or (SearchQuery.FromContains (text)).Or (SearchQuery.BodyContains (text));
		}

		static SearchQuery? Combine (SearchQuery? left, SearchQuery? right, bool and)
		{
			if (left == right)
				return left;

			if (and) {
				if (left == null || right == null)
					return null;

				if (left == SearchQuery.All || right == SearchQuery.All)
					return left == SearchQuery.All ? right : left;

				return left.And (right);
			}

			if (left == null || right == null)
				return left ?? right;

			if (left == SearchQuery.All || right == SearchQuery.All)
				return SearchQuery.All;

			return left.Or (right);
		}

		static MailSearchPlan Combine (MailSearchPlan left, MailSearchPlan right, bool and)
		{
			var with = Combine (left.WithAttachments, right.WithAttachments, and);
			var same = left.WithAttachments == left.WithoutAttachments && right.WithAttachments == right.WithoutAttachments;
			var without = same ? with : Combine (left.WithoutAttachments, right.WithoutAttachments, and);

			return new MailSearchPlan (with, without, true);
		}

		static SearchQuery? Negate (SearchQuery? query)
		{
			if (query == null)
				return SearchQuery.All;

			if (query == SearchQuery.All)
				return null;

			if (query is UnarySearchQuery unary && unary.Term == SearchTerm.Not)
				return unary.Operand;

			return SearchQuery.Not (query);
		}

		static MailSearchPlan Negate (MailSearchPlan operand)
		{
			var with = Negate (operand.WithAttachments);
			var without = operand.WithAttachments == operand.WithoutAttachments ? with : Negate (operand.WithoutAttachments);

			return new MailSearchPlan (with, without, true);
		}

		static bool SamePredicate (SearchQuery? left, SearchQuery? right)
		{
			if (left == right)
				return true;

			if (left == null || right == null || left.Term != right.Term)
				return false;

			return (left, right) switch {
				(BinarySearchQuery a, BinarySearchQuery b) => SamePredicate (a.Left, b.Left) && SamePredicate (a.Right, b.Right),
				(UnarySearchQuery a, UnarySearchQuery b) => SamePredicate (a.Operand, b.Operand),
				(HeaderSearchQuery a, HeaderSearchQuery b) => a.GetType () == b.GetType () && a.Field == b.Field && a.Value == b.Value,
				(TextSearchQuery a, TextSearchQuery b) => a.Text == b.Text,
				(DateSearchQuery a, DateSearchQuery b) => a.Date == b.Date,
				(NumericSearchQuery a, NumericSearchQuery b) => a.Value == b.Value,
				_ => false
			};
		}

		// Field carries the normalized name without the colon. Its argument is a separate
		// token, so subject:report, subject:"release notes" and subject:(release notes)
		// enter the same operand rule without losing the distinction between their values.
		/// <summary>
		/// Distinguishes search operands, grouping delimiters and operators during parsing.
		/// </summary>
		/// <remarks>
		/// Treating Gmail's exact-word and proximity operators as ordinary words would change the search.
		/// </remarks>
		enum Kind
		{
			/// <summary>
			/// Marks the end of the input, not the end of a group.
			/// </summary>
			End,

			/// <summary>
			/// An unquoted term that is not an operator.
			/// </summary>
			Word,

			/// <summary>
			/// A phrase enclosed in double quotes.
			/// </summary>
			Quoted,

			/// <summary>
			/// A field prefix such as <c>from:</c> that scopes the next operand.
			/// </summary>
			Field,

			/// <summary>
			/// Starts a parenthesized expression.
			/// </summary>
			Open,

			/// <summary>
			/// Ends a parenthesized expression.
			/// </summary>
			Close,

			/// <summary>
			/// Starts a brace-delimited group of Gmail alternatives.
			/// </summary>
			OpenAny,

			/// <summary>
			/// Ends a brace-delimited group of Gmail alternatives.
			/// </summary>
			CloseAny,

			/// <summary>
			/// Requires both operands to match.
			/// </summary>
			And,

			/// <summary>
			/// Requires at least one operand to match.
			/// </summary>
			Or,

			/// <summary>
			/// Negates the next operand.
			/// </summary>
			Not,

			/// <summary>
			/// A plus-prefixed word requesting an exact match in Gmail.
			/// </summary>
			Exact,

			/// <summary>
			/// Introduces the maximum distance between two Gmail search terms.
			/// </summary>
			Around,

			/// <summary>
			/// A portable NEAR/n or ADJ/n operator including its distance.
			/// </summary>
			Proximity
		}

		readonly record struct Token (Kind Kind, string Value, int Start);

		sealed class References
		{
			readonly HashSet<string> active = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
			readonly IReadOnlyList<ISavedSearch> searches;
			int remaining = 256;

			/// <summary>
			/// Shares the saved definitions and expansion budget for a single search.
			/// </summary>
			internal References (IReadOnlyList<ISavedSearch> searches)
			{
				this.searches = searches;
			}

			/// <summary>
			/// Gets whether the outer expression and its saved operands use replica label semantics.
			/// </summary>
			internal bool GmailReplica { get; init; }

			/// <summary>
			/// Records local label operands across saved searches before simplification or server deferral.
			/// </summary>
			internal bool UsesReplicaLabels { get; set; }

			/// <summary>
			/// Counts repeated references too, so a branching chain cannot expand exponentially.
			/// </summary>
			internal void CountTokens (int count)
			{
				remaining -= count;

				if (remaining < 0)
					throw new FormatException ("The search expression has too many terms.");
			}

			/// <summary>
			/// Parses one referenced expression and applies its filter before any outer negation.
			/// </summary>
			internal MailSearchPlan Resolve (string name, int depth, DateTime today)
			{
				var saved = searches.FirstOrDefault (item => item.Name.Equals (name, StringComparison.OrdinalIgnoreCase))
					?? throw new FormatException ($"No saved search named \"{name}\".");

				if (!active.Add (name))
					throw new FormatException ($"Circular saved search reference: \"{name}\".");

				MailSearchPlan plan;

				try {
					plan = CreateParser (saved.Text, saved.Syntax, today, this).Parse (depth);
				} catch (UnsupportedSearchOperatorException) when (saved.Syntax == SearchSyntax.Gmail) {
					plan = Both (SearchQuery.GMailRawSearch (saved.Text));
				}

				active.Remove (name);

				return saved.Filter switch {
					FolderFilter.All => plan,
					FolderFilter.Unread => Combine (plan, Both (SearchQuery.NotSeen), true),
					FolderFilter.Flagged => Combine (plan, Both (SearchQuery.Flagged), true),
					_ => throw new FormatException ($"Invalid filter in saved search \"{name}\".")
				};
			}
		}

		sealed class Parser
		{
			static readonly string[] GmailDates = { "yyyy/M/d", "M/d/yyyy", "yyyy-MM-dd" };
			static readonly string[] OutlookDates = { "M/d/yyyy", "yyyy-MM-dd" };
			readonly List<Token> tokens = new List<Token> ();
			readonly References? references;
			readonly SearchSyntax syntax;
			readonly DateTime today;
			readonly string text;

			MailSearchExpression? expression;
			StringBuilder? gmailText;
			int gmailOffset;
			string? unsupported;
			bool gmailExtension;
			bool inFuzzyGroup;
			bool inRegexGroup;
			bool capture;
			int index;

			/// <summary>
			/// Creates a parser for one search box expression.
			/// </summary>
			/// <remarks>
			/// Construction only captures the input. Tokenization and syntax checks run in
			/// <see cref="Parse"/> and advance this instance's position through the expression.
			/// </remarks>
			/// <param name="text">Original text, retained for literal whole-phrase matching.</param>
			/// <param name="syntax">Dialect used to interpret fields, units and provider-specific operators.</param>
			/// <param name="today">The local calendar day shared by the outer query and all saved searches.</param>
			/// <param name="references">The saved searches and remaining budget for this expression, if available.</param>
			internal Parser (string text, SearchSyntax syntax, DateTime today, References? references)
			{
				this.text = text;
				this.syntax = syntax;
				this.today = today;
				this.references = references;
			}

			Token Current {
				get { return tokens[index]; }
			}

			/// <summary>
			/// Gets the topic to rank after applying all predicates, or null for ordinary searches.
			/// </summary>
			internal string? Topic { get; private set; }

			static bool Delimiter (char c)
			{
				return char.IsWhiteSpace (c) || c is '(' or ')' or '{' or '}' or '"';
			}

			// A field name starts with an ASCII letter; subsequent characters may also be
			// digits, '_' or '-'. Colons in URLs, drive paths and reply prefixes are literal.
			static bool IsField (ReadOnlySpan<char> word, int colon)
			{
				if (colon <= 0 || !char.IsAsciiLetter (word[0]))
					return false;

				for (int i = 1; i < colon; i++) {
					if (!char.IsAsciiLetterOrDigit (word[i]) && word[i] is not ('_' or '-'))
						return false;
				}

				var value = word[(colon + 1)..];
				var key = word[..colon];

				if (key.Equals ("listid", StringComparison.OrdinalIgnoreCase) || key.Equals ("messageid", StringComparison.OrdinalIgnoreCase) ||
					key.Equals ("rfc822msgid", StringComparison.OrdinalIgnoreCase) || key.Equals ("references", StringComparison.OrdinalIgnoreCase))
					return true;

				return !value.StartsWith ("//") && !(colon == 1 && !value.IsEmpty && value[0] is ('\\' or '/'))
					&& !key.Equals ("mailto", StringComparison.OrdinalIgnoreCase) && !key.Equals ("urn", StringComparison.OrdinalIgnoreCase)
					&& !key.Equals ("tel", StringComparison.OrdinalIgnoreCase) && !key.Equals ("re", StringComparison.OrdinalIgnoreCase)
					&& !key.Equals ("fw", StringComparison.OrdinalIgnoreCase) && !key.Equals ("fwd", StringComparison.OrdinalIgnoreCase);
			}

			static bool ExactWord (ReadOnlySpan<char> word)
			{
				if (word.Length < 2 || word[0] != '+' || !char.IsLetter (word[1]))
					return false;

				for (int i = 2; i < word.Length; i++) {
					if (!char.IsLetterOrDigit (word[i]))
						return false;
				}

				return true;
			}

			static bool DistanceFollows (ReadOnlySpan<char> rest)
			{
				rest = rest.TrimStart ();

				return !rest.IsEmpty && char.IsAsciiDigit (rest[0]);
			}

			void FinishUrl (ref int offset)
			{
				int parentheses = 0;

				while (offset < text.Length) {
					char c = text[offset];

					if (c == '(')
						parentheses++;
					else if (c == ')' && parentheses > 0)
						parentheses--;
					else if (Delimiter (c))
						break;

					offset++;
				}
			}

			// Read one nonempty "phrase" after its opening quote. \" and \\ are local
			// escapes; accepting either prevents forwarding the original text verbatim.
			string ReadQuoted (ref int offset, bool pattern)
			{
				var builder = new StringBuilder ();

				while (offset < text.Length) {
					char c = text[offset++];

					if (c == '"') {
						if (builder.Length == 0 || (offset < text.Length && !char.IsWhiteSpace (text[offset]) && text[offset] is not (')' or '}')))
							throw new FormatException ("Expected a nonempty quoted phrase followed by a delimiter.");

						return builder.ToString ();
					}

					if (c == '\\' && offset < text.Length && text[offset] is ('\\' or '"')) {
						gmailExtension = true;

						if (pattern && text[offset] == '\\')
							builder.Append ('\\');

						c = text[offset++];
					}

					builder.Append (c);
				}

				throw new FormatException ("The quoted search phrase is missing its closing quote.");
			}

			/// <summary>
			/// Tokenizes this expression once and reports whether it contains anything other
			/// than ordinary words. Uppercase Boolean keywords in field values remain literal.
			/// </summary>
			/// <param name="semanticOnly">Stop at the first semantic: field and report only its presence,
			/// so an unfinished quoted topic does not switch the editor back to keyword mode.</param>
			internal bool Tokenize (bool semanticOnly = false)
			{
				int offset = 0, depth = 0, regexDepth = 0;

				while (offset < text.Length) {
					int start = offset;
					char c = text[offset++];

					if (char.IsWhiteSpace (c))
						continue;

					var kind = c switch {
						'(' => Kind.Open, ')' => Kind.Close, '{' => Kind.OpenAny, '}' => Kind.CloseAny,
						'"' => Kind.Quoted, '-' when offset < text.Length && !char.IsWhiteSpace (text[offset]) => Kind.Not,
						_ => Kind.Word
					};

					if (kind != Kind.Word) {
						if (kind == Kind.Open) {
							depth++;

							if (tokens.Count > 0 && tokens[^1] is { Kind: Kind.Field, Value: "regex" })
								regexDepth = depth;
						} else if (kind == Kind.Close && depth > 0) {
							if (depth == regexDepth)
								regexDepth = 0;

							depth--;
						}

						tokens.Add (new Token (kind, kind == Kind.Quoted ? ReadQuoted (ref offset, regexDepth > 0) : c.ToString (), start));
						continue;
					}

					while (offset < text.Length && !Delimiter (text[offset]))
						offset++;

					if (offset < text.Length && text[offset] == '(' && text.AsSpan (start, offset - start).Contains ("://", StringComparison.Ordinal))
						FinishUrl (ref offset);

					var word = text.AsSpan (start, offset - start);
					int colon = word.IndexOf (':');

					if (IsField (word, colon)) {
						var key = word[..colon].ToString ().ToLowerInvariant ();

						if (semanticOnly && key == "semantic")
							return true;

						if (colon == word.Length - 1 && (offset == text.Length || char.IsWhiteSpace (text[offset])) &&
							MailSearchOperator.Find (key) == null && !(key == "tag" && references?.GmailReplica == true)) {
							gmailExtension = true;
							tokens.Add (new Token (Kind.Word, word.ToString (), start));
							continue;
						}

						tokens.Add (new Token (Kind.Field, key, start));
						start += colon + 1;
						word = word[(colon + 1)..];

						if (word.IsEmpty) {
							gmailExtension |= offset < text.Length && char.IsWhiteSpace (text[offset]);
							continue;
						}

						// Keep header:Name:"two words" as one editable Name:value operand.
						if (key == "header" && offset < text.Length && text[offset] == '"' && word.IndexOf (':') == word.Length - 1) {
							offset++;
							tokens.Add (new Token (Kind.Word, word.ToString () + ReadQuoted (ref offset, regexDepth > 0), start));
							continue;
						}
					} else {
						kind = word switch {
							"AND" => Kind.And, "OR" => Kind.Or, "NOT" => Kind.Not,
							_ when regexDepth == 0 && (word.StartsWith ("NEAR/") || word.StartsWith ("ADJ/")) => Kind.Proximity,
							"AROUND" when syntax == SearchSyntax.Gmail && DistanceFollows (text.AsSpan (offset)) => Kind.Around,
							_ when syntax == SearchSyntax.Gmail && ExactWord (word) => Kind.Exact,
							_ => Kind.Word
						};
					}

					if (offset < text.Length && text[offset] == '"')
						throw new FormatException ("A quoted phrase must start at the beginning of a value.");

					tokens.Add (new Token (kind, word.ToString (), start));
				}

				tokens.Add (new Token (Kind.End, string.Empty, text.Length));
				return !semanticOnly && tokens.Any (t => t.Kind != Kind.End && (t.Kind != Kind.Word || WildcardSearchQuery.IsWordPattern (t.Value)));
			}

			/// <summary>
			/// Captures the syntax tree alongside the normal parser's validation and precedence decisions.
			/// </summary>
			internal MailSearchExpression ParseExpression ()
			{
				capture = true;
				Parse ();
				return expression ?? new MailSearchExpression (text, null, string.IsNullOrWhiteSpace (text) ? null : text, false, false, []);
			}

			string Source (int start)
			{
				return text.AsSpan (start, Current.Start - start).TrimEnd ().ToString ();
			}

			/// <summary>
			/// Validates the complete expression and specializes its predicates by attachment state.
			/// </summary>
			/// <remarks>
			/// If every token is an ordinary word, preserve the original text as one search phrase.
			/// Otherwise adjacent operands imply AND. Structured input permits at most 256 tokens
			/// (excluding the end marker); recursive operand depth above 32 is rejected.
			/// </remarks>
			/// <param name="depth">The enclosing operand depth when following a saved search reference.</param>
			/// <returns>The search plan.</returns>
			/// <exception cref="UnsupportedSearchOperatorException">
			/// The complete expression is valid native Gmail syntax but requires Gmail to evaluate it.
			/// </exception>
			/// <exception cref="FormatException">
			/// A token, value, group, or combination of operators is invalid for this dialect.
			/// </exception>
			internal MailSearchPlan Parse (int depth = 0)
			{
				bool structured = Tokenize ();

				if (Current.Kind == Kind.End)
					return Both (SearchQuery.All, false);

				if (!structured) {
					references?.CountTokens (1);
					return Both (Phrase (text), false);
				}

				if (tokens.Count > 257)
					throw new FormatException ("The search expression has too many terms.");

				references?.CountTokens (tokens.Count - 1);
				var result = ParseOr (depth, null);

				if (Current.Kind != Kind.End)
					throw new FormatException ("Unexpected delimiter in the search expression.");

				if (unsupported != null && gmailExtension)
					throw new FormatException ("Cannot combine a server-only operator with a non-Gmail operator.");

				var translated = gmailText?.Append (text.AsSpan (gmailOffset)).ToString ();

				if (unsupported != null && !capture) {
					// The caller can only defer the original text when no translation was needed.
					if (translated != null)
						return Both (SearchQuery.GMailRawSearch (translated));

					throw new UnsupportedSearchOperatorException ($"Unsupported search operator: {unsupported}.");
				}

				var without = SamePredicate (result.WithAttachments, result.WithoutAttachments) ? result.WithAttachments : result.WithoutAttachments;

				// Gmail's attachment rules and filename tokenization differ from ours.
				// Only defer attachment checks as part of a native-only expression.
				bool native = syntax == SearchSyntax.Gmail && references?.UsesReplicaLabels != true && !gmailExtension && result.WithAttachments == without &&
					!MimeSearchQuery.ContainsFilter (result.WithAttachments);

				return new MailSearchPlan (result.WithAttachments, without, true, native && translated == null, native ? translated ?? text : null);
			}

			// expression := conjunction ('OR' conjunction)*. A field scope, if present,
			// applies to each unqualified operand until its closing parenthesis.
			MailSearchPlan ParseOr (int depth, string? scope)
			{
				int start = Current.Start;
				var result = ParseAnd (depth, scope);
				bool alternatives = Current.Kind == Kind.Or;
				List<MailSearchExpression>? operands = null;

				while (Current.Kind == Kind.Or) {
					if (capture)
						(operands ??= []).Add (expression!);

					index++;
					result = Combine (result, ParseAnd (depth, scope), false);
				}

				if (depth == 0 && alternatives && Topic != null)
					throw new FormatException ("Group the OR filters in parentheses and put semantic: outside the group.");

				FinishGroup (start, operands, true);
				return result;
			}

			// conjunction := operand (['AND'] operand)*. Stop before OR or a closing
			// delimiter so that conjunction binds more tightly than disjunction.
			MailSearchPlan ParseAnd (int depth, string? scope)
			{
				int start = Current.Start;
				var result = ParseOperand (depth, scope);
				List<MailSearchExpression>? operands = null;

				while (Current.Kind is not (Kind.Or or Kind.End or Kind.Close or Kind.CloseAny)) {
					if (capture)
						(operands ??= []).Add (expression!);

					if (Current.Kind == Kind.And)
						index++;

					result = Combine (result, ParseOperand (depth, scope), true);
				}

				FinishGroup (start, operands, false);
				return result;
			}

			void FinishGroup (int start, List<MailSearchExpression>? operands, bool any)
			{
				if (operands == null)
					return;

				operands.Add (expression!);
				expression = new MailSearchExpression (Source (start), null, null, false, any, operands.AsReadOnly ());
			}

			// An operand is a word, quoted phrase, field:value, prefix negation, or group.
			// Parentheses group an expression; Gmail braces OR their operands instead.
			MailSearchPlan ParseOperand (int depth, string? scope)
			{
				if (depth > 32)
					throw new FormatException ("The search expression is nested too deeply.");

				var token = tokens[index++];

				switch (token.Kind) {
				case Kind.Not:
					var negated = ParseOperand (depth + 1, scope);

					gmailExtension |= token.Value == "NOT";
					if (expression != null)
						expression = expression with { Text = Source (token.Start), Negated = !expression.Negated };

					return Negate (negated);
				case Kind.Open:
					var group = ParseOr (depth + 1, scope);

					if (Current.Kind != Kind.Close)
						throw new FormatException ("Expected a closing parenthesis.");

					index++;
					if (expression != null) {
						var source = Source (token.Start);

						expression = expression.Operands.Count == 0 || expression.Negated ?
							new MailSearchExpression (source, null, null, false, false, [expression]) : expression with { Text = source };
					}

					return group;
				case Kind.OpenAny:
					if (syntax != SearchSyntax.Gmail)
						throw new FormatException ("Brace groups are only supported in Gmail searches.");

					var any = ParseOperand (depth + 1, scope);
					var alternatives = capture ? new List<MailSearchExpression> () : null;

					while (Current.Kind != Kind.CloseAny) {
						alternatives?.Add (expression!);

						if (Current.Kind == Kind.Or)
							index++;

						any = Combine (any, ParseOperand (depth + 1, scope), false);
					}

					index++;
					FinishGroup (token.Start, alternatives, true);
					return any;
				case Kind.Word:
				case Kind.Quoted:
					return ReadText (token.Start, scope, token);
				case Kind.Exact:
					return TextOperand (token.Start, Unsupported ("+"));
				case Kind.Field:
					if (scope != null)
						throw new FormatException ($"An explicit {token.Value}: field cannot appear within a {scope}: group.");

					var field = MailSearchOperator.Find (token.Value);

					if (!capture && syntax == SearchSyntax.Gmail && token.Value == "attachment") {
						gmailText ??= new StringBuilder (text.Length);
						gmailText.Append (text, gmailOffset, token.Start - gmailOffset).Append ("filename");
						gmailOffset = token.Start + token.Value.Length;
					}

					if (inFuzzyGroup && field?.SupportsFuzzy != true)
						throw new FormatException ($"Only text criteria are supported within fuzzy: groups, not {token.Value}:.");

					if (inRegexGroup && field?.SupportsRegex != true)
						throw new FormatException ($"The {token.Value}: field cannot appear within a regex: group.");

					if (field?.ValueKind == SearchValueKind.Regex) {
						if (Current.Kind != Kind.Open)
							throw new FormatException ("Expected a parenthesized search for regex:.");

						gmailExtension = true;
						inRegexGroup = true;
						var inner = ParseOperand (depth + 1, null);
						inRegexGroup = false;

						if (expression != null)
							expression = expression with { Text = Source (token.Start) };

						return inner;
					}

					if (field?.ValueKind == SearchValueKind.Thread) {
						if (Current.Kind != Kind.Open)
							throw new FormatException ("Expected a parenthesized search for thread:.");

						gmailExtension = true;
						var inner = ParseOperand (depth + 1, null);

						if (inner.ThreadQueries.Count != 0)
							throw new FormatException ("A thread: group cannot contain another thread: group.");

						return TextOperand (token.Start, Both (new ThreadQuery (inner)));
					}

					if (field?.ValueKind == SearchValueKind.FuzzyText) {
						// fuzzy:word, fuzzy:"phrase", or fuzzy:(text expression). Unlike a
						// field scope, the last form may contain explicit text fields.
						gmailExtension = true;

						if (Current.Kind == Kind.Open) {
							inFuzzyGroup = true;
							var operand = ParseOperand (depth + 1, null);
							inFuzzyGroup = false;

							return TextOperand (token.Start, Both (SearchQuery.Fuzzy (operand.WithAttachments!)));
						}

						if (Current.Kind is not (Kind.Word or Kind.Quoted))
							throw new FormatException ("Expected a word, phrase or group for fuzzy:.");

						var phrase = tokens[index++].Value;

						if (capture)
							expression = new MailSearchExpression (Source (token.Start), field, phrase, false, false, []);

						return Both (SearchQuery.Fuzzy (Phrase (phrase)));
					}

					if (Current.Kind == Kind.Open && field?.SupportsValueGroup == true) {
						var scoped = ParseOperand (depth + 1, token.Value);

						if (expression != null)
							expression = expression with { Text = Source (token.Start), Field = field };

						return scoped;
					}

					if (Current.Kind is not (Kind.Word or Kind.Quoted))
						throw new FormatException ($"Expected a value for {token.Value}:.");

					if (field?.ValueKind == SearchValueKind.Semantic) {
						if (depth != 0 || Topic != null)
							throw new FormatException ("Use semantic: once, outside groups, negation and saved search references.");

						Topic = tokens[index++].Value.Trim ();
						if (Topic.Length == 0)
							throw new FormatException ("Enter a topic for semantic:.");

						gmailExtension = true;
						if (capture)
							expression = new MailSearchExpression (Source (token.Start), field, Topic, false, false, []);

						return Both (SearchQuery.All);
					}

					if (field?.ValueKind == SearchValueKind.SavedSearch) {
						var name = tokens[index++].Value;

						gmailExtension = true;

						if (capture) {
							expression = new MailSearchExpression (Source (token.Start), field, name, false, false, []);
							return Both (SearchQuery.All);
						}

						return references?.Resolve (name, depth + 1, today) ?? throw new FormatException ($"No saved search named \"{name}\".");
					}

					return ReadText (token.Start, token.Value, tokens[index++]);
				default:
					throw new FormatException ("Expected a search term.");
				}
			}

			MailSearchPlan TextOperand (int start, MailSearchPlan plan, string? value = null)
			{
				if (capture)
					expression = new MailSearchExpression (Source (start), null, value, false, false, []) { IsRegex = inRegexGroup };

				return plan;
			}

			MailSearchPlan ReadField (int start, string key, string value)
			{
				int next = index;
				var result = Field (key, value);

				// Replace only parsed operands, not quoted text or values that look like fields.
				if (!capture && syntax == SearchSyntax.Gmail && result.WithAttachments is IdentifierSearchQuery { Field: "Message-Id" } header) {
					if (GmailMessageId (header.Value) is { } term) {
						gmailText ??= new StringBuilder (text.Length);
						gmailText.Append (text, gmailOffset, start - gmailOffset).Append (term);
						gmailOffset = start + text.AsSpan (start, Current.Start - start).TrimEnd ().Length;
					} else {
						gmailExtension = true;
					}
				}

				if (capture) {
					// Outlook permits the size unit to follow the number as a separate token.
					if (index > next)
						value += tokens[next].Value;

					expression = new MailSearchExpression (Source (start), MailSearchOperator.Find (key), value, false, false, []) { IsRegex = inRegexGroup };
				}

				return result;
			}

			MailSearchPlan ReadText (int start, string? scope, Token token)
			{
				if (inRegexGroup && scope == null) {
					var pattern = RegexSearchQuery.Compile (token.Value);

					return TextOperand (start, Both (RegexSearchQuery.Create (null, pattern)), token.Value);
				}

				if (!inRegexGroup && Current.Kind is Kind.Around or Kind.Proximity) {
					var op = tokens[index++];
					bool gmail = op.Kind == Kind.Around;
					var gap = gmail ? tokens[index++].Value.AsSpan () : op.Value.AsSpan (op.Value.IndexOf ('/') + 1);

					if (!int.TryParse (gap, NumberStyles.None, CultureInfo.InvariantCulture, out int distance) || Current.Kind is not (Kind.Word or Kind.Quoted))
						throw new FormatException ("Expected a nonnegative proximity distance and a second word or phrase.");

					return Proximity (start, scope, token.Value, tokens[index++].Value, distance, op.Value.StartsWith ("ADJ/", StringComparison.Ordinal), gmail);
				}

				if (scope == null && syntax == SearchSyntax.Gmail && token.Kind == Kind.Quoted && token.Value.Contains ("AROUND", StringComparison.Ordinal)) {
					var terms = token.Value.Split ((char[]?) null, StringSplitOptions.RemoveEmptyEntries);

					for (int i = 1; i + 2 < terms.Length; i++) {
						if (terms[i] == "AROUND" && int.TryParse (terms[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int distance))
							return Proximity (start, scope, string.Join (' ', terms[..i]), string.Join (' ', terms[(i + 2)..]), distance, true, true);
					}
				}

				if (!inRegexGroup && !inFuzzyGroup && token.Kind == Kind.Word && token.Value.Contains ('*')) {
					var field = scope == null ? null : MailSearchOperator.Find (scope, syntax);

					if ((scope == null || field != null) && WildcardSearchQuery.Create (field, token.Value) is { } wildcard) {
						gmailExtension = true;
						return TextOperand (start, Both (wildcard));
					}
				}

				return scope == null ? TextOperand (start, Both (Phrase (token.Value)), token.Value) : ReadField (start, scope, token.Value);
			}

			MailSearchPlan Proximity (int start, string? scope, string first, string second, int distance, bool ordered, bool gmail)
			{
				var field = scope == null ? null : MailSearchOperator.Find (scope, syntax);

				if (inFuzzyGroup || (scope != null && field?.Name is not ("subject" or "body") &&
					field is not { ValueKind: SearchValueKind.Address, Requirement: SearchRequirement.None }))
					throw new FormatException ("Proximity requires an ordinary subject, address or body text search.");

				gmailExtension |= !gmail || scope != null;
				return TextOperand (start, Both (ProximitySearchQuery.Create (field?.Name, first, second, distance, ordered)));
			}

			MailSearchPlan Unsupported (string key)
			{
				if (inFuzzyGroup)
					throw new FormatException ($"The server-only {key} search operator cannot appear within a fuzzy: group.");

				// Finish parsing so a server fallback never bypasses structural validation.
				unsupported ??= key;

				return Both (SearchQuery.All);
			}

			// Outlook flag fields take one case-insensitive yes/no or true/false value,
			// not a bare switch: read:no selects messages that have not been read.
			static bool Boolean (string value)
			{
				return value.ToLowerInvariant () switch {
					"yes" or "true" => true,
					"no" or "false" => false,
					_ => throw new FormatException ("Expected yes, no, true, or false.")
				};
			}

			static MailSearchPlan Attachment (bool present)
			{
				return new MailSearchPlan (present ? SearchQuery.All : null, present ? null : SearchQuery.All, true);
			}

			static FormatException InvalidValue (string key)
			{
				return new FormatException ($"Invalid value for the {key}: search operator.");
			}

			static (DateTime Start, DateTime End) CalendarMonth (DateTime day)
			{
				return (new DateTime (day.Year, day.Month, 1), new DateTime (day.Year, day.Month, DateTime.DaysInMonth (day.Year, day.Month)));
			}

			static (DateTime Start, DateTime End) CalendarYear (int year)
			{
				return (new DateTime (year, 1, 1), new DateTime (year, 12, 31));
			}

			(DateTime Start, DateTime End) ReadPeriod (string key, string value)
			{
				var formats = syntax == SearchSyntax.Gmail ? GmailDates : OutlookDates;

				if (DateTime.TryParseExact (value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) {
					gmailExtension |= value.Contains ('-');
					return (date, date);
				}

				gmailExtension = true;

				if (DateTime.TryParseExact (value, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
					return CalendarMonth (date);

				if (DateTime.TryParseExact (value, "yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
					return CalendarYear (date.Year);

				var period = value.ToLowerInvariant ();

				switch (period) {
				case "today": return (today, today);
				case "yesterday":
					var yesterday = today.AddDays (-1);

					return (yesterday, yesterday);
				case "this week" or "last week":
					var first = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
					int days = (7 + (int) today.DayOfWeek - (int) first) % 7;
					var start = today.AddDays (-days - (period == "last week" ? 7 : 0));

					return (start, start.AddDays (6));
				case "this month": return CalendarMonth (today);
				case "last month": return CalendarMonth (today.AddMonths (-1));
				case "this year": return CalendarYear (today.Year);
				case "last year": return CalendarYear (today.Year - 1);
				default: throw InvalidValue (key);
				}
			}

			// An inclusive upper period ends just before the day following its last day.
			MailSearchPlan OutlookDate (string key, string value)
			{
				bool sent = key == "sent";
				int split = value.IndexOf ("..", StringComparison.Ordinal);
				DateTime? start, end;

				if (split < 0) {
					var period = ReadPeriod (key, value);

					if (period.Start == period.End)
						return Both (sent ? SearchQuery.SentOn (period.Start) : SearchQuery.DeliveredOn (period.Start));

					(start, end) = period;
				} else {
					start = split == 0 ? null : ReadPeriod (key, value[..split]).Start;
					end = split + 2 == value.Length ? null : ReadPeriod (key, value[(split + 2)..]).End;

					if ((!start.HasValue && !end.HasValue) || start > end)
						throw InvalidValue (key);
				}

				if (!end.HasValue || end == DateTime.MaxValue.Date) {
					// Even ..9999 requires a valid Date header for sent:.
					var since = start ?? DateTime.MinValue;

					return Both (sent ? SearchQuery.SentSince (since) : SearchQuery.DeliveredAfter (since));
				}

				var next = end.Value.AddDays (1);
				var upper = sent ? SearchQuery.SentBefore (next) : SearchQuery.DeliveredBefore (next);

				if (!start.HasValue)
					return Both (upper);

				var lower = sent ? SearchQuery.SentSince (start.Value) : SearchQuery.DeliveredAfter (start.Value);

				return Both (lower.And (upper));
			}

			static long SizeUnit (string suffix)
			{
				return suffix.ToUpperInvariant () switch {
					"" or "B" => 1,
					"K" or "KB" => 1024,
					"M" or "MB" => 1024 * 1024,
					"G" or "GB" => 1024 * 1024 * 1024,
					_ => 0
				};
			}

			// Unsigned decimal byte count with an optional binary unit (B, K/KB, M/MB,
			// G/GB). Outlook messagesize:>5 MB may consume the following unit token.
			long ReadSize (string key, ReadOnlySpan<char> value)
			{
				int i = 0;

				while (i < value.Length && char.IsAsciiDigit (value[i]))
					i++;

				if (!long.TryParse (value[..i], NumberStyles.None, CultureInfo.InvariantCulture, out long number))
					throw InvalidValue (key);

				var suffix = value[i..].ToString ().ToUpperInvariant ();

				if (syntax == SearchSyntax.Outlook) {
					suffix = suffix.TrimStart ();

					if (suffix.Length == 0 && Current.Kind == Kind.Word && SizeUnit (Current.Value) != 0)
						suffix = tokens[index++].Value;
				}

				long unit = SizeUnit (suffix);

				if (unit == 0 || number > long.MaxValue / unit)
					throw InvalidValue (key);

				gmailExtension |= suffix is not ("" or "M" or "K");

				return number * unit;
			}

			MailSearchPlan GmailField (MailSearchOperator field, string key, string value)
			{
				var lower = value.ToLowerInvariant ();

				if (field.GmailOnlyValues.Any (item => item.Value == lower))
					return Unsupported (key);

				if (field.Requirement == SearchRequirement.Gmail) {
					// Check constrained values before deferring the whole expression to Gmail.
					switch (field.ValueKind) {
					case SearchValueKind.Size:
						ReadSize (key, value);
						break;
					case SearchValueKind.Location or SearchValueKind.Category:
						throw InvalidValue (key);
					}

					return Unsupported (key);
				}

				switch (field.Name) {
				case "after": return Both (SearchQuery.DeliveredAfter (ReadPeriod (key, value).Start));
				case "before": return Both (SearchQuery.DeliveredBefore (ReadPeriod (key, value).Start));
				case "larger": return Both (SearchQuery.LargerThan (ReadSize (key, value)));
				case "smaller": return Both (SearchQuery.SmallerThan (ReadSize (key, value)));
				case "newer_than" or "older_than":
					// One token: positive integer plus d, m or y. Only fixed 24-hour days
					// that fit MailKit's interval in seconds can be translated portably.
					if (lower.Length < 2 || lower[^1] is not ('d' or 'm' or 'y') ||
						!int.TryParse (lower.AsSpan (0, lower.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out int duration) || duration <= 0)
						throw InvalidValue (key);

					if (lower[^1] != 'd' || duration > int.MaxValue / TimeSpan.SecondsPerDay)
						return Unsupported (key);

					int seconds = checked (duration * (int) TimeSpan.SecondsPerDay);

					return Both (field.Name == "newer_than" ? SearchQuery.YoungerThan (seconds) : SearchQuery.OlderThan (seconds));
				case "has":
					return lower == "attachment" ? Attachment (true) : throw InvalidValue (key);
				case "is":
					switch (lower) {
					case "read": return Both (SearchQuery.Seen);
					case "unread": return Both (SearchQuery.NotSeen);
					case "starred": return Both (SearchQuery.Flagged);
					case "flagged" or "unflagged" or "unstarred":
						gmailExtension = true;

						return Both (lower == "flagged" ? SearchQuery.Flagged : SearchQuery.NotFlagged);
					case "answered" or "unanswered":
						gmailExtension = true;

						return Both (lower == "answered" ? SearchQuery.Answered : SearchQuery.NotAnswered);
					case "draft" or "forwarded":
						gmailExtension = true;

						return Both (lower == "draft" ? SearchQuery.Draft : SearchQuery.HasKeyword ("$Forwarded"));
					case "signed" or "encrypted":
						gmailExtension = true;

						return Both (new MimeSearchQuery ("protection", lower));
					default: throw InvalidValue (key);
					}
				default:
					throw new FormatException ($"Unknown Gmail search operator: {key}:.");
				}
			}

			MailSearchPlan Field (string key, string value)
			{
				if (references?.GmailReplica == true && (key == "tag" || key == "label" && syntax == SearchSyntax.Gmail)) {
					if (string.IsNullOrWhiteSpace (value) || value.Any (char.IsControl))
						throw InvalidValue (key);

					references.UsesReplicaLabels = true;
					return Both (new GmailLabelQuery (value));
				}

				var field = MailSearchOperator.Find (key, syntax);

				if (field == null)
					throw new FormatException ($"Unknown {syntax} search operator: {key}:.");

				if (inRegexGroup) {
					if (field.Name == "header") {
						int colon = value.IndexOf (':');

						if (colon <= 0 || colon == value.Length - 1)
							throw new FormatException ("Expected header:Name:pattern inside regex:.");

						return Both (new RegexSearchQuery ("header", RegexSearchQuery.Compile (value[(colon + 1)..]), value[..colon]));
					}

					var pattern = RegexSearchQuery.Compile (value);

					return field.ValueKind switch {
						SearchValueKind.Account or SearchValueKind.Folder => Both (new ScopeQuery (field.ValueKind, value, pattern)),
						SearchValueKind.FileName or SearchValueKind.Extension or SearchValueKind.MimeType => Both (new MimeSearchQuery (field.Name, pattern)),
						_ => Both (RegexSearchQuery.Create (field.Name, pattern))
					};
				}

				if (field.ValueKind == SearchValueKind.Address && field.Requirement != SearchRequirement.Gmail) {
					gmailExtension |= field.Name is not ("from" or "to" or "cc" or "bcc");

					if (value.Equals ("me", StringComparison.OrdinalIgnoreCase)) {
						if (inFuzzyGroup)
							throw new FormatException ("Use an explicit address within fuzzy: groups.");

						return Both (new ScopeQuery (SearchValueKind.Address, field.Name));
					}

					return Both (AddressCondition (field.Name, value));
				}

				switch (field.Name) {
				case "account" or "folder":
					gmailExtension = true;

					if (string.IsNullOrWhiteSpace (value))
						throw InvalidValue (key);

					return Both (new ScopeQuery (field.ValueKind, value));
				case "filename" or "ext" or "mimetype":
					gmailExtension |= field.Name != "filename" || value.Contains ('*');
					return Both (new MimeSearchQuery (field.Name, value));
				case "listid":
					gmailExtension = true;
					var id = MailingListId.Normalize (value) ?? throw InvalidValue (key);

					return Both (new IdentifierSearchQuery ("List-Id", "<" + id + ">"));
				case "header":
					int separator = value.IndexOf (':');

					gmailExtension = true;

					if (separator <= 0 || value.AsSpan (separator + 1).IsWhiteSpace () || value.AsSpan ().ContainsAny ('\r', '\n'))
						throw new FormatException ("Expected header:Name:text, such as header:X-Mailer:Thunderbird.");

					try {
						return Both (SearchQuery.HeaderContains (value[..separator], value[(separator + 1)..]));
					} catch (ArgumentException ex) {
						throw new FormatException ("The header: search requires a valid header name.", ex);
					}
				case "messageid" or "references":
					gmailExtension |= field.Name == "references";
					var messageId = NormalizeMessageId (value) ?? throw InvalidValue (key);
					var token = "<" + messageId + ">";

					if (field.Name == "messageid")
						return Both (new IdentifierSearchQuery ("Message-Id", token));

					return Both (new IdentifierSearchQuery ("References", token).Or (new IdentifierSearchQuery ("In-Reply-To", token)));
				case "subject": return Both (SearchQuery.SubjectContains (value));
				case "body":
					gmailExtension = true;
					return Both (SearchQuery.BodyContains (value));
				}

				if (syntax == SearchSyntax.Gmail)
					return GmailField (field, key, value);

				switch (field.Name) {
				case "read": return Both (Boolean (value) ? SearchQuery.Seen : SearchQuery.NotSeen);
				case "unread": return Both (Boolean (value) ? SearchQuery.NotSeen : SearchQuery.Seen);
				case "flagged": return Both (Boolean (value) ? SearchQuery.Flagged : SearchQuery.NotFlagged);
				case "answered": return Both (Boolean (value) ? SearchQuery.Answered : SearchQuery.NotAnswered);
				case "draft": return Both (Boolean (value) ? SearchQuery.Draft : SearchQuery.NotDraft);
				case "forwarded": return Both (Boolean (value) ? SearchQuery.HasKeyword ("$Forwarded") : SearchQuery.NotKeyword ("$Forwarded"));
				case "signed" or "encrypted":
					var protection = Both (new MimeSearchQuery ("protection", field.Name));

					return Boolean (value) ? protection : Negate (protection);
				case "hasattachment": return Attachment (Boolean (value));
				case "received" or "sent": return OutlookDate (key, value);
				case "messagesize":
					if (value.Length < 2 || value[0] is not ('>' or '<'))
						throw InvalidValue (key);

					var bytes = ReadSize (key, value.AsSpan (1));

					return Both (value[0] == '>' ? SearchQuery.LargerThan (bytes) : SearchQuery.SmallerThan (bytes));
				default:
					throw new FormatException ($"Unknown Outlook search operator: {key}:.");
				}
			}
		}
	}
}
