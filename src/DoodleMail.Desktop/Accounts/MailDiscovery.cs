// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Net.Sockets;
using DoodleMail.Storage;
using DnsClient;
using DnsClient.Protocol;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using TlsAuthenticationException = System.Security.Authentication.AuthenticationException;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Identifies the target and TLS mode advertised by a mail SRV record.
	/// </summary>
	/// <remarks>
	/// The port alone does not select the handshake: implicit TLS starts immediately, whereas STARTTLS upgrades an established protocol connection.
	/// </remarks>
	/// <param name="Host">DNS target hostname without its trailing dot.</param>
	/// <param name="Port">Target TCP port.</param>
	/// <param name="StartTls">True to upgrade with STARTTLS; false for TLS on connect.</param>
	internal sealed record Endpoint (string Host, int Port, bool StartTls);

	/// <summary>
	/// Holds selectable mailboxes and the current or suggested filing destinations.
	/// </summary>
	/// <remarks>
	/// A suggestion is not an assignment. A role can remain unset when multiple folders match or when the user explicitly leaves it unassigned.
	/// </remarks>
	/// <param name="Names">Full selectable mailbox names.</param>
	/// <param name="Sent">Sent-mail destination, or null if unset and no unique suggestion exists.</param>
	/// <param name="Drafts">Draft destination, or null if unset and no unique suggestion exists.</param>
	internal sealed record FolderChoices (string[] Names, string? Sent, string? Drafts);

	/// <summary>
	/// Discovers mail service endpoints and suggests IMAP filing folders.
	/// </summary>
	/// <remarks>
	/// Service discovery finds connection candidates. IMAP folder discovery instead examines selectable mailboxes and role attributes, using a name hint only when it identifies one folder.
	/// </remarks>
	internal static class MailDiscovery
	{
		/// <summary>
		/// Looks up incoming mail service SRV records for an email domain.
		/// </summary>
		/// <remarks>
		/// Tries implicit TLS before STARTTLS. Within the lowest-priority group it selects a target by SRV weight.
		/// </remarks>
		/// <param name="address">Email address containing the DNS domain to query.</param>
		/// <param name="pop">True for POP3; false for IMAP.</param>
		/// <param name="cancellationToken">Cancellation token for DNS queries.</param>
		/// <returns>The selected endpoint, or null if neither service has usable records.</returns>
		/// <exception cref="ArgumentException">
		/// The address does not contain a usable DNS domain.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// DNS returned an error other than a nonexistent domain.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The lookup was canceled.
		/// </exception>
		public static Task<Endpoint?> FindAsync (string address, bool pop, CancellationToken cancellationToken)
		{
			return FindServiceAsync (address, pop ? "_pop3" : "_imap", cancellationToken);
		}

		static async Task<Endpoint?> FindServiceAsync (string address, string service, CancellationToken cancellationToken)
		{
			int at = address.LastIndexOf ('@');

			if (at < 1 || at == address.Length - 1)
				throw new ArgumentException ("Enter an email address to discover its provider.");

			string domain = new IdnMapping ().GetAscii (address[(at + 1)..]);

			if (Uri.CheckHostName (domain) != UriHostNameType.Dns || !domain.Contains ('.'))
				throw new ArgumentException ("Enter a valid email domain.");

			var dns = new LookupClient ();

			foreach (bool startTls in new[] { false, true }) {
				string name = service + (startTls ? "" : "s") + "._tcp." + domain.TrimEnd ('.') + ".";
				var response = await dns.QueryAsync (name, QueryType.SRV, cancellationToken: cancellationToken);

				if (response.Header.ResponseCode != DnsHeaderResponseCode.NoError && response.Header.ResponseCode != DnsHeaderResponseCode.NotExistentDomain)
					throw new InvalidOperationException ($"DNS lookup failed: {response.Header.ResponseCode}.");

				var records = response.Answers.SrvRecords ().Where (r => r.DomainName.Equals (DnsString.Parse (name)) &&
					r.Port > 0 && Uri.CheckHostName (r.Target.Value.TrimEnd ('.')) == UriHostNameType.Dns).ToList ();

				if (records.Count == 0)
					continue;

				int priority = records.Min (r => r.Priority);
				var group = records.Where (r => r.Priority == priority).ToList ();
				var sum = group.Sum (r => (long) r.Weight);
				var pick = sum == 0 ? group[Random.Shared.Next (group.Count)] : group[0];

				if (sum > 0) {
					var roll = Random.Shared.NextInt64 (sum);

					foreach (var candidate in group) {
						roll -= candidate.Weight;

						if (roll < 0) {
							pick = candidate;
							break;
						}
					}
				}

				return new Endpoint (pick.Target.Value.TrimEnd ('.'), pick.Port, startTls);
			}

			return null;
		}

		/// <summary>
		/// Locates an SRV endpoint and probes its advertised encrypted mail service.
		/// </summary>
		/// <remarks>
		/// Connects without sending credentials. A discovered endpoint can still be returned when the connection probe fails; consult the accompanying note.
		/// </remarks>
		/// <param name="address">Email address providing the lookup domain.</param>
		/// <param name="smtp">True to probe submission; false to probe IMAP.</param>
		/// <param name="cancellationToken">Cancellation token for discovery and connection.</param>
		/// <returns>The candidate, if found, and a diagnostic describing verification.</returns>
		/// <exception cref="OperationCanceledException">
		/// The caller canceled discovery.
		/// </exception>
		internal static async Task<(Endpoint? Endpoint, string Note)> SuggestEndpointAsync (string address, bool smtp, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			timeout.CancelAfter (TimeSpan.FromSeconds (8));
			string protocol = smtp ? "SMTP" : "IMAP";
			Endpoint? endpoint = null;

			try {
				// RFC 8314 uses _submissions for implicit TLS, _submission for STARTTLS.
				endpoint = await FindServiceAsync (address, smtp ? "_submission" : "_imap", timeout.Token);

				if (endpoint == null)
					return (null, $"No {protocol} SRV record; enter the provider's server.");

				using MailService probe = smtp ? new SmtpClient () : ImapDiagnostics.CreateClient ();

				await probe.ConnectAsync (endpoint.Host, endpoint.Port, endpoint.StartTls ? SecureSocketOptions.StartTls :
					SecureSocketOptions.SslOnConnect, timeout.Token);

				string auth = smtp ? (probe.AuthenticationMechanisms.Count == 0 ? "; AUTH not advertised" : "; AUTH advertised") : "";

				return (endpoint, $"{protocol}: {(endpoint.StartTls ? "STARTTLS" : "TLS")} verified{auth}.");
			} catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
				return (endpoint, $"{protocol} discovery timed out; verify settings manually.");
			} catch (Exception ex) when (ex is DnsResponseException or SocketException or IOException or
				TlsAuthenticationException or SslHandshakeException or TimeoutException or
				NotSupportedException or InvalidOperationException or ArgumentException or CommandException or ProtocolException) {
				return (endpoint, $"{protocol} settings could not be verified ({ex.GetType ().Name}).");
			}
		}

		/// <summary>
		/// Lists selectable personal mailboxes and determines sent and drafts choices.
		/// </summary>
		/// <remarks>
		/// MailKit exposes special-use roles as folder attributes. A unique role match takes precedence over conventional folder names; explicit choices are preserved.
		/// </remarks>
		/// <param name="client">Authenticated IMAP client whose personal namespaces to list.</param>
		/// <param name="account">Account containing any previous filing choices.</param>
		/// <param name="cancellationToken">Cancellation token for folder enumeration.</param>
		/// <returns>Full mailbox names with configured or suggested destinations.</returns>
		/// <exception cref="OperationCanceledException">
		/// Enumeration was canceled.
		/// </exception>
		public static async Task<FolderChoices> FoldersAsync (ImapClient client, MailAccount account, CancellationToken cancellationToken)
		{
			var folders = new Dictionary<string, (string Name, FolderAttributes Attributes)> (StringComparer.Ordinal);

			foreach (var ns in client.PersonalNamespaces) {
				foreach (var folder in await client.GetFoldersAsync (ns, cancellationToken: cancellationToken))
					folders[folder.FullName] = (folder.Name, folder.Attributes);
			}

			return Choices (account, folders);
		}

		/// <summary>
		/// Builds filing choices from locally known IMAP folders.
		/// </summary>
		/// <remarks>
		/// Applies the same role-selection rules as online discovery without connecting; folders not yet discovered may be absent.
		/// </remarks>
		/// <param name="account">Account owning the cache and any explicit folder choices.</param>
		/// <returns>Selectable cached names and configured or suggested filing destinations.</returns>
		internal static FolderChoices CachedFolders (MailAccount account)
		{
			if (ReplicaAccount.IsSelected (account, ReplicaAccount.SelectedId)) {
				var replica = new OfflineMailStore (ImapInbox.DirectoryFor (account), account.Id);

				return Choices (account, replica.ReadImapHierarchy ().ToDictionary (folder => folder.FullName,
					folder => (folder.FullName[(folder.FullName.LastIndexOf (folder.DirectorySeparator) + 1)..], folder.Attributes), StringComparer.Ordinal));
			}

			return Choices (account, ImapInbox.Folders (account).ToDictionary (offlineFolder => offlineFolder.FullName,
				offlineFolder => (offlineFolder.FullName[(offlineFolder.FullName.LastIndexOf (offlineFolder.DirectorySeparator) + 1)..], offlineFolder.Attributes), StringComparer.Ordinal));
		}

		static FolderChoices Choices (MailAccount account, Dictionary<string, (string Name, FolderAttributes Attributes)> folders)
		{
			var selectable = folders.Where (folder => (folder.Value.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0).ToArray ();

			return new FolderChoices (selectable.Select (folder => folder.Key).Order (StringComparer.OrdinalIgnoreCase).ToArray (),
				account.FoldersConfigured ? account.Sent : account.Sent ?? SuggestFolder (selectable, FolderAttributes.Sent, "Sent", "Sent Items", "Sent Messages", "Sent Mail"),
				account.FoldersConfigured ? account.Drafts : account.Drafts ?? SuggestFolder (selectable, FolderAttributes.Drafts, "Drafts", "Draft"));
		}

		static string? SuggestFolder (KeyValuePair<string, (string Name, FolderAttributes Attributes)>[] selectable, FolderAttributes role, params string[] aliases)
		{
			var matches = selectable.Where (folder => (folder.Value.Attributes & role) != 0).Take (2).ToArray ();

			if (matches.Length == 0)
				matches = selectable.Where (folder => aliases.Contains (folder.Value.Name, StringComparer.OrdinalIgnoreCase)).Take (2).ToArray ();

			return matches.Length == 1 ? matches[0].Key : null;
		}
	}
}
