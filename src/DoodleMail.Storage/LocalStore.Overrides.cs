// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Search;
using MimeKit;
using MailKit.Security;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DoodleMail.Storage {
	public sealed partial class LocalStore
	{
		/// <summary>
		/// Starts a MailKit session for this local archive.
		/// </summary>
		/// <remarks>
		/// Starts a local session that is already authenticated. No network connection or TLS negotiation takes place; a supplied transport remains owned by the caller.
		/// </remarks>
		/// <param name="host">The nonempty host label used in session notifications; it is not contacted.</param>
		/// <param name="port">A port label from 0 through 65535, used in session notifications.</param>
		/// <param name="options">The requested transport security; ignored for the local session.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A completed task once the local session has started.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="host"/> is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The host label is empty.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The port is outside the range 0 through 65535.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The archive session is already connected.
		/// </exception>
		public override Task ConnectAsync (string host, int port = 0, SecureSocketOptions options = SecureSocketOptions.Auto, CancellationToken cancellationToken = default)
		{
			Connect (host, port, options, cancellationToken);

			return Task.CompletedTask;
		}

		/// <summary>
		/// Starts a MailKit session for this local archive.
		/// </summary>
		/// <remarks>
		/// Starts a local session that is already authenticated. No network connection or TLS negotiation takes place; a supplied transport remains owned by the caller.
		/// </remarks>
		/// <param name="socket">A non-null caller-owned socket; no archive traffic passes through it.</param>
		/// <param name="host">The nonempty host label used in session notifications; it is not contacted.</param>
		/// <param name="port">A port label from 0 through 65535, used in session notifications.</param>
		/// <param name="options">The requested transport security; ignored for the local session.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A completed task once the local session has started.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="host"/> or <paramref name="socket"/> is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The host label is empty.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The port is outside the range 0 through 65535.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The archive session is already connected.
		/// </exception>
		public override Task ConnectAsync (Socket socket, string host, int port = 0, SecureSocketOptions options = SecureSocketOptions.Auto, CancellationToken cancellationToken = default)
		{
			Connect (socket, host, port, options, cancellationToken);

			return Task.CompletedTask;
		}

		/// <summary>
		/// Starts a MailKit session for this local archive.
		/// </summary>
		/// <remarks>
		/// Starts a local session that is already authenticated. No network connection or TLS negotiation takes place; a supplied transport remains owned by the caller.
		/// </remarks>
		/// <param name="stream">A non-null caller-owned stream; it is not read or written.</param>
		/// <param name="host">The nonempty host label used in session notifications; it is not contacted.</param>
		/// <param name="port">A port label from 0 through 65535, used in session notifications.</param>
		/// <param name="options">The requested transport security; ignored for the local session.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A completed task once the local session has started.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="host"/> or <paramref name="stream"/> is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The host label is empty.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The port is outside the range 0 through 65535.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The archive session is already connected.
		/// </exception>
		public override Task ConnectAsync (Stream stream, string host, int port = 0, SecureSocketOptions options = SecureSocketOptions.Auto, CancellationToken cancellationToken = default)
		{
			Connect (stream, host, port, options, cancellationToken);

			return Task.CompletedTask;
		}

		/// <summary>
		/// Verifies that the archive session is active without performing a credential exchange.
		/// </summary>
		/// <remarks>
		/// Requires a connected store but does not inspect credentials, unlock the archive, or raise a second authentication event.
		/// </remarks>
		/// <param name="encoding">The supplied credentials encoding; required but not used locally.</param>
		/// <param name="credentials">The supplied credentials; required but not used to authenticate.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A completed task once the active session has been verified.</returns>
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
		/// <paramref name="encoding"/> or <paramref name="credentials"/> is null.
		/// </exception>
		public override Task AuthenticateAsync (Encoding encoding, ICredentials credentials, CancellationToken cancellationToken = default)
		{
			Authenticate (encoding, credentials, cancellationToken);

			return Task.CompletedTask;
		}

		/// <summary>
		/// Verifies that the archive session is active without performing a credential exchange.
		/// </summary>
		/// <remarks>
		/// Requires a connected store but does not inspect credentials, unlock the archive, or raise a second authentication event.
		/// </remarks>
		/// <param name="mechanism">The supplied SASL mechanism; required but not run locally.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A completed task once the active session has been verified.</returns>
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
		/// <paramref name="mechanism"/> is null.
		/// </exception>
		public override Task AuthenticateAsync (SaslMechanism mechanism, CancellationToken cancellationToken = default)
		{
			Authenticate (mechanism, cancellationToken);

			return Task.CompletedTask;
		}

		/// <summary>
		/// Ends the current archive session and closes its open folders.
		/// </summary>
		/// <remarks>
		/// Closes open local folders. It does not delete the archive.
		/// </remarks>
		/// <param name="quit">Ignored; there is no remote session to notify.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A completed task once the session is disconnected.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		public override Task DisconnectAsync (bool quit, CancellationToken cancellationToken = default)
		{
			Disconnect (quit, cancellationToken);

			return Task.CompletedTask;
		}

		/// <summary>
		/// Checks that the local archive session is usable.
		/// </summary>
		/// <remarks>
		/// Checks cancellation and local session state without querying SQLite or sending a command.
		/// </remarks>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A completed task once the active session has been verified.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The local store has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The local session is not connected.
		/// </exception>
		public override Task NoOpAsync (CancellationToken cancellationToken = default)
		{
			NoOp (cancellationToken);

			return Task.CompletedTask;
		}

		/// <summary>
		/// Enumerates the stored folders in the personal namespace.
		/// </summary>
		/// <remarks>
		/// Lists folders throughout the personal namespace, refreshing their status when requested. All local message folders are subscribed.
		/// </remarks>
		/// <param name="namespace">The empty-path personal namespace with a slash separator.</param>
		/// <param name="items">The status fields to refresh.</param>
		/// <param name="subscribedOnly">Whether to limit the list to subscribed folders; all local message folders are subscribed.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the folder handles in the archive, excluding the namespace root.</returns>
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
		/// The namespace is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The requested path or namespace does not exist in this archive.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The requested folder status is not supported.
		/// </exception>
		public override Task<IList<IMailFolder>> GetFoldersAsync (FolderNamespace @namespace, StatusItems items = StatusItems.None, bool subscribedOnly = false, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => GetFolders (@namespace, items, subscribedOnly, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Resolves a full archive path to a folder handle.
		/// </summary>
		/// <remarks>
		/// An empty path selects the namespace root. Other paths match escaped full names without regard to case.
		/// </remarks>
		/// <param name="path">The escaped full folder name, or an empty string for the namespace root.</param>
		/// <param name="cancellationToken">A token that can cancel the operation.</param>
		/// <returns>A task whose result is the matching folder, or the namespace root for an empty path.</returns>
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
		/// The path is null.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The requested path or namespace does not exist in this archive.
		/// </exception>
		public override Task<IMailFolder> GetFolderAsync (string path, CancellationToken cancellationToken = default)
		{
			return Task.Run (() => GetFolder (path, cancellationToken), cancellationToken);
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
	}
}
