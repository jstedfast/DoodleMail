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

namespace DoodleMail.Desktop {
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
			InitializeComponent ();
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
			UpdateSearchHint (Preferences.User.SearchSyntax);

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

				Status.Text = "Closing Doodle Mail...";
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
						TimeWorkerStopAsync (contactRefresh, timing, "contact-refresh-stopped"),
						TimeWorkerStopAsync (searchIndexer, timing, "search-indexer-stopped"),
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
				Status.Text = $"Cannot save message grouping: {ex.Message}";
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
				Status.Text = $"Cannot save reading pane preference: {ex.Message}";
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
				Status.Text = $"Local indexing stopped. Searches will scan unindexed messages. {ex.Message}";
			}
		}

		void StartImapIndexer (MailAccount account)
		{
			if (account.Provider == MailHost.Pop3 || imapIndexers.ContainsKey (account.Id) || deliveryStop.IsCancellationRequested)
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
				Status.Text = $"IMAP indexing stopped. Searches will scan cached messages. {ex.Message}";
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
			using var action = ActionTiming.Begin ("MainWindow.Loaded");

			try {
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
					App.Current.SetPhotoAccount (book, profile, true);

				Populate (profiles);
				StartDelivery (archive, directory);
				searchIndexer = IndexLocalMailAsync (archive, deliveryStop.Token);
				contactRefresh = Task.Run (() => AddressSuggestions.RunAsync (deliveryStop.Token));

				if (FolderTree.LocalExpanded)
					FolderTree.Select (new Location (Destination.Inbox));
				else
					LoadPage ();

				if (profiles.Count == 0)
					ShowAccount (null);
				else if (FolderTree.AccountExpanded (profiles[0].Id))
					FolderTree.Select (new Location (Destination.Account, profiles[0]));

				UpdateNotificationStyle ();
			} catch (Exception ex) when (IsMailError (ex)) {
				await MessageBox.ShowAsync (this, ex.Message, "Cannot open Doodle Mail archive");
				Close ();
			}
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

			var accepted = await dialog.ShowDialog<bool?> (owner);
			statusTimer.Start ();

			if (accepted != true) {
				if (wasSearching)
					OnFolderSelected (location);
				else if (IsRemote)
					QueueFolderWork (previous => previous);

				return null;
			}

			if (account == null && dialog.Connected is { } added) {
				try {
					using var image = AssetLoader.Open (new Uri ("avares://DoodleMail.Desktop/Assets/Icons/doodle-mail-64.png"));

					Preferences.User.InitializeSignatures (added.Id, image);
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException) {
					await MessageBox.ShowAsync (owner, $"The account was added, but its signature could not be saved.\n\n{ex.Message}",
						"Signatures", MessageBoxButton.OK, MessageBoxImage.Warning);
				}
			}

			List<MailAccount>? profiles = null;

			try {
				profiles = book.List ();
				Populate (profiles);

				FolderTree.Select (new Location (Destination.Account, dialog.Connected));

				if (dialog.Connected?.Provider is MailHost.Gmail or MailHost.Microsoft365) {
					App.Current.SetPhotoAccount (book, dialog.Connected, true);
					AddressSuggestions.RequestRefresh ();
				}

				ShowTemporaryStatus ($"{dialog.Connected!.Login}: {dialog.MessageCount} messages in remote Inbox." +
					(dialog.InboxPage == null ? " Showing local archive." : $" Showing {dialog.InboxPage.Length} newest summaries."));
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = ex.Message;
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
			ContextFindSimilar.Header = (Messages.SelectedResult?.Count ?? Messages.SelectedCount) > 1 ? "Find messages like these..." : "Find messages like this...";
			ContextFindSimilar.IsEnabled = search?.Target == location && findingSimilar == null;
			contextMessage = row;
			UpdateMarkContextActions ();
			UpdateResponseButtons ();

			ContextDelete.IsEnabled = CanMoveSelection (SpecialFolder.Trash);
			DeleteLocalMessage.IsVisible = singleContextMessage && archive != null && Membership (row) is ArchiveRow;
			ContextArchive.IsEnabled = CanMoveSelection (SpecialFolder.Archive);
			ContextJunk.IsEnabled = singleContextMessage && CanFileSelected (junkTarget);
			ContextCopy.IsEnabled = ContextMove.IsEnabled = false;

			try {
				PopulateFilingActions (ContextCopy, ContextMove);
			} catch (Exception ex) when (IsConnectionError (ex)) {
				Status.Text = $"Cannot list folders: {ex.Message}";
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
					Title = contacts.Length == 1 ? "Export contact" : "Export contacts",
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
					await MessageBox.ShowAsync (this, ex.Message, "Cannot export contacts", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OnSaveMessage (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.SaveMessage");

			try {
				await Body.SaveMessageAsync (this);
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				await MessageBox.ShowAsync (this, ex.Message, "Cannot save message", MessageBoxButton.OK, MessageBoxImage.Error);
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
				await MessageBox.ShowAsync (this, error, "Cannot print message", MessageBoxButton.OK, MessageBoxImage.Error);
		}

		void OnSettings (object sender, RoutedEventArgs e)
		{
			ShowSettings (this, false);
		}

		void UpdateSearchHint (SearchSyntax syntax)
		{
			searchSyntax = syntax;
			CloseSearchSuggestions ();
			ToolTip.SetTip (SearchBox, $"Type a word or phrase, use Tab to complete a {syntax}-style operator or value, or open Search options.");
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
				var settings = new SettingsWindow (book, BelowLayout.IsChecked, SetLayout, App.Current.ApplySenderPhotos, owner => ShowAccountAsync (null, owner),
					SaveAccountSettingsAsync, DeleteAccountAsync);

				selectPage?.Invoke (settings);

				settings.TaskbarEnvelopeChanged += UpdateNotificationStyle;
				settings.ConversationGroupingChanged += ApplyConversationGrouping;
				settings.ReaderConversationChanged += ApplyReaderConversation;
				settings.TrustedImageHostsChanged += Body.SetTrustedImageHosts;
				settings.AccountOrderChanged += OnAccountOrderChanged;
				settings.FavoritesVisibilityChanged += FolderTree.SetFavoritesVisible;
				settings.FolderSortChanged += FolderTree.SetAlphabeticalOrder;
				settings.DownloadForSearchChanged += () => {
					downloadForSearch = Preferences.User.DownloadForSearch;
					searchCacheMiB = Preferences.User.SearchCacheMiB;

					if (downloadForSearch && search is { FillingNewFolder: false, ObservedWindow: { Count: > 0 } window } state)
						StartSummaryDownload (state, window);
				};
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
				await MessageBox.ShowAsync (owner, ex.Message, "Cannot open settings", MessageBoxButton.OK, MessageBoxImage.Error);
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

				if (CanSearchImap || target != location) {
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
				await Task.WhenAll (folderWork, summaryWork, queryReaderWork, viewportWork, smartCountWork);

				if (connection.For (account.Id) != null)
					connection.Dispose ();

				if (queryReader.For (account.Id) != null)
					queryReader.Dispose ();

				string path = ImapInbox.DirectoryFor (account);
				string? staged = null;

				await StopImapIndexerAsync (account.Id);

				if (Directory.Exists (path)) {
					staged = path + ".deleting-" + Guid.NewGuid ().ToString ("N");
					MailboxPositions.ReleasePool (path);
					Directory.Move (path, staged);
				}

				try {
					book.Delete (account.Id);
					removed = true;
					App.Current.SetPhotoAccount (book, account, false);
				} catch {
					if (staged != null)
						Directory.Move (staged, path);

					throw;
				}

				try {
					Preferences.User.SetSignatures (account.Id, null);
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
					await MessageBox.ShowAsync (owner, $"The account was removed, but its signatures could not be deleted.\n\n{ex.Message}",
						"Signatures", MessageBoxButton.OK, MessageBoxImage.Warning);
				}

				if (staged != null) {
					try {
						await Task.Run (() => Directory.Delete (staged, true));
					} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
						await MessageBox.ShowAsync (owner, $"The account was removed, but some cache files remain at {staged}.\n\n{ex.Message}",
							"Incomplete cache cleanup", MessageBoxButton.OK, MessageBoxImage.Warning);
					}
				}

				var profiles = book.List ();

				Populate (profiles);
				FolderTree.Select (target);
				Body.ShowEmpty ();

				return profiles;
			} finally {
				statusTimer.Start ();
				ScheduleSmartFolderCounts ();

				if (!removed)
					StartImapIndexer (account);

				if (!removed && search == null && previous != null && previous.Target == location) {
					SearchBox.Text = previous.Text;
					StartSortedList (previous.Text, submittedSyntax: previous.Query.Syntax);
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
				await Task.WhenAll (folderWork, summaryWork, queryReaderWork);
				queryReader.Dispose ();

				book.UpdateSettings (edited, incoming, outgoing, clearOutgoing);

				if (connection.For (edited.Id) != null)
					connection.Dispose ();

				var profiles = book.List ();
				var target = location.Account?.Id == edited.Id ? location with { Account = edited } : location;

				Populate (profiles);
				FolderTree.Select (target);

				return profiles;
			} finally {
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

			if (IsRemote && IsDraftFolder (location) && search?.Target == location) {
				StartSortedList (search.Text, retainDraftRows: true);
			} else if (search == null || search.Text.Length == 0) {
				OnFolderSelected (location);
			} else {
				SearchBox.Text = search.Text;
				StartSortedList (search.Text, submittedSyntax: searchSyntax,
					changedFolders: search.Combined ? null : new HashSet<Location> { location });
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
				Status.Text = "Select a sending account before queuing mail.";

				return;
			}

			var folder = GetLocalFolder (location);
			var files = await StorageProvider.OpenFilePickerAsync (new FilePickerOpenOptions {
				Title = outbox ? $"Send messages using {account!.Label}" : $"Import messages to {folder.Name}",
				AllowMultiple = true,
				FileTypeFilter = [new FilePickerFileType ("Email messages") { Patterns = ["*.eml"] }]
			});
			var paths = files.Select (file => file.TryGetLocalPath ()).OfType<string> ().ToArray ();

			if (paths.Length == 0)
				return;

			if (outbox && await MessageBox.ShowAsync (this, $"Send {paths.Length} message(s) to the recipients in the selected files using {account!.Label}?",
				"Send messages", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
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
				await MessageBox.ShowAsync (this, $"Imported {count} before stopping: {ex.Message}", "Doodle Mail");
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
