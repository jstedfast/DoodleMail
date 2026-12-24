// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using MailKit.Search;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class MailSearchPlanTests
	{
		[TestCase ("compil*", "Compiler", true)]
		[TestCase ("compil*", "recompile", false)]
		[TestCase ("*tion", "Compilation", true)]
		[TestCase ("*tion", "compilations", false)]
		[TestCase ("*pil*", "recompile", true)]
		[TestCase ("*pil*", "pi-le", false)]
		[TestCase ("*pil*", "pil", true)]
		[TestCase ("compil*", "compil", true)]
		[TestCase ("*caf\u00e9", "CAF\u00c9!", true)]
		public void WordWildcardsRespectBoundaries (string pattern, string text, bool expected)
		{
			foreach (var syntax in new[] { SearchSyntax.Gmail, SearchSyntax.Outlook }) {
				var plan = MailSearchPlan.Parse (pattern, syntax);
				var highlights = new MailSearchHighlights (plan);

				Assert.That (plan.IsStructured, Is.True);
				Assert.That (plan.CanUseGmailRaw, Is.False);
				Assert.That (highlights.BodyExcerpt (text) != null, Is.EqualTo (expected));
			}
		}

		[Test]
		public void WildcardsHighlightOnlyMatchingWordsInPositiveFields ()
		{
			var plan = MailSearchPlan.Parse ("subject:(compil* OR *tion) -subject:old* body:*pil*", SearchSyntax.Gmail);
			var highlights = new MailSearchHighlights (plan);
			var subject = highlights.Find (SearchTerm.SubjectContains, "old compiler recompile action");

			Assert.That (subject.Matches, Is.EqualTo (new[] { (4, 8), (23, 6) }));
			Assert.That (highlights.Find (SearchTerm.BodyContains, "recompile").Matches, Is.EqualTo (new[] { (0, 9) }));
			Assert.Throws<FormatException> (() => MailSearchPlan.Parse ("label:family compil*", SearchSyntax.Gmail));
		}

		[TestCase ("alpha NEAR/1 beta", "BETA, and alpha", true)]
		[TestCase ("alpha NEAR/0 beta", "BETA, and alpha", false)]
		[TestCase ("alpha ADJ/1 beta", "BETA, and alpha", false)]
		[TestCase ("alpha ADJ/0 beta", "Alpha--beta!", true)]
		[TestCase ("alpha NEAR/2 beta", "alphabet beta", false)]
		[TestCase ("go NEAR/0 go", "go", false)]
		[TestCase ("go NEAR/0 go", "go go", true)]
		[TestCase ("\"go go\" ADJ/0 \"go now\"", "go go now", false)]
		[TestCase ("\"go go\" ADJ/0 \"go now\"", "go go go now", true)]
		[TestCase ("\"go go now\" ADJ/0 home", "go go go now home", true)]
		[TestCase ("alpha NEAR/1 beta", "alpha two words beta alpha", true)]
		[TestCase ("alpha NEAR/1 beta", "alpha two words beta", false)]
		[TestCase ("alpha NEAR/2147483647 beta", "alpha and beta", true)]
		public void ProximityCountsOnlyInterveningWords (string expression, string text, bool expected)
		{
			foreach (var syntax in new[] { SearchSyntax.Gmail, SearchSyntax.Outlook }) {
				var plan = MailSearchPlan.Parse ($"subject:({expression})", syntax);
				var field = (FieldSearchQuery) plan.WithAttachments!;

				Assert.That (field.IsMatch (text), Is.EqualTo (expected));
				Assert.That (plan.CanUseGmailRaw, Is.False);
			}
		}

		[TestCase ("alpha NEAR/ beta")]
		[TestCase ("alpha ADJ/-1 beta")]
		[TestCase ("alpha NEAR/2147483648 beta")]
		[TestCase ("alpha NEAR/2")]
		[TestCase ("alpha ADJ/1 OR beta")]
		[TestCase ("alpha NEAR/1 subject:beta")]
		[TestCase ("alpha NEAR/1 \"!!!\"")]
		[TestCase ("folder:(alpha ADJ/2 beta)")]
		[TestCase ("fuzzy:(alpha NEAR/1 beta)")]
		[TestCase ("label:foo alpha ADJ/1 beta")]
		public void InvalidProximityIsNotForwardedToGmail (string text)
		{
			Assert.Throws<FormatException> (() => MailSearchPlan.Parse (text, SearchSyntax.Gmail));
		}

		[Test]
		public void ProximityHighlightsOnlyParticipatingPhrases ()
		{
			var plan = MailSearchPlan.Parse ("subject:(red NEAR/1 fox) OR -subject:(old ADJ/0 news)", SearchSyntax.Gmail);
			var highlights = new MailSearchHighlights (plan);
			var subject = highlights.Find (SearchTerm.SubjectContains, "red old news fox red red fox");

			Assert.That (subject.Matches, Is.EqualTo (new[] { (13, 3), (17, 3), (21, 3), (25, 3) }));
			Assert.That (highlights.Find (SearchTerm.SubjectContains, "red NEAR/1 fox").Matches, Is.Empty);
			Assert.That (highlights.BodyExcerpt ("red fox"), Is.Null);
		}

		[TestCase ("regex:invoice")]
		[TestCase ("regex:()")]
		[TestCase ("regex:(body:\"[\")")]
		[TestCase ("regex:(subject:\"(?=invoice)\")")]
		[TestCase ("regex:(from:\"(ab)\\1\")")]
		[TestCase ("regex:(header:Subject)")]
		[TestCase ("regex:(is:unread)")]
		[TestCase ("regex:(regex:(a))")]
		[TestCase ("regex:(fuzzy:a)")]
		[TestCase ("fuzzy:(regex:(a))")]
		public void InvalidRegexSearchIsNotAPlainOrNativeGmailSearch (string text)
		{
			Assert.Throws<FormatException> (() => MailSearchPlan.Parse (text, SearchSyntax.Gmail));
		}

		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void RegexScopeMatchesNamesAndPathsWithoutExpandingMe (SearchSyntax syntax)
		{
			var plan = MailSearchPlan.Parse ("""regex:(account:"^local " folder:"^Projects/\d+$" from:^me$)""", syntax);
			var local = plan.ForAccount (null);

			Assert.That (plan.RequiresIdentities, Is.False);
			Assert.That (local.ForFolder ("123", "Projects/123", "Projects.123").WithAttachments, Is.TypeOf<RegexSearchQuery> ());
			Assert.That (local.ForFolder ("123", "Other/123", "Other.123").WithAttachments, Is.Null);
		}

		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void RegexHighlightsUseActualPositiveMatches (SearchSyntax syntax)
		{
			var plan = MailSearchPlan.Parse ("""regex:(subject:"\d+" OR body:"item\s+\d+" OR filename:"v\d+\.pdf$" OR -subject:old)""", syntax);
			var highlights = new MailSearchHighlights (plan);
			var body = new string ('x', 200) + " Item 123";
			var excerpt = highlights.BodyExcerpt (body);

			Assert.That (plan.CanUseGmailRaw, Is.False);
			Assert.That (highlights.Find (SearchTerm.SubjectContains, "old 23, 567").Matches, Is.EqualTo (new[] { (4, 2), (8, 3) }));
			Assert.That (highlights.FindAttachment ("test-v2.PDF"), Is.EqualTo (new[] { (5, 6) }));
			Assert.That (excerpt, Does.StartWith ("\u2026").And.EndWith ("Item 123"));
			Assert.That (highlights.Find (SearchTerm.BodyContains, excerpt!).Matches.Single ().Length, Is.EqualTo (8));
			Assert.That (highlights.NeedsBodyExcerpt ("item 8"), Is.False);
		}

		static string Describe (SearchQuery? query)
		{
			return query switch {
				null => "None",
				HeaderSearchQuery header => $"{header.Field}:{header.Value}",
				TextSearchQuery text => $"{text.Term}:{text.Text}",
				DateSearchQuery date => $"{date.Term}:{date.Date:yyyy-MM-dd}",
				NumericSearchQuery number => $"{number.Term}:{number.Value}",
				BinarySearchQuery binary => $"{binary.Term}({Describe (binary.Left)},{Describe (binary.Right)})",
				UnarySearchQuery unary => $"{unary.Term}({Describe (unary.Operand)})",
				_ => query.Term.ToString ()
			};
		}

		/// <summary>
		/// An empty identity set never searches for the literal substring "me" or matches a bare login.
		/// </summary>
		[TestCase ("recipient")]
		[TestCase ("participant")]
		[TestCase ("sender")]
		[TestCase ("replyto")]
		[TestCase ("to")]
		[TestCase ("cc")]
		[TestCase ("bcc")]
		public void MeExpandsLikeAnExplicitMailboxAndHonorsNegation (string field)
		{
			var plan = MailSearchPlan.Parse ($"{field}:me", SearchSyntax.Gmail);
			var negative = MailSearchPlan.Parse ($"-{field}:me", SearchSyntax.Outlook);
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "login", "imap.example", 993) { EmailAddress = "amy@example.org" };
			var resolved = plan.ForAccount (account);
			var expected = MailSearchPlan.Parse ($"{field}:amy@example.org", SearchSyntax.Gmail);

			Assert.That (resolved.RequiresScope, Is.False);
			Assert.That (Describe (resolved.WithAttachments), Is.EqualTo (Describe (expected.WithAttachments)));
			Assert.That (plan.ForIdentities (["login"]).WithAttachments, Is.Null);
			Assert.That (negative.ForIdentities ([]).WithAttachments, Is.SameAs (SearchQuery.All));
			Assert.That (Describe (negative.ForAccount (account).WithAttachments), Is.EqualTo ($"Not({Describe (expected.WithAttachments)})"));
		}

		[TestCase ("\"Team <2025>\" (discussion)\r\n\t<Team+Dev.Lists.Example>\r\n", "Team+Dev.Lists.Example")]
		[TestCase ("team.example", null)]
		[TestCase ("Offers <<team.example>", null)]
		[TestCase ("<first.example> <second.example>", null)]
		[TestCase ("<team..example>", null)]
		[TestCase ("<team@lists.example>", null)]
		[TestCase ("Other\r\nX-Injected: <team.example>", null)]
		public void ReadsBracketedIdentifierFromListHeader (string header, string? expected)
		{
			Assert.That (MailingListId.FromHeader (header), Is.EqualTo (expected));
		}

		/// <summary>
		/// Prose, reply prefixes and ordinary URL punctuation do not opt into an expression search.
		/// </summary>
		[TestCase ("  bread and  butter ")]
		[TestCase ("price * quantity")]
		[TestCase ("comp*ler")]
		[TestCase ("compil**")]
		[TestCase ("**")]
		[TestCase ("https://example.org/path/*")]
		[TestCase ("*@example.org")]
		[TestCase ("*.cs")]
		[TestCase ("Re: read https://example.test/a?b=c:d at 12:45")]
		[TestCase ("Reminder: pizzas + drinks AROUND noon")]
		[TestCase ("C++ work around 11:30")]
		[TestCase ("see https://example.test/Quarter_(report) for details")]
		[TestCase (@"C:\messages\inbox")]
		public void PreservesPlainPhrases (string text)
		{
			var plan = MailSearchPlan.Parse (text, SearchSyntax.Gmail);

			Assert.That (plan.IsStructured, Is.False);
			Assert.That (plan.WithAttachments, Is.SameAs (plan.WithoutAttachments));
			Assert.That (Describe (plan.WithAttachments), Is.EqualTo ($"Or(Or(SubjectContains:{text},FromContains:{text}),BodyContains:{text})"));
		}

		[Test]
		public void HighlightsUsePositiveFieldTermsAndMergeOverlaps ()
		{
			var plan = MailSearchPlan.Parse ("(subject:ana OR header:Subject:ban) -subject:pear from:lee to:amy", SearchSyntax.Gmail);
			var highlights = new MailSearchHighlights (plan);
			var subject = highlights.Find (SearchTerm.SubjectContains, "BANANA pear ana lee");

			Assert.That (subject.Matches, Is.EqualTo (new[] { (0, 6), (12, 3) }));
			Assert.That (highlights.Find (SearchTerm.FromContains, "Amy Lee").Matches, Is.EqualTo (new[] { (4, 3) }));
			Assert.That (highlights.Find (SearchTerm.ToContains, "Amy Lee").Matches, Is.EqualTo (new[] { (0, 3) }));
			Assert.That (highlights.Find (SearchTerm.BodyContains, "banana lee amy").Matches, Is.Empty);
		}

		[Test]
		public void AttachmentHighlightsUseOnlyMatchingPositiveFilenamePatterns ()
		{
			var plan = MailSearchPlan.Parse ("(filename:gcc-*15*missing*xz OR ext:xz) -filename:old", SearchSyntax.Outlook);
			var highlights = new MailSearchHighlights (plan);
			var name = highlights.MatchingAttachment ([null, "old.patch", "gcc-15.2.TAR.xz", "other.xz"]);

			Assert.That (name, Is.EqualTo ("gcc-15.2.TAR.xz"));
			Assert.That (highlights.FindAttachment (name!), Is.EqualTo (new[] { (13, 2) }));
			Assert.That (highlights.FindAttachment ("a.xz.bak"), Is.Null);

			var wildcard = new MailSearchHighlights (MailSearchPlan.Parse ("filename:gcc-*.tar.* ext:xz", SearchSyntax.Gmail));
			var any = new MailSearchHighlights (MailSearchPlan.Parse ("filename:*", SearchSyntax.Gmail));

			Assert.That (wildcard.FindAttachment (name!), Is.EqualTo (new[] { (0, 4), (8, 7) }));
			Assert.That (any.FindAttachment (name!), Is.Empty);
		}

		[TestCase ("-filename:notes")]
		[TestCase ("has:attachment")]
		[TestCase ("mimetype:text/plain")]
		[TestCase ("(-has:attachment filename:notes) OR subject:notes")]
		public void OtherPredicatesDoNotLabelUnrelatedAttachments (string text)
		{
			var highlights = new MailSearchHighlights (MailSearchPlan.Parse (text, SearchSyntax.Gmail));

			Assert.That (highlights.MatchingAttachment (["notes.txt"]), Is.Null);
		}

		[Test]
		public void HighlightsKeepPhrasesIntactAndMoveLatePreviewHitsIntoView ()
		{
			var plan = MailSearchPlan.Parse ("release notes", SearchSyntax.Outlook);
			var highlights = new MailSearchHighlights (plan);
			var preview = new string ('x', 90) + "\U0001F4E8" + new string (' ', 23) + "Release Notes for June";
			var (text, matches) = highlights.Find (SearchTerm.BodyContains, preview);
			var (start, length) = matches.Single ();

			Assert.That (text, Does.StartWith ("\u2026\U0001F4E8").And.EndWith ("for June"));
			Assert.That (text.Substring (start, length), Is.EqualTo ("Release Notes"));
			Assert.That (highlights.Find (SearchTerm.SubjectContains, "Release the notes").Matches, Is.Empty);
			Assert.That (highlights.Find (SearchTerm.BodyContains, "no hit here").Text, Is.EqualTo ("no hit here"));
		}

		[Test]
		public void BodyExcerptsAreNeededOnlyForPositiveTermsOutsideThePreview ()
		{
			var query = MailSearchPlan.Parse ("(body:later OR body:first) -body:excluded", SearchSyntax.Outlook);
			var highlights = new MailSearchHighlights (query);
			var headers = new MailSearchHighlights (MailSearchPlan.Parse ("subject:later -body:first", SearchSyntax.Outlook));

			Assert.That (headers.NeedsBodyExcerpt (null), Is.False);
			Assert.That (highlights.NeedsBodyExcerpt (null), Is.True);
			Assert.That (highlights.NeedsBodyExcerpt ("excluded"), Is.True);
			Assert.That (highlights.NeedsBodyExcerpt ("The FIRST item"), Is.False);
			Assert.That (highlights.BodyExcerpt ("first" + new string ('x', 300) + "later"), Does.StartWith ("first").And.EndWith ("\u2026"));
		}

		[Test]
		public void HighlightsRespectHeaderNormalizationAndSkipFuzzyOperands ()
		{
			var plan = MailSearchPlan.Parse ("subject:caf\u00e9 OR fuzzy:invoice", SearchSyntax.Outlook);
			var highlights = new MailSearchHighlights (plan);
			var (text, matches) = highlights.Find (SearchTerm.SubjectContains, "Cafe\u0301 invoice");

			Assert.That (text, Is.EqualTo ("Caf\u00e9 invoice"));
			Assert.That (matches, Is.EqualTo (new[] { (0, 4) }));
		}

		/// <summary>
		/// Editing retains the precedence and original values of nested Gmail expressions.
		/// </summary>
		[Test]
		public void EditingPreservesPrecedenceNegationScopedValuesAndEscapes ()
		{
			const string text = "from:amy -(ext:(pdf OR docx) OR subject:\"Sue said \\\"OK\\\"\") OR {to:bob cc:jo}";
			var root = MailSearchPlan.ParseExpression (text, SearchSyntax.Gmail);
			var first = root.Operands[0];
			var excluded = first.Operands[1];
			var files = excluded.Operands[0];

			Assert.That (root.MatchAny, Is.True);
			Assert.That (first.MatchAny, Is.False);
			Assert.That (first.Operands[0].Field!.Name, Is.EqualTo ("from"));
			Assert.That (excluded.Negated && excluded.MatchAny, Is.True);
			Assert.That (excluded.Operands[1].Value, Is.EqualTo ("Sue said \"OK\""));
			Assert.That (files.Text, Is.EqualTo ("ext:(pdf OR docx)"));
			Assert.That (files.MatchAny, Is.True);
			Assert.That (files.Operands.Select (item => (item.Field!.Name, item.Value)), Is.EqualTo (new[] { ("ext", "pdf"), ("ext", "docx") }));
			Assert.That (root.Operands[1].MatchAny, Is.True);
			Assert.That (root.Operands[1].Operands.Select (item => item.Field!.Name), Is.EqualTo (new[] { "to", "cc" }));
		}

		/// <summary>
		/// Editing exposes the user's date range and comparison rather than expanded MailKit predicates.
		/// </summary>
		[Test]
		public void EditingRetainsOutlookValuesBeforePlanSpecialization ()
		{
			const string text = "NOT messagesize:>5 MB isread:FALSE received:2026-01-01..2026-01-31";
			var group = MailSearchPlan.ParseExpression (text, SearchSyntax.Outlook);

			Assert.That (group.Operands[0].Negated, Is.True);
			Assert.That (group.Operands[0].Text, Is.EqualTo ("NOT messagesize:>5 MB"));
			Assert.That (group.Operands[0].Value, Is.EqualTo (">5MB"));
			Assert.That (group.Operands[1].Field!.Name, Is.EqualTo ("read"));
			Assert.That (group.Operands[1].Value, Is.EqualTo ("FALSE"));
			Assert.That (group.Operands[2].Value, Is.EqualTo ("2026-01-01..2026-01-31"));
		}

		/// <summary>
		/// The editor can display native Gmail fields without changing execution requirements.
		/// </summary>
		[Test]
		public void EditingCanReadNativeFieldsWithoutMakingThemPortable ()
		{
			const string text = "label:\"Work items\" has:drive";
			var group = MailSearchPlan.ParseExpression (text, SearchSyntax.Gmail);

			Assert.That (group.Operands.Select (item => item.Value), Is.EqualTo (new[] { "Work items", "drive" }));
			Assert.Throws<UnsupportedSearchOperatorException> (() => MailSearchPlan.Parse (text, SearchSyntax.Gmail));
			Assert.Throws<FormatException> (() => MailSearchPlan.ParseExpression (text + " fuzzy:test", SearchSyntax.Gmail));
		}

		/// <summary>
		/// An empty filter needs neither text matching nor attachment inspection.
		/// </summary>
		[Test]
		public void EmptySearchMatchesAll ()
		{
			var plan = MailSearchPlan.Parse ("", SearchSyntax.Outlook);

			Assert.That (plan.IsStructured, Is.False);
			Assert.That (plan.WithAttachments, Is.SameAs (SearchQuery.All));
			Assert.That (plan.WithoutAttachments, Is.SameAs (SearchQuery.All));
		}

		/// <summary>
		/// Every advertised example must parse in its dialect or request the advertised server capability.
		/// </summary>
		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void OperatorExamplesAgreeWithParser (SearchSyntax syntax)
		{
			var receipts = new SavedSearch ("Receipts", "subject:receipt", syntax, default, "local", FolderFilter.All, MailSortField.Date, false);

			foreach (var field in MailSearchOperator.ForSyntax (syntax)) {
				if (field.Requirement == SearchRequirement.Gmail) {
					Assert.Throws<UnsupportedSearchOperatorException> (() => MailSearchPlan.Parse (field.Example, syntax), field.Example);
					continue;
				}

				var plan = MailSearchPlan.ParseWithSavedSearches (field.Example, syntax, [receipts]);

				Assert.That (plan.IsStructured, Is.True, field.Example);
				Assert.That (plan.RequiresFuzzy, Is.EqualTo (field.Requirement == SearchRequirement.Fuzzy), field.Example);

				foreach (var alias in field.Aliases) {
					var text = alias.ToUpperInvariant () + field.Example[field.Name.Length..];

					if (MailSearchOperator.Find (alias, syntax) == null) {
						Assert.Throws<FormatException> (() => MailSearchPlan.Parse (text, syntax), text);
						continue;
					}

					var alternate = MailSearchPlan.Parse (text, syntax);

					Assert.That (Describe (alternate.WithAttachments), Is.EqualTo (Describe (plan.WithAttachments)), text);
					Assert.That (Describe (alternate.WithoutAttachments), Is.EqualTo (Describe (plan.WithoutAttachments)), text);
					Assert.That (alternate.CanUseGmailRaw, Is.EqualTo (plan.CanUseGmailRaw), text);
				}
			}
		}

		/// <summary>
		/// References are whole operands in their own dialect, including the saved membership filter.
		/// </summary>
		[Test]
		public void NamedSearchesPreservePrecedenceAndAttachmentBranches ()
		{
			var saved = new SavedSearch ("Work mail", "body:invoice OR hasattachment:yes", SearchSyntax.Outlook, default, "other",
				FolderFilter.Flagged, MailSortField.Subject, true);
			var recent = saved with { Name = "Recent", Text = "query:\"work MAIL\" newer_than:7d", Syntax = SearchSyntax.Gmail, Filter = FolderFilter.All };
			var plan = MailSearchPlan.ParseWithSavedSearches ("-query:Recent OR from:amy", SearchSyntax.Gmail, [saved, recent]);

			Assert.That (Describe (plan.WithAttachments), Is.EqualTo ("Or(Not(And(Flagged,Younger:604800)),FromContains:amy)"));
			Assert.That (Describe (plan.WithoutAttachments), Is.EqualTo ("Or(Not(And(And(BodyContains:invoice,Flagged),Younger:604800)),FromContains:amy)"));
			Assert.That (plan.CanUseGmailRaw, Is.False);
			Assert.That (plan.RequiresWithin, Is.True);
		}

		/// <summary>
		/// A missing or recursive reference must not turn into a match-all or be passed to Gmail.
		/// </summary>
		[Test]
		public void NamedSearchesRejectMissingCircularAndExcessiveExpansion ()
		{
			var a = new SavedSearch ("A", "query:B", SearchSyntax.Gmail, default, "local", FolderFilter.All, MailSortField.Date, false);
			var b = a with { Name = "B", Text = "query:a" };

			Assert.That (Assert.Throws<FormatException> (() => MailSearchPlan.ParseWithSavedSearches ("-query:A", SearchSyntax.Gmail, [a]))!.Message,
				Does.Contain ("\"B\""));
			Assert.That (Assert.Throws<FormatException> (() => MailSearchPlan.ParseWithSavedSearches ("query:A", SearchSyntax.Gmail, [a, b]))!.Message,
				Does.Contain ("Circular"));

			var wide = a with { Text = string.Concat (Enumerable.Repeat ("subject:test ", 64)) };

			Assert.Throws<FormatException> (() => MailSearchPlan.ParseWithSavedSearches ("query:A OR query:A", SearchSyntax.Outlook, [wide]));
			Assert.That (MailSearchPlan.Parse ("subject:\"query:A\"", SearchSyntax.Gmail).WithAttachments, Is.TypeOf<TextSearchQuery> ());
		}

		/// <summary>
		/// Advertised values must parse locally or explicitly require native Gmail search.
		/// </summary>
		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void SuggestedValuesAgreeWithParser (SearchSyntax syntax)
		{
			foreach (var field in MailSearchOperator.ForSyntax (syntax)) {
				foreach (var (value, _) in field.PortableSuggestions) {
					var text = field.Name + ":" + value;

					Assert.That (MailSearchPlan.Parse (text, syntax).IsStructured, Is.True, text);
				}

				foreach (var (value, _) in field.GmailOnlyValues) {
					var text = field.Name + ":" + value;

					Assert.Throws<UnsupportedSearchOperatorException> (() => MailSearchPlan.Parse (text, syntax), text);
				}
			}
		}

		/// <summary>
		/// Field suggestions must not cross dialects, even when an alias is followed by whitespace.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "hasattachments")]
		[TestCase (SearchSyntax.Outlook, "newer")]
		[TestCase (SearchSyntax.Outlook, "label")]
		public void ExcludesFieldsFromOtherDialect (SearchSyntax syntax, string name)
		{
			var field = MailSearchOperator.Find (name);

			Assert.That (field, Is.Not.Null);
			Assert.That (MailSearchOperator.ForSyntax (syntax), Does.Not.Contain (field));
			Assert.Throws<FormatException> (() => MailSearchPlan.Parse (name + ": value", syntax));
		}

		/// <summary>
		/// Structured criteria preserve field values, precedence, aliases and dialect-specific grouping.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "subject:\"Sue said \\\"OK\\\"\" OR to:one AND (cc:two bcc:three)",
			"Or(SubjectContains:Sue said \"OK\",And(ToContains:one,And(CcContains:two,BccContains:three)))")]
		[TestCase (SearchSyntax.Gmail, "-recipient:amy", "Not(Or(Or(ToContains:amy,CcContains:amy),BccContains:amy))")]
		[TestCase (SearchSyntax.Outlook, "participant:amy", "Or(FromContains:amy,Or(Or(ToContains:amy,CcContains:amy),BccContains:amy))")]
		[TestCase (SearchSyntax.Gmail, "sender:relay replyto:(\"Amy Lee\" OR team)", "And(Sender:relay,Or(Reply-To:Amy Lee,Reply-To:team))")]
		[TestCase (SearchSyntax.Gmail, "header:X-Mailer:Thunderbird", "X-Mailer:Thunderbird")]
		[TestCase (SearchSyntax.Outlook, "NOT header:Received:\"from mail.example.org\"", "Not(Received:from mail.example.org)")]
		[TestCase (SearchSyntax.Gmail, "header:\"X-Note:OR subject:test\"", "X-Note:OR subject:test")]
		[TestCase (SearchSyntax.Outlook, "header:List-Help:https://example.org/help", "List-Help:https://example.org/help")]
		[TestCase (SearchSyntax.Gmail, "listid:staff.example.org OR from:Pat", "Or(List-Id:<staff.example.org>,FromContains:Pat)")]
		[TestCase (SearchSyntax.Gmail, "listid://bad.example", "List-Id:<//bad.example>")]
		[TestCase (SearchSyntax.Outlook, "NOT listid:\"<Staff.Example.Org>\"", "Not(List-Id:<Staff.Example.Org>)")]
		[TestCase (SearchSyntax.Gmail, "messageid:abc+123@example.org", "Message-Id:<abc+123@example.org>")]
		[TestCase (SearchSyntax.Gmail, "RFC822MSGID:<abc@example.org>", "Message-Id:<abc@example.org>")]
		[TestCase (SearchSyntax.Outlook, "NOT references:\"<Abc@example.org>\"", "Not(Or(References:<Abc@example.org>,In-Reply-To:<Abc@example.org>))")]
		[TestCase (SearchSyntax.Gmail, "references://abc@example.org", "Or(References:<//abc@example.org>,In-Reply-To:<//abc@example.org>)")]
		[TestCase (SearchSyntax.Gmail, "-{from:ann from:bob} IS:UNREAD", "And(Not(Or(FromContains:ann,FromContains:bob)),NotSeen)")]
		[TestCase (SearchSyntax.Gmail, "is:starred is:read", "And(Flagged,Seen)")]
		[TestCase (SearchSyntax.Gmail, "is:answered OR is:unanswered", "Or(Answered,NotAnswered)")]
		[TestCase (SearchSyntax.Gmail, "is:draft OR is:forwarded", "Or(Draft,Keyword:$Forwarded)")]
		[TestCase (SearchSyntax.Outlook, "isanswered:TRUE answered:no", "And(Answered,NotAnswered)")]
		[TestCase (SearchSyntax.Outlook, "isdraft:false forwarded:no", "And(NotDraft,NotKeyword:$Forwarded)")]
		[TestCase (SearchSyntax.Gmail, "from:me@example.com", "FromContains:me@example.com")]
		[TestCase (SearchSyntax.Gmail, "subject:(release notes OR \"known issues\")", "Or(And(SubjectContains:release,SubjectContains:notes),SubjectContains:known issues)")]
		[TestCase (SearchSyntax.Gmail, "from:amy -body:(regression OR \"known issues\")", "And(FromContains:amy,Not(Or(BodyContains:regression,BodyContains:known issues)))")]
		[TestCase (SearchSyntax.Gmail, "after:2024/2/29 before:03/01/2024", "And(DeliveredAfter:2024-02-29,DeliveredBefore:2024-03-01)")]
		[TestCase (SearchSyntax.Gmail, "newer:2024-02 older:2025", "And(DeliveredAfter:2024-02-01,DeliveredBefore:2025-01-01)")]
		[TestCase (SearchSyntax.Gmail, "larger:5M smaller:8000000", "And(LargerThan:5242880,SmallerThan:8000000)")]
		[TestCase (SearchSyntax.Gmail, "newer_than:1d older_than:24855D", "And(Younger:86400,Older:2147472000)")]
		[TestCase (SearchSyntax.Outlook, "fuzzy:\"winter sale\"", "Fuzzy(Or(Or(SubjectContains:winter sale,FromContains:winter sale),BodyContains:winter sale))")]
		[TestCase (SearchSyntax.Gmail, "fuzzy:(from:alice OR subject:memo)", "Fuzzy(Or(FromContains:alice,SubjectContains:memo))")]
		[TestCase (SearchSyntax.Outlook, "fuzzy:(content:(patch OR diff))", "Fuzzy(Or(BodyContains:patch,BodyContains:diff))")]
		[TestCase (SearchSyntax.Outlook, "NOT body:\"folder\\\\file\" OR content:invoice", "Or(Not(BodyContains:folder\\file),BodyContains:invoice)")]
		[TestCase (SearchSyntax.Outlook, "read:no OR isunread:false AND isflagged:yes", "Or(NotSeen,And(Seen,Flagged))")]
		[TestCase (SearchSyntax.Outlook, "flagged:no", "NotFlagged")]
		[TestCase (SearchSyntax.Outlook, "hasflag:true", "Flagged")]
		[TestCase (SearchSyntax.Outlook, "sent:2/29/2024 received:2024-03-01", "And(SentOn:2024-02-29,DeliveredOn:2024-03-01)")]
		[TestCase (SearchSyntax.Outlook, "sent:2024-02-28..2024-02-29", "And(SentSince:2024-02-28,SentBefore:2024-03-01)")]
		[TestCase (SearchSyntax.Outlook, "received:12/30/2025..12/31/2025", "And(DeliveredAfter:2025-12-30,DeliveredBefore:2026-01-01)")]
		[TestCase (SearchSyntax.Outlook, "sent:2024-02-29..9999-12-31", "SentSince:2024-02-29")]
		[TestCase (SearchSyntax.Outlook, "received:2024-02", "And(DeliveredAfter:2024-02-01,DeliveredBefore:2024-03-01)")]
		[TestCase (SearchSyntax.Outlook, "sent:2025", "And(SentSince:2025-01-01,SentBefore:2026-01-01)")]
		[TestCase (SearchSyntax.Outlook, "received:2025..2026", "And(DeliveredAfter:2025-01-01,DeliveredBefore:2027-01-01)")]
		[TestCase (SearchSyntax.Outlook, "sent:2023-11..2024-02", "And(SentSince:2023-11-01,SentBefore:2024-03-01)")]
		[TestCase (SearchSyntax.Outlook, "received:2025-01-01..", "DeliveredAfter:2025-01-01")]
		[TestCase (SearchSyntax.Outlook, "received:..2020-01-01", "DeliveredBefore:2020-01-02")]
		[TestCase (SearchSyntax.Outlook, "sent:..2024-02", "SentBefore:2024-03-01")]
		[TestCase (SearchSyntax.Outlook, "sent:2024..", "SentSince:2024-01-01")]
		[TestCase (SearchSyntax.Outlook, "sent:9999-12", "SentSince:9999-12-01")]
		[TestCase (SearchSyntax.Outlook, "sent:..9999", "SentSince:0001-01-01")]
		[TestCase (SearchSyntax.Outlook, "messagesize:>5MB OR messagesize:<5KB", "Or(LargerThan:5242880,SmallerThan:5120)")]
		[TestCase (SearchSyntax.Outlook, "messagesize:>5 MB OR messagesize:<5 kb", "Or(LargerThan:5242880,SmallerThan:5120)")]
		[TestCase (SearchSyntax.Outlook, "messagesize:>5 subject:MB", "And(LargerThan:5,SubjectContains:MB)")]
		[TestCase (SearchSyntax.Outlook, "(body:https://example.test/Quarter_(report)) AND flag:no", "And(BodyContains:https://example.test/Quarter_(report),NotFlagged)")]
		public void TranslatesExpression (SearchSyntax syntax, string text, string expected)
		{
			var plan = MailSearchPlan.Parse (text, syntax);

			Assert.That (plan.IsStructured, Is.True);
			Assert.That (plan.WithAttachments, Is.SameAs (plan.WithoutAttachments));
			Assert.That (Describe (plan.WithAttachments), Is.EqualTo (expected));
		}

		/// <summary>
		/// Named days in saved searches share the outer search's local calendar, even across dialects.
		/// </summary>
		[Test]
		public void RelativeDaysUseTheSearchClock ()
		{
			var saved = new SavedSearch ("Today", "received:TODAY", SearchSyntax.Outlook, default, "local", FolderFilter.All, MailSortField.Date, false);
			var plan = MailSearchPlan.ParseWithSavedSearches ("query:Today after:yesterday before:today", SearchSyntax.Gmail, [saved]);
			var today = plan.ReferenceTime.LocalDateTime.Date;

			Assert.That (Describe (plan.ForGmail ().WithAttachments),
				Is.EqualTo ($"And(And(DeliveredOn:{today:yyyy-MM-dd},DeliveredAfter:{today.AddDays (-1):yyyy-MM-dd}),DeliveredBefore:{today:yyyy-MM-dd})"));
		}

		/// <summary>
		/// Last week ends at the local calendar boundary, not at the current time.
		/// </summary>
		[Test]
		public void CalendarWeekUsesTheConfiguredFirstDay ()
		{
			var plan = MailSearchPlan.Parse ("received:\"last week\"", SearchSyntax.Outlook);
			var range = (BinarySearchQuery) plan.WithAttachments!;
			var start = ((DateSearchQuery) range.Left).Date;
			var end = ((DateSearchQuery) range.Right).Date;
			var today = plan.ReferenceTime.LocalDateTime.Date;

			Assert.That (start.DayOfWeek, Is.EqualTo (CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek));
			Assert.That (end, Is.EqualTo (start.AddDays (7)));
			Assert.That (today, Is.InRange (end, end.AddDays (6)));
			Assert.That (plan.RequiresWithin, Is.False);
		}

		/// <summary>
		/// Gmail uses the start of each period, while an Outlook range includes the complete end period.
		/// </summary>
		[Test]
		public void NamedPeriodsAreCalendarBoundaries ()
		{
			var gmail = MailSearchPlan.Parse ("after:\"last month\" before:\"this month\"", SearchSyntax.Gmail);
			var month = gmail.ReferenceTime.LocalDateTime.Date;
			var first = month.AddDays (1 - month.Day);
			var outlook = MailSearchPlan.Parse ("sent:\"last year..this year\"", SearchSyntax.Outlook);
			int year = outlook.ReferenceTime.LocalDateTime.Year;

			Assert.That (Describe (gmail.ForGmail ().WithAttachments), Is.EqualTo ($"And(DeliveredAfter:{first.AddMonths (-1):yyyy-MM-dd},DeliveredBefore:{first:yyyy-MM-dd})"));
			Assert.That (Describe (outlook.WithAttachments), Is.EqualTo ($"And(SentSince:{year - 1}-01-01,SentBefore:{year + 1}-01-01)"));
		}

		/// <summary>
		/// Attachment presence is substituted throughout the expression before returning either predicate.
		/// </summary>
		[TestCase (SearchSyntax.Outlook, "hasattachment:no AND flagged:yes", "None", "Flagged")]
		[TestCase (SearchSyntax.Outlook, "hasattachments:YES OR body:x", "All", "BodyContains:x")]
		[TestCase (SearchSyntax.Gmail, "-(has:attachment OR subject:x)", "None", "Not(SubjectContains:x)")]
		[TestCase (SearchSyntax.Gmail, "(has:attachment from:a) OR (-has:attachment from:b)", "FromContains:a", "FromContains:b")]
		[TestCase (SearchSyntax.Gmail, "has:attachment -has:attachment", "None", "None")]
		[TestCase (SearchSyntax.Gmail, "has:attachment OR -has:attachment", "All", "All")]
		[TestCase (SearchSyntax.Gmail, "(has:attachment subject:x) OR (-has:attachment subject:x)", "SubjectContains:x", "SubjectContains:x")]
		public void SpecializesBothBranches (SearchSyntax syntax, string text, string with, string without)
		{
			var plan = MailSearchPlan.Parse (text, syntax);

			Assert.That (Describe (plan.WithAttachments), Is.EqualTo (with));
			Assert.That (Describe (plan.WithoutAttachments), Is.EqualTo (without));
			if (with == without)
				Assert.That (plan.WithAttachments, Is.SameAs (plan.WithoutAttachments));
		}

		/// <summary>
		/// Structurally valid server-only predicates are distinguished from malformed expressions.
		/// </summary>
		[TestCase ("label:family")]
		[TestCase ("in:inbox has:attachment")]
		[TestCase ("newer_than:2m")]
		[TestCase ("older_than:1y")]
		[TestCase ("older_than:24856d")]
		[TestCase ("label:family filename:\"family photo.jpg\"")]
		[TestCase ("deliveredto:me")]
		[TestCase ("label:family from:me")]
		[TestCase ("has:drive OR is:important")]
		[TestCase ("+unicorn")]
		[TestCase ("from:ann (+unicorn OR party AROUND 3 tonight)")]
		public void ReportsUntranslatedGmailOperators (string text)
		{
			Assert.Throws<UnsupportedSearchOperatorException> (() => MailSearchPlan.Parse (text, SearchSyntax.Gmail));
		}

		/// <summary>
		/// Both dialects match a single decoded filename or MIME type, not a concatenation of parts.
		/// </summary>
		[TestCase ("filename:\"family photo\"", "My Family Photo.jpg", true)]
		[TestCase ("filename:gcc-*.tar.*", "gcc-15.2.TAR.xz", true)]
		[TestCase ("filename:gcc-*.tar.*", "old-gcc-15.2.tar.xz", false)]
		[TestCase ("filename:*.patch", "gcc.patch.txt", false)]
		[TestCase ("filename:abc*bc", "abc", false)]
		[TestCase ("ext:.PDF", "report.final.pdf", true)]
		[TestCase ("ext:pdf", "report.pdf.exe", false)]
		[TestCase ("ext:pdf", "pdf", false)]
		[TestCase ("mimetype:image/*", "IMAGE/png", true)]
		[TestCase ("mimetype:image/*", "imagex/png", false)]
		[TestCase ("mimetype:application/pdf", "application/pdfx", false)]
		public void MatchesMimeMetadata (string text, string candidate, bool expected)
		{
			foreach (var syntax in new[] { SearchSyntax.Gmail, SearchSyntax.Outlook }) {
				var plan = MailSearchPlan.Parse (text, syntax);

				Assert.That (plan.CanUseGmailRaw, Is.False);
				Assert.That (plan.WithAttachments, Is.SameAs (plan.WithoutAttachments));
				Assert.That (plan.WithAttachments, Is.TypeOf<MimeSearchQuery> ());
				Assert.That (((MimeSearchQuery) plan.WithAttachments!).Matches (candidate), Is.EqualTo (expected));
			}
		}

		/// <summary>
		/// The original text can go to Gmail only when it is structured, native Gmail syntax.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "subject:(release notes) -has:attachment", true)]
		[TestCase (SearchSyntax.Gmail, "from:ann OR (subject:x listid:staff.example)", false)]
		[TestCase (SearchSyntax.Gmail, "recipient:amy", false)]
		[TestCase (SearchSyntax.Gmail, "messageid:abc@example.org", false)]
		[TestCase (SearchSyntax.Gmail, "references:abc@example.org", false)]
		[TestCase (SearchSyntax.Gmail, "participant:amy", false)]
		[TestCase (SearchSyntax.Gmail, "replyto:support", false)]
		[TestCase (SearchSyntax.Gmail, "sender:relay", false)]
		[TestCase (SearchSyntax.Gmail, "larger:5M", true)]
		[TestCase (SearchSyntax.Gmail, "newer_than:2d", true)]
		[TestCase (SearchSyntax.Gmail, "fuzzy:penguin", false)]
		[TestCase (SearchSyntax.Gmail, "release notes", false)]
		[TestCase (SearchSyntax.Gmail, "NOT subject:x", false)]
		[TestCase (SearchSyntax.Gmail, "subject: report", false)]
		[TestCase (SearchSyntax.Gmail, "subject:\"Sue said \\\"OK\\\"\"", false)]
		[TestCase (SearchSyntax.Gmail, "is:unstarred", false)]
		[TestCase (SearchSyntax.Gmail, "is:answered", false)]
		[TestCase (SearchSyntax.Gmail, "is:unanswered", false)]
		[TestCase (SearchSyntax.Gmail, "is:draft", false)]
		[TestCase (SearchSyntax.Gmail, "is:forwarded", false)]
		[TestCase (SearchSyntax.Gmail, "is:signed", false)]
		[TestCase (SearchSyntax.Gmail, "is:encrypted", false)]
		[TestCase (SearchSyntax.Gmail, "after:2026-01-01", false)]
		[TestCase (SearchSyntax.Gmail, "after:today", false)]
		[TestCase (SearchSyntax.Gmail, "before:2026", false)]
		[TestCase (SearchSyntax.Gmail, "after:2026/01/01", true)]
		[TestCase (SearchSyntax.Gmail, "smaller:5MB", false)]
		[TestCase (SearchSyntax.Outlook, "subject:x", false)]
		public void PermitsOnlyNativeGmailSyntaxForRawSearch (SearchSyntax syntax, string text, bool raw)
		{
			Assert.That (MailSearchPlan.Parse (text, syntax).CanUseGmailRaw, Is.EqualTo (raw));
		}

		/// <summary>
		/// Capability requirements reflect surviving branch predicates, not tokens in the original text.
		/// </summary>
		[TestCase ("-has:attachment -(subject:x OR fuzzy:budget)", true, false)]
		[TestCase ("has:attachment (newer_than:2d OR fuzzy:invoice)", true, true)]
		[TestCase ("has:attachment OR (-has:attachment older_than:1d)", false, true)]
		[TestCase ("(has:attachment -has:attachment fuzzy:x older_than:1d) OR subject:archive", false, false)]
		public void RequiresExtensionsOnlyForExecutablePredicates (string text, bool fuzzy, bool within)
		{
			var plan = MailSearchPlan.Parse (text, SearchSyntax.Gmail);

			Assert.That (plan.RequiresFuzzy, Is.EqualTo (fuzzy));
			Assert.That (plan.RequiresWithin, Is.EqualTo (within));
		}

		/// <summary>
		/// Unknown fields, malformed numeric bounds and invalid calendar dates never go to Gmail.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "labal:friends", "labal")]
		[TestCase (SearchSyntax.Gmail, "header:X-Mailer", "header")]
		[TestCase (SearchSyntax.Outlook, "header:X-Mailer:", "header")]
		[TestCase (SearchSyntax.Gmail, "header::text", "header")]
		[TestCase (SearchSyntax.Outlook, "header:\"Invalid Name:text\"", "header")]
		[TestCase (SearchSyntax.Gmail, "header:\"X-Note:first\nsecond\"", "header")]
		[TestCase (SearchSyntax.Gmail, "messageid:123", "messageid")]
		[TestCase (SearchSyntax.Gmail, "rfc822msgid:123", "rfc822msgid")]
		[TestCase (SearchSyntax.Outlook, "messageid:<abc@example.org", "messageid")]
		[TestCase (SearchSyntax.Outlook, "references:abc@example.org>", "references")]
		[TestCase (SearchSyntax.Gmail, "references:\"<a@example.org> <b@example.org>\"", "references")]
		[TestCase (SearchSyntax.Gmail, "references:abc@", "references")]
		[TestCase (SearchSyntax.Outlook, "messageid:@example.org", "messageid")]
		[TestCase (SearchSyntax.Gmail, "listid:news@lists.example", "listid")]
		[TestCase (SearchSyntax.Outlook, "listid:\"Staff <staff.example>\"", "listid")]
		[TestCase (SearchSyntax.Gmail, "is:imprtant", "is")]
		[TestCase (SearchSyntax.Gmail, "has:attachmnt", "has")]
		[TestCase (SearchSyntax.Outlook, "filename:\" \"", "filename")]
		[TestCase (SearchSyntax.Gmail, "ext:tar.gz", "ext")]
		[TestCase (SearchSyntax.Outlook, "ext:*.txt", "ext")]
		[TestCase (SearchSyntax.Gmail, "mimetype:pdf", "mimetype")]
		[TestCase (SearchSyntax.Outlook, "mimetype:*/pdf", "mimetype")]
		[TestCase (SearchSyntax.Gmail, "mimetype:image/p*", "mimetype")]
		[TestCase (SearchSyntax.Outlook, "mimetype:\"text/plain;charset=utf-8\"", "mimetype")]
		[TestCase (SearchSyntax.Gmail, "newer_than:yesterday", "newer_than")]
		[TestCase (SearchSyntax.Gmail, "newer_than:0d", "newer_than")]
		[TestCase (SearchSyntax.Gmail, "older_than:-1d", "older_than")]
		[TestCase (SearchSyntax.Gmail, "after:2025/02/29", "after")]
		[TestCase (SearchSyntax.Gmail, "newer:2025/02/29", "newer")]
		[TestCase (SearchSyntax.Gmail, "size:large", "size")]
		[TestCase (SearchSyntax.Gmail, "in:inbxo", "in")]
		[TestCase (SearchSyntax.Gmail, "category:unknown", "category")]
		[TestCase (SearchSyntax.Gmail, "larger:9000000000000G", "larger")]
		[TestCase (SearchSyntax.Gmail, "smaller:2KK", "smaller")]
		[TestCase (SearchSyntax.Outlook, "sent:2024-02-29..2024-02-01", "sent")]
		[TestCase (SearchSyntax.Outlook, "received:..", "received")]
		[TestCase (SearchSyntax.Outlook, "received:2026..2024-12", "received")]
		[TestCase (SearchSyntax.Outlook, "sent:2024..2025..2026", "sent")]
		[TestCase (SearchSyntax.Outlook, "sent:0000", "sent")]
		[TestCase (SearchSyntax.Outlook, "received:2026-13", "received")]
		[TestCase (SearchSyntax.Gmail, "before:2026..", "before")]
		[TestCase (SearchSyntax.Gmail, "after:\"past week\"", "after")]
		[TestCase (SearchSyntax.Outlook, "messagesize:5GB", "messagesize")]
		[TestCase (SearchSyntax.Outlook, "messagesize:<-2KB", "messagesize")]
		public void NamesInvalidOperator (SearchSyntax syntax, string text, string key)
		{
			var error = Assert.Throws<FormatException> (() => MailSearchPlan.Parse (text, syntax));

			Assert.That (error!.Message, Does.Contain (key + ":"));
		}

		/// <summary>
		/// Invalid syntax and dialect mismatches cannot fall back to a server or a literal phrase.
		/// </summary>
		[TestCase (SearchSyntax.Gmail, "content: example")]
		[TestCase (SearchSyntax.Gmail, "label:team body:example")]
		[TestCase (SearchSyntax.Outlook, "has:attachment")]
		[TestCase (SearchSyntax.Outlook, "rfc822msgid:abc@example.org")]
		[TestCase (SearchSyntax.Outlook, "isread:maybe")]
		[TestCase (SearchSyntax.Outlook, "answered:maybe")]
		[TestCase (SearchSyntax.Outlook, "signed:unknown")]
		[TestCase (SearchSyntax.Gmail, "label:team is:encrypted")]
		[TestCase (SearchSyntax.Gmail, "label: OR subject:test")]
		[TestCase (SearchSyntax.Gmail, "label:test OR")]
		[TestCase (SearchSyntax.Gmail, "(label:test")]
		[TestCase (SearchSyntax.Gmail, "label:test OR is:flagged")]
		[TestCase (SearchSyntax.Gmail, "listid:team.example OR label:team")]
		[TestCase (SearchSyntax.Gmail, "label:team OR listid:team.example")]
		[TestCase (SearchSyntax.Gmail, "label:team participant:amy")]
		[TestCase (SearchSyntax.Gmail, "label:team header:X-Mailer:Thunderbird")]
		[TestCase (SearchSyntax.Gmail, "fuzzy:x label:family")]
		[TestCase (SearchSyntax.Gmail, "older_than:3m fuzzy:(from:bob)")]
		[TestCase (SearchSyntax.Gmail, "fuzzy:(label:finance OR subject:report)")]
		[TestCase (SearchSyntax.Gmail, "fuzzy:(subject:finance OR has:attachment)")]
		[TestCase (SearchSyntax.Gmail, "fuzzy:(filename:report)")]
		[TestCase (SearchSyntax.Gmail, "label:family ext:jpg")]
		[TestCase (SearchSyntax.Gmail, "filename:*.jpg label:family")]
		[TestCase (SearchSyntax.Gmail, "fuzzy:(newer_than:1d)")]
		[TestCase (SearchSyntax.Gmail, "fuzzy:(-from:me)")]
		[TestCase (SearchSyntax.Gmail, "fuzzy:")]
		[TestCase (SearchSyntax.Gmail, "label:test subject: \"group photos\"")]
		[TestCase (SearchSyntax.Gmail, "from:\"abc")]
		[TestCase (SearchSyntax.Gmail, "to:\"\"")]
		[TestCase (SearchSyntax.Gmail, "subject:\"x\"unexpected")]
		[TestCase (SearchSyntax.Gmail, "from: AND to:x")]
		[TestCase (SearchSyntax.Gmail, "subject:a OR OR from:b")]
		[TestCase (SearchSyntax.Gmail, "budget AROUND 5")]
		[TestCase (SearchSyntax.Gmail, "+unicorn OR")]
		[TestCase (SearchSyntax.Outlook, "from:x)")]
		public void RejectsMalformedOrMixedDialectExpressions (SearchSyntax syntax, string text)
		{
			Assert.Throws<FormatException> (() => MailSearchPlan.Parse (text, syntax));
		}

		/// <summary>
		/// Deep, long and excessively wide searches fail before returning an unbounded predicate.
		/// </summary>
		[Test]
		public void BoundsParserAndPredicateDepth ()
		{
			Assert.Throws<FormatException> (() => MailSearchPlan.Parse (new string ('(', 1000) + "x" + new string (')', 1000), SearchSyntax.Gmail));
			Assert.Throws<FormatException> (() => MailSearchPlan.Parse (new string ('-', 50) + "x", SearchSyntax.Gmail));
			Assert.Throws<FormatException> (() => MailSearchPlan.Parse (string.Concat (Enumerable.Repeat ("from:x ", 300)), SearchSyntax.Gmail));
			Assert.Throws<FormatException> (() => MailSearchPlan.Parse (new string ('a', 20000), SearchSyntax.Gmail));
		}
	}
}
