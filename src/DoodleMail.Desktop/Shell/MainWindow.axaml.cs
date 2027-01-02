// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Collections.ObjectModel;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Identity.Client;
using MimeKit;
using TlsAuthenticationException = System.Security.Authentication.AuthenticationException;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Displays the folder tree, message list, and reading pane for local and remote accounts.
	/// </summary>
	/// <remarks>
	/// Folder selection drives the message list, and message selection drives the reader.
	/// The list can show cached rows before a remote folder query finishes.
	/// </remarks>
	public partial class MainWindow : Window
	{
		const int PageSize = 50;

		readonly AccountBook book = new AccountBook (Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail"));
		readonly ReaderConnection connection = new ReaderConnection ();
		readonly (WelcomeFeature Feature, Action Refresh)[] welcomeFeatures;
		Location location = new Location (Destination.Inbox);
		Task contactRefresh = Task.CompletedTask;
		Task searchIndexer = Task.CompletedTask;
		readonly Dictionary<Guid, (CancellationTokenSource Stop, Task Work)> imapIndexers =
			new Dictionary<Guid, (CancellationTokenSource, Task)> ();
		bool otherWorkspaceViewTab;
		MailAccount? lastAccount;
		CancellationTokenSource? reading;
		IDisposable? statusExpiry;
		IFolderEntry? contextMessage;
		bool singleContextMessage;
		LocalStore? archive;
		bool hideDeleted;

		/// <summary>
		/// Connects the three panes, restores list preferences, and starts polling visible folders.
		/// </summary>
		/// <remarks>
		/// The folder tree drives the list selection, and changes to the reader's original message source update the response commands.
		/// </remarks>
		public MainWindow ()
		{
			var semanticSearch = new SemanticSearchSetup (SemanticModel.FilePath, id => SemanticIndex.ForAccount (id));

			InitializeComponent ();

			Scout.Attach (AskScoutButton);
			AskScoutButton.IsCheckedChanged += (_, _) => UpdateScoutWidth ();
			MailAndScout.SizeChanged += (_, _) => UpdateScoutWidth ();
			Scout.CurrentMessage = CurrentScoutMessage;
			Scout.CurrentConversation = CurrentScoutConversation;
			Scout.ReadConversationAsync = ReadScoutConversationAsync;
			Scout.ReadSourcesAsync = ReadScoutSourcesAsync;
			Scout.CreateMailTools = CreateScoutMailTools;
			Scout.OpenSourceAsync = OpenScoutSourceAsync;
			Scout.AttachSummary (Body.Summary, AskScoutButton);
			Body.Summary.SourceOpened += OpenSummarySource;
			Body.VisibleMessageChanged += Scout.RefreshMessage;
			ShowScoutConnection ();
			Scout.Setup.Click += (_, _) => ShowSettings (this, settings => settings.ShowScoutSettings ());

			welcomeFeatures = [
				(semanticSearch.CreateOffer (), RefreshSemanticSearch),
				(AgentClient.CreateOffer (), ShowAgentSetup)
			];
			searchMode = new SearchModeSession (SearchBox, ModePicker, Preferences.User.Get<SearchDetectionOptions> ("searchDetection"));
			InitializeRefinements ();

			PeopleWorkspace.ComposeRequested += ComposeToContact;
			PeopleWorkspace.ShareRequested += ShareContact;
			PeopleWorkspace.ToolbarExport.Click += OnSaveContact;
			PeopleWorkspace.SettingsRequested += () => ShowSettings (this, settings => settings.ShowPeopleSettings ());
			PeopleWorkspace.PeopleDensityButton.Click += OnViewMenu;
			PeopleWorkspace.PeopleDensityMenu.Preparing += OnPrepareViewMenu;

			// Tunnel handlers see keys before the focused control, including the off-screen reader.
			AddHandler (KeyDownEvent, OnWindowPreviewKeyDown, RoutingStrategies.Tunnel);
			AddHandler (PointerPressedEvent, (_, _) => DeferPreviews (), RoutingStrategies.Tunnel, handledEventsToo: true);
			Activated += (_, _) => SchedulePreviews ();
			Deactivated += (_, _) => DeferPreviews ();
			previewIdle.Tick += OnPreviewIdle;
			SearchBox.AddHandler (KeyDownEvent, OnSearchKey, RoutingStrategies.Tunnel);
			SearchBox.PropertyChanged += OnSearchInputChanged;
			SearchBox.LostFocus += (_, _) => CloseSearchSuggestions ();
			Deactivated += (_, _) => CloseSearchSuggestions ();
			SearchPopup.Accepted += (_, suggestion) => AcceptSearchSuggestion (suggestion);
			MessageArea.AddHandler (ContextRequestedEvent, OnMessageMenuOpening, RoutingStrategies.Tunnel);

			WindowSizePreference.Attach (this, "mainWindowSize");
			InitializeSearchMode ();

			Messages.LoadColumnWidths ();
			Messages.SetSortFolder (FolderSortPreference.Local (LocalMailbox.Inbox));

			FolderTree.FolderSelected += OnFolderSelected;
			FolderTree.SmartFolderSelected += OpenSavedSearch;
			FolderTree.SmartFolderChanged += ChangeSmartFolder;
			FolderTree.MailboxUnreadChanged += ScheduleSmartFolderCounts;
			FolderTree.NewLocalFolderRequested += OnNewLocalFolder;
			Activated += (_, _) => AcknowledgeTaskbarEnvelope (FolderTree.SelectedLocation);
			FolderTree.FavoritesChanged += UpdateFolderHeader;
			FolderTree.FolderAction += OnFolderAction;
			FolderTree.CanConfigureDownloads = target => DownloadFolder (target) != null;
			FolderTree.CanEmptyAccountFolder = CanEmptyFolder;
			FolderTree.FolderDropped += OnFolderDropped;
			Messages.MessageDragRequested += OnMessageDragRequested;
			FolderTree.FolderCountsRequested += GetFolderCountsAsync;
			FolderTree.ExpansionChanged += SaveExpansion;
			Messages.MessageSelected += OnSelect;
			Messages.ConversationMembersChanged += OnConversationMembersChanged;
			Messages.MessageActivated += OnEditDraft;
			Messages.JumpRequested += JumpToDate;
			Messages.RefineButton.Click += (_, _) => ShowRefinements (!RefinementPane.IsVisible);
			Messages.JumpCanceled += () => {
				if (jumping is { IsCancellationRequested: false } request) {
					request.Cancel ();

					if (search is { } state)
						Status.Text = FolderListStatus (state);
				}
			};
			Messages.FlagRequested += row => SetFollowUp (row, !IsFlagged (row));
			Messages.ReadToggleRequested += ToggleRowRead;
			Messages.MoveRequested += ChooseRowDestination;
			Messages.RowDeleteRequested += row => MoveSelection (SpecialFolder.Trash, row);
			Messages.RowArchiveRequested += row => MoveSelection (SpecialFolder.Archive, row);
			autoReadTimer.Tick += OnAutoRead;
			Body.DocumentShown += ScheduleAutoRead;
			Body.DocumentShown += OnReceiptDocumentShown;
			Body.DocumentShown += PrefetchConversation;
			Body.LinkActivated += OnReaderLink;
			Body.OriginalChanged += UpdateUnsubscribeButtons;
			Body.RecipientSelected += OnRecipientSelected;
			Body.CardOpened += OpenConversationCard;
			Body.SearchContextRequested += ToggleSearchContext;
			Body.CardResponse += async (kind, card) => await ComposeResponseAsync (kind, card);
			Messages.FavoriteRequested += OnFavoriteRequested;
			Messages.DeleteRequested += () => OnTrashSelection (this, new RoutedEventArgs ());
			Body.OriginalChanged += UpdateResponseButtons;
			Body.PrintAvailabilityChanged += () => PrintButton.IsEnabled = Body.CanPrint;
			Messages.MoreRequested += OnMessageScroll;
			Messages.SortChanged += () => {
				if (search is { } current && FolderTree.SelectedLocation == current.Target && location == current.Target)
					StartSortedList (current.Text, sortPreview: Messages.CaptureLoadedPage (PageSize));
			};
			Messages.FilterChanged += () => {
				if (RequiresExplicitRead)
					CancelAutoRead ();

				if (FolderTree.SelectedLocation == location && archive != null) {
					reading?.Cancel ();

					StartSortedList (search?.Text ?? string.Empty);
				}
			};

			PaneSplitter.AddHandler (PointerPressedEvent, (_, _) => UpdatePaneMinimumHeights (), RoutingStrategies.Tunnel);
			PaneSplitter.AddHandler (KeyDownEvent, (_, _) => UpdatePaneMinimumHeights (), RoutingStrategies.Tunnel);
			Messages.AddHandler (ScrollViewer.ScrollChangedEvent, (_, e) => {
				if (e.OffsetDelta.Y != 0 || e.ViewportDelta.Y != 0)
					DeferPreviews ();

				if (e.ViewportDelta.Y != 0)
					UpdatePaneMinimumHeights ();
			});

			SetLayout (false);

			statusTimer.Tick += PollVisibleFolders;
			confirmationTimer.Tick += ClearActionConfirmation;
			statusTimer.Start ();

			bool shutdownComplete = false;

			Closing += async (_, e) => {
				if (shutdownComplete)
					return;

				e.Cancel = true;

				if (deliveryStop.IsCancellationRequested)
					return;

				foreach (var composer in composers.Where (window => window.IsVisible).ToArray ()) {
					composer.Activate ();
					composer.Close ();

					if (composer.IsVisible)
						return;
				}

				var timing = App.Current.BeginClose ();
				IsEnabled = false;

				Status.Text = Localization.Shell.ClosingDoodleMail;
				deliveryStop.Cancel ();
				previewIdle.Stop ();
				autoReadTimer.Stop ();
				confirmationTimer.Stop ();
				statusExpiry?.Dispose ();
				summaryStop?.Cancel ();
				statusTimer.Stop ();
				statusPoll?.Cancel ();
				searchRequest?.Cancel ();
				StopWatching ();
				reading?.Cancel ();
				HideReadProgress ();

				var viewport = Messages.ItemsSource as VirtualMessageList;
				viewport?.Dispose ();

				var conversations = Messages.StopConversationView ();
				timing.Mark ("cancellation-requested");

				// Cancellation requests a stop; delivery and folder work may still be using the store or client.
				try {
					await Task.WhenAll (TimeWorkerStopAsync (delivery, timing, "outbox-stopped"),
						TimeWorkerStopAsync (Scout.StopAsync (), timing, "scout-stopped"),
						TimeWorkerStopAsync (StopAgentsAsync (), timing, "agents-stopped"),
						TimeWorkerStopAsync (contactRefresh, timing, "contact-refresh-stopped"),
						TimeWorkerStopAsync (searchIndexer, timing, "search-indexer-stopped"),
						TimeWorkerStopAsync (semanticWork, timing, "semantic-indexer-stopped"),
						TimeWorkerStopAsync (Task.WhenAll (imapIndexers.Keys.ToArray ().Select (StopImapIndexerAsync)), timing, "imap-indexers-stopped"),
						TimeWorkerStopAsync (refinementWork, timing, "refinements-stopped"),
						TimeWorkerStopAsync (smartCountWork, timing, "smart-folder-counts-stopped"),
						TimeWorkerStopAsync (folderWork, timing, "folder-work-stopped"),
						TimeWorkerStopAsync (summaryWork, timing, "summaries-stopped"),
						TimeWorkerStopAsync (queryReaderWork, timing, "reader-stopped"),
						TimeWorkerStopAsync (Task.WhenAll (viewport?.ViewportWork ?? Task.CompletedTask, conversations), timing, "viewport-stopped"));
				} finally {
					timing.Mark ("workers-stopped");
					deliveryStop.Dispose ();
					semanticStop?.Dispose ();
					connection.Dispose ();
					queryReader.Dispose ();
					RemoveNotification ();
					archive?.Dispose ();
					timing.Mark ("resources-disposed");

					shutdownComplete = true;

					// Close after this Closing event returns, even if both workers were idle.
					Dispatcher.UIThread.Post (Close);
				}
			};
		}

		static async Task TimeWorkerStopAsync (Task worker, ActionTiming timing, string stage)
		{
			try {
				await worker;
			} finally {
				timing.Mark (stage);
			}
		}

		/// <summary>
		/// Tracks the effective surface color, including desktop appearance changes in system mode.
		/// </summary>
		/// <remarks>
		/// The window background is a theme resource, so a change of the resolved light or dark variant
		/// arrives here as a background change. The palette refresh is posted so it runs after the theme change completes.
		/// </remarks>
		/// <param name="change">The property that changed, with its old and new values.</param>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);

			if (change.Property == BackgroundProperty && IsLoaded)
				Dispatcher.UIThread.Post (App.Current.RefreshMailPalette);
		}

		void OnWindowPreviewKeyDown (object? sender, KeyEventArgs e)
		{
			DeferPreviews ();

			if (MailWorkspace.IsVisible && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) &&
				e.Key is >= Key.D1 and <= Key.D9 && FolderTree.SmartFolders.FirstOrDefault (item => item.Shortcut == e.Key - Key.D0) is { } saved) {
				e.Handled = true;
				OpenSavedSearch (saved);
			} else if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Alt) {
				FileMenu.Focus ();
				FileMenu.Open ();
				e.Handled = true;
			}
		}

		void OnCloseWindow (object sender, RoutedEventArgs e)
		{
			Close ();
		}

		void OnWorkspaceClick (object? sender, RoutedEventArgs e)
		{
			bool people = sender == PeopleWorkspaceButton;

			if (PeopleWorkspace.IsVisible == people)
				return;

			MailWorkspace.IsVisible = !people;
			PeopleWorkspace.IsVisible = people;
			Scout.RefreshMessage ();

			bool previousViewTab = ViewRibbon.IsSelected;

			(otherWorkspaceViewTab ? ViewRibbon : HomeRibbon).IsSelected = true;
			otherWorkspaceViewTab = previousViewTab;

			ScheduleAutoRead ();

			if (people)
				PeopleWorkspace.ShowAccounts (book, location.Account?.Id ?? lastAccount?.Id);
			else if (Body.IsDocumentVisible)
				OnReceiptDocumentShown ();
		}

		void SetLayout (bool below)
		{
			RightLayout.IsChecked = !below;
			BelowLayout.IsChecked = below;
			Messages.SetLayout (below);
			ReadingArea.ColumnDefinitions.Clear ();
			ReadingArea.RowDefinitions.Clear ();

			var listSize = new GridLength (2, GridUnitType.Star);
			var readerSize = new GridLength (3, GridUnitType.Star);

			if (below) {
				ReadingArea.RowDefinitions.Add (new RowDefinition { Height = listSize });
				ReadingArea.RowDefinitions.Add (new RowDefinition { Height = readerSize });
				UpdatePaneMinimumHeights ();
			} else {
				ReadingArea.ColumnDefinitions.Add (new ColumnDefinition { Width = listSize });
				ReadingArea.ColumnDefinitions.Add (new ColumnDefinition { Width = readerSize });
				UpdatePaneMinimumWidths (ReadingAreaHost.Bounds.Width);
			}

			Grid.SetColumn (PaneSplitter, below ? 0 : 1);
			Grid.SetColumn (Body, below ? 0 : 1);
			Grid.SetRow (Body, below ? 1 : 0);

			// Avalonia has no style triggers on the resize direction, so place the splitter here.
			PaneSplitter.ResizeDirection = below ? GridResizeDirection.Rows : GridResizeDirection.Columns;
			PaneSplitter.ResizeBehavior = below ? GridResizeBehavior.CurrentAndNext : GridResizeBehavior.PreviousAndCurrent;
			PaneSplitter.HorizontalAlignment = below ? Avalonia.Layout.HorizontalAlignment.Stretch : Avalonia.Layout.HorizontalAlignment.Left;
			PaneSplitter.VerticalAlignment = below ? Avalonia.Layout.VerticalAlignment.Bottom : Avalonia.Layout.VerticalAlignment.Stretch;
			PaneSplitter.Width = below ? double.NaN : 5;
			PaneSplitter.Height = below ? 5 : double.NaN;

			// The list draws the shared edge; the splitter overlaps it without reserving a gutter.
			MessageSurface.CornerRadius = new CornerRadius (8, below ? 8 : 0, 0, 0);
			Body.Resources["ReaderCornerRadius"] = new CornerRadius (0, below ? 0 : 8, 0, 0);
			Body.BorderThickness = below ? new Thickness (1, 0, 1, 1) : new Thickness (0, 1, 1, 1);
		}

		void UpdateScoutWidth ()
		{
			var columns = MailAndScout.ColumnDefinitions;
			double available = MailAndScout.Bounds.Width - columns[0].MinWidth;

			// Keep the splitter's preferred width when Scout closes or the window narrows.
			columns[1].MinWidth = Scout.IsVisible ? 288 : 0;
			columns[1].MaxWidth = Scout.IsVisible ? Math.Max (columns[1].MinWidth, available) : 0;
		}

		void OnMailPanesSizeChanged (object? sender, SizeChangedEventArgs e)
		{
			if (!e.WidthChanged)
				return;

			var columns = MailPanes.ColumnDefinitions;
			double available = e.NewSize.Width - FolderSplitter.Width - columns[2].MinWidth - columns[3].Width.Value;
			bool compact = available < 250;

			// Constrain rather than overwrite the user's folder width while Scout is open.
			FolderSidebar.IsVisible = FolderSplitter.IsVisible = !compact;
			columns[0].MinWidth = compact ? 0 : 250;
			columns[0].MaxWidth = compact ? 0 : available;
		}

		void OnReadingAreaSizeChanged (object? sender, SizeChangedEventArgs e)
		{
			if (e.WidthChanged && ReadingArea.ColumnDefinitions.Count == 2)
				UpdatePaneMinimumWidths (e.NewSize.Width);

			if (e.HeightChanged)
				UpdatePaneMinimumHeights ();
		}

		void UpdatePaneMinimumHeights ()
		{
			if (ReadingArea.RowDefinitions.Count != 2 || !Messages.IsLoaded)
				return;

			const double readerMinimum = 228;
			double listMinimum = Messages.GetMinimumTableHeight ();
			double scale = Math.Min (1, ReadingAreaHost.Bounds.Height / (listMinimum + readerMinimum));

			ReadingArea.RowDefinitions[0].MinHeight = listMinimum * scale;
			ReadingArea.RowDefinitions[1].MinHeight = readerMinimum * scale;
		}

		void UpdatePaneMinimumWidths (double availableWidth)
		{
			// On narrow windows, fit both panes using their normal 2:3 split.
			double listShare = availableWidth * 0.4;

			ReadingArea.ColumnDefinitions[0].MinWidth = Math.Min (352, listShare);
			ReadingArea.ColumnDefinitions[1].MinWidth = Math.Min (540, availableWidth - listShare);
		}

		void OnLayout (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.Layout");

			SaveLayout (sender == BelowLayout);
		}

		void UpdateDeletedVisibilityOption ()
		{
			var enabled = !IsRemote || connection.For (location.Account!.Id) is { } client && !FolderActions.MarksDeletedInPlace (client);

			hideDeleted = enabled && Preferences.User.Get<bool> ("hideDeleted");
		}

		void ShowMessageGrouping (MessageGrouping grouping)
		{
			GroupConversations.IsChecked = grouping == MessageGrouping.Conversation;
			GroupThreads.IsChecked = grouping == MessageGrouping.Thread;
			Ungrouped.IsChecked = grouping == MessageGrouping.None;
		}

		void OnMessageGrouping (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.Threaded");
			var saved = Preferences.User.ListGrouping;
			var grouping = sender == GroupConversations ? MessageGrouping.Conversation : sender == GroupThreads ? MessageGrouping.Thread : MessageGrouping.None;

			if (grouping == saved)
				return;

			try {
				Preferences.User.ListGrouping = grouping;
			} catch (Exception ex) when (IsMailError (ex)) {
				ShowMessageGrouping (saved);
				Status.Text = string.Format (Localization.Shell.CannotSaveMessageGrouping, ex.Message);
				return;
			}

			ApplyConversationGrouping (grouping);
		}

		void ApplyConversationGrouping (MessageGrouping grouping)
		{
			bool grouped = grouping != MessageGrouping.None;

			ShowMessageGrouping (grouping);
			if (grouped)
				App.Current.Resources["IndentConversations"] = grouping == MessageGrouping.Thread;

			if (grouped != Messages.IsThreaded) {
				Messages.SetThreaded (grouped);
				OnRefreshFolder (this, new RoutedEventArgs ());
			}
		}

		void SaveLayout (bool below)
		{
			SetLayout (below);

			try {
				Preferences.User.Set ("readingPaneBelow", below);
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = string.Format (Localization.Shell.CannotSaveReadingPanePreference, ex.Message);
			}
		}

		static bool IsMailError (Exception ex)
		{
			return ex is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException or FormatException or NotSupportedException;
		}

		async Task IndexLocalMailAsync (LocalStore store, CancellationToken cancellationToken)
		{
			try {
				await Task.Run (() => store.RunSearchIndexerAsync (cancellationToken), cancellationToken);
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = string.Format (Localization.Shell.LocalIndexingStoppedSearchesWillScanUnindexedMessages, ex.Message);
			}
		}

		void StartImapIndexer (MailAccount account)
		{
			if (account.Provider == MailHost.Pop3 || replicas.ContainsKey (account.Id) ||
				imapIndexers.ContainsKey (account.Id) || deliveryStop.IsCancellationRequested)
				return;

			var stop = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);

			imapIndexers.Add (account.Id, (stop, IndexImapMailAsync (account, stop.Token)));
		}

		async Task IndexImapMailAsync (MailAccount account, CancellationToken cancellationToken)
		{
			try {
				await ImapCacheLease.RunIndexerAsync (ImapInbox.DirectoryFor (account), account.Id.ToString ("N"), cancellationToken);
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = string.Format (Localization.Shell.IMAPIndexingStoppedSearchesWillScanCachedMessages, ex.Message);
			}
		}

		async Task StopImapIndexerAsync (Guid id)
		{
			if (!imapIndexers.Remove (id, out var worker))
				return;

			using var stop = worker.Stop;

			stop.Cancel ();
			await worker.Work;
		}

		async void OnLoaded (object? sender, RoutedEventArgs e)
		{
			bool addAccount;

			try {
				using var action = ActionTiming.Begin ("MainWindow.Loaded");
				var directory = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Local");

				archive = new LocalStore (directory);
				archive.Connect ("localhost");
				NewMailButton.IsEnabled = true;

				SetLayout (Preferences.User.Get<bool> ("readingPaneBelow"));
				int zoom = Preferences.User.Get<int> ("readerZoomPercent");

				Body.ZoomPercent = zoom is >= 75 and <= 200 ? zoom : 100;
				ZoomButton.IsEnabled = Body.SupportsZoom;
				hideDeleted = Preferences.User.Get<bool> ("hideDeleted");

				var grouping = Preferences.User.ListGrouping;

				ShowMessageGrouping (grouping);

				if (grouping != MessageGrouping.None)
					Messages.SetThreaded (true);

				var profiles = book.List ();

				foreach (var profile in profiles.Where (p => p.Provider is MailHost.Microsoft365 or MailHost.Gmail))
					await App.Current.SetPhotoAccountAsync (book, profile, true);

				await PopulateAsync (profiles);
				StartDelivery (archive, directory);
				searchIndexer = IndexLocalMailAsync (archive, deliveryStop.Token);
				StartSemanticIndexing ();
				contactRefresh = Task.Run (() => AddressSuggestions.RunAsync (deliveryStop.Token));

				if (FolderTree.LocalExpanded)
					FolderTree.Select (new Location (Destination.Inbox));
				else
					LoadPage ();

				addAccount = profiles.Count == 0;
				if (!addAccount && FolderTree.AccountExpanded (profiles[0].Id))
					FolderTree.Select (new Location (Destination.Account, profiles[0]));

				UpdateNotificationStyle ();

				if (arrivalTracker == null && profiles.Any (account => account.AutoDownloadPop))
					PollFolderCounts (null);
			} catch (Exception ex) when (IsMailError (ex)) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotOpenDoodleMailArchive);
				Close ();
				return;
			}

			if (IsVisible && !deliveryStop.IsCancellationRequested)
				await ReviewInterruptedTransfersAsync ();

			if (addAccount)
				await ShowAccountAsync (null, this);

			foreach (var (feature, refresh) in welcomeFeatures) {
				if (!IsVisible || deliveryStop.IsCancellationRequested)
					return;

				try {
					if (await feature.ShowAsync (this, Preferences.User, notificationAccounts))
						refresh ();
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
					await MessageBox.ShowAsync (this, string.Format (Localization.Shell.CannotSaveYourWelcomeChoice, ex.Message),
						Localization.Shell.WelcomeToDoodleMail, MessageBoxButton.OK, MessageBoxImage.Warning);
				}
			}

			StartAgents ();
		}

		void RefreshSemanticSearch ()
		{
			ModePicker.IsVisible = SemanticModel.SearchEnabled;
			UpdateSearchHint (searchSyntax);
			StartSemanticIndexing ();
		}

		async void ShowAccount (MailAccount? account)
		{
			await ShowAccountAsync (account, this);
		}

		async Task<List<MailAccount>?> ShowAccountAsync (MailAccount? account, Window owner, bool reviewFolders = false)
		{
			using var action = ActionTiming.Begin ("MainWindow.ShowAccountAsync");
			bool wasSearching = search != null;

			ResetSearch ();
			statusTimer.Stop ();
			statusPoll?.Cancel ();
			owner.IsEnabled = false;

			try {
				StopWatching ();
				reading?.Cancel ();
				await Task.WhenAll (folderWork, summaryWork, queryReaderWork);
				queryReader.Dispose ();
			} finally {
				owner.IsEnabled = true;
			}

			if (!owner.IsVisible) {
				if (IsVisible)
					statusTimer.Start ();

				return null;
			}

			var dialog = new AccountWindow (book, archive!, account) {
				ReaderConnection = connection
			};

			if (reviewFolders)
				dialog.EditFolders.IsChecked = true;

			await StopAgentsAsync ();

			var accepted = await dialog.ShowDialog<bool?> (owner);

			await dialog.Reconnect;

			StartAgents ();
			statusTimer.Start ();

			if (accepted != true) {
				if (wasSearching)
					OnFolderSelected (location);
				else if (IsRemote)
					QueueFolderWork (previous => previous);

				if (dialog.Download is { Folders.Count: > 0 } partial) {
					try {
						RefreshPopFolders (partial.Folders);
						if (partial.FilteringError != null)
							ShowFilteringWarning (partial.FilteringError);
					} catch (Exception ex) when (IsMailError (ex)) {
						Status.Text = ex.Message;
					}
				}

				return null;
			}

			if (account == null && dialog.Connected is { } added) {
				try {
					using var image = AssetLoader.Open (new Uri ("avares://DoodleMail.Desktop/Assets/Icons/doodle-mail-64.png"));

					Preferences.User.InitializeSignatures (added.Id, image);
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException) {
					await MessageBox.ShowAsync (owner, string.Format (Localization.Shell.TheAccountWasAddedButItsSignatureCould, ex.Message),
						Localization.Shell.Signatures, MessageBoxButton.OK, MessageBoxImage.Warning);
				}
			}

			List<MailAccount>? profiles = null;

			try {
				profiles = book.List ();
				await PopulateAsync (profiles);

				FolderTree.Select (new Location (Destination.Account, dialog.Connected));

				if (dialog.Connected?.Provider is MailHost.Gmail or MailHost.Microsoft365) {
					await App.Current.SetPhotoAccountAsync (book, dialog.Connected, true);
					AddressSuggestions.RequestRefresh ();
				}

				if (dialog.Download?.FilteringError is { } error) {
					ShowFilteringWarning (error);
				} else if (ReplicaFor (dialog.Connected) != null) {
					ShowTemporaryStatus (Localization.Shell.RefreshingFolder);
				} else {
					var showing = dialog.InboxPage == null ? Localization.Shell.ShowingLocalArchive :
						Plural.Format (nameof (Localization.Counts.ShowingNewestSummariesOther), dialog.InboxPage.Length);

					ShowTemporaryStatus (Plural.Format (nameof (Localization.Counts.RemoteInboxOther), dialog.MessageCount, dialog.Connected!.Login, showing));
				}

				if (account == null && dialog.Connected is { AutoDownloadPop: true })
					PollFolderCounts (null);
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = ex.Message;
			}

			if (account == null && dialog.Connected is { } created) {
				foreach (var (feature, refresh) in welcomeFeatures) {
					try {
						if (feature.AccountAdded?.Invoke (Preferences.User, created) == true)
							refresh ();
					} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
						await MessageBox.ShowAsync (owner, string.Format (Localization.Shell.TheAccountWasAddedButItsFeatureSettings, ex.Message),
							feature.Heading, MessageBoxButton.OK, MessageBoxImage.Warning);
					}
				}
			}

			if (IsRemote)
				QueueFolderWork (previous => previous);

			return profiles;
		}

		void ShowTemporaryStatus (string message)
		{
			statusExpiry?.Dispose ();
			Status.Text = message;

			statusExpiry = DispatcherTimer.RunOnce (() => {
				statusExpiry = null;

				if (Status.Text == message)
					Status.Text = search is { } state && state.Target == location ? FolderListStatus (state) : string.Empty;
			}, TimeSpan.FromSeconds (5));
		}

		void OnFileOpened (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.FileOpened");

			if (!ReferenceEquals (e.Source, sender))
				return;

			SaveMessage.IsEnabled = Body.CanSave;
			SaveContact.IsEnabled = PeopleWorkspace.ToolbarExport.IsEffectivelyEnabled;
			PrintMessage.IsEnabled = Body.CanPrint;
		}

		void OnMessageMenuOpening (object? sender, ContextRequestedEventArgs e)
		{
			// Handling the tunneling request keeps the menu closed; the menu itself opens when the request bubbles.
			if (FolderTree.SelectedLocation != location || e.Source is not { } source || Messages.SelectContextMessage (source) is not { } row) {
				e.Handled = true;
				return;
			}

			singleContextMessage = Messages.SelectedResult == null && Messages.SelectedCount == 1;
			ContextFindRelated.IsEnabled = search?.Target == location && findingSimilar == null;
			ContextFindByMeaning.IsEnabled = singleContextMessage && ModePicker.IsVisible;
			ToolTip.SetTip (ContextFindByMeaning, !ModePicker.IsVisible ? Localization.Shell.EnableSemanticSearchInSettingsMailSearch :
				!singleContextMessage ? Localization.Shell.SelectOneMessageToCompare : Localization.Shell.CompareTheSubjectPreviewAndCachedBodyWith);
			contextMessage = row;
			UpdateMarkContextActions ();
			PopulateReplicaPin (row);
			PopulateReplicaLabels (row);
			UpdateResponseButtons ();

			ContextDelete.IsEnabled = CanMoveSelection (SpecialFolder.Trash);
			DeleteLocalMessage.IsVisible = singleContextMessage && archive != null && Membership (row) is ArchiveRow;
			ContextArchive.IsEnabled = CanMoveSelection (SpecialFolder.Archive);
			ContextJunk.IsEnabled = ContextNotJunk.IsEnabled = CanReportJunk ();
			ContextRuleLog.IsVisible = ContextCreateRule.IsVisible = archive != null && RuleSource (row, location, singleContextMessage, notificationAccounts) != null;
			ContextRunRules.IsVisible = SelectedRuleFolder (row) != null;
			ContextCopy.IsEnabled = ContextMove.IsEnabled = false;

			try {
				PopulateFilingActions (ContextCopy, ContextMove);
			} catch (Exception ex) when (IsConnectionError (ex)) {
				Status.Text = string.Format (Localization.Shell.CannotListFolders, ex.Message);
			}
		}

		/// <summary>
		/// Gets the single local message eligible to seed a rule without opening its content.
		/// </summary>
		/// <remarks>
		/// Search and Unified Inbox results belong to the source folder, not the displayed view.
		/// POP3 account nodes display downloaded mail from the local Inbox.
		/// </remarks>
		internal static ArchiveRow? RuleSource (IFolderEntry row, Location current, bool single, IReadOnlyList<MailAccount> accounts)
		{
			return single && RuleFolder (row, current, accounts) != null ? Membership (row) as ArchiveRow : null;
		}

		/// <summary>
		/// Resolves the clicked local membership and rejects selections that span source folders.
		/// Search results use the underlying location, not the folder that launched the search.
		/// </summary>
		internal static Location? RuleFolder (IFolderEntry row, Location current, IReadOnlyList<MailAccount> accounts,
			IEnumerable<Location>? selectedFolders = null)
		{
			var folder = (row as SearchHit)?.Folder ?? current;

			if (Membership (row) is not ArchiveRow || folder.LocalId is LocalMailbox.Drafts or LocalMailbox.Outbox)
				return null;

			if (folder.Kind is not (Destination.Inbox or Destination.Local) && folder is not { Kind: Destination.Account, Account.Provider: MailHost.Pop3 })
				return null;

			if (!accounts.Any (account => account.Provider == MailHost.Pop3) || selectedFolders?.Any (source => source != folder) == true)
				return null;

			return folder;
		}

		Location? SelectedRuleFolder (IFolderEntry row)
		{
			if (!CanTransferSelection || !CanMoveFromView)
				return null;

			return RuleFolder (row, location, notificationAccounts, SearchHitsReady ? SelectedHitFolders () : [location]);
		}

		async void OnRunSelectedRules (object? sender, RoutedEventArgs e)
		{
			if (archive is not { } store || contextMessage is not { } row || SelectedRuleFolder (row) is not { } source)
				return;

			var selection = CaptureFilingSelection (null);
			var stop = deliveryStop.Token;

			if (selection.Count == 0 || selection.Count != (Messages.SelectedResult?.Count ?? Messages.SelectedCount)) {
				Status.Text = Localization.Shell.TheSelectedMessagesAreNotAvailableRefreshThe;
				return;
			}

			CancelAutoRead ();
			try {
				var group = selection.Groups?.Single ();
				var folder = GetLocalFolder (source);
				var rows = group == null ? selection.Rows : group.Hits.Select (hit => hit.Entry).ToArray ();
				var ids = group?.Uids?.ToList () ?? await ResolveMoveUidsAsync (folder, selection.Result, selection.Ranges, rows, stop);

				if (stop.IsCancellationRequested || selection.Source != location || !ReferenceEquals (selection.View, Messages.SelectableResult))
					return;

				var choices = new RuleChoices (book, store);
				var dialog = new RuleRunWindow (store, book, choices, folder.Id, ids.Select (uid => (long) uid.Id).ToArray ());

				if (await dialog.ShowDialog<IReadOnlySet<long>?> (this) is { } changed && !stop.IsCancellationRequested)
					RefreshRuleChanges (changed);
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				if (!stop.IsCancellationRequested)
					await MessageBox.ShowAsync (this, string.Format (Localization.Rules.RunError, ex.Message), Localization.Rules.Title,
						MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void RefreshRuleChanges (IReadOnlySet<long> changed)
		{
			if (changed.Count == 0)
				return;

			RefreshPopFolders (changed, refreshList: false);

			if (search is { } current && (!IsRemote || current.Combined))
				StartSortedList (current.Text, preserveViewport: true);
		}

		async void OnMessageRuleLog (object? sender, RoutedEventArgs e)
		{
			if (archive is not { } store || FolderTree.SelectedLocation != location || contextMessage is not { } row ||
				RuleSource (row, location, singleContextMessage, notificationAccounts) is not { } message)
				return;

			var dialog = new RuleLogWindow (store, book, null, message.EmailId);

			await dialog.ShowDialog (this);
		}

		async void OnCreateRule (object? sender, RoutedEventArgs e)
		{
			if (archive is not { } store || FolderTree.SelectedLocation != location || contextMessage is not { } row ||
				RuleSource (row, location, singleContextMessage, notificationAccounts) is not { } message)
				return;

			await CreateRuleAsync (this, store, stop => MailRuleWindow.FromMessageAsync (store, book, message.EmailId, stop));
		}

		async Task CreateRuleAsync (Window owner, LocalStore store, Func<CancellationToken, Task<MailRuleWindow>> createEditor)
		{
			var stop = deliveryStop.Token;

			try {
				var editor = await createEditor (stop);

				if (await editor.ShowDialog<MailRule?> (owner) is not { } rule || stop.IsCancellationRequested)
					return;

				store.SaveRules (store.LoadRules ().Append (rule));
				ShowTemporaryStatus (Localization.Rules.Created);
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				return;
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				if (!stop.IsCancellationRequested)
					await MessageBox.ShowAsync (owner, ex.Message, Localization.Rules.CreateError, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OnSaveContact (object? sender, RoutedEventArgs e)
		{
			if (!PeopleWorkspace.IsVisible || !PeopleWorkspace.ToolbarExport.IsEffectivelyEnabled)
				return;

			var contacts = PeopleWorkspace.SelectedContacts;
			var account = PeopleWorkspace.SelectedAccount;
			var stop = deliveryStop.Token;

			try {
				var modern = new FilePickerFileType ("vCard 4.0") { Patterns = ["*.vcf"], MimeTypes = ["text/vcard"] };
				var compatible = new FilePickerFileType ("vCard 3.0 (compatibility)") { Patterns = ["*.vcf"], MimeTypes = ["text/vcard"] };
				var result = await StorageProvider.SaveFilePickerWithResultAsync (new FilePickerSaveOptions {
					Title = contacts.Length == 1 ? Localization.Shell.ExportContact : Localization.Shell.ExportContacts,
					SuggestedFileName = contacts.Length == 1 ? ReaderAttachment.ContactFileName (contacts[0]) : "contacts.vcf",
					DefaultExtension = "vcf",
					ShowOverwritePrompt = true,
					FileTypeChoices = [modern, compatible]
				});
				using var file = result.File;

				if (file == null || stop.IsCancellationRequested)
					return;

				var destination = file.TryGetLocalPath () ?? throw new NotSupportedException ("The selected location is not a local file.");
				var version = result.SelectedFileType?.Name == compatible.Name ? VCardKit.VCardVersion.V3_0 : VCardKit.VCardVersion.V4_0;
				var temp = Path.Combine (Path.GetDirectoryName (destination)!, Path.GetRandomFileName ());
				using var output = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);

				try {
					await Task.Run (() => AddressSuggestions.ExportContactsAsync (output, account, contacts, version, stop), stop);
					stop.ThrowIfCancellationRequested ();
					output.Close ();
					File.Move (temp, destination, true);
				} finally {
					output.Close ();
					File.Delete (temp);
				}
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				if (!stop.IsCancellationRequested)
					await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotExportContacts, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OnSaveMessage (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.SaveMessage");

			try {
				await Body.SaveMessageAsync (this);
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotSaveMessage, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OnPrintMessage (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.PrintMessage");
			string? error;

			try {
				error = await Body.PrintAsync () ? null : "This message cannot be printed.";
			} catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException) {
				error = ex.Message;
			}

			if (error != null)
				await MessageBox.ShowAsync (this, error, Localization.Shell.CannotPrintMessage, MessageBoxButton.OK, MessageBoxImage.Error);
		}

		void ShowScoutConnection ()
		{
			var selection = Preferences.User.Scout;

			if (selection?.ClaudeKeyId is { } key && !ClaudeKeys.Shared.Exists (key))
				selection = null;

			if (selection?.ChatGPTAccount is { } id) {
				try {
					if (!ChatGPTAccounts.Shared.List ().Any (account => account.Id == id && account.CanUsePlan))
						selection = null;
				} catch (Exception ex) when (ChatGPTException.IsExpected (ex)) {
					System.Diagnostics.Trace.TraceWarning ("Scout ChatGPT credentials unavailable ({0}).", ex.GetType ().Name);
					selection = null;
				}
			}

			Scout.ShowConnection (selection);
		}

		void OnSettings (object sender, RoutedEventArgs e)
		{
			ShowSettings (this, false);
		}

		void ShowSettings (Window owner, bool signatures)
		{
			ShowSettings (owner, owner is ComposerWindow composer ? settings => settings.ShowComposerMailSettings (signatures, composer.SendingAccountId) : null);
		}

		async void ShowSettings (Window owner, Action<SettingsWindow>? selectPage)
		{
			ActionTiming? opening = ActionTiming.Start ("MainWindow.Settings");

			try {
				var before = Preferences.User.Typography;
				var settings = new SettingsWindow (book, archive!, BelowLayout.IsChecked, SetLayout, App.Current.ApplySenderPhotos, owner => ShowAccountAsync (null, owner),
					SaveAccountSettingsAsync, DeleteAccountAsync);

				ConfigureAgents (settings);
				settings.SigningOutChatGPT = id => {
					if (Preferences.User.Scout?.ChatGPTAccount == id)
						Scout.ShowConnection (null);
				};
				selectPage?.Invoke (settings);

				settings.TaskbarEnvelopeChanged += UpdateNotificationStyle;
				settings.ConversationGroupingChanged += ApplyConversationGrouping;
				settings.ReaderConversationChanged += ApplyReaderConversation;
				settings.TrustedImageHostsChanged += Body.SetTrustedImageHosts;
				settings.AccountOrderChanged += OnAccountOrderChanged;
				settings.FavoritesVisibilityChanged += FolderTree.SetFavoritesVisible;
				settings.FolderSortChanged += FolderTree.SetAlphabeticalOrder;
				settings.SyncReplicaEditsAsync = SyncReplicaEditsAsync;
				settings.ReplicaEditsChanged += RefreshRecoveredAccount;
				settings.ReplicaContentRemoved += id => {
					if (search is { } state && (state.Target.Account?.Id == id && (state.FullResult ?? state.Cached)?.Replica?.Coverage != null ||
						state.Replicas.TryGetValue (id, out var replica) && (replica.Snapshot.Coverage != null || state.Semantics != null)))
						StartSortedList (state.Text, preserveViewport: true);
				};
				settings.DownloadForSearchChanged += () => {
					downloadForSearch = Preferences.User.DownloadForSearch;
					searchCacheMiB = Preferences.User.SearchCacheMiB;

					if (downloadForSearch && search is { FillingNewFolder: false, ObservedWindow: { Count: > 0 } window } state)
						StartSummaryDownload (state, window);
				};
				settings.ClearingSemanticIndex += () => {
					semanticStop?.Cancel ();
					if (search?.Semantics != null)
						OnClearSearch (this, new RoutedEventArgs ());
				};
				settings.SemanticStorageChanged += StartSemanticIndexing;

				foreach (var (id, status) in semanticProgress)
					settings.ShowIndexProgress (id, status);

				semanticProgressChanged += settings.ShowIndexProgress;
				settings.Closed += (_, _) => semanticProgressChanged -= settings.ShowIndexProgress;
				settings.SearchSyntaxChanged += syntax => {
					if (!areaBeforeSavedSearch.HasValue)
						UpdateSearchHint (syntax);
				};
				settings.AutoReadChanged += () => {
					autoReadMode = Preferences.User.AutomaticRead;
					autoReadSeconds = Preferences.User.AutoReadSeconds;
					keepUnreadInFilter = Preferences.User.KeepUnreadInFilter;
					ScheduleAutoRead ();
				};

				settings.Opened += (_, _) => {
					opening?.Dispose ();
					opening = null;
				};

				await settings.ShowDialog<bool?> (owner);

				ShowScoutConnection ();
				RefreshRuleChanges (settings.RuleChanges);

				ModePicker.IsVisible = SemanticModel.SearchEnabled;

				if (!ModePicker.IsVisible && (searchMode.Semantic || search?.Query.Description != null))
					OnClearSearch (this, new RoutedEventArgs ());

				UpdateSearchHint (searchSyntax);

				if (PeopleWorkspace.IsVisible)
					PeopleWorkspace.ShowAccounts (book, null);

				UpdateNotificationStyle ();
				opening?.Mark ("closed-before-render");

				var after = Preferences.User.Typography;

				if (Messages.SelectedItem is IFolderEntry && (before.Reading != after.Reading ||
					before.OverrideHtmlFamily != after.OverrideHtmlFamily || before.OverrideHtmlSize != after.OverrideHtmlSize))
					OnSelect ();
			} catch (Exception ex) when (IsMailError (ex)) {
				opening?.Mark ("failed");
				opening?.Dispose ();
				opening = null;
				await MessageBox.ShowAsync (owner, ex.Message, Localization.Shell.CannotOpenSettings, MessageBoxButton.OK, MessageBoxImage.Error);
			} finally {
				opening?.Dispose ();
			}
		}

		async Task<List<MailAccount>> DeleteAccountAsync (Window owner, MailAccount account)
		{
			var target = location.Account?.Id == account.Id ? new Location (Destination.Inbox) : location;
			var previous = search;
			bool removed = false;

			statusTimer.Stop ();
			statusPoll?.Cancel ();
			StopWatching ();

			try {
				var viewportWork = Task.CompletedTask;

				if (CanSearchImap || target != location || search is { Semantics: not null, Area.Scope: SearchScope.AllAccounts }) {
					// Detach the list before draining its queue: a live viewport can enqueue
					// more page reads, and canceling the watcher does not cancel a server sort.
					var viewport = Messages.ViewportWork;

					ResetSearch ();
					Messages.ItemsSource = null;
					viewportWork = Task.WhenAll (viewport, Messages.StopConversationView ());
				}

				reading?.Cancel ();
				summaryStop?.Cancel ();

				smartCountStop?.Cancel ();
				await Task.WhenAll (folderWork, summaryWork, queryReaderWork, viewportWork, smartCountWork, StopAgentsAsync ());

				if (connection.For (account.Id) != null)
					connection.Dispose ();

				if (queryReader.For (account.Id) != null)
					queryReader.Dispose ();

				string path = ImapInbox.DirectoryFor (account);
				string? staged = null;

				semanticStop?.Cancel ();
				await Task.WhenAll (semanticWork, StopImapIndexerAsync (account.Id));

				if (Directory.Exists (path)) {
					staged = path + ".deleting-" + Guid.NewGuid ().ToString ("N");
					MailboxPositions.ReleasePool (path);
					Directory.Move (path, staged);
				}

				try {
					SemanticIndex.ForAccount (account.Id).Storage = SemanticStorage.Memory;
					book.Delete (account.Id);
					removed = true;
				} catch {
					if (staged != null)
						Directory.Move (staged, path);

					throw;
				}

				await App.Current.SetPhotoAccountAsync (book, account, false);

				try {
					Preferences.User.SetSignatures (account.Id, null);
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
					await MessageBox.ShowAsync (owner, string.Format (Localization.Shell.TheAccountWasRemovedButItsSignaturesCould, ex.Message),
						Localization.Shell.Signatures, MessageBoxButton.OK, MessageBoxImage.Warning);
				}

				if (staged != null) {
					try {
						await Task.Run (() => Directory.Delete (staged, true));
					} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
						await MessageBox.ShowAsync (owner, string.Format (Localization.Shell.TheAccountWasRemovedButSomeCacheFiles, staged, ex.Message),
							Localization.Shell.IncompleteCacheCleanup, MessageBoxButton.OK, MessageBoxImage.Warning);
					}
				}

				var profiles = book.List ();

				await PopulateAsync (profiles);
				FolderTree.Select (target);
				Body.ShowEmpty ();

				return profiles;
			} finally {
				statusTimer.Start ();
				ScheduleSmartFolderCounts ();

				if (!removed)
					StartImapIndexer (account);

				StartAgents ();
				StartSemanticIndexing ();

				if (!removed && search == null && previous != null && previous.Target == location) {
					SetSearchText (previous.Text, previous.Query.Description != null);
					StartSortedList (previous.Text, submittedSyntax: previous.Query.Syntax, byMeaning: previous.Query.Description != null,
						similarTo: previous.SimilarTo);
				} else if (IsRemote) {
					QueueFolderWork (previous => previous);
				}
			}
		}

		async Task<List<MailAccount>> SaveAccountSettingsAsync (MailAccount edited, byte[]? incoming, byte[]? outgoing, bool clearOutgoing)
		{
			statusTimer.Stop ();
			statusPoll?.Cancel ();
			StopWatching ();
			searchRequest?.Cancel ();
			reading?.Cancel ();
			summaryStop?.Cancel ();

			try {
				await Task.WhenAll (folderWork, summaryWork, queryReaderWork, StopAgentsAsync ());
				queryReader.Dispose ();

				book.UpdateSettings (edited, incoming, outgoing, clearOutgoing);

				if (connection.For (edited.Id) != null)
					connection.Dispose ();

				var profiles = book.List ();
				var target = location.Account?.Id == edited.Id ? location with { Account = edited } : location;

				await PopulateAsync (profiles);
				FolderTree.Select (target);

				return profiles;
			} finally {
				StartAgents ();
				statusTimer.Start ();
				ScheduleSmartFolderCounts ();

				if (IsRemote)
					QueueFolderWork (previous => previous);
			}
		}

		void OnAbout (object sender, RoutedEventArgs e)
		{
			ShowSettings (this, settings => settings.ShowAboutPage ());
		}

		void OnRefreshFolder (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.RefreshFolder");

			ScheduleSmartFolderCounts ();

			if (IsRemote && IsDraftFolder (location) && search is { Combined: false } && search.Target == location) {
				StartSortedList (search.Text, retainDraftRows: true, changedFolders: new HashSet<Location> { location });
			} else if (search == null || search.Text.Length == 0) {
				OnFolderSelected (location);
			} else {
				var changed = search.Combined && replicas.Count != 0 ? FolderTree.SearchFolders (search.Target, search.Area)
					.Select (item => item.Target).Where (target => ReplicaFor (target.Account) != null).ToHashSet () : null;

				SetSearchText (search.Text, search.Query.Description != null);
				StartSortedList (search.Text, submittedSyntax: searchSyntax,
					changedFolders: search.Combined ? changed : new HashSet<Location> { location });
			}
		}

		void OnCheck (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.Check");

			ShowAccount (lastAccount);
		}

		void LoadPage (ActionTiming? timing = null, SavedSearch? saved = null)
		{
			Import.IsEnabled = true;

			StartSortedList (saved?.Text ?? string.Empty, timing, submittedSyntax: saved?.Syntax);
		}


		/// <summary>
		/// Identifies expected authentication, network, and local storage failures.
		/// </summary>
		/// <remarks>
		/// Cancellation and timeouts also match this exception filter. A match alone does not
		/// mean that the server disconnected or that the operation should be retried.
		/// </remarks>
		/// <param name="ex">Exception raised while accessing mail or connecting to an account.</param>
		/// <returns>True if the exception is a recognized mail, connection or cancellation error.</returns>
		internal static bool IsConnectionError (Exception ex)
		{
			return IsMailError (ex) || ex is InvalidOperationException or KeyNotFoundException or
					SocketException or HttpRequestException or CryptographicException or
					MsalException or GoogleTokenException or
					AuthenticationException or SslHandshakeException or TimeoutException or TlsAuthenticationException or ProtocolException or CommandException or OperationCanceledException;
		}

		void SetRemotePage (InboxRow[] page)
		{
			if (Messages.ItemsSource is ObservableCollection<InboxRow> rows) {
				Messages.UpdateVisibleRows (rows, page);
			} else {
				Messages.ItemsSource = new ObservableCollection<InboxRow> (page);
			}
		}

		void OnMessageScroll ()
		{
			if (search is { Combined: true })
				return;

			if (search is { Query.IsFiltered: true, Server: null, Cached: null, Folder: ImapFolderSource } partial) {
				partial.CachedLimit = Math.Max (partial.CachedLimit, partial.CachedOffset + PageSize);
				ReadCachedSearchPage (partial);
			} else if (Messages.IsThreaded && search is { ReadingCachedPage: false } state && state.Offset < state.Count) {
				if (!state.Busy)
					QueueSearch (state, first: false);
				else if (state.CacheBound && state.Server == null && state.Cached != null && searchRequest != null)
					ReadCachedThreadPage (state, searchRequest.Token);
			}
		}

		async void OnImport (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.Import");
			bool outbox = location.Kind == Destination.Outbox;
			var account = (e.Source as MenuItem)?.DataContext as MailAccount;

			if (outbox && account == null) {
				Status.Text = Localization.Shell.SelectASendingAccountBeforeQueuingMail;

				return;
			}

			var folder = GetLocalFolder (location);
			var files = await StorageProvider.OpenFilePickerAsync (new FilePickerOpenOptions {
				Title = outbox ? string.Format (Localization.Shell.SendMessagesUsing, account!.Label) : string.Format (Localization.Shell.ImportMessagesTo, folder.Name),
				AllowMultiple = true,
				FileTypeFilter = [new FilePickerFileType ("Email messages") { Patterns = ["*.eml"] }]
			});
			var paths = files.Select (file => file.TryGetLocalPath ()).OfType<string> ().ToArray ();

			if (paths.Length == 0)
				return;

			if (outbox && await MessageBox.ShowAsync (this, string.Format (Localization.Shell.SendMessageSToTheRecipientsInThe, paths.Length, account!.Label),
				Localization.Shell.SendMessages, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			Import.IsEnabled = false;
			SendEml.IsEnabled = false;
			int count = 0;

			try {
				if (outbox)
					FilingFolder.For (account, false);

				foreach (var path in paths) {
					await Task.Run (() => {
						using var input = File.OpenRead (path);

						if (outbox)
							archive!.Queue (account!.Id, input);
						else
							folder.Import (input);
					});

					count++;
				}
			} catch (Exception ex) when (IsMailError (ex)) {
				await MessageBox.ShowAsync (this, string.Format (Localization.Shell.ImportedBeforeStopping, count, ex.Message), "Doodle Mail");
			} finally {
				try {
					OnRefreshFolder (this, e);
				} catch (Exception ex) when (IsMailError (ex)) {
					Status.Text = ex.Message;
				}

				Import.IsEnabled = !IsRemote;
				SendEml.IsEnabled = SendEml.ItemCount != 0;
			}
		}
	}
}
