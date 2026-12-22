// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Search;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace DoodleMail.Storage {
	public sealed partial class LocalFolder
	{
		const MessageFlags LocalFlags = MessageFlags.Seen | MessageFlags.Deleted | MessageFlags.Flagged | MessageFlags.Answered;

		void RefreshAfterMutation (Action? notifyMessages = null)
		{
			var count = Count;
			var next = UidNext;
			var unread = Unread;
			var deleted = DeletedCount;

			RefreshStatus ();
			notifyMessages?.Invoke ();

			if (!IsOpen)
				return;

			if (next != UidNext)
				OnUidNextChanged ();
			if (count != Count)
				OnCountChanged ();
			if (unread != Unread)
				OnUnreadChanged ();
			if (deleted != DeletedCount)
				OnDeletedCountChanged ();
		}

		static void CheckTransfer (ITransferProgress? progress)
		{
			if (progress != null)
				throw new NotSupportedException ("Local transfers do not report byte progress.");
		}

		/// <summary>
		/// Opens the original MIME bytes for one folder membership.
		/// </summary>
		/// <remarks>
		/// Only the complete raw MIME stream is supported; reading does not mark the message as seen.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="section">The requested MIME section; use an empty string for the whole message.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>A read-only file stream that the caller must dispose.</returns>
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
		/// The section is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The section is nonempty or a progress reporter was supplied.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// No membership has the specified UID.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A supplied UID is invalid or belongs to a different folder generation.
		/// </exception>
		public override Stream GetStream (UniqueId uid, string section, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			RequireOpen (false, cancellationToken);
			ArgumentNullException.ThrowIfNull (section);

			if (section.Length != 0)
				throw new NotSupportedException ("Only the complete raw message is supported.");

			CheckTransfer (progress);

			try {
				return store.OpenMembership (Id, ToLocalUid (uid));
			} catch (KeyNotFoundException ex) {
				throw new MessageNotFoundException ("Unknown local message.", ex);
			}
		}

		/// <summary>
		/// Opens the original MIME bytes for one folder membership.
		/// </summary>
		/// <remarks>
		/// Only the complete raw MIME stream is supported; reading does not mark the message as seen.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="section">The requested MIME section; use an empty string for the whole message.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>A read-only file stream that the caller must dispose.</returns>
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
		/// The section is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The section is nonempty or a progress reporter was supplied.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		public override Stream GetStream (int index, string section, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			RequireOpen (false, cancellationToken);
			ArgumentNullException.ThrowIfNull (section);

			if (section.Length != 0)
				throw new NotSupportedException ("Only the complete raw message is supported.");

			CheckTransfer (progress);

			return store.OpenAtIndex (Id, index);
		}

		/// <summary>
		/// Opens the original MIME bytes for one folder membership.
		/// </summary>
		/// <remarks>
		/// Only the complete raw MIME stream is supported; reading does not mark the message as seen.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="section">The requested MIME section; use an empty string for the whole message.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>A task whose result is a read-only file stream that the caller must dispose.</returns>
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
		/// The section is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The section is nonempty or a progress reporter was supplied.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// No membership has the specified UID.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A supplied UID is invalid or belongs to a different folder generation.
		/// </exception>
		public override Task<Stream> GetStreamAsync (UniqueId uid, string section, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			return Task.Run (() => GetStream (uid, section, cancellationToken, progress), cancellationToken);
		}

		/// <summary>
		/// Opens the original MIME bytes for one folder membership.
		/// </summary>
		/// <remarks>
		/// Only the complete raw MIME stream is supported; reading does not mark the message as seen.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="section">The requested MIME section; use an empty string for the whole message.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>A task whose result is a read-only file stream that the caller must dispose.</returns>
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
		/// The section is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The section is nonempty or a progress reporter was supplied.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		public override Task<Stream> GetStreamAsync (int index, string section, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			return Task.Run (() => GetStream (index, section, cancellationToken, progress), cancellationToken);
		}

		/// <summary>
		/// Parses the stored MIME message for one folder membership.
		/// </summary>
		/// <remarks>
		/// Loads the MIME content into memory so the returned message remains usable after the archive stream closes. Use the raw stream instead when copying bytes without parsing.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>The in-memory message; the caller is responsible for disposing it.</returns>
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
		/// <exception cref="NotSupportedException">
		/// A byte-progress reporter was supplied.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// No membership has the specified UID.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A supplied UID is invalid or belongs to a different folder generation.
		/// </exception>
		public override MimeMessage GetMessage (UniqueId uid, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			using var file = GetStream (uid, "", cancellationToken, progress);

			return MimeMessage.Load (file, MimeContentStorage.Memory, cancellationToken);
		}

		/// <summary>
		/// Parses the stored MIME message for one folder membership.
		/// </summary>
		/// <remarks>
		/// The zero-based MailKit index is resolved at read time. The returned message owns its in-memory MIME content independently of the archive file.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>The in-memory message; the caller is responsible for disposing it.</returns>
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
		/// <exception cref="NotSupportedException">
		/// A byte-progress reporter was supplied.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		public override MimeMessage GetMessage (int index, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			using var file = GetStream (index, "", cancellationToken, progress);

			return MimeMessage.Load (file, MimeContentStorage.Memory, cancellationToken);
		}

		/// <summary>
		/// Reads the top-level MIME headers for one folder membership.
		/// </summary>
		/// <remarks>
		/// Reads top-level headers from the stored MIME file without setting Seen.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>The parsed headers in message order.</returns>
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
		/// <exception cref="NotSupportedException">
		/// A byte-progress reporter was supplied.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// No membership has the specified UID.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A supplied UID is invalid or belongs to a different folder generation.
		/// </exception>
		public override HeaderList GetHeaders (UniqueId uid, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			using var file = GetStream (uid, "", cancellationToken, progress);

			return HeaderList.Load (file, cancellationToken);
		}

		/// <summary>
		/// Reads the top-level MIME headers for one folder membership.
		/// </summary>
		/// <remarks>
		/// Reads top-level headers from the stored MIME file without setting Seen.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>The parsed headers in message order.</returns>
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
		/// <exception cref="NotSupportedException">
		/// A byte-progress reporter was supplied.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		public override HeaderList GetHeaders (int index, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			using var file = GetStream (index, "", cancellationToken, progress);

			return HeaderList.Load (file, cancellationToken);
		}

		/// <summary>
		/// Parses the stored MIME message for one folder membership.
		/// </summary>
		/// <remarks>
		/// Loads the stored MIME content into memory so the returned message does not depend on an open archive stream.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>A task whose result is the in-memory message; the caller is responsible for disposing it.</returns>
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
		/// <exception cref="NotSupportedException">
		/// A byte-progress reporter was supplied.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// No membership has the specified UID.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A supplied UID is invalid or belongs to a different folder generation.
		/// </exception>
		public override Task<MimeMessage> GetMessageAsync (UniqueId uid, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			return Task.Run (() => GetMessage (uid, cancellationToken, progress), cancellationToken);
		}

		/// <summary>
		/// Parses the stored MIME message for one folder membership.
		/// </summary>
		/// <remarks>
		/// Loads the stored MIME content into memory so the returned message does not depend on an open archive stream.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>A task whose result is the in-memory message; the caller is responsible for disposing it.</returns>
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
		/// <exception cref="NotSupportedException">
		/// A byte-progress reporter was supplied.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		public override Task<MimeMessage> GetMessageAsync (int index, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			return Task.Run (() => GetMessage (index, cancellationToken, progress), cancellationToken);
		}

		/// <summary>
		/// Reads the top-level MIME headers for one folder membership.
		/// </summary>
		/// <remarks>
		/// Reads top-level headers from the stored MIME file without setting Seen.
		/// </remarks>
		/// <param name="uid">The folder-local UID, with matching or unspecified validity.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>A task whose result is the parsed headers in message order.</returns>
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
		/// <exception cref="NotSupportedException">
		/// A byte-progress reporter was supplied.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// No membership has the specified UID.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A supplied UID is invalid or belongs to a different folder generation.
		/// </exception>
		public override Task<HeaderList> GetHeadersAsync (UniqueId uid, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			return Task.Run (() => GetHeaders (uid, cancellationToken, progress), cancellationToken);
		}

		/// <summary>
		/// Reads the top-level MIME headers for one folder membership.
		/// </summary>
		/// <remarks>
		/// Reads top-level headers from the stored MIME file without setting Seen.
		/// </remarks>
		/// <param name="index">The zero-based message position in ascending folder UID order.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <param name="progress">An optional byte-progress reporter; local reads require null.</param>
		/// <returns>A task whose result is the parsed headers in message order.</returns>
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
		/// <exception cref="NotSupportedException">
		/// A byte-progress reporter was supplied.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		public override Task<HeaderList> GetHeadersAsync (int index, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			return Task.Run (() => GetHeaders (index, cancellationToken, progress), cancellationToken);
		}

		/// <summary>
		/// Serializes a message into the archive and assigns it a folder UID.
		/// </summary>
		/// <remarks>
		/// The archive preserves the supplied internal date and Seen, Deleted, Flagged and Answered flags.
		/// Use the submission queue to add mail to the Outbox.
		/// </remarks>
		/// <param name="options">The MIME serialization settings.</param>
		/// <param name="request">The MIME message, initial flags and optional internal date to store.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The new membership UID.</returns>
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
		/// <paramref name="options"/>, <paramref name="request"/>, or its MIME message is null.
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
		public override UniqueId? Append (FormatOptions options, IAppendRequest request, CancellationToken cancellationToken = default)
		{
			return Append (options, new[] { request }, cancellationToken)[0];
		}

		IList<UniqueId> WriteRequests (FormatOptions options, IList<IAppendRequest> requests, LocalFolder target,
			Selection? replace, CancellationToken cancellationToken)
		{
			target.RequireDestination (cancellationToken);
			ArgumentNullException.ThrowIfNull (options);
			ArgumentNullException.ThrowIfNull (requests);

			if (target.Id == LocalMailbox.Outbox || replace != null && Id == LocalMailbox.Outbox)
				throw new InvalidOperationException ("Queue outgoing messages with a sending account.");

			var batch = requests.ToArray ();

			foreach (var request in batch) {
				ArgumentNullException.ThrowIfNull (request);
				ArgumentNullException.ThrowIfNull (request.Message);

				if ((request.Flags & ~LocalFlags) != 0 || request.Keywords?.Count > 0 || request.Annotations?.Count > 0)
					throw new NotSupportedException ("Only Seen, Deleted, Flagged and Answered flags are supported.");

				CheckTransfer (request.TransferProgress);
			}

			if (batch.Length == 0)
				return Array.Empty<UniqueId> ();

			foreach (var request in batch)
				request.OnStarted (target);

			int removed = -1;

			var uids = store.WriteMessages ((tx, paths) => {
				if (replace != null) {
					var rows = replace.Read (tx);

					if (rows.Count == 0)
						throw new MessageNotFoundException ("Unknown local message.");

					LocalStore.RemoveMembership (tx, Id, rows[0].Uid, false);
					removed = rows[0].Index;
				}

				var assigned = new List<UniqueId> (batch.Length);

				foreach (var request in batch) {
					cancellationToken.ThrowIfCancellationRequested ();

					var row = store.Append (tx, paths, file => request.Message.WriteTo (options, file, cancellationToken), target.Id,
						null, null, !request.Flags.HasFlag (MessageFlags.Seen), request.Flags.HasFlag (MessageFlags.Deleted),
						request.InternalDate, cancellationToken, request.Flags.HasFlag (MessageFlags.Flagged), request.Flags.HasFlag (MessageFlags.Answered))!;

					assigned.Add (target.ToUid (row.Uid));
				}

				return assigned;
			}, cancellationToken);

			if (removed >= 0) {
				RefreshAfterMutation (() => OnMessageExpunged (new MessageEventArgs (removed)));
				store.CleanDeletedMessages ();
			}

			if (removed < 0 || target != this)
				target.RefreshAfterMutation ();

			for (int i = 0; i < batch.Length; i++)
				batch[i].OnCompleted (target, uids[i]);

			return uids;
		}

		UniqueId ReplaceSelected (FormatOptions options, Selection selection, IReplaceRequest request, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (request);

			var destination = request.Destination ?? this;

			if (destination is not LocalFolder target || !ReferenceEquals (target.store, store))
				throw new ArgumentException ("Select a destination in the same store.", nameof (request));

			return WriteRequests (options, new IAppendRequest[] { request }, target, selection, cancellationToken)[0];
		}

		/// <summary>
		/// Serializes a message into the archive and assigns it a folder UID.
		/// </summary>
		/// <remarks>
		/// The archive preserves the supplied internal date and Seen, Deleted, Flagged and Answered flags.
		/// Use the submission queue to add mail to the Outbox.
		/// </remarks>
		/// <param name="options">The MIME serialization settings.</param>
		/// <param name="request">The MIME message, initial flags and optional internal date to store.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the new membership UID.</returns>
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
		/// <paramref name="options"/>, <paramref name="request"/>, or its MIME message is null.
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
		public override Task<UniqueId?> AppendAsync (FormatOptions options, IAppendRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Append (options, request, cancellationToken), cancellationToken);
		}

		(Func<long, bool> Matches, long Min, long Max) UidFilter (IList<UniqueId> uids, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (uids);

			cancellationToken.ThrowIfCancellationRequested ();

			// All and other compressed sets may describe billions of absent UIDs.
			if (uids is UniqueIdRange range) {
				ToLocalUid (range.Start);

				return (uid => range.Contains (ToUid (uid)), range.Min.Id, range.Max.Id);
			}

			if (uids is UniqueIdSet set) {
				ToLocalUid (new UniqueId (set.Validity, 1));

				return (uid => set.Contains (ToUid (uid)), 1, uint.MaxValue);
			}

			var ids = new HashSet<long> ();

			foreach (var uid in uids) {
				cancellationToken.ThrowIfCancellationRequested ();

				ids.Add (ToLocalUid (uid));
			}

			return (ids.Contains, ids.Count == 0 ? 1 : ids.Min (), ids.Count == 0 ? 0 : ids.Max ());
		}

		/// <summary>
		/// Selects the memberships addressed by a MailKit folder request.
		/// </summary>
		/// <remarks>
		/// Sequence indexes refer to positions in the folder, whereas UIDs identify memberships. Keeping these selection modes separate prevents treating a UID as a list offset.
		/// </remarks>
		sealed class Selection
		{
			readonly LocalFolder folder;
			readonly Func<long, bool>? matches;
			readonly HashSet<int>? indexes;
			readonly int first, last;
			readonly long minUid = 1, maxUid = uint.MaxValue;
			readonly CancellationToken token;

			/// <summary>
			/// The original UID request, or null for index-based selection.
			/// </summary>
			/// <remarks>
			/// Retained in its original form for MailKit request notifications.
			/// </remarks>
			public readonly IList<UniqueId>? Uids;

			/// <summary>
			/// The original zero-based index request, or null for UID-based selection.
			/// </summary>
			/// <remarks>
			/// Notifications use the requested indexes, not their deduplicated lookup set.
			/// </remarks>
			public readonly IList<int>? Indexes;

			/// <summary>
			/// Selects memberships by MailKit UID.
			/// </summary>
			/// <remarks>
			/// Compressed UID sets and ranges are matched against stored rows without enumerating every possible UID.
			/// </remarks>
			/// <param name="folder">The folder that supplies the UID validity and membership data.</param>
			/// <param name="uids">The requested UIDs, range, or compressed UID set.</param>
			/// <param name="cancellationToken">Cancellation for preparing and reading the selection.</param>
			/// <exception cref="ArgumentNullException">
			/// <paramref name="uids"/> is null.
			/// </exception>
			/// <exception cref="ArgumentException">
			/// A UID is invalid or specifies a different folder generation.
			/// </exception>
			/// <exception cref="OperationCanceledException">
			/// Cancellation was requested.
			/// </exception>
			public Selection (LocalFolder folder, IList<UniqueId> uids, CancellationToken cancellationToken)
			{
				this.folder = folder;
				this.token = cancellationToken;
				Uids = uids;
				(matches, minUid, maxUid) = folder.UidFilter (uids, cancellationToken);
				last = -1;
			}

			/// <summary>
			/// Selects memberships by zero-based folder index.
			/// </summary>
			/// <remarks>
			/// Duplicate indexes select a membership only once; upper bounds are checked against the folder when read.
			/// </remarks>
			/// <param name="folder">The folder whose message order defines the indexes.</param>
			/// <param name="requested">The nonnegative message indexes.</param>
			/// <param name="cancellationToken">Cancellation for preparing and reading the selection.</param>
			/// <exception cref="ArgumentNullException">
			/// <paramref name="requested"/> is null.
			/// </exception>
			/// <exception cref="ArgumentOutOfRangeException">
			/// An index is negative.
			/// </exception>
			/// <exception cref="OperationCanceledException">
			/// Cancellation was requested while processing indexes.
			/// </exception>
			public Selection (LocalFolder folder, IList<int> requested, CancellationToken cancellationToken)
			{
				ArgumentNullException.ThrowIfNull (requested);

				this.folder = folder;
				this.token = cancellationToken;
				Indexes = requested;
				indexes = [];

				foreach (var index in requested) {
					cancellationToken.ThrowIfCancellationRequested ();
					ArgumentOutOfRangeException.ThrowIfNegative (index);

					indexes.Add (index);
				}

				if (indexes.Count > 0) {
					first = indexes.Min ();
					last = indexes.Max ();
				}
			}

			/// <summary>
			/// Resolves the selection against current folder memberships.
			/// </summary>
			/// <remarks>
			/// Absent UIDs are omitted, but an index outside the current folder is an error.
			/// </remarks>
			/// <param name="tx">An existing transaction to read in, or null to open a separate connection.</param>
			/// <returns>Matching memberships in ascending folder UID order.</returns>
			/// <exception cref="ArgumentOutOfRangeException">
			/// A requested index does not identify a message.
			/// </exception>
			/// <exception cref="OperationCanceledException">
			/// Cancellation was requested while reading rows.
			/// </exception>
			public List<LocalStore.Member> Read (SqliteTransaction? tx = null)
			{
				return Uids?.Count == 0 ? [] : folder.store.SelectMembers (folder.Id, matches, indexes, first, last, token, tx, minUid, maxUid);
			}

			/// <summary>
			/// Invokes the callback matching the original addressing mode.
			/// </summary>
			/// <remarks>
			/// Passes the caller's request list through, not the list of rows found by <see cref="Read"/>.
			/// </remarks>
			/// <param name="byUid">Callback for requests addressed by UID.</param>
			/// <param name="byIndex">Callback for requests addressed by message index.</param>
			public void Notify (Action<IMailFolder, IList<UniqueId>> byUid, Action<IMailFolder, IList<int>> byIndex)
			{
				if (Uids != null)
					byUid (folder, Uids);
				else
					byIndex (folder, Indexes!);
			}
		}

		/// <summary>
		/// Carries a MailKit message summary populated from a local folder fetch.
		/// </summary>
		/// <remarks>
		/// The requested field mask tells consumers which values were fetched; a property's default value alone cannot distinguish an omitted field from an empty result.
		/// </remarks>
		sealed class LocalSummary : MessageSummary
		{
			/// <summary>
			/// Creates a MailKit summary for the selected membership and fetch fields.
			/// </summary>
			/// <remarks>
			/// The field mask distinguishes items included in the fetch from properties left at their defaults.
			/// </remarks>
			/// <param name="index">The zero-based position of the message in its folder.</param>
			/// <param name="fields">The summary items the fetch will populate.</param>
			public LocalSummary (int index, MessageSummaryItems fields) : base (index)
			{
				Fields = fields;
			}
		}

		const MessageSummaryItems SupportedFields = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Size |
			MessageSummaryItems.InternalDate | MessageSummaryItems.EmailId | MessageSummaryItems.Envelope |
			MessageSummaryItems.Headers | MessageSummaryItems.References;

		static void ValidateFetch (IFetchRequest request)
		{
			ArgumentNullException.ThrowIfNull (request);

			if ((request.Items & ~SupportedFields) != 0 || request.ChangedSince.HasValue || request.PartialRange.HasValue)
				throw new NotSupportedException ("Unsupported local fetch fields or modifiers.");
		}

		static Envelope ReadEnvelope (MimeMessage message)
		{
			var envelope = new Envelope {
				Date = message.Date == DateTimeOffset.MinValue ? null : message.Date,
				Subject = message.Subject, InReplyTo = message.InReplyTo, MessageId = message.MessageId
			};
			envelope.From.AddRange (message.From);

			if (message.Sender != null)
				envelope.Sender.Add (message.Sender);
			else
				envelope.Sender.AddRange (message.From);

			envelope.ReplyTo.AddRange (message.ReplyTo.Count > 0 ? message.ReplyTo : message.From);
			envelope.To.AddRange (message.To);
			envelope.Cc.AddRange (message.Cc);
			envelope.Bcc.AddRange (message.Bcc);

			return envelope;
		}

		IList<IMessageSummary> ReadSummaries (List<LocalStore.Member> members, IFetchRequest request, CancellationToken cancellationToken)
		{
			var result = new List<IMessageSummary> (members.Count);
			var fields = request.Items;

			if (request.Headers != null)
				fields |= MessageSummaryItems.Headers;

			foreach (var member in members) {
				cancellationToken.ThrowIfCancellationRequested ();

				var summary = new LocalSummary (member.Index, fields);

				if (fields.HasFlag (MessageSummaryItems.UniqueId))
					summary.UniqueId = ToUid (member.Uid);
				if (fields.HasFlag (MessageSummaryItems.Flags))
					summary.Flags = member.Flags;
				if (fields.HasFlag (MessageSummaryItems.Size))
					summary.Size = member.Size;
				if (fields.HasFlag (MessageSummaryItems.EmailId))
					summary.EmailId = member.Email.ToString ("N");
				if (fields.HasFlag (MessageSummaryItems.InternalDate))
					summary.InternalDate = new DateTimeOffset (member.InternalTicks, TimeSpan.Zero);

				if ((fields & (MessageSummaryItems.Envelope | MessageSummaryItems.Headers | MessageSummaryItems.References)) != 0) {
					using var file = store.OpenMessage (member.Email);
					var headers = HeaderList.Load (file, cancellationToken);
					using var message = new MimeMessage (headers);

					if (fields.HasFlag (MessageSummaryItems.Envelope))
						summary.Envelope = ReadEnvelope (message);
					if (fields.HasFlag (MessageSummaryItems.References))
						summary.References = message.References;

					if (fields.HasFlag (MessageSummaryItems.Headers)) {
						if (request.Headers is { } filter) {
							var selected = new HeaderList ();

							foreach (var header in headers)
								if (filter.Contains (header.Field) != filter.Exclude)
									selected.Add (header);

							summary.Headers = selected;
						} else
							summary.Headers = headers;
					}
				}

				result.Add (summary);
				OnMessageSummaryFetched (summary);
				request.OnProgress (this, result.Count, members.Count);
			}

			return result;
		}

		IList<IMessageSummary> FetchSelected (Selection selection, IFetchRequest request, CancellationToken cancellationToken)
		{
			RequireOpen (false, cancellationToken);
			ValidateFetch (request);

			selection.Notify (request.OnStarted, request.OnStarted);
			var result = ReadSummaries (selection.Read (), request, cancellationToken);
			selection.Notify (request.OnCompleted, request.OnCompleted);

			return result;
		}

		/// <summary>
		/// Reads projected message summaries for a selection in this folder.
		/// </summary>
		/// <remarks>
		/// Local summaries support UID, flags, size, internal date, email ID, envelope, headers, and references. Unsupported projections are rejected.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="request">The summary fields, optional header selection and notification callbacks.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The selected summaries in ascending folder UID order.</returns>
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
		/// <exception cref="ArgumentException">
		/// A supplied UID is invalid or belongs to a different folder generation.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="uids"/> or <paramref name="request"/> is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The projection requests unsupported fields, a change sequence or a partial range.
		/// </exception>
		public override IList<IMessageSummary> Fetch (IList<UniqueId> uids, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			return FetchSelected (new Selection (this, uids, cancellationToken), request, cancellationToken);
		}

		/// <summary>
		/// Reads projected message summaries for a selection in this folder.
		/// </summary>
		/// <remarks>
		/// Local summaries support UID, flags, size, internal date, email ID, envelope, headers, and references. Unsupported projections are rejected.
		/// </remarks>
		/// <param name="indexes">The zero-based positions of the selected folder memberships.</param>
		/// <param name="request">The summary fields, optional header selection and notification callbacks.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The selected summaries in ascending folder UID order.</returns>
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
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="indexes"/> or <paramref name="request"/> is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The projection requests unsupported fields, a change sequence or a partial range.
		/// </exception>
		public override IList<IMessageSummary> Fetch (IList<int> indexes, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			return FetchSelected (new Selection (this, indexes, cancellationToken), request, cancellationToken);
		}

		/// <summary>
		/// Reads projected message summaries for a selection in this folder.
		/// </summary>
		/// <remarks>
		/// Local summaries support UID, flags, size, internal date, email ID, envelope, headers, and references. Unsupported projections are rejected.
		/// </remarks>
		/// <param name="min">The inclusive first message index, starting at zero.</param>
		/// <param name="max">The inclusive last message index, or -1 to continue to the end.</param>
		/// <param name="request">The summary fields, optional header selection and notification callbacks.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>The selected summaries in ascending folder UID order.</returns>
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
		/// <exception cref="ArgumentOutOfRangeException">
		/// The first index is negative, or the last index is neither -1 nor at least the first index.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="request"/> is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The projection requests unsupported fields, a change sequence or a partial range.
		/// </exception>
		public override IList<IMessageSummary> Fetch (int min, int max, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			ArgumentOutOfRangeException.ThrowIfNegative (min);

			RequireOpen (false, cancellationToken);
			ValidateFetch (request);

			if (max != -1 && max < min)
				throw new ArgumentOutOfRangeException (nameof (max));

			var members = store.SelectMembers (Id, null, null, min, max, cancellationToken);
			var indexes = members.Select (m => m.Index).ToArray ();

			request.OnStarted (this, indexes);
			var result = ReadSummaries (members, request, cancellationToken);
			request.OnCompleted (this, indexes);

			return result;
		}

		/// <summary>
		/// Reads projected message summaries for a selection in this folder.
		/// </summary>
		/// <remarks>
		/// Local summaries support UID, flags, size, internal date, email ID, envelope, headers, and references. Unsupported projections are rejected.
		/// </remarks>
		/// <param name="uids">The folder-local UIDs selecting the memberships to operate on.</param>
		/// <param name="request">The summary fields, optional header selection and notification callbacks.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the selected summaries in ascending folder UID order.</returns>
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
		/// <exception cref="ArgumentException">
		/// A supplied UID is invalid or belongs to a different folder generation.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="uids"/> or <paramref name="request"/> is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The projection requests unsupported fields, a change sequence or a partial range.
		/// </exception>
		public override Task<IList<IMessageSummary>> FetchAsync (IList<UniqueId> uids, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Fetch (uids, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Reads projected message summaries for a selection in this folder.
		/// </summary>
		/// <remarks>
		/// Local summaries support UID, flags, size, internal date, email ID, envelope, headers, and references. Unsupported projections are rejected.
		/// </remarks>
		/// <param name="indexes">The zero-based positions of the selected folder memberships.</param>
		/// <param name="request">The summary fields, optional header selection and notification callbacks.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the selected summaries in ascending folder UID order.</returns>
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
		/// <exception cref="ArgumentOutOfRangeException">
		/// A selected index is outside the current folder.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="indexes"/> or <paramref name="request"/> is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The projection requests unsupported fields, a change sequence or a partial range.
		/// </exception>
		public override Task<IList<IMessageSummary>> FetchAsync (IList<int> indexes, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Fetch (indexes, request, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Reads projected message summaries for a selection in this folder.
		/// </summary>
		/// <remarks>
		/// Local summaries support UID, flags, size, internal date, email ID, envelope, headers, and references. Unsupported projections are rejected.
		/// </remarks>
		/// <param name="min">The inclusive first message index, starting at zero.</param>
		/// <param name="max">The inclusive last message index, or -1 to continue to the end.</param>
		/// <param name="request">The summary fields, optional header selection and notification callbacks.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the selected summaries in ascending folder UID order.</returns>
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
		/// <exception cref="ArgumentOutOfRangeException">
		/// The first index is negative, or the last index is neither -1 nor at least the first index.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="request"/> is null.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The projection requests unsupported fields, a change sequence or a partial range.
		/// </exception>
		public override Task<IList<IMessageSummary>> FetchAsync (int min, int max, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => Fetch (min, max, request, cancellationToken), cancellationToken);
		}

		void StoreSelected (Selection selection, IStoreFlagsRequest request, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (request);

			RequireOpen (true, cancellationToken);

			var flags = request.Flags;
			var action = request.Action;

			if ((flags & ~LocalFlags) != 0 || request.Keywords.Count != 0 || request.UnchangedSince.HasValue)
				throw new NotSupportedException ("Only unconditional changes to Seen, Deleted, Flagged and Answered are supported.");

			if (action is not (StoreAction.Set or StoreAction.Add or StoreAction.Remove))
				throw new ArgumentOutOfRangeException (nameof (request));

			selection.Notify (request.OnStarted, request.OnStarted);

			var changed = store.UpdateFlags (Id, selection.Read, action, flags, cancellationToken);

			RefreshAfterMutation (() => {
				if (!request.Silent) {
					foreach (var member in changed)
						OnMessageFlagsChanged (new MessageFlagsChangedEventArgs (member.Index, ToUid (member.Uid), member.Flags));
				}
			});

			request.OnProgress (this, 100, 100);
			selection.Notify ((folder, ids) => request.OnCompleted (folder, ids, Array.Empty<UniqueId> ()),
				(folder, indexes) => request.OnCompleted (folder, indexes, Array.Empty<int> ()));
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
		/// <returns>An empty list, since conditional flag updates are not supported.</returns>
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
		public override IList<UniqueId> Store (IList<UniqueId> uids, IStoreFlagsRequest request, CancellationToken cancellationToken = default)
		{
			StoreSelected (new Selection (this, uids, cancellationToken), request, cancellationToken);

			return Array.Empty<UniqueId> ();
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
		/// <returns>An empty list, since conditional flag updates are not supported.</returns>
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
		public override IList<int> Store (IList<int> indexes, IStoreFlagsRequest request, CancellationToken cancellationToken = default)
		{
			StoreSelected (new Selection (this, indexes, cancellationToken), request, cancellationToken);

			return Array.Empty<int> ();
		}

		void RequireDestination (CancellationToken cancellationToken)
		{
			store.RequireSession (cancellationToken);

			if (!Exists)
				throw new FolderNotFoundException (FullName);

			if (!CanOpen)
				throw new InvalidOperationException ("The namespace root is not a message folder.");

			if (IsOpen)
				RequireOpen (true, cancellationToken);
		}

		UniqueIdMap FileSelected (Selection selection, IMailFolder destination, bool move,
			Action<IMailFolder, IList<UniqueId>> startUids, Action<IMailFolder, IList<int>> startIndexes,
			Action<IMailFolder, UniqueIdMap> finishMap, Action<IMailFolder, IList<int>> finishIndexes,
			Action<IMailFolder, long?, long?> progress, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull (destination);

			RequireOpen (move, cancellationToken);

			if (destination is not LocalFolder target || !ReferenceEquals (store, target.store))
				throw new ArgumentException ("Select a destination from the same local store.", nameof (destination));

			target.RequireDestination (cancellationToken);

			selection.Notify (startUids, startIndexes);

			var filed = store.FileMembers (Id, target.Id, move, selection.Read, cancellationToken);
			var map = new UniqueIdMap (filed.Select (pair => ToUid (pair.Source.Uid)).ToArray (),
				filed.Select (pair => target.ToUid (pair.Destination)).ToArray ());

			target.RefreshAfterMutation ();

			if (move) {
				RefreshAfterMutation (() => {
					for (int i = filed.Count - 1; i >= 0; i--)
						OnMessageExpunged (new MessageEventArgs (filed[i].Source.Index, ToUid (filed[i].Source.Uid)));
				});
			}

			progress (this, filed.Count, filed.Count);

			if (selection.Indexes != null)
				finishIndexes (this, selection.Indexes);
			else
				finishMap (this, map);

			return map;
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
		/// <returns>A map from each copied source UID to its new destination UID.</returns>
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
		public override UniqueIdMap CopyTo (IList<UniqueId> uids, ICopyRequest request, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (request);

			return FileSelected (new Selection (this, uids, cancellationToken), request.Destination, false,
				request.OnStarted, request.OnStarted, request.OnCompleted, request.OnCompleted, request.OnProgress, cancellationToken);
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
		public override void CopyTo (IList<int> indexes, ICopyRequest request, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (request);

			FileSelected (new Selection (this, indexes, cancellationToken), request.Destination, false,
				request.OnStarted, request.OnStarted, request.OnCompleted, request.OnCompleted, request.OnProgress, cancellationToken);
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
		/// <returns>A map from each moved source UID to its new destination UID.</returns>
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
		public override UniqueIdMap MoveTo (IList<UniqueId> uids, IMoveRequest request, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (request);

			return FileSelected (new Selection (this, uids, cancellationToken), request.Destination, true,
				request.OnStarted, request.OnStarted, request.OnCompleted, request.OnCompleted, request.OnProgress, cancellationToken);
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
		public override void MoveTo (IList<int> indexes, IMoveRequest request, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (request);

			FileSelected (new Selection (this, indexes, cancellationToken), request.Destination, true,
				request.OnStarted, request.OnStarted, request.OnCompleted, request.OnCompleted, request.OnProgress, cancellationToken);
		}

		Func<long, MessageFlags, string, string, bool> CompileFilter (SearchQuery query, CancellationToken cancellationToken, int depth = 0)
		{
			ArgumentNullException.ThrowIfNull (query);

			cancellationToken.ThrowIfCancellationRequested ();

			if (depth > 64)
				throw new NotSupportedException ("The local search expression is too deeply nested.");

			switch (query.Term) {
			case SearchTerm.All: return (_, _, _, _) => true;
			case SearchTerm.Seen: return (_, flags, _, _) => flags.HasFlag (MessageFlags.Seen);
			case SearchTerm.Flagged: return (_, flags, _, _) => flags.HasFlag (MessageFlags.Flagged);
			case SearchTerm.NotFlagged: return (_, flags, _, _) => !flags.HasFlag (MessageFlags.Flagged);
			case SearchTerm.Answered: return (_, flags, _, _) => flags.HasFlag (MessageFlags.Answered);
			case SearchTerm.NotAnswered: return (_, flags, _, _) => !flags.HasFlag (MessageFlags.Answered);
			case SearchTerm.NotSeen: return (_, flags, _, _) => !flags.HasFlag (MessageFlags.Seen);
			case SearchTerm.Deleted: return (_, flags, _, _) => flags.HasFlag (MessageFlags.Deleted);
			case SearchTerm.NotDeleted: return (_, flags, _, _) => !flags.HasFlag (MessageFlags.Deleted);
			case SearchTerm.Uid when query is UidSearchQuery uid:
				var include = UidFilter (uid.Uids, cancellationToken).Matches;
				return (id, _, _, _) => include (id);
			case SearchTerm.SubjectContains when query is TextSearchQuery subject:
				var subjectText = subject.Text.Normalize ();
				return (_, _, value, _) => value.Normalize ().Contains (subjectText, StringComparison.OrdinalIgnoreCase);
			case SearchTerm.FromContains when query is TextSearchQuery from:
				var senderText = from.Text.Normalize ();
				return (_, _, _, value) => value.Normalize ().Contains (senderText, StringComparison.OrdinalIgnoreCase);
			case SearchTerm.Not when query is UnarySearchQuery unary:
				var operand = CompileFilter (unary.Operand, cancellationToken, depth + 1);
				return (id, unread, s, f) => !operand (id, unread, s, f);
			case SearchTerm.And or SearchTerm.Or when query is BinarySearchQuery binary:
				var left = CompileFilter (binary.Left, cancellationToken, depth + 1);
				var right = CompileFilter (binary.Right, cancellationToken, depth + 1);

				if (query.Term == SearchTerm.And)
					return (id, unread, s, f) => left (id, unread, s, f) && right (id, unread, s, f);

				return (id, unread, s, f) => left (id, unread, s, f) || right (id, unread, s, f);
			default: throw new NotSupportedException ($"Unsupported local search term: {query.Term}.");
			}
		}

		SearchResults SearchOrdered (SearchOptions options, SearchQuery query, string order, CancellationToken cancellationToken)
		{
			RequireOpen (false, cancellationToken);

			if ((options & ~(SearchOptions.All | SearchOptions.Count | SearchOptions.Min | SearchOptions.Max)) != 0)
				throw new NotSupportedException ("Unsupported local search options.");

			var matches = CompileFilter (query, cancellationToken);
			var ids = new List<UniqueId> ();
			var result = new SearchResults (UidValidity) { UniqueIds = ids };

			foreach (var id in store.SearchMembers (Id, order, matches, cancellationToken)) {
				var uid = ToUid (id);
				result.Count++;

				if (options == SearchOptions.None || options.HasFlag (SearchOptions.All))
					ids.Add (uid);

				if (options.HasFlag (SearchOptions.Min) && (!result.Min.HasValue || id < result.Min.Value.Id))
					result.Min = uid;

				if (options.HasFlag (SearchOptions.Max) && (!result.Max.HasValue || id > result.Max.Value.Id))
					result.Max = uid;
			}

			return result;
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
		/// <returns>The match count and requested UID results, with listed UIDs in ascending order.</returns>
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
		public override SearchResults Search (SearchOptions options, SearchQuery query, CancellationToken cancellationToken = default)
		{
			return SearchOrdered (options, query, "uid", cancellationToken);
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
		/// <returns>The match count and requested UID results, with listed UIDs in the requested order.</returns>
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
		public override SearchResults Sort (SearchOptions options, SearchQuery query, IList<OrderBy> orderBy, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (orderBy);

			if (orderBy.Count == 0)
				throw new ArgumentException ("Specify a sort order.", nameof (orderBy));

			var columns = new List<string> ();

			foreach (var order in orderBy) {
				ArgumentNullException.ThrowIfNull (order);

				string key;

				switch (order.Type) {
				case OrderByType.Arrival:
					key = "internal_ticks";
					break;
				case OrderByType.Index:
					key = "uid";
					break;
				case OrderByType.Size:
					key = "size";
					break;
				default:
					throw new NotSupportedException ($"Unsupported local sort key: {order.Type}.");
				}

				switch (order.Order) {
				case SortOrder.Ascending:
					columns.Add (key + " ASC");
					break;
				case SortOrder.Descending:
					columns.Add (key + " DESC");
					break;
				default:
					throw new ArgumentException ("Specify an ascending or descending sort order.", nameof (orderBy));
				}
			}

			columns.Add ("uid ASC");

			return SearchOrdered (options, query, string.Join (",", columns), cancellationToken);
		}

		/// <summary>
		/// Enumerates the messages in this local folder.
		/// </summary>
		/// <remarks>
		/// Snapshots matching UIDs first, then loads each MIME message as the enumerator advances.
		/// </remarks>
		/// <returns>An enumerator that parses each selected message as it is visited.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The folder is not open.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// A selected membership disappeared before its message was read.
		/// </exception>
		public override IEnumerator<MimeMessage> GetEnumerator ()
		{
			var uids = Search (SearchQuery.All);

			return uids.Select (uid => GetMessage (uid)).GetEnumerator ();
		}
	}
}
