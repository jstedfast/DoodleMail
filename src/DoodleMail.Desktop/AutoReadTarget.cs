// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Identifies what the reader will mark within one folder. A collapsed branch and its root message
	/// are different timer targets even when their membership keys are the same.
	/// </summary>
	internal readonly record struct AutoReadTarget ((Guid Id, long Uid) Key, bool WholeThread)
	{
		/// <summary>
		/// Enumerates unread memberships from the current reader summaries, without opening message bodies.
		/// </summary>
		internal IEnumerable<IFolderEntry> UnreadMembers (IFolderEntry displayed, IReadOnlyList<IFolderEntry> cards)
		{
			if (WholeThread)
				return cards.Where (card => card.Unread);

			return displayed.Unread ? [displayed] : [];
		}
	}
}
