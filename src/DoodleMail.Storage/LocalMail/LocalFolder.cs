// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;

using MailKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Represents a folder in a local archive. One message can belong to several folders, each with its own UID and flags.
	/// </summary>
	/// <remarks>
	/// MailKit operations require a connected store; message reads require an open folder. Features without a local equivalent throw <see cref="NotSupportedException"/>.
	/// </remarks>
	public sealed partial class LocalFolder : MailFolder
	{
		readonly LocalStore store;

		/// <summary>
		/// Creates a MailKit handle for a local mailbox or namespace root.
		/// </summary>
		/// <remarks>
		/// Derives the escaped full path and folder attributes from the stored location. A zero ID represents the non-selectable namespace root.
		/// </remarks>
		/// <param name="store">The archive that owns the handle.</param>
		/// <param name="id">The persistent mailbox ID.</param>
		/// <param name="name">The unescaped folder name.</param>
		/// <param name="parentId">The stored parent ID, or null at the top level.</param>
		/// <param name="parent">The parent handle, or null for the namespace root.</param>
		/// <param name="validity">The UID validity associated with this folder generation.</param>
		internal LocalFolder (LocalStore store, long id, string name, long? parentId, LocalFolder? parent, uint validity)
			: base (MakePath (parent, name), '/', GetAttributes (id, name, parentId))
		{
			this.store = store;
			Id = id;
			base.Id = id == 0 ? null : id.ToString (CultureInfo.InvariantCulture);
			Name = name;
			ParentId = parentId;
			ParentFolder = parent;
			IsNamespace = id == 0;
			UidValidity = validity;
		}

		static FolderAttributes GetAttributes (long id, string name, long? parentId)
		{
			switch (id) {
			case 0:
				return FolderAttributes.NoSelect;
			case LocalMailbox.Inbox:
				return FolderAttributes.Subscribed | FolderAttributes.Inbox;
			case LocalMailbox.Drafts:
				return FolderAttributes.Subscribed | FolderAttributes.Drafts;
			case LocalMailbox.Sent:
				return FolderAttributes.Subscribed | FolderAttributes.Sent;
			default:
				if (parentId == null) {
					if (name.Equals (LocalMailbox.ArchiveName, StringComparison.OrdinalIgnoreCase))
						return FolderAttributes.Subscribed | FolderAttributes.Archive;
					if (name.Equals (LocalMailbox.JunkName, StringComparison.OrdinalIgnoreCase))
						return FolderAttributes.Subscribed | FolderAttributes.Junk;
					if (name.Equals (LocalMailbox.TrashName, StringComparison.OrdinalIgnoreCase))
						return FolderAttributes.Subscribed | FolderAttributes.Trash;
				}
				return FolderAttributes.Subscribed;
			}
		}

		static string MakePath (LocalFolder? parent, string name)
		{
			var segment = name.Replace ("%", "%25").Replace ("/", "%2F");

			return parent == null || parent.IsNamespace ? segment : parent.FullName + "/" + segment;
		}

		/// <summary>
		/// Gets the persistent numeric archive folder ID. The synthetic namespace root has ID zero.
		/// </summary>
		/// <remarks>
		/// Use this ID for local store lookups; it identifies a folder, not one of its message UIDs.
		/// </remarks>
		/// <value>The archive folder's numeric key, or zero for the namespace root.</value>
		public new long Id { get; }

		/// <summary>
		/// Gets the numeric parent folder ID, or null for top-level folders and the namespace root.
		/// </summary>
		/// <remarks>
		/// A top-level folder still has a synthetic parent in MailKit's folder hierarchy, despite having no stored parent ID.
		/// </remarks>
		/// <value>The parent folder's archive key, or null if it has no stored parent.</value>
		public long? ParentId { get; private set; }

		/// <summary>
		/// Updates the cached handle after a folder rename or move.
		/// </summary>
		/// <remarks>
		/// A changed name or parent recomputes the escaped path and raises the rename notification; unchanged locations are ignored.
		/// </remarks>
		/// <param name="parent">The new parent handle, including the namespace root for top-level folders.</param>
		/// <param name="name">The unescaped folder name.</param>
		internal void UpdateLocation (LocalFolder parent, string name)
		{
			if (ReferenceEquals (ParentFolder, parent) && Name == name)
				return;

			var oldName = FullName;

			ParentFolder = parent;
			ParentId = parent.IsNamespace ? null : parent.Id;
			Name = name;
			FullName = MakePath (parent, name);

			OnRenamed (oldName, FullName);
		}

		/// <summary>
		/// Updates this folder's full path after its parent is renamed.
		/// </summary>
		/// <remarks>
		/// Recomputes the escaped archive path from the current parent without changing this folder's ID.
		/// </remarks>
		protected override void OnParentFolderRenamed ()
		{
			FullName = MakePath ((LocalFolder?) ParentFolder, Name);
		}

		void RequireMutableFolder (CancellationToken cancellationToken)
		{
			store.RequireSession (cancellationToken);

			if (!Exists)
				throw new FolderNotFoundException (FullName);

			const FolderAttributes special = FolderAttributes.Inbox | FolderAttributes.Drafts | FolderAttributes.Sent |
				FolderAttributes.Archive | FolderAttributes.Junk | FolderAttributes.Trash;
			if (IsNamespace || Id == LocalMailbox.Outbox || (Attributes & special) != 0)
				throw new InvalidOperationException ("The namespace and built-in folders cannot be renamed or deleted.");
		}

		/// <summary>
		/// Invalidates a handle whose stored folder was removed.
		/// </summary>
		/// <remarks>
		/// Detaches the parent and ends any open session before notifying observers. Repeated invalidation does nothing.
		/// </remarks>
		internal void MarkDeleted ()
		{
			if (!Exists)
				return;

			Attributes |= FolderAttributes.NonExistent;
			ParentFolder = null;
			EndSession ();
			OnDeleted ();
		}

		/// <summary>
		/// Gets the current unread count from the archive.
		/// </summary>
		/// <remarks>
		/// Queries stored membership flags directly; it does not require opening the folder to refresh MailKit status.
		/// </remarks>
		/// <value>The number of unread memberships in this folder.</value>
		public int UnreadCount { get { return store.UnreadCount (Id); } }

		/// <summary>
		/// Opens a folder member's original MIME bytes without marking it read.
		/// </summary>
		/// <remarks>
		/// Use the stream to copy the message verbatim or pass it to a MimeKit parser. No reserialization is involved.
		/// </remarks>
		/// <param name="uid">The folder-local UID of the message.</param>
		/// <returns>A read-only stream that the caller must dispose.</returns>
		/// <exception cref="KeyNotFoundException">
		/// The folder does not contain this UID.
		/// </exception>
		public FileStream OpenMessage (long uid)
		{
			return store.OpenMembership (Id, uid);
		}

		/// <summary>
		/// Changes the read state of this membership without affecting other copies.
		/// </summary>
		/// <remarks>
		/// The archive's unread bit is the inverse of MailKit's <see cref="MessageFlags.Seen"/> flag.
		/// </remarks>
		/// <param name="uid">The folder-local UID of the message.</param>
		/// <param name="unread">True to mark the message unread; false to mark it read.</param>
		/// <exception cref="KeyNotFoundException">
		/// The folder does not contain this UID.
		/// </exception>
		public void SetUnread (long uid, bool unread)
		{
			store.SetUnread (Id, uid, unread);
		}

		/// <summary>
		/// Permanently removes this membership. The MIME file is reclaimed only after its last membership is removed.
		/// </summary>
		/// <remarks>
		/// Unlike marking a message <see cref="MessageFlags.Deleted"/>, this removes it without a later expunge.
		/// </remarks>
		/// <param name="uid">The folder-local UID of the message.</param>
		/// <exception cref="InvalidOperationException">
		/// The Outbox entry cannot be removed because it is not an unclaimed submission.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder does not contain this UID.
		/// </exception>
		public void Delete (long uid)
		{
			store.DeleteMembership (Id, uid);
		}

		/// <summary>
		/// Imports the original MIME bytes into this folder as an unread message.
		/// </summary>
		/// <remarks>
		/// The archive reads the MIME headers for indexing without rewriting the source bytes.
		/// </remarks>
		/// <exception cref="FolderNotFoundException">
		/// This folder is no longer stored or is the synthetic namespace root.
		/// </exception>
		/// <param name="source">A readable MIME stream positioned at the message. The caller retains ownership.</param>
		/// <returns>The new folder entry.</returns>
		/// <exception cref="InvalidOperationException">
		/// The destination is the Outbox; queue the message with a sending account instead.
		/// </exception>
		public ArchiveRow Import (Stream source)
		{
			if (Id == LocalMailbox.Outbox)
				throw new InvalidOperationException ("Queue outgoing messages with a sending account.");

			return store.Append (source, Id, null, null)!;
		}

		/// <summary>
		/// Collects folder UIDs matching a case-insensitive subject, sender, or body search. Empty text selects all entries.
		/// </summary>
		/// <remarks>
		/// Resolve the resulting UID snapshot with <see cref="ReadRows(ReadOnlySpan{long})"/>; memberships may disappear between calls.
		/// </remarks>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The sort field is unsupported.
		/// </exception>
		/// <param name="text">The case-insensitive text to match.</param>
		/// <param name="field">The primary sort key.</param>
		/// <param name="descending">True to return larger keys first.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The matching folder-local UIDs in sort order.</returns>
		public long[] Query (string text, MailSortField field, bool descending, CancellationToken cancellationToken)
		{
			return Query (text, field, descending, FolderFilter.All, cancellationToken);
		}

		/// <summary>
		/// Collects folder UIDs matching a membership filter and a case-insensitive subject, sender, or body search.
		/// </summary>
		/// <remarks>
		/// Flags belong to the folder membership, not the shared message. With empty text, the query reads
		/// only archive metadata. Resolve the UID snapshot with <see cref="ReadRows(ReadOnlySpan{long})"/>; memberships may
		/// disappear between calls.
		/// </remarks>
		/// <param name="text">The text to match, or an empty string for no text restriction.</param>
		/// <param name="field">The primary sort key.</param>
		/// <param name="descending">True to return larger keys first.</param>
		/// <param name="filter">The required membership state.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The matching folder-local UIDs in sort order.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The sort field or filter is unsupported.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		public long[] Query (string text, MailSortField field, bool descending, FolderFilter filter, CancellationToken cancellationToken)
		{
			return store.GetResultUids (Id, text, field, descending, filter, cancellationToken);
		}

		/// <summary>
		/// Collects folder UIDs matching a parsed search and the selected membership flags.
		/// </summary>
		/// <remarks>
		/// Account and folder terms match Local Folders and this folder's name or full path.
		/// A matching name in another folder does not include its memberships here.
		/// Uses indexed metadata when possible. Received dates use the local calendar day of the archive's
		/// internal date (import time if no internal date was supplied). Sent dates use the calendar day
		/// written in the Date header; missing or invalid dates do not match sent-date tests.
		/// Body tests and missing search metadata can require opening the MIME file without marking it read.
		/// Newly indexed headers and attachment details are shared across copies of the archived message.
		/// Resolve the resulting membership snapshot with <see cref="ReadRows(ReadOnlySpan{long})"/>.
		/// </remarks>
		/// <param name="plan">The predicates for messages with and without attachments.</param>
		/// <param name="field">The primary sort key.</param>
		/// <param name="descending">True to return larger keys first.</param>
		/// <param name="filter">The required membership state.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The matching folder-local UIDs in sort order.</returns>
		/// <exception cref="ArgumentNullException">
		/// The plan is null.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The plan requires server-defined fuzzy matching or native Gmail evaluation.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The sort field or filter is unsupported.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		public long[] Query (MailSearchPlan plan, MailSortField field, bool descending, FolderFilter filter, CancellationToken cancellationToken)
		{
			return store.GetResultUids (Id, ResolveScope (plan), field, descending, filter, cancellationToken);
		}

		/// <summary>
		/// Collects ordered membership UIDs and short excerpts from bodies examined by the search.
		/// </summary>
		/// <remarks>
		/// Excerpts are keyed by folder UID, not archive ID. A match decided from metadata alone
		/// does not cause an extra body read. No excerpts are persisted or returned on cancellation.
		/// </remarks>
		/// <param name="plan">The parsed search, including any account and folder restrictions.</param>
		/// <param name="field">The primary sort key.</param>
		/// <param name="descending">True to return larger keys first.</param>
		/// <param name="filter">The required membership state.</param>
		/// <param name="cancellationToken">Cancels the scan and MIME reads.</param>
		/// <returns>The same UIDs as a parsed query and the available plain-text excerpts.</returns>
		/// <exception cref="InvalidOperationException">
		/// The plan requires native Gmail or fuzzy matching.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The scan was canceled.
		/// </exception>
		public (long[] Uids, IReadOnlyDictionary<long, string> Snippets) QueryWithSnippets (MailSearchPlan plan, MailSortField field,
			bool descending, FolderFilter filter, CancellationToken cancellationToken)
		{
			var snippets = new Dictionary<long, string> ();
			var ids = store.GetResultUids (Id, ResolveScope (plan), field, descending, filter, cancellationToken, snippets);

			return (ids, snippets);
		}

		/// <summary>
		/// Reads the inventory and unexpanded message matches for a multi-folder conversation search.
		/// </summary>
		/// <remarks>
		/// The returned rows and matching folder-local UIDs come from the same SQLite snapshot.
		/// Resolve sending identities and split the conversation expression before calling this method.
		/// </remarks>
		public (List<ArchiveRow> Rows, HashSet<long>[] Matches) QueryConversation (
			IReadOnlyList<MailSearchPlan> conditions, MailSearchHighlights? highlights, CancellationToken token)
		{
			return store.QueryConversation (Id, conditions.Select (ResolveScope).ToArray (), highlights, token);
		}

		MailSearchPlan ResolveScope (MailSearchPlan plan)
		{
			ArgumentNullException.ThrowIfNull (plan);

			if (plan.RequiresScope) {
				var parts = new Stack<string> ();

				for (LocalFolder? folder = this; folder != null && !folder.IsNamespace; folder = folder.ParentFolder as LocalFolder)
					parts.Push (folder.Id == LocalMailbox.Inbox ? "Inbox" : folder.Name);

				plan = plan.ForAccount (null).ForFolder (Id == LocalMailbox.Inbox ? "Inbox" : Name, string.Join ("/", parts), FullName);
			}

			return plan;
		}

		/// <summary>
		/// Reads the entries for a batch of UIDs, omitting missing UIDs and collapsing duplicates.
		/// </summary>
		/// <remarks>
		/// Match returned rows by UID rather than by their list position.
		/// </remarks>
		/// <param name="uids">Up to 200 folder-local UIDs.</param>
		/// <returns>Existing rows, not necessarily in request order.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested window is outside the documented bounds.
		/// </exception>
		public List<ArchiveRow> ReadRows (ReadOnlySpan<long> uids)
		{
			return store.ReadResultRows (Id, uids);
		}

		/// <summary>
		/// Reads a search page with matching names from the archive's attachment index.
		/// </summary>
		/// <param name="uids">Up to 200 folder-local UIDs.</param>
		/// <param name="highlights">Terms resolved for this folder, or null for ordinary rows.</param>
		/// <returns>Existing memberships keyed by their UID, not necessarily in request order.</returns>
		public List<ArchiveRow> ReadRows (ReadOnlySpan<long> uids, MailSearchHighlights? highlights)
		{
			return store.ReadResultRows (Id, uids, highlights);
		}

		/// <summary>
		/// Adds a membership in the destination without duplicating the MIME file. Later flag changes are independent.
		/// </summary>
		/// <remarks>
		/// The source UID remains valid. Use the returned destination UID to address the copy.
		/// </remarks>
		/// <param name="uid">The folder-local UID of the message.</param>
		/// <param name="destination">A folder belonging to the same local store.</param>
		/// <returns>The new UID in the destination folder.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="destination"/> is null.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The source membership or destination folder does not exist.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination belongs to another store.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The destination is the Outbox.
		/// </exception>
		public long CopyTo (long uid, LocalFolder destination)
		{
			return FileTo (uid, destination, false);
		}

		/// <summary>
		/// Transfers a membership to another folder in a single transaction.
		/// </summary>
		/// <remarks>
		/// The destination gets its own UID and retains the original membership flags; the source UID no longer identifies a message.
		/// </remarks>
		/// <param name="uid">The folder-local UID of the message.</param>
		/// <param name="destination">A folder belonging to the same local store.</param>
		/// <returns>The new UID in the destination folder.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="destination"/> is null.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The source membership or destination folder does not exist.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The destination belongs to another store.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The source and destination are identical, or either folder is the Outbox.
		/// </exception>
		public long MoveTo (long uid, LocalFolder destination)
		{
			return FileTo (uid, destination, true);
		}

		long FileTo (long uid, LocalFolder destination, bool move)
		{
			ArgumentNullException.ThrowIfNull (destination);

			if (!ReferenceEquals (store, destination.store))
				throw new ArgumentException ("Select a destination from the same local store.", nameof (destination));

			return store.FileMessage (Id, uid, destination.Id, move);
		}

		/// <summary>
		/// Gets the synchronization object shared by this archive's folder handles.
		/// </summary>
		/// <remarks>
		/// Uses the same synchronization object as the store and its other folder handles.
		/// </remarks>
		/// <value>The store's folder-cache lock.</value>
		public override object SyncRoot { get { return store.SyncRoot; } }

		/// <summary>
		/// Gets whether the folder is open for access in the current session.
		/// </summary>
		/// <remarks>
		/// Both an assigned access mode and an active local store session are required.
		/// </remarks>
		/// <value>True when the store is connected and this handle has an access mode.</value>
		public override bool IsOpen { get { return Access != FolderAccess.None && store.IsConnected; } }

		/// <summary>
		/// Gets the threading algorithms advertised by the local store.
		/// </summary>
		/// <remarks>
		/// Shares the store collection; the archive does not implement MailKit threading queries.
		/// </remarks>
		/// <value>The store's initially empty set of threading algorithms.</value>
		public override HashSet<ThreadingAlgorithm> ThreadingAlgorithms { get { return store.ThreadingAlgorithms; } }

		/// <summary>
		/// Tests whether this archive implements a folder feature.
		/// </summary>
		/// <remarks>
		/// Only UTF-8 and sorting are advertised by the local folder.
		/// </remarks>
		/// <param name="feature">The MailKit capability to test.</param>
		/// <returns>True for UTF-8 and sorting; false for other features.</returns>
		public override bool Supports (FolderFeature feature)
		{
			return feature is FolderFeature.UTF8 or FolderFeature.Sorting;
		}

		/// <summary>
		/// Checks the local session and the folder access mode.
		/// </summary>
		/// <remarks>
		/// A read operation accepts either open mode; writes require read-write access.
		/// </remarks>
		/// <param name="write">True to require write access.</param>
		/// <param name="cancellationToken">A token checked before inspecting folder access.</param>
		/// <exception cref="ObjectDisposedException">
		/// The archive store has been disposed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open with sufficient access.
		/// </exception>
		internal void RequireOpen (bool write, CancellationToken cancellationToken)
		{
			store.RequireSession (cancellationToken);

			if (!IsOpen || write && Access != FolderAccess.ReadWrite)
				throw new FolderNotOpenException (FullName, write ? FolderAccess.ReadWrite : FolderAccess.ReadOnly);
		}

		/// <summary>
		/// Converts a local membership UID to its MailKit form.
		/// </summary>
		/// <remarks>
		/// Attaches this folder's UID validity; this conversion does not look up the membership.
		/// </remarks>
		/// <param name="id">The positive folder-local UID.</param>
		/// <returns>The UID qualified with this folder generation.</returns>
		/// <exception cref="OverflowException">
		/// The number is outside the unsigned 32-bit range.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// Zero is not a valid membership UID.
		/// </exception>
		internal UniqueId ToUid (long id)
		{
			return new UniqueId (UidValidity, checked ((uint) id));
		}

		/// <summary>
		/// Extracts a local membership number from a MailKit UID.
		/// </summary>
		/// <remarks>
		/// An unspecified validity is accepted, but an explicit validity must match this folder generation. No membership lookup is performed.
		/// </remarks>
		/// <param name="uid">A MailKit UID with matching or unspecified validity.</param>
		/// <returns>The numeric UID for local storage lookups.</returns>
		/// <exception cref="ArgumentException">
		/// The UID is invalid or belongs to a different folder generation.
		/// </exception>
		internal long ToLocalUid (UniqueId uid)
		{
			if (!uid.IsValid || (uid.Validity != 0 && uid.Validity != UidValidity))
				throw new ArgumentException ("Expected a UID from this folder generation.", nameof (uid));

			return uid.Id;
		}

		/// <summary>
		/// Refreshes the handle's UID and count snapshot from storage.
		/// </summary>
		/// <remarks>
		/// Sets the next UID to null when its counter exceeds the MailKit UID range; also refreshes the first unread position.
		/// </remarks>
		/// <exception cref="KeyNotFoundException">
		/// No stored mailbox has this ID.
		/// </exception>
		internal void RefreshStatus ()
		{
			var (next, count, unread, firstUnread) = store.ReadStatus (Id);

			UidNext = next <= uint.MaxValue ? ToUid (next) : null;
			Count = count;
			Unread = unread;
			FirstUnread = firstUnread;
		}

		/// <summary>
		/// Opens a local message folder with the requested access.
		/// </summary>
		/// <remarks>
		/// Refreshes local counts and accepts Seen, Deleted, Flagged and Answered flags; only a read-write open makes these flags permanent.
		/// </remarks>
		/// <param name="access">The requested folder access mode.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The access mode granted to the caller.</returns>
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
		public override FolderAccess Open (FolderAccess access, CancellationToken cancellationToken = default)
		{
			store.RequireSession (cancellationToken);

			if (access is not (FolderAccess.ReadOnly or FolderAccess.ReadWrite))
				throw new ArgumentOutOfRangeException (nameof (access));

			if (!Exists)
				throw new FolderNotFoundException (FullName);

			if (!CanOpen)
				throw new InvalidOperationException ("The namespace root is not a message folder.");

			RefreshStatus ();

			if (Access != access) {
				Access = access;
				AcceptedFlags = LocalFlags;
				PermanentFlags = access == FolderAccess.ReadWrite ? AcceptedFlags : MessageFlags.None;
				OnOpened ();
			}

			return access;
		}

		/// <summary>
		/// Closes the folder, optionally removing messages marked Deleted first.
		/// </summary>
		/// <remarks>
		/// Expunges marked memberships only when requested and the folder was opened read-write.
		/// </remarks>
		/// <param name="expunge">True to expunge marked messages before closing a read-write folder.</param>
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
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// Expunge attempted to remove an Outbox membership without an unclaimed submission.
		/// </exception>
		public override void Close (bool expunge = false, CancellationToken cancellationToken = default)
		{
			RequireOpen (false, cancellationToken);

			if (expunge && Access == FolderAccess.ReadWrite)
				Expunge (cancellationToken);

			OnClosed ();
		}

		/// <summary>
		/// Removes folder memberships marked Deleted.
		/// </summary>
		/// <remarks>
		/// Removes memberships still marked Deleted in descending index order; the folder must be open read-write.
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
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open for writing.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// Expunge attempted to remove an Outbox membership without an unclaimed submission.
		/// </exception>
		public override void Expunge (CancellationToken cancellationToken = default)
		{
			RequireOpen (true, cancellationToken);

			ExpungeDeleted (null, null, cancellationToken);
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
		public override void Expunge (IList<UniqueId> uids, IExpungeRequest request, CancellationToken cancellationToken = default)
		{
			RequireOpen (true, cancellationToken);
			ArgumentNullException.ThrowIfNull (uids);
			ArgumentNullException.ThrowIfNull (request);

			ExpungeDeleted (UidFilter (uids, cancellationToken).Matches, request, cancellationToken);
		}

		void ExpungeDeleted (Func<long, bool>? filter, IExpungeRequest? request, CancellationToken cancellationToken)
		{
			foreach (var (uid, index) in store.DeletedMemberships (Id)) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (filter != null && !filter (uid))
					continue;

				var subset = new[] { ToUid (uid) };
				request?.OnStarted (this, subset);

				if (store.DeleteMembership (Id, uid, true)) {
					RefreshStatus ();
					OnMessageExpunged (new MessageEventArgs (index));
					OnCountChanged ();
					request?.OnCompleted (this, subset);
				} else {
					request?.OnCompleted (this, Array.Empty<UniqueId> ());
				}
			}
		}

		/// <summary>
		/// Closes the handle if it has an active folder access mode.
		/// </summary>
		/// <remarks>
		/// Does not expunge messages or change any persisted membership flags.
		/// </remarks>
		internal void EndSession ()
		{
			if (Access != FolderAccess.None)
				OnClosed ();
		}

		/// <summary>
		/// Loads the requested mailbox status from local storage.
		/// </summary>
		/// <remarks>
		/// Reads a fresh local status snapshot. The namespace root and unsupported status items are rejected.
		/// </remarks>
		/// <param name="items">The status fields to refresh.</param>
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
		/// <exception cref="NotSupportedException">
		/// The folder is the namespace root or the request includes unsupported status fields.
		/// </exception>
		public override void Status (StatusItems items, CancellationToken cancellationToken = default)
		{
			store.RequireSession (cancellationToken);

			const StatusItems supported = StatusItems.UidNext | StatusItems.Count | StatusItems.Unread | StatusItems.UidValidity | StatusItems.MailboxId;

			if (IsNamespace || (items & ~supported) != 0)
				throw new NotSupportedException ("Unsupported local folder status.");

			RefreshStatus ();
		}

		/// <summary>
		/// Refreshes the status of an open local folder.
		/// </summary>
		/// <remarks>
		/// Refreshes counts and UID status from the archive; the folder must already be open.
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
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open.
		/// </exception>
		public override void Check (CancellationToken cancellationToken = default)
		{
			RequireOpen (false, cancellationToken);

			RefreshStatus ();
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
		/// <returns>The newly created local folder.</returns>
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
		public override IMailFolder? Create (string name, bool isMessageFolder, CancellationToken cancellationToken = default)
		{
			store.RequireSession (cancellationToken);

			if (!isMessageFolder)
				throw new NotSupportedException ("Local folders store both messages and subfolders.");

			return store.CreateFolder (name, IsNamespace ? null : Id);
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
		/// <returns>The immediate children of this folder.</returns>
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
		public override IList<IMailFolder> GetSubfolders (StatusItems items, bool subscribedOnly = false,
			CancellationToken cancellationToken = default)
		{
			store.RequireSession (cancellationToken);

			var folders = new List<IMailFolder> ();

			foreach (var child in store.GetFolders ().Where (f => ReferenceEquals (f.ParentFolder, this))) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (items != StatusItems.None)
					child.Status (items, cancellationToken);

				folders.Add (child);
			}

			return folders;
		}

		/// <summary>
		/// Finds a direct child by name.
		/// </summary>
		/// <remarks>
		/// Matches an immediate child by its unescaped name using an ordinal case-insensitive comparison.
		/// </remarks>
		/// <param name="name">The unescaped folder name.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The matching child folder.</returns>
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
		public override IMailFolder GetSubfolder (string name, CancellationToken cancellationToken = default)
		{
			ArgumentException.ThrowIfNullOrEmpty (name);

			return GetSubfolders (StatusItems.None, false, cancellationToken).FirstOrDefault (f => f.Name.Equals (name, StringComparison.OrdinalIgnoreCase))
				?? throw new FolderNotFoundException (name);
		}
	}
}
