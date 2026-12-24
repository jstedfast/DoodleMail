// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Describes one folder membership without loading the archived message body.
	/// </summary>
	/// <remarks>
	/// Copying a message to another folder creates a separate membership with its own UID and read state,
	/// but both rows refer to the same archived MIME bytes by <see cref="EmailId"/>.
	/// </remarks>
	/// <param name="Uid">The UID of this membership within its folder.</param>
	/// <param name="EmailId">The archive-wide identifier shared by all copies of the same stored message.</param>
	/// <param name="Subject">The subject displayed in the message list.</param>
	/// <param name="Sender">The sender displayed in the message list.</param>
	/// <example>
	/// Use the row for list display. When the user opens it, pass the original bytes to MimeKit:
	/// <code>
	/// using var source = store.OpenMessage (row.EmailId);
	/// using var message = MimeKit.MimeMessage.Load (source, MimeKit.MimeContentStorage.Source);
	/// Console.WriteLine (message.TextBody);
	/// </code>
	/// With source-backed content, keep the stream open while reading message bodies and attachments.
	/// </example>
	/// <seealso cref="LocalStore.OpenMessage(Guid)"/>
	public sealed record ArchiveRow (long Uid, Guid EmailId, string Subject, string Sender) : IFolderEntry, IMessageListItem
	{
		/// <summary>
		/// Exposes the local receipt time through the message list's nullable date binding.
		/// </summary>
		/// <value>The archive's internal date, which is always available for a local row.</value>
		DateTimeOffset? IMessageListItem.Received => Received;

		/// <summary>
		/// Gets the To addresses for display in an outgoing folder.
		/// </summary>
		/// <value>The indexed To header text, or an empty string when no recipients are available for display.</value>
		public string To { get; internal init; } = string.Empty;

		/// <summary>
		/// Gets the indexed Cc headers, separated by newlines, or an empty string when unavailable.
		/// </summary>
		public string Cc { get; internal init; } = string.Empty;

		/// <summary>
		/// Gets the indexed List-Id headers, separated by newlines, or an empty string when unavailable.
		/// </summary>
		/// <remarks>
		/// Older rows without indexed headers do not require opening a message to populate the list.
		/// </remarks>
		public string ListIdHeaders { get; internal init; } = string.Empty;

		/// <summary>
		/// Gets the indexed size in bytes for sorting results across folders.
		/// </summary>
		public long Size { get; internal init; }

		/// <summary>
		/// Gets the indexed priority used for importance sorting without opening the MIME message.
		/// </summary>
		public int Importance { get; internal init; }

		/// <summary>
		/// Gets the internal receipt date in local time, independent of the MIME Date header.
		/// </summary>
		/// <remarks>
		/// The internal date is independent of the sender's Date header, so sorting the archive need not reproduce the chronology claimed by senders.
		/// </remarks>
		/// <value>The archive's internal date with the local UTC offset.</value>
		public DateTimeOffset Received { get; internal init; } = DateTimeOffset.FromUnixTimeMilliseconds (Convert.ToInt64 (EmailId.ToString ("N")[..12], 16)).ToLocalTime ();

		/// <summary>
		/// Gets the unread flag for this folder membership.
		/// </summary>
		/// <remarks>
		/// Copies share the same archived MIME bytes but retain independent read flags in each folder.
		/// </remarks>
		/// <value>True if this copy is marked unread.</value>
		public bool Unread { get; init; }

		/// <summary>
		/// Gets whether this folder membership is flagged for follow-up.
		/// </summary>
		/// <remarks>
		/// A copy inherits the flag when created. Flagging or clearing either membership afterward does not change the other.
		/// </remarks>
		/// <value><see langword="true"/> if this membership is flagged; otherwise, <see langword="false"/>.</value>
		public bool Flagged { get; init; }

		/// <summary>
		/// Gets whether this folder membership has been answered.
		/// </summary>
		/// <value>True when the membership carries the Answered flag.</value>
		public bool Answered { get; init; }

		/// <summary>
		/// Gets the last submission error, only on a held Outbox entry.
		/// </summary>
		/// <remarks>
		/// Absence of an error does not prove that a message was sent. A pending or scheduled message can also have no recorded error.
		/// </remarks>
		/// <value>The recorded reason delivery is on hold, or <see langword="null"/> when there is no recorded submission error.</value>
		public string? DeliveryError { get; internal init; }

		/// <summary>
		/// Gets the Internet message identifier used for conversation threading.
		/// </summary>
		/// <remarks>
		/// This is a MIME threading header. Use the archive email ID, not Message-Id, when opening the original bytes.
		/// </remarks>
		/// <value>The parsed Message-Id, or null if none is available.</value>
		public string? MessageId { get; init; }

		/// <summary>
		/// Gets the identifiers of earlier messages in this conversation.
		/// </summary>
		/// <remarks>
		/// Preserves reference order for conversation threading. When no References are usable, the archive can use In-Reply-To as the parent.
		/// </remarks>
		/// <value>The ordered reference identifiers, or an empty array if none were found.</value>
		public string[] ThreadReferences { get; init; } = [];

		/// <summary>
		/// Gets the optional body excerpt for this search result.
		/// </summary>
		/// <remarks>
		/// The excerpt belongs to the displayed query, not the stored message. Ordinary folder pages
		/// do not decode bodies or persist previews.
		/// </remarks>
		public string? Preview { get; init; }

		/// <summary>
		/// Gets the decoded attachment name that matches this search, or null for an ordinary row.
		/// </summary>
		public string? MatchingAttachment { get; init; }

		/// <summary>
		/// Compares membership identity, displayed metadata, read state, and the sequence of thread references.
		/// </summary>
		/// <remarks>
		/// Thread reference arrays are compared by their contents and order, so separate reads of the same row can compare equal.
		/// </remarks>
		/// <param name="other">The row to compare, or null.</param>
		/// <returns>True if the rows have equal values.</returns>
		public bool Equals (ArchiveRow? other)
		{
			return other is not null &&
				Uid == other.Uid && EmailId == other.EmailId && Subject == other.Subject && Sender == other.Sender &&
				Received == other.Received && Unread == other.Unread && Flagged == other.Flagged && Answered == other.Answered &&
				Preview == other.Preview && MatchingAttachment == other.MatchingAttachment &&
				DeliveryError == other.DeliveryError && MessageId == other.MessageId &&
				ThreadReferences.AsSpan ().SequenceEqual (other.ThreadReferences);
		}

		/// <summary>
		/// Computes a hash from membership identity and row metadata.
		/// </summary>
		/// <remarks>
		/// Use the hash for collection lookups, not as an archive identifier or a persisted key.
		/// </remarks>
		/// <returns>A hash code suitable for use with row equality in collections.</returns>
		public override int GetHashCode ()
		{
			return HashCode.Combine (Uid, EmailId, Subject, Sender, Received, Unread, MessageId);
		}
	}
}
