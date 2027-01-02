// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Owns one experimental account replica independently of the lifetime of its IMAP session.
	/// </summary>
	/// <remarks>
	/// Local readers can share the store. Only the serialized folder queue may borrow or replace
	/// the retained connection. Losing that connection does not release the mailbox keys or edits.
	/// </remarks>
	internal sealed class ReplicaAccount
	{
		readonly ConcurrentDictionary<string, Guid> keys = new ConcurrentDictionary<string, Guid> (StringComparer.Ordinal);
		readonly Lazy<OfflineMailStore> store;
		readonly ReaderConnection connection;
		readonly AccountBook book;
		readonly List<string> background = [];
		readonly List<string> downloads = [];
		ReplicaImapClient? session;
		IMailFolder? observed;
		long? observedRevision;
		volatile bool changed;

		/// <summary>
		/// Binds an IMAP account without creating the database or connecting on the UI thread.
		/// </summary>
		internal ReplicaAccount (MailAccount account, string directory, AccountBook book, ReaderConnection connection)
		{
			if (account.Provider == MailHost.Pop3 || account.Id == Guid.Empty)
				throw new ArgumentException ("Select an IMAP account for the replica.", nameof (account));

			Account = account;
			this.book = book;
			this.connection = connection;
			store = new Lazy<OfflineMailStore> (() => new OfflineMailStore (directory, account.Id));
		}

		/// <summary>
		/// Gets the account settings captured for noninteractive sign-in.
		/// </summary>
		internal MailAccount Account { get; }

		/// <summary>
		/// Gets the account's shared local store for cache-only workers. Resolve it off the
		/// UI thread; this does not borrow or create a server session.
		/// </summary>
		internal OfflineMailStore Store => store.Value;

		/// <summary>
		/// Gets the developer-selected account IDs for this process, if enabled.
		/// </summary>
		internal static string? SelectedId => DeveloperMode.IsEnabled ? Environment.GetEnvironmentVariable ("DOODLEMAIL_REPLICA_ACCOUNT") : null;

		/// <summary>
		/// Gets or sets the last hierarchy published on the UI thread for this profile.
		/// </summary>
		internal IReadOnlyList<ImapFolderInfo> PublishedFolders { get; set; } = [];

		/// <summary>
		/// Gets whether this session still needs its first complete folder listing.
		/// </summary>
		internal bool NeedsDiscovery { get; private set; }

		/// <summary>
		/// Gets the first optional inventory or download failure in the current pass. A refused
		/// background mailbox does not prevent the selected mailbox from receiving updates.
		/// </summary>
		internal string? BackgroundProblem { get; private set; }

		/// <summary>
		/// Checks a single ID, a comma- or semicolon-separated list, or * for all IMAP accounts.
		/// </summary>
		internal static bool IsSelected (MailAccount account, string? selected)
		{
			return account.Provider != MailHost.Pop3 && account.Id != Guid.Empty && selected != null &&
				(selected.Trim () == "*" || selected.Split ([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.Any (value => Guid.TryParse (value, out var id) && account.Id == id));
		}

		/// <summary>
		/// Checks a saved replica before removing its account, even if the developer opt-in is now off.
		/// A missing replica is not created and an unreadable journal must block the removal check.
		/// </summary>
		internal static bool HasPendingChanges (string directory, Guid accountId)
		{
			return File.Exists (Path.Combine (directory, "replica.db")) &&
				new OfflineMailStore (directory, accountId).ReadOldestImapEdit () != null;
		}

		/// <summary>
		/// Resolves a mailbox off the UI thread, sharing its first key until inventory persists it.
		/// </summary>
		internal (OfflineMailStore Store, Guid Key) Bind (string name)
		{
			var replica = store.Value;
			var key = keys.GetOrAdd (name, fullName => replica.FindImapFolderKey (fullName) ?? Guid.NewGuid ());

			return (replica, key);
		}

		/// <summary>
		/// Reads the saved account tree and effective unread totals without connecting.
		/// </summary>
		internal IReadOnlyList<ImapFolderInfo> ReadFolders (CancellationToken cancellationToken = default)
		{
			var folders = store.Value.ReadImapHierarchy (cancellationToken);

			foreach (var folder in folders)
				keys.TryAdd (folder.FullName, folder.Key);
			return folders;
		}

		/// <summary>
		/// Updates exact path bindings after a server-confirmed move or rename, before another LIST.
		/// </summary>
		internal void RenameFolder (string oldName, string newName, char separator)
		{
			store.Value.RenameImapFolder (oldName, newName, separator);
			keys.Clear ();
			background.Clear ();
			downloads.Clear ();
			NeedsDiscovery = true;
		}

		/// <summary>
		/// Discovers the authenticated account's namespace tree and schedules background inventories.
		/// </summary>
		/// <remarks>
		/// The folder queue owns the borrowed client. No namespace replaces the previous tree
		/// until all LIST commands succeed. STATUS supplies badges, never inventory checkpoints.
		/// Repeated polls preserve work left by a handoff, including previously opened labels.
		/// </remarks>
		/// <param name="client">The account's authenticated reader or independent status connection.</param>
		/// <param name="visible">Paths to poll individually without LIST-STATUS, or null for initial discovery.</param>
		/// <param name="cancellationToken">Cancellation before the complete hierarchy is committed.</param>
		/// <returns>The published tree including pending Seen changes.</returns>
		internal async Task<IReadOnlyList<ImapFolderInfo>> DiscoverAsync (ImapClient client, string[]? visible, CancellationToken cancellationToken)
		{
			var folders = new Dictionary<string, IMailFolder> (StringComparer.Ordinal);
			bool batch = client.Capabilities.Contains (ImapCapability.ListStatus);
			var items = batch ? StatusItems.Unread : StatusItems.None;

			if (client.PersonalNamespaces.Count == 0 && client.SharedNamespaces.Count == 0 && client.OtherNamespaces.Count == 0)
				throw new InvalidDataException ("No IMAP namespace was available for folder discovery.");
			foreach (var ns in client.PersonalNamespaces.Concat (client.SharedNamespaces).Concat (client.OtherNamespaces)) {
				foreach (var folder in await client.GetFoldersAsync (ns, items, false, cancellationToken).ConfigureAwait (false)) {
					if (folder.FullName.Length != 0 && !folder.IsNamespace)
						folders[folder.FullName] = folder;
				}
			}

			var counts = new Dictionary<string, int> (StringComparer.Ordinal);

			if (batch) {
				foreach (var folder in folders.Values.Where (folder => Selectable (folder) && !folder.IsOpen))
					counts[folder.FullName] = folder.Unread;
			}
			folders.TryAdd ("INBOX", client.Inbox);
			if (!batch || !counts.ContainsKey ("INBOX")) {
				var names = batch ? ["INBOX"] : visible ?? folders.Keys.ToArray ();
				var missing = names.Where (name => folders.TryGetValue (name, out var folder) && Selectable (folder) && !folder.IsOpen).ToArray ();

				foreach (var pair in await ImapInbox.VisibleUnreadAsync (client, missing, cancellationToken).ConfigureAwait (false))
					counts[pair.Key] = pair.Value;
			}

			var entries = new List<(Guid, string, char, FolderAttributes, int?)> (folders.Count);

			foreach (var folder in folders.Values) {
				cancellationToken.ThrowIfCancellationRequested ();
				entries.Add ((Bind (folder.FullName).Key, folder.FullName, folder.DirectorySeparator, folder.Attributes,
					counts.TryGetValue (folder.FullName, out int unread) ? unread : null));
			}

			store.Value.SaveImapHierarchy (entries, cancellationToken);
			var saved = ReadFolders (cancellationToken);

			NeedsDiscovery = false;
			BackgroundProblem = null;
			background.RemoveAll (name => !folders.TryGetValue (name, out var folder) || !Selectable (folder));
			downloads.Clear ();

			foreach (var role in new[] { FolderAttributes.All, FolderAttributes.Junk, FolderAttributes.Trash, FolderAttributes.Inbox, FolderAttributes.Archive }) {
				foreach (var folder in saved.Where (folder => (folder.Attributes & role) != 0))
					Schedule (folder);
			}

			foreach (var folder in saved.Where (folder => folder.HasInventory || folder.DownloadsEnabled || folder.FullName == Account.Archive ||
				folder.FullName == Account.Drafts || folder.FullName == Account.Sent || folder.FullName == "INBOX"))
				Schedule (folder);

			return saved;
		}

		static bool Selectable (IMailFolder folder)
		{
			return folder.Exists && (folder.Attributes & FolderAttributes.NoSelect) == 0;
		}

		void Schedule (ImapFolderInfo folder)
		{
			if ((folder.Attributes & FolderAttributes.NoSelect) != 0)
				return;

			if (!background.Contains (folder.FullName))
				background.Add (folder.FullName);

			if (folder.DownloadsEnabled && !downloads.Contains (folder.FullName))
				downloads.Add (folder.FullName);
		}

		/// <summary>
		/// Saves an account default or folder override and schedules affected selectable mailboxes.
		/// </summary>
		/// <remarks>
		/// Run on the folder queue. A null policy restores inheritance. Existing bytes survive
		/// policy changes and a later discovery rebuilds this work list after a restart.
		/// </remarks>
		/// <returns>The saved folder tree with the new effective policies.</returns>
		internal IReadOnlyList<ImapFolderInfo> SetDownloadPolicy (Guid? folderKey, ImapDownloadPolicy? policy)
		{
			store.Value.SetImapDownloadPolicy (policy, folderKey);

			var folders = ReadFolders ();

			foreach (var folder in folders) {
				if (folderKey.HasValue && folder.Key != folderKey)
					continue;

				if (folder.DownloadsEnabled)
					Schedule (folder);
				else
					downloads.Remove (folder.FullName);
			}

			return folders;
		}

		/// <summary>
		/// Refreshes the tree on the retained connection after the selected folder is visible.
		/// A rejected LIST leaves the last complete hierarchy available until the next poll.
		/// </summary>
		internal async Task<IReadOnlyList<ImapFolderInfo>> DiscoverAfterSelectionAsync (CancellationToken cancellationToken)
		{
			var client = await ClientAsync (cancellationToken).ConfigureAwait (false);

			try {
				return await DiscoverAsync (client, null, cancellationToken).ConfigureAwait (false);
			} catch (Exception ex) when (client.IsAuthenticated && ex is ImapCommandException or FolderNotFoundException or InvalidDataException) {
				NeedsDiscovery = false;
				BackgroundProblem = ex.Message;
				return ReadFolders (cancellationToken);
			}
		}

		/// <summary>
		/// Polls without replacing another account's reader or sending STATUS on a selected mailbox.
		/// </summary>
		/// <returns>The saved tree and an optional Inbox arrival watermark for notifications.</returns>
		internal async Task<(IReadOnlyList<ImapFolderInfo> Folders, (uint Validity, uint Next)? Inbox)> PollAsync (
			string[] visible, bool checkInbox, CancellationToken cancellationToken)
		{
			using var client = ImapDiagnostics.CreateClient ();
			(uint, uint)? inbox = null;

			await AccountSignIn.ConnectIndependentClientAsync (book, Account, client, cancellationToken).ConfigureAwait (false);
			var folders = await DiscoverAsync (client, visible, cancellationToken).ConfigureAwait (false);

			if (checkInbox) {
				await client.Inbox.StatusAsync (StatusItems.UidValidity | StatusItems.UidNext, cancellationToken).ConfigureAwait (false);
				if (client.Inbox.UidNext is { } next)
					inbox = (client.Inbox.UidValidity, next.Id);
			}
			await client.DisconnectAsync (true, cancellationToken).ConfigureAwait (false);
			return (folders, inbox);
		}

		/// <summary>
		/// Borrows the account's authenticated session, signing in without refreshing the legacy cache.
		/// </summary>
		/// <remarks>
		/// Call only after the previous folder operation releases the connection. The queue's
		/// ReaderConnection owns the returned client, including after cancellation of a later command.
		/// </remarks>
		internal async Task<ReplicaImapClient> ClientAsync (CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();
			if (connection.For (Account.Id) is ReplicaImapClient retained) {
				// Interactive sign-in hands off an authenticated but not yet selected client.
				if (session != retained)
					await KeepAsync (retained, cancellationToken).ConfigureAwait (false);
				return retained;
			}

			var client = new ReplicaImapClient ();

			try {
				await AccountSignIn.ConnectIndependentClientAsync (book, Account, client, cancellationToken).ConfigureAwait (false);
				await KeepAsync (client, cancellationToken).ConfigureAwait (false);
				return client;
			} catch {
				client.Dispose ();
				throw;
			}
		}

		/// <summary>
		/// Enables incremental synchronization on a newly authenticated session before the first selection.
		/// </summary>
		/// <remarks>
		/// A tagged ENABLE refusal leaves ordinary UID reconciliation available. The caller owns the
		/// client until this succeeds, after which the folder queue owns it through ReaderConnection.
		/// </remarks>
		internal async Task KeepAsync (ReplicaImapClient client, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();
			if (client.Capabilities.Contains (ImapCapability.QuickResync)) {
				try {
					await client.EnableAsync (ImapFeatures.QuickResync, cancellationToken).ConfigureAwait (false);
				} catch (ImapCommandException) {
					ActionTiming.Connection (client).Mark ("replica.qresync-rejected");
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();
			background.Clear ();
			downloads.Clear ();
			BackgroundProblem = null;
			NeedsDiscovery = true;

			if (client.Capabilities.Contains (ImapCapability.GMailExt1) &&
				(client.Capabilities.Contains (ImapCapability.SpecialUse) || client.Capabilities.Contains (ImapCapability.XList))) {
				foreach (var role in new[] { SpecialFolder.All, SpecialFolder.Junk, SpecialFolder.Trash }) {
					if (client.GetFolder (role) is { Exists: true } folder && (folder.Attributes & FolderAttributes.NoSelect) == 0 &&
						!background.Contains (folder.FullName))
						background.Add (folder.FullName);
				}
			}

			if (connection.For (Account.Id) != client)
				connection.Keep (Account.Id, client);

			session = client;
			client.Disconnected += Disconnected;
		}

		void Disconnected (object? sender, DisconnectedEventArgs args)
		{
			if (sender == session) {
				session = null;
				Observe (null);
			}
		}

		void Changed (object? sender, EventArgs args)
		{
			changed = true;
		}

		void Opened (object? sender, EventArgs args)
		{
			// QRESYNC changes are part of the new selection. A reselect outside inventory
			// still invalidates the saved epoch, even if no flags were reported.
			changed = false;
		}

		// FETCH and the final response to DONE can consume changes outside the next IDLE batch.
		void Observe (IMailFolder? folder)
		{
			if (observed == folder)
				return;

			if (observed != null) {
				observed.Opened -= Opened;
				observed.UidValidityChanged -= Changed;
				observed.UidNextChanged -= Changed;
				observed.HighestModSeqChanged -= Changed;
				observed.MessageFlagsChanged -= Changed;
				observed.MessageLabelsChanged -= Changed;
				observed.ModSeqChanged -= Changed;
			}

			observed = folder;
			if (folder == null)
				return;

			folder.Opened += Opened;
			folder.UidValidityChanged += Changed;
			folder.UidNextChanged += Changed;
			folder.HighestModSeqChanged += Changed;
			folder.MessageFlagsChanged += Changed;
			folder.MessageLabelsChanged += Changed;
			folder.ModSeqChanged += Changed;
		}

		async Task RefreshInventoryAsync (ReplicaImapClient client, string name, CancellationToken cancellationToken, bool reselect = false)
		{
			var (replica, key) = Bind (name);
			var folder = await client.GetFolderAsync (name, cancellationToken).ConfigureAwait (false);

			if (folder.FullName != name)
				throw new InvalidOperationException ("The selected mailbox does not match the replica folder.");
			if (!folder.IsOpen || reselect && !folder.Supports (FolderFeature.ModSequences))
				await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

			var epoch = MailboxPositions.Epoch.Observe (folder);

			if (client == session) {
				Observe (folder);
				observedRevision = null;
			}

			for (int attempt = 0; ; attempt++) {
				long membership = epoch.MembershipRevision;

				if (client == session)
					changed = false;

				try {
					await replica.SynchronizeImapFolderAsync (key, folder, client.Capabilities, cancellationToken).ConfigureAwait (false);

					if (client == session)
						observedRevision = epoch.Revision;

					return;
				} catch (InvalidOperationException) when (attempt == 0 && folder.IsOpen && epoch.MembershipRevision != membership) {
					// Restart a displaced UID inventory once, never the journal pass that follows it.
					ActionTiming.Connection (client).Mark ("replica.inventory-changed");
				}
			}
		}

		/// <summary>
		/// Reconciles the exact mailbox changed by an independent delivery connection.
		/// </summary>
		/// <remarks>
		/// Run on the folder queue, outside the archive's submission and filing callbacks.
		/// Observe server-assigned UIDs and flags even when APPEND supplied no receipt or
		/// the server saved its own copy. Never replay edits or replace another account's
		/// reader. A failed refresh leaves delivery complete and inventory retryable.
		/// </remarks>
		internal async Task RefreshDeliveryAsync (string name, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (connection.For (Account.Id) is ReplicaImapClient) {
				var client = await ClientAsync (cancellationToken).ConfigureAwait (false);

				await RefreshInventoryAsync (client, name, cancellationToken, reselect: true).ConfigureAwait (false);
			} else {
				using var client = new ReplicaImapClient ();

				await AccountSignIn.ConnectIndependentClientAsync (book, Account, client, cancellationToken).ConfigureAwait (false);
				await RefreshInventoryAsync (client, name, cancellationToken).ConfigureAwait (false);
			}

			background.Remove (name);
			ScheduleSelectedDownload (name);
		}

		// The first selected result has already been published. Only the serialized queue
		// can switch selections; keep unfinished folders scheduled across a graceful handoff.
		async Task RefreshBackgroundAsync (ReplicaImapClient client, CancellationToken yieldToken, CancellationToken cancellationToken)
		{
			while (background.Count != 0) {
				string name = background[0];

				yieldToken.ThrowIfCancellationRequested ();
				try {
					await RefreshInventoryAsync (client, name, cancellationToken).ConfigureAwait (false);
				} catch (Exception ex) when (client.IsAuthenticated && !ImapWatchRecovery.IsTransportFailure (ex) &&
					ex is ImapCommandException or FolderNotFoundException or InvalidDataException or InvalidOperationException) {
					BackgroundProblem ??= ex.Message;
					downloads.Remove (name);
				}
				background.RemoveAt (0);
			}
		}

		void ScheduleSelectedDownload (string name)
		{
			var (replica, key) = Bind (name);
			var policy = replica.ReadImapDownloadPolicy (key) ?? replica.ReadImapDownloadPolicy ();

			downloads.Remove (name);

			if (policy is { Window: not ImapDownloadWindow.OnDemand })
				downloads.Insert (0, name);
		}

		// Finish inventory before payloads. Each yield of the storage iterator is a safe
		// handoff point: no command is outstanding and the prefix is already durable.
		async Task DownloadAsync (ReplicaImapClient client, string name, IProgress<(string Folder, int Complete, ImapMimeSection Part)>? progress,
			CancellationToken yieldToken, CancellationToken cancellationToken)
		{
			var (replica, key) = Bind (name);
			long lastReport = 0;
			int complete = 0;

			try {
				var folder = await client.GetFolderAsync (name, cancellationToken).ConfigureAwait (false);

				if (folder.FullName != name)
					throw new InvalidOperationException ("The selected mailbox does not match the replica folder.");

				if (!folder.IsOpen)
					await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

				yieldToken.ThrowIfCancellationRequested ();

				await foreach (var item in replica.PrefetchImapFolderAsync (Account.Id, key, folder, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait (false)) {
					yieldToken.ThrowIfCancellationRequested ();

					if (folder == observed && changed)
						return;

					if (item.Section.IsComplete)
						complete++;

					if (progress != null && (lastReport == 0 || Stopwatch.GetElapsedTime (lastReport).TotalMilliseconds >= 250)) {
						progress.Report ((name, complete, item.Section));
						lastReport = Stopwatch.GetTimestamp ();
					}
				}
			} catch (Exception ex) when (client.IsAuthenticated && !ImapWatchRecovery.IsTransportFailure (ex) &&
				ex is ImapCommandException or FolderNotFoundException or MessageNotFoundException or InvalidDataException or InvalidOperationException) {
				BackgroundProblem ??= ex.Message;
			}

			downloads.Remove (name);
		}

		/// <summary>
		/// Refreshes the foreground inventory before resolving queued work against live occurrences.
		/// </summary>
		/// <remarks>
		/// On the folder queue, make one dependency-aware journal pass, including edits
		/// rebound to a different Gmail placement. Leave read-only mailboxes pending. No mailbox
		/// selection is promised on return, and no held edit is automatically discarded.
		/// </remarks>
		/// <returns>The oldest remaining edit, or null when the journal is empty.</returns>
		internal async Task<PendingImapEdit?> SynchronizeAsync (string name, CancellationToken cancellationToken)
		{
			var client = await ClientAsync (cancellationToken).ConfigureAwait (false);

			await RefreshInventoryAsync (client, name, cancellationToken).ConfigureAwait (false);

			background.Remove (name);
			ScheduleSelectedDownload (name);

			return await ReplayAsync (cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Resolves live predicates for a foreground search on the serialized reader connection.
		/// </summary>
		/// <remarks>
		/// Finish every inventory before collecting UID sets so all evidence describes one
		/// replica revision. Each conversation condition is resolved in its own mailbox.
		/// No legacy cache, journal replay or MIME download is involved.
		/// </remarks>
		internal async Task<Dictionary<Guid, MailSearchPlan[]>> ResolveSearchAsync (
			(Location Target, string Path, FolderQuery Query)[] scope, CancellationToken cancellationToken)
		{
			if (scope.Length == 0 || scope.Any (item => item.Target.Account != Account || item.Query.Natural != null ||
				item.Query.Plan?.UsesReplicaLabels == true || item.Query.ReplicaPlan != null))
				throw new InvalidOperationException ("Select a foreground search from this IMAP account.");

			var client = await ClientAsync (cancellationToken).ConfigureAwait (false);
			var submitted = scope[0].Query;
			var filter = submitted.SearchesThreads ? new MailSearchPlan.ConversationFilter (submitted.Plan!, submitted.Filter) : null;
			var answers = new Dictionary<Guid, MailSearchPlan[]> ();
			var requests = new List<(string Name, FolderQuery[] Conditions)> (scope.Length);

			foreach (var (target, _, query) in scope) {
				var conditions = filter == null ? [query with { Filter = FolderFilter.All }] : filter.Conditions.Select (query.ForThread).ToArray ();

				foreach (var condition in conditions) {
					if (!condition.CanSearchReplica)
						condition.Criteria (false, client.Capabilities);
				}

				requests.Add ((target.Folder, conditions));
			}

			foreach (var (name, _) in requests) {
				if (observed is { IsOpen: true } current && current.FullName == name && !changed &&
					observedRevision == MailboxPositions.Epoch.Observe (current).Revision && ReferenceEquals (client.SyncRoot, current.SyncRoot))
					continue;

				await RefreshInventoryAsync (client, name, cancellationToken).ConfigureAwait (false);
			}

			foreach (var (name, conditions) in requests) {
				var folder = await client.GetFolderAsync (name, cancellationToken).ConfigureAwait (false);
				var key = Bind (name).Key;
				var plans = new MailSearchPlan[conditions.Length];

				if (!folder.IsOpen)
					await folder.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

				for (int i = 0; i < conditions.Length; i++) {
					var condition = conditions[i];
					var plan = condition.Plan;

					if (plan != null && !condition.NeedsReplicaServer (client.Capabilities, true)) {
						plans[i] = plan;
						continue;
					}

					var criteria = condition.Criteria (false, !condition.CanSearchReplica || condition.PrefersServer (client.Capabilities) ?
						client.Capabilities : null);

					plans[i] = await Store.ResolveImapSearchAsync (key, folder, client.Capabilities, criteria.With, criteria.Without,
						plan?.ReferenceTime ?? default, cancellationToken).ConfigureAwait (false);
				}

				answers.Add (key, plans);
			}

			return answers;
		}

		/// <summary>
		/// Captures the Junk or Trash inventory before confirmation, regardless of the view filter.
		/// </summary>
		/// <remarks>
		/// Run on the folder queue. A complete inventory is available offline. An unfinished
		/// inventory must be synchronized before the user can authorize its removal.
		/// </remarks>
		internal async Task<ImapReplicaPage> CaptureEmptyFolderAsync (string name, Guid key, CancellationToken cancellationToken)
		{
			if (name == Account.Sent || name == Account.Drafts || name == Account.Archive || Bind (name).Key != key)
				throw new MailboxPositionsChangedException ();

			var folder = ReadFolders (cancellationToken).SingleOrDefault (item => item.Key == key && item.FullName == name);

			if (folder == null || !FolderEmptying.CanEmpty (folder.Attributes))
				throw new InvalidOperationException ("Only designated Junk and Trash folders can be emptied.");

			if (!folder.Count.HasValue) {
				await SynchronizeAsync (name, cancellationToken).ConfigureAwait (false);
				folder = ReadFolders (cancellationToken).SingleOrDefault (item => item.Key == key && item.FullName == name);
			}

			if (folder?.SupportsUidPlus != true || !FolderEmptying.CanEmpty (folder.Attributes))
				throw new InvalidOperationException ("Empty Folder requires a Junk or Trash mailbox and UIDPLUS.");

			var page = Store.ReadImapPage ([key], 0, int.MaxValue);

			cancellationToken.ThrowIfCancellationRequested ();
			if (!page.IsComplete || Store.FindImapFolderKey (name) != key)
				throw new MailboxPositionsChangedException ();

			return page;
		}

		/// <summary>
		/// Queues Seen for all unread messages in the exact mailbox, including hidden deleted rows.
		/// </summary>
		/// <remarks>
		/// A complete inventory works offline. Otherwise the folder queue must first finish
		/// synchronization. Never send an unbounded STORE that could capture later arrivals.
		/// </remarks>
		internal async Task QueueFolderReadAsync (string name, CancellationToken cancellationToken)
		{
			var source = new ReplicaFolderSource (this, name, false);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.Unread, SearchSyntax.Outlook, false);
			var result = await source.QueryCachedAsync (query, cancellationToken).ConfigureAwait (false);

			if (result.Replica?.IsComplete != true) {
				await SynchronizeAsync (name, cancellationToken).ConfigureAwait (false);
				result = await source.QueryCachedAsync (query, cancellationToken).ConfigureAwait (false);
			}

			if (result.Replica is not { IsComplete: true, Unconfirmed: 0 })
				throw new InvalidOperationException ("The mailbox inventory is incomplete.");

			if (result.Count > 0)
				await source.QueueFlagsAsync (result, [(0, result.Count)], [], MessageFlags.Seen, true, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Reconciles a new connection or waits for the selected mailbox to change before refreshing it.
		/// </summary>
		/// <remarks>
		/// Only the folder queue may call this method. IDLE or NOOP notifications invalidate the
		/// inventory; their sequence numbers are never action targets. A foreground command or
		/// replay can switch mailboxes. Restore that selection without starting a second replay
		/// pass just because the first one left a different folder open. Before waiting, process
		/// the inventories scheduled by discovery or a subsequent status poll, followed by
		/// policy-selected MIME downloads. A handoff leaves unfinished mailboxes scheduled.
		/// Recheck the foreground inventory and any edits rebound to those new placements.
		/// </remarks>
		/// <param name="name">Exact name of the foreground mailbox.</param>
		/// <param name="yieldToken">Ends IDLE gracefully when another queue owner is waiting.</param>
		/// <param name="cancellationToken">Interrupts active commands for foreground work or shutdown.</param>
		/// <param name="progress">Optional committed section counts and current prefix for this mailbox pass.</param>
		/// <returns>The oldest outstanding edit after the update, or null if none remain.</returns>
		internal async Task<PendingImapEdit?> WaitForUpdateAsync (string name, CancellationToken yieldToken, CancellationToken cancellationToken,
			IProgress<(string Folder, int Complete, ImapMimeSection Part)>? progress = null)
		{
			yieldToken.ThrowIfCancellationRequested ();
			cancellationToken.ThrowIfCancellationRequested ();

			if (connection.For (Account.Id) is not ReplicaImapClient client || observed is not { } folder ||
				folder.FullName != name || !ReferenceEquals (folder.SyncRoot, client.SyncRoot))
				return await SynchronizeAsync (name, cancellationToken).ConfigureAwait (false);

			if (changed || !folder.IsOpen || observedRevision != MailboxPositions.Epoch.Observe (folder).Revision) {
				await RefreshInventoryAsync (client, name, cancellationToken).ConfigureAwait (false);
				ScheduleSelectedDownload (name);
				return store.Value.ReadOldestImapEdit ();
			}

			background.Remove (name);

			if (background.Count != 0) {
				await RefreshBackgroundAsync (client, yieldToken, cancellationToken).ConfigureAwait (false);

				yieldToken.ThrowIfCancellationRequested ();

				return await SynchronizeAsync (name, cancellationToken).ConfigureAwait (false);
			}

			if (downloads.Count != 0) {
				bool selected = downloads.Contains (name);

				await DownloadAsync (client, selected ? name : downloads[0], progress, yieldToken, cancellationToken).ConfigureAwait (false);
				yieldToken.ThrowIfCancellationRequested ();

				if (!selected) {
					// Restoring a selection after a payload transfer is not another journal pass.
					await RefreshInventoryAsync (client, name, cancellationToken).ConfigureAwait (false);
					ScheduleSelectedDownload (name);
				}

				return store.Value.ReadOldestImapEdit ();
			}

			while (store.Value.UpdateImapBodyIndex (32, cancellationToken) != 0)
				yieldToken.ThrowIfCancellationRequested ();

			var session = client.CreateIdleSession ();

			while (!changed) {
				var changes = await ImapWatchRecovery.WaitForChangesAsync (client, session, yieldToken, cancellationToken).ConfigureAwait (false);

				if (changes.Events.Any (change => change.Folder == folder))
					changed = true;
			}

			yieldToken.ThrowIfCancellationRequested ();

			return await SynchronizeAsync (name, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Replays committed changes only when this account already has a live queue connection.
		/// </summary>
		/// <returns>The first unresolved edit, or null if none remain.</returns>
		internal async Task<PendingImapEdit?> ReplayAsync (CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();
			var replica = store.Value;

			if (connection.For (Account.Id) is ReplicaImapClient client)
				return await replica.ReplayImapAccountAsync (Account.Id, client, cancellationToken).ConfigureAwait (false);

			return replica.ReadOldestImapEdit ();
		}

		/// <summary>
		/// Synchronizes pending changes from a combined view or a confirmed account review.
		/// </summary>
		/// <remarks>
		/// Run on the folder queue. When another account owns the retained reader, open a temporary
		/// connection instead of displacing it. A failed sign-in leaves the journal intact.
		/// </remarks>
		/// <param name="cancellationToken">Cancels connection and replay without rolling back committed steps.</param>
		/// <param name="reviewed">The exact store shown in the recovery dialog, or null for the active replica.</param>
		/// <returns>The oldest remaining edit, or null if no edits remain.</returns>
		internal async Task<PendingImapEdit?> ReplayCombinedAsync (CancellationToken cancellationToken, OfflineMailStore? reviewed = null)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var replica = reviewed ?? Store;

			if (connection.For (Account.Id) is ReplicaImapClient) {
				var retained = await ClientAsync (cancellationToken).ConfigureAwait (false);

				return await replica.ReplayImapAccountAsync (Account.Id, retained, cancellationToken).ConfigureAwait (false);
			}

			using var client = new ReplicaImapClient ();

			await AccountSignIn.ConnectIndependentClientAsync (book, Account, client, cancellationToken).ConfigureAwait (false);
			return await replica.ReplayImapAccountAsync (Account.Id, client, cancellationToken).ConfigureAwait (false);
		}
	}
}
