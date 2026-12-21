// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Identifies what the reader will mark within one folder. A collapsed branch and its root message
	/// are different timer targets even when their membership keys are the same.
	/// </summary>
	/// <remarks>
	/// Compare the folder and this target again when the timer fires. The target does not capture
	/// unread flags, which may have changed since the timer started.
	/// </remarks>
	/// <param name="Key">Membership of the displayed message or collapsed branch root: IMAP row key and zero, or archive email ID and folder UID.</param>
	/// <param name="WholeThread">True to consider every card in the branch rather than just the displayed message.</param>
	internal readonly record struct AutoReadTarget ((Guid Id, long Uid) Key, bool WholeThread)
	{
		/// <summary>
		/// Enumerates unread memberships from the current reader summaries, without opening message bodies.
		/// </summary>
		/// <param name="displayed">The message in the reading pane.</param>
		/// <param name="cards">The current conversation entries, including the displayed message.</param>
		/// <returns>The unread cards in their original order, or just the displayed message if targeted individually and unread.</returns>
		internal IEnumerable<IFolderEntry> UnreadMembers (IFolderEntry displayed, IReadOnlyList<IFolderEntry> cards)
		{
			if (WholeThread)
				return cards.Where (card => card.Unread);

			return displayed.Unread ? [displayed] : [];
		}
	}
}
