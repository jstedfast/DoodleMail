// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Provides the headers and read state used to display a message in a folder list.
	/// </summary>
	/// <remarks>
	/// A folder entry can be displayed and threaded without loading the message body.
	/// </remarks>
	public interface IFolderEntry
	{
		/// <summary>
		/// Gets the subject displayed for this folder entry.
		/// </summary>
		/// <remarks>
		/// This is a display field, not a conversation identifier. Different messages can have the same subject.
		/// </remarks>
		/// <value>The subject text used in the message list.</value>
		string Subject { get; }

		/// <summary>
		/// Gets the sender displayed for this folder entry.
		/// </summary>
		/// <remarks>
		/// Implementations may supply a formatted address list. Use MimeKit address parsing when a mailbox, rather than a display string, is needed.
		/// </remarks>
		/// <value>The display text for the sender, not the SMTP envelope address.</value>
		string Sender { get; }

		/// <summary>
		/// Gets whether this folder membership is unread.
		/// </summary>
		/// <remarks>
		/// Read state belongs to the membership being displayed; another copy of the same message may have a different state.
		/// </remarks>
		/// <value><see langword="true"/> if the entry is unread in this folder; otherwise, <see langword="false"/>.</value>
		bool Unread { get; }

		/// <summary>
		/// Gets the message's threading identifier, or null if none is available.
		/// </summary>
		/// <remarks>
		/// This header links replies across folders and accounts. It is distinct from an IMAP UID and cannot be used as a folder position.
		/// </remarks>
		/// <value>The Internet message identifier, not a folder UID, or <see langword="null"/> if unavailable.</value>
		string? MessageId { get; }

		/// <summary>
		/// Gets the reference identifiers used to link this message to earlier messages in a conversation.
		/// </summary>
		/// <remarks>
		/// Use the identifiers to reconstruct ancestry without downloading the message body. An empty sequence does not imply that the subject is unique.
		/// </remarks>
		/// <value>The ordered identifiers of preceding messages, or an empty array when none are available.</value>
		string[] ThreadReferences { get; }
	}
}
