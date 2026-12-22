// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class FolderQueryTests
	{
		static readonly ImapCapabilities Gmail = new ImapCapabilities ([ImapCapability.GMailExt1]);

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

			Assert.That (gmail.Single ().Text, Is.EqualTo ("is:"));
			Assert.That (outlook.Select (match => match.Text), Is.EquivalentTo (new[] { "isread:", "isunread:", "isflagged:" }));
			foreach (var match in outlook) {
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

		/// <summary>
		/// Checks the selected branch, its siblings, and a mailbox in a different account.
		/// </summary>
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
