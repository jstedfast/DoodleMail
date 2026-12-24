// SPDX-License-Identifier: GPL-3.0-only

using System.Text.RegularExpressions;
using MailKit;
using MailKit.Search;
using MimeKit;
using MimeKit.Text;
using MimeKit.Utils;

namespace DoodleMail.Storage {
	/// <summary>
	/// Matches one decoded message field locally. Never send this filter to an IMAP server.
	/// </summary>
	public sealed class RegexSearchQuery : FilterSearchQuery
	{
		/// <summary>
		/// Gets the pattern shared by the alternatives of one search operand.
		/// </summary>
		public Regex Pattern { get; }

		/// <summary>
		/// Gets the corresponding message header, or null for body text.
		/// </summary>
		public string? HeaderName { get; }

		/// <summary>
		/// Creates a filter for a single field, validating custom header names before any fetch.
		/// </summary>
		internal RegexSearchQuery (string name, Regex pattern, string? header = null) : base (name)
		{
			if (header != null && header.Any (c => c < '!' || c > '~' || c == ':'))
				throw new FormatException ("Expected a valid header name inside regex:.");

			Pattern = pattern;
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
		/// Parses a non-backtracking pattern once and reports unsupported constructs as search syntax errors.
		/// </summary>
		internal static Regex Compile (string pattern)
		{
			try {
				return new Regex (pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds (2));
			} catch (Exception ex) when (ex is ArgumentException or NotSupportedException) {
				throw new FormatException ("Invalid regular expression: " + ex.Message, ex);
			}
		}

		/// <summary>
		/// Expands multi-field conditions without joining unrelated values into a single regex input.
		/// </summary>
		internal static SearchQuery Create (string field, Regex pattern)
		{
			if (field == "references")
				return new RegexSearchQuery ("references", pattern).Or (new RegexSearchQuery ("inreplyto", pattern));

			if (field is not ("recipient" or "participant"))
				return new RegexSearchQuery (field, pattern);

			var recipients = new RegexSearchQuery ("to", pattern).Or (new RegexSearchQuery ("cc", pattern)).Or (new RegexSearchQuery ("bcc", pattern));

			return field == "participant" ? new RegexSearchQuery ("from", pattern).Or (recipients) : recipients;
		}

		/// <summary>
		/// Tests each mailbox name and address separately, including mailboxes inside groups.
		/// </summary>
		bool MatchesAddresses (InternetAddressList addresses)
		{
			foreach (var mailbox in addresses.Mailboxes) {
				if ((!string.IsNullOrEmpty (mailbox.Name) && Pattern.IsMatch (mailbox.Name.Normalize ())) || Pattern.IsMatch (mailbox.Address))
					return true;
			}

			return false;
		}

		/// <summary>
		/// Tests one decoded header occurrence, stripping display syntax only for structured fields.
		/// </summary>
		bool MatchesHeader (Header header)
		{
			switch (Name) {
			case "from" or "to" or "cc" or "bcc" or "replyto" or "sender":
				// Parse before decoding so an encoded comma in a name cannot split the mailbox.
				return InternetAddressList.TryParse (header.RawValue, out var addresses) && MatchesAddresses (addresses);
			case "listid":
				return MailingListId.FromHeader (header.Value) is { } id && Pattern.IsMatch (id);
			case "messageid" or "references" or "inreplyto":
				return MimeUtils.EnumerateReferences (header.Value).Any (id => Pattern.IsMatch (id));
			default:
				return Pattern.IsMatch (header.Value.Normalize ());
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
			return part.IsHtml ? new HtmlToText { OutputLinkUrls = false }.Convert (part.Text) : part.Text;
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
				"subject" => Pattern.IsMatch (envelope.Subject?.Normalize () ?? string.Empty),
				"from" => MatchesAddresses (envelope.From),
				"to" => MatchesAddresses (envelope.To),
				"cc" => MatchesAddresses (envelope.Cc),
				"bcc" => MatchesAddresses (envelope.Bcc),
				"messageid" => envelope.MessageId != null && Pattern.IsMatch (envelope.MessageId),
				_ => throw new InvalidOperationException ("The search field is not available in ENVELOPE.")
			};
		}
	}
}
