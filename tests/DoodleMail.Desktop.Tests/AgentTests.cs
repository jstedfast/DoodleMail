// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using DoodleMail.Agents;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class AgentTests
	{
		/// <summary>
		/// Builds a request from the same test client across calls on an agent session.
		/// </summary>
		internal static JsonObject Call (string tool, JsonObject? arguments = null)
		{
			return new JsonObject { ["client"] = "Test client", ["tool"] = tool, ["arguments"] = arguments ?? new JsonObject () };
		}

		/// <summary>
		/// The default MCP mode and the legacy prose mode both honor explicit Gmail filters.
		/// </summary>
		[TestCase (null)]
		[TestCase ("keyword")]
		[TestCase ("semantic")]
		public void SearchRequestsRankExplicitTopicsAfterGmailFilters (string? mode)
		{
			var args = new JsonObject { ["query"] = "is:unread semantic:\"from Pat last month\"" };

			if (mode != null)
				args["mode"] = mode;

			var query = AgentRequest.Parse ("search_messages", args)!.CreateSearchQuery ();

			Assert.That (query.Syntax, Is.EqualTo (SearchSyntax.Gmail));
			Assert.That (query.Natural!.Topic, Is.EqualTo ("from Pat last month"));
			Assert.That (query.Criteria (false).Candidates, Is.SameAs (SearchQuery.NotSeen));
		}

		/// <summary>
		/// Invalid wire values never fall back to keyword search or trigger a permission prompt.
		/// </summary>
		[Test]
		public async Task InvalidSearchModesAreRejectedBeforeConsent ()
		{
			var session = new AgentSession ();
			var accounts = new Dictionary<string, AgentAccount> { ["local"] = new AgentAccount ("Archive") };

			foreach (var mode in new JsonNode?[] { "1", 1, "Hybrid", "unknown", null }) {
				var request = Call ("search_messages", new JsonObject { ["query"] = "roof", ["mode"] = mode });
				var response = await session.ExecuteAsync (request, accounts, [], UnexpectedPrompt, Unexpected, default);

				Assert.That (response["error"], Is.Not.Null);
			}
		}

		/// <summary>
		/// Hybrid infers unread status without MiniLM. Exact treats the same wording literally,
		/// and only an approved read can disclose the passage or follow a result handle.
		/// </summary>
		[Test]
		public async Task ScoutBodyModesRespectFolderAndExcerptGrants ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				using var unread = new MimeMessage { Subject = "Current", Body = new TextPart ("plain") { Text = "Assigned ZX-4821 to Cedar." } };
				using var seen = new MimeMessage { Subject = "Earlier", Body = new TextPart ("plain") {
					Text = new string ('x', 700) + " Unread mail about ZX-4821."
				} };
				using var other = new MimeMessage { Subject = "Other", Body = new TextPart ("plain") { Text = "Unread mail about ZX-4821-A." } };
				var session = new AgentSession ();
				var accounts = new Dictionary<string, AgentAccount> { ["local"] = new AgentAccount ("Archive") };
				var target = new Location (Destination.Inbox);
				var sent = new Location (Destination.Local, LocalId: LocalMailbox.Sent);
				AgentFolder[] folders = [new AgentFolder (target, "inbox", "Inbox"), new AgentFolder (sent, "sent", "Sent")];

				store.Connect ("localhost");
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var mailbox = new AgentMailbox (session, store, location => location == target ? new LocalFolderSource (inbox) :
					throw new AssertionException ("Searched outside the requested folder."), (_, query) => query, (_, _) => { }) {
					SemanticEnabled = () => false
				};

				inbox.Append (unread, MessageFlags.None);
				inbox.Append (seen, MessageFlags.Seen);
				inbox.Append (other, MessageFlags.None);

				var args = new JsonObject { ["query"] = "unread mail about ZX-4821", ["mode"] = "hybrid", ["folderId"] = "inbox" };
				var request = Call ("search_messages", args);
				var hybrid = await session.ExecuteAsync (request, accounts, folders, AllowLocal, mailbox.ExecuteAsync, default);
				var match = hybrid["messages"]!.AsArray ().Single ()!;

				Assert.That (hybrid["cachedOnly"]!.GetValue<bool> (), Is.True);
				Assert.That (match["subject"]!.GetValue<string> (), Is.EqualTo ("Current"));
				Assert.That (match["excerpt"], Is.Null);
				Assert.That (hybrid.ToJsonString (), Does.Not.Contain ("Cedar"));

				args["mode"] = "exact";
				args["includeExcerpts"] = true;
				args["query"] = "unread  mail about zx-4821";
				var denied = await session.ExecuteAsync (request, accounts, folders, Deny, Unexpected, default);

				Assert.That (denied["error"], Is.Not.Null);

				var exact = await session.ExecuteAsync (request, accounts, folders, AllowLocal, mailbox.ExecuteAsync, default);
				var literal = exact["messages"]!.AsArray ().Single ()!;
				var excerpt = literal["excerpt"]!.GetValue<string> ();
				var read = Call ("get_message", new JsonObject { ["messageId"] = literal["messageId"]!.GetValue<string> () });
				var body = await session.ExecuteAsync (read, accounts, folders, UnexpectedPrompt, mailbox.ExecuteAsync, default);

				Assert.That (literal["subject"]!.GetValue<string> (), Is.EqualTo ("Earlier"));
				Assert.That (excerpt, Does.Contain ("Unread mail about ZX-4821."));
				Assert.That (excerpt.Length, Is.LessThanOrEqualTo (512));
				Assert.That (body.ToJsonString (), Does.Contain ("Unread mail about ZX-4821."));

				args["mode"] = "semantic";
				var unavailable = await session.ExecuteAsync (request, accounts, folders, UnexpectedPrompt, mailbox.ExecuteAsync, default);

				Assert.That (unavailable["error"]!.GetValue<string> (), Does.Contain ("MiniLM"));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// MCP can return more than Scout's five prompt sources and reports a further verified match.
		/// </summary>
		[Test]
		public async Task ExactSearchHonorsTheMcpLimit ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var session = new AgentSession ();
				var accounts = new Dictionary<string, AgentAccount> { ["local"] = new AgentAccount ("Archive") };
				var folders = new[] { new AgentFolder (new Location (Destination.Inbox), "inbox", "Inbox") };
				var args = new JsonObject { ["query"] = "ZX-4821", ["mode"] = "exact", ["limit"] = 20 };
				var request = Call ("search_messages", args);

				store.Connect ("localhost");
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var mailbox = new AgentMailbox (session, store, _ => new LocalFolderSource (inbox), (_, query) => query, (_, _) => { }) {
					SemanticEnabled = () => throw new AssertionException ("Exact search should not require MiniLM.")
				};

				for (int i = 0; i < 20; i++) {
					using var message = new MimeMessage { Body = new TextPart ("plain") { Text = $"Update {i} for ZX-4821." } };

					inbox.Append (message, MessageFlags.None);
				}

				var full = await session.ExecuteAsync (request, accounts, folders, AllowLocal, mailbox.ExecuteAsync, default);

				Assert.That (full["messages"]!.AsArray (), Has.Count.EqualTo (20));
				Assert.That (full["limited"]!.GetValue<bool> (), Is.False);

				using var extra = new MimeMessage { Body = new TextPart ("plain") { Text = "Final update for ZX-4821." } };

				inbox.Append (extra, MessageFlags.None);
				foreach (int limit in new[] { 20, 1 }) {
					args["limit"] = limit;
					var truncated = await session.ExecuteAsync (request, accounts, folders, UnexpectedPrompt, mailbox.ExecuteAsync, default);

					Assert.That (truncated["messages"]!.AsArray (), Has.Count.EqualTo (limit));
					Assert.That (truncated["limited"]!.GetValue<bool> (), Is.True);
				}
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public async Task AccountListingIncludesCustomNamesOnlyForApprovedAccounts ()
		{
			var session = new AgentSession ();
			var personal = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "me@example.org", "imap.gmail.com", 993) {
				Description = " Personal Gmail ", DisplayName = "Sender Name"
			};
			var accounts = new Dictionary<string, AgentAccount> {
				["personal"] = new AgentAccount (personal),
				["other"] = new AgentAccount (personal with { Login = "other@example.org", Description = "  " }),
				["work"] = new AgentAccount ("work@example.org", "Work Gmail")
			};
			var result = await session.ExecuteAsync (Call ("list_accounts"), accounts, [], (_, request, _, choices, _) => {
				Assert.That (choices["personal"], Does.Contain ("Personal Gmail").And.Contain (personal.Label));
				return Task.FromResult<AgentGrant?> (new AgentGrant (["personal", "other"], request.Required, true));
			}, Unexpected, default);
			var listed = result["accounts"]!.AsArray ().ToDictionary (item => item!["accountId"]!.GetValue<string> (), item => item!.AsObject ());

			Assert.That (listed.Keys, Is.EquivalentTo (new[] { "personal", "other" }));
			Assert.That (listed["personal"]["name"]!.GetValue<string> (), Is.EqualTo (personal.Label));
			Assert.That (listed["personal"]["displayName"]!.GetValue<string> (), Is.EqualTo ("Personal Gmail"));
			Assert.That (listed["other"].ContainsKey ("displayName"), Is.False);
		}

		[Test]
		public async Task SearchPermissionIncludesListingButDoesNotExpandToOtherAccounts ()
		{
			var session = new AgentSession ();
			var accounts = new Dictionary<string, AgentAccount> { ["local"] = new AgentAccount ("Local Folders"), ["other"] = new AgentAccount ("Other") };
			var request = Call ("list_accounts");
			var first = await session.ExecuteAsync (request, accounts, [], AllowLocal, Unexpected, default);

			accounts.Add ("new", new AgentAccount ("New"));
			var repeated = await session.ExecuteAsync (request, accounts, [], UnexpectedPrompt, Unexpected, default);

			Assert.That (repeated.ToJsonString (), Is.EqualTo (first.ToJsonString ()));
			Assert.That (repeated["accounts"]!.AsArray (), Has.Count.EqualTo (1));
			Assert.That (repeated["accounts"]![0]!["accountId"]!.GetValue<string> (), Is.EqualTo ("local"));
			Assert.That ((await session.ExecuteAsync (Call ("list_folders"), accounts, [], UnexpectedPrompt, Unexpected, default))["folders"], Is.Not.Null);
			var scoped = Call ("list_folders", new JsonObject { ["accountId"] = "new" });

			Assert.That ((await session.ExecuteAsync (scoped, accounts, [], Deny, Unexpected, default))["error"], Is.Not.Null);
			Assert.That ((await new AgentSession ().ExecuteAsync (request, accounts, [], Deny, Unexpected, default))["error"], Is.Not.Null);

			request["client"] = "Different client";
			Assert.That ((await session.ExecuteAsync (request, accounts, [], UnexpectedPrompt, Unexpected, default))["error"], Is.Not.Null);
		}

		[Test]
		public async Task SearchAloneDoesNotGrantExcerptsAndOneTimeGrantsAreNotReused ()
		{
			var session = new AgentSession ();
			var accounts = new Dictionary<string, AgentAccount> { ["local"] = new AgentAccount ("Local Folders") };
			var request = Call ("search_messages", new JsonObject { ["query"] = "roof" });

			await session.ExecuteAsync (request, accounts, [], AllowLocal, (_, _, _, _) => Task.FromResult (new JsonObject ()), default);
			request["arguments"]!["includeExcerpts"] = true;
			Assert.That ((await session.ExecuteAsync (request, accounts, [], Deny, Unexpected, default))["error"], Is.Not.Null);

			await session.ExecuteAsync (request, accounts, [], (_, action, _, _, _) =>
				Task.FromResult<AgentGrant?> (new AgentGrant (["local"], action.Required, false)),
				(_, _, _, _) => Task.FromResult (new JsonObject ()), default);
			Assert.That ((await session.ExecuteAsync (request, accounts, [], Deny, Unexpected, default))["error"], Is.Not.Null);

			request["arguments"]!["limit"] = 21;
			Assert.That ((await session.ExecuteAsync (request, accounts, [], UnexpectedPrompt, Unexpected, default))["error"], Is.Not.Null);
		}

		[Test]
		public async Task ExcerptsRequireBothPermissionsOnTheSameAccount ()
		{
			var session = new AgentSession ();
			var local = new AgentFolder (new Location (Destination.Inbox), "inbox", "Inbox");
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", "imap.example.org", 993);
			var remote = new AgentFolder (new Location (Destination.Account, account), "remote", "Inbox");
			var accounts = new Dictionary<string, AgentAccount> { ["local"] = new AgentAccount ("Archive"), [remote.AccountId] = new AgentAccount (account) };
			var folders = new[] { local, remote };
			var request = Call ("search_messages", new JsonObject { ["query"] = "roof", ["includeExcerpts"] = true });

			await session.ExecuteAsync (Call ("list_accounts"), accounts, folders, (_, _, _, _, _) =>
				Task.FromResult<AgentGrant?> (new AgentGrant (["local", remote.AccountId], AgentPermissions.Search, true)), Unexpected, default);
			var denied = await session.ExecuteAsync (request, accounts, folders, (_, _, _, _, _) =>
				Task.FromResult<AgentGrant?> (new AgentGrant (["local"], AgentPermissions.ReadMessages, true)), Unexpected, default);

			Assert.That (denied["error"], Is.Not.Null);
			await session.ExecuteAsync (request, accounts, folders, AllowLocal, (_, _, _, _) => Task.FromResult (new JsonObject ()), default);
			await session.ExecuteAsync (request, accounts, folders, UnexpectedPrompt, (_, scope, _, _) => {
				Assert.That (scope, Is.EqualTo (new[] { local }));
				return Task.FromResult (new JsonObject ());
			}, default);
			request["arguments"]!["accountId"] = remote.AccountId;
			Assert.That ((await session.ExecuteAsync (request, accounts, folders, Deny, Unexpected, default))["error"], Is.Not.Null);
		}

		static Task<AgentGrant?> AllowLocal (string client, AgentRequest request, string? detail, Dictionary<string, string> accounts, CancellationToken cancellationToken)
		{
			return Task.FromResult<AgentGrant?> (new AgentGrant (["local"], request.Required, true));
		}

		static Task<AgentGrant?> Deny (string client, AgentRequest request, string? detail, Dictionary<string, string> accounts, CancellationToken cancellationToken)
		{
			return Task.FromResult<AgentGrant?> (null);
		}

		static Task<AgentGrant?> UnexpectedPrompt (string client, AgentRequest request, string? detail, Dictionary<string, string> accounts, CancellationToken cancellationToken)
		{
			throw new AssertionException ("Unexpected permission request.");
		}

		static Task<JsonObject> Unexpected (AgentRequest request, AgentFolder[] folders, SearchHit? hit, CancellationToken cancellationToken)
		{
			throw new AssertionException ("Unexpected mailbox access.");
		}

		[AvaloniaTest]
		public void ConsentActionsStayDistinctWithRedAccent ()
		{
			var dialog = new AgentConsentWindow ();
			var palette = new ThemePalette (AccentColorChoice.Red, false, false);

			try {
				dialog.Resources[nameof (ThemePalette.PrimaryButtonBackground)] = palette.PrimaryButtonBackground;
				dialog.Show ();

				var approve = ((ISolidColorBrush) dialog.Allow.Background!).Color;
				var deny = ((ISolidColorBrush) dialog.Deny.Background!).Color;

				Assert.That (approve.B, Is.GreaterThan (approve.R));
				Assert.That (deny.R, Is.GreaterThan (deny.B));
			} finally {
				dialog.Close ();
			}
		}

		[AvaloniaTest]
		public async Task ConsentTogglesAccountsAndOptionalConnectionPermissions ()
		{
			var owner = new Window ();
			var dialog = new AgentConsentWindow ();
			var accounts = new Dictionary<string, string> { ["local"] = "Local Folders", ["other"] = "Other" };
			var request = AgentRequest.Parse ("search_messages", new JsonObject { ["query"] = "roof" })!;

			try {
				owner.Show ();
				var decision = dialog.AskAsync (owner, "Test client", request, null, accounts, default);

				Assert.That (dialog.Allow.IsEnabled, Is.False);
				Assert.That (dialog.Connection.IsChecked, Is.True);
				Assert.That (dialog.Accounts.IsVisible, Is.False);
				Assert.That (dialog.Search.IsChecked, Is.True);
				Assert.That (dialog.AllPermissions.IsEnabled, Is.True);
				Assert.That (dialog.ReadMessages.IsChecked, Is.False);
				Assert.That (dialog.ReadConversations.IsChecked, Is.False);
				Assert.That (dialog.OpenMessages.IsChecked, Is.False);
				dialog.ShowAccounts.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				Assert.That (dialog.Accounts.IsVisible, Is.True);
				((CheckBox) dialog.Accounts.Children[0]).IsChecked = true;
				Assert.That (dialog.AllAccounts.IsChecked, Is.Null);
				Assert.That (dialog.AllAccounts.Content, Is.EqualTo ("1 of 2 accounts"));
				dialog.AllAccounts.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				Assert.That (dialog.AllAccounts.IsChecked, Is.True);
				dialog.AllAccounts.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				Assert.That (dialog.Allow.IsEnabled, Is.False);
				dialog.AllAccounts.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				Assert.That (dialog.Search.IsEnabled, Is.False);
				Assert.That (dialog.ReadMessages.IsEnabled, Is.True);
				dialog.AllPermissions.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				Assert.That (dialog.ReadMessages.IsChecked, Is.True);
				Assert.That (dialog.ReadConversations.IsChecked, Is.True);
				Assert.That (dialog.OpenMessages.IsChecked, Is.True);
				dialog.AllPermissions.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				Assert.That (dialog.Search.IsChecked, Is.True);
				dialog.ReadMessages.IsChecked = true;
				Assert.That (dialog.AllPermissions.IsChecked, Is.Null);
				dialog.Allow.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				var grant = await decision;

				Assert.That (grant!.Accounts, Is.EquivalentTo (accounts.Keys));
				Assert.That (grant.Permissions, Is.EqualTo (AgentPermissions.Search | AgentPermissions.ReadMessages));
				Assert.That (grant.Remember, Is.True);
			} finally {
				owner.Close ();
			}
		}

		[AvaloniaTest]
		public async Task SingleAccountStillRequiresSelectionAndOnceClearsOptionalPermissions ()
		{
			var owner = new Window ();
			var dialog = new AgentConsentWindow ();
			var accounts = new Dictionary<string, string> { ["local"] = "Archive" };
			var request = AgentRequest.Parse ("search_messages", new JsonObject { ["query"] = "roof", ["includeExcerpts"] = true })!;
			using var stop = new CancellationTokenSource ();

			try {
				owner.Show ();
				var decision = dialog.AskAsync (owner, "Test client", request, "roof", accounts, default);

				Assert.That (dialog.AccountSummary.IsVisible, Is.False);
				Assert.That (dialog.Accounts.IsVisible, Is.True);
				Assert.That (dialog.Allow.IsEnabled, Is.False);
				((CheckBox) dialog.Accounts.Children[0]).IsChecked = true;
				Assert.That (dialog.Search.IsEnabled || dialog.ReadMessages.IsEnabled, Is.False);
				dialog.AllPermissions.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				dialog.Once.IsChecked = true;
				Assert.That (dialog.AllPermissions.IsEnabled || dialog.OpenMessages.IsEnabled, Is.False);
				Assert.That (dialog.OpenMessages.IsChecked, Is.False);
				dialog.Allow.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				var grant = await decision;

				Assert.That (grant!.Remember, Is.False);
				Assert.That (grant.Permissions, Is.EqualTo (AgentPermissions.Search | AgentPermissions.ReadMessages));

				decision = new AgentConsentWindow ().AskAsync (owner, "Test client", request, null, accounts, stop.Token);
				stop.Cancel ();
				Assert.That (await decision, Is.Null);
			} finally {
				owner.Close ();
			}
		}

		[Test]
		public async Task CachedSearchAndReadsPreserveUnreadAndExcludeAttachments ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				using var message = new MimeMessage { Subject = "Roof repair", MessageId = "roof@example.org" };
				using var reply = new MimeMessage { Subject = "Re: Roof repair", InReplyTo = message.MessageId, Body = new TextPart ("plain") { Text = "Reply text" } };
				var session = new AgentSession ();
				var accounts = new Dictionary<string, AgentAccount> { ["local"] = new AgentAccount ("Archive") };
				var folders = new[] { new AgentFolder (new Location (Destination.Inbox), "inbox", "Inbox") };
				string? opened = null;

				store.Connect ("localhost");
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var mailbox = new AgentMailbox (session, store, _ => new LocalFolderSource (inbox), (_, query) => query, (_, text) => opened = text);

				message.Body = new Multipart ("mixed") {
					new TextPart ("plain") { Text = "Visible body" },
					new TextPart ("plain") { Text = "Attachment secret", ContentDisposition = new ContentDisposition ("attachment") }
				};
				var uid = inbox.Append (message, MessageFlags.None)!.Value;
				var search = Call ("search_messages", new JsonObject { ["query"] = "subject:roof" });
				var results = await session.ExecuteAsync (search, accounts, folders, (_, _, _, _, _) =>
					Task.FromResult<AgentGrant?> (new AgentGrant (["local"], AgentPermissions.Search | AgentPermissions.ReadMessages, true)),
					mailbox.ExecuteAsync, default);

				Assert.That (results.ToJsonString (), Does.Not.Contain ("Visible body"));
				var id = results["messages"]![0]!["messageId"]!.GetValue<string> ();
				var read = Call ("get_message", new JsonObject { ["messageId"] = id });
				var open = Call ("open_message", new JsonObject { ["messageId"] = id });
				var conversation = Call ("get_conversation", new JsonObject { ["messageId"] = id });

				Assert.That ((await new AgentSession ().ExecuteAsync (read, accounts, folders, UnexpectedPrompt, Unexpected, default))["error"], Is.Not.Null);
				var body = await session.ExecuteAsync (read, accounts, folders, UnexpectedPrompt, mailbox.ExecuteAsync, default);

				Assert.That (body.ToJsonString (), Does.Contain ("Visible body").And.Not.Contain ("Attachment secret"));
				Assert.That ((await session.ExecuteAsync (open, accounts, folders, Deny, Unexpected, default))["error"], Is.Not.Null);
				Assert.That ((await session.ExecuteAsync (conversation, accounts, folders, Deny, Unexpected, default))["error"], Is.Not.Null);
				var response = await session.ExecuteAsync (open, accounts, folders, AllowLocal, mailbox.ExecuteAsync, default);

				Assert.That (response.ToJsonString (), Is.EqualTo ("""{"opened":true}"""));
				Assert.That (opened, Does.Contain ("Visible body"));
				reply.References.Add (message.MessageId);
				inbox.Append (reply, MessageFlags.None);
				var thread = await session.ExecuteAsync (conversation, accounts, folders, AllowLocal, mailbox.ExecuteAsync, default);

				Assert.That (thread["messages"]!.AsArray (), Has.Count.EqualTo (2));
				Assert.That (thread.ToJsonString (), Does.Contain ("Reply text").And.Contain ("Visible body"));
				Assert.That (inbox.ReadRows ([uid.Id]).Single ().Unread, Is.True);
				inbox.Delete (uid.Id);
				Assert.That ((await session.ExecuteAsync (read, accounts, folders, UnexpectedPrompt, mailbox.ExecuteAsync, default))["error"], Is.Not.Null);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public async Task OnlyAnApprovedSingleMessageReadDownloadsAnUncachedBody ()
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", "imap.example.org", 993);
			var target = new Location (Destination.Account, account);
			var folder = new AgentFolder (target, "inbox", "Inbox");
			var accounts = new Dictionary<string, AgentAccount> { [folder.AccountId] = new AgentAccount ("Test") };
			var session = new AgentSession ();
			var root = Directory.CreateTempSubdirectory ();
			var directory = ImapInbox.DirectoryFor (account);
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			Assert.That (Directory.Exists (directory), Is.False);
			listener.Start ();
			var peer = ServeMessageAsync (listener, wire, stop.Token);

			try {
				using var store = new LocalStore (root.FullName);
				using var client = new ImapClient ();
				using var lease = SemanticIndexer.OpenCache (directory, account.Id, stop.Token);
				var cache = lease.Account;

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var inbox = cache.GetFolders ().Single (item => item.FullName == "INBOX");
				var page = await cache.RefreshFirstPageAsync (client, inbox.Key, [OrderBy.Index], 1, stop.Token);
				var key = page.Single ().Key;
				var row = ImapInbox.CachedHits (account, target.Folder, [key], stop.Token, null).Single ();
				var id = session.Remember (new SearchHit (target, folder.Path, row, null));
				var request = Call ("get_message", new JsonObject { ["messageId"] = id });
				int downloads = 0;
				var mailbox = new AgentMailbox (session, store, _ => throw new AssertionException ("Unexpected folder query."), (_, query) => query,
					(_, _) => throw new AssertionException ("Unexpected preview.")) {
					DownloadMessageAsync = async (hit, cancellationToken) => {
						var membership = ((InboxRow) hit.Entry).Key;

						Assert.That (hit.Folder, Is.EqualTo (target));
						Assert.That (membership, Is.EqualTo (key));
						downloads++;
						await ImapInbox.DownloadAsync (account, client, hit.Folder.Folder, membership, cancellationToken, null);
						return true;
					}
				};

				var denied = await session.ExecuteAsync (request, accounts, [folder], Deny, mailbox.ExecuteAsync, stop.Token);

				Assert.That (denied["error"], Is.Not.Null);
				Assert.That (downloads, Is.Zero);

				var first = await session.ExecuteAsync (request, accounts, [folder], (_, action, _, _, _) =>
					Task.FromResult<AgentGrant?> (new AgentGrant ([folder.AccountId], action.Required, true)), mailbox.ExecuteAsync, stop.Token);
				var repeated = await session.ExecuteAsync (request, accounts, [folder], UnexpectedPrompt, mailbox.ExecuteAsync, stop.Token);

				Assert.That (first["cachedOnly"]!.GetValue<bool> (), Is.False);
				Assert.That (first.ToJsonString (), Does.Contain ("Birthday sale").And.Not.Contain ("private attachment"));
				Assert.That (repeated["cachedOnly"]!.GetValue<bool> (), Is.True);
				Assert.That (repeated.ToJsonString (), Does.Contain ("Birthday sale"));
				Assert.That (downloads, Is.EqualTo (1));
				Assert.That (wire.Where (line => line.Contains ("BODY.PEEK[]")), Is.EqualTo (new[] { "UID FETCH 1 (BODY.PEEK[])" }));
				Assert.That (cache.GetCachedMembership (key)!.IsSeen, Is.False);
			} finally {
				await peer;
				root.Delete (true);
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		/// <summary>
		/// Serves a single unread offer with a separate attachment, recording all IMAP commands.
		/// </summary>
		internal static async Task ServeMessageAsync (TcpListener listener, List<string> wire, CancellationToken cancellationToken)
		{
			const string body = "Content-Type: multipart/mixed; boundary=m\r\n\r\n--m\r\nContent-Type: text/plain\r\n\r\nBirthday sale\r\n" +
				"--m\r\nContent-Type: text/plain\r\nContent-Disposition: attachment\r\n\r\nprivate attachment\r\n--m--\r\n";
			using var socket = await listener.AcceptTcpClientAsync (cancellationToken);
			using var stream = socket.GetStream ();
			using var reader = new StreamReader (stream, Encoding.ASCII);
			using var writer = new StreamWriter (stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };

			await writer.WriteLineAsync ("* PREAUTH [CAPABILITY IMAP4rev1 NAMESPACE] ready");

			while (await reader.ReadLineAsync (cancellationToken) is { } line) {
				var parts = line.Split (' ', 2);
				var command = parts[1];

				wire.Add (command);
				if (command == "NAMESPACE")
					await writer.WriteLineAsync ("* NAMESPACE ((\"\" \"/\")) NIL NIL");
				else if (command.StartsWith ("LIST "))
					await writer.WriteLineAsync ("* LIST (\\HasNoChildren) \"/\" INBOX");
				else if (command.StartsWith ("LSUB "))
					await writer.WriteLineAsync ("* LSUB () \"/\" INBOX");
				else if (command.StartsWith ("EXAMINE ")) {
					await writer.WriteLineAsync ("* 1 EXISTS\r\n* FLAGS (\\Seen)\r\n* OK [UIDVALIDITY 17] valid\r\n* OK [UIDNEXT 2] next");
					await writer.WriteLineAsync ($"{parts[0]} OK [READ-ONLY] selected");
					continue;
				} else if (command == "UID FETCH 1 (BODY.PEEK[])")
					await writer.WriteLineAsync ($"* 1 FETCH (UID 1 BODY[] {{{body.Length}}}\r\n{body})");
				else if (command.StartsWith ("UID FETCH 1 ") && command.Contains ("LIST-UNSUBSCRIBE")) {
					const string headers = "List-Id: Offers <offers.example.org>\r\n\r\n";
					await writer.WriteLineAsync ($"* 1 FETCH (UID 1 BODY[HEADER.FIELDS (LIST-ID LIST-UNSUBSCRIBE)] {{{headers.Length}}}\r\n{headers})");
				} else if (command.StartsWith ("FETCH ") || command.StartsWith ("UID FETCH "))
					await writer.WriteLineAsync ($"* 1 FETCH (UID 1 FLAGS () RFC822.SIZE {body.Length} ENVELOPE (NIL \"Offer\" NIL NIL NIL NIL NIL NIL NIL NIL))");
				else
					throw new AssertionException ("Unexpected IMAP command: " + command);

				await writer.WriteLineAsync ($"{parts[0]} OK done");
			}
		}

		[Test]
		public async Task PipeRejectsMalformedFramesAndKeepsGrantsOnOneConnectionOnly ()
		{
			var name = "DoodleMail.test." + Guid.NewGuid ().ToString ("N");
			using var timeout = new CancellationTokenSource (TimeSpan.FromSeconds (10));
			var token = timeout.Token;
			var accounts = new Dictionary<string, AgentAccount> { ["local"] = new AgentAccount ("Local Folders") };
			int prompts = 0;
			var server = new AgentServer (name, (session, request, stop) => session.ExecuteAsync (request, accounts, [],
				(client, action, detail, choices, cancellation) => {
					prompts++;
					return AllowLocal (client, action, detail, choices, cancellation);
				}, Unexpected, stop));

			try {
				using var invalid = new NamedPipeClientStream (".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

				await invalid.ConnectAsync (token);
				await invalid.WriteAsync (BitConverter.GetBytes (AgentPipe.RequestLimit + 1), token);
				Assert.That (await invalid.ReadAsync (new byte[1], token), Is.Zero);

				for (int i = 1; i <= 2; i++) {
					using var client = new NamedPipeClientStream (".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

					await client.ConnectAsync (token);
					for (int call = 0; call < 2; call++) {
						await AgentPipe.WriteAsync (client, Call ("list_accounts"), AgentPipe.RequestLimit, token);
						var response = await AgentPipe.ReadAsync (client, AgentPipe.ResponseLimit, token);

						Assert.That (response["accounts"]![0]!["name"]!.GetValue<string> (), Is.EqualTo ("Local Folders"));
						Assert.That (prompts, Is.EqualTo (i));
					}
				}
			} finally {
				await server.StopAsync ();
			}
		}

		[Test]
		public async Task DisconnectAndRevocationCancelPendingOperations ()
		{
			var name = "DoodleMail.test." + Guid.NewGuid ().ToString ("N");
			using var timeout = new CancellationTokenSource (TimeSpan.FromSeconds (10));
			var token = timeout.Token;
			var pending = new TaskCompletionSource<CancellationToken> (TaskCreationOptions.RunContinuationsAsynchronously);
			Task? stopping = null;
			var server = new AgentServer (name, async (_, _, stop) => {
				pending.SetResult (stop);
				await Task.Delay (Timeout.Infinite, stop);
				return new JsonObject ();
			});

			try {
				using var first = new NamedPipeClientStream (".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

				await first.ConnectAsync (token);
				await AgentPipe.WriteAsync (first, Call ("list_accounts"), AgentPipe.RequestLimit, token);
				var request = await pending.Task.WaitAsync (token);

				first.Dispose ();
				await Assert.ThatAsync (async () => await Task.Delay (Timeout.Infinite, request).WaitAsync (token), Throws.InstanceOf<OperationCanceledException> ());
				Assert.That (request.IsCancellationRequested, Is.True);
				pending = new TaskCompletionSource<CancellationToken> (TaskCreationOptions.RunContinuationsAsynchronously);
				using var second = new NamedPipeClientStream (".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

				await second.ConnectAsync (token);
				await AgentPipe.WriteAsync (second, Call ("list_folders"), AgentPipe.RequestLimit, token);
				request = await pending.Task.WaitAsync (token);
				stopping = server.StopAsync ();
				await stopping.WaitAsync (token);
				Assert.That (request.IsCancellationRequested, Is.True);
			} finally {
				await (stopping ?? server.StopAsync ());
			}
		}
	}
}
