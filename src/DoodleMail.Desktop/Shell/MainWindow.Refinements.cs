// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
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
		readonly Dictionary<Field, Expander> refinementSections = [];
		readonly Dictionary<Expander, Action> deferredChoices = [];
		HashSet<Choice> appliedRefinements = [];
		CancellationTokenSource? refining;
		Task refinementWork = Task.CompletedTask;
		bool allowAccountRefinement, allowFolderRefinement;

		void InitializeRefinements ()
		{
			var expanded = Preferences.User.ExpandedRefinements;

			Messages.FollowUpBox.AddHandler (KeyDownEvent, OnFollowUpKey, RoutingStrategies.Tunnel);
			Messages.FollowUpBox.TextChanged += (_, _) => Messages.FollowUpError.Text = null;
			Messages.ApplyFollowUp.Click += (_, _) => SubmitFollowUp ();

			refinementSections.Add (Field.Accounts, RefinementAccountSection);
			refinementSections.Add (Field.Status, RefinementStatusSection);
			refinementSections.Add (Field.Dates, RefinementDateSection);
			refinementSections.Add (Field.Domains, RefinementDomainSection);
			refinementSections.Add (Field.Senders, RefinementSenderSection);
			refinementSections.Add (Field.Contacts, RefinementContactSection);
			refinementSections.Add (Field.AddressedTo, RefinementAddressSection);
			refinementSections.Add (Field.Recipients, RefinementRecipientSection);
			refinementSections.Add (Field.Lists, RefinementListSection);
			refinementSections.Add (Field.Attachments, RefinementAttachmentSection);
			refinementSections.Add (Field.Size, RefinementSizeSection);
			refinementSections.Add (Field.Importance, RefinementImportanceSection);
			refinementSections.Add (Field.Security, RefinementSecuritySection);
			refinementSections.Add (Field.Folders, RefinementFolderSection);

			foreach (var (field, section) in refinementSections) {
				if (expanded != null)
					section.IsExpanded = expanded.Contains (field.ToString ());

				section.PropertyChanged += OnRefinementSectionChanged;
			}
		}

		void OnRefinementSectionChanged (object? sender, AvaloniaPropertyChangedEventArgs e)
		{
			if (e.Property != Expander.IsExpandedProperty)
				return;

			if (sender is Expander { IsExpanded: true } section && deferredChoices.Remove (section, out var populate))
				populate ();

			try {
				Preferences.User.ExpandedRefinements = refinementSections.Where (pair => pair.Value.IsExpanded)
					.Select (pair => pair.Key.ToString ()).ToArray ();
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = string.Format (Localization.Shell.CannotSaveSearchSections, ex.Message);
			}
		}

		StackPanel ChoicePanel (Expander section)
		{
			if (section == RefinementAttachmentSection)
				return RefinementAttachments;

			return section == RefinementDateSection ? RefinementDates : (StackPanel) section.Content!;
		}

		void BeginRefinements (bool enabled, bool sameQuery, SearchScope scope = SearchScope.CurrentFolder)
		{
			refining?.Cancel ();
			refining = null;
			appliedRefinements = [];
			Messages.FollowUpBox.IsVisible = enabled && search?.Query.Natural != null;

			if (!sameQuery) {
				Messages.FollowUpBox.Clear ();
				Messages.FollowUpError.Text = null;
			}

			// A refresh needs fresh membership positions, not a blank pane while it counts.
			if (enabled && sameQuery && Messages.RefinementBar.IsVisible) {
				NoRefinements.IsVisible = false;
				ShowRefinementChips ();
				return;
			}

			bool show = enabled && Preferences.User.AutoShowRefinements;

			refinements.Clear ();
			refinementLimits.Clear ();
			ShowRefinementDates (null);
			RefinementPane.IsVisible = show;
			FolderTree.IsVisible = !show;
			RefinementTabs.IsVisible = Messages.RefinementBar.IsVisible = enabled;
			Messages.RefinedCount.Text = Localization.Shell.SearchResults;
			PartialRefinementCounts.IsVisible = false;
			NoRefinements.IsVisible = false;
			allowAccountRefinement = scope == SearchScope.AllAccounts || location.Kind == Destination.UnifiedInbox;
			allowFolderRefinement = scope != SearchScope.CurrentFolder;

			foreach (var section in refinementSections.Values)
				HideRefinementSection (section);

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

				if (state.Query.Natural is { } natural && natural.AllFilters.Any ()) {
					ApplyNaturalEdit (natural, natural.TopicOnly, []);
					return;
				}

				RefreshRefinements (state);
			}
		}

		void OnFollowUpKey (object? sender, KeyEventArgs e)
		{
			if (e.Key == Key.Enter)
				SubmitFollowUp ();
			else if (e.Key == Key.Escape)
				Messages.FollowUpBox.Clear ();
			else
				return;

			e.Handled = true;
		}

		void SubmitFollowUp ()
		{
			var text = Messages.FollowUpBox.Text?.Trim ();

			Messages.FollowUpBox.Focus ();

			if (string.IsNullOrEmpty (text) || search?.Query.Natural is not { } natural)
				return;

			ApplyNaturalEdit (natural, natural.Text, natural.FollowUps.Select (filter => filter.Phrase).Append (text));
		}

		void ApplyNaturalEdit (NaturalSearch original, string text, IEnumerable<string> followUps)
		{
			if (search is not { } state || state.Query.Natural != original)
				return;

			CloseSearchSuggestions ();

			if (text.Length == 0) {
				OnClearSearch (this, new RoutedEventArgs ());
				return;
			}

			StartSortedList (text, submittedSyntax: state.Query.Syntax, byMeaning: true, followUps: followUps, similarTo: state.SimilarTo);

			if (search != state) {
				if (text != original.Text)
					SetSearchText (text, true);

				Messages.FollowUpBox.Clear ();
				Messages.FollowUpError.Text = null;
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

			if (choice.Field == Field.Categories) {
				SelectAttachmentCategory (null);
				return;
			}

			if (sender is CheckBox { IsChecked: true })
				refinements.Add (choice);
			else
				refinements.Remove (choice);

			RefreshRefinements (search);
		}

		void SelectAttachmentCategory (Choice? category)
		{
			if (search is not { } state)
				return;

			refinements.RemoveWhere (item => item.Field is Field.Attachments or Field.Categories);
			refinementLimits.Remove (Field.Attachments);

			if (category.HasValue)
				refinements.Add (category.Value);

			RefreshRefinements (state);
		}

		void OnAttachmentBack (object? sender, RoutedEventArgs e)
		{
			SelectAttachmentCategory (null);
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

			DateRangeError.Text = Localization.Shell.EnterAValidDateOrChooseOneFrom;
		}

		void OnApplyDateRange (object? sender, RoutedEventArgs e)
		{
			if (RefinementStart.SelectedDate is not DateTime start || RefinementEnd.SelectedDate is not DateTime end) {
				DateRangeError.Text = Localization.Shell.ChooseAStartAndEndDate;
				return;
			}

			if (end.Date < start.Date) {
				DateRangeError.Text = Localization.Shell.TheEndDateMustBeOnOrAfter;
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
			var natural = Messages.RefinementBar.IsVisible ? search?.Query.Natural : null;

			ClearRefinements.IsVisible = refinements.Count > 0 || natural?.AllFilters.Any () == true;
			RefinementDateBack.IsVisible = false;
			RefinementAttachmentBack.IsVisible = refinements.Any (choice => choice.Field == Field.Categories);
			Messages.RefinementChips.Children.Clear ();

			if (natural != null && search is { } state && (state.SimilarTo != null || natural.AllFilters.Any ())) {
				foreach (var filter in natural.AllFilters) {
					var expression = filter.Condition.Format (state.Query.Syntax, natural.Today);
					var chip = AddRefinementChip (filter.Phrase, $"Remove {filter.Phrase}: {expression}");

					chip.Click += (_, _) => {
						var (text, remaining) = natural.RemoveFilter (filter);

						ApplyNaturalEdit (natural, text, remaining);
					};
				}

				if (natural.Topic.Length > 0) {
					var topic = RefinementLabel (state.SimilarTo is { } example ? "Similar to: " + MessageListView.FormatListText (example.Entry.Subject) :
						"Topic: " + natural.Topic);

					topic.MaxWidth = 220;
					ToolTip.SetTip (topic, topic.Text);
					Messages.RefinementChips.Children.Add (topic);
				}
			}

			foreach (var choice in refinements) {
				if (choice.Field == Field.Dates) {
					var parent = choice.Range?.Parent;
					var name = parent?.Label ?? "All dates";

					RefinementDateBackLabel.Text = $"\u2039 {name}";
					RefinementDateBack.Tag = parent;
					AutomationProperties.SetName (RefinementDateBack, string.Format (Localization.Shell.BackTo, name));
					RefinementDateBack.IsVisible = true;
				}

				var label = choice.Field == Field.Senders ? SenderBadge.ForSender (choice.Label, null).Label : choice.Label;
				var chip = AddRefinementChip (label, $"Remove {choice.Field}: {RefinementDescription (choice)}");

				chip.Tag = choice;
				chip.Click += OnRefinementClick;
			}
		}

		Button AddRefinementChip (string text, string description)
		{
			var label = RefinementLabel (text);
			var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
			var chip = new Button {
				Content = content, Padding = new Thickness (9, 2), Margin = new Thickness (0, 3, 5, 0),
				CornerRadius = new CornerRadius (14), MinHeight = 0
			};

			label.MaxWidth = 152;
			content.Children.Add (label);
			content.Children.Add (new TextBlock { Text = "\u00d7" });
			ToolTip.SetTip (chip, description);
			AutomationProperties.SetName (chip, description);
			Messages.RefinementChips.Children.Add (chip);
			return chip;
		}

		sealed record ChoiceDisplay (Choice Choice, Guid? SenderAccount, TextBlock Number);

		Button CreateRefinementChoice (Choice choice, Guid? senderAccount, TextBlock number)
		{
			var content = new DockPanel { Tag = new ChoiceDisplay (choice, senderAccount, number) };
			var label = choice.Label;
			object? avatar = null;

			number.Opacity = .75;
			number.Margin = new Thickness (6, 0, 0, 0);
			DockPanel.SetDock (number, Dock.Right);
			content.Children.Add (number);

			if (choice.Field == Field.Senders)
				(label, avatar) = SenderBadge.ForSender (choice.Label, senderAccount);
			else if (choice.Field == Field.Domains && RemoteImageDownload.ParseHost (label) is { } host)
				avatar = new DomainBadge (label, host);

			if (avatar != null) {
				content.Children.Add (new ContentControl {
					Content = avatar, ContentTemplate = (IDataTemplate) App.Current.Resources["SenderAvatar"]!,
					Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center,
					Margin = new Thickness (0, 0, 6, 0), IsHitTestVisible = false
				});
			}

			if (choice.Field is Field.Dates or Field.Categories) {
				var button = new Button {
					Content = content, Theme = (ControlTheme?) App.Current.Resource ("EditorToolbarButton"),
					HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
					Padding = new Thickness (5, 3)
				};

				content.Children.Add (new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
				if (choice.Field == Field.Dates)
					button.Click += (_, _) => SelectRefinementDate (choice);
				else
					button.Click += (_, _) => SelectAttachmentCategory (choice);

				return button;
			}

			var check = new CheckBox { Tag = choice, Content = content };

			content.Children.Add (RefinementLabel (label));
			check.Click += OnRefinementClick;

			return check;
		}

		static void SetRefinementItem (StackPanel panel, int index, Control item)
		{
			if (index == panel.Children.Count)
				panel.Children.Add (item);
			else
				panel.Children[index] = item;
		}

		void ShowRefinementChoice (StackPanel panel, int index, Choice choice, int count, Guid? senderAccount = null)
		{
			var description = RefinementDescription (choice);
			var text = $"{count:N0}";
			Button button;

			// Keep the realized row and its avatar when only the count changed. A different
			// contributing account must get a new avatar with that account's photo permissions.
			if (index < panel.Children.Count && panel.Children[index] is Button { Content: DockPanel { Tag: ChoiceDisplay row } } existing &&
				row.Choice == choice && row.SenderAccount == senderAccount) {
				row.Number.Text = text;
				button = existing;
			} else {
				button = CreateRefinementChoice (choice, senderAccount, RefinementLabel (text));
				SetRefinementItem (panel, index, button);
			}

			ToolTip.SetTip (button, description);
			if (button is CheckBox check) {
				bool selected = refinements.Contains (choice);

				check.IsChecked = selected;
				check.IsEnabled = selected || count > 0;
			} else {
				description = $"{(choice.Field == Field.Dates ? "Received" : "Attachments")}: {description}";
			}

			AutomationProperties.SetName (button, $"{description}, {text}");
		}

		void ShowChoices (StackPanel panel, Field field, KeyValuePair<Choice, int>[] counts, Dictionary<string, Guid?>? senderAccounts = null)
		{
			int limit = Math.Max (refinementLimits.GetValueOrDefault (field, RefinementPage), refinements.Count (choice => choice.Field == field));
			var page = counts.Where (pair => pair.Value > 0 || refinements.Contains (pair.Key)).Take (limit + 1).ToArray ();
			var visible = page.Take (limit);
			int index = 0;

			if (field == Field.Folders) {
				// Group only the visible page so a selected folder never moves behind Show more.
				foreach (var group in visible.GroupBy (pair => (pair.Key.Account, pair.Key.Group))) {
					if (group.Key.Group is { } name) {
						if (index >= panel.Children.Count || panel.Children[index] is not TextBlock label || label.Text != name) {
							var heading = RefinementLabel (name);

							heading.FontWeight = FontWeight.SemiBold;
							heading.Margin = new Thickness (0, 6, 0, 2);
							ToolTip.SetTip (heading, name);
							SetRefinementItem (panel, index, heading);
						}

						index++;
					}

					foreach (var (choice, count) in group)
						ShowRefinementChoice (panel, index++, choice, count);
				}
			} else {
				foreach (var (choice, count) in visible)
					ShowRefinementChoice (panel, index++, choice, count, senderAccounts?.GetValueOrDefault (choice.Label));
			}

			if (index < panel.Children.Count)
				panel.Children.RemoveRange (index, panel.Children.Count - index);

			if (field == Field.Dates)
				ShowDateHistogram (counts);

			if (page.Length > limit) {
				var more = new Button { Content = Localization.Shell.ShowMore, Margin = new Thickness (0, 4) };

				more.Click += (_, _) => {
					refinementLimits[field] = limit + RefinementPage;
					ShowChoices (panel, field, counts, senderAccounts);
				};

				panel.Children.Add (more);
			}
		}

		void HideRefinementSection (Expander section)
		{
			section.IsVisible = false;
			deferredChoices.Remove (section);
			ChoicePanel (section).Children.Clear ();

			if (section == RefinementDateSection)
				ShowDateHistogram ([]);
		}

		void PopulateSection (Expander section, Field field, KeyValuePair<Choice, int>[] counts, Dictionary<string, Guid?>? senderAccounts = null)
		{
			var panel = ChoicePanel (section);

			section.IsVisible = true;
			if (section.IsExpanded) {
				ShowChoices (panel, field, counts, senderAccounts);
			} else {
				panel.Children.Clear ();
				deferredChoices[section] = () => ShowChoices (panel, field, counts, senderAccounts);
			}
		}

		void ShowSections (FolderSearch state, Result result, int shown)
		{
			var hidden = new List<Expander> ();

			foreach (var (field, section) in refinementSections) {
				var counts = result.Groups.GetValueOrDefault (field) ?? [];
				bool active = refinements.Any (choice => choice.Field == field);
				bool allowed = (field != Field.Accounts || allowAccountRefinement) && (field != Field.Folders || allowFolderRefinement);

				if (field == Field.Attachments) {
					var categories = result.Groups.GetValueOrDefault (Field.Categories) ?? [];
					var category = refinements.SingleOrDefault (choice => choice.Field == Field.Categories);

					if (category.Field == Field.Categories) {
						active = true;

						if (category.Label is "No attachments" or "Not cached")
							counts = [];
					} else if (!active && CanNarrow (categories, shown, refinements)) {
						PopulateSection (section, Field.Categories, categories);
						continue;
					}
				}

				if (active || allowed && CanNarrow (counts, shown, refinements))
					PopulateSection (section, field, counts, field == Field.Senders ? result.SenderAccounts : null);
				else
					hidden.Add (section);
			}

			// An early batch may have too few matches to offer any choices. Keep the
			// previous pane until a useful batch arrives or the search confirms that result.
			state.HasRefinementChoices = hidden.Count < refinementSections.Count;
			if (state.HasRefinementChoices) {
				foreach (var section in hidden)
					HideRefinementSection (section);
			}

			state.PartialDetails = result.Partial;
			NoRefinements.Text = shown == 0 ? Localization.Shell.NoMatches : Localization.Shell.NoFiltersCanNarrowTheseResults;
			UpdateRefinementFeedback (state);
		}

		void UpdateRefinementFeedback (FolderSearch state)
		{
			if (state != search || state.PartialDetails == null)
				return;

			bool incomplete = state.Combined ? state.MissingAccounts || state.CompletedFolders < state.ListedFolders :
				state.Folder is ReplicaFolderSource ? state.FullResult?.CoverageWarning != null :
				state.Folder is ImapFolderSource && (state.Server == null || state.Server.UnknownCount > 0);

			PartialRefinementCounts.IsVisible = incomplete || state.PartialDetails.Value;
			NoRefinements.IsVisible = searchRequest == null && !state.HasRefinementChoices;

			if (NoRefinements.IsVisible) {
				foreach (var section in refinementSections.Values)
					HideRefinementSection (section);
			}
		}

		People RefinementPeople (FolderSearch state, MailAccount? account, CancellationToken cancellationToken)
		{
			var key = account?.Id ?? Guid.Empty;

			if (state.RefinementPeople.TryGetValue (key, out var cached))
				return cached;

			var identities = state.RefinementIdentities ??= book.GetSendingIdentities (notificationAccounts);
			var local = state.RefinementLocalContacts ??= book.ReadContactAddresses (Guid.Empty, cancellationToken);
			var addresses = identities.Where (identity => account == null || identity.Account.Id == key)
				.SelectMany (identity => new[] { identity.Address, identity.Account.EmailAddress ?? identity.Account.Login })
				.ToHashSet (StringComparer.OrdinalIgnoreCase);
			var people = new People (addresses, local, account == null ? null : book.ReadContactAddresses (key, cancellationToken));

			if (account != null)
				addresses.Add (account.EmailAddress ?? account.Login);

			state.RefinementPeople.Add (key, people);

			return people;
		}

		Source RefinementSource (FolderSearch state, Location target, string path, CancellationToken cancellationToken)
		{
			var id = target.Account?.Id;
			var name = FolderTreeView.AccountName (target.Account);
			var prefix = name + FolderTreeView.DisplaySeparator;

			if (state.Combined && path.StartsWith (prefix, StringComparison.Ordinal))
				path = path[prefix.Length..];

			return new Source (new Choice (Field.Accounts, name, id), new Choice (Field.Folders, path, id, name),
				RefinementPeople (state, target.Account, cancellationToken));
		}

		Row[] ReadCombinedDetails (LocalStore store, FolderSearch state, SearchHit[] hits, CancellationToken cancellationToken)
		{
			// A progressive cache scan reuses existing hit objects. Only read newly arrived
			// memberships; a server replacement supplies new hits even when the count is unchanged.
			foreach (var group in hits.Where (hit => hit.Refinement == null).GroupBy (hit => hit.Folder)) {
				cancellationToken.ThrowIfCancellationRequested ();

				var target = group.Key;
				var batch = group.ToArray ();
				var source = RefinementSource (state, target, batch[0].Path, cancellationToken);
				Row[] rows;

				if (batch[0].Entry is ArchiveRow) {
					var uids = batch.Select (hit => ((ArchiveRow) hit.Entry).Uid).ToArray ();

					rows = ReadLocal (store, target.Kind == Destination.Outbox ? LocalMailbox.Outbox : target.LocalId, source, uids, cancellationToken);
				} else if (batch[0].Entry is InboxRow { ReplicaPosition: not null }) {
					rows = Array.ConvertAll (batch, hit => {
						var entry = (InboxRow) hit.Entry;
						var addresses = entry.Headers.Addresses;
						var row = new Row (source, entry.Headers.From, entry.FetchedTypes ?? AttachmentTypes (null), ReceivedDay (entry.Received),
							!entry.Unread, entry.Flagged, entry.Answered, entry.Size, entry.Importance, ListId (entry.ListIdHeader), entry.FetchedProtection);

						return WithParticipants (row, addresses.From, addresses.To, addresses.Cc, hit.ReplicaBcc);
					});
				} else {
					var entries = batch.Select (hit => (InboxRow) hit.Entry).ToArray ();

					rows = ImapInbox.ReadRefinement (target.Account!, target.Folder, source,
						entries.Select (entry => entry.Uid).ToArray (), entries.Select (entry => entry.Key).ToArray (), cancellationToken);
				}

				for (int i = 0; i < batch.Length; i++) {
					var row = rows[i];

					if (batch[i].Entry is InboxRow entry) {
						row = row with {
							Sender = row.Sender ?? (entry.Sender.Length > 0 ? entry.Sender : null),
							Types = entry.FetchedTypes ?? row.Types, Protection = entry.FetchedProtection ?? row.Protection,
							Received = ReceivedDay (entry.Received) ?? row.Received, Size = entry.Size ?? row.Size
						};
					}

					batch[i].Refinement = row;
				}
			}

			return Array.ConvertAll (hits, hit => hit.Refinement!);
		}

		Row[] ReadDetails (LocalStore store, FolderSearch state, string path, FolderResult? result, Row[]? prefix,
			SearchHit[]? hits, CancellationToken cancellationToken)
		{
			if (hits != null)
				return ReadCombinedDetails (store, state, hits, cancellationToken);

			if (result == null || result.Count == 0)
				return [];

			var target = state.Target;
			var source = RefinementSource (state, target, path, cancellationToken);

			if (result.LocalUids is { } local)
				return ReadLocal (store, target.Kind == Destination.Outbox ? LocalMailbox.Outbox : target.LocalId, source, local, cancellationToken);

			if (result.ReadDetails != null)
				return result.ReadDetails (source, prefix, cancellationToken);

			throw new InvalidOperationException ("This search does not have a stable membership list.");
		}

		void RefreshRefinementStatus (bool automatic)
		{
			if (search is not { Text.Length: > 0 } state || deliveryStop.IsCancellationRequested)
				return;

			state.Details = null;

			// As with the Unread folder filter, a reader timer must not remove the message
			// being read. Pick up the new state on the next explicit refinement instead.
			if (!automatic && (RefinementPane.IsVisible || refinements.Any (choice => choice.Field == Field.Status)))
				RefreshRefinements (state);
		}

		void RefreshCachedRefinements (FolderSearch state)
		{
			// While a pass runs, let the dispatcher accumulate more keys for the next one.
			if (state.Text.Length == 0 || state.Server != null || refining != null ||
				state.CachedKeys.Count <= (state.FullResult?.Count ?? 0))
				return;

			RefreshRefinements (state);
		}

		void RefreshRefinements (FolderSearch state, (InboxRow Selected, int Position)? neighbor = null)
		{
			if (state != search || deliveryStop.IsCancellationRequested || !Messages.RefinementBar.IsVisible || archive is not { } store)
				return;

			refining?.Cancel ();
			ShowRefinementChips ();

			var remote = !state.Combined && state.Server == null ? state.Folder as ImapFolderSource : null;

			if (remote != null && state.CachedKeys.Count > (state.FullResult?.Count ?? 0)) {
				if (!RefinementPane.IsVisible && refinements.Count == 0 && state.Cached == null) {
					Messages.RefinedCount.Text = Plural.Format (nameof (Localization.Counts.MatchesOther), state.CachedKeys.Count);
					return;
				}

				// Bound the first preview even if a fast index scan returned thousands of keys at once.
				var keys = state.FullResult == null && searchRequest != null && refinements.Count == 0 && state.CachedKeys.Count > PageSize ?
					state.CachedKeys.GetRange (0, PageSize).ToArray () : state.CachedKeys.ToArray ();

				state.FullResult = remote.CachedResult (keys, ImapAttachmentMatches.Create (state.Query.Plan));
			}

			if (state.AllHits == null && state.FullResult == null && (state.Busy || searchRequest != null))
				return;

			if (refinements.Count == 0) {
				bool pendingReplica = state.AwaitingRefinedSelection && state.FullResult?.Replica != null;

				if (state.AllHits != null && (state.Cached == null || appliedRefinements.Count > 0)) {
					BindCombined (state, state.AllHits);
				} else if (state.FullResult != null && (appliedRefinements.Count > 0 || pendingReplica || state.Semantics != null && state.Cached == null ||
					remote != null && state.Cached != null && !ReferenceEquals (state.Cached, state.FullResult))) {
					BindRefinedFolder (state, state.FullResult);
				}

				if (appliedRefinements.Count > 0 || pendingReplica) {
					CancelSearchContext ();
					jumping?.Cancel ();
					appliedRefinements.Clear ();
					UpdateRefinedStatus (state);
					UpdateFilingButtons ();
				} else if (state.AwaitingRefinedSelection) {
					EnableRefinedSelection (state);
				}

				int total = remote != null ? state.CachedKeys.Count : state.AllHits?.Length ?? state.FullResult?.Count ?? 0;

				Messages.RefinedCount.Text = Plural.Format (nameof (Localization.Counts.MatchesOther), total);

				if (!RefinementPane.IsVisible)
					return;
			}

			refinementWork = RefreshRefinementsAsync (state, store, refinementWork, neighbor);
		}

		async Task RefreshRefinementsAsync (FolderSearch state, LocalStore store, Task previous, (InboxRow Selected, int Position)? neighbor)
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
			bool provisional = !state.Combined && state.Server == null && state.Folder is ImapFolderSource;
			bool bind = !selected.SetEquals (appliedRefinements) || hits != null && state.Cached == null ||
				details == null && selected.Any (choice => choice.Field == Field.Status) ||
				selected.Count > 0 && provisional && details?.Length != total;

			try {
				// Do not let overlapping publications read the same cache or populate the same hit twice.
				await previous;

				token.ThrowIfCancellationRequested ();

				var result = await Task.Run (() => {
					using var timing = ActionTiming.Begin ("search.refine");

					if (details == null || details.Length != total)
						details = ReadDetails (store, state, path, original, details, hits, token);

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

				if (token.IsCancellationRequested || search != state || !ReferenceEquals (original, state.FullResult))
					return;

				if (hits != state.AllHits) {
					// Only an unfiltered, append-only publication can overtake this pass.
					if (count && !bind && RefinementPane.IsVisible)
						ShowSections (state, result.filtered, total);

					return;
				}

				state.Details = details;

				if (bind) {
					CancelSearchContext ();
					jumping?.Cancel ();

					if (result.visible != null) {
						BindCombined (state, result.visible);
					} else if (result.subset is { Replica: not null } narrowed && state.AwaitingRefinedSelection) {
						await ShowReplicaResultAsync (state, narrowed, state.ReplicaWarning, token, neighbor, refined: true);

						if (token.IsCancellationRequested || search != state || !ReferenceEquals (original, state.FullResult))
							return;
					} else if (result.subset != null) {
						BindRefinedFolder (state, result.subset);
					}

					appliedRefinements = selected;
					UpdateFilingButtons ();
					UpdateRefinedStatus (state);
				}

				int shown = result.filtered.Positions?.Count ?? total;

				if (selected.Count > 0)
					Messages.RefinedCount.Text = Plural.Format (nameof (Localization.Counts.ShownMatchesOther), total, shown);

				if (count && RefinementPane.IsVisible)
					ShowSections (state, result.filtered, shown);
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
			} catch (Exception ex) when (IsConnectionError (ex) || ex is System.Text.Json.JsonException) {
				if (!token.IsCancellationRequested && search == state && hits == state.AllHits) {
					if (state.AwaitingRefinedSelection && original?.Replica != null) {
						// A newer inventory may already be on its way. Do not drop the user's
						// filters or enable actions on the unfiltered replacement in the meantime.
						Status.Text = string.Format (Localization.Shell.CannotUpdateFilters, ex.Message);
						Messages.SetSearchFeedback (Status.Text);
						return;
					}

					if (state.Cached == null && (hits != null || state.Semantics != null && original != null)) {
						// A failed filter must not leave a superseded cache preview selectable.
						appliedRefinements.Clear ();

						if (hits != null)
							BindCombined (state, hits);
						else if (original != null)
							BindRefinedFolder (state, original);

						UpdateFilingButtons ();
					} else if (state.AwaitingRefinedSelection) {
						EnableRefinedSelection (state);
					}

					refinements.Clear ();
					refinements.UnionWith (appliedRefinements);
					ShowRefinementDates (refinements.SingleOrDefault (choice => choice.Field == Field.Dates).Range);
					ShowRefinementChips ();
					Messages.RefinedCount.Text = Plural.Format (nameof (Localization.Counts.MatchesOther), state.Count);
					Status.Text = string.Format (Localization.Shell.CannotUpdateFilters, ex.Message);
				}
			} finally {
				if (refining == request) {
					refining = null;

					if (!token.IsCancellationRequested && search == state) {
						if (hits != state.AllHits)
							RefreshRefinements (state);
						else if (!state.Combined)
							RefreshCachedRefinements (state);
					}
				}
			}
		}

		void EnableRefinedSelection (FolderSearch state)
		{
			state.AwaitingRefinedSelection = false;
			Messages.SetSelectableResult (state.Server);
			UpdateFilingButtons ();
		}

		void UpdateRefinedStatus (FolderSearch state)
		{
			if (state.Cached is { Replica: not null } result)
				UpdateReplicaStatus (state, result, state.ReplicaWarning);
			else
				Status.Text = FolderListStatus (state);
		}

		void BindRefinedFolder (FolderSearch state, FolderResult subset)
		{
			bool partial = state.Server == null && state.Folder is ImapFolderSource || subset.Replica != null && subset.CoverageWarning != null;

			if (Messages.SelectedItem != null)
				Messages.RememberFilterSelection ();

			if (state.Server != null)
				state.Server = subset;
			else
				state.Cached = subset;

			state.Offset = subset.Count;
			state.AheadOfPage.Clear ();
			state.AwaitingRefinedSelection = false;
			ShowVirtualResults (state, new Dictionary<int, object> ());
			Messages.SetSelectableResult (partial ? null : subset);
		}
	}
}
