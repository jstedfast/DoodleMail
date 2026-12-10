// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Search;
using MimeKit;

namespace DoodleMail.Storage {
	public sealed partial class LocalFolder
	{
		/// <summary>
		/// The local archive does not support opening a folder with resynchronization state.
		/// </summary>
		/// <remarks>
		/// The archive has no modification sequence history for resynchronization. Use the access-only overload.
		/// </remarks>
		/// <param name="access">The requested folder access mode.</param>
		/// <param name="uidValidity">The caller's recorded folder generation.</param>
		/// <param name="highestModSeq">The caller's last known modification sequence.</param>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement opening a folder with resynchronization state.
		/// </exception>
		public override FolderAccess Open (FolderAccess access, uint uidValidity, ulong highestModSeq, IList<UniqueId> uids, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Open is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support opening a folder with resynchronization state.
		/// </summary>
		/// <remarks>
		/// The archive has no modification sequence history for resynchronization. Use the access-only overload. This overload throws before returning a task.
		/// </remarks>
		/// <param name="access">The requested folder access mode.</param>
		/// <param name="uidValidity">The caller's recorded folder generation.</param>
		/// <param name="highestModSeq">The caller's last known modification sequence.</param>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement opening a folder with resynchronization state.
		/// </exception>
		public override Task<FolderAccess> OpenAsync (FolderAccess access, uint uidValidity, ulong highestModSeq, IList<UniqueId> uids, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Open is not supported for this local archive operation.");
		}

		/// <summary>
		/// Opens a local message folder with the requested access.
		/// </summary>
		/// <remarks>
		/// Refreshes local counts and accepts Seen, Deleted, Flagged and Answered flags; only a read-write open makes these flags permanent.
		/// </remarks>
		/// <param name="access">The requested folder access mode.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the access mode granted to the caller.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The namespace root cannot be opened as a message folder.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested access is neither read-only nor read-write.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The local folder no longer exists.
		/// </exception>
		public override Task<FolderAccess> OpenAsync (FolderAccess access, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Open (access, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Closes the folder, optionally removing messages marked Deleted first.
		/// </summary>
		/// <remarks>
		/// Expunges marked memberships only when requested and the folder was opened read-write.
		/// </remarks>
		/// <param name="expunge">True to expunge marked messages before closing a read-write folder.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task that completes when the operation finishes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// Expunge attempted to remove an Outbox membership without an unclaimed submission.
		/// </exception>
		public override Task CloseAsync (bool expunge = false, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Close (expunge, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Creates a child message folder in the archive.
		/// </summary>
		/// <remarks>
		/// Creates a stored child that can hold both messages and subfolders. A child of the namespace root is top-level.
		/// </remarks>
		/// <param name="name">The unescaped folder name.</param>
		/// <param name="isMessageFolder">True to create a message folder; container-only folders are unsupported.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the newly created local folder.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The folder name is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The folder name is empty or whitespace.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The new name conflicts with a folder at that location.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// Container-only folders are not supported.
		/// </exception>
		public override Task<IMailFolder?> CreateAsync (string name, bool isMessageFolder, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Create (name, isMessageFolder, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// The local archive does not support creating a folder with explicit special-use roles.
		/// </summary>
		/// <remarks>
		/// Special-use roles are assigned by the local archive, not by caller-supplied flags on new folders.
		/// </remarks>
		/// <param name="name">The unescaped folder name.</param>
		/// <param name="specialUses">The special-use roles requested for the new folder.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement creating a folder with explicit special-use roles.
		/// </exception>
		public override IMailFolder? Create (string name, IEnumerable<SpecialFolder> specialUses, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Create is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support creating a folder with explicit special-use roles.
		/// </summary>
		/// <remarks>
		/// Special-use roles are assigned by the local archive, not by caller-supplied flags on new folders. This overload throws before returning a task.
		/// </remarks>
		/// <param name="name">The unescaped folder name.</param>
		/// <param name="specialUses">The special-use roles requested for the new folder.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement creating a folder with explicit special-use roles.
		/// </exception>
		public override Task<IMailFolder?> CreateAsync (string name, IEnumerable<SpecialFolder> specialUses, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Create is not supported for this local archive operation.");
		}

		/// <summary>
		/// Changes the name or parent of this folder in the archive hierarchy.
		/// </summary>
		/// <remarks>
		/// Moves the folder and its descendants without changing their identities or message UIDs.
		/// </remarks>
		/// <param name="parent">The new parent folder from this store, or its namespace root for a top-level folder.</param>
		/// <param name="name">The unescaped folder name.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The parent or name is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The parent is not from this store or the name is empty or whitespace.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The requested folder or parent does not exist.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder is protected, the new name conflicts with a sibling, or the new parent would create a cycle.
		/// </exception>
		public override void Rename (IMailFolder parent, string name, CancellationToken cancellationToken = default)
		{
			RequireMutableFolder (cancellationToken);
			ArgumentNullException.ThrowIfNull (parent);
			ArgumentException.ThrowIfNullOrWhiteSpace (name);

			if (parent is not LocalFolder target || !ReferenceEquals (target.store, store))
				throw new ArgumentException ("Select a parent in the same store.", nameof (parent));

			if (!target.Exists)
				throw new FolderNotFoundException (target.FullName);

			name = name.Trim ();
			store.RenameFolder (Id, target.IsNamespace ? null : target.Id, name, cancellationToken);
			UpdateLocation (target, name);
		}

		/// <summary>
		/// Changes the name or parent of this folder in the archive hierarchy.
		/// </summary>
		/// <remarks>
		/// Updates the local parent and name without reassigning the folder ID or message UIDs.
		/// </remarks>
		/// <param name="parent">The new parent folder from this store, or its namespace root for a top-level folder.</param>
		/// <param name="name">The unescaped folder name.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task that completes when the operation finishes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The parent or name is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The parent is not from this store or the name is empty or whitespace.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The requested folder or parent does not exist.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder is protected, the new name conflicts with a sibling, or the new parent would create a cycle.
		/// </exception>
		public override Task RenameAsync (IMailFolder parent, string name, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Rename (parent, name, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Removes a local folder and its memberships from the archive.
		/// </summary>
		/// <remarks>
		/// Only user-created leaf folders can be removed. MIME files shared with other folders are retained.
		/// </remarks>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The local folder does not exist.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder has children or is protected from deletion.
		/// </exception>
		public override void Delete (CancellationToken cancellationToken = default)
		{
			RequireMutableFolder (cancellationToken);

			store.DeleteFolder (Id, cancellationToken);
			MarkDeleted ();
			store.CleanDeletedMessages ();
		}

		/// <summary>
		/// Removes a local folder and its memberships from the archive.
		/// </summary>
		/// <remarks>
		/// Only user-created leaf folders can be removed. MIME files shared with other folders are retained.
		/// </remarks>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task that completes when the operation finishes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The local folder does not exist.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder has children or is protected from deletion.
		/// </exception>
		public override Task DeleteAsync (CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Delete (cancellationToken), cancellationToken);
		}

		/// <summary>
		/// The local archive does not support subscribing to an archive folder.
		/// </summary>
		/// <remarks>
		/// Local message folders are always subscribed; there is no separate subscription list.
		/// </remarks>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement subscribing to an archive folder.
		/// </exception>
		public override void Subscribe (CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Subscribe is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support subscribing to an archive folder.
		/// </summary>
		/// <remarks>
		/// Local message folders are always subscribed; there is no separate subscription list. This overload throws before returning a task.
		/// </remarks>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement subscribing to an archive folder.
		/// </exception>
		public override Task SubscribeAsync (CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Subscribe is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support unsubscribing from an archive folder.
		/// </summary>
		/// <remarks>
		/// Local message folders cannot be hidden by changing their subscription state.
		/// </remarks>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement unsubscribing from an archive folder.
		/// </exception>
		public override void Unsubscribe (CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Unsubscribe is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support unsubscribing from an archive folder.
		/// </summary>
		/// <remarks>
		/// Local message folders cannot be hidden by changing their subscription state. This overload throws before returning a task.
		/// </remarks>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement unsubscribing from an archive folder.
		/// </exception>
		public override Task UnsubscribeAsync (CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Unsubscribe is not supported for this local archive operation.");
		}

		/// <summary>
		/// Lists the folders directly beneath this handle.
		/// </summary>
		/// <remarks>
		/// Lists immediate children only, refreshing requested status items. All local message folders are subscribed.
		/// </remarks>
		/// <param name="items">The status fields to refresh.</param>
		/// <param name="subscribedOnly">Whether to limit the list to subscribed folders; all local message folders are subscribed.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the immediate children of this folder.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The requested folder status is not supported.
		/// </exception>
		public override Task<IList<IMailFolder>> GetSubfoldersAsync (StatusItems items, bool subscribedOnly = false, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => GetSubfolders (items, subscribedOnly, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Finds a direct child by name.
		/// </summary>
		/// <remarks>
		/// Matches an immediate child by its unescaped name using an ordinal case-insensitive comparison.
		/// </remarks>
		/// <param name="name">The unescaped folder name.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the matching child folder.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The folder name is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The name is empty.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// There is no immediate child with this name.
		/// </exception>
		public override Task<IMailFolder> GetSubfolderAsync (string name, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => GetSubfolder (name, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Refreshes the status of an open local folder.
		/// </summary>
		/// <remarks>
		/// Refreshes counts and UID status from the archive; the folder must already be open.
		/// </remarks>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task that completes when the operation finishes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open.
		/// </exception>
		public override Task CheckAsync (CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Check (cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Loads the requested mailbox status from local storage.
		/// </summary>
		/// <remarks>
		/// Reads a fresh local status snapshot. The namespace root and unsupported status items are rejected.
		/// </remarks>
		/// <param name="items">The status fields to refresh.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task that completes when the operation finishes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The folder is the namespace root or the request includes unsupported status fields.
		/// </exception>
		public override Task StatusAsync (StatusItems items, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Status (items, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// The local archive does not support reading a folder access-control list.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify.
		/// </remarks>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement reading a folder access-control list.
		/// </exception>
		public override AccessControlList GetAccessControlList (CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetAccessControlList is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support reading a folder access-control list.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify. This overload throws before returning a task.
		/// </remarks>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement reading a folder access-control list.
		/// </exception>
		public override Task<AccessControlList> GetAccessControlListAsync (CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetAccessControlList is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support looking up folder access rights for a named identity.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify.
		/// </remarks>
		/// <param name="name">The identity whose rights are requested.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement looking up folder access rights for a named identity.
		/// </exception>
		public override AccessRights GetAccessRights (string name, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetAccessRights is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support looking up folder access rights for a named identity.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify. This overload throws before returning a task.
		/// </remarks>
		/// <param name="name">The identity whose rights are requested.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement looking up folder access rights for a named identity.
		/// </exception>
		public override Task<AccessRights> GetAccessRightsAsync (string name, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetAccessRights is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support looking up the current identity's folder access rights.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify.
		/// </remarks>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement looking up the current identity's folder access rights.
		/// </exception>
		public override AccessRights GetMyAccessRights (CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetMyAccessRights is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support looking up the current identity's folder access rights.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify. This overload throws before returning a task.
		/// </remarks>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement looking up the current identity's folder access rights.
		/// </exception>
		public override Task<AccessRights> GetMyAccessRightsAsync (CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetMyAccessRights is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support granting folder access rights.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify.
		/// </remarks>
		/// <param name="name">The identity whose rights are requested.</param>
		/// <param name="rights">The access rights in the request.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement granting folder access rights.
		/// </exception>
		public override void AddAccessRights (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("AddAccessRights is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support granting folder access rights.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify. This overload throws before returning a task.
		/// </remarks>
		/// <param name="name">The identity whose rights are requested.</param>
		/// <param name="rights">The access rights in the request.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement granting folder access rights.
		/// </exception>
		public override Task AddAccessRightsAsync (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("AddAccessRights is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support revoking individual folder access rights.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify.
		/// </remarks>
		/// <param name="name">The identity whose rights are requested.</param>
		/// <param name="rights">The access rights in the request.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement revoking individual folder access rights.
		/// </exception>
		public override void RemoveAccessRights (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("RemoveAccessRights is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support revoking individual folder access rights.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify. This overload throws before returning a task.
		/// </remarks>
		/// <param name="name">The identity whose rights are requested.</param>
		/// <param name="rights">The access rights in the request.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement revoking individual folder access rights.
		/// </exception>
		public override Task RemoveAccessRightsAsync (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("RemoveAccessRights is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support replacing an identity's folder access rights.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify.
		/// </remarks>
		/// <param name="name">The identity whose rights are requested.</param>
		/// <param name="rights">The access rights in the request.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement replacing an identity's folder access rights.
		/// </exception>
		public override void SetAccessRights (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("SetAccessRights is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support replacing an identity's folder access rights.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify. This overload throws before returning a task.
		/// </remarks>
		/// <param name="name">The identity whose rights are requested.</param>
		/// <param name="rights">The access rights in the request.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement replacing an identity's folder access rights.
		/// </exception>
		public override Task SetAccessRightsAsync (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("SetAccessRights is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support removing an identity's folder access entry.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify.
		/// </remarks>
		/// <param name="name">The identity whose rights are requested.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement removing an identity's folder access entry.
		/// </exception>
		public override void RemoveAccess (string name, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("RemoveAccess is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support removing an identity's folder access entry.
		/// </summary>
		/// <remarks>
		/// The archive has no per-user folder access-control lists or rights to query or modify. This overload throws before returning a task.
		/// </remarks>
		/// <param name="name">The identity whose rights are requested.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement removing an identity's folder access entry.
		/// </exception>
		public override Task RemoveAccessAsync (string name, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("RemoveAccess is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support reading a folder quota.
		/// </summary>
		/// <remarks>
		/// The archive exposes no per-folder message or storage quotas.
		/// </remarks>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement reading a folder quota.
		/// </exception>
		public override FolderQuota GetQuota (CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetQuota is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support reading a folder quota.
		/// </summary>
		/// <remarks>
		/// The archive exposes no per-folder message or storage quotas. This overload throws before returning a task.
		/// </remarks>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement reading a folder quota.
		/// </exception>
		public override Task<FolderQuota> GetQuotaAsync (CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetQuota is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support setting a folder quota.
		/// </summary>
		/// <remarks>
		/// The archive has no per-folder quota settings to change.
		/// </remarks>
		/// <param name="messageLimit">The requested maximum message count, if any.</param>
		/// <param name="storageLimit">The requested maximum storage allowance, if any.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement setting a folder quota.
		/// </exception>
		public override FolderQuota SetQuota (long? messageLimit, long? storageLimit, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("SetQuota is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support setting a folder quota.
		/// </summary>
		/// <remarks>
		/// The archive has no per-folder quota settings to change. This overload throws before returning a task.
		/// </remarks>
		/// <param name="messageLimit">The requested maximum message count, if any.</param>
		/// <param name="storageLimit">The requested maximum storage allowance, if any.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement setting a folder quota.
		/// </exception>
		public override Task<FolderQuota> SetQuotaAsync (long? messageLimit, long? storageLimit, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("SetQuota is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support reading MailKit metadata tags.
		/// </summary>
		/// <remarks>
		/// The archive has no MailKit metadata-tag store; this is not a lookup of indexed MIME headers.
		/// </remarks>
		/// <param name="tag">The metadata tag to retrieve.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement reading MailKit metadata tags.
		/// </exception>
		public override string? GetMetadata (MetadataTag tag, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetMetadata is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support reading MailKit metadata tags.
		/// </summary>
		/// <remarks>
		/// The archive has no MailKit metadata-tag store; this is not a lookup of indexed MIME headers. This overload throws before returning a task.
		/// </remarks>
		/// <param name="tag">The metadata tag to retrieve.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement reading MailKit metadata tags.
		/// </exception>
		public override Task<string?> GetMetadataAsync (MetadataTag tag, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetMetadata is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support reading MailKit metadata tags.
		/// </summary>
		/// <remarks>
		/// The archive has no MailKit metadata-tag store; this is not a lookup of indexed MIME headers.
		/// </remarks>
		/// <param name="options">The requested metadata retrieval options.</param>
		/// <param name="tags">The metadata tags to retrieve.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement reading MailKit metadata tags.
		/// </exception>
		public override MetadataCollection GetMetadata (MetadataOptions options, IEnumerable<MetadataTag> tags, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetMetadata is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support reading MailKit metadata tags.
		/// </summary>
		/// <remarks>
		/// The archive has no MailKit metadata-tag store; this is not a lookup of indexed MIME headers. This overload throws before returning a task.
		/// </remarks>
		/// <param name="options">The requested metadata retrieval options.</param>
		/// <param name="tags">The metadata tags to retrieve.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement reading MailKit metadata tags.
		/// </exception>
		public override Task<MetadataCollection> GetMetadataAsync (MetadataOptions options, IEnumerable<MetadataTag> tags, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("GetMetadata is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support writing MailKit metadata tags.
		/// </summary>
		/// <remarks>
		/// The archive does not persist MailKit metadata tags.
		/// </remarks>
		/// <param name="metadata">The tag values to assign.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement writing MailKit metadata tags.
		/// </exception>
		public override void SetMetadata (MetadataCollection metadata, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("SetMetadata is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support writing MailKit metadata tags.
		/// </summary>
		/// <remarks>
		/// The archive does not persist MailKit metadata tags. This overload throws before returning a task.
		/// </remarks>
		/// <param name="metadata">The tag values to assign.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement writing MailKit metadata tags.
		/// </exception>
		public override Task SetMetadataAsync (MetadataCollection metadata, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("SetMetadata is not supported for this local archive operation.");
		}

		/// <summary>
		/// Removes folder memberships marked Deleted.
		/// </summary>
		/// <remarks>
		/// Removes memberships still marked Deleted in descending index order; the folder must be open read-write.
		/// </remarks>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task that completes when the operation finishes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open for writing.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// Expunge attempted to remove an Outbox membership without an unclaimed submission.
		/// </exception>
		public override Task ExpungeAsync (CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Expunge (cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Expunges the specified memberships that are still marked Deleted.
		/// </summary>
		/// <remarks>
		/// Only requested UIDs still marked Deleted are removed; expunge notifications use descending message indexes.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="request">Receives notifications for the selected expunges.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task that completes when the operation finishes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open for writing.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// Expunge attempted to remove an Outbox membership without an unclaimed submission.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A supplied UID is invalid or belongs to a different folder generation.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="uids"/> or <paramref name="request"/> is null.
		/// </exception>
		public override Task ExpungeAsync (IList<UniqueId> uids, IExpungeRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Expunge (uids, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Appends a batch of MIME messages to this folder.
		/// </summary>
		/// <remarks>
		/// Commits the entire batch in one transaction. Returned UIDs follow request order.
		/// </remarks>
		/// <param name="options">The MIME serialization settings.</param>
		/// <param name="requests">The append requests in destination UID assignment order.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The newly assigned UIDs in request order.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="options"/>, <paramref name="requests"/>, a batch entry, or its MIME message is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The destination folder no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The destination is the namespace root or Outbox, or its UID space is exhausted.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The destination is open read-only.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// A request specifies unsupported flags, keywords, annotations or byte-progress reporting.
		/// </exception>
		public override IList<UniqueId> Append (FormatOptions options, IList<IAppendRequest> requests, CancellationToken cancellationToken = default)
		{
			return WriteRequests (options, requests, this, null, cancellationToken);
		}

		/// <summary>
		/// Appends a batch of MIME messages to this folder.
		/// </summary>
		/// <remarks>
		/// Writes the batch in one archive transaction and assigns destination UIDs in request order.
		/// </remarks>
		/// <param name="options">The MIME serialization settings.</param>
		/// <param name="requests">The append requests in destination UID assignment order.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the newly assigned UIDs in request order.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="options"/>, <paramref name="requests"/>, a batch entry, or its MIME message is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The destination folder no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The destination is the namespace root or Outbox, or its UID space is exhausted.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The destination is open read-only.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// A request specifies unsupported flags, keywords, annotations or byte-progress reporting.
		/// </exception>
		public override Task<IList<UniqueId>> AppendAsync (FormatOptions options, IList<IAppendRequest> requests, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Append (options, requests, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Replaces a selected membership with a newly serialized message.
		/// </summary>
		/// <remarks>
		/// Replaces only the selected membership and assigns a new UID in the destination.
		/// Copies of the original in other folders are not affected.
		/// </remarks>
		/// <param name="options">The MIME serialization settings.</param>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="request">The replacement message, flags, internal date and optional destination.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The replacement's UID in its destination folder.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The source is not open read-write or the destination is open read-only.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// No membership has the specified UID.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination is not in this store, or a UID is invalid for this folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="options"/>, <paramref name="request"/>, or its MIME message is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The destination folder no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The operation involves the Outbox, targets the namespace root, or exhausts destination UIDs.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// A request specifies unsupported flags, keywords, annotations or byte-progress reporting.
		/// </exception>
		public override UniqueId? Replace (FormatOptions options, UniqueId uid, IReplaceRequest request, CancellationToken cancellationToken = default)
		{
			RequireOpen (true, cancellationToken);

			return ReplaceSelected (options, new Selection (this, new[] { uid }, cancellationToken), request, cancellationToken);
		}

		/// <summary>
		/// Replaces a selected membership with a newly serialized message.
		/// </summary>
		/// <remarks>
		/// The replacement gets a new destination UID; other memberships of the original message are unchanged.
		/// </remarks>
		/// <param name="options">The MIME serialization settings.</param>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="request">The replacement message, flags, internal date and optional destination.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the replacement's UID in its destination folder.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The source is not open read-write or the destination is open read-only.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// No membership has the specified UID.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination is not in this store, or a UID is invalid for this folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="options"/>, <paramref name="request"/>, or its MIME message is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The destination folder no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The operation involves the Outbox, targets the namespace root, or exhausts destination UIDs.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// A request specifies unsupported flags, keywords, annotations or byte-progress reporting.
		/// </exception>
		public override Task<UniqueId?> ReplaceAsync (FormatOptions options, UniqueId uid, IReplaceRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Replace (options, uid, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Replaces a selected membership with a newly serialized message.
		/// </summary>
		/// <remarks>
		/// The replacement gets a new destination UID; other memberships of the original message are unchanged.
		/// </remarks>
		/// <param name="options">The MIME serialization settings.</param>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="request">The replacement message, flags, internal date and optional destination.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The replacement's UID in its destination folder.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The source is not open read-write or the destination is open read-only.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="options"/>, <paramref name="request"/>, or its MIME message is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination is not in this store.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The destination folder no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The operation involves the Outbox, targets the namespace root, or exhausts destination UIDs.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// A request specifies unsupported flags, keywords, annotations or byte-progress reporting.
		/// </exception>
		public override UniqueId? Replace (FormatOptions options, int index, IReplaceRequest request, CancellationToken cancellationToken = default)
		{
			RequireOpen (true, cancellationToken);

			return ReplaceSelected (options, new Selection (this, new[] { index }, cancellationToken), request, cancellationToken);
		}

		/// <summary>
		/// Replaces a selected membership with a newly serialized message.
		/// </summary>
		/// <remarks>
		/// The replacement gets a new destination UID; other memberships of the original message are unchanged.
		/// </remarks>
		/// <param name="options">The MIME serialization settings.</param>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="request">The replacement message, flags, internal date and optional destination.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the replacement's UID in its destination folder.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The source is not open read-write or the destination is open read-only.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="options"/>, <paramref name="request"/>, or its MIME message is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination is not in this store.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The destination folder no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The operation involves the Outbox, targets the namespace root, or exhausts destination UIDs.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// A request specifies unsupported flags, keywords, annotations or byte-progress reporting.
		/// </exception>
		public override Task<UniqueId?> ReplaceAsync (FormatOptions options, int index, IReplaceRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Replace (options, index, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Creates destination memberships for the selected messages.
		/// </summary>
		/// <remarks>
		/// Copies membership flags into a new destination UID without duplicating the MIME file.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="request">The destination folder and callbacks for the copy.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is a map from each copied source UID to its new destination UID.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The source is not open or the destination is open read-only.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination is not in this store, or a UID is invalid for this folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="uids"/>, <paramref name="request"/>, or its destination is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The destination folder no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The destination is the namespace root or Outbox, or its UID space is exhausted.
		/// </exception>
		public override Task<UniqueIdMap> CopyToAsync (IList<UniqueId> uids, ICopyRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => CopyTo (uids, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Transfers selected memberships to a different local folder.
		/// </summary>
		/// <remarks>
		/// Assigns a new destination UID and removes the source membership in the same archive transaction.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="request">The destination folder and callbacks for the move.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is a map from each moved source UID to its new destination UID.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The source is not open read-write or the destination is open read-only.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination is not in this store, or a UID is invalid for this folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="uids"/>, <paramref name="request"/>, or its destination is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The destination folder no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The operation involves the Outbox, targets the namespace root or source folder, or exhausts destination UIDs.
		/// </exception>
		public override Task<UniqueIdMap> MoveToAsync (IList<UniqueId> uids, IMoveRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => MoveTo (uids, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Creates destination memberships for the selected messages.
		/// </summary>
		/// <remarks>
		/// Copies membership flags into a new destination UID without duplicating the MIME file.
		/// </remarks>
		/// <param name="indexes">The zero-based positions of the selected folder memberships.</param>
		/// <param name="request">The destination folder and callbacks for the copy.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task that completes when the operation finishes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The source is not open or the destination is open read-only.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="indexes"/>, <paramref name="request"/>, or its destination is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination is not in this store.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The destination folder no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The destination is the namespace root or Outbox, or its UID space is exhausted.
		/// </exception>
		public override Task CopyToAsync (IList<int> indexes, ICopyRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => CopyTo (indexes, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Transfers selected memberships to a different local folder.
		/// </summary>
		/// <remarks>
		/// Assigns a new destination UID and removes the source membership in the same archive transaction.
		/// </remarks>
		/// <param name="indexes">The zero-based positions of the selected folder memberships.</param>
		/// <param name="request">The destination folder and callbacks for the move.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task that completes when the operation finishes.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The source is not open read-write or the destination is open read-only.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="indexes"/>, <paramref name="request"/>, or its destination is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination is not in this store.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The destination folder no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The operation involves the Outbox, targets the namespace root or source folder, or exhausts destination UIDs.
		/// </exception>
		public override Task MoveToAsync (IList<int> indexes, IMoveRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => MoveTo (indexes, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// The local archive does not support fetching headers of an individual MIME part.
		/// </summary>
		/// <remarks>
		/// Only top-level message headers are available directly. Load the full MIME message to inspect headers on a part.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="part">The MIME body part requested by the caller.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching headers of an individual MIME part.
		/// </exception>
		public override HeaderList GetHeaders (UniqueId uid, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetHeaders is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching headers of an individual MIME part.
		/// </summary>
		/// <remarks>
		/// Only top-level message headers are available directly. Load the full MIME message to inspect headers on a part. This overload throws before returning a task.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="part">The MIME body part requested by the caller.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching headers of an individual MIME part.
		/// </exception>
		public override Task<HeaderList> GetHeadersAsync (UniqueId uid, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetHeaders is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching headers of an individual MIME part.
		/// </summary>
		/// <remarks>
		/// Only top-level message headers are available directly. Load the full MIME message to inspect headers on a part.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="part">The MIME body part requested by the caller.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching headers of an individual MIME part.
		/// </exception>
		public override HeaderList GetHeaders (int index, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetHeaders is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching headers of an individual MIME part.
		/// </summary>
		/// <remarks>
		/// Only top-level message headers are available directly. Load the full MIME message to inspect headers on a part. This overload throws before returning a task.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="part">The MIME body part requested by the caller.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching headers of an individual MIME part.
		/// </exception>
		public override Task<HeaderList> GetHeadersAsync (int index, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetHeaders is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching an individual MIME part.
		/// </summary>
		/// <remarks>
		/// The archive exposes the complete MIME message rather than individually addressed body parts.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="part">The MIME body part requested by the caller.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching an individual MIME part.
		/// </exception>
		public override MimeEntity GetBodyPart (UniqueId uid, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetBodyPart is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching an individual MIME part.
		/// </summary>
		/// <remarks>
		/// The archive exposes the complete MIME message rather than individually addressed body parts. This overload throws before returning a task.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="part">The MIME body part requested by the caller.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching an individual MIME part.
		/// </exception>
		public override Task<MimeEntity> GetBodyPartAsync (UniqueId uid, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetBodyPart is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching an individual MIME part.
		/// </summary>
		/// <remarks>
		/// The archive exposes the complete MIME message rather than individually addressed body parts.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="part">The MIME body part requested by the caller.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching an individual MIME part.
		/// </exception>
		public override MimeEntity GetBodyPart (int index, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetBodyPart is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching an individual MIME part.
		/// </summary>
		/// <remarks>
		/// The archive exposes the complete MIME message rather than individually addressed body parts. This overload throws before returning a task.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="part">The MIME body part requested by the caller.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching an individual MIME part.
		/// </exception>
		public override Task<MimeEntity> GetBodyPartAsync (int index, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetBodyPart is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching a byte range from the stored message.
		/// </summary>
		/// <remarks>
		/// Byte-range reads are not implemented. Open the whole-message stream to read the stored MIME bytes.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="offset">The starting byte offset within the requested content.</param>
		/// <param name="count">The requested number of bytes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching a byte range from the stored message.
		/// </exception>
		public override Stream GetStream (UniqueId uid, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetStream is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching a byte range from the stored message.
		/// </summary>
		/// <remarks>
		/// Byte-range reads are not implemented. Open the whole-message stream to read the stored MIME bytes. This overload throws before returning a task.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="offset">The starting byte offset within the requested content.</param>
		/// <param name="count">The requested number of bytes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching a byte range from the stored message.
		/// </exception>
		public override Task<Stream> GetStreamAsync (UniqueId uid, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetStream is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching a byte range from the stored message.
		/// </summary>
		/// <remarks>
		/// Byte-range reads are not implemented. Open the whole-message stream to read the stored MIME bytes.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="offset">The starting byte offset within the requested content.</param>
		/// <param name="count">The requested number of bytes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching a byte range from the stored message.
		/// </exception>
		public override Stream GetStream (int index, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetStream is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching a byte range from the stored message.
		/// </summary>
		/// <remarks>
		/// Byte-range reads are not implemented. Open the whole-message stream to read the stored MIME bytes. This overload throws before returning a task.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="offset">The starting byte offset within the requested content.</param>
		/// <param name="count">The requested number of bytes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching a byte range from the stored message.
		/// </exception>
		public override Task<Stream> GetStreamAsync (int index, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetStream is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching a byte range from the stored message.
		/// </summary>
		/// <remarks>
		/// Byte-range reads are not implemented. Open the whole-message stream to read the stored MIME bytes.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="section">The requested MIME section; use an empty string for the whole message.</param>
		/// <param name="offset">The starting byte offset within the requested content.</param>
		/// <param name="count">The requested number of bytes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching a byte range from the stored message.
		/// </exception>
		public override Stream GetStream (UniqueId uid, string section, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetStream is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching a byte range from the stored message.
		/// </summary>
		/// <remarks>
		/// Byte-range reads are not implemented. Open the whole-message stream to read the stored MIME bytes. This overload throws before returning a task.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="section">The requested MIME section; use an empty string for the whole message.</param>
		/// <param name="offset">The starting byte offset within the requested content.</param>
		/// <param name="count">The requested number of bytes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching a byte range from the stored message.
		/// </exception>
		public override Task<Stream> GetStreamAsync (UniqueId uid, string section, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetStream is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching a byte range from the stored message.
		/// </summary>
		/// <remarks>
		/// Byte-range reads are not implemented. Open the whole-message stream to read the stored MIME bytes.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="section">The requested MIME section; use an empty string for the whole message.</param>
		/// <param name="offset">The starting byte offset within the requested content.</param>
		/// <param name="count">The requested number of bytes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching a byte range from the stored message.
		/// </exception>
		public override Stream GetStream (int index, string section, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetStream is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support fetching a byte range from the stored message.
		/// </summary>
		/// <remarks>
		/// Byte-range reads are not implemented. Open the whole-message stream to read the stored MIME bytes. This overload throws before returning a task.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="section">The requested MIME section; use an empty string for the whole message.</param>
		/// <param name="offset">The starting byte offset within the requested content.</param>
		/// <param name="count">The requested number of bytes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <param name="progress">The optional transfer progress reporter.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement fetching a byte range from the stored message.
		/// </exception>
		public override Task<Stream> GetStreamAsync (int index, string section, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			throw new NotSupportedException ("GetStream is not supported for this local archive operation.");
		}

		/// <summary>
		/// Applies a flag change to the selected memberships.
		/// </summary>
		/// <remarks>
		/// Only unconditional changes to Seen, Deleted, Flagged and Answered are persisted, and only on the selected folder memberships.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="request">The flag update and notification preferences.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is an empty list, since conditional flag updates are not supported.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open for writing.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A supplied UID is invalid or belongs to a different folder generation.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="uids"/> or <paramref name="request"/> is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The request includes unsupported flags, keywords or a change sequence.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The flag action is unsupported.
		/// </exception>
		public override Task<IList<UniqueId>> StoreAsync (IList<UniqueId> uids, IStoreFlagsRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Store (uids, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Applies a flag change to the selected memberships.
		/// </summary>
		/// <remarks>
		/// Only unconditional changes to Seen, Deleted, Flagged and Answered are persisted, and only on the selected folder memberships.
		/// </remarks>
		/// <param name="indexes">The zero-based positions of the selected folder memberships.</param>
		/// <param name="request">The flag update and notification preferences.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is an empty list, since conditional flag updates are not supported.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open for writing.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The flag action is unsupported, or a selected index is outside the current folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="indexes"/> or <paramref name="request"/> is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The request includes unsupported flags, keywords or a change sequence.
		/// </exception>
		public override Task<IList<int>> StoreAsync (IList<int> indexes, IStoreFlagsRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Store (indexes, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// The local archive does not support updating message labels.
		/// </summary>
		/// <remarks>
		/// The archive stores Seen, Deleted, Flagged and Answered flags on memberships, but has no message-label collection.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="request">The requested label changes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement updating message labels.
		/// </exception>
		public override IList<UniqueId> Store (IList<UniqueId> uids, IStoreLabelsRequest request, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Store is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support updating message labels.
		/// </summary>
		/// <remarks>
		/// The archive stores Seen, Deleted, Flagged and Answered flags on memberships, but has no message-label collection. This overload throws before returning a task.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="request">The requested label changes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement updating message labels.
		/// </exception>
		public override Task<IList<UniqueId>> StoreAsync (IList<UniqueId> uids, IStoreLabelsRequest request, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Store is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support updating message labels.
		/// </summary>
		/// <remarks>
		/// The archive stores Seen, Deleted, Flagged and Answered flags on memberships, but has no message-label collection.
		/// </remarks>
		/// <param name="indexes">The zero-based positions of the selected folder memberships.</param>
		/// <param name="request">The requested label changes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement updating message labels.
		/// </exception>
		public override IList<int> Store (IList<int> indexes, IStoreLabelsRequest request, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Store is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support updating message labels.
		/// </summary>
		/// <remarks>
		/// The archive stores Seen, Deleted, Flagged and Answered flags on memberships, but has no message-label collection. This overload throws before returning a task.
		/// </remarks>
		/// <param name="indexes">The zero-based positions of the selected folder memberships.</param>
		/// <param name="request">The requested label changes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement updating message labels.
		/// </exception>
		public override Task<IList<int>> StoreAsync (IList<int> indexes, IStoreLabelsRequest request, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Store is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support updating message annotations.
		/// </summary>
		/// <remarks>
		/// The archive does not store MailKit annotations on messages or their folder memberships.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="request">The requested annotation changes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement updating message annotations.
		/// </exception>
		public override IList<UniqueId> Store (IList<UniqueId> uids, IStoreAnnotationsRequest request, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Store is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support updating message annotations.
		/// </summary>
		/// <remarks>
		/// The archive does not store MailKit annotations on messages or their folder memberships. This overload throws before returning a task.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="request">The requested annotation changes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement updating message annotations.
		/// </exception>
		public override Task<IList<UniqueId>> StoreAsync (IList<UniqueId> uids, IStoreAnnotationsRequest request, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Store is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support updating message annotations.
		/// </summary>
		/// <remarks>
		/// The archive does not store MailKit annotations on messages or their folder memberships.
		/// </remarks>
		/// <param name="indexes">The zero-based positions of the selected folder memberships.</param>
		/// <param name="request">The requested annotation changes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement updating message annotations.
		/// </exception>
		public override IList<int> Store (IList<int> indexes, IStoreAnnotationsRequest request, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Store is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support updating message annotations.
		/// </summary>
		/// <remarks>
		/// The archive does not store MailKit annotations on messages or their folder memberships. This overload throws before returning a task.
		/// </remarks>
		/// <param name="indexes">The zero-based positions of the selected folder memberships.</param>
		/// <param name="request">The requested annotation changes.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement updating message annotations.
		/// </exception>
		public override Task<IList<int>> StoreAsync (IList<int> indexes, IStoreAnnotationsRequest request, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Store is not supported for this local archive operation.");
		}

		/// <summary>
		/// Finds memberships matching a MailKit search expression.
		/// </summary>
		/// <remarks>
		/// The local MailKit query supports all messages, UID, seen/deleted state, subject and sender substrings, and Boolean combinations.
		/// </remarks>
		/// <param name="options">The UID results or aggregates to include.</param>
		/// <param name="query">The expression used to select folder memberships.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the match count and requested UID results, with listed UIDs in ascending order.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The query is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The query is too deeply nested or uses an unsupported term or result option.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A UID in the query is invalid for this folder.
		/// </exception>
		public override Task<SearchResults> SearchAsync (SearchOptions options, SearchQuery query, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Search (options, query, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Finds matching memberships and orders them by the supplied sort keys.
		/// </summary>
		/// <remarks>
		/// The local MailKit sort supports arrival, index, and size.
		/// </remarks>
		/// <param name="options">The UID results or aggregates to include.</param>
		/// <param name="query">The expression used to select folder memberships.</param>
		/// <param name="orderBy">The ordered sort keys and directions, most significant first.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the match count and requested UID results, with listed UIDs in the requested order.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The query or a required sort argument is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The query is too deeply nested or uses an unsupported term, result option or sort key.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A UID in the query is invalid for this folder, the sort order is empty, or a direction is invalid.
		/// </exception>
		public override Task<SearchResults> SortAsync (SearchOptions options, SearchQuery query, IList<OrderBy> orderBy, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Sort (options, query, orderBy, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// The local archive does not support building MailKit message threads.
		/// </summary>
		/// <remarks>
		/// The archive does not execute MailKit threading algorithms, even for a restricted UID set.
		/// </remarks>
		/// <param name="algorithm">The requested threading algorithm.</param>
		/// <param name="query">The expression used to select folder memberships.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement building MailKit message threads.
		/// </exception>
		public override IList<MessageThread> Thread (ThreadingAlgorithm algorithm, SearchQuery query, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Thread is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support building MailKit message threads.
		/// </summary>
		/// <remarks>
		/// The archive does not execute MailKit threading algorithms, even for a restricted UID set. This overload throws before returning a task.
		/// </remarks>
		/// <param name="algorithm">The requested threading algorithm.</param>
		/// <param name="query">The expression used to select folder memberships.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement building MailKit message threads.
		/// </exception>
		public override Task<IList<MessageThread>> ThreadAsync (ThreadingAlgorithm algorithm, SearchQuery query, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Thread is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support building MailKit message threads.
		/// </summary>
		/// <remarks>
		/// The archive does not execute MailKit threading algorithms, even for a restricted UID set.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="algorithm">The requested threading algorithm.</param>
		/// <param name="query">The expression used to select folder memberships.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No value is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement building MailKit message threads.
		/// </exception>
		public override IList<MessageThread> Thread (IList<UniqueId> uids, ThreadingAlgorithm algorithm, SearchQuery query, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Thread is not supported for this local archive operation.");
		}

		/// <summary>
		/// The local archive does not support building MailKit message threads.
		/// </summary>
		/// <remarks>
		/// The archive does not execute MailKit threading algorithms, even for a restricted UID set. This overload throws before returning a task.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="algorithm">The requested threading algorithm.</param>
		/// <param name="query">The expression used to select folder memberships.</param>
		/// <param name="cancellationToken">Unused because this operation is not supported.</param>
		/// <returns>No task is returned; this overload always throws.</returns>
		/// <exception cref="NotSupportedException">
		/// The local archive does not implement building MailKit message threads.
		/// </exception>
		public override Task<IList<MessageThread>> ThreadAsync (IList<UniqueId> uids, ThreadingAlgorithm algorithm, SearchQuery query, CancellationToken cancellationToken = default)
		{
			throw new NotSupportedException ("Thread is not supported for this local archive operation.");
		}
	}
}
