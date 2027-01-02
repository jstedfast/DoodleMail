// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using DoodleMail.Agents;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		Task agentShutdown = Task.CompletedTask;
		AgentServer? agents;

		Task StopAgentsAsync ()
		{
			if (agents != null) {
				agentShutdown = agents.StopAsync ();
				agents = null;
			}

			return agentShutdown;
		}

		void StartAgents ()
		{
			if (deliveryStop.IsCancellationRequested || agents != null)
				return;

			try {
				if (Preferences.User.Get<bool> ("agentAccess"))
					agents = new AgentServer (AgentPipe.Name, HandleAgentAsync);
			} catch (Exception ex) when (IsMailError (ex) || ex is ArgumentException or System.Net.Sockets.SocketException) {
				Status.Text = string.Format (Localization.Shell.CannotStartAgentAccess, ex.Message);
			}
		}

		void ShowAgentSetup ()
		{
			StartAgents ();
			ShowSettings (this, settings => {
				settings.AiTab.IsSelected = true;
				settings.AgentsNav.IsChecked = true;
			});
		}

		void ConfigureAgents (SettingsWindow settings)
		{
			settings.AgentAccess.IsChecked = Preferences.User.Get<bool> ("agentAccess");
			settings.DisconnectAgents.IsEnabled = agents != null;
			settings.AgentAccess.Click += async (_, _) => await ChangeAgentAccessAsync (settings, false);
			settings.DisconnectAgents.Click += async (_, _) => await ChangeAgentAccessAsync (settings, true);
		}

		async Task ChangeAgentAccessAsync (SettingsWindow settings, bool revoke)
		{
			bool enabled = settings.AgentAccess.IsChecked == true;

			settings.AgentAccess.IsEnabled = settings.DisconnectAgents.IsEnabled = false;

			try {
				await StopAgentsAsync ();

				if (!revoke)
					Preferences.User.Set ("agentAccess", enabled);

				if (enabled)
					StartAgents ();

				settings.AgentStatus.Text = !enabled ? Localization.Shell.AgentAccessIsOff : agents == null ? Localization.Shell.CannotStartAgentAccessCheckTheDoodleMail :
					revoke ? Localization.Shell.DisconnectedNewConnectionsWillNeedYourApproval : Localization.Shell.ReadyForLocalRequests;
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				settings.AgentStatus.Text = string.Format (Localization.Shell.AccessStoppedButTheSettingCouldNotBe, ex.Message);
				settings.AgentAccess.IsChecked = false;
			} finally {
				settings.AgentAccess.IsEnabled = true;
				settings.DisconnectAgents.IsEnabled = agents != null;
			}
		}

		Task<AgentGrant?> AskAgentAsync (string name, AgentRequest request, string? detail, Dictionary<string, string> accounts, CancellationToken cancellationToken)
		{
			var dialog = new AgentConsentWindow ();

			return dialog.AskAsync (this, name, request, detail, accounts, cancellationToken);
		}

		Task<JsonObject> HandleAgentAsync (AgentSession session, JsonObject frame, CancellationToken cancellationToken)
		{
			if (!IsVisible || !IsEnabled || OwnedWindows.Any (window => window is SettingsWindow or AccountWindow))
				return Task.FromResult (AgentSession.Error ("Doodle Mail is busy. Close account settings and try again."));

			var accounts = notificationAccounts.Where (account => account.Provider != MailHost.Pop3)
				.ToDictionary (account => account.Id.ToString ("N"), account => new AgentAccount (account));
			var folders = FolderTree.FilingDestinations ().Select (item => new AgentFolder (item.Target, item.Key, item.Path)).ToArray ();
			var mailbox = new AgentMailbox (session, archive!, GetCachedFolderSource, AgentQuery, OpenCachedMessagePreview) {
				DownloadMessageAsync = DownloadAgentMessageAsync
			};

			accounts.Add ("local", new AgentAccount ("Local Folders (including all POP downloads)"));

			return session.ExecuteAsync (frame, accounts, folders, AskAgentAsync, mailbox.ExecuteAsync, cancellationToken);
		}

		Task<bool> DownloadAgentMessageAsync (SearchHit hit, CancellationToken cancellationToken)
		{
			return QueueReaderWorkAsync (token => {
				var target = hit.Folder;

				if (target.Account is not { } account || !FolderTree.ContainsLocation (target) || hit.Entry is not InboxRow row)
					throw new MailboxPositionsChangedException ();

				if (GetCachedFolderSource (target) is ReplicaFolderSource source) {
					if (hit.Replica is not { } binding || binding.Search.Owner != source.Account)
						throw new MailboxPositionsChangedException ();

					return Task.Run (() => source.DownloadOriginalAsync (row, token), token);
				}

				if (hit.Replica != null)
					throw new MailboxPositionsChangedException ();

				return Task.Run (async () => {
					var client = await ImapInbox.GetReaderAsync (book, account, connection, token).ConfigureAwait (false);

					await ImapInbox.DownloadAsync (account, client, target.Folder, row.Key, token, null).ConfigureAwait (false);
					return true;
				}, token);
			}, cancellationToken);
		}

		FolderQuery AgentQuery (Location target, FolderQuery query)
		{
			if ((query.Plan?.RequiresIdentities == true || query.ReplicaPlan?.Plan.RequiresIdentities == true) && target.Account != null)
				query = query with { Identities = book.GetSendingIdentities ([target.Account]) };

			return FolderTree.QueryForFolder (target, query);
		}

		void OpenCachedMessagePreview (SearchHit hit, string text)
		{
			// Selecting a row in the main reader would schedule automatic marking and could fetch missing content.
			var body = new SelectableTextBlock {
				Text = $"{hit.Subject}\n{hit.Sender}\n{hit.Received:g}   {hit.Path}\n\n{text}",
				TextWrapping = TextWrapping.Wrap, Margin = new Thickness (24)
			};
			var preview = new Window {
				Title = Localization.Shell.DoodleMailCachedMessageReadOnly, Icon = Icon,
				Width = 760, Height = 640, WindowStartupLocation = WindowStartupLocation.CenterOwner,
				Content = new ScrollViewer { Content = body }
			};

			preview.Show (this);
		}
	}
}
