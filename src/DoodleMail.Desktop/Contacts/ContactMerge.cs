// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Indexes a single destination's saved email addresses and names, including confirmed writes earlier in a copy.
	/// </summary>
	/// <remarks>
	/// Contact IDs are case-sensitive and belong to one address book. Lookup ignores case and uses
	/// the display name only when both parts of the structured name are empty.
	/// </remarks>
	internal sealed class ContactDuplicateIndex
	{
		readonly Dictionary<string, ContactChange> contacts = new Dictionary<string, ContactChange> (StringComparer.Ordinal);
		readonly Dictionary<string, HashSet<string>> keys = new Dictionary<string, HashSet<string>> (StringComparer.OrdinalIgnoreCase);

		static IEnumerable<string> Keys (ContactChange contact)
		{
			foreach (var address in contact.Addresses) {
				if (!string.IsNullOrWhiteSpace (address.Address))
					yield return "email:" + address.Address.Trim ();
			}

			var full = (contact.GivenName.Trim () + " " + contact.FamilyName.Trim ()).Trim ();

			if (full.Length == 0)
				full = contact.DisplayName.Trim ();

			if (full.Length > 0)
				yield return "name:" + full;
		}

		/// <summary>
		/// Replaces the lookup keys for one confirmed destination identity; photos are not retained.
		/// </summary>
		/// <param name="contact">The saved contact with its destination ID and current names and addresses.</param>
		internal void Put (ContactChange contact)
		{
			if (contacts.TryGetValue (contact.Id, out var old)) {
				foreach (var key in Keys (old).Distinct (StringComparer.OrdinalIgnoreCase)) {
					var ids = keys[key];

					ids.Remove (contact.Id);

					if (ids.Count == 0)
						keys.Remove (key);
				}
			}

			contacts[contact.Id] = contact with { Photo = null };

			foreach (var key in Keys (contact)) {
				if (!keys.TryGetValue (key, out var ids))
					keys[key] = ids = new HashSet<string> (StringComparer.Ordinal);

				ids.Add (contact.Id);
			}
		}

		/// <summary>
		/// Returns each possible match once. A name match is a reason for review, never an identity.
		/// </summary>
		/// <param name="incoming">The contact being copied into this address book.</param>
		/// <returns>Matching destination contacts in ordinal ID order, or an empty array if none match.</returns>
		internal ContactChange[] Find (ContactChange incoming)
		{
			var ids = new HashSet<string> (StringComparer.Ordinal);

			foreach (var key in Keys (incoming)) {
				if (keys.TryGetValue (key, out var matches))
					ids.UnionWith (matches);
			}

			return ids.Order (StringComparer.Ordinal).Select (id => contacts[id]).ToArray ();
		}

		/// <summary>
		/// Identifies the shared email or exact name to show during review, or null if the latest contact no longer matches.
		/// </summary>
		/// <param name="incoming">The contact being copied.</param>
		/// <param name="existing">The destination contact to compare with the incoming values.</param>
		/// <returns>A description of the first shared email, otherwise the shared name, or <see langword="null"/> if neither matches.</returns>
		internal static string? MatchReason (ContactChange incoming, ContactChange existing)
		{
			var key = Keys (incoming).Intersect (Keys (existing), StringComparer.OrdinalIgnoreCase).FirstOrDefault ();

			return key == null ? null : key.StartsWith ("email:", StringComparison.Ordinal) ? "Shared email: " + key[6..] : "Exact name: " + key[5..];
		}
	}

	/// <summary>
	/// The destination, incoming, or combined value chosen for one field.
	/// </summary>
	/// <remarks>
	/// Only multi-valued fields with a distinct combined result offer all three choices.
	/// </remarks>
	internal enum MergeValue {
		/// <summary>
		/// Keep the field already saved in the destination address book.
		/// </summary>
		Destination,

		/// <summary>
		/// Use the copied field in place of the saved field, even if the copied field is empty.
		/// </summary>
		Incoming,

		/// <summary>
		/// Keep the saved list and append incoming entries not already present.
		/// </summary>
		Both
	}

	/// <summary>
	/// A difference shown during review, with the operation that applies the chosen value.
	/// </summary>
	/// <remarks>
	/// The comparison text is for display only. The operation retains the original values so
	/// resolving a choice does not require parsing labels, multiline text or picture descriptions.
	/// </remarks>
	/// <param name="Label">The field name shown beside the comparison.</param>
	/// <param name="Existing">The saved value formatted for display.</param>
	/// <param name="Incoming">The copied value formatted for display.</param>
	/// <param name="CanCombine">Whether the reviewer can keep distinct entries from both lists.</param>
	/// <param name="Apply">A function that applies a choice to the partially merged contact and returns the updated contact.</param>
	internal sealed record ContactDifference (string Label, string Existing, string Incoming, bool CanCombine,
		Func<ContactChange, MergeValue, ContactChange> Apply)
	{
		/// <summary>
		/// Gets or sets the merge choice; replace always takes the incoming field instead.
		/// </summary>
		/// <value>The suggested choice until the reviewer selects another value.</value>
		internal MergeValue Choice { get; set; }
	}

	/// <summary>
	/// Builds a field-by-field merge or replacement of a particular reviewed destination contact.
	/// </summary>
	/// <remarks>
	/// Reviewers can change the choices in <see cref="Differences"/> before calling <see cref="Resolve"/>.
	/// Resolving a comparison prepares the values to save but does not write to either address book.
	/// </remarks>
	internal sealed class ContactMerge
	{
		readonly ContactChange existing;
		readonly List<ContactDifference> differences = [];

		/// <summary>
		/// Gets the differing fields in display order. Equal values are preserved without prompting.
		/// </summary>
		/// <value>The review rows with their current choices, or an empty list when no choice is needed.</value>
		internal IReadOnlyList<ContactDifference> Differences => differences;

		/// <summary>
		/// Compares editable values and saved photos. Google generates its display name from the structured name.
		/// </summary>
		/// <remarks>
		/// The initial choices fill empty text fields without overwriting existing text and retain
		/// distinct list entries from both sides. An absent incoming picture never removes a saved picture.
		/// </remarks>
		/// <param name="existing">The reviewed destination contact whose identity will be preserved.</param>
		/// <param name="incoming">The source values and optional picture to copy.</param>
		/// <param name="provider">The destination provider, or <see langword="null"/> for the local address book.</param>
		internal ContactMerge (ContactChange existing, ContactChange incoming, MailHost? provider)
		{
			this.existing = existing;

			if (provider != MailHost.Gmail)
				Text ("Display name", existing.DisplayName, incoming.DisplayName, (c, v) => c with { DisplayName = v });

			var given = provider == MailHost.Gmail && incoming.GivenName.Length == 0 && incoming.FamilyName.Length == 0 ? incoming.DisplayName : incoming.GivenName;

			Text ("First name", existing.GivenName, given, (c, v) => c with { GivenName = v });
			Text ("Last name", existing.FamilyName, incoming.FamilyName, (c, v) => c with { FamilyName = v });

			// Graph email slots have no editable type label.
			var emails = provider == MailHost.Microsoft365 ? incoming.EmailFields.Select (f => f with { Label = "" }).ToArray () : incoming.EmailFields;
			List ("Email", existing.EmailFields, emails, (c, v) => c with { EmailFields = v }, email: true);

			List ("Phones", existing.Phones, incoming.Phones, (c, v) => c with { Phones = v });
			List ("Addresses", existing.PostalAddresses, incoming.PostalAddresses, (c, v) => c with { PostalAddresses = v });
			List ("Websites", existing.Websites, incoming.Websites, (c, v) => c with { Websites = v });
			Text ("Company", existing.Company, incoming.Company, (c, v) => c with { Company = v });
			Text ("Company pronunciation", existing.CompanyNamePronunciation, incoming.CompanyNamePronunciation, (c, v) => c with { CompanyNamePronunciation = v });
			Text ("Job title", existing.JobTitle, incoming.JobTitle, (c, v) => c with { JobTitle = v });
			Text ("Department", existing.Department, incoming.Department, (c, v) => c with { Department = v });
			Text ("Work location", existing.WorkLocation, incoming.WorkLocation, (c, v) => c with { WorkLocation = v });
			Text ("Birthday", existing.Birthday, incoming.Birthday, (c, v) => c with { Birthday = v });
			Text ("Anniversary", existing.Anniversary, incoming.Anniversary, (c, v) => c with { Anniversary = v });
			Text ("Significant other", existing.SignificantOther, incoming.SignificantOther, (c, v) => c with { SignificantOther = v });
			Text ("Notes", existing.Notes, incoming.Notes, (c, v) => c with { Notes = v });

			if (incoming.Photo != null && !incoming.Photo.AsSpan ().SequenceEqual (existing.Photo)) {
				differences.Add (new ContactDifference ("Picture", existing.Photo == null ? "" : "Saved picture", "Copied picture", false,
					(c, choice) => choice == MergeValue.Incoming ? c with { Photo = incoming.Photo } : c) {
					Choice = existing.Photo == null ? MergeValue.Incoming : MergeValue.Destination
				});
			}
		}

		void Text (string label, string before, string after, Func<ContactChange, string, ContactChange> write)
		{
			if (before != after) {
				differences.Add (new ContactDifference (label, before, after, false,
					(c, choice) => choice == MergeValue.Incoming ? write (c, after) : c) {
					Choice = before.Length == 0 ? MergeValue.Incoming : MergeValue.Destination
				});
			}
		}

		static string FormatFields (IReadOnlyList<ContactField> fields)
		{
			return string.Join (Environment.NewLine, fields.Select (f => f.Label.Length == 0 ? f.Value : $"{f.Label}: {f.Value}"));
		}

		void List (string label, IReadOnlyList<ContactField> before, IReadOnlyList<ContactField> after,
			Func<ContactChange, IReadOnlyList<ContactField>, ContactChange> write, bool email = false)
		{
			if (before.SequenceEqual (after))
				return;

			var combined = before.ToList ();

			foreach (var field in after) {
				if (!combined.Any (f => email ? f.Value.Equals (field.Value, StringComparison.OrdinalIgnoreCase) : f == field))
					combined.Add (field);
			}

			bool both = before.Count > 0 && after.Count > 0 && !combined.SequenceEqual (before) && !combined.SequenceEqual (after);

			differences.Add (new ContactDifference (label, FormatFields (before), FormatFields (after), both,
				(c, choice) => choice == MergeValue.Destination ? c : write (c, choice == MergeValue.Both ? combined : after)) {
				Choice = both ? MergeValue.Both : combined.SequenceEqual (before) ? MergeValue.Destination : MergeValue.Incoming
			});
		}

		/// <summary>
		/// Applies the reviewed choices to the destination identity. A null photo means leave its saved picture untouched.
		/// </summary>
		/// <param name="replace">Whether to take every incoming difference instead of using the individual choices.</param>
		/// <returns>The proposed destination contact with addresses rebuilt from the resolved name and email fields.</returns>
		internal ContactChange Resolve (bool replace)
		{
			var result = existing with { Photo = null };

			foreach (var field in differences)
				result = field.Apply (result, replace ? MergeValue.Incoming : field.Choice);

			return result with {
				Addresses = result.EmailFields.Select (f => new ContactAddress (result.DisplayName, f.Value)).ToArray ()
			};
		}

		/// <summary>
		/// Keeps retained provider entries in their original slots, using blanks for removals and appending new entries.
		/// This avoids assigning an unrelated entry's provider metadata to an incoming value.
		/// </summary>
		/// <param name="before">The fields in the order returned by the provider.</param>
		/// <param name="after">The fields selected during review.</param>
		/// <param name="email">Whether to match remaining addresses case-insensitively when each side has just one matching slot.</param>
		/// <returns>One entry per original slot, followed by any unmatched new fields in review order.</returns>
		internal static ContactField[] AlignSlots (IReadOnlyList<ContactField> before, IReadOnlyList<ContactField> after, bool email = false)
		{
			var remaining = after.ToList ();
			var slots = before.Select (field => new ContactField (field.Label, "")).ToArray ();

			// Reserve exact matches first: two provider slots can have the same mailbox but different labels and metadata.
			for (int i = 0; i < before.Count; i++) {
				if (remaining.Remove (before[i]))
					slots[i] = before[i];
			}

			if (email) {
				var comparer = StringComparer.OrdinalIgnoreCase;
				var unmatched = Enumerable.Range (0, before.Count).Where (i => slots[i].Value.Length == 0)
					.GroupBy (i => before[i].Value, comparer);

				foreach (var group in unmatched) {
					var matches = remaining.Where (f => comparer.Equals (f.Value, group.Key)).Take (2).ToArray ();

					if (group.Count () == 1 && matches.Length == 1) {
						slots[group.First ()] = matches[0];
						remaining.Remove (matches[0]);
					}
				}
			}

			return [.. slots, .. remaining];
		}
	}
}
