// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Identifies the built-in folders in every local archive.
	/// </summary>
	/// <remarks>
	/// These are archive folder identifiers, not IMAP folder names or message UIDs.
	/// Use <see cref="LocalStore.GetFolder(long)"/> for a local folder, or a <see cref="MailKit.SpecialFolder"/>
	/// role when writing code against the MailKit store abstraction.
	/// </remarks>
	public static class LocalMailbox
	{
		/// <summary>
		/// The local folder name used to identify junk mail.
		/// </summary>
		internal const string JunkName = "Junk Mail";
		/// <summary>
		/// The local folder name for messages moved to the trash rather than expunged.
		/// </summary>
		internal const string TrashName = "Trash";
		/// <summary>
		/// The name of the Archive folder within the local store, not the path to the store itself.
		/// </summary>
		internal const string ArchiveName = "Archive";

		/// <summary>
		/// The destination for imports and messages downloaded using POP3.
		/// </summary>
		public const long Inbox = 1;

		/// <summary>
		/// The queue of messages awaiting submission by their assigned accounts.
		/// </summary>
		public const long Outbox = 2;

		/// <summary>
		/// The folder for messages still being composed.
		/// </summary>
		public const long Drafts = 3;

		/// <summary>
		/// The folder for copies of sent messages.
		/// </summary>
		public const long Sent = 4;
	}
}
