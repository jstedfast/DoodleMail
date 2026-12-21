// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits a contact list or category.
	/// </summary>
	/// <remarks>
	/// The window stages membership changes in memory. The owner receives a replacement group on
	/// acceptance and is responsible for saving it.
	/// </remarks>
	internal partial class ContactGroupWindow : Window
	{
		static readonly (string Name, string Color)[] colors = [
			("Red", "#E74856"), ("Orange", "#FF8C00"), ("Brown", "#FFA64D"), ("Yellow", "#FFF100"), ("Green", "#47D041"),
			("Teal", "#30C6CC"), ("Olive", "#73AA24"), ("Blue", "#00BCF2"), ("Purple", "#8764B8"), ("Cranberry", "#F78FB3"),
			("Steel", "#A0AEB2"), ("Dark steel", "#004B60"), ("Gray", "#B1ADAB"), ("Dark gray", "#5D5A58"), ("Black", "#000000"),
			("Dark red", "#7A0A1B"), ("Dark orange", "#CA5010"), ("Dark brown", "#AB620D"), ("Dark yellow", "#C19C00"),
			("Dark green", "#004B1C"), ("Dark teal", "#004B50"), ("Dark olive", "#0B6A0B"), ("Dark blue", "#002050"),
			("Dark purple", "#32145A"), ("Dark cranberry", "#5C005C")
		];

		readonly ObservableCollection<ContactListRecipient> recipients = [];
		readonly IReadOnlyList<CachedContact> people;
		readonly MailHost? provider;
		readonly ContactGroup group;

		/// <summary>
		/// Initializes the editor with the group's members and the selected contacts.
		/// </summary>
		/// <remarks>
		/// Existing Outlook category names are read-only. Google categories are stored on this device rather
		/// than as Google labels.
		/// </remarks>
		/// <param name="group">The group or new group template to edit.</param>
		/// <param name="provider">The mailbox provider, or <see langword="null"/> for Local Contacts.</param>
		/// <param name="destination">The display label of the destination address book.</param>
		/// <param name="people">The saved contacts in this address book.</param>
		/// <param name="initial">The contacts selected before opening the editor.</param>
		/// <param name="creating">True to create a group; false to edit an existing one.</param>
		internal ContactGroupWindow (ContactGroup group, MailHost? provider, string destination, IReadOnlyList<CachedContact> people,
			IReadOnlyList<CachedContact> initial, bool creating)
		{
			this.group = group;
			this.people = people;
			this.provider = provider;

			InitializeComponent ();

			Heading.Text = Title = (creating ? "New " : "Edit ") + (group.IsCategory ? "category" : "contact list");
			Destination.Text = destination + (provider == MailHost.Gmail ? group.IsCategory ? " - On this device only" : " - Google Contacts label" :
				provider == MailHost.Microsoft365 && group.IsCategory ? " - Outlook mailbox category" : string.Empty);
			GroupName.Text = group.Name;
			GroupName.IsReadOnly = !creating && provider == MailHost.Microsoft365 && group.IsCategory;
			AddRecipient.IsVisible = MemberScroll.IsVisible = DescriptionRow.IsVisible = !group.IsCategory;
			Palette.IsVisible = CategoryMembers.IsVisible = group.IsCategory;
			Address.AddHandler (KeyDownEvent, OnRecipientKey, RoutingStrategies.Tunnel);
			Suggestions.AddHandler (Button.ClickEvent, OnSuggestion);
			Deactivated += (_, _) => RecipientPopup.IsOpen = false;
			Opened += (_, _) => GroupName.Focus ();

			if (group.IsCategory)
				InitializeCategory (initial);
			else
				InitializeList (initial, creating);

			UpdateCount ();
		}

		/// <summary>
		/// Populates the category palette and member rows.
		/// </summary>
		/// <remarks>
		/// Existing and initially selected cards are combined by ID, so shared or missing addresses do not
		/// affect membership.
		/// </remarks>
		/// <param name="initial">The contacts selected before opening the editor.</param>
		void InitializeCategory (IReadOnlyList<CachedContact> initial)
		{
			var ids = group.Members.Select (member => member.ContactId).Concat (initial.Select (contact => contact.Id)).ToHashSet ();

			NameLabel.Text = "Category name";
			AddressLabel.Text = "Add contacts";
			AutomationProperties.SetName (Suggestions, "Contact suggestions");
			Address.GotFocus += (_, _) => RefreshSuggestions ();
			Palette.Items.Add (ColorItem ("none", "No color"));

			foreach (var (id, name) in CategoryColors)
				Palette.Items.Add (ColorItem (id, name));

			Palette.SelectedIndex = ColorIndex (group.Color) + 1;

			foreach (var person in people.Where (contact => ids.Contains (contact.Id)).OrderBy (contact => contact.Name, StringComparer.CurrentCultureIgnoreCase))
				recipients.Add (ContactListRecipient.FromMember (new ContactGroupMember (person.Id), person));

			CategoryMembers.ItemsSource = recipients;
		}

		/// <summary>
		/// Populates the list description and recipient rows.
		/// </summary>
		/// <remarks>
		/// Existing routing information is retained. Initially selected cards without email are skipped with a
		/// notice.
		/// </remarks>
		/// <param name="initial">The contacts selected before opening the editor.</param>
		/// <param name="creating">True to create a group; false to edit an existing one.</param>
		void InitializeList (IReadOnlyList<CachedContact> initial, bool creating)
		{
			var byId = people.ToDictionary (contact => contact.Id);
			bool graphList = provider == MailHost.Microsoft365;

			SaveGroup.Content = creating ? "Create" : "Save";
			ListDescription.Text = group.Description;
			if (provider == MailHost.Gmail)
				Address.PlaceholderText = "Find a saved Google contact";

			foreach (var member in group.Members)
				recipients.Add (ContactListRecipient.FromMember (member, byId.GetValueOrDefault (member.ContactId)));

			foreach (var person in initial) {
				if (!person.HasEmailAddress) {
					Notice.Text = "Contacts without an email address were skipped.";
					continue;
				}

				recipients.Add (ContactListRecipient.FromMember (ContactListRecipient.MemberFor (person, graphList), person));
			}

			Recipients.ItemsSource = recipients;
		}

		/// <summary>
		/// Looks up a category preset in the color palette.
		/// </summary>
		/// <remarks>
		/// The palette index excludes the editor's separate no-color choice.
		/// </remarks>
		/// <param name="color">The category color identifier.</param>
		/// <returns>The zero-based index, or -1 for an unknown or absent preset.</returns>
		static int ColorIndex (string color)
		{
			return color.StartsWith ("preset", StringComparison.OrdinalIgnoreCase) && int.TryParse (color.AsSpan (6), out int index) &&
				index >= 0 && index < colors.Length ? index : -1;
		}

		/// <summary>
		/// Gets the Outlook color identifiers and names in palette order.
		/// </summary>
		/// <remarks>
		/// The no-color choice is separate so pickers can offer it independently of the named presets.
		/// </remarks>
		/// <value>Pairs of Outlook preset identifiers and their display names, starting with <c>preset0</c>.</value>
		internal static IEnumerable<(string Id, string Name)> CategoryColors {
			get {
				for (int i = 0; i < colors.Length; i++)
					yield return ("preset" + i, colors[i].Name);
			}
		}

		/// <summary>
		/// Gets the brush for a category color preset.
		/// </summary>
		/// <remarks>
		/// The caller chooses how to display an uncolored category.
		/// </remarks>
		/// <param name="color">The category color identifier.</param>
		/// <returns>The matching brush, or <see langword="null"/> for an unknown or absent preset.</returns>
		internal static IBrush? CategoryBrush (string color)
		{
			int index = ColorIndex (color);

			return index < 0 ? null : Brush.Parse (colors[index].Color);
		}

		/// <summary>
		/// Creates an Outlook preset swatch for the group editor's color picker.
		/// </summary>
		/// <remarks>
		/// Uncolored categories use a transparent fill with a visible outline.
		/// </remarks>
		/// <param name="color">The category color identifier.</param>
		/// <returns>The bordered color sample.</returns>
		static Border Swatch (string color)
		{
			return new Border {
				Width = 12, Height = 12, CornerRadius = new CornerRadius (3),
				Background = CategoryBrush (color) ?? Brushes.Transparent,
				BorderBrush = Brushes.Gray, BorderThickness = new Thickness (0.5)
			};
		}

		/// <summary>
		/// Creates a color choice with a swatch and a label.
		/// </summary>
		/// <remarks>
		/// The item retains the preset identifier separately from the displayed name.
		/// </remarks>
		/// <param name="color">The category color identifier.</param>
		/// <param name="label">The name shown next to the swatch.</param>
		/// <returns>The item to add to the color picker.</returns>
		static ComboBoxItem ColorItem (string color, string label)
		{
			var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

			panel.Children.Add (Swatch (color));
			panel.Children.Add (new TextBlock { Text = label });
			return new ComboBoxItem { Tag = color, Content = panel };
		}

		/// <summary>
		/// Updates the number of members shown in the editor.
		/// </summary>
		/// <remarks>
		/// The count includes pending additions and excludes pending removals.
		/// </remarks>
		void UpdateCount ()
		{
			int count = recipients.Count;

			CountLabel.Text = count == 1 ? "1 member" : $"{count} members";
		}

		/// <summary>
		/// Refreshes suggestions when the user edits the member search text.
		/// </summary>
		/// <remarks>
		/// A new query clears any validation notice from the previous entry.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnRecipientChanged (object? sender, TextChangedEventArgs e)
		{
			Notice.Text = string.Empty;
			RefreshSuggestions ();
		}

		/// <summary>
		/// Shows matching contacts for the focused member field.
		/// </summary>
		/// <remarks>
		/// A partial list address does not automatically select a different mailbox. Categories can suggest
		/// any unassigned saved card, even without email.
		/// </remarks>
		void RefreshSuggestions ()
		{
			var query = Address.Text?.Trim () ?? string.Empty;

			AddRecipient.IsEnabled = query.Length > 0;

			if (query.Length == 0 || !Address.IsFocused) {
				RecipientPopup.IsOpen = false;
				return;
			}

			var matches = group.IsCategory ? ContactListRecipient.SearchCategory (people, recipients, query) :
				ContactListRecipient.Search (people, recipients, provider == MailHost.Microsoft365, query);

			Suggestions.ItemsSource = matches;

			// Don't replace a typed address with a different mailbox that happens to contain the same text.
			Suggestions.SelectedIndex = matches.Length > 0 && (group.IsCategory || !query.Contains ('@') ||
				matches[0].Address.Equals (query, StringComparison.OrdinalIgnoreCase)) ? 0 : -1;
			RecipientPopup.IsOpen = matches.Length > 0;
		}

		/// <summary>
		/// Closes the suggestion popup when the member field loses focus.
		/// </summary>
		/// <remarks>
		/// Leaving the field does not commit a highlighted suggestion.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnRecipientLostFocus (object? sender, RoutedEventArgs e)
		{
			RecipientPopup.IsOpen = false;
		}

		/// <summary>
		/// Handles keyboard navigation and completion in the member field.
		/// </summary>
		/// <remarks>
		/// Enter and Tab accept a highlighted suggestion. Enter can also submit typed text, while Escape
		/// dismisses the popup without adding a member.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnRecipientKey (object? sender, KeyEventArgs e)
		{
			if (e.KeyModifiers != KeyModifiers.None)
				return;

			if (RecipientPopup.IsOpen && e.Key == Key.Escape) {
				RecipientPopup.IsOpen = false;
			} else if (RecipientPopup.IsOpen && e.Key is Key.Up or Key.Down) {
				int count = Suggestions.ItemCount;

				Suggestions.SelectedIndex = Suggestions.SelectedIndex < 0 && e.Key == Key.Up ? count - 1 :
					(Suggestions.SelectedIndex + (e.Key == Key.Down ? 1 : -1) + count) % count;
				Suggestions.ScrollIntoView (Suggestions.SelectedIndex);
			} else if (RecipientPopup.IsOpen && e.Key is Key.Enter or Key.Tab && Suggestions.SelectedItem is ContactListRecipient match) {
				AddAddress (match);
			} else if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace (Address.Text)) {
				AddAddress ();
			} else {
				return;
			}

			e.Handled = true;
		}

		/// <summary>
		/// Adds the contact chosen in the suggestion popup.
		/// </summary>
		/// <remarks>
		/// The clicked row supplies the membership even when another suggestion has keyboard focus.
		/// </remarks>
		/// <param name="sender">The suggestion list.</param>
		/// <param name="e">The click routed from the chosen row.</param>
		void OnSuggestion (object? sender, RoutedEventArgs e)
		{
			if (e.Source is Button { Content: ContactListRecipient recipient })
				AddAddress (recipient);
		}

		/// <summary>
		/// Submits the current list entry from the Add button.
		/// </summary>
		/// <remarks>
		/// Only an open popup can supply a selected suggestion. Otherwise the editor parses the typed mailbox.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnAddAddress (object? sender, RoutedEventArgs e)
		{
			AddAddress (RecipientPopup.IsOpen ? Suggestions.SelectedItem as ContactListRecipient : null);
		}

		/// <summary>
		/// Validates and appends a member to the pending group.
		/// </summary>
		/// <remarks>
		/// Categories require a suggested card and reject duplicate IDs. Lists also reject duplicate
		/// mailboxes. Invalid input stays in the field for correction.
		/// </remarks>
		/// <param name="recipient">The chosen suggestion, or <see langword="null"/> to submit the field text.</param>
		/// <returns>True if a member was added; otherwise, false.</returns>
		bool AddAddress (ContactListRecipient? recipient = null)
		{
			var text = Address.Text?.Trim () ?? string.Empty;

			RecipientPopup.IsOpen = false;

			if (recipient == null && !group.IsCategory)
				recipient = ContactListRecipient.Parse (people, provider, text);

			if (recipient == null) {
				Notice.Text = group.IsCategory ? "Choose a saved contact from the suggestions." :
					provider == MailHost.Gmail ? "Choose a saved Google contact. Labels can't contain standalone addresses." :
					"Choose a contact or enter a single email address.";
				Address.Focus ();
				return false;
			}

			if (recipients.Any (existing => (recipient.Member.ContactId.Length > 0 && existing.Member.ContactId == recipient.Member.ContactId) ||
				(!group.IsCategory && recipient.Address.Length > 0 && existing.Address.Equals (recipient.Address, StringComparison.OrdinalIgnoreCase)))) {
				Notice.Text = group.IsCategory ? "This contact is already in the category." : "This recipient is already on the list.";
				Address.Focus ();
				return false;
			}

			recipients.Add (recipient);
			Address.Text = Notice.Text = string.Empty;
			Address.Focus ();
			UpdateCount ();

			if (group.IsCategory)
				CategoryMembers.ScrollIntoView (recipient);
			else
				Dispatcher.UIThread.Post (MemberScroll.ScrollToEnd, DispatcherPriority.Loaded);

			return true;
		}

		/// <summary>
		/// Removes the chosen member from the editor.
		/// </summary>
		/// <remarks>
		/// The change affects only the pending group, not the contact card.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnRemoveRecipient (object? sender, RoutedEventArgs e)
		{
			if (sender is Button { DataContext: ContactListRecipient recipient }) {
				recipients.Remove (recipient);
				Notice.Text = string.Empty;
				UpdateCount ();
			}
		}

		/// <summary>
		/// Validates the group and returns the proposed replacement to the owner.
		/// </summary>
		/// <remarks>
		/// Pending text must be resolved before the window closes. The result retains the original group's
		/// identity and version.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnSave (object? sender, RoutedEventArgs e)
		{
			var name = GroupName.Text?.Trim () ?? string.Empty;

			if (name.Length == 0 || name.Any (char.IsControl)) {
				Notice.Text = "Enter a name without control characters.";
				GroupName.Focus ();
				return;
			}

			if (!string.IsNullOrWhiteSpace (Address.Text) && !AddAddress ())
				return;

			Close (group with {
				Name = name, Color = (Palette.SelectedItem as ComboBoxItem)?.Tag as string ?? group.Color,
				Description = group.IsCategory ? group.Description : ListDescription.Text?.Trim () ?? string.Empty,
				Members = recipients.Select (recipient => recipient.Member).ToArray ()
			});
		}

		/// <summary>
		/// Closes the editor without returning a replacement group.
		/// </summary>
		/// <remarks>
		/// The original membership and group settings remain unchanged.
		/// </remarks>
		/// <param name="sender">The control that raised the event.</param>
		/// <param name="e">The event arguments.</param>
		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close ();
		}
	}
}
