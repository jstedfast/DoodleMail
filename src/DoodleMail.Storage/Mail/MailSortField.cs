// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Specifies the primary sort key for a message list.
	/// </summary>
	/// <remarks>
	/// The field and sort direction are independent. In particular, reverse mailbox order
	/// need not be the same as newest receipt date first.
	/// </remarks>
	public enum MailSortField
	{
		/// <summary>
		/// Sort by position in the mailbox rather than receipt time.
		/// </summary>
		Index,

		/// <summary>
		/// Sort by receipt time, not the sender's Date header.
		/// </summary>
		Date,

		/// <summary>
		/// Sort by sender.
		/// </summary>
		From,

		/// <summary>
		/// Sort by message size in bytes.
		/// </summary>
		Size,

		/// <summary>
		/// Sort by low, normal, or high importance.
		/// </summary>
		Importance,

		/// <summary>
		/// Sort by subject.
		/// </summary>
		Subject,

		/// <summary>
		/// Sort by recipient.
		/// </summary>
		To
	}
}
