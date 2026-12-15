// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class SimilarMessageSearchTests
	{
		/// <summary>
		/// The list identifier, not the list description or changing From address, seeds a newsletter search.
		/// </summary>
		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void SharedListSeedsOnlyTheListField (SearchSyntax syntax)
		{
			var criteria = new SimilarMessageCriteria ();
			const string header = "Weekly offers <offers.example.org>";

			criteria.Add (header, "first@example.org");
			criteria.Add (header, "second@example.org");
			var (query, options) = criteria.ForDialog (syntax);

			Assert.That (query, Is.Empty);
			Assert.That (options.From, Is.Empty);
			Assert.That (options.ListId, Is.EqualTo ("offers.example.org"));
			Assert.That (FolderQuery.AddFilters (query, options, syntax), Is.EqualTo ("listid:\"offers.example.org\""));
		}

		/// <summary>
		/// A mixed selection matches any represented list or sender, without repeating identical mailboxes.
		/// </summary>
		[TestCase (SearchSyntax.Gmail)]
		[TestCase (SearchSyntax.Outlook)]
		public void MixedSelectionSuggestsEditableAlternatives (SearchSyntax syntax)
		{
			var criteria = new SimilarMessageCriteria ();
			const string sender = "Shop Offers <offers@example.org>";

			criteria.Add (null, sender);
			criteria.Add ("", sender);
			Assert.That (criteria.ForDialog (syntax).Options.From, Is.EqualTo ("offers@example.org"));
			criteria.Add ("<deals.example.org>", sender);
			var (query, options) = criteria.ForDialog (syntax);

			Assert.That (options, Is.EqualTo (new FolderSearchOptions ()));
			Assert.That (query, Is.EqualTo ("listid:\"deals.example.org\" OR from:\"offers@example.org\""));
			Assert.That (MailSearchPlan.Parse (query, syntax).IsStructured, Is.True);
		}
	}
}
