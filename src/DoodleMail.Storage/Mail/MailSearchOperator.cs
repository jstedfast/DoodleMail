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
		/// A calendar day or the first day of a period.
		/// </summary>
		Date,

		/// <summary>
		/// A calendar period or an inclusive range with either endpoint optional.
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
		MessageId,

		/// <summary>
		/// The name of a saved search whose criteria apply in the current scope.
		/// </summary>
		SavedSearch,

		/// <summary>
		/// Part of an account name or email address.
		/// </summary>
		Account,

		/// <summary>
		/// A complete folder name or account-relative path.
		/// </summary>
		Folder,

		/// <summary>
		/// A parenthesized expression that must match a member of the conversation.
		/// </summary>
		Thread,

		/// <summary>
		/// A parenthesized expression whose text operands are regular expressions.
		/// </summary>
		Regex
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
			new MailSearchOperator ("from", null, SearchValueKind.Address, "Name or address in From", "alice@example.com"),
			new MailSearchOperator ("to", null, SearchValueKind.Address, "Recipient in To", "bob@example.com"),
			new MailSearchOperator ("cc", null, SearchValueKind.Address, "Recipient in Cc", "team@example.com"),
			new MailSearchOperator ("bcc", null, SearchValueKind.Address, "Recipient in Bcc", "amy@example.com"),
			new MailSearchOperator ("recipient", null, SearchValueKind.Address, "Recipient in To, Cc or Bcc", "amy@example.com"),
			new MailSearchOperator ("participant", null, SearchValueKind.Address, "Name or address in From, To, Cc or Bcc", "alice@example.com"),
			new MailSearchOperator ("replyto", null, SearchValueKind.Address, "Name or address in Reply-To", "support@example.com"),
			new MailSearchOperator ("sender", null, SearchValueKind.Address, "Name or address in the Sender header", "notifications@example.com"),
			new MailSearchOperator ("subject", null, SearchValueKind.Text, "Text in the subject", "\"release notes\""),
			new MailSearchOperator ("body", null, SearchValueKind.Text, "Text in the message body", "invoice", aliases: ["content"]),
			new MailSearchOperator ("header", null, SearchValueKind.Text, "Header name and text to find, separated by a colon", "X-Mailer:Thunderbird"),
			new MailSearchOperator ("query", null, SearchValueKind.SavedSearch, "Saved search in the current scope", "Receipts"),
			new MailSearchOperator ("thread", null, SearchValueKind.Thread, "Any message in the conversation matches", "(from:alice)"),
			new MailSearchOperator ("account", null, SearchValueKind.Account, "Part of the account name or email address", "work"),
			new MailSearchOperator ("folder", null, SearchValueKind.Folder, "Exact folder name or full path", "\"Sent Items\""),
			new MailSearchOperator ("listid", null, SearchValueKind.ListId, "Mailing list identifier", "linux-kernel.vger.kernel.org"),
			new MailSearchOperator ("messageid", null, SearchValueKind.MessageId, "Complete Message-ID of a message", "abc@example.org"),
			new MailSearchOperator ("references", null, SearchValueKind.MessageId, "Message-ID in References or In-Reply-To", "abc@example.org"),
			new MailSearchOperator ("filename", null, SearchValueKind.FileName, "Attachment name or wildcard pattern", "*.pdf"),
			new MailSearchOperator ("ext", null, SearchValueKind.Extension, "Attachment file extension", "pdf"),
			new MailSearchOperator ("mimetype", null, SearchValueKind.MimeType, "MIME type of any part, including inline content", "image/*"),
			new MailSearchOperator ("regex", null, SearchValueKind.Regex, "Match regular expressions", "(subject:\"^Re:\")"),
			new MailSearchOperator ("fuzzy", null, SearchValueKind.FuzzyText, "Approximate text match", "invoice", SearchRequirement.Fuzzy),

			new MailSearchOperator ("is", SearchSyntax.Gmail, SearchValueKind.State, "Message state", "unread"),
			new MailSearchOperator ("has", SearchSyntax.Gmail, SearchValueKind.Feature, "Message feature", "attachment"),
			new MailSearchOperator ("after", SearchSyntax.Gmail, SearchValueKind.Date, "Received on or after a date or the start of a period", "2026/01/01", aliases: ["newer"]),
			new MailSearchOperator ("before", SearchSyntax.Gmail, SearchValueKind.Date, "Received before a date or the start of a period", "2026/02/01", aliases: ["older"]),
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

			new MailSearchOperator ("read", SearchSyntax.Outlook, SearchValueKind.Boolean, "Read status", "no", aliases: ["isread"]),
			new MailSearchOperator ("unread", SearchSyntax.Outlook, SearchValueKind.Boolean, "Unread status", "yes", aliases: ["isunread"]),
			new MailSearchOperator ("flagged", SearchSyntax.Outlook, SearchValueKind.Boolean, "Flagged status", "yes", aliases: ["isflagged", "flag", "hasflag"]),
			new MailSearchOperator ("answered", SearchSyntax.Outlook, SearchValueKind.Boolean, "Answered status", "yes", aliases: ["isanswered"]),
			new MailSearchOperator ("draft", SearchSyntax.Outlook, SearchValueKind.Boolean, "Draft status", "yes", aliases: ["isdraft"]),
			new MailSearchOperator ("forwarded", SearchSyntax.Outlook, SearchValueKind.Boolean, "Forwarded status", "yes", aliases: ["isforwarded"]),
			new MailSearchOperator ("signed", SearchSyntax.Outlook, SearchValueKind.Boolean, "Signed MIME message", "yes", aliases: ["issigned"]),
			new MailSearchOperator ("encrypted", SearchSyntax.Outlook, SearchValueKind.Boolean, "Encrypted MIME message", "yes", aliases: ["isencrypted"]),
			new MailSearchOperator ("hasattachment", SearchSyntax.Outlook, SearchValueKind.Boolean, "Attachment presence", "yes", aliases: ["hasattachments"]),
			new MailSearchOperator ("received", SearchSyntax.Outlook, SearchValueKind.DateRange, "Date received, calendar period or range", "2026-01-01..2026-01-31"),
			new MailSearchOperator ("sent", SearchSyntax.Outlook, SearchValueKind.DateRange, "Date sent, calendar period or range", "2026-01-01"),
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

			// Accept Gmail's spelling without advertising a second Message-ID field.
			byName.Add ("rfc822msgid", byName["messageid"]);
		}

		static IReadOnlyList<(string Value, string Description)> BooleanSuggestions (string yes, string no)
		{
			return [("yes", yes), ("no", no), ("true", yes), ("false", no)];
		}

		MailSearchOperator (string name, SearchSyntax? syntax, SearchValueKind valueKind, string description, string exampleValue,
			SearchRequirement requirement = SearchRequirement.None, params string[] aliases)
		{
			const string unread = "Messages you haven't read";
			const string read = "Messages marked as read";
			const string flagged = "Messages flagged for follow-up";
			const string unflagged = "Messages not flagged for follow-up";
			const string answered = "Messages marked as answered";
			const string unanswered = "Messages not marked as answered";
			const string draft = "Messages marked as drafts";
			const string forwarded = "Messages marked as forwarded";
			const string signed = "Messages with a signed MIME wrapper";
			const string encrypted = "Messages with an encrypted MIME wrapper";
			const string attachments = "Messages with attachments";

			Name = name;
			Syntax = syntax;
			ValueKind = valueKind;
			Description = description;
			Example = name + ":" + exampleValue;
			Requirement = requirement;
			Aliases = Array.AsReadOnly (aliases);

			PortableSuggestions = name switch {
				"is" => [
					("unread", unread), ("read", read),
					("starred", "Messages marked with a star"), ("unstarred", "Messages without a star"),
					("flagged", flagged), ("unflagged", unflagged),
					("answered", answered), ("unanswered", unanswered),
					("draft", draft), ("forwarded", forwarded),
					("signed", signed), ("encrypted", encrypted)
				],
				"has" => [("attachment", attachments)],
				"read" => BooleanSuggestions (read, unread),
				"unread" => BooleanSuggestions (unread, read),
				"flagged" => BooleanSuggestions (flagged, unflagged),
				"answered" => BooleanSuggestions (answered, unanswered),
				"draft" => BooleanSuggestions (draft, "Messages not marked as drafts"),
				"forwarded" => BooleanSuggestions (forwarded, "Messages not marked as forwarded"),
				"signed" => BooleanSuggestions (signed, "Messages without a signed MIME wrapper"),
				"encrypted" => BooleanSuggestions (encrypted, "Messages without an encrypted MIME wrapper"),
				"hasattachment" => BooleanSuggestions (attachments, "Messages without attachments"),
				"ext" => [
					("pdf", "PDF documents"), ("patch", "Source code patches"), ("diff", "Source code differences"),
					("docx", "Word documents"), ("xlsx", "Excel spreadsheets"), ("pptx", "PowerPoint presentations"),
					("txt", "Plain text files"), ("csv", "Comma-separated values"), ("zip", "ZIP archives"),
					("gz", "Gzip-compressed files"), ("jpg", "JPEG images"), ("png", "PNG images"),
					("ics", "Calendar events and invitations"), ("eml", "Email message files")
				],
				"mimetype" => [
					("application/pdf", "PDF documents"), ("image/*", "Images of any format"),
					("text/calendar", "Calendar events and invitations"), ("text/plain", "Plain text"),
					("text/html", "HTML content"), ("text/csv", "Comma-separated values"),
					("text/x-patch", "Source code patches"), ("text/x-diff", "Source code differences"),
					("application/zip", "ZIP archives"), ("image/jpeg", "JPEG images"), ("image/png", "PNG images"),
					("audio/*", "Audio of any format"), ("video/*", "Video of any format"),
					("message/rfc822", "Attached email messages")
				],
				_ => []
			};

			GmailOnlyValues = valueKind switch {
				SearchValueKind.State => [
					("important", "Messages Gmail considers important"), ("muted", "Messages in muted conversations")
				],
				SearchValueKind.Feature => [
					("youtube", "Messages with YouTube videos"), ("drive", "Messages with Google Drive files"),
					("document", "Messages with Google Docs"), ("spreadsheet", "Messages with Google Sheets"),
					("presentation", "Messages with Google Slides"), ("userlabels", "Messages with custom labels"),
					("nouserlabels", "Messages without custom labels"),
					("yellow-star", "Messages with a yellow star"), ("orange-star", "Messages with an orange star"),
					("red-star", "Messages with a red star"), ("purple-star", "Messages with a purple star"),
					("blue-star", "Messages with a blue star"), ("green-star", "Messages with a green star"),
					("red-bang", "Marked with a red exclamation point"), ("orange-guillemet", "Marked with orange chevrons"),
					("yellow-bang", "Marked with a yellow exclamation point"), ("green-check", "Marked with a green check"),
					("blue-info", "Marked with a blue info symbol"), ("purple-question", "Marked with a purple question mark")
				],
				SearchValueKind.Location => [
					("anywhere", "All mail, including Spam and Trash"), ("archive", "Archived messages"),
					("snoozed", "Snoozed messages"), ("inbox", "Messages in your inbox"), ("sent", "Messages you sent"),
					("drafts", "Unsent drafts"), ("spam", "Messages in Spam"), ("trash", "Messages in Trash"),
					("scheduled", "Messages scheduled to send later")
				],
				SearchValueKind.Category => [
					("primary", "Messages in the Primary tab"), ("social", "Messages from social networks"),
					("promotions", "Offers and marketing messages"), ("updates", "Notifications and updates"),
					("forums", "Messages from forums and mailing lists"), ("reservations", "Booking confirmations"),
					("purchases", "Orders and receipts")
				],
				_ => []
			};
		}

		/// <summary>
		/// Gets the preferred spelling without the colon.
		/// </summary>
		public string Name { get; }

		/// <summary>
		/// Gets alternative spellings with identical value and matching rules. Use
		/// <see cref="Find(string, SearchSyntax)"/> to check whether a dialect accepts an alias.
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
		/// Gets suggested values and descriptions that do not require server support, in display order.
		/// </summary>
		/// <remarks>
		/// These are examples, not a validation list. Fields such as ext: and mimetype:
		/// also accept values that are not listed here.
		/// </remarks>
		public IReadOnlyList<(string Value, string Description)> PortableSuggestions { get; }

		/// <summary>
		/// Gets the named values of is:, has:, in: and category: that require native Gmail search, with descriptions.
		/// </summary>
		/// <remarks>
		/// The parser and completion list share these lowercase spellings. This list does not
		/// describe free-form inputs such as label names or relative dates.
		/// </remarks>
		public IReadOnlyList<(string Value, string Description)> GmailOnlyValues { get; }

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
		/// Values such as <c>older_than:1y</c> require Gmail even though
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
		/// Gets whether this field can match a regular expression instead of a literal value.
		/// </summary>
		public bool SupportsRegex {
			get { return SupportsValueGroup || ValueKind is SearchValueKind.ListId or SearchValueKind.MessageId; }
		}

		/// <summary>
		/// Gets whether a parenthesized group can supply several values for this field.
		/// </summary>
		public bool SupportsValueGroup {
			get { return SupportsFuzzy || ValueKind is SearchValueKind.FileName or SearchValueKind.Extension or SearchValueKind.MimeType
				or SearchValueKind.Account or SearchValueKind.Folder; }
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
		/// Resolves an operator spelling accepted by the selected dialect to its canonical field.
		/// </summary>
		/// <param name="name">The operator name without its colon, ignoring case.</param>
		/// <param name="syntax">The dialect in which to interpret the name.</param>
		/// <returns>The shared field, or null for an unknown or unsupported spelling.</returns>
		public static MailSearchOperator? Find (string name, SearchSyntax syntax)
		{
			if (syntax != SearchSyntax.Gmail && name.Equals ("rfc822msgid", StringComparison.OrdinalIgnoreCase))
				return null;

			if (syntax != SearchSyntax.Outlook && name.Equals ("content", StringComparison.OrdinalIgnoreCase))
				return null;

			var field = Find (name);

			return field?.Syntax == null || field.Syntax == syntax ? field : null;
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
