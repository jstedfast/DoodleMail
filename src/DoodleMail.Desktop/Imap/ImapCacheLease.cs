// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Threading.Channels;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shares one offline IMAP account per directory while compatible operations are in progress.
	/// </summary>
	/// <remarks>
	/// A refresh requiring different preview or header settings waits until the previous owner is released.
	/// </remarks>
	internal sealed class ImapCacheLease : IDisposable
	{
		/// <summary>
		/// Tracks the shared offline IMAP account for a cache directory.
		/// </summary>
		/// <remarks>
		/// Leases hold references to the same account. Releasing one lease must not dispose the cache while another reader still uses it.
		/// </remarks>
		sealed class Owner
		{
			/// <summary>
			/// The directory's open cache handle shared by compatible leases.
			/// </summary>
			internal readonly OfflineImapAccount Account;
			/// <summary>
			/// The number of outstanding leases, updated under the owners lock to decide when to close the handle.
			/// </summary>
			internal int Users;

			/// <summary>
			/// Starts tracking leases on an open offline account.
			/// </summary>
			/// <remarks>
			/// Each lease increments this owner's reference count rather than opening a second cache handle.
			/// </remarks>
			/// <param name="account">The account to close when the last lease ends.</param>
			public Owner (OfflineImapAccount account)
			{
				Account = account;
			}
		}

		static readonly Dictionary<string, Owner> owners = new Dictionary<string, Owner> (StringComparer.OrdinalIgnoreCase);
		static readonly Dictionary<string, (OfflineImapAccount.ContentIndexer Indexer, Channel<bool> Wake)> indexers =
			new Dictionary<string, (OfflineImapAccount.ContentIndexer, Channel<bool>)> (StringComparer.OrdinalIgnoreCase);
		readonly string directory;
		readonly Owner owner;
		bool disposed;

		ImapCacheLease (string directory, Owner owner)
		{
			this.directory = directory;
			this.owner = owner;
			owner.Users++;
		}

		/// <summary>
		/// Gets the cache handle held open by this lease.
		/// </summary>
		/// <remarks>
		/// Borrow the handle only while the lease is alive. Dispose the lease instead of disposing the shared account.
		/// </remarks>
		/// <value>The shared offline account for this directory.</value>
		internal OfflineImapAccount Account {
			get { return owner.Account; }
		}

		static ImapCacheLease Open (string directory, OfflineImapAccount account)
		{
			try {
				var owner = new Owner (account);

				if (indexers.TryGetValue (directory, out var worker))
					worker.Indexer.Attach (account);

				owners.Add (directory, owner);

				return new ImapCacheLease (directory, owner);
			} catch {
				account.Dispose ();
				throw;
			}
		}

		/// <summary>
		/// Indexes already cached mail in short batches between foreground uses of this directory.
		/// </summary>
		/// <remarks>
		/// Start once per account. Cancel and await the worker before moving or deleting its cache.
		/// No directory is created for an account that has not been synchronized yet.
		/// </remarks>
		internal static async Task RunIndexerAsync (string directory, string id, CancellationToken cancellationToken)
		{
			using var indexer = new OfflineImapAccount.ContentIndexer ();
			var wake = Channel.CreateBounded<bool> (1);

			lock (owners) {
				indexers.Add (directory, (indexer, wake));
				wake.Writer.TryWrite (true);
			}

			try {
				while (await wake.Reader.ReadAsync (cancellationToken).ConfigureAwait (false)) {
					await Task.Delay (100, cancellationToken).ConfigureAwait (false);

					if (!File.Exists (Path.Combine (directory, "account.db")))
						continue;

					ImapCacheLease lease;

					lock (owners) {
						// A foreground lease will wake us again when the last reader leaves.
						if (owners.ContainsKey (directory))
							continue;

						cancellationToken.ThrowIfCancellationRequested ();
						lease = Open (directory, new OfflineImapAccount (directory, id, true));
					}

					using (lease)
						indexer.ProcessBatch (lease.Account, cancellationToken);
				}
			} finally {
				lock (owners)
					indexers.Remove (directory);
			}
		}

		/// <summary>
		/// Acquires a shared handle to the account's offline cache.
		/// </summary>
		/// <remarks>
		/// A local read can share any active summary policy. A policy-sensitive refresh waits until incompatible leases have ended.
		/// </remarks>
		/// <param name="directory">Directory identifying the cache to share.</param>
		/// <param name="id">Account identifier used when opening a new cache handle.</param>
		/// <param name="policy">Summary policy for a newly opened cache.</param>
		/// <param name="requirePreviewPolicy">Whether the active preview setting and header list must match.</param>
		/// <param name="cancellationToken">Cancels a wait for another owner without closing that owner's cache.</param>
		/// <returns>A lease to dispose when cache access is complete.</returns>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested before acquisition or while waiting for an incompatible lease to end.
		/// </exception>
		internal static ImapCacheLease Acquire (string directory, string id, OfflineImapSummaryPolicy policy, bool requirePreviewPolicy, CancellationToken cancellationToken = default)
		{
			lock (owners) {
				cancellationToken.ThrowIfCancellationRequested ();

				while (owners.TryGetValue (directory, out var existing)) {
					// Local reads can share either policy. A refresh needs the policy for its server.
					if (!requirePreviewPolicy || (existing.Account.SummaryPolicy.Previews == policy.Previews &&
						existing.Account.SummaryPolicy.Headers.SequenceEqual (policy.Headers, StringComparer.OrdinalIgnoreCase)))
						return new ImapCacheLease (directory, existing);

					Monitor.Wait (owners, cancellationToken.CanBeCanceled ? 100 : Timeout.Infinite);

					cancellationToken.ThrowIfCancellationRequested ();
				}

				return Open (directory, new OfflineImapAccount (directory, id, true, policy));
			}
		}

		/// <summary>
		/// Releases this lease and closes the offline account if no other leases remain.
		/// </summary>
		/// <remarks>
		/// Releasing the last lease wakes callers waiting for a different summary policy. Repeated disposal is harmless.
		/// </remarks>
		public void Dispose ()
		{
			lock (owners) {
				if (disposed)
					return;

				disposed = true;

				if (--owner.Users != 0)
					return;

				try {
					owner.Account.Dispose ();
				} finally {
					owners.Remove (directory);
					Monitor.PulseAll (owners);

					if (indexers.TryGetValue (directory, out var worker) && worker.Indexer.HasPendingWork)
						worker.Wake.Writer.TryWrite (true);
				}
			}
		}
	}
}
