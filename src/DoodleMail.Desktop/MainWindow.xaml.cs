// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Collections.ObjectModel;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DoodleMail.Storage;
using Google.Apis.Auth.OAuth2.Responses;
using MailKit;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Identity.Client;
using Microsoft.Win32;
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
		MailAccount? lastAccount;
		CancellationTokenSource? reading;
		IFolderEntry? contextMessage;
		bool singleContextMessage;
		LocalStore? archive;

		/// <summary>
		/// Connects the three panes, restores list preferences, and starts polling visible folders.
		/// </summary>
		/// <remarks>
		/// The folder tree drives the list selection, and changes to the reader's original message source update the response commands.
		/// </remarks>
		public MainWindow ()
		{
			InitializeComponent ();

			WindowSizePreference.Attach (this, "mainWindowSize");
			UpdateSearchHint (Preferences.User.SearchSyntax);

			Messages.LoadColumnWidths ();
			Messages.SetSortFolder (FolderSortPreference.Local (LocalMailbox.Inbox));

			FolderTree.FolderSelected += OnFolderSelected;
			Activated += (_, _) => AcknowledgeTaskbarEnvelope (FolderTree.SelectedLocation);
			FolderTree.FavoritesChanged += UpdateFolderHeader;
			FolderTree.FolderAction += OnFolderAction;
			FolderTree.FolderCountsRequested += GetFolderCountsAsync;
			FolderTree.ExpansionChanged += SaveExpansion;
			Messages.MessageSelected += OnSelect;
			Messages.MessageActivated += OnEditDraft;
			Messages.JumpRequested += JumpToDate;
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
			Messages.FavoriteRequested += OnFavoriteRequested;
			Messages.DeleteRequested += () => OnTrashSelection (this, new RoutedEventArgs ());
			Body.OriginalChanged += UpdateResponseButtons;
			Messages.MoreRequested += OnMessageScroll;
			Messages.SortChanged += () => OnRefreshFolder (this, new RoutedEventArgs ());
			Messages.FilterChanged += () => {
				if (RequiresExplicitRead)
					CancelAutoRead ();

				if (FolderTree.SelectedLocation == location && archive != null) {
					reading?.Cancel ();

					StartSortedList (search?.Text ?? "");
				}
			};

			PaneSplitter.PreviewMouseLeftButtonDown += (_, _) => UpdatePaneMinimumHeights ();
			PaneSplitter.PreviewKeyDown += (_, _) => UpdatePaneMinimumHeights ();
			Messages.AddHandler (ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler ((_, e) => {
				if (e.ViewportHeightChange != 0)
					UpdatePaneMinimumHeights ();
			}));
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

				var timing = ((App) Application.Current).BeginClose ();
				IsEnabled = false;

				Status.Text = "Closing DoodleMail...";
				deliveryStop.Cancel ();
				autoReadTimer.Stop ();
				confirmationTimer.Stop ();
				statusTimer.Stop ();
				statusPoll?.Cancel ();
				searchRequest?.Cancel ();
				watching?.Cancel ();
				reading?.Cancel ();

				var viewport = Messages.ItemsSource as VirtualMessageList;
				viewport?.Dispose ();
				timing.Mark ("cancellation-requested");

				// Cancellation requests a stop; delivery and folder work may still be using the store or client.
				try {
					await Task.WhenAll (TimeWorkerStopAsync (delivery, timing, "outbox-stopped"),
						TimeWorkerStopAsync (folderWork, timing, "folder-work-stopped"),
						TimeWorkerStopAsync (viewport?.ViewportWork ?? Task.CompletedTask, timing, "viewport-stopped"));
				} finally {
					timing.Mark ("workers-stopped");
					deliveryStop.Dispose ();
					connection.Dispose ();
					DisposeNotificationIcon ();
					archive?.Dispose ();
					timing.Mark ("resources-disposed");

					shutdownComplete = true;

					// Close after this Closing event returns, even if both workers were idle.
					await Dispatcher.InvokeAsync (Close);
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
		/// Tracks the effective surface color, including Windows appearance changes in system mode.
		/// </summary>
		protected override void OnPropertyChanged (DependencyPropertyChangedEventArgs e)
		{
			base.OnPropertyChanged (e);

			if (e.Property == BackgroundProperty && IsLoaded)
				Dispatcher.InvokeAsync (((App) Application.Current).RefreshMailPalette);
		}

		void OnWindowPreviewKeyDown (object sender, KeyEventArgs e)
		{
			if (e.SystemKey == Key.F && Keyboard.Modifiers == ModifierKeys.Alt) {
				FileMenu.Focus ();
				FileMenu.IsSubmenuOpen = true;
				e.Handled = true;
			}
		}

		void OnMinimize (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.Minimize");

			SystemCommands.MinimizeWindow (this);
		}

		void OnMaximizeRestore (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.MaximizeRestore");

			if (WindowState == WindowState.Maximized)
				SystemCommands.RestoreWindow (this);
			else
				SystemCommands.MaximizeWindow (this);
		}

		void OnCloseWindow (object sender, RoutedEventArgs e)
		{
			SystemCommands.CloseWindow (this);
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
				UpdatePaneMinimumWidths (ReadingAreaHost.ActualWidth);
			}

			Grid.SetColumn (PaneSplitter, below ? 0 : 1);
			Grid.SetColumn (Body, below ? 0 : 1);
			Grid.SetRow (Body, below ? 1 : 0);
			// The list draws the shared edge; the splitter overlaps it without reserving a gutter.
			MessageSurface.CornerRadius = new CornerRadius (8, below ? 8 : 0, 0, 0);
			Body.Resources["ReaderCornerRadius"] = new CornerRadius (0, below ? 0 : 8, 0, 0);
			Body.BorderThickness = below ? new Thickness (1, 0, 1, 1) : new Thickness (0, 1, 1, 1);

			PaneSplitter.ResizeDirection = below ? GridResizeDirection.Rows : GridResizeDirection.Columns;
		}

		void OnReadingAreaSizeChanged (object sender, SizeChangedEventArgs e)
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
			double scale = Math.Min (1, ReadingAreaHost.ActualHeight / (listMinimum + readerMinimum));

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
			HideDeleted.IsEnabled = enabled;
			HideDeleted.IsChecked = enabled && Preferences.User.Get<bool> ("hideDeleted");
		}

		void OnHideDeleted (object sender, RoutedEventArgs e)
		{
			try {
				Preferences.User.Set ("hideDeleted", HideDeleted.IsChecked);

				if (IsRemote)
					OnRefreshFolder (sender, e);
			} catch (Exception ex) when (IsMailError (ex)) {
				HideDeleted.IsChecked = Preferences.User.Get<bool> ("hideDeleted");
				Status.Text = $"Cannot change deleted message visibility: {ex.Message}";
			}
		}

		void OnThreaded (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.Threaded");
			bool threaded = Threaded.IsChecked == true;

			try {
				Preferences.User.GroupByConversation = threaded;
			} catch (Exception ex) when (IsMailError (ex)) {
				Threaded.IsChecked = Preferences.User.GroupByConversation;
				Status.Text = $"Cannot save threading preference: {ex.Message}";
				return;
			}

			ApplyConversationGrouping (threaded);
		}

		void ApplyConversationGrouping (bool threaded)
		{
			Threaded.IsChecked = threaded;
			Messages.SetThreaded (threaded);
			OnRefreshFolder (this, new RoutedEventArgs ());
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

		void OnLoaded (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.Loaded");

			try {
				var directory = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Local");

				archive = new LocalStore (directory);
				archive.Connect ("localhost");
				NewMailButton.IsEnabled = true;

				SetLayout (Preferences.User.Get<bool> ("readingPaneBelow"));
				HideDeleted.IsChecked = Preferences.User.Get<bool> ("hideDeleted");

				if (Preferences.User.GroupByConversation) {
					Threaded.IsChecked = true;
					Messages.SetThreaded (true);
				}

				var profiles = book.List ();

				foreach (var profile in profiles.Where (p => p.Provider is MailHost.Microsoft365 or MailHost.Gmail))
					((App) Application.Current).SetPhotoAccount (book, profile, book.ReadPhotoGrant (profile.Id));

				Populate (profiles);
				StartDelivery (archive, directory);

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
				MessageBox.Show (this, ex.Message, "Cannot open DoodleMail archive");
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
				watching?.Cancel ();
				reading?.Cancel ();
				await folderWork;
			} finally {
				owner.IsEnabled = true;
			}

			if (!owner.IsVisible) {
				if (IsVisible)
					statusTimer.Start ();

				return null;
			}

			var dialog = new AccountWindow (book, archive!, account) {
				ReaderConnection = connection,
				Owner = owner
			};

			if (reviewFolders)
				dialog.EditFolders.IsChecked = true;

			var accepted = dialog.ShowDialog ();
			statusTimer.Start ();

			if (accepted != true) {
				if (wasSearching)
					OnFolderSelected (location);
				else if (IsRemote)
					QueueFolderWork (previous => previous);

				return null;
			}

			List<MailAccount>? profiles = null;

			try {
				profiles = book.List ();
				Populate (profiles);

				FolderTree.Select (new Location (Destination.Account, dialog.Connected));
				Status.Text = $"{dialog.Connected!.Login}: {dialog.MessageCount} messages in remote Inbox." +
					(dialog.InboxPage == null ? " Showing local archive." : $" Showing {dialog.InboxPage.Length} newest summaries.");
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = ex.Message;
			}

			if (IsRemote)
				QueueFolderWork (previous => previous);

			return profiles;
		}

		void OnFileOpened (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.FileOpened");

			if (!ReferenceEquals (e.OriginalSource, sender))
				return;

			SaveMessage.IsEnabled = Body.CanSave;
			PrintMessage.IsEnabled = Body.CanPrint;
			DeleteLocalMessage.IsEnabled = archive != null && !IsRemote && Messages.SelectedItem is ArchiveRow;

			try {
				PopulateFilingActions (CopyLocalMessage, MoveLocalMessage);
			} catch (Exception ex) when (IsConnectionError (ex)) {
				Status.Text = $"Cannot list folders: {ex.Message}";
			}
		}

		void OnMessageMenuOpening (object sender, ContextMenuEventArgs e)
		{
			if (FolderTree.SelectedLocation != location || Messages.SelectContextMessage (e.OriginalSource) is not { } row) {
				e.Handled = true;
				return;
			}

			singleContextMessage = Messages.SelectedResult == null && Messages.SelectedCount == 1;
			contextMessage = row;
			UpdateMarkContextActions ();
			UpdateResponseButtons ();

			ContextDelete.IsEnabled = CanMoveSelection (SpecialFolder.Trash);
			ContextArchive.IsEnabled = CanMoveSelection (SpecialFolder.Archive);
			ContextJunk.IsEnabled = singleContextMessage && CanFileSelected (junkTarget);
			ContextCopy.IsEnabled = ContextMove.IsEnabled = false;

			try {
				PopulateFilingActions (ContextCopy, ContextMove);
			} catch (Exception ex) when (IsConnectionError (ex)) {
				Status.Text = $"Cannot list folders: {ex.Message}";
			}
		}

		async void OnSaveMessage (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.SaveMessage");

			try {
				await Body.SaveMessageAsync (this);
			} catch (Exception ex) when (IsConnectionError (ex) || ex is ArgumentException) {
				MessageBox.Show (this, ex.Message, "Cannot save message", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void OnPrintMessage (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.PrintMessage");

			try {
				Body.Print ();
			} catch (Exception ex) when (ex is InvalidOperationException or COMException or NotSupportedException) {
				MessageBox.Show (this, ex.Message, "Cannot print message", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void OnSettings (object sender, RoutedEventArgs e)
		{
			ShowSettings (this, false);
		}

		void UpdateSearchHint (SearchSyntax syntax)
		{
			SearchBox.ToolTip = $"Type a word or phrase, use {syntax}-style syntax, or open Search options.";
		}

		void ShowSettings (Window owner, bool signatures)
		{
			ActionTiming? opening = ActionTiming.Start ("MainWindow.Settings");

			try {
				var before = Preferences.User.Typography;
				var settings = new SettingsWindow (book, BelowLayout.IsChecked == true, SetLayout, ((App) Application.Current).SetGravatar, owner => ShowAccountAsync (null, owner),
					SaveAccountSettingsAsync, DeleteAccountAsync) { Owner = owner };

				if (owner is ComposerWindow)
					settings.ShowComposerMailSettings (signatures);

				settings.TaskbarEnvelopeChanged += UpdateNotificationStyle;
				settings.ConversationGroupingChanged += ApplyConversationGrouping;
				settings.FavoritesVisibilityChanged += FolderTree.SetFavoritesVisible;
				settings.FolderSortChanged += FolderTree.SetAlphabeticalOrder;
				settings.SearchSyntaxChanged += UpdateSearchHint;
				settings.AutoReadChanged += () => {
					autoReadMode = Preferences.User.AutomaticRead;
					autoReadSeconds = Preferences.User.AutoReadSeconds;
					keepUnreadInFilter = Preferences.User.KeepUnreadInFilter;
					ScheduleAutoRead ();
				};

				settings.ContentRendered += (_, _) => {
					opening?.Dispose ();
					opening = null;
				};
				settings.ShowDialog ();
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
				MessageBox.Show (owner, ex.Message, "Cannot open settings", MessageBoxButton.OK, MessageBoxImage.Error);
			} finally {
				opening?.Dispose ();
			}
		}

		async Task<List<MailAccount>?> DeleteAccountAsync (Window owner, MailAccount account)
		{
			statusTimer.Stop ();
			statusPoll?.Cancel ();
			watching?.Cancel ();

			try {
				await folderWork;

				var pending = await Task.Run (() => ImapInbox.HasPendingChanges (account));

				if (!owner.IsVisible)
					return null;

				string warning = $"Remove {account.EmailAddress ?? account.Login} ({account.Host}) from DoodleMail and permanently delete its offline cache?";

				if (pending)
					warning += "\n\nThis cache contains unsynced changes. Deleting it will discard those changes permanently.";

				warning += "\n\nMail on the server, messages in Local Inbox, and queued Outbox messages will not be deleted.";

				if (MessageBox.Show (owner, warning, "Delete account", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
					return null;

				if (connection.For (account.Id) != null)
					connection.Dispose ();

				string path = ImapInbox.DirectoryFor (account);
				string? staged = null;

				if (Directory.Exists (path)) {
					staged = path + ".deleting-" + Guid.NewGuid ().ToString ("N");
					Directory.Move (path, staged);
				}

				try {
					book.Delete (account.Id);
					((App) Application.Current).SetPhotoAccount (book, account, null);
				} catch {
					if (staged != null)
						Directory.Move (staged, path);

					throw;
				}

				if (staged != null) {
					try {
						await Task.Run (() => Directory.Delete (staged, true));
					} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
						MessageBox.Show (owner, $"The account was removed, but some cache files remain at {staged}.\n\n{ex.Message}",
							"Incomplete cache cleanup", MessageBoxButton.OK, MessageBoxImage.Warning);
					}
				}

				var target = location.Account?.Id == account.Id ? new Location (Destination.Inbox) : location;
				var profiles = book.List ();

				Populate (profiles);
				FolderTree.Select (target);
				Body.ShowEmpty ();

				return profiles;
			} finally {
				statusTimer.Start ();

				if (IsRemote)
					QueueFolderWork (previous => previous);
			}
		}

		async Task<List<MailAccount>> SaveAccountSettingsAsync (MailAccount edited, byte[]? incoming, byte[]? outgoing, bool clearOutgoing)
		{
			statusTimer.Stop ();
			statusPoll?.Cancel ();
			watching?.Cancel ();
			searchRequest?.Cancel ();
			reading?.Cancel ();

			try {
				await folderWork;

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

				if (IsRemote)
					QueueFolderWork (previous => previous);
			}
		}

		void OnAbout (object sender, RoutedEventArgs e)
		{
			MessageBox.Show (this, "DoodleMail\nDesktop email client\nLicensed under GPL-3.0-only.", "About DoodleMail", MessageBoxButton.OK, MessageBoxImage.Information);
		}

		void OnRefreshFolder (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.RefreshFolder");

			if (IsRemote && IsDraftFolder (location) && search?.Target == location) {
				StartSortedList (search.Text, retainDraftRows: true);
			} else if (search == null || search.Text.Length == 0) {
				OnFolderSelected (location);
			} else {
				SearchBox.Text = search.Text;
				OnSearch (sender, e);
			}
		}

		void OnFindInFolder (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.FindInFolder");

			SearchBox.Focus ();
			SearchBox.SelectAll ();
		}

		void OnCheck (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.Check");

			ShowAccount (lastAccount);
		}

		void LoadPage (ActionTiming? timing = null)
		{
			Import.IsEnabled = true;

			StartSortedList ("", timing);
		}


		/// <summary>
		/// Identifies expected authentication, network, and local storage failures.
		/// </summary>
		internal static bool IsConnectionError (Exception ex)
		{
			return IsMailError (ex) || ex is InvalidOperationException or KeyNotFoundException or
					SocketException or HttpRequestException or CryptographicException or
					MsalException or TokenResponseException or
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
			if (search is { Query.IsFiltered: true, Server: null, Folder: ImapFolderSource } partial) {
				partial.CachedLimit = Math.Max (partial.CachedLimit, partial.CachedOffset + PageSize);
				ReadCachedSearchPage (partial);
			} else if (Messages.IsThreaded && search is { Busy: false } state && state.Offset < state.Count) {
				QueueSearch (state, first: false);
			}
		}

		async void OnImport (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MainWindow.Import");
			bool outbox = location.Kind == Destination.Outbox;
			var account = (e.OriginalSource as MenuItem)?.DataContext as MailAccount;

			if (outbox && account == null) {
				Status.Text = "Select a sending account before queuing mail.";

				return;
			}

			var folder = GetLocalFolder (location);
			var dialog = new OpenFileDialog { Filter = "Email messages (*.eml)|*.eml", Multiselect = true,
				Title = outbox ? $"Send messages using {account!.Label}" : $"Import messages to {folder.Name}" };

			if (dialog.ShowDialog (this) != true)
				return;

			if (outbox && MessageBox.Show (this, $"Send {dialog.FileNames.Length} message(s) to the recipients in the selected files using {account!.Label}?",
				"Send messages", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			Import.IsEnabled = false;
			SendEml.IsEnabled = false;
			int count = 0;

			try {
				if (outbox)
					FilingFolder.For (account, false);

				foreach (var path in dialog.FileNames) {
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
				MessageBox.Show (this, $"Imported {count} before stopping: {ex.Message}", "DoodleMail");
			} finally {
				try {
					OnRefreshFolder (this, e);
				} catch (Exception ex) when (IsMailError (ex)) {
					Status.Text = ex.Message;
				}

				Import.IsEnabled = !IsRemote;
				SendEml.IsEnabled = SendEml.HasItems;
			}
		}
	}
}
