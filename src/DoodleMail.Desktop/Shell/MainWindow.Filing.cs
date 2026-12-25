// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly DispatcherTimer confirmationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds (5) };
		const string RecentFilingFolders = "recentFilingFolders";

		void ShowActionConfirmation (string message)
		{
			if (!Preferences.User.ShowActionConfirmations)
				return;

			confirmationTimer.Stop ();
			ActionConfirmation.Text = message;
			ActionConfirmation.IsVisible = true;
			confirmationTimer.Start ();
		}

		void ClearActionConfirmation (object? sender, EventArgs e)
		{
			confirmationTimer.Stop ();
			ActionConfirmation.IsVisible = false;
		}

		bool CanTransferSelection {
			get {
				return !movingSelection && emptyingFolder == null && !changingFolder && CanMarkSelection &&
					(search is { Combined: true } ? SearchHitsReady : !IsRemote || search?.Server is { } result && ReferenceEquals (result, Messages.SelectableResult));
			}
		}

		bool SearchHitsReady {
			get {
				return search is { Combined: true, Busy: false, Cached: { } result } && ReferenceEquals (result, Messages.SelectableResult);
			}
		}

		bool CanMoveFromView {
			get { return location.Kind is not (Destination.Outbox or Destination.UnifiedInbox) || SearchHitsReady; }
		}

		HashSet<Location> FilingSources ()
		{
			if (SearchHitsReady)
				return SelectedHitFolders ().ToHashSet ();

			return [location.Account?.Provider == MailHost.Pop3 ? new Location (Destination.Inbox) : location];
		}

		void PopulateFilingActions (MenuItem copy, MenuItem move)
		{
			copy.Items.Clear ();
			move.Items.Clear ();
			copy.IsEnabled = CanTransferSelection;
			move.IsEnabled = copy.IsEnabled && CanMoveFromView;

			if (!copy.IsEnabled)
				return;

			var all = FolderTree.FilingDestinations ().ToArray ();
			var recent = Preferences.User.Get<string[]> (RecentFilingFolders) ?? [];
			var sources = FilingSources ();

			BuildFilingMenu (copy, false, MessageFolder, all, recent);

			if (move.IsEnabled)
				BuildFilingMenu (move, true, MessageFolder, all.Where (item => !sources.Contains (item.Target)).ToArray (), recent);
		}

		void OnMoveToMenu (object sender, RoutedEventArgs e)
		{
			MoveToMenu.Open (MoveToButton);
		}

		void OnPrepareMoveTo (object? sender, ItemsControl menu)
		{
			menu.Items.Clear ();

			if (!CanTransferSelection || !CanMoveFromView)
				return;

			var sources = FilingSources ();
			var folders = FolderTree.FilingDestinations ().Where (item => !sources.Contains (item.Target)).ToArray ();
			var recent = Preferences.User.Get<string[]> (RecentFilingFolders) ?? [];

			BuildFilingMenu (menu, true, MessageFolder, folders, recent);
		}

		void BuildFilingMenu (ItemsControl menu, bool move, Location source, (Location Target, string Key, string Name, string Path)[] folders, string[] recent)
		{
			var filter = new TextBox { PlaceholderText = "Search folders", Height = 30, InnerLeftContent = SearchGlyph () };

			filter.Classes.Add ("FilingSearch");
			AutomationProperties.SetName (filter, "Search folders");

			var field = new MenuItem { Header = filter, Width = 260, Focusable = false, StaysOpenOnClick = true, Theme = (ControlTheme?) Resources["FilingSearchRow"] };
			var heading = new MenuItem { IsEnabled = false };
			var browse = new MenuItem { Header = "Select a different folder..." };

			menu.Items.Add (field);
			menu.Items.Add (heading);
			menu.Items.Add (new Separator ());
			menu.Items.Add (browse);

			filter.TextChanged += (_, _) => ShowFilingMatches (menu, heading, (filter.Text ?? "").Trim (), move, source, folders, recent);
			filter.Loaded += (_, _) => filter.Focus ();
			filter.AddHandler (KeyDownEvent, (_, e) => {
				if (e.Key == Key.Down && menu.Items.OfType<MenuItem> ().FirstOrDefault (row => row != field && row.IsEnabled) is { } first) {
					first.Focus ();
					e.Handled = true;
				}
			}, RoutingStrategies.Tunnel);

			browse.Click += async (_, _) => {
				var selection = CaptureFilingSelection (null);
				var tree = FolderTree.FilingTree (folders.Select (item => item.Target).ToHashSet ());
				var dialog = new MoveFolderWindow (tree, move);

				if (await dialog.ShowDialog<bool?> (this) == true && dialog.Choice.Parent is { } target)
					FileSelection (folders.First (item => item.Target == target), move, captured: selection);
			};

			ShowFilingMatches (menu, heading, "", move, source, folders, recent);
		}

		/// <summary>
		/// Draws the magnifier shown inside the folder filter box.
		/// </summary>
		static Avalonia.Controls.Shapes.Path SearchGlyph ()
		{
			var glyph = new Avalonia.Controls.Shapes.Path {
				StrokeThickness = 1.4,
				Margin = new Avalonia.Thickness (8, 0, 8, 0),
				VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
				Data = Geometry.Parse ("M 11,6 A 5,5 0 1 1 1,6 A 5,5 0 1 1 11,6 M 9.5,9.5 L 15,15")
			};

			glyph.Bind (Avalonia.Controls.Shapes.Shape.StrokeProperty, glyph.GetResourceObservable ("TextFillColorPrimaryBrush"));

			return glyph;
		}

		void ShowFilingMatches (ItemsControl menu, MenuItem heading, string query, bool move, Location source,
			(Location Target, string Key, string Name, string Path)[] folders, string[] recent)
		{
			// Leave the text box in place so rebuilding the result rows doesn't steal keyboard focus.
			while (menu.Items.Count > 4)
				menu.Items.RemoveAt (2);

			var title = new TextBlock { Text = query.Length == 0 ? "Most Recent" : "Matching Folders", FontWeight = FontWeight.Bold };
			title.Bind (TextBlock.ForegroundProperty, title.GetResourceObservable ("TextFillColorPrimaryBrush"));
			heading.Header = title;

			var matches = query.Length == 0
				? recent.Distinct ().SelectMany (key => folders.Where (item => item.Key == key)).Take (5)
				: folders.Where (item => item.Name.Contains (query, StringComparison.OrdinalIgnoreCase))
					.OrderByDescending (item => item.Target.Account?.Id == source.Account?.Id)
					.ThenBy (item => item.Path, StringComparer.CurrentCultureIgnoreCase).Take (6);

			int index = 2;

			foreach (var group in matches.GroupBy (item => item.Target.Account?.Id)) {
				var account = group.First ().Target.Account?.Login ?? "Local Folders";
				var label = FilingLabel (account, "");

				label.Bind (TextBlock.ForegroundProperty, label.GetResourceObservable ("TextFillColorSecondaryBrush"));
				menu.Items.Insert (index++, new MenuItem { Header = label, Icon = MenuIcon ("Person"), IsEnabled = false });

				foreach (var item in group) {
					var name = FilingLabel (item.Name, query);
					var choice = new MenuItem { Header = name, Icon = MenuIcon ("Folder") };

					ToolTip.SetTip (choice, item.Path);
					AutomationProperties.SetName (choice, item.Name);
					choice.Click += (_, _) => FileSelection (item, move);
					menu.Items.Insert (index++, choice);
				}
			}
		}

		/// <summary>
		/// Creates a menu icon from one of the Fluent geometry resources.
		/// </summary>
		static PathIcon MenuIcon (string key)
		{
			return new PathIcon { Data = (Geometry?) App.Current.Resource (key), Width = 16, Height = 16 };
		}

		static TextBlock FilingLabel (string text, string query)
		{
			var label = new TextBlock { MaxWidth = 185, TextTrimming = TextTrimming.CharacterEllipsis };
			var inlines = new InlineCollection ();
			int start = 0;

			while (query.Length != 0) {
				int match = text.IndexOf (query, start, StringComparison.OrdinalIgnoreCase);

				if (match < 0)
					break;

				inlines.Add (new Run (text[start..match]));
				start = match + query.Length;

				var bold = new Bold ();
				bold.Inlines.Add (new Run (text[match..start]));
				inlines.Add (bold);
			}

			inlines.Add (new Run (text[start..]));
			label.Inlines = inlines;

			return label;
		}

		bool CanQuickMove {
			get {
				return archive != null && !movingSelection && emptyingFolder == null && !changingFolder &&
					manualMarks.Count == 0 && FolderTree.SelectedLocation == location && CanMoveFromView &&
					(search is { Combined: true } ? SearchHitsReady : !IsRemote || search?.Server is { } result && ReferenceEquals (result, Messages.SelectableResult));
			}
		}

		async void ChooseRowDestination (IFolderEntry row)
		{
			if (!CanQuickMove)
				return;

			var state = search;
			var origin = (row as SearchHit)?.Folder ?? location;
			var source = origin.Account?.Provider == MailHost.Pop3 ? new Location (Destination.Inbox) : origin;
			var folders = FolderTree.FilingDestinations ().Where (item => item.Target != source).ToArray ();
			var tree = FolderTree.FilingTree (folders.Select (item => item.Target).ToHashSet ());
			var dialog = new MoveFolderWindow (tree, moveMessages: true);

			if (await dialog.ShowDialog<bool?> (this) == true && dialog.Choice.Parent is { } destination && search == state)
				FileSelection (folders.First (item => item.Target == destination), move: true, clicked: row);
		}

		sealed record FilingSelection (Location Source, FolderResult? View, FolderResult? Result, (int Start, int End)[] Ranges,
			IFolderEntry[] Rows, bool WholeResult, InboxRow[] Preview)
		{
			/// <summary>
			/// Gets the source groups captured before a cross-folder drag or confirmation.
			/// </summary>
			internal HitGroup[]? Groups { get; init; }

			/// <summary>
			/// Gets the captured folder-local UIDs for a logical selection in one Unified Inbox source.
			/// </summary>
			internal UniqueId[]? Uids { get; init; }

			/// <summary>
			/// Gets the full selection size without reading unloaded rows.
			/// </summary>
			internal int Count => Groups?.Sum (group => group.Count) ?? (Result == null ? Rows.Length : Ranges.Sum (range => range.End - range.Start));
		}

		FilingSelection CaptureFilingSelection (IFolderEntry? clicked)
		{
			if (SearchHitsReady) {
				return new FilingSelection (location, Messages.SelectableResult, null, [], [], clicked == null && Messages.SelectedResult != null, []) {
					Groups = SelectedHits (clicked is SearchHit hit ? [hit] : null)
				};
			}

			var result = clicked == null ? Messages.SelectedResult : null;
			bool whole = result != null;
			var ranges = clicked == null ? Messages.SelectedRanges.ToArray () : [];

			if (ranges.Length != 0)
				result = Messages.SelectableResult;
			else if (result != null)
				ranges = [(0, result.Count)];

			IFolderEntry[] rows = clicked != null ? [clicked] : result == null ? Messages.CaptureSelectedMessages () : [];
			InboxRow[] preview = clicked is InboxRow single ? [single] : IsRemote ? Messages.CaptureDeletePreview () : [];

			return new FilingSelection (location, Messages.SelectableResult, result, ranges, rows, whole, preview);
		}

		async void OnMessageDragRequested (PointerPressedEventArgs e)
		{
			if (!CanTransferSelection)
				return;

			var selection = CaptureFilingSelection (null);
			int count = selection.Count;

			if (count == 0)
				return;

			var sources = FilingSources ();
			var folders = FolderTree.FilingDestinations ().ToDictionary (item => item.Target);
			var drop = await FolderTree.DragMessagesAsync (e, count, (target, move) =>
				CanTransferSelection && selection.Source == location && ReferenceEquals (selection.View, Messages.SelectableResult) &&
				folders.ContainsKey (target) && (!move || (!sources.Contains (target) && CanMoveFromView)));

			if (drop is { } accepted && FolderTree.FilingDestinations ().Any (item => item.Target == accepted.Target && item.Key == folders[accepted.Target].Key))
				FileSelection (folders[accepted.Target], accepted.Move, captured: selection);
		}

		async void FileSelection ((Location Target, string Key, string Name, string Path) choice, bool move, IFolderEntry? clicked = null, FilingSelection? captured = null)
		{
			var destination = choice.Target;

			if (!(clicked == null ? CanTransferSelection : CanQuickMove) || !FolderTree.ContainsLocation (destination))
				return;

			var selection = captured ?? CaptureFilingSelection (clicked);
			var (target, view, result, _, rows, whole, preview) = selection;

			if (target != location || !ReferenceEquals (view, Messages.SelectableResult))
				return;

			var state = search;
			var verb = move ? "Move" : "Copy";

			if (whole && (await MessageBox.ShowAsync (this, $"{verb} all {selection.Count:N0} messages to {choice.Path}?",
				$"{verb} messages", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes ||
				target != location || !ReferenceEquals (view, Messages.SelectableResult) || !CanTransferSelection))
				return;

			if (state is { Combined: true } && selection.Groups is { } groups) {
				FileSearchHits (state, groups, verb, choice.Target, move, choice.Key);
				return;
			}

			bool remote = IsRemote;
			var stop = deliveryStop.Token;

			if (!move)
				preview = [];

			var selected = move && !whole ? Messages.SelectedItem : null;

			if (captured != null && (rows.Length != 1 || !ReferenceEquals (rows[0], selected)) ||
				clicked != null && (Messages.SelectedCount != 1 || !ReferenceEquals (clicked, selected)))
				selected = null;

			var neighbor = selected != null ? Messages.CaptureMoveNeighbor (Preferences.User.AfterMovingMessage) : null;

			if (clicked == null || selected != null)
				CancelAutoRead ();

			movingSelection = true;
			SetMovePreview (preview, true);
			UpdateFilingButtons ();
			Status.Text = move ? "Moving selected messages..." : "Copying selected messages...";

			QueueFolderWork (async previous => {
				List<UniqueId>? removed = null;
				bool attempted = false;
				bool moved = false;
				UniqueId? next = null;

				try {
					await previous;

					stop.ThrowIfCancellationRequested ();

					var transfer = await TransferSelectionAsync (selection, destination, move, () => attempted = true, stop, neighbor);
					var ids = transfer.Ids;

					next = transfer.Next;

					if (move && remote && destination.Account?.Id == target.Account?.Id)
						removed = ids;

					moved = move;

					if (move) {
						Status.Text = string.Empty;
						ShowActionConfirmation ($"Moved {ids.Count:N0} to {choice.Path}.");
					} else {
						ShowTemporaryStatus ($"Copied {ids.Count:N0} to {choice.Path}.");
					}

					RememberFilingFolder (choice.Key);
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException or ArgumentException) {
					SetMovePreview (preview, null);

					var caution = attempted ? " Check both folders before retrying; part of the transfer may have completed." : "";

					var failure = $"{verb} failed: {ex.Message}{caution}";

					Status.Text = failure;
					await MessageBox.ShowAsync (this, failure, $"{verb} messages", MessageBoxButton.OK, MessageBoxImage.Error);
				} finally {
					movingSelection = false;
					UpdateFilingButtons ();

					if (attempted && !stop.IsCancellationRequested) {
						if (location == target && (move || destination == target))
							RefreshChangedFolder (target, state, remote ? new MovePreview (preview, removed) : null, moved ? selected : null, next);
						else {
							SetMovePreview (preview, null);

							if (location == destination)
								OnRefreshFolder (this, new RoutedEventArgs ());
						}

						if (destination.Account != null)
							PollFolderCounts (destination);
						else
							FolderTree.SetUnread (destination, GetLocalFolder (destination).UnreadCount);

						if (move && remote)
							acknowledgedFolders.Add (target);

						if (move && !remote)
							FolderTree.SetUnread (target, GetLocalFolder (target).UnreadCount);

						if (move && !remote || destination.Account == null)
							UpdateLocalCounts ();
					} else {
						SetMovePreview (preview, null);
					}
				}
			});
		}

		void RememberFilingFolder (string key)
		{
			try {
				var recent = Preferences.User.Get<string[]> (RecentFilingFolders) ?? [];

				Preferences.User.Set (RecentFilingFolders, recent.Prepend (key).Distinct ().Take (5).ToArray ());
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = $"Could not save recent folders: {ex.Message}";
			}
		}

		void FileSearchHits (FolderSearch state, HitGroup[] hits, string verb, Location? destination, bool move,
			string? recent = null, SpecialFolder? role = null)
		{
			if (hits.Length == 0)
				return;

			if (move && hits.Any (hit => hit.Folder == destination)) {
				Status.Text = "Some selected messages are already in the destination folder.";
				return;
			}

			if (destination == null && role == null)
				throw new ArgumentNullException (nameof (destination));

			var stop = deliveryStop.Token;

			CancelAutoRead ();
			movingSelection = true;
			UpdateFilingButtons ();
			Status.Text = $"{verb}: {hits.Sum (group => group.Count):N0} messages...";

			QueueFolderWork (async previous => {
				var changed = new HashSet<Location> ();
				int completed = 0;

				try {
					await previous;

					foreach (var group in hits) {
						stop.ThrowIfCancellationRequested ();

						var target = group.Folder;
						var rows = group.Hits.Select (hit => hit.Entry).ToArray ();

						if (destination != null) {
							var selection = new FilingSelection (target, null, null, [], rows, false, []) { Uids = group.Uids };

							await TransferSelectionAsync (selection, destination, move, () => {
								changed.Add (destination);

								if (move)
									changed.Add (target);
							}, stop);
						} else if (role is { } special) {
							changed.Add (target);
							await MoveSearchGroupAsync (target, rows, group.Uids, special, changed, stop);
						}

						completed += group.Count;
					}

					if (recent != null)
						RememberFilingFolder (recent);

					ShowActionConfirmation ($"{verb} completed for {completed:N0} messages.");
				} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				} catch (Exception ex) when (IsConnectionError (ex) || ex is FolderNotFoundException or ArgumentException) {
					await MessageBox.ShowAsync (this, $"{verb} stopped after {completed:N0} confirmed messages. Check the affected folders before retrying. {ex.Message}",
						$"{verb} messages", MessageBoxButton.OK, MessageBoxImage.Error);
				} finally {
					movingSelection = false;
					UpdateFilingButtons ();

					if (!stop.IsCancellationRequested && changed.Count != 0) {
						foreach (var folder in changed) {
							if (folder.Account != null)
								PollFolderCounts (folder);
							else
								FolderTree.SetUnread (folder, GetLocalFolder (folder).UnreadCount);
						}

						UpdateLocalCounts ();

						if (search == state && FolderTree.SelectedLocation == state.Target)
							StartSortedList (state.Text, changedFolders: changed);
						else if (changed.Contains (location) && FolderTree.SelectedLocation == location)
							OnRefreshFolder (this, new RoutedEventArgs ());
					}
				}
			});
		}

		async Task MoveSearchGroupAsync (Location target, IFolderEntry[] rows, UniqueId[]? uids, SpecialFolder role, HashSet<Location> changed, CancellationToken stop)
		{
			if (target.Account == null) {
				var source = GetLocalFolder (target);
				var local = (role == SpecialFolder.Archive ? archiveTarget : trashTarget) ?? throw new InvalidOperationException ($"No local {role} folder was found.");
				var ids = uids?.ToList () ?? await ResolveMoveUidsAsync (source, null, [], rows, stop);

				changed.Add (new Location (Destination.Local, Folder: local.Name, LocalId: local.Id));
				await FolderActions.MoveSelectionAsync (source, local, ids, stop);
			} else {
				var client = await SearchClientAsync (target, stop);

				client = await SynchronizeFlagChangesAsync (target, client, stop, deferCounts: true);

				var source = await client.GetFolderAsync (target.Folder, stop);
				var folder = await FolderActions.ResolveMoveDestinationAsync (client, role, stop, target.Account.Archive);
				var ids = uids?.ToList () ?? await ResolveMoveUidsAsync (source, null, [], rows, stop);

				if (folder != null)
					changed.Add (target with { Folder = folder.FullName });

				await MoveRemoteUidsAsync (target, client, source, folder, ids, stop);
			}
		}

		async Task<(List<UniqueId> Ids, UniqueId? Next)> TransferSelectionAsync (FilingSelection selection, Location destination, bool move,
			Action starting, CancellationToken stop, Func<IMailFolder, CancellationToken, Task<UniqueId?>>? neighbor = null)
		{
			var target = selection.Source;
			bool remote = target is { Kind: Destination.Account, Account.Provider: not MailHost.Pop3 };
			bool separate = destination.Account?.Id != (remote ? target.Account!.Id : (Guid?) null);
			var client = remote ? await SearchClientAsync (target, stop) : null;

			if (move && client != null)
				client = await SynchronizeFlagChangesAsync (target, client, stop, deferCounts: true);

			IMailFolder source = client != null ? await client.GetFolderAsync (target.Folder, stop) : GetLocalFolder (target);
			using var other = separate && destination.Account != null ? ImapDiagnostics.CreateClient () : null;

			if (other != null)
				await AccountSignIn.ConnectIndependentClientAsync (book, destination.Account!, other, stop);

			var receiver = other ?? client;
			IMailFolder folder = destination.Account == null ? GetLocalFolder (destination) : await receiver!.GetFolderAsync (destination.Folder, stop);
			var ids = selection.Uids?.ToList () ?? await ResolveMoveUidsAsync (source, selection.Result, selection.Ranges, selection.Rows, stop);

			if (move && client != null && (separate ? !client.Capabilities.Contains (ImapCapability.UidPlus) :
				!client.Capabilities.Contains (ImapCapability.Move) && (FolderActions.MarksDeletedInPlace (client) || client.Capabilities.Contains (ImapCapability.GMailExt1))))
				throw new InvalidOperationException ("This server cannot safely remove just the selected messages for this move. Use Copy instead.");

			var next = neighbor == null ? null : await neighbor (source, stop);

			starting ();

			if (move && !separate) {
				if (client != null) {
					await MoveRemoteUidsAsync (target, client, source, folder, ids, stop);
				} else {
					if (folder.Access == FolderAccess.ReadOnly)
						await folder.OpenAsync (FolderAccess.ReadWrite, stop);

					await FolderActions.MoveSelectionAsync (source, folder, ids, stop);
				}
			} else {
				bool append = separate || client != null && !client.Capabilities.Contains (ImapCapability.UidPlus);

				await FolderActions.TransferAsync (source, folder, ids, move, append, move && client != null ?
					batch => Task.Run (() => ImapInbox.UpdateDeletedBatchAsync (target.Account!, client, source.FullName, batch, true, stop), stop) : null, stop);
			}

			return (ids, next);
		}
	}
}
