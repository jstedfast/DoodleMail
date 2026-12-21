// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Selects messages by the state of their membership in the queried folder.
	/// </summary>
	/// <remarks>
	/// Apply the filter to the membership's flags, not the MIME headers. Copies of one archived
	/// message can match different filters because each folder tracks read and flagged state separately.
	/// </remarks>
	public enum FolderFilter
	{
		/// <summary>
		/// Include every membership regardless of its flags.
		/// </summary>
		All,

		/// <summary>
		/// Include memberships not marked as read.
		/// </summary>
		Unread,

		/// <summary>
		/// Include memberships marked as flagged.
		/// </summary>
		Flagged
	}
}
