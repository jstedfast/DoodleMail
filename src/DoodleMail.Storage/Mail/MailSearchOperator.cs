// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Identifies the kind of input a search field accepts, independently of its spelling.
	/// </summary>
	public enum SearchValueKind
	{
		/// <summary>
		/// A word or quoted phrase.
		/// </summary>
		Text,

		/// <summary>
		/// A mailbox address or display name.
		/// </summary>
		Address,

		/// <summary>
		/// A complete List-Id identifier.
		/// </summary>
		ListId,

		/// <summary>
		/// A filename substring or whole-name wildcard pattern.
		/// </summary>
		FileName,

		/// <summary>
		/// A final filename extension.
		/// </summary>
		Extension,

		/// <summary>
		/// A MIME type and subtype, optionally with a wildcard subtype.
		/// </summary>
		MimeType,

		/// <summary>
		/// A phrase or expression containing only text criteria.
		/// </summary>
		FuzzyText,

		/// <summary>
		/// A named message state such as unread.
		/// </summary>
		State,

		/// <summary>
		/// A named feature such as an attachment.
		/// </summary>
		Feature,

		/// <summary>
		/// A single calendar date.
		/// </summary>
		Date,

		/// <summary>
		/// A calendar date or inclusive pair of dates.
		/// </summary>
		DateRange,

		/// <summary>
		/// A positive number of days, months or years.
		/// </summary>
		Age,

		/// <summary>
		/// A whole number of bytes with an optional size unit.
		/// </summary>
		Size,

		/// <summary>
		/// A size preceded by a greater-than or less-than sign.
		/// </summary>
		SizeComparison,

		/// <summary>
		/// A yes/no or true/false value.
		/// </summary>
		Boolean,

		/// <summary>
		/// A Gmail mailbox location.
		/// </summary>
		Location,

		/// <summary>
		/// A Gmail inbox category.
		/// </summary>
		Category,

		/// <summary>
		/// A Gmail label name.
		/// </summary>
		Label,

		/// <summary>
		/// A MIME Message-ID rather than a folder UID.
		/// </summary>
		MessageId
	}

	/// <summary>
	/// Specifies the minimum server support required by a search field.
	/// </summary>
	public enum SearchRequirement
	{
		/// <summary>
		/// The field has a portable form, although particular values may still require Gmail.
		/// </summary>
		None,

		/// <summary>
		/// Requires native Gmail evaluation using X-GM-EXT-1.
		/// </summary>
		Gmail,

		/// <summary>
		/// Requires an IMAP server advertising SEARCH=FUZZY.
		/// </summary>
		Fuzzy
	}

	/// <summary>
	/// Describes one named mail search field and its equivalent spellings for parsing and search controls.
	/// </summary>
	/// <remarks>
	/// The selected syntax determines which fields to offer, not which provider hosts the mailbox.
	/// Use <see cref="MailSearchPlan.Parse"/> to validate a complete expression and its values.
	/// </remarks>
	public sealed class MailSearchOperator
	{
		static readonly MailSearchOperator[] fields = [
			new MailSearchOperator ("from", null, SearchValueKind.Address, "Sender name or address", "alice@example.com"),
			new MailSearchOperator ("to", null, SearchValueKind.Address, "Recipient in To", "bob@example.com"),
			new MailSearchOperator ("cc", null, SearchValueKind.Address, "Recipient in Cc", "team@example.com"),
			new MailSearchOperator ("bcc", null, SearchValueKind.Address, "Recipient in Bcc", "amy@example.com"),
			new MailSearchOperator ("subject", null, SearchValueKind.Text, "Text in the subject", "\"release notes\""),
			new MailSearchOperator ("listid", null, SearchValueKind.ListId, "Mailing list identifier", "linux-kernel.vger.kernel.org"),
			new MailSearchOperator ("filename", null, SearchValueKind.FileName, "Attachment name or wildcard pattern", "*.patch"),
			new MailSearchOperator ("ext", null, SearchValueKind.Extension, "Attachment file extension", "pdf"),
			new MailSearchOperator ("mimetype", null, SearchValueKind.MimeType, "MIME type of any part, including inline content", "image/*"),
			new MailSearchOperator ("fuzzy", null, SearchValueKind.FuzzyText, "Approximate text match", "invoice", SearchRequirement.Fuzzy),

			new MailSearchOperator ("is", SearchSyntax.Gmail, SearchValueKind.State, "Message state", "unread"),
			new MailSearchOperator ("has", SearchSyntax.Gmail, SearchValueKind.Feature, "Message feature", "attachment"),
			new MailSearchOperator ("after", SearchSyntax.Gmail, SearchValueKind.Date, "Received on or after a date", "2026/01/01", aliases: ["newer"]),
			new MailSearchOperator ("before", SearchSyntax.Gmail, SearchValueKind.Date, "Received before a date", "2026/02/01", aliases: ["older"]),
			new MailSearchOperator ("newer_than", SearchSyntax.Gmail, SearchValueKind.Age, "Received within an interval", "7d"),
			new MailSearchOperator ("older_than", SearchSyntax.Gmail, SearchValueKind.Age, "Received at least this long ago", "30d"),
			new MailSearchOperator ("larger", SearchSyntax.Gmail, SearchValueKind.Size, "Message larger than a size", "5M"),
			new MailSearchOperator ("smaller", SearchSyntax.Gmail, SearchValueKind.Size, "Message smaller than a size", "500K"),
			new MailSearchOperator ("size", SearchSyntax.Gmail, SearchValueKind.Size, "Gmail message size threshold", "1000000", SearchRequirement.Gmail),
			new MailSearchOperator ("in", SearchSyntax.Gmail, SearchValueKind.Location, "Gmail location", "inbox", SearchRequirement.Gmail),
			new MailSearchOperator ("category", SearchSyntax.Gmail, SearchValueKind.Category, "Gmail inbox category", "updates", SearchRequirement.Gmail),
			new MailSearchOperator ("label", SearchSyntax.Gmail, SearchValueKind.Label, "Gmail label", "family", SearchRequirement.Gmail),
			new MailSearchOperator ("list", SearchSyntax.Gmail, SearchValueKind.Text, "Mailing list", "team@example.com", SearchRequirement.Gmail),
			new MailSearchOperator ("deliveredto", SearchSyntax.Gmail, SearchValueKind.Address, "Delivery address", "amy@example.com", SearchRequirement.Gmail),
			new MailSearchOperator ("rfc822msgid", SearchSyntax.Gmail, SearchValueKind.MessageId, "Message-ID header", "abc@example.com", SearchRequirement.Gmail),
			new MailSearchOperator ("header", SearchSyntax.Gmail, SearchValueKind.Text, "Message header", "List-Id:team.example.com", SearchRequirement.Gmail),

			new MailSearchOperator ("body", SearchSyntax.Outlook, SearchValueKind.Text, "Text in the message body", "invoice", aliases: ["content"]),
			new MailSearchOperator ("read", SearchSyntax.Outlook, SearchValueKind.Boolean, "Read status", "no", aliases: ["isread"]),
			new MailSearchOperator ("unread", SearchSyntax.Outlook, SearchValueKind.Boolean, "Unread status", "yes", aliases: ["isunread"]),
			new MailSearchOperator ("flagged", SearchSyntax.Outlook, SearchValueKind.Boolean, "Flagged status", "yes", aliases: ["isflagged", "flag", "hasflag"]),
			new MailSearchOperator ("hasattachment", SearchSyntax.Outlook, SearchValueKind.Boolean, "Attachment presence", "yes", aliases: ["hasattachments"]),
			new MailSearchOperator ("received", SearchSyntax.Outlook, SearchValueKind.DateRange, "Date received", "2026-01-01..2026-01-31"),
			new MailSearchOperator ("sent", SearchSyntax.Outlook, SearchValueKind.DateRange, "Date sent", "2026-01-01"),
			new MailSearchOperator ("messagesize", SearchSyntax.Outlook, SearchValueKind.SizeComparison, "Message size comparison", ">5MB")
		];
		static readonly Dictionary<string, MailSearchOperator> byName = new Dictionary<string, MailSearchOperator> (StringComparer.OrdinalIgnoreCase);

		static MailSearchOperator ()
		{
			foreach (var field in fields) {
				byName.Add (field.Name, field);

				foreach (var alias in field.Aliases)
					byName.Add (alias, field);
			}
		}

		MailSearchOperator (string name, SearchSyntax? syntax, SearchValueKind valueKind, string description, string exampleValue,
			SearchRequirement requirement = SearchRequirement.None, params string[] aliases)
		{
			Name = name;
			Syntax = syntax;
			ValueKind = valueKind;
			Description = description;
			Example = name + ":" + exampleValue;
			Requirement = requirement;
			Aliases = Array.AsReadOnly (aliases);
		}

		/// <summary>
		/// Gets the preferred spelling without the colon.
		/// </summary>
		public string Name { get; }

		/// <summary>
		/// Gets alternative spellings with identical value and matching rules.
		/// </summary>
		public IReadOnlyList<string> Aliases { get; }

		/// <summary>
		/// Gets the dialect that accepts this field, or null when both dialects accept it.
		/// </summary>
		public SearchSyntax? Syntax { get; }

		/// <summary>
		/// Gets the expected input for a value editor or completion list.
		/// </summary>
		public SearchValueKind ValueKind { get; }

		/// <summary>
		/// Gets a short explanation of what the field matches.
		/// </summary>
		public string Description { get; }

		/// <summary>
		/// Gets a complete example using the preferred spelling.
		/// </summary>
		public string Example { get; }

		/// <summary>
		/// Gets the capability required by every use of the field.
		/// </summary>
		/// <remarks>
		/// Values such as <c>from:me</c> and <c>older_than:1y</c> require Gmail even though
		/// other values are portable. Day counts can use WITHIN but do not require it.
		/// </remarks>
		public SearchRequirement Requirement { get; }

		/// <summary>
		/// Gets whether the field may appear inside a fuzzy text expression.
		/// </summary>
		public bool SupportsFuzzy {
			get { return Requirement == SearchRequirement.None && ValueKind is SearchValueKind.Address or SearchValueKind.Text; }
		}

		/// <summary>
		/// Gets whether a parenthesized group can supply several values for this field.
		/// </summary>
		public bool SupportsValueGroup {
			get { return SupportsFuzzy || ValueKind is SearchValueKind.FileName or SearchValueKind.Extension or SearchValueKind.MimeType; }
		}

		/// <summary>
		/// Looks up a field across both dialects so the parser can distinguish an unsupported spelling from prose.
		/// </summary>
		/// <param name="name">A field name or alias without its colon, ignoring case.</param>
		/// <returns>The shared definition, or null for an unknown spelling.</returns>
		public static MailSearchOperator? Find (string name)
		{
			return byName.GetValueOrDefault (name);
		}

		/// <summary>
		/// Lists the fields accepted by a dialect, once per field regardless of its aliases.
		/// </summary>
		/// <param name="syntax">The user's search syntax preference.</param>
		/// <returns>Common and dialect-specific fields, including those requiring server support.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The syntax is not a defined dialect.
		/// </exception>
		public static IEnumerable<MailSearchOperator> ForSyntax (SearchSyntax syntax)
		{
			if (syntax is not (SearchSyntax.Gmail or SearchSyntax.Outlook))
				throw new ArgumentOutOfRangeException (nameof (syntax));

			return fields.Where (field => field.Syntax == null || field.Syntax == syntax);
		}
	}
}
