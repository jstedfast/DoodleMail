// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using MimeKit;
using VCardKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Maps decoded vCards to new address book entries without adopting external identifiers.
	/// </summary>
	public static class ContactCardImport
	{
		/// <summary>
		/// Reads all top-level contacts before any are saved. The caller retains ownership of the stream.
		/// </summary>
		public static IReadOnlyList<ContactChange> Read (Stream source, CancellationToken cancellationToken = default)
		{
			try {
				var cards = VCardReader.Read (source, cancellationToken);

				if (cards.Count == 0)
					throw new InvalidDataException ("The file contains no contacts.");

				var contacts = cards.Select (card => ToContact (card, cancellationToken)).ToArray ();

				cancellationToken.ThrowIfCancellationRequested ();

				return contacts;
			} catch (FormatException ex) {
				throw new InvalidDataException (ex.Message, ex);
			}
		}

		static string DateText (string value)
		{
			if (DateOnly.TryParseExact (value, ["yyyyMMdd", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
				return date.ToString ("yyyy-MM-dd", CultureInfo.InvariantCulture);

			if (value.StartsWith ("--", StringComparison.Ordinal) && DateOnly.TryParseExact ("2000" + value[2..],
				["yyyyMMdd", "yyyyMM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
				return date.ToString ("--MM-dd", CultureInfo.InvariantCulture);

			if (DateTimeOffset.TryParseExact (value, ["yyyyMMdd'T'HHmmsszzz", "yyyyMMdd'T'HHmmss'Z'", "yyyy-MM-dd'T'HH:mm:sszzz"],
				CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
				return timestamp.ToString ("O", CultureInfo.InvariantCulture);

			return value;
		}

		static ContactChange ToContact (VCard card, CancellationToken cancellationToken)
		{
			var emails = new List<(ContactField Field, int Preference)> ();
			var phones = new List<ContactField> ();
			var sites = new List<ContactField> ();
			var postal = new List<ContactField> ();
			var details = new ContactChange ("", []) { IsDeleted = false };

			foreach (var p in card.Properties) {
				cancellationToken.ThrowIfCancellationRequested ();

				var value = p.Value;
				var types = p.Parameters.GetValueOrDefault ("TYPE") ?? [];
				var label = types.Contains ("home", StringComparer.OrdinalIgnoreCase) ? "Home" :
					types.Contains ("work", StringComparer.OrdinalIgnoreCase) ? "Work" : null;

				switch (p.Name) {
				case "FN": details = details with { DisplayName = value }; break;
				case "N": details = details with { FamilyName = Component (p, 0), GivenName = Component (p, 1) }; break;
				case "ORG": details = details with { Company = value, Department = string.Join (" / ", p.Components.Skip (1).SelectMany (c => c)) }; break;
				case "TITLE": details = details with { JobTitle = value }; break;
				case "NOTE": details = details with { Notes = details.Notes.Length == 0 ? value : details.Notes + "\n" + value }; break;
				case "BDAY": details = details with { Birthday = DateText (value) }; break;
				case "ANNIVERSARY": details = details with { Anniversary = DateText (value) }; break;
				case "EMAIL":
					value = value.Trim ();

					if (!MailboxAddress.TryParse (value, out var mailbox) || mailbox.Address != value || mailbox.Domain.Length == 0 || value.Any (char.IsControl))
						throw new InvalidDataException ("The vCard contains an invalid email address.");

					var pref = p.Parameters.GetValueOrDefault ("PREF")?.FirstOrDefault ();
					var rank = int.TryParse (pref, out int n) && n is >= 1 and <= 100 ? n : types.Contains ("pref", StringComparer.OrdinalIgnoreCase) ? 1 : 101;

					emails.Add ((new ContactField (label ?? "Other", value), rank));
					break;
				case "TEL":
					phones.Add (new ContactField (types.Contains ("cell", StringComparer.OrdinalIgnoreCase) ? "Mobile" : label ?? "Home",
						value.StartsWith ("tel:", StringComparison.OrdinalIgnoreCase) ? value[4..] : value));
					break;
				case "URL": case "X-WEBSITE":
					sites.Add (new ContactField (label ?? "Work", value));
					break;
				case "ADR":
					var lines = p.Components.Select (c => string.Join (" ", c)).ToArray ();
					var parts = new ContactAddressParts (string.Join ("\n", lines.Take (3).Where (s => s.Length > 0)),
						Component (p, 3), Component (p, 4), Component (p, 6), Component (p, 5));

					postal.Add (new ContactField (label ?? "Other", string.Join ("\n", lines.Where (s => s.Length > 0))) { Parts = parts });
					break;
				}
			}

			var fields = emails.OrderBy (p => p.Preference).Select (p => p.Field).DistinctBy (f => f.Value, StringComparer.OrdinalIgnoreCase).ToArray ();
			var display = string.IsNullOrWhiteSpace (details.DisplayName) ? (details.GivenName + " " + details.FamilyName).Trim () : details.DisplayName;

			if (display.Length == 0 && string.IsNullOrWhiteSpace (details.Company + details.Department + details.JobTitle + details.Notes +
				details.Birthday + details.Anniversary) && fields.Length == 0 && !phones.Concat (postal).Concat (sites).Any (p => !string.IsNullOrWhiteSpace (p.Value)))
				throw new InvalidDataException ("A vCard contains no supported contact fields.");

			return details with {
				DisplayName = display, EmailFields = fields, Addresses = fields.Select (p => new ContactAddress (display, p.Value)).ToArray (),
				Phones = phones, PostalAddresses = postal, Websites = sites
			};
		}

		static string Component (VCardProperty property, int index) => string.Join (" ", property.Components.ElementAtOrDefault (index) ?? []);
	}
}
