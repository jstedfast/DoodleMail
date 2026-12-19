// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class ContactMergeTests
	{
		static ContactChange Person (string id, string name, params string[] emails)
		{
			return new ContactChange (id, emails.Select (s => new ContactAddress (name, s)).ToArray ()) {
				DisplayName = name, EmailFields = emails.Select (s => new ContactField ("Work", s)).ToArray (), IsDeleted = false
			};
		}

		/// <summary>
		/// All email and full-name candidates are offered once; a confirmed write replaces the previous keys for that identity.
		/// </summary>
		[Test]
		public void MatchesAreScopedToTheCurrentDestinationIdentities ()
		{
			var index = new ContactDuplicateIndex ();
			var incoming = Person ("source", "Ada Lovelace", "ADA@example.test");
			var nameMatch = Person ("by-name", "A. L.") with { GivenName = "Ada", FamilyName = "Lovelace" };
			var emailMatch = Person ("by-email", "Ada L.", "other@example.test", "ada@example.test");

			index.Put (nameMatch);
			index.Put (emailMatch);
			index.Put (Person ("both", "ada lovelace", "ada@example.test"));
			index.Put (Person ("partial", "Ada"));
			index.Put (Person ("blank", ""));

			Assert.That (index.Find (incoming).Select (p => p.Id), Is.EquivalentTo (new[] { "by-name", "by-email", "both" }));
			Assert.That (ContactDuplicateIndex.MatchReason (incoming, nameMatch), Does.StartWith ("Exact name:"));
			Assert.That (ContactDuplicateIndex.MatchReason (incoming, emailMatch), Does.StartWith ("Shared email:"));
			Assert.That (index.Find (Person ("", "")), Is.Empty);

			index.Put (Person ("by-email", "Different"));
			Assert.That (index.Find (incoming).Select (p => p.Id), Is.EquivalentTo (new[] { "by-name", "both" }));
		}

		/// <summary>
		/// Merge fills gaps and unions distinct values without abandoning destination data. Replace takes even incoming blanks.
		/// </summary>
		[Test]
		public void ResolvesIndependentChoicesOnTheDestinationIdentity ()
		{
			var existing = Person ("target", "Ada", "shared@test", "old@test") with {
				Notes = "Private", Company = "Former", JobTitle = "Lead", CreatedAt = DateTimeOffset.UnixEpoch
			};
			var incoming = Person ("source", "Countess", "SHARED@test", "new@test") with {
				Company = "Current", Department = "Research", Notes = "Imported"
			};
			var merge = new ContactMerge (existing, incoming, null);

			merge.Differences.Single (d => d.Label == "Company").Choice = MergeValue.Incoming;
			var combined = merge.Resolve (false);
			Assert.That ((combined.DisplayName, combined.Company, combined.Notes, combined.JobTitle, combined.Department),
				Is.EqualTo (("Ada", "Current", "Private", "Lead", "Research")));
			Assert.That (combined.Addresses.Select (a => a.Address), Is.EqualTo (new[] { "shared@test", "old@test", "new@test" }));

			var replacement = merge.Resolve (true);
			Assert.That ((replacement.DisplayName, replacement.JobTitle, replacement.Notes), Is.EqualTo (("Countess", "", "Imported")));
			Assert.That (replacement.Addresses, Is.EqualTo (incoming.Addresses));
			Assert.That ((combined.Id, replacement.Id, replacement.CreatedAt), Is.EqualTo (("target", "target", DateTimeOffset.UnixEpoch)));
		}

		/// <summary>
		/// No incoming picture is never a deletion; a picture supplied for an empty destination is selected by default.
		/// </summary>
		[Test]
		public void OnlyWritesAPictureWhenTheChosenBytesDiffer ()
		{
			var noPicture = Person ("target", "Ada");
			var picture = noPicture with { Photo = Convert.FromBase64String (VCardKitTests.PhotoPng) };
			var merge = new ContactMerge (noPicture, picture, null);

			Assert.That (merge.Resolve (false).Photo, Is.EqualTo (picture.Photo));
			merge.Differences.Single ().Choice = MergeValue.Destination;
			Assert.That (merge.Resolve (false).Photo, Is.Null);
			Assert.That (merge.Resolve (true).Photo, Is.EqualTo (picture.Photo));
			Assert.That (new ContactMerge (picture, noPicture, null).Resolve (true).Photo, Is.Null);
			Assert.That (new ContactMerge (picture, picture, null).Differences, Is.Empty);
		}
	}
}
