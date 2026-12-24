// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class FolderQueryTests
	{
		static readonly ImapCapabilities Gmail = new ImapCapabilities ([ImapCapability.GMailExt1]);

		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void WildcardTermsStayLocalAndQuotedStarsSurviveEditing (SearchSyntax syntax)
		{
			const string text = "subject:compil* from:\"*@example.org\"";
			var query = FolderQuery.Parse (text, MailSortField.Index, false, FolderFilter.All, syntax, true);
			var criteria = query.Criteria (false, Gmail);
			var (remaining, rules) = FolderQuery.SplitRules (text, syntax, true);
			var term = rules!.Operands.Single ();

			Assert.That (remaining, Is.EqualTo ("subject:compil*"));
			Assert.That (FolderQuery.Condition (term.Field, term.Value!, false, syntax), Is.EqualTo ("from:\"*@example.org\""));
			Assert.That (criteria.NeedsRefinement, Is.True);
			Assert.That (criteria.Candidates.Term, Is.EqualTo (SearchTerm.FromContains));
			Assert.That (((TextSearchQuery) criteria.Candidates).Text, Is.EqualTo ("*@example.org"));
		}

		[TestCase ("budget AROUND 1 forecast", true)]
		[TestCase ("\"budget AROUND 1 forecast\"", false)]
		public void AroundUsesGmailWhenAvailableAndHasAPortableFallback (string text, bool reverse)
		{
			var query = FolderQuery.Parse (text, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var native = (TextSearchQuery) query.Criteria (false, Gmail).Candidates;
			var portable = query.Criteria (true);
			var highlights = new MailSearchHighlights (query.Plan!);

			Assert.That (native.Term, Is.EqualTo (SearchTerm.GMailRaw));
			Assert.That (native.Text, Is.EqualTo (text));
			Assert.That (query.CanSearchCache, Is.True);
			Assert.That (query.PrefersServer (Gmail), Is.True);
			Assert.That (query.PrefersServer (null), Is.False);
			Assert.That (query.PrefersServer (new ImapCapabilities ([])), Is.False);
			Assert.That (portable.Candidates, Is.SameAs (SearchQuery.NotDeleted));
			Assert.That (portable.NeedsRefinement, Is.True);
			Assert.That (highlights.BodyExcerpt ("forecast and budget") != null, Is.EqualTo (reverse));
			Assert.That (highlights.BodyExcerpt ("budget and forecast"), Is.Not.Null);
			Assert.That (highlights.BodyExcerpt ("budget and more forecast"), Is.Null);
		}

		[TestCase ("budget NEAR/1 forecast")]
		[TestCase ("budget ADJ/0 forecast")]
		[TestCase ("body:(budget AROUND 0 forecast)")]
		[TestCase ("budget AROUND 1 forecast body:cost")]
		public void PortableProximityNeverReachesGmail (string text)
		{
			var query = FolderQuery.Parse (text, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var criteria = query.Criteria (false, Gmail);

			Assert.That (query.PrefersServer (Gmail), Is.False);
			Assert.That (criteria.NeedsRefinement, Is.True);
			Assert.That (criteria.Candidates.Term, Is.EqualTo (text.EndsWith ("body:cost") ? SearchTerm.BodyContains : SearchTerm.All));
		}

		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void RegexRulesKeepPatternEscapesAndDoNotReachTheServer (SearchSyntax syntax)
		{
			const string pattern = """^C:\\src\\file\d+ "draft"$""";
			var condition = FolderQuery.Condition (MailSearchOperator.Find ("subject"), pattern, true, syntax, regex: true);
			var (text, rules) = FolderQuery.SplitRules (condition, syntax, false);
			var query = FolderQuery.Parse (condition, MailSortField.Index, false, FolderFilter.All, syntax, true);
			var criteria = query.Criteria (true, Gmail);

			Assert.That (text, Is.Empty);
			Assert.That (rules!.Negated, Is.True);
			Assert.That (rules.Operands.Single ().IsRegex, Is.True);
			Assert.That (rules.Operands.Single ().Value, Is.EqualTo (pattern));
			Assert.That (criteria.Candidates, Is.SameAs (SearchQuery.NotDeleted));
			Assert.That (criteria.NeedsRefinement, Is.True);
			Assert.That (SearchSuggestion.Find ("regex:(sub", 10, syntax, false).Single ().Text, Is.EqualTo ("subject:"));
			Assert.That (SearchSuggestion.Find ("regex:(fuz", 10, syntax, true), Is.Empty);
			Assert.That (SearchSuggestion.Find ("regex:(reg", 10, syntax, true), Is.Empty);
			Assert.That (SearchSuggestion.Find ("regex:(a) reg", 13, syntax, false).Single ().Text, Is.EqualTo ("regex:"));
		}

		/// <summary>
		/// Explicit addresses and cached aliases apply only to their owning account, including inside thread groups.
		/// </summary>
		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void MeUsesTheSelectedAccountsSendingIdentities (SearchSyntax syntax)
		{
			var work = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "login", "imap.example", 993) { EmailAddress = "amy@example.org" };
			var home = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "home@example.net", "imap.example", 993);
			var query = FolderQuery.Parse ("thread:(from:ME)", MailSortField.Index, false, FolderFilter.All, syntax, true) with {
				Identities = [new SendingIdentity (work, "sales@example.org", "Sales", null, false, true), SendingIdentity.FromAccount (home)]
			};
			var aliases = query.ForAccount (work).Criteria (false, Gmail).ThreadFilters!.Values.Single ().Candidates;
			var personal = query.ForAccount (home).Criteria (false, Gmail).ThreadFilters!.Values.Single ().Candidates;

			Assert.That (query.Plan!.RequiresIdentities, Is.True);
			Assert.That (aliases, Is.TypeOf<BinarySearchQuery> ());
			var either = (BinarySearchQuery) aliases;

			Assert.That (either.Term, Is.EqualTo (SearchTerm.Or));
			Assert.That (new[] { ((TextSearchQuery) either.Left).Text, ((TextSearchQuery) either.Right).Text },
				Is.EquivalentTo (new[] { "sales@example.org", "amy@example.org" }));
			Assert.That (((TextSearchQuery) personal).Text, Is.EqualTo ("home@example.net"));
			Assert.That (query.ForAccount (null).CanSearchCache, Is.True);
		}

		/// <summary>
		/// Conversation conditions are local even on Gmail. Only the outer flags restrict the result candidates.
		/// </summary>
		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void ThreadConditionsKeepIndependentMessagePredicates (SearchSyntax syntax)
		{
			var query = FolderQuery.Parse ("-thread:(folder:Inbox from:amy) thread:(ext:pdf)", MailSortField.Date, true, FolderFilter.Unread, syntax, true);
			var inbox = query.WithPlan (query.Plan!.ForFolder ("Inbox", "Inbox", "INBOX"));
			var criteria = inbox.Criteria (false, Gmail);

			Assert.That (query.CanSearchCache, Is.False);
			Assert.That (inbox.CanSearchCache, Is.True);
			Assert.That (criteria.Candidates, Is.SameAs (SearchQuery.NotSeen));
			Assert.That (criteria.ThreadFilters!.Values.Select (filter => filter.NeedsAttachmentCheck), Is.EqualTo (new[] { false, true }));
			Assert.That (criteria.ThreadFilters.Values.First ().Candidates.Term, Is.EqualTo (SearchTerm.FromContains));
			Assert.That (ImapAttachmentMatches.Create (inbox.Plan), Is.Not.Null);
			Assert.That (query.Plan.ForFolder ("Sent", "Sent", "Sent").ThreadQueries, Has.Count.EqualTo (1));
		}

		/// <summary>
		/// Only a single level of parenthesized conversation conditions is supported.
		/// </summary>
		[TestCase ("thread:alice")]
		[TestCase ("thread:()")]
		[TestCase ("thread:(thread:(from:amy))")]
		[TestCase ("fuzzy:(thread:(subject:bill))")]
		public void InvalidThreadConditionsAreRejected (string text)
		{
			Assert.Throws<FormatException> (() => MailSearchPlan.Parse (text, SearchSyntax.Gmail));
		}

		/// <summary>
		/// A group can contain ordinary fields but cannot open another conversation condition.
		/// </summary>
		[Test]
		public void ThreadSuggestionsFollowTheGroupBoundary ()
		{
			Assert.That (SearchSuggestion.Find ("thread:(fro", 11, SearchSyntax.Gmail, false).Single ().Text, Is.EqualTo ("from:"));
			Assert.That (SearchSuggestion.Find ("thread:(thr", 11, SearchSyntax.Gmail, true), Is.Empty);
			Assert.That (SearchSuggestion.Find ("thread:(a) thr", 14, SearchSyntax.Gmail, false).Single ().Text, Is.EqualTo ("thread:"));
		}

		/// <summary>
		/// A folder name matches every identical leaf, not partial names, ancestors or path suffixes.
		/// </summary>
		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void ScopeTermsSelectMailboxesBeforeBuildingImapCriteria (SearchSyntax syntax)
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "login", "imap.example", 993) {
				Description = "Work Mail", EmailAddress = "amy@example.org"
			};
			var query = FolderQuery.Parse ("account:WORK account:AMY@ folder:archives subject:invoice", MailSortField.Date, false, FolderFilter.All, syntax, true);
			var work = query.ForAccount (account);
			var plan = work.Plan!;

			Assert.That (query.ForAccount (null).CanMatch, Is.False);
			Assert.That (query.ForAccount (account with { Description = "Home" }).CanMatch, Is.False);
			Assert.That (query.ForAccount (account with { EmailAddress = "lee@example.org" }).CanMatch, Is.False);
			Assert.That (work.CanSearchCache, Is.False);
			Assert.Throws<InvalidOperationException> (() => work.Criteria (false, Gmail));

			foreach (var path in new[] { "[Gmail]/Archives", "Projects/Archives" }) {
				var folder = work.WithPlan (plan.ForFolder ("Archives", path, path));
				var predicate = (TextSearchQuery) folder.Criteria (false, Gmail).Candidates;

				Assert.That (folder.CanSearchCache, Is.True);
				Assert.That (predicate.Term, Is.EqualTo (SearchTerm.SubjectContains));
				Assert.That (predicate.Text, Is.EqualTo ("invoice"));
			}

			Assert.That (work.WithPlan (plan.ForFolder ("Old Archives", "Old Archives", "Old Archives")).CanMatch, Is.False);
			Assert.That (work.WithPlan (plan.ForFolder ("2026", "Archives/2026", "Archives/2026")).CanMatch, Is.False);
		}

		/// <summary>
		/// Folder paths are account-relative and can also use the server's hierarchy delimiter.
		/// </summary>
		[TestCase ("projects/archives", true)]
		[TestCase ("PROJECTS.Archives", true)]
		[TestCase ("Other/Archives", false)]
		[TestCase ("jects/Archives", false)]
		public void FolderPathsMatchInFull (string value, bool matches)
		{
			var plan = MailSearchPlan.Parse ("folder:" + value, SearchSyntax.Outlook).ForFolder ("Archives", "Projects/Archives", "Projects.Archives");

			Assert.That (plan.WithAttachments, Is.SameAs (matches ? SearchQuery.All : null));
			Assert.That (plan.WithoutAttachments, Is.SameAs (plan.WithAttachments));
		}

		/// <summary>
		/// Each mailbox keeps its own Boolean branches, including saved filters, negation and the search clock.
		/// </summary>
		[Test]
		public void ScopeTermsInSavedSearchesPreserveMessageConditions ()
		{
			var saved = new SavedSearch ("Bills", "account:local folder:(Inbox OR Receipts) hasattachment:yes", SearchSyntax.Outlook,
				default, "local", FolderFilter.Unread, MailSortField.Date, false);
			var query = FolderQuery.Parse ("query:Bills OR (-folder:Inbox newer_than:7d)", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true, [saved]);
			var pop = new MailAccount (Guid.NewGuid (), MailHost.Pop3, "owner", "pop.example", 995);
			var local = query.ForAccount (pop);
			var inbox = local.Plan!.ForFolder ("Inbox", "Inbox", "Local Inbox");
			var other = local.Plan.ForFolder ("Other", "Other", "Other");
			var remote = query.ForAccount (pop with { Provider = MailHost.Gmail });

			Assert.That (inbox.WithAttachments, Is.SameAs (SearchQuery.NotSeen));
			Assert.That (inbox.WithoutAttachments, Is.Null);
			Assert.That (other.WithAttachments!.Term, Is.EqualTo (SearchTerm.Younger));
			Assert.That (other.WithoutAttachments, Is.SameAs (other.WithAttachments));
			Assert.That (local.WithPlan (other).Criteria (false).AgeReference, Is.EqualTo (query.Plan!.ReferenceTime));
			Assert.That (remote.WithPlan (remote.Plan!.ForFolder ("Inbox", "Inbox", "INBOX")).CanMatch, Is.False);
		}

		/// <summary>
		/// Scope completions quote paths or labels containing spaces, and editable rules retain the exact value.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "folder:sent", "[Gmail]/Sent Mail", SearchValueKind.Folder)]
		[TestCase (SearchSyntax.Outlook, "account:work", "Work Mail", SearchValueKind.Account)]
		public void ScopeSuggestionsRoundTripThroughRules (SearchSyntax syntax, string prefix, string value, SearchValueKind kind)
		{
			SearchSuggestion.Find (prefix, prefix.Length, syntax, false, out var request);
			var match = request!.ScopeValues ([(value, "First"), (value.ToUpperInvariant (), "Second"), ("Unrelated", string.Empty)]).Single ();
			var completed = prefix[..match.Start] + match.Text;
			var (remaining, rules) = FolderQuery.SplitRules (completed, syntax, false);
			var term = rules!.Operands.Single ();

			Assert.That (request.Kind, Is.EqualTo (kind));
			Assert.That (remaining, Is.Empty);
			Assert.That (term.Value, Is.EqualTo (value));
			Assert.That (FolderQuery.Condition (term.Field, term.Value!, term.Negated, syntax), Is.EqualTo (completed));
		}

		/// <summary>
		/// Completion inserts a quoted name, and the editor keeps the reference rather than its current contents.
		/// </summary>
		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void SavedSearchNamesRoundTripThroughSuggestionsAndRules (SearchSyntax syntax)
		{
			var saved = new SavedSearch ("Team \"A\"", "release notes", syntax, default, "other", FolderFilter.Unread, MailSortField.Subject, true);
			const string text = "query:te OR from:amy";

			SearchSuggestion.Find (text, 8, syntax, false, out var request);
			var match = request!.SavedSearches ([saved]).Single ();
			var completed = text[..match.Start] + match.Text + text[match.End..];
			var (_, rules) = FolderQuery.SplitRules (completed, syntax, false);
			var term = rules!.Operands[0];

			Assert.That (request.Kind, Is.EqualTo (SearchValueKind.SavedSearch));
			Assert.That (completed, Is.EqualTo ("query:\"Team \\\"A\\\"\" OR from:amy"));
			Assert.That (term.Value, Is.EqualTo (saved.Name));
			Assert.That (FolderQuery.Condition (term.Field, term.Value!, term.Negated, syntax), Is.EqualTo (match.Label));

			var narrowed = FolderQuery.AddFilters (completed, new FolderSearchOptions (Subject: "project"), syntax, searches: [saved]);
			var query = FolderQuery.Parse (narrowed, MailSortField.Date, false, FolderFilter.All, syntax, false, [saved]);

			Assert.That (narrowed, Is.EqualTo ($"({completed}) subject:\"project\""));
			Assert.That (query.CanSearchCache, Is.True);
			Assert.That (query.Criteria (false, Gmail).Candidates.Term, Is.EqualTo (SearchTerm.And));
		}

		/// <summary>
		/// Only a native saved expression, not its local name or the outer query, can be sent to Gmail.
		/// </summary>
		[Test]
		public void GmailOnlyReferenceIsNotSearchedInTheCache ()
		{
			var saved = new SavedSearch ("Private", "label:travel", SearchSyntax.Gmail, default, "other", FolderFilter.All, MailSortField.Date, false);
			const string text = "query:Private OR body:trip";
			var query = FolderQuery.Parse (text, MailSortField.Date, false, FolderFilter.All, SearchSyntax.Outlook, true, [saved]);
			var criteria = (BinarySearchQuery) query.Criteria (false, Gmail).Candidates;

			Assert.That (query.CanSearchCache, Is.False);
			Assert.That (criteria.Term, Is.EqualTo (SearchTerm.Or));
			Assert.That (criteria.Left.Term, Is.EqualTo (SearchTerm.GMailRaw));
			Assert.That (((TextSearchQuery) criteria.Left).Text, Is.EqualTo ("label:travel"));
			Assert.Throws<InvalidOperationException> (() => query.Criteria (false));
			Assert.Throws<FormatException> (() => FolderQuery.Parse (text, MailSortField.Date, false, FolderFilter.All, SearchSyntax.Outlook, false, [saved]));
		}

		[TestCase ("from:amy (Fi| OR subject:notes)", "from:amy (filename: OR subject:notes)")]
		[TestCase ("{from:bob -fi|:*.patch}", "{from:bob -filename:*.patch}")]
		[TestCase ("subject:\"a \\\"quote\\\"\" newer_t|", "subject:\"a \\\"quote\\\"\" newer_than:")]
		[TestCase ("ext:(pdf OR (doc OR txt)) su|", "ext:(pdf OR (doc OR txt)) subject:")]
		public void CompletionReplacesOnlyTheOperator (string marked, string expected)
		{
			int caret = marked.IndexOf ('|');
			var text = marked.Remove (caret, 1);
			var suggestion = SearchSuggestion.Find (text, caret, SearchSyntax.Gmail, false).Single ();

			Assert.That (text[..suggestion.Start] + suggestion.Text + text[suggestion.End..], Is.EqualTo (expected));
		}

		[TestCase ("\"look for fi|\"")]
		[TestCase ("subject:\"a \\\" fi|")]
		[TestCase ("from:fi|")]
		[TestCase ("from: fi|")]
		[TestCase ("subject:(one OR (two fi|))")]
		[TestCase ("fuzzy:(fi|)")]
		[TestCase ("first-fi|")]
		[TestCase ("fi|rst")]
		[TestCase ("https://example.org/fi|")]
		[TestCase ("from:amy |")]
		public void CompletionLeavesValuesAndOrdinaryWordsAlone (string marked)
		{
			int caret = marked.IndexOf ('|');
			var text = marked.Remove (caret, 1);

			Assert.That (SearchSuggestion.Find (text, caret, SearchSyntax.Gmail, true), Is.Empty);
		}

		[Test]
		public void CompletionUsesTheSelectedDialectAndMatchingAlias ()
		{
			var gmail = SearchSuggestion.Find ("is", 2, SearchSyntax.Gmail, false);
			var outlook = SearchSuggestion.Find ("is", 2, SearchSyntax.Outlook, false);

			Assert.That (SearchSuggestion.Find ("bo", 2, SearchSyntax.Gmail, false).Single ().Text, Is.EqualTo ("body:"));
			Assert.That (SearchSuggestion.Find ("cont", 4, SearchSyntax.Gmail, false), Is.Empty);
			Assert.That (SearchSuggestion.Find ("cont", 4, SearchSyntax.Outlook, false).Single ().Text, Is.EqualTo ("content:"));
			Assert.That (gmail.Single ().Text, Is.EqualTo ("is:"));
			Assert.That (outlook.Select (match => match.Text), Is.EquivalentTo (new[] {
				"isread:", "isunread:", "isflagged:", "isanswered:", "isdraft:", "isforwarded:", "issigned:", "isencrypted:"
			}));
			foreach (var match in outlook) {
				Assert.That (match.Label, Is.EqualTo (match.Text));
				Assert.That (match.Example, Does.StartWith (match.Text));
				Assert.That (MailSearchPlan.Parse (match.Example, SearchSyntax.Outlook).IsStructured, Is.True);
			}
		}

		[Test]
		public void CompletionRespectsServerAndFuzzyGroupRestrictions ()
		{
			Assert.That (SearchSuggestion.Find ("lab", 3, SearchSyntax.Gmail, false), Is.Empty);
			Assert.That (SearchSuggestion.Find ("lab", 3, SearchSyntax.Gmail, true).Single ().Text, Is.EqualTo ("label:"));
			Assert.That (SearchSuggestion.Find ("fuzzy:(f", 8, SearchSyntax.Gmail, true).Single ().Text, Is.EqualTo ("from:"));
		}

		[TestCase (SearchSyntax.Gmail, "from:amy (-IS:Unr| OR has:attachment)", "from:amy (-IS:unread OR has:attachment)")]
		[TestCase (SearchSyntax.Gmail, "has:|", "has:attachment")]
		[TestCase (SearchSyntax.Outlook, "NOT isRead: N| subject:report", "NOT isRead: no subject:report")]
		[TestCase (SearchSyntax.Outlook, "hasattachments:y|", "hasattachments:yes")]
		[TestCase (SearchSyntax.Gmail, "ext:.pat|", "ext:.patch")]
		[TestCase (SearchSyntax.Outlook, "ext:(pdf OR (diff OR do|))", "ext:(pdf OR (diff OR docx))")]
		[TestCase (SearchSyntax.Gmail, "mimetype:text/ca|", "mimetype:text/calendar")]
		public void CompletionReplacesOnlyTheValue (SearchSyntax syntax, string marked, string expected)
		{
			int caret = marked.IndexOf ('|');
			var text = marked.Remove (caret, 1);
			var suggestion = SearchSuggestion.Find (text, caret, syntax, false).Single ();
			var completed = text[..suggestion.Start] + suggestion.Text + text[suggestion.End..];

			Assert.That (completed, Is.EqualTo (expected));
			Assert.That (MailSearchPlan.Parse (completed, syntax).IsStructured, Is.True);
		}

		/// <summary>
		/// State completions remain editable offline, with Outlook aliases resolving to the preferred field.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "is:ans", "is:answered")]
		[TestCase (SearchSyntax.Gmail, "is:una", "is:unanswered")]
		[TestCase (SearchSyntax.Gmail, "is:dr", "is:draft")]
		[TestCase (SearchSyntax.Gmail, "is:for", "is:forwarded")]
		[TestCase (SearchSyntax.Gmail, "is:sig", "is:signed")]
		[TestCase (SearchSyntax.Gmail, "is:enc", "is:encrypted")]
		[TestCase (SearchSyntax.Outlook, "isanswered:n", "answered:no")]
		[TestCase (SearchSyntax.Outlook, "isdraft:y", "draft:yes")]
		[TestCase (SearchSyntax.Outlook, "isforwarded:n", "forwarded:no")]
		[TestCase (SearchSyntax.Outlook, "issigned:t", "signed:true")]
		[TestCase (SearchSyntax.Outlook, "isencrypted:f", "encrypted:false")]
		public void MessageStateCompletionsRoundTripThroughAdvancedRules (SearchSyntax syntax, string prefix, string expected)
		{
			var match = SearchSuggestion.Find (prefix, prefix.Length, syntax, false).Single ();
			var (remaining, rules) = FolderQuery.SplitRules (prefix[..match.Start] + match.Text, syntax, false);
			var term = rules!.Operands.Single ();

			Assert.That (remaining, Is.Empty);
			Assert.That (FolderQuery.Condition (term.Field, term.Value!, term.Negated, syntax), Is.EqualTo (expected));
		}

		[TestCase (SearchSyntax.Gmail, "is:", "unread")]
		[TestCase (SearchSyntax.Outlook, "read:", "no")]
		[TestCase (SearchSyntax.Gmail, "ext:(pdf OR ", "diff")]
		[TestCase (SearchSyntax.Outlook, "mimetype:image/", "image/*")]
		public void CompletionOffersValuesForTheActiveField (SearchSyntax syntax, string text, string expected)
		{
			var matches = SearchSuggestion.Find (text, text.Length, syntax, false);

			Assert.That (matches.Select (match => match.Text), Does.Contain (expected));
		}

		[TestCase (SearchSyntax.Gmail, "after:")]
		[TestCase (SearchSyntax.Gmail, "older:")]
		[TestCase (SearchSyntax.Outlook, "received:")]
		[TestCase (SearchSyntax.Outlook, "sent:")]
		public void DateSuggestionsUseLocalCalendarDaysAndTheSelectedSyntax (SearchSyntax syntax, string field)
		{
			var today = DateTime.Today;
			var matches = SearchSuggestion.Find (field, field.Length, syntax, false);
			var format = syntax == SearchSyntax.Gmail ? "yyyy'/'MM'/'dd" : "yyyy-MM-dd";
			var dates = matches.Where (match => !match.IsDatePicker && char.IsAsciiDigit (match.Text[0])).ToArray ();

			Assert.That (dates.Select (match => match.Text), Is.EqualTo (new[] { today, today.AddDays (-1), today.AddDays (-7), today.AddMonths (-1) }
				.Select (day => day.ToString (format, System.Globalization.CultureInfo.InvariantCulture))));
			foreach (var date in dates) {
				Assert.That (date.Label, Is.EqualTo (field + date.Text));
				Assert.That (MailSearchPlan.Parse (date.Label, syntax).IsStructured, Is.True);
			}
		}

		/// <summary>
		/// Completion and rule editing retain moving calendar values rather than today's fixed dates.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "after:la", "after:\"last week\"")]
		[TestCase (SearchSyntax.Gmail, "before:th", "before:\"this month\"")]
		[TestCase (SearchSyntax.Outlook, "received:ye", "received:yesterday")]
		[TestCase (SearchSyntax.Outlook, "sent:la", "sent:\"last year\"")]
		public void RelativeDateSuggestionsSurviveRuleEditing (SearchSyntax syntax, string prefix, string expected)
		{
			var match = SearchSuggestion.Find (prefix, prefix.Length, syntax, false).Single (item => item.Label == expected);
			var completed = prefix[..match.Start] + match.Text + prefix[match.End..];
			var (remaining, rules) = FolderQuery.SplitRules (completed, syntax, false);
			var term = rules!.Operands.Single ();

			Assert.That (completed, Is.EqualTo (expected));
			Assert.That (remaining, Is.Empty);
			Assert.That (FolderQuery.Condition (term.Field, term.Value!, term.Negated, syntax), Is.EqualTo (expected));
		}

		[TestCase (SearchSyntax.Gmail, "2024/02/29")]
		[TestCase (SearchSyntax.Outlook, "2024-02-29")]
		public void CalendarPresetsUseCalendarMonthsAcrossLeapDay (SearchSyntax syntax, string expected)
		{
			var presets = SearchSuggestion.DatePresets (new DateOnly (2024, 3, 31), syntax);

			Assert.That (presets.Single (choice => choice.Description == "A month ago").Value, Is.EqualTo (expected));
		}

		[TestCase (SearchSyntax.Gmail, "subject:notes -newer:2024/0| is:read", "subject:notes -newer:2024/02/29 is:read")]
		[TestCase (SearchSyntax.Outlook, "NOT (sent:2024-|)", "NOT (sent:2024-02-29)")]
		public void CalendarReplacesOnlyTheDatePrefix (SearchSyntax syntax, string marked, string expected)
		{
			int caret = marked.IndexOf ('|');
			var text = marked.Remove (caret, 1);
			var picker = SearchSuggestion.Find (text, caret, syntax, false).Single (match => match.IsDatePicker);
			var completed = text[..picker.Start] + FolderQuery.FormatDate (new DateOnly (2024, 2, 29), syntax) + text[picker.End..];

			Assert.That (completed, Is.EqualTo (expected));
			Assert.That (MailSearchPlan.Parse (completed, syntax).IsStructured, Is.True);
		}

		[TestCase ("is:imp", "important")]
		[TestCase ("has:dr", "drive")]
		[TestCase ("has:yellow-s", "yellow-star")]
		[TestCase ("category:up", "updates")]
		[TestCase ("in:in", "inbox")]
		public void CompletionIdentifiesNativeGmailValues (string text, string expected)
		{
			var match = SearchSuggestion.Find (text, text.Length, SearchSyntax.Gmail, true).Single ();

			Assert.That (match.Text, Is.EqualTo (expected));
			Assert.That (match.Description, Does.Contain ("Gmail only"));
			Assert.That (SearchSuggestion.Find (text, text.Length, SearchSyntax.Gmail, false), Is.Empty);
		}

		[TestCase (SearchSyntax.Gmail, "is:", "unread")]
		[TestCase (SearchSyntax.Outlook, "isRead:", "no")]
		[TestCase (SearchSyntax.Outlook, "unread:", "true")]
		public void ValueRowsExplainTheResultWithoutRepeatingTheExpression (SearchSyntax syntax, string field, string value)
		{
			var matches = SearchSuggestion.Find (field, field.Length, syntax, false);
			var match = matches.Single (item => item.Text == value);

			Assert.That (match.Label, Is.EqualTo (field + value));
			Assert.That (match.Description, Is.EqualTo ("Messages you haven't read"));
			Assert.That (match.Example, Is.Empty);
		}

		[TestCase (SearchSyntax.Gmail, "read:|")]
		[TestCase (SearchSyntax.Outlook, "is:|")]
		[TestCase (SearchSyntax.Gmail, "is:unread|")]
		[TestCase (SearchSyntax.Gmail, "before:2026/01/01|")]
		[TestCase (SearchSyntax.Gmail, "after:\"2026|")]
		[TestCase (SearchSyntax.Outlook, "received:2026-01-01..2026-02-01|")]
		[TestCase (SearchSyntax.Outlook, "after:|")]
		[TestCase (SearchSyntax.Gmail, "is:un|read")]
		[TestCase (SearchSyntax.Gmail, "subject:\"find is:un|\"")]
		[TestCase (SearchSyntax.Gmail, "subject:(foo OR ext:p|)")]
		[TestCase (SearchSyntax.Gmail, "fuzzy:(ext:p|)")]
		[TestCase (SearchSyntax.Gmail, "subject:is:un|")]
		[TestCase (SearchSyntax.Gmail, "not-is:un|")]
		[TestCase (SearchSyntax.Outlook, "https://example.org/ext:p|")]
		public void CompletionSkipsInapplicableOrCompleteValues (SearchSyntax syntax, string marked)
		{
			int caret = marked.IndexOf ('|');
			var text = marked.Remove (caret, 1);

			Assert.That (SearchSuggestion.Find (text, caret, syntax, true), Is.Empty);
		}

		[TestCase (SearchSyntax.Gmail, "subject:notes -from:Al| is:read", "subject:notes -from:alice@example.org is:read")]
		[TestCase (SearchSyntax.Outlook, "to:(bob OR al|)", "to:(bob OR alice@example.org)")]
		[TestCase (SearchSyntax.Outlook, "cc: al|", "cc: alice@example.org")]
		[TestCase (SearchSyntax.Gmail, "participant:(bob OR al|)", "participant:(bob OR alice@example.org)")]
		[TestCase (SearchSyntax.Outlook, "-recipient:al|", "-recipient:alice@example.org")]
		[TestCase (SearchSyntax.Outlook, "replyto:al|", "replyto:alice@example.org")]
		[TestCase (SearchSyntax.Gmail, "sender:al|", "sender:alice@example.org")]
		[TestCase (SearchSyntax.Gmail, "fuzzy:(from:al|)", "fuzzy:(from:alice@example.org)")]
		public void AddressCompletionMergesContactsAndRecentMailboxes (SearchSyntax syntax, string marked, string expected)
		{
			int caret = marked.IndexOf ('|');
			var text = marked.Remove (caret, 1);
			var contacts = new[] { new ContactAddress ("Alice Smith", "alice@example.org"), new ContactAddress ("Alan", "invalid") };
			var recent = InternetAddressList.Parse ("Other <ALICE@example.org>, Sal <sal@example.org>, Alex <alex@example.org>, bob@example.org");

			SearchSuggestion.Find (text, caret, syntax, true, out var request);

			Assert.That (request!.Kind, Is.EqualTo (SearchValueKind.Address));
			var matches = request.Addresses (contacts, recent.Mailboxes);
			var first = matches.First ();
			var completed = text[..first.Start] + first.Text + text[first.End..];

			Assert.That (matches.Select (match => match.Text), Is.EqualTo (new[] { "alice@example.org", "alex@example.org", "sal@example.org" }));
			Assert.That (first.Description, Is.EqualTo ("Alice Smith"));
			Assert.That (completed, Is.EqualTo (expected));
			Assert.That (MailSearchPlan.Parse (completed, syntax).IsStructured, Is.True);
		}

		[Test]
		public void AddressCompletionQuotesSearchDelimitersAndInsertsOnlyTheMailbox ()
		{
			const string text = "bcc:team";
			var contacts = new[] { new ContactAddress ("Team OR is:read", "team{west}@example.org") };

			SearchSuggestion.Find (text, text.Length, SearchSyntax.Gmail, false, out var request);
			var match = request!.Addresses (contacts, []).Single ();
			var query = MailSearchPlan.Parse (match.Label, SearchSyntax.Gmail);

			Assert.That (match.Label, Is.EqualTo ("bcc:\"team{west}@example.org\""));
			Assert.That (((TextSearchQuery) query.WithAttachments!).Text, Is.EqualTo ("team{west}@example.org"));
		}

		[Test]
		public void SearchOptionsCompleteLiteralValuesBeforeFormattingTheQuery ()
		{
			var address = new SearchValueRequest (0, null, "team", SearchValueKind.Address);
			var list = new SearchValueRequest (0, null, "news", SearchValueKind.ListId);
			var sender = address.Addresses ([new ContactAddress ("Team", "team{west}@example.org")], []).Single ();
			var mailingList = list.ListIds (["News <news.lists.example>"]).Single ();
			var options = new FolderSearchOptions (From: sender.Text, ListId: mailingList.Text);

			Assert.That (sender.Label, Is.EqualTo ("team{west}@example.org"));
			Assert.That (mailingList.Label, Is.EqualTo ("news.lists.example"));
			Assert.That (FolderQuery.AddFilters (string.Empty, options, SearchSyntax.Gmail),
				Is.EqualTo ("from:\"team{west}@example.org\" listid:\"news.lists.example\""));
			Assert.That (FolderQuery.Condition (MailSearchOperator.Find ("cc")!, sender.Text, false, SearchSyntax.Outlook),
				Is.EqualTo ("cc:\"team{west}@example.org\""));
		}

		[Test]
		public void ListCompletionUsesOnlyValidIdentifiersAndRanksPrefixMatchesFirst ()
		{
			const string text = "listid:team";
			string?[] headers = [null, "team", "Team <other.example>", "<myteam.example>", "News <Team.Lists.Example>", "<team.lists.example>"];

			SearchSuggestion.Find (text, text.Length, SearchSyntax.Outlook, false, out var request);

			Assert.That (request!.Kind, Is.EqualTo (SearchValueKind.ListId));
			var matches = request.ListIds (headers);

			Assert.That (matches.Select (match => match.Text), Is.EqualTo (new[] { "Team.Lists.Example", "myteam.example" }));
			Assert.That (matches[0].Label, Is.EqualTo ("listid:Team.Lists.Example"));
		}

		/// <summary>
		/// A partial identifier can be completed in the search box and edited as a portable rule.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "messageid:ab")]
		[TestCase (SearchSyntax.Outlook, "references:<ab")]
		public void MessageIdCompletionInsertsOneCompleteIdentifier (SearchSyntax syntax, string text)
		{
			SearchSuggestion.Find (text, text.Length, syntax, false, out var request);

			Assert.That (request!.Kind, Is.EqualTo (SearchValueKind.MessageId));
			var matches = request.MessageIds ([null, "cab@example.org", "ab", "abc@example.org", "<ABC@example.org>"]);
			var completed = text[..matches[0].Start] + matches[0].Text;
			var (remaining, rules) = FolderQuery.SplitRules (completed, syntax, false);

			Assert.That (matches.Select (item => item.Text), Is.EqualTo (new[] { "abc@example.org", "cab@example.org" }));
			Assert.That (remaining, Is.Empty);
			Assert.That (rules!.Operands.Single ().Value, Is.EqualTo ("abc@example.org"));
			Assert.That (FolderQuery.Condition (rules.Operands.Single ().Field, "abc@example.org", false, syntax), Is.EqualTo (completed));
		}

		/// <summary>
		/// Named headers round-trip through Advanced options and stay IMAP substrings even on Gmail.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "header:Message-Id:x", "Message-Id", "x")]
		[TestCase (SearchSyntax.Outlook, "header:Message-Id:<abc@example.org>", "Message-Id", "<abc@example.org>")]
		[TestCase (SearchSyntax.Gmail, "header:X-Note:\"status: in progress\"", "X-Note", "status: in progress")]
		public void HeaderSearchPreservesTheCompleteValue (SearchSyntax syntax, string text, string name, string value)
		{
			var completion = SearchSuggestion.Find ("head", 4, syntax, false).Single ();
			var (remaining, rules) = FolderQuery.SplitRules (text, syntax, false);
			var term = rules!.Operands.Single ();
			var edited = FolderQuery.Condition (term.Field, term.Value!, term.Negated, syntax);
			var query = FolderQuery.Parse (edited, MailSortField.Index, false, FolderFilter.All, syntax, true);
			var header = (HeaderSearchQuery) query.Criteria (false, Gmail).Candidates;

			Assert.That (completion.Text, Is.EqualTo ("header:"));
			Assert.That (remaining, Is.Empty);
			Assert.That ((header.Field, header.Value), Is.EqualTo ((name, value)));
		}

		/// <summary>
		/// Gmail's spelling resolves to the single editable field without adding another completion.
		/// </summary>
		[Test]
		public void GmailMessageIdAliasUsesThePortableEditor ()
		{
			const string text = "rfc822msgid:abc@example.org";
			var (remaining, rules) = FolderQuery.SplitRules (text, SearchSyntax.Gmail, false);
			var field = rules!.Operands.Single ().Field;

			Assert.That (remaining, Is.Empty);
			Assert.That (field, Is.SameAs (MailSearchOperator.Find ("messageid")));
			Assert.That (MailSearchOperator.ForSyntax (SearchSyntax.Gmail).Where (item => item.ValueKind == SearchValueKind.MessageId)
				.Select (item => item.Name), Is.EquivalentTo (new[] { "messageid", "references" }));
			Assert.That (SearchSuggestion.Find ("rfc", 3, SearchSyntax.Gmail, true), Is.Empty);
			Assert.That (SearchSuggestion.Find ("mess", 4, SearchSyntax.Gmail, true).Single ().Text, Is.EqualTo ("messageid:"));
			SearchSuggestion.Find (text, text.Length, SearchSyntax.Outlook, true, out var request);
			Assert.That (request, Is.Null);
		}

		[TestCase ("\"from:al|\"")]
		[TestCase ("from:\"al|\"")]
		[TestCase ("subject:(from:al|)")]
		[TestCase ("from:(bob OR|)")]
		[TestCase ("from:al|ice")]
		[TestCase ("deliveredto:al|")]
		public void IneligiblePrefixesDoNotRequestPersonalData (string marked)
		{
			int caret = marked.IndexOf ('|');
			var text = marked.Remove (caret, 1);

			SearchSuggestion.Find (text, caret, SearchSyntax.Gmail, false, out var request);

			Assert.That (request, Is.Null);
		}

		/// <summary>
		/// Checks the selected branch, its siblings, and a mailbox in a different account.
		/// </summary>
		[Test]
		public void SavedFolderFollowsTheMailboxKeyRatherThanItsName ()
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "user", "imap.example", 993);
			var area = new SearchArea (SearchScope.Subfolders, true);
			var original = area.Anchor (account, "Projects", "key1");

			Assert.That (area.Anchor (account, "Renamed", "key1"), Is.EqualTo (original));
			Assert.That (area.Anchor (account, "Projects", "key2"), Is.Not.EqualTo (original));
			Assert.That (area.Anchor (account, "INBOX", ""), Is.EqualTo (area.Anchor (account, "INBOX", "key3")));
			Assert.That (area.Anchor (null, "Projects", "local/8"), Is.Not.EqualTo (area.Anchor (null, "Projects", "local/9")));
		}

		[Test]
		public void SavedAccountDoesNotFollowTheSelectedFolderIntoAnotherAccount ()
		{
			var first = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "user", "imap.example", 993);
			var second = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "user", "imap.example", 993);
			var pop = new MailAccount (Guid.NewGuid (), MailHost.Pop3, "user", "pop.example", 995);
			var area = new SearchArea (SearchScope.CurrentAccount, false);
			var all = area with { Scope = SearchScope.AllAccounts };

			Assert.That (area.Anchor (first, "INBOX", ""), Is.EqualTo (area.Anchor (first, "Archive", "key1")));
			Assert.That (area.Anchor (first, "INBOX", ""), Is.Not.EqualTo (area.Anchor (second, "INBOX", "")));
			Assert.That (area.Anchor (pop, "INBOX", "pop"), Is.EqualTo (area.Anchor (null, "Inbox", "local/1")));
			Assert.That (all.Anchor (first, "INBOX", ""), Is.EqualTo (all.Anchor (null, "Inbox", "local/1")));
		}

		[Test]
		public void ScopesUseTreeAncestryAndAccountIdentity ()
		{
			var folder = new SearchArea (SearchScope.CurrentFolder, false);
			var branch = new SearchArea (SearchScope.Subfolders, false);
			var account = new SearchArea (SearchScope.CurrentAccount, false);
			var all = new SearchArea (SearchScope.AllAccounts, false);

			Assert.That (folder.Includes (false, true, true, FolderAttributes.None), Is.False);
			Assert.That (branch.Includes (true, false, true, FolderAttributes.None), Is.True);
			Assert.That (branch.Includes (false, true, true, FolderAttributes.None), Is.True);
			Assert.That (branch.Includes (false, false, true, FolderAttributes.None), Is.False);
			Assert.That (account.Includes (false, false, true, FolderAttributes.None), Is.True);
			Assert.That (account.Includes (false, false, false, FolderAttributes.None), Is.False);
			Assert.That (all.Includes (false, false, false, FolderAttributes.None), Is.True);
		}

		/// <summary>
		/// Broadening a local search to all accounts makes server-only terms editable and valid for submission.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "label:pending")]
		[TestCase (SearchSyntax.Outlook, "fuzzy:budget")]
		public void SearchScopeControlsServerOnlyRules (SearchSyntax syntax, string text)
		{
			var account = new SearchArea (SearchScope.CurrentAccount, true);
			var all = account with { Scope = SearchScope.AllAccounts };
			var local = account.CanSearchRemote (false);

			Assert.That (FolderQuery.SplitRules (text, syntax, local).Text, Is.EqualTo (text));
			Assert.That (() => FolderQuery.Parse (text, MailSortField.Date, false, FolderFilter.All, syntax, local), Throws.InstanceOf<FormatException> ());

			foreach (var remote in new[] { all.CanSearchRemote (false), account.CanSearchRemote (true) }) {
				var (remaining, rules) = FolderQuery.SplitRules (text, syntax, remote);
				var query = FolderQuery.Parse (text, MailSortField.Date, false, FolderFilter.All, syntax, remote);

				Assert.That (remaining, Is.Empty);
				Assert.That (rules!.Operands.Single ().Text, Is.EqualTo (text));
				Assert.That (query.Text, Is.EqualTo (text));
			}
		}

		/// <summary>
		/// A direct search still works in Junk or Trash; broader searches require opting in.
		/// </summary>
		[TestCase (FolderAttributes.Junk)]
		[TestCase (FolderAttributes.Trash)]
		public void BroaderScopesExcludeSpecialBranchesByDefault (FolderAttributes attributes)
		{
			Assert.That (default (SearchArea).Includes (true, false, true, attributes), Is.True);

			foreach (var scope in new[] { SearchScope.Subfolders, SearchScope.CurrentAccount, SearchScope.AllAccounts }) {
				Assert.That (new SearchArea (scope, false).Includes (false, true, true, attributes), Is.False);
				Assert.That (new SearchArea (scope, true).Includes (false, true, true, attributes), Is.True);
			}
		}

		[TestCase (SearchSyntax.Gmail, "is:unread has:attachment")]
		[TestCase (SearchSyntax.Outlook, "read:no hasattachment:yes")]
		public void FiltersNarrowBothAlternatives (SearchSyntax syntax, string flags)
		{
			var text = FolderQuery.AddFilters ("budget OR forecast", new FolderSearchOptions (Unread: true, Attachments: true), syntax);
			var plan = MailSearchPlan.Parse (text, syntax);

			Assert.That (text, Is.EqualTo ("(budget OR forecast) " + flags));
			Assert.That (plan.WithoutAttachments, Is.Null);
			Assert.That (plan.WithAttachments!.Term, Is.EqualTo (SearchTerm.And));
		}

		/// <summary>
		/// Independent fields can move into the editor without splitting a mixed alternative or a fuzzy expression.
		/// </summary>
		[Test]
		public void AdvancedEditorExtractsOnlyIndependentConditions ()
		{
			const string text = "from:amy (fuzzy:(budget OR subject:cost) OR subject:forecast) -fuzzy:(subject:plan OR from:jo) is:unread";
			var (remaining, rules) = FolderQuery.SplitRules (text, SearchSyntax.Gmail, true);

			Assert.That (remaining, Is.EqualTo ("(fuzzy:(budget OR subject:cost) OR subject:forecast) AND -fuzzy:(subject:plan OR from:jo)"));
			Assert.That (rules!.Operands.Select (row => row.Text), Is.EqualTo (new[] { "from:amy", "is:unread" }));
		}

		/// <summary>
		/// A partial conversion must not drop terms or change which operands a field or negation covers.
		/// </summary>
		[TestCase ("")]
		[TestCase ("  ")]
		[TestCase ("+budget")]
		[TestCase ("budget AROUND 5 forecast")]
		[TestCase ("\"budget AROUND 5 forecast\"")]
		[TestCase ("subject:(budget ADJ/0 forecast)")]
		[TestCase ("budget NEAR/2 forecast OR from:amy")]
		[TestCase ("from:amy OR +budget")]
		[TestCase ("-(from:amy +budget)")]
		[TestCase ("subject:(report \" padded \")")]
		[TestCase ("from:amy (subject:")]
		[TestCase ("fuzzy:(subject:plan OR from:jo)")]
		public void AdvancedEditorKeepsIndivisibleOrInvalidInputAsText (string text)
		{
			var (remaining, rules) = FolderQuery.SplitRules (text, SearchSyntax.Gmail, true);

			Assert.That (remaining, Is.EqualTo (text));
			Assert.That (rules, Is.Null);
		}

		/// <summary>
		/// Plain text is one Anywhere phrase, whereas bare words in a structured search are independent conditions.
		/// </summary>
		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void AdvancedEditorDistinguishesPlainPhrasesFromSeparateTerms (SearchSyntax syntax)
		{
			var (text, phrase) = FolderQuery.SplitRules ("release notes", syntax, false);
			var (remaining, rules) = FolderQuery.SplitRules ("alpha from:amy beta", syntax, false);

			Assert.That (text, Is.Empty);
			Assert.That (phrase!.Operands.Single ().Field, Is.Null);
			Assert.That (phrase.Operands.Single ().Value, Is.EqualTo ("release notes"));
			Assert.That (remaining, Is.Empty);
			Assert.That (rules!.Operands.Select (item => item.Value), Is.EqualTo (new[] { "alpha", "amy", "beta" }));
			Assert.That (rules.Operands.Select (item => item.Field?.Name), Is.EqualTo (new[] { null, "from", null }));
		}

		/// <summary>
		/// Anywhere participates in alternatives and negated groups without absorbing adjacent fields.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "from:alice OR budget", true, false)]
		[TestCase (SearchSyntax.Gmail, "-(from:alice budget)", false, true)]
		[TestCase (SearchSyntax.Outlook, "NOT (from:alice OR \"budget\")", true, true)]
		public void AdvancedEditorImportsMixedGroups (SearchSyntax syntax, string query, bool any, bool negated)
		{
			var (text, group) = FolderQuery.SplitRules (query, syntax, false);

			Assert.That (text, Is.Empty);
			Assert.That (group!.MatchAny, Is.EqualTo (any));
			Assert.That (group.Negated, Is.EqualTo (negated));
			Assert.That (group.Operands[0].Field!.Name, Is.EqualTo ("from"));
			Assert.That (group.Operands[1].Field, Is.Null);
			Assert.That (group.Operands[1].Value, Is.EqualTo ("budget"));
		}

		/// <summary>
		/// A negated Anywhere value containing query syntax round-trips as one literal term.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "-")]
		[TestCase (SearchSyntax.Outlook, "NOT ")]
		public void AnywhereQuotesLiteralSearchSyntax (SearchSyntax syntax, string prefix)
		{
			const string value = "OR from:amy \"release notes\"";
			var query = FolderQuery.Condition (null, value, true, syntax);
			var (_, group) = FolderQuery.SplitRules (query, syntax, false);
			var term = group!.Operands.Single ();

			Assert.That (query, Is.EqualTo (prefix + "\"OR from:amy \\\"release notes\\\"\""));
			Assert.That (term.Field, Is.Null);
			Assert.That (term.Negated, Is.True);
			Assert.That (term.Value, Is.EqualTo (value));
		}

		/// <summary>
		/// A negated condition belongs on its own row, not on a group that may later contain more conditions.
		/// </summary>
		[Test]
		public void AdvancedEditorImportsOnlyAvailableFieldsAndKeepsSingleConditionNegation ()
		{
			var (remaining, rules) = FolderQuery.SplitRules ("-from:amy label:pending", SearchSyntax.Gmail, false);
			var (current, full) = FolderQuery.SplitRules ("-from:amy", SearchSyntax.Gmail, false);

			Assert.That (remaining, Is.EqualTo ("label:pending"));
			Assert.That (rules!.Operands.Single ().Negated, Is.True);
			Assert.That (current, Is.Empty);
			Assert.That (full!.Negated, Is.False);
			Assert.That (full.Operands.Single ().Negated, Is.True);
		}

		[Test]
		public void AdvancedRulesNarrowAnExistingDisjunctionWithNestedAlternatives ()
		{
			const SearchSyntax syntax = SearchSyntax.Gmail;
			var extension = MailSearchOperator.Find ("ext")!;
			var alternatives = FolderQuery.Group ([
				FolderQuery.Condition (extension, "patch", false, syntax),
				FolderQuery.Condition (extension, "diff", false, syntax)
			], true, false, syntax);
			var group = FolderQuery.Group ([
				FolderQuery.Condition (MailSearchOperator.Find ("subject")!, "release notes", true, syntax),
				alternatives
			], false, false, syntax);
			var text = FolderQuery.AddFilters ("from:amy OR from:bob", new FolderSearchOptions (Unread: true), syntax, group);
			var plan = MailSearchPlan.Parse (text, syntax);

			Assert.That (text, Is.EqualTo ("(from:amy OR from:bob) is:unread (-subject:\"release notes\" (ext:patch OR ext:diff))"));
			Assert.That (plan.WithAttachments!.Term, Is.EqualTo (SearchTerm.And));
			Assert.That (plan.CanUseGmailRaw, Is.False);
		}

		[TestCase (SearchSyntax.Gmail, "-")]
		[TestCase (SearchSyntax.Outlook, "NOT ")]
		public void NegatedGroupsKeepLiteralValuesInsideTheirConditions (SearchSyntax syntax, string prefix)
		{
			const string value = "A \"quote\" OR from:bob (C:\\mail)";
			var subject = FolderQuery.Condition (MailSearchOperator.Find ("subject")!, value, false, syntax);
			var file = FolderQuery.Condition (MailSearchOperator.Find ("filename")!, "*.patch", false, syntax);
			var group = FolderQuery.Group ([subject, file], true, true, syntax);
			var text = FolderQuery.AddFilters ("release notes", new FolderSearchOptions (), syntax, group);

			Assert.That (text, Is.EqualTo ("\"release notes\" " + prefix + "(subject:\"A \\\"quote\\\" OR from:bob (C:\\\\mail)\" OR filename:*.patch)"));
			Assert.That (((TextSearchQuery) MailSearchPlan.Parse (subject, syntax).WithAttachments!).Text, Is.EqualTo (value));
			Assert.That (MailSearchPlan.Parse (text, syntax).IsStructured, Is.True);
		}

		[TestCase (SearchSyntax.Gmail, "")]
		[TestCase (SearchSyntax.Outlook, "  ")]
		public void BlankConditionsLeaveTheRestOfThePreviewIntact (SearchSyntax syntax, string value)
		{
			var blank = FolderQuery.Condition (MailSearchOperator.Find ("from")!, value, true, syntax);
			var empty = FolderQuery.Group ([blank], false, true, syntax);
			var rules = FolderQuery.Group ([blank, "subject:budget", empty, "to:amy", blank], true, false, syntax);
			var filters = new FolderSearchOptions (From: "bob");

			Assert.That (FolderQuery.AddFilters ("release notes", new FolderSearchOptions (), syntax, empty), Is.EqualTo ("release notes"));
			Assert.That (FolderQuery.AddFilters ("release notes", filters, syntax, rules),
				Is.EqualTo ("\"release notes\" from:\"bob\" (subject:budget OR to:amy)"));
		}

		[Test]
		public void FiltersPreservePlainPhrasesAndLiteralFieldValues ()
		{
			var text = FolderQuery.AddFilters ("release notes", new FolderSearchOptions (From: " Amy Lee ", Subject: "a \"quote\" in C:\\mail"), SearchSyntax.Outlook);
			var plan = MailSearchPlan.Parse (text, SearchSyntax.Outlook);
			var conjunction = (BinarySearchQuery) plan.WithAttachments!;

			Assert.That (text, Does.StartWith ("\"release notes\" from:\"Amy Lee\""));
			Assert.That (((TextSearchQuery) conjunction.Right).Text, Is.EqualTo ("a \"quote\" in C:\\mail"));
		}

		[Test]
		public void FiltersPreserveNativeGmailTerms ()
		{
			var text = FolderQuery.AddFilters ("label:family", new FolderSearchOptions (Unread: true), SearchSyntax.Gmail);
			var query = FolderQuery.Parse (text, MailSortField.Date, false, FolderFilter.All, SearchSyntax.Gmail, true);

			Assert.That (((TextSearchQuery) query.Criteria (false, Gmail).Candidates).Text, Is.EqualTo ("(label:family) is:unread"));
		}

		[Test]
		public void DialogOptionsCanNarrowNativeGmailTermsAcrossAMonthBoundary ()
		{
			var options = new FolderSearchOptions (To: "Amy", Include: "release notes", Exclude: "old draft", Size: "2", Unit: "MB",
				Date: new DateTime (2024, 3, 1), Days: 1);
			var text = FolderQuery.AddFilters ("label:family", options, SearchSyntax.Gmail);
			var query = FolderQuery.Parse (text, MailSortField.Date, false, FolderFilter.All, SearchSyntax.Gmail, true);

			Assert.That (text, Is.EqualTo ("(label:family) to:\"Amy\" \"release notes\" -\"old draft\" larger:2M after:2024/02/29 before:2024/03/03"));
			Assert.That (query.Criteria (false, Gmail).Candidates.Term, Is.EqualTo (SearchTerm.GMailRaw));
		}

		[Test]
		public void OutlookOptionsUseInclusiveReceivedDatesAndStrictSize ()
		{
			var options = new FolderSearchOptions (Exclude: "old draft", Size: "2", Unit: "KB", Smaller: true, Date: new DateTime (2024, 3, 1), Days: 1);
			var text = FolderQuery.AddFilters (string.Empty, options, SearchSyntax.Outlook);

			Assert.That (text, Is.EqualTo ("NOT \"old draft\" messagesize:<2KB received:2024-02-29..2024-03-02"));
			Assert.That (MailSearchPlan.Parse (text, SearchSyntax.Outlook).IsStructured, Is.True);
		}

		[TestCase ("-1")]
		[TestCase ("2 OR subject:invoice")]
		[TestCase ("9223372036854775807")]
		public void InvalidSizeCannotBecomeASearchTerm (string size)
		{
			Assert.That (() => FolderQuery.AddFilters (string.Empty, new FolderSearchOptions (Size: size), SearchSyntax.Gmail), Throws.TypeOf<FormatException> ());
		}

		/// <summary>
		/// Body-only searches stay portable even when the server supports native Gmail searches.
		/// </summary>
		[Test]
		public void BodySearchUsesImapBodyEvenOnGmail ()
		{
			var query = FolderQuery.Parse ("body:\"release notes\"", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var gmail = (TextSearchQuery) query.Criteria (false, Gmail).Candidates;

			Assert.That (query.CanSearchCache, Is.True);
			Assert.That ((gmail.Term, gmail.Text), Is.EqualTo ((SearchTerm.BodyContains, "release notes")));
		}

		/// <summary>
		/// A live Gmail search uses the native spelling without changing the input or the portable plan.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "messageid:<abc+123@example.org>")]
		[TestCase (SearchSyntax.Gmail, "rfc822msgid:abc+123@example.org")]
		[TestCase (SearchSyntax.Outlook, "messageid:abc+123@example.org")]
		public void MessageIdUsesTheConnectedServersCapabilities (SearchSyntax syntax, string text)
		{
			var query = FolderQuery.Parse (text, MailSortField.Index, false, FolderFilter.All, syntax, true);
			var gmail = (TextSearchQuery) query.Criteria (false, Gmail).Candidates;
			var imap = (HeaderSearchQuery) query.Criteria (false, new ImapCapabilities ([])).Candidates;

			Assert.That ((gmail.Term, gmail.Text), Is.EqualTo ((SearchTerm.GMailRaw, "rfc822msgid:abc+123@example.org")));
			Assert.That ((imap.Field, imap.Value), Is.EqualTo (("Message-Id", "<abc+123@example.org>")));
			Assert.That (query.Criteria (false).Candidates, Is.SameAs (imap));
			Assert.That (query.CanSearchCache, Is.True);
			Assert.That (query.Text, Is.EqualTo (text));
		}

		/// <summary>
		/// Only actual ID operands change in a native query, including when it is referenced by name.
		/// </summary>
		[Test]
		public void GmailOnlyExpressionsTranslateMessageIdsWithoutChangingLiterals ()
		{
			const string text = "label:work {MESSAGEID:\"<a@example.org>\" -messageid:b@example.org} subject:\"messageid:keep\"";
			const string expected = "label:work {rfc822msgid:a@example.org -rfc822msgid:b@example.org} subject:\"messageid:keep\"";
			var saved = new SavedSearch ("Work", text, SearchSyntax.Gmail, default, "other", FolderFilter.All, MailSortField.Index, false);
			var direct = FolderQuery.Parse (text, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var reference = FolderQuery.Parse ("query:Work", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook, true, [saved]);

			foreach (var query in new[] { direct, reference }) {
				Assert.That (query.CanSearchCache, Is.False);
				Assert.Throws<InvalidOperationException> (() => query.Criteria (false));
				Assert.That (((TextSearchQuery) query.Criteria (false, Gmail).Candidates).Text, Is.EqualTo (expected));
			}
		}

		/// <summary>
		/// Non-native conditions and membership filters stay outside the Gmail Message-ID predicate.
		/// </summary>
		[Test]
		public void MixedMessageIdSearchKeepsOtherPredicatesPortable ()
		{
			var query = FolderQuery.Parse ("-messageid:abc@example.org ext:pdf", MailSortField.Index, false, FolderFilter.Unread, SearchSyntax.Gmail, true);
			var criteria = query.Criteria (false, Gmail);
			var and = (BinarySearchQuery) criteria.Candidates;
			var not = (UnarySearchQuery) and.Right;

			Assert.That (criteria.NeedsAttachmentCheck, Is.True);
			Assert.That (and.Left, Is.SameAs (SearchQuery.NotSeen));
			Assert.That (not.Term, Is.EqualTo (SearchTerm.Not));
			Assert.That (((TextSearchQuery) not.Operand).Text, Is.EqualTo ("rfc822msgid:abc@example.org"));
		}

		[Test]
		public void NativeGmailSearchStillAppliesTheFolderFilters ()
		{
			var folderQuery = FolderQuery.Parse ("has:attachment", MailSortField.Date, true, FolderFilter.Flagged, SearchSyntax.Gmail, true);
			var portable = folderQuery.Criteria (true);
			var native = folderQuery.Criteria (true, Gmail);

			Assert.That (portable.NeedsAttachmentCheck, Is.True);
			Assert.That (portable.Without, Is.Null);
			var flags = (BinarySearchQuery) portable.With!;
			Assert.That (flags.Left.Term, Is.EqualTo (SearchTerm.Flagged));
			Assert.That (flags.Right.Term, Is.EqualTo (SearchTerm.NotDeleted));
			Assert.That (native.NeedsAttachmentCheck, Is.False);
			var raw = (BinarySearchQuery) native.Candidates;
			Assert.That (((BinarySearchQuery) raw.Left).Right.Term, Is.EqualTo (SearchTerm.NotDeleted));
			Assert.That (((TextSearchQuery) raw.Right).Text, Is.EqualTo ("has:attachment"));
			Assert.That (raw.Right.Term, Is.EqualTo (SearchTerm.GMailRaw));
		}

		[Test]
		public void MimeFiltersKeepOnlyNecessaryServerCriteriaEvenOnGmail ()
		{
			var query = FolderQuery.Parse ("subject:gcc -ext:(zip OR gz)", MailSortField.Index, true, FolderFilter.All, SearchSyntax.Gmail, true);
			var criteria = query.Criteria (true, Gmail);
			var both = (BinarySearchQuery) criteria.Candidates;

			Assert.That (criteria.NeedsRefinement, Is.True);
			Assert.That (both.Term, Is.EqualTo (SearchTerm.And));
			Assert.That (both.Left, Is.SameAs (SearchQuery.NotDeleted));
			Assert.That (both.Right.Term, Is.EqualTo (SearchTerm.SubjectContains));

			query = FolderQuery.Parse ("-(subject:gcc OR filename:*.patch)", MailSortField.Index, true, FolderFilter.All, SearchSyntax.Gmail, true);
			var not = (UnarySearchQuery) query.Criteria (false, Gmail).Candidates;

			Assert.That (not.Term, Is.EqualTo (SearchTerm.Not));
			Assert.That (not.Operand.Term, Is.EqualTo (SearchTerm.SubjectContains));

			query = FolderQuery.Parse ("-(subject:gcc mimetype:text/*)", MailSortField.Index, true, FolderFilter.All, SearchSyntax.Gmail, true);
			Assert.That (query.Criteria (false, Gmail).Candidates, Is.SameAs (SearchQuery.All));
		}

		[Test]
		public void GmailOnlyOperatorsRequireTheExtensionNotJustAnImapConnection ()
		{
			var folderQuery = FolderQuery.Parse ("label:family", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);

			Assert.That (() => folderQuery.Criteria (false), Throws.InvalidOperationException.With.Message.Contains ("label"));
			Assert.That (folderQuery.Criteria (false, Gmail).Candidates.Term, Is.EqualTo (SearchTerm.GMailRaw));
			Assert.That (() => FolderQuery.Parse ("label:family", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, false),
				Throws.InstanceOf<FormatException> ());
		}

		[Test]
		public void OutlookInputIsTranslatedEvenOnGmail ()
		{
			var folderQuery = FolderQuery.Parse ("hasattachment:no AND read:no", MailSortField.Index, true, FolderFilter.All, SearchSyntax.Outlook, true);
			var criteria = folderQuery.Criteria (false, Gmail);

			Assert.That (criteria.With, Is.Null);
			Assert.That (criteria.Without, Is.SameAs (SearchQuery.NotSeen));
		}

		[TestCase ("newer_than:2d", SearchTerm.Younger)]
		[TestCase ("older_than:3d", SearchTerm.Older)]
		public void RelativeSearchUsesNegotiatedCapabilities (string text, SearchTerm term)
		{
			var query = FolderQuery.Parse (text, MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail, true);
			var within = new ImapCapabilities ([ImapCapability.Within]);
			var ordinary = new ImapCapabilities ([]);

			Assert.That (query.Criteria (false, within).Candidates.Term, Is.EqualTo (term));
			Assert.That (query.Criteria (false, within).NeedsRefinement, Is.False);
			Assert.That (query.Criteria (false, ordinary).NeedsRefinement, Is.True);
			Assert.That (query.Criteria (false, ordinary).AgeReference, Is.EqualTo (query.Plan!.ReferenceTime));
			Assert.That (query.Criteria (false).AgeReference, Is.EqualTo (query.Plan.ReferenceTime));
			Assert.That (query.Criteria (false, Gmail).Candidates.Term, Is.EqualTo (SearchTerm.GMailRaw));
		}

		[Test]
		public void FuzzyMatchingIsNeverSilentlyReplacedWithExactMatching ()
		{
			var query = FolderQuery.Parse ("NOT fuzzy:invoice", MailSortField.Date, false, FolderFilter.All, SearchSyntax.Outlook, true);
			var supported = new ImapCapabilities ([ImapCapability.FuzzySearch]);

			Assert.That (((UnarySearchQuery) query.Criteria (false, supported).Candidates).Operand.Term, Is.EqualTo (SearchTerm.Fuzzy));
			Assert.That (() => query.Criteria (false, Gmail), Throws.InvalidOperationException.With.Message.Contains ("SEARCH=FUZZY"));
			Assert.That (() => query.Criteria (false), Throws.InvalidOperationException.With.Message.Contains ("SEARCH=FUZZY"));
			Assert.That (() => FolderQuery.Parse ("fuzzy:invoice", MailSortField.Date, false, FolderFilter.All, SearchSyntax.Gmail, false),
				Throws.InstanceOf<FormatException> ().With.Message.Contains ("SEARCH=FUZZY"));
		}

		[Test]
		public void ListIdUsesPortableOrEvenOnGmail ()
		{
			var query = FolderQuery.Parse ("from:bob OR listid:team.lists.example", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var criteria = query.Criteria (false, Gmail);
			var either = (BinarySearchQuery) criteria.Candidates;
			var header = (HeaderSearchQuery) either.Right;

			Assert.That (either.Term, Is.EqualTo (SearchTerm.Or));
			Assert.That (either.Left.Term, Is.EqualTo (SearchTerm.FromContains));
			Assert.That ((header.Field, header.Value), Is.EqualTo (("List-Id", "<team.lists.example>")));
			Assert.That (criteria.NeedsRefinement, Is.False);
		}

		[Test]
		public void FuzzyIsNeverSentAsGmailRawEvenIfBothExtensionsAreEnabled ()
		{
			var query = FolderQuery.Parse ("fuzzy:invoice", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var both = new ImapCapabilities ([ImapCapability.GMailExt1, ImapCapability.FuzzySearch]);

			Assert.That (query.Criteria (false, both).Candidates.Term, Is.EqualTo (SearchTerm.Fuzzy));
		}
	}
}
