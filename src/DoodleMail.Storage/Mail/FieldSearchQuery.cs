// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Search;
using MimeKit;
using MimeKit.Text;
using MimeKit.Utils;

namespace DoodleMail.Storage {
	/// <summary>
	/// Tests a single decoded field locally rather than sending an IMAP FILTER command.
	/// </summary>
	public abstract class FieldSearchQuery : FilterSearchQuery
	{
		/// <summary>
		/// Gets the corresponding message header, or null for body text.
		/// </summary>
		public string? HeaderName { get; }

		/// <summary>
		/// Maps a canonical search field to the source of its decoded values.
		/// </summary>
		internal FieldSearchQuery (string name, string? header = null) : base (name)
		{
			if (header != null && header.Any (c => c < '!' || c > '~' || c == ':'))
				throw new FormatException ("Expected a valid header name inside regex:.");

			HeaderName = name switch {
				"body" => null,
				"header" => header,
				"replyto" => "Reply-To",
				"listid" => "List-Id",
				"messageid" => "Message-Id",
				"inreplyto" => "In-Reply-To",
				_ => name
			};
		}

		/// <summary>
		/// Tests one decoded value without joining unrelated fields or body parts.
		/// </summary>
		public abstract bool IsMatch (string text);

		/// <summary>
		/// Tests a value and optionally appends all visible ranges. An empty match has no visible offset.
		/// </summary>
		/// <returns>Whether the value matched, and the first visible offset or -1.</returns>
		internal abstract (bool Matched, int Offset) Match (string text, List<(int Start, int Length)>? ranges = null);

		/// <summary>
		/// Expands a composite field into alternatives that each test a single value.
		/// </summary>
		internal static SearchQuery Expand (string? field, Func<string, FieldSearchQuery> create)
		{
			if (field == null)
				return create ("subject").Or (create ("from")).Or (create ("body"));

			if (field == "references")
				return create ("references").Or (create ("inreplyto"));

			if (field is not ("recipient" or "participant"))
				return create (field);

			var recipients = create ("to").Or (create ("cc")).Or (create ("bcc"));

			return field == "participant" ? create ("from").Or (recipients) : recipients;
		}

		/// <summary>
		/// Enumerates the same decoded mailbox values for indexing and exact matching.
		/// </summary>
		internal static IEnumerable<string> AddressValues (Header header)
		{
			// Parse before decoding so an encoded comma in a name cannot split the mailbox.
			return InternetAddressList.TryParse (header.RawValue, out var addresses) ? AddressValues (addresses) : [];
		}

		static IEnumerable<string> AddressValues (InternetAddressList addresses)
		{
			foreach (var mailbox in addresses.Mailboxes) {
				if (!string.IsNullOrEmpty (mailbox.Name))
					yield return mailbox.Name.Normalize ();

				yield return mailbox.Address;
			}
		}

		bool MatchesHeader (Header header)
		{
			switch (Name) {
			case "from" or "to" or "cc" or "bcc" or "replyto" or "sender":
				return AddressValues (header).Any (IsMatch);
			case "listid":
				return MailingListId.FromHeader (header.Value) is { } id && IsMatch (id);
			case "messageid" or "references" or "inreplyto":
				return MimeUtils.EnumerateReferences (header.Value).Any (IsMatch);
			default:
				return IsMatch (header.Value.Normalize ());
			}
		}

		/// <summary>
		/// Tests all occurrences of a requested header after the caller has established it was fetched.
		/// </summary>
		public bool MatchesHeaders (IEnumerable<Header> headers)
		{
			return headers.Any (item => item.Field.Equals (HeaderName, StringComparison.OrdinalIgnoreCase) && MatchesHeader (item));
		}

		/// <summary>
		/// Decodes a searchable text part, matching visible text rather than HTML markup.
		/// </summary>
		public static string BodyText (TextPart part)
		{
			return part.IsHtml ? VisibleHtml (part.Text) : part.Text;
		}

		/// <summary>
		/// Converts decoded HTML to the visible text used for both indexing and matching.
		/// </summary>
		internal static string VisibleHtml (string html)
		{
			return new HtmlToText { OutputLinkUrls = false }.Convert (html);
		}

		/// <summary>
		/// Gets whether IMAP ENVELOPE contains the field without synthesizing a missing Sender or Reply-To.
		/// </summary>
		public bool UsesEnvelope {
			get { return Name is "subject" or "from" or "to" or "cc" or "bcc" or "messageid"; }
		}

		/// <summary>
		/// Matches a field supplied by ENVELOPE without fetching a message body.
		/// </summary>
		public bool MatchesEnvelope (Envelope envelope)
		{
			return Name switch {
				"subject" => IsMatch (envelope.Subject?.Normalize () ?? string.Empty),
				"from" => AddressValues (envelope.From).Any (IsMatch),
				"to" => AddressValues (envelope.To).Any (IsMatch),
				"cc" => AddressValues (envelope.Cc).Any (IsMatch),
				"bcc" => AddressValues (envelope.Bcc).Any (IsMatch),
				"messageid" => envelope.MessageId != null && IsMatch (envelope.MessageId),
				_ => throw new InvalidOperationException ("The search field is not available in ENVELOPE.")
			};
		}
	}
}
