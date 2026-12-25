// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using DoodleMail.Storage;
using static DoodleMail.Desktop.SearchRefinement;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		const int RefinementPage = 15;
		readonly HashSet<Choice> refinements = [];
		readonly Dictionary<Field, int> refinementLimits = [];
		HashSet<Choice> appliedRefinements = [];
		CancellationTokenSource? refining;
		Task refinementWork = Task.CompletedTask;

		void BeginRefinements (bool enabled, bool sameQuery, SearchScope scope = SearchScope.CurrentFolder)
		{
			refining?.Cancel ();
			refining = null;
			appliedRefinements = [];

			if (!enabled || !sameQuery) {
				bool show = enabled && Preferences.User.AutoShowRefinements;

				refinements.Clear ();
				refinementLimits.Clear ();
				ShowRefinementDates (null);
				RefinementPane.IsVisible = show;
				FolderTree.IsVisible = !show;
			}

			RefinementTabs.IsVisible = Messages.RefinementBar.IsVisible = enabled;
			Messages.RefinedCount.Text = "Search results";
			RefinementStatus.Text = "Waiting for results...";
			RefinementAccountSection.IsVisible = scope == SearchScope.AllAccounts || location.Kind == Destination.UnifiedInbox;
			RefinementFolderSection.IsVisible = scope != SearchScope.CurrentFolder;
			RefinementAccounts.Children.Clear ();
			RefinementDates.Children.Clear ();
			RefinementSenders.Children.Clear ();
			RefinementAttachments.Children.Clear ();
			RefinementFolders.Children.Clear ();
			ShowRefinementChips ();
		}

		void OnShowFolders (object? sender, RoutedEventArgs e)
		{
			ShowRefinements (false);
		}

		void OnShowRefinements (object? sender, RoutedEventArgs e)
		{
			ShowRefinements (true);
		}

		void ShowRefinements (bool show)
		{
			if (RefinementPane.IsVisible == show || search is not { Text.Length: > 0 } state)
				return;

			FolderTree.IsVisible = !show;
			RefinementPane.IsVisible = show;

			if (show || refining != null && (refinements.Count != 0 || appliedRefinements.Count != 0))
				RefreshRefinements (state);
			else
				refining?.Cancel ();
		}

		void OnClearRefinements (object? sender, RoutedEventArgs e)
		{
			if (search is { } state) {
				refinements.Clear ();
				ShowRefinementDates (null);
				RefreshRefinements (state);
			}
		}

		void OnRefinementClick (object? sender, RoutedEventArgs e)
		{
			if (sender is not Control { Tag: Choice choice } || search == null)
				return;

			if (choice.Field == Field.Dates) {
				SelectRefinementDate (null);
				return;
			}

			if (sender is CheckBox { IsChecked: true })
				refinements.Add (choice);
			else
				refinements.Remove (choice);

			RefreshRefinements (search);
		}

		void SelectRefinementDate (Choice? date)
		{
			if (search is not { } state)
				return;

			refinements.RemoveWhere (choice => choice.Field == Field.Dates);

			if (date.HasValue)
				refinements.Add (date.Value);

			ShowRefinementDates (date?.Range);
			RefreshRefinements (state);
		}

		void OnRefinementDateBack (object? sender, RoutedEventArgs e)
		{
			SelectRefinementDate (RefinementDateBack.Tag as Choice?);
		}

		void ShowRefinementDates (ReceivedRange? range)
		{
			RefinementStart.SelectedDate = range?.Start.ToDateTime (TimeOnly.MinValue);
			RefinementEnd.SelectedDate = range?.End.ToDateTime (TimeOnly.MinValue);
			DateRangeError.Text = null;
		}

		void OnInvalidRefinementDate (object? sender, CalendarDatePickerDateValidationErrorEventArgs e)
		{
			if (sender is CalendarDatePicker picker)
				picker.SelectedDate = null;

			DateRangeError.Text = "Enter a valid date or choose one from the calendar.";
		}

		void OnApplyDateRange (object? sender, RoutedEventArgs e)
		{
			if (RefinementStart.SelectedDate is not DateTime start || RefinementEnd.SelectedDate is not DateTime end) {
				DateRangeError.Text = "Choose a start and end date.";
				return;
			}

			if (end.Date < start.Date) {
				DateRangeError.Text = "The end date must be on or after the start date.";
				return;
			}

			var current = refinements.SingleOrDefault (choice => choice.Field == Field.Dates).Range;
			var from = DateOnly.FromDateTime (start);
			var to = DateOnly.FromDateTime (end);

			DateRangeError.Text = null;

			if (current == null || current.Start != from || current.End != to)
				SelectRefinementDate (DateChoice (from, to));
		}

		static TextBlock RefinementLabel (string text)
		{
			return new TextBlock {
				Text = text, TextWrapping = TextWrapping.NoWrap, MaxLines = 1,
				TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
			};
		}

		string RefinementDescription (Choice choice)
		{
			if (choice.Field == Field.Accounts && notificationAccounts.FirstOrDefault (a => a.Id == choice.Account) is { } account) {
				var address = account.EmailAddress ?? account.Login;

				return choice.Label == address ? address : $"{choice.Label} ({address})";
			}

			return choice.Group == null ? choice.Label : choice.Group + FolderTreeView.DisplaySeparator + choice.Label;
		}

		void ShowRefinementChips ()
		{
			ClearRefinements.IsVisible = refinements.Count > 0;
			RefinementDateBack.IsVisible = false;
			Messages.RefinementChips.Children.Clear ();

			foreach (var choice in refinements) {
				if (choice.Field == Field.Dates) {
					var parent = choice.Range?.Parent;
					var name = parent?.Label ?? "All dates";

					RefinementDateBackLabel.Text = $"\u2039 {name}";
					RefinementDateBack.Tag = parent;
					AutomationProperties.SetName (RefinementDateBack, $"Back to {name}");
					RefinementDateBack.IsVisible = true;
				}

				var label = RefinementLabel (choice.Field == Field.Senders ? SenderBadge.ForSender (choice.Label, null).Label : choice.Label);
				var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
				var chip = new Button {
					Content = content, Tag = choice, Padding = new Thickness (9, 2), Margin = new Thickness (0, 3, 5, 0),
					CornerRadius = new CornerRadius (14), MinHeight = 0
				};
				var description = $"Remove {choice.Field}: {RefinementDescription (choice)}";

				label.MaxWidth = 152;
				content.Children.Add (label);
				content.Children.Add (new TextBlock { Text = "\u00d7" });
				ToolTip.SetTip (chip, description);
				AutomationProperties.SetName (chip, description);
				chip.Click += OnRefinementClick;
				Messages.RefinementChips.Children.Add (chip);
			}
		}

		void AddRefinementChoice (StackPanel panel, Choice choice, int count, Guid? senderAccount = null)
		{
			bool selected = refinements.Contains (choice);
			var content = new DockPanel ();
			var number = RefinementLabel ($"{count:N0}");
			var description = RefinementDescription (choice);
			var label = choice.Label;

			number.Opacity = .75;
			number.Margin = new Thickness (6, 0, 0, 0);
			DockPanel.SetDock (number, Dock.Right);
			content.Children.Add (number);

			if (choice.Field == Field.Senders) {
				var sender = SenderBadge.ForSender (choice.Label, senderAccount);

				label = sender.Label;

				if (sender.Avatar != null) {
					content.Children.Add (new ContentControl {
						Content = sender.Avatar, ContentTemplate = (IDataTemplate) App.Current.Resources["SenderAvatar"]!,
						Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center,
						Margin = new Thickness (0, 0, 6, 0), IsHitTestVisible = false
					});
				}
			}

			if (choice.Field == Field.Dates) {
				var button = new Button {
					Content = content, Theme = (ControlTheme?) App.Current.Resource ("EditorToolbarButton"),
					HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
					Padding = new Thickness (5, 3)
				};

				content.Children.Add (new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
				AutomationProperties.SetName (button, $"Received: {description}, {count:N0}");
				ToolTip.SetTip (button, description);
				button.Click += (_, _) => SelectRefinementDate (choice);
				panel.Children.Add (button);
				return;
			}

			var check = new CheckBox { Tag = choice, Content = content, IsChecked = selected, IsEnabled = selected || count > 0 };

			content.Children.Add (RefinementLabel (label));
			AutomationProperties.SetName (check, $"{description}, {count:N0}");
			ToolTip.SetTip (check, description);
			check.Click += OnRefinementClick;
			panel.Children.Add (check);
		}

		void ShowChoices (StackPanel panel, Field field, KeyValuePair<Choice, int>[] counts, Dictionary<string, Guid?>? senderAccounts = null)
		{
			int limit = Math.Max (refinementLimits.GetValueOrDefault (field, RefinementPage), refinements.Count (choice => choice.Field == field));
			var page = counts.Take (limit);

			panel.Children.Clear ();

			if (field == Field.Folders) {
				// Group only the visible page so a selected folder never moves behind Show more.
				foreach (var group in page.GroupBy (pair => (pair.Key.Account, pair.Key.Group))) {
					if (group.Key.Group is { } name) {
						var heading = RefinementLabel (name);

						heading.FontWeight = FontWeight.SemiBold;
						heading.Margin = new Thickness (0, 6, 0, 2);
						ToolTip.SetTip (heading, name);
						panel.Children.Add (heading);
					}

					foreach (var (choice, count) in group)
						AddRefinementChoice (panel, choice, count);
				}
			} else {
				foreach (var (choice, count) in page)
					AddRefinementChoice (panel, choice, count, senderAccounts?.GetValueOrDefault (choice.Label));
			}

			if (counts.Length > limit) {
				var more = new Button { Content = "Show more", Margin = new Thickness (0, 4) };

				more.Click += (_, _) => {
					refinementLimits[field] = limit + RefinementPage;
					ShowChoices (panel, field, counts, senderAccounts);
				};

				panel.Children.Add (more);
			}
		}

		static Source RefinementSource (Location target, string path, bool combined)
		{
			var id = target.Account?.Id;
			var name = FolderTreeView.AccountName (target.Account);
			var prefix = name + FolderTreeView.DisplaySeparator;

			if (combined && path.StartsWith (prefix, StringComparison.Ordinal))
				path = path[prefix.Length..];

			return new Source (new Choice (Field.Accounts, name, id), new Choice (Field.Folders, path, id, name));
		}

		static Row[] ReadCombinedDetails (LocalStore store, SearchHit[] hits, CancellationToken token)
		{
			// A progressive cache scan reuses existing hit objects. Only read newly arrived
			// memberships; a server replacement supplies new hits even when the count is unchanged.
			foreach (var group in hits.Where (hit => hit.Refinement == null).GroupBy (hit => hit.Folder)) {
				token.ThrowIfCancellationRequested ();

				var target = group.Key;
				var batch = group.ToArray ();
				var source = RefinementSource (target, batch[0].Path, true);
				Row[] rows;

				if (batch[0].Entry is ArchiveRow) {
					var uids = batch.Select (hit => ((ArchiveRow) hit.Entry).Uid).ToArray ();

					rows = ReadLocal (store, target.Kind == Destination.Outbox ? LocalMailbox.Outbox : target.LocalId, source, uids, token);
				} else {
					var entries = batch.Select (hit => (InboxRow) hit.Entry).ToArray ();

					rows = ImapInbox.ReadRefinement (target.Account!, target.Folder, source,
						entries.Select (entry => entry.Uid).ToArray (), entries.Select (entry => entry.Key).ToArray (), token);
				}

				for (int i = 0; i < batch.Length; i++) {
					if (batch[i].Entry is InboxRow entry)
						batch[i].Refinement = new Row (source, entry.Sender, entry.FetchedTypes ?? rows[i].Types, ReceivedDay (entry.Received) ?? rows[i].Received);
					else
						batch[i].Refinement = rows[i];
				}
			}

			return Array.ConvertAll (hits, hit => hit.Refinement!);
		}

		static Row[] ReadDetails (LocalStore store, Location target, string path, FolderResult? result, IReadOnlyList<Guid> keys,
			SearchHit[]? hits, CancellationToken token)
		{
			if (hits != null)
				return ReadCombinedDetails (store, hits, token);

			if (result == null || result.Count == 0)
				return [];

			var source = RefinementSource (target, path, false);

			if (result.LocalUids is { } local)
				return ReadLocal (store, target.Kind == Destination.Outbox ? LocalMailbox.Outbox : target.LocalId, source, local, token);

			if (result.ReadDetails != null)
				return result.ReadDetails (source, token);

			return ImapInbox.ReadRefinement (target.Account!, target.Folder, source, null, keys, token);
		}

		void RefreshRefinements (FolderSearch state)
		{
			if (state != search || deliveryStop.IsCancellationRequested || !Messages.RefinementBar.IsVisible || archive is not { } store)
				return;

			refining?.Cancel ();
			ShowRefinementChips ();

			if (state.AllHits == null && state.FullResult == null && (state.Busy || searchRequest != null))
				return;

			if (refinements.Count == 0) {
				if (state.AllHits != null && (state.Cached == null || appliedRefinements.Count > 0)) {
					BindCombined (state, state.AllHits);
				} else if (state.FullResult != null && appliedRefinements.Count > 0) {
					BindRefinedFolder (state, state.FullResult);
				}

				if (appliedRefinements.Count > 0) {
					CancelSearchContext ();
					jumping?.Cancel ();
					appliedRefinements.Clear ();
					Status.Text = FolderListStatus (state);
					UpdateFilingButtons ();
				}

				Messages.RefinedCount.Text = $"{state.AllHits?.Length ?? state.FullResult?.Count ?? state.CachedKeys.Count:N0} matches";

				if (!RefinementPane.IsVisible)
					return;
			}

			if (state.FullResult == null && !state.Combined && state.Folder is ImapFolderSource remote && state.CachedKeys.Count != 0)
				state.FullResult = remote.CachedResult (state.CachedKeys.ToArray (), ImapAttachmentMatches.Create (state.Query.Plan));

			refinementWork = RefreshRefinementsAsync (state, store, refinementWork);
		}

		async Task RefreshRefinementsAsync (FolderSearch state, LocalStore store, Task previous)
		{
			using var request = refining = CancellationTokenSource.CreateLinkedTokenSource (deliveryStop.Token);
			var token = request.Token;
			var selected = new HashSet<Choice> (refinements);
			var hits = state.AllHits;
			var original = state.FullResult;
			bool count = RefinementPane.IsVisible;
			int total = hits?.Length ?? original?.Count ?? 0;
			var details = state.Details;
			var path = hits == null ? FolderTree.SearchFolderName (state.Target).Path : string.Empty;
			bool bind = !selected.SetEquals (appliedRefinements) || hits != null && state.Cached == null;

			RefinementStatus.Text = "Updating filters...";

			try {
				// Do not let overlapping publications read the same cache or populate the same hit twice.
				await previous;
				token.ThrowIfCancellationRequested ();

				var result = await Task.Run (() => {
					using var timing = ActionTiming.Begin ("search.refine");

					details ??= ReadDetails (store, state.Target, path, original, state.CachedKeys, hits, token);
					var filtered = Apply (details, selected, count, token);
					var subset = original;
					var visible = hits;

					if (bind && filtered.Positions is { } positions) {
						if (hits != null) {
							visible = positions.Select (i => hits[i]).ToArray ();
						} else if (original != null) {
							subset = original.SelectPositions?.Invoke (positions, token) ??
								throw new InvalidOperationException ("This search does not have a stable membership list.");
						}
					}

					return (filtered, subset, visible);
				}, token);

				if (token.IsCancellationRequested || search != state || hits != state.AllHits || !ReferenceEquals (original, state.FullResult))
					return;

				state.Details = details;

				if (bind) {
					CancelSearchContext ();
					jumping?.Cancel ();

					if (result.visible != null) {
						BindCombined (state, result.visible);
					} else if (result.subset != null) {
						BindRefinedFolder (state, result.subset);
					}

					appliedRefinements = selected;
					UpdateFilingButtons ();
					Status.Text = FolderListStatus (state);
				}

				int shown = result.filtered.Positions?.Count ?? total;

				Messages.RefinedCount.Text = selected.Count == 0 ? $"{total:N0} matches" : $"{shown:N0} of {total:N0} matches";

				if (count && RefinementPane.IsVisible) {
					var groups = result.filtered.Groups;

					if (RefinementAccountSection.IsVisible)
						ShowChoices (RefinementAccounts, Field.Accounts, groups.GetValueOrDefault (Field.Accounts) ?? []);

					ShowChoices (RefinementDates, Field.Dates, groups[Field.Dates]);
					ShowChoices (RefinementSenders, Field.Senders, groups.GetValueOrDefault (Field.Senders) ?? [], result.filtered.SenderAccounts);
					ShowChoices (RefinementAttachments, Field.Attachments, groups.GetValueOrDefault (Field.Attachments) ?? []);

					if (RefinementFolderSection.IsVisible)
						ShowChoices (RefinementFolders, Field.Folders, groups.GetValueOrDefault (Field.Folders) ?? []);

					RefinementStatus.Text = result.filtered.Partial ?
						"Partial counts. Some details aren't cached." : shown == 0 ? "No matches." : null;
				}
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
			} catch (Exception ex) when (IsConnectionError (ex) || ex is System.Text.Json.JsonException) {
				if (!token.IsCancellationRequested && search == state) {
					if (hits != null && state.Cached == null) {
						// A failed filter must not leave a superseded cache preview selectable.
						appliedRefinements.Clear ();
						BindCombined (state, hits);
						UpdateFilingButtons ();
					}

					refinements.Clear ();
					refinements.UnionWith (appliedRefinements);
					ShowRefinementDates (refinements.SingleOrDefault (choice => choice.Field == Field.Dates).Range);
					ShowRefinementChips ();
					Messages.RefinedCount.Text = $"{state.Count:N0} matches";
					Status.Text = RefinementStatus.Text = $"Cannot update filters: {ex.Message}";
				}
			} finally {
				if (refining == request)
					refining = null;
			}
		}

		void BindRefinedFolder (FolderSearch state, FolderResult subset)
		{
			bool partial = state.Server == null && state.Folder is ImapFolderSource;

			if (Messages.SelectedItem != null)
				Messages.RememberFilterSelection ();

			if (state.Server != null)
				state.Server = subset;
			else
				state.Cached = subset;

			state.Offset = subset.Count;
			state.AheadOfPage.Clear ();
			ShowVirtualResults (state, new Dictionary<int, object> ());
			Messages.SetSelectableResult (partial ? null : subset);
		}
	}
}
