// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Captures the exact source and destination of a replica command before it enters the folder queue.
	/// </summary>
	/// <remarks>
	/// A missing destination means Gmail Archive or ordinary flag-only deletion, never expunge.
	/// </remarks>
	internal sealed record ReplicaFiling (ImapFilingFolder Source, ImapFilingFolder? Destination, bool Move)
	{
		/// <summary>
		/// Gets the label operation corresponding to a Gmail command, or null for ordinary IMAP.
		/// </summary>
		internal GmailFilingAction? GmailAction => !Source.Gmail ? null : Destination == null ? GmailFilingAction.Archive :
			Destination.Attributes.HasFlag (FolderAttributes.Trash) ? GmailFilingAction.Trash :
			Move ? GmailFilingAction.Move : GmailFilingAction.Copy;
	}

	/// <summary>
	/// Resolves offline commands against synchronized mailbox identities, not display names or legacy cache keys.
	/// </summary>
	internal sealed class ReplicaFilingTargets
	{
		readonly Dictionary<string, ImapFilingFolder> folders;
		readonly MailAccount account;
		readonly ImapFilingFolder source;

		ReplicaFilingTargets (MailAccount account, ImapFilingFolder source, long revision, Dictionary<string, ImapFilingFolder> inventory)
		{
			this.account = account;
			this.source = source;
			Revision = revision;
			folders = inventory;
			Archive = ResolveSpecial (SpecialFolder.Archive);
			Trash = ResolveSpecial (SpecialFolder.Trash);
		}

		/// <summary>
		/// Captures eligible destinations off the UI thread. Gmail Trash is never a source for permanent removal.
		/// </summary>
		internal static ReplicaFilingTargets? Capture (MailAccount account, OfflineMailStore store, Guid key)
		{
			var (revision, inventory) = store.ReadImapFilingFolders ();
			var source = inventory.FirstOrDefault (folder => folder.Key == key);

			if (account.Id != store.AccountId || source == null || source.Gmail && source.Attributes.HasFlag (FolderAttributes.Trash))
				return null;

			return new ReplicaFilingTargets (account, source, revision, inventory.ToDictionary (folder => folder.Name, StringComparer.Ordinal)) {
				HasListHeaders = store.HasImapListHeaders (key, revision)
			};
		}

		/// <summary>
		/// Shares a single revision's destination directory between the source mailboxes of a search.
		/// </summary>
		internal static Dictionary<Guid, ReplicaFilingTargets> CaptureSearch (MailAccount account, OfflineMailStore store, out long revision)
		{
			var inventory = store.ReadImapFilingFolders ();
			var folders = inventory.Folders.ToDictionary (folder => folder.Name, StringComparer.Ordinal);

			revision = inventory.Revision;
			return folders.Values.Where (folder => !folder.Gmail || !folder.Attributes.HasFlag (FolderAttributes.Trash))
				.ToDictionary (folder => folder.Key, folder => new ReplicaFilingTargets (account, folder, inventory.Revision, folders));
		}

		/// <summary>
		/// Gets the replica revision to match against the selection before enabling filing.
		/// </summary>
		internal long Revision { get; }

		/// <summary>
		/// Gets whether a single-folder result can count list matches outside the current view.
		/// </summary>
		internal bool HasListHeaders { get; private init; }

		ReplicaFiling? Archive { get; }
		ReplicaFiling? Trash { get; }

		/// <summary>
		/// Gets whether Delete must mark the selected UIDs in place without hiding or expunging them.
		/// </summary>
		internal bool MarkDeleted => !source.Gmail && !source.UidPlus && !source.Move;

		/// <summary>
		/// Gets whether the source supports a verifiable same-account copy or move.
		/// </summary>
		internal bool CanTransfer => source.Gmail || source.UidPlus;

		/// <summary>
		/// Checks that the request uses this result's original mailbox bindings and permitted action.
		/// </summary>
		internal bool Contains (ReplicaFiling filing)
		{
			if (!ReferenceEquals (source, filing.Source))
				return false;

			if (filing.Destination == null)
				return filing == Archive || filing == Trash;

			return filing == Transfer (new Location (Destination.Account, account, filing.Destination.Name), filing.Move);
		}

		/// <summary>
		/// Resolves an explicit folder choice. Copying to Gmail Trash would trash the original message.
		/// </summary>
		internal ReplicaFiling? Transfer (Location target, bool move)
		{
			if (!CanTransfer || target.Kind != Destination.Account || target.Account?.Id != account.Id ||
				!folders.TryGetValue (target.Folder, out var destination) || destination.Key == source.Key ||
				destination.Name == account.Drafts || destination.Attributes.HasFlag (FolderAttributes.Drafts))
				return null;

			if (source.Gmail && (destination.Attributes.HasFlag (FolderAttributes.All) ||
				!move && destination.Attributes.HasFlag (FolderAttributes.Trash)))
				return null;

			return new ReplicaFiling (source, destination, move);
		}

		/// <summary>
		/// Resolves Delete or Archive without creating a mailbox or falling back from a configured Archive.
		/// Gmail Archive removes Inbox only; Gmail Trash requires a verified special-use folder.
		/// </summary>
		internal ReplicaFiling? Special (SpecialFolder role)
		{
			return role switch {
				SpecialFolder.Archive => Archive,
				SpecialFolder.Trash => Trash,
				_ => throw new ArgumentOutOfRangeException (nameof (role))
			};
		}

		ReplicaFiling? ResolveSpecial (SpecialFolder role)
		{
			if (role == SpecialFolder.Trash) {
				if (source.Attributes.HasFlag (FolderAttributes.Trash))
					return null;

				if (MarkDeleted)
					return new ReplicaFiling (source, null, true);
			} else if (source.Gmail) {
				return source.Attributes.HasFlag (FolderAttributes.All) ? null : new ReplicaFiling (source, null, true);
			}

			string? name = role == SpecialFolder.Archive ? account.Archive : null;

			if (name == null) {
				var attribute = role == SpecialFolder.Archive ? FolderAttributes.Archive : FolderAttributes.Trash;
				var matches = folders.Values.Where (folder => folder.Attributes.HasFlag (attribute)).Take (2).ToArray ();

				if (matches.Length > 1 || matches.Length == 0 && source.Gmail)
					return null;

				name = matches.Length == 1 ? matches[0].Name : role.ToString ();
			}

			var filing = Transfer (new Location (Destination.Account, account, name), true);

			if (role == SpecialFolder.Archive && filing?.Destination is { } archive &&
				(archive.Attributes & (FolderAttributes.Trash | FolderAttributes.Junk)) != 0)
				return null;

			return filing;
		}
	}
}
