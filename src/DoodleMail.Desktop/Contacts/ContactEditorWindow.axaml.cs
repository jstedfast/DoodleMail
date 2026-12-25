// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Creates, edits or deletes a contact on this device or with the selected provider.
	/// </summary>
	/// <remarks>
	/// The contact write and subsequent list and category updates are separate operations.
	/// When converting a standalone list recipient, check <see cref="LinkedToList"/> as well as
	/// <see cref="SavedContactId"/> before treating the original list entry as replaced.
	/// </remarks>
	internal partial class ContactEditorWindow : Window
	{
		readonly List<(ContactGroup Group, bool Assigned, ToggleButton Button)> memberships = [];
		readonly List<FieldTypePicker> emailTypes = new List<FieldTypePicker> ();
		readonly List<TextBox> slots = new List<TextBox> ();
		readonly CachedContact? contact;
		readonly MailAccount? account;
		readonly AccountBook book;
		readonly bool deleting;

		ContactChange baseline = new ContactChange (string.Empty, []) { IsDeleted = false };
		CancellationTokenSource? connecting;
		ContactEditSnapshot? original;
		bool saving;

		bool SupportsCustomFields {
			get { return account == null || account.Provider == MailHost.Gmail; }
		}

		bool PreservesProviderSlots {
			get { return original?.Provider == MailHost.Gmail; }
		}

		/// <summary>
		/// Initializes the editor for a new or existing contact.
		/// </summary>
		/// <remarks>
		/// The editor loads the current card and memberships when opened. Closing can cancel a pending read,
		/// but not a submitted write.
		/// </remarks>
		/// <param name="book">The account book containing the address books.</param>
		/// <param name="account">The owning mailbox, or <see langword="null"/> for Local Contacts.</param>
		/// <param name="contact">The selected card, or <see langword="null"/> to create a new contact.</param>
		/// <param name="delete">True to confirm deletion instead of editing the card.</param>
		/// <exception cref="ArgumentNullException">
		/// Deletion was requested without a contact.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The account ID is empty or the selected card belongs to another address book.
		/// </exception>
		internal ContactEditorWindow (AccountBook book, MailAccount? account, CachedContact? contact, bool delete = false)
		{
			if (delete && contact == null)
				throw new ArgumentNullException (nameof (contact));

			if (account?.Id == Guid.Empty || contact != null && contact.AccountId != (account?.Id ?? Guid.Empty))
				throw new ArgumentException ("The contact does not belong to this address book.", nameof (contact));

			InitializeComponent ();

			this.account = account;
			this.book = book;
			this.contact = contact;
			deleting = delete;

			Picture.IsVisible = contact != null;

			if (Picture.IsVisible)
				Picture.Content = contact;

			Birthday.Changed += UpdateSave;
			Anniversary.Changed += UpdateSave;

			if (contact == null) {
				Title = Heading.Text = "New contact";
				Save.Content = "Create";
			} else if (delete) {
				Width = 540;
				Height = 360;
				MinWidth = 400;
				MinHeight = 320;
				Title = "Delete contact";
				Heading.Text = "Delete " + contact.Name;
				Save.Content = "Delete contact";
			} else {
				Heading.Text = "Edit contact";
			}

			OwnerLabel.Text = account == null ? "Local contacts · On this device" : "Account: " + account.Login;
			Opened += OnOpened;
			Closed += (_, _) => (StagedPicture.Source as Bitmap)?.Dispose ();

			Closing += (_, args) => {
				if (saving)
					args.Cancel = true;
				else
					connecting?.Cancel ();
			};
		}

		/// <summary>
		/// Gets the identity of a successfully saved contact so People can select its row.
		/// </summary>
		/// <value>The contact ID in its address book, or <see langword="null"/> before saving or after deletion.</value>
		internal string? SavedContactId { get; private set; }

		/// <summary>
		/// Supplies editable initial name and email fields when creating a contact from a message.
		/// </summary>
		/// <value>The selected message mailbox, or <see langword="null"/> when no mailbox was supplied.</value>
		internal MailboxAddress? InitialRecipient { get; init; }

		/// <summary>
		/// Supplies an email address to review on an existing card without changing its saved name.
		/// </summary>
		/// <value>The message address to append after loading the card, or <see langword="null"/> for an ordinary edit.</value>
		internal string? AddressToAdd { get; init; }

		/// <summary>
		/// Gets the list and standalone mailbox to replace when creating a contact from a list.
		/// </summary>
		/// <remarks>
		/// The original entry identifies the recipient to replace even if the user changes the new card's
		/// address before saving.
		/// </remarks>
		/// <value>The original list and member, or <see langword="null"/> when no replacement was requested.</value>
		internal (ContactGroup List, ContactGroupMember Member)? InitialListMember { get; init; }

		/// <summary>
		/// Gets whether the original list confirmed membership of the newly saved contact.
		/// </summary>
		/// <remarks>
		/// A contact can be saved successfully even when the subsequent list update fails.
		/// </remarks>
		/// <value><see langword="true"/> only if the saved list contains the new card and no longer contains the original entry.</value>
		internal bool LinkedToList { get; private set; }

		async Task<byte[]?> ReadPictureAsync (CancellationToken cancellationToken)
		{
			if (baseline.Photo != null || contact == null)
				return baseline.Photo;

			if (account == null)
				return await Task.Run (() => book.ReadLocalContactPhoto (contact.Id), cancellationToken);

			var token = await AddressSuggestions.GetContactTokenAsync (account, cancellationToken);

			return await AddressSuggestions.ReadContactPhotoAsync (account, token, contact, cancellationToken);
		}

		async void OnChangePicture (object? sender, RoutedEventArgs e)
		{
			var dialog = new ContactPictureWindow (contact, ReadPictureAsync);

			if (await dialog.ShowDialog<byte[]?> (this) is not { } photo)
				return;

			using var stream = new MemoryStream (photo, false);
			var previous = StagedPicture.Source as Bitmap;

			baseline = baseline with { Photo = photo };
			StagedPicture.Source = new Bitmap (stream);
			previous?.Dispose ();
			Picture.IsVisible = false;
			UpdateSave ();
		}

		async void OnOpened (object? sender, EventArgs e)
		{
			using var request = new CancellationTokenSource ();

			connecting = request;
			Status.Text = "Loading the latest contact...";

			try {
				if (account != null && contact != null) {
					var access = await AddressSuggestions.GetContactTokenAsync (account, request.Token);

					original = await AddressSuggestions.OpenContactAsync (account, access, contact, request.Token);
					baseline = original.Details ?? baseline;
				} else if (contact != null) {
					baseline = AddressSuggestions.EditableDetails (contact);
				}

				var groups = deleting ? [] : await Task.Run (() => book.ListContactGroups (account?.Id ?? Guid.Empty), request.Token);

				request.Token.ThrowIfCancellationRequested ();
				ShowMembershipChoices (groups);
				ShowFields ();
			} catch (OperationCanceledException) when (request.IsCancellationRequested) {
				// Closing the editor cancels the read, never a submitted write.
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				Status.Text = "Cannot load this contact: " + ex.Message +
					(account == null ? string.Empty : " If contact permissions are missing, reconnect this account in Mail.");
			} finally {
				connecting = null;
			}
		}

		/// <summary>
		/// Displays the contact's current list and category assignments.
		/// </summary>
		/// <remarks>
		/// A standalone recipient being converted to a card stays selected in its original list. Neither that
		/// choice nor read-only memberships can be toggled.
		/// </remarks>
		/// <param name="groups">The latest group snapshot for the selected address book.</param>
		/// <exception cref="InvalidOperationException">
		/// The list containing the standalone recipient has changed.
		/// </exception>
		void ShowMembershipChoices (IReadOnlyList<ContactGroup> groups)
		{
			if (InitialListMember is { } initial && !initial.List.Matches (groups.FirstOrDefault (group => group.Key == initial.List.Key)))
				throw new InvalidOperationException ("This list changed. Refresh contacts before trying again.");

			foreach (var group in groups) {
				bool linking = InitialListMember?.List.Key == group.Key;
				bool assigned = contact != null && group.Members.Any (member => member.ContactId == contact.Id);
				var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
				var button = new ToggleButton {
					Content = label, IsChecked = assigned || linking, IsEnabled = !group.IsReadOnly && !linking,
					CornerRadius = new CornerRadius (16), Margin = new Thickness (0, 0, 6, 6)
				};

				if (group.IsCategory) {
					label.Children.Add (new Avalonia.Controls.Shapes.Ellipse {
						Width = 10, Height = 10, Fill = ContactGroupWindow.CategoryBrush (group.Color) ?? Brushes.Gray
					});
				}

				label.Children.Add (new TextBlock { Text = group.Name, MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis });
				AutomationProperties.SetName (button, group.Name);
				ToolTip.SetTip (button, group.Name);
				button.IsCheckedChanged += (_, _) => UpdateSave ();

				var choices = group.IsCategory ? CategoryChoices : ListChoices;

				choices.Children.Add (button);
				memberships.Add ((group, assigned, button));
			}

			ReadOnlyHint.IsVisible = groups.Any (group => group.IsReadOnly);
			CategoryChoices.IsVisible = CategoryChoices.Children.Count > 0;
			ListChoices.IsVisible = ListChoices.Children.Count > 0;
			MembershipTab.IsVisible = groups.Count > 0;
		}

		void ShowFields ()
		{
			var addresses = original?.Addresses ?? contact?.Addresses ?? [];

			if (deleting && contact != null) {
				var name = original == null ? contact.Name : (original.GivenName + " " + original.FamilyName).Trim ();

				DeleteSummary.Text = string.Join (Environment.NewLine, new[] { name }.Concat (addresses).Where (line => line.Length > 0));
				DeleteSummary.IsVisible = true;
				Status.Text = account == null ? "Delete this contact from this device?" : "Delete this contact from " + account.Login + " and all devices that sync it?";
				Save.IsEnabled = true;
				CancelEdit.Focus ();
				return;
			}

			Given.Text = original?.GivenName ?? InitialListMember?.Member.Name ?? InitialRecipient?.Name ?? baseline.GivenName;
			Family.Text = original?.FamilyName ?? baseline.FamilyName;
			Company.Text = baseline.Company;
			JobTitle.Text = baseline.JobTitle;
			Department.Text = baseline.Department;
			WorkLocation.Text = baseline.WorkLocation;
			CompanyNamePronunciation.Text = baseline.CompanyNamePronunciation;
			Birthday.LoadDate ("Birthday", baseline.Birthday, SupportsCustomFields);
			Anniversary.LoadDate ("Anniversary", baseline.Anniversary, SupportsCustomFields);
			Anniversary.IsVisible = SupportsCustomFields;
			AnniversaryUnavailable.IsVisible = !SupportsCustomFields;
			SignificantOther.Text = baseline.SignificantOther;
			Notes.Text = baseline.Notes;

			foreach (var phone in baseline.Phones)
				AddDetailRow (Phones, phone);

			foreach (var address in baseline.PostalAddresses)
				AddPostalAddress (address);

			if (baseline.PostalAddresses.Count == 0)
				AddPostalAddress (new ContactField ("Home", string.Empty));

			AddWebsite.IsVisible = Websites.IsVisible = SupportsCustomFields;
			BusinessWebsite.IsVisible = !SupportsCustomFields;

			if (SupportsCustomFields) {
				foreach (var website in baseline.Websites)
					AddDetailRow (Websites, website);

				if (baseline.Websites.Count == 0)
					AddDetailRow (Websites, new ContactField ("Work", string.Empty));
			} else {
				WebsiteHeading.Text = "Business website";
				BusinessWebsite.Text = baseline.Websites.SingleOrDefault ()?.Value;
			}

			int savedCount = addresses.Count;

			if (AddressToAdd != null)
				addresses = RecipientContact.WithAddress (addresses, AddressToAdd);

			if (addresses.Count == 0) {
				AddEmail (InitialListMember?.Member.Address ?? InitialRecipient?.Address ?? string.Empty);
			} else {
				foreach (string address in addresses)
					AddEmail (address);
			}

			Fields.IsVisible = true;
			Status.Text = AddressToAdd != null && addresses.Count == savedCount ? "This contact already has this email address." : string.Empty;
			UpdateSave ();

			if (addresses.Count > savedCount)
				slots[^1].Focus ();
			else
				Given.Focus ();
		}

		void OnChanged (object? sender, TextChangedEventArgs e)
		{
			UpdateSave ();
		}

		string[] ReadAddresses ()
		{
			return slots.Select ((field, index) => original != null && index < original.Addresses.Count && field.Text == original.Addresses[index]
				? original.Addresses[index] : field.Text?.Trim () ?? string.Empty).ToArray ();
		}

		void UpdateSave ()
		{
			if (!Fields.IsVisible || saving)
				return;

			Save.IsEnabled = HasContactChanges () || (contact != null && memberships.Any (choice => choice.Button.IsChecked != choice.Assigned));
		}

		/// <summary>
		/// Checks whether the contact itself needs to be saved.
		/// </summary>
		/// <remarks>
		/// Membership changes are tracked separately so editing just a list or category does not require
		/// rewriting the card.
		/// </remarks>
		/// <returns>True if the contact requires a write; otherwise, false.</returns>
		bool HasContactChanges ()
		{
			var details = ReadDetails ();
			bool detailsChanged = (contact != null && details.Photo != null) || details.Company != baseline.Company || details.JobTitle != baseline.JobTitle ||
				details.Department != baseline.Department || details.WorkLocation != baseline.WorkLocation ||
				details.CompanyNamePronunciation != baseline.CompanyNamePronunciation || Birthday.Value != baseline.Birthday || Anniversary.Value != baseline.Anniversary ||
				details.SignificantOther != baseline.SignificantOther || details.Notes != baseline.Notes ||
				!details.Phones.SequenceEqual (baseline.Phones) || !details.PostalAddresses.SequenceEqual (baseline.PostalAddresses) ||
				!details.Websites.SequenceEqual (baseline.Websites);

			if (account == null) {
				return detailsChanged || (contact == null
					? !string.IsNullOrWhiteSpace (Given.Text) || !string.IsNullOrWhiteSpace (Family.Text)
					: (Given.Text ?? string.Empty) != baseline.GivenName || (Family.Text ?? string.Empty) != baseline.FamilyName) ||
					!details.EmailFields.SequenceEqual (baseline.EmailFields);
			}

			detailsChanged |= details.EmailFields.Take (baseline.EmailFields.Count)
				.Where ((email, index) => email.Value.Length > 0 && email.Label != baseline.EmailFields[index].Label).Any ();

			var values = ReadAddresses ();

			if (original == null)
				return !string.IsNullOrWhiteSpace (Given.Text) || !string.IsNullOrWhiteSpace (Family.Text) || values.Any (value => value.Length > 0) || detailsChanged;

			return deleting || detailsChanged || (Given.Text ?? string.Empty) != original.GivenName || (Family.Text ?? string.Empty) != original.FamilyName ||
				!values.Take (original.Addresses.Count).SequenceEqual (original.Addresses) || values.Skip (original.Addresses.Count).Any (value => value.Length > 0);
		}

		TextBox AddEmail (string address)
		{
			var row = new DockPanel ();
			var field = new TextBox { Text = address };
			var remove = RemoveButton ("email");
			int index = slots.Count;

			AutomationProperties.SetName (field, "Email address");

			if (SupportsCustomFields) {
				var label = index < baseline.EmailFields.Count ? baseline.EmailFields[index].Label : "Work";
				var type = label;

				if (original != null && index < original.Addresses.Count &&
					original.Document.GetProperty ("emailAddresses")[index].TryGetProperty ("type", out var raw))
					type = raw.GetString () ?? string.Empty;

				var picker = new FieldTypePicker (emailLabels, label, type.Length == 0 ? "Other" : type, true, UpdateSave) {
					Width = 145, Margin = new Thickness (0, 0, 6, 0)
				};

				AutomationProperties.SetName (picker, "Email type");
				emailTypes.Add (picker);
				row.Children.Add (picker);
			}

			slots.Add (field);
			DockPanel.SetDock (remove, Dock.Right);

			remove.Click += (_, _) => {
				field.Text = string.Empty;
				Emails.Children.Remove (row);
				UpdateSave ();
			};

			field.TextChanged += OnChanged;
			row.Children.Add (remove);
			row.Children.Add (field);
			Emails.Children.Add (row);

			return field;
		}

		static Button RemoveButton (string kind)
		{
			var button = new Button { Content = new PathIcon { Data = (Geometry) App.Current.Resource ("Delete")!, Width = 16, Height = 16 },
				VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness (4, 0, 0, 0), Background = Brushes.Transparent };

			AutomationProperties.SetName (button, "Remove " + kind);
			ToolTip.SetTip (button, "Remove " + kind);
			return button;
		}

		void OnAddPhone (object? sender, RoutedEventArgs e)
		{
			AddDetailRow (Phones, new ContactField ("Work", string.Empty)).Focus ();
		}

		void OnAddWebsite (object? sender, RoutedEventArgs e)
		{
			AddDetailRow (Websites, new ContactField ("Work", string.Empty)).Focus ();
		}

		void OnAddAddress (object? sender, RoutedEventArgs e)
		{
			var used = PostalAddresses.Children.OfType<ContactAddressField> ().Where (row => row.IsVisible);
			var label = new[] { "Home", "Work", "Other" }.FirstOrDefault (type => !used.Any (row => row.Label == type)) ?? "Other";

			AddPostalAddress (new ContactField (label, string.Empty)).Street.Focus ();
		}

		ContactAddressField AddPostalAddress (ContactField field)
		{
			var row = new ContactAddressField (field, SupportsCustomFields);

			PostalAddresses.Children.Add (row);
			row.Changed += UpdateSave;

			row.Remove.Click += (_, _) => {
				if (PreservesProviderSlots && PostalAddresses.Children.IndexOf (row) < baseline.PostalAddresses.Count)
					row.IsVisible = false;
				else
					PostalAddresses.Children.Remove (row);

				AddAddress.IsEnabled = SupportsCustomFields || PostalAddresses.Children.Count < 3;
				UpdateSave ();
			};

			AddAddress.IsEnabled = SupportsCustomFields || PostalAddresses.Children.Count < 3;

			return row;
		}

		ContactField[] ReadPostalAddresses ()
		{
			int originalSlots = PreservesProviderSlots ? baseline.PostalAddresses.Count : 0;

			return PostalAddresses.Children.OfType<ContactAddressField> ().Select (row => row.ReadAddress ())
				.Where ((field, i) => i < originalSlots || !string.IsNullOrWhiteSpace (field.Value)).ToArray ();
		}

		static readonly (string Caption, string Type)[] emailLabels = [
			("Work email", "Work"), ("Personal email", "Home"), ("Other email", "Other")
		];

		static readonly (string Caption, string Type)[] graphPhoneTypes = [
			("Mobile", "Mobile"), ("Home phone", "Home"), ("Work phone", "Work")
		];

		static readonly (string Caption, string Type)[] googlePhoneTypes = [
			.. graphPhoneTypes, ("Work mobile", "workMobile"), ("Home fax", "homeFax"), ("Work fax", "workFax"),
			("Other fax", "otherFax"), ("Pager", "pager"), ("Work pager", "workPager"), ("Main", "main"),
			("Google Voice", "googleVoice"), ("Other", "other")
		];

		static readonly (string Caption, string Type)[] websiteTypes = [
			("Home", "home"), ("Work", "work"), ("Blog", "blog"), ("Profile", "profile"),
			("Home page", "homePage"), ("FTP", "ftp"), ("Reservations", "reservations"),
			("App install page", "appInstallPage"), ("Other", "other")
		];

		/// <summary>
		/// Maps the field type captions in the editor to the labels stored by the provider.
		/// </summary>
		/// <remarks>
		/// An editable picker also accepts custom labels that do not appear in the provider's list.
		/// </remarks>
		sealed class FieldTypePicker : ComboBox
		{
			readonly (string Caption, string Type)[] types;
			readonly string initialCaption, initialLabel;

			/// <summary>
			/// Uses the active theme's standard combo box template.
			/// </summary>
			/// <value>The <see cref="ComboBox"/> type used to look up styles for this picker.</value>
			protected override Type StyleKeyOverride {
				get { return typeof (ComboBox); }
			}

			/// <summary>
			/// Presents supported provider types, allowing free text only for providers that store custom labels.
			/// </summary>
			/// <remarks>
			/// The picker displays a known type's caption but preserves the original label until the user
			/// changes the choice. Initialization does not invoke the change callback.
			/// </remarks>
			/// <param name="types">The display captions and corresponding provider type identifiers.</param>
			/// <param name="label">The original field label.</param>
			/// <param name="type">The provider type used to select the initial caption.</param>
			/// <param name="editable">Whether the user can enter a custom label.</param>
			/// <param name="changed">The callback invoked when the text or selected item changes.</param>
			internal FieldTypePicker ((string Caption, string Type)[] types, string label, string type, bool editable, Action changed)
			{
				this.types = types;
				initialLabel = label;
				initialCaption = types.FirstOrDefault (item => item.Type.Equals (type, StringComparison.OrdinalIgnoreCase)).Caption ?? label;
				HorizontalAlignment = HorizontalAlignment.Stretch;
				VerticalAlignment = VerticalAlignment.Top;
				IsEditable = editable;
				ItemsSource = types.Select (item => item.Caption).ToArray ();

				if (editable) {
					Text = initialCaption;
					ToolTip.SetTip (this, "Choose a type or enter a custom label.");
				} else {
					SelectedItem = initialCaption;
				}

				PropertyChanged += (_, args) => {
					if (args.Property == (editable ? TextProperty : SelectedItemProperty))
						changed ();
				};
			}

			/// <summary>
			/// Gets the provider label, retaining its original spelling when the displayed choice is unchanged.
			/// </summary>
			/// <value>The original label, the selected provider type identifier, or the custom text entered by the user.</value>
			internal string Label {
				get {
					string caption = (IsEditable ? Text : SelectedItem as string) ?? string.Empty;

					return caption == initialCaption ? initialLabel : types.FirstOrDefault (item => item.Caption == caption).Type ?? caption;
				}
			}
		}

		TextBox AddDetailRow (StackPanel group, ContactField field)
		{
			bool graph = !SupportsCustomFields;
			string kind = group == Phones ? "phone" : "website";
			var row = new Grid { ColumnDefinitions = new ColumnDefinitions ("145,*,Auto"), ColumnSpacing = 6 };
			var value = new TextBox { Text = field.Value, MinHeight = 32 };
			var remove = RemoveButton (kind);
			var types = group == Phones ? (graph ? graphPhoneTypes : googlePhoneTypes) : websiteTypes;
			var label = new FieldTypePicker (types, field.Label, field.Label, !graph, UpdateSave);

			AutomationProperties.SetName (label, kind + " type");
			AutomationProperties.SetName (value, kind);
			Grid.SetColumn (value, 1);
			Grid.SetColumn (remove, 2);
			row.Children.Add (label);
			row.Children.Add (value);
			row.Children.Add (remove);
			group.Children.Add (row);
			value.TextChanged += OnChanged;
			remove.Click += (_, _) => {
				if (PreservesProviderSlots && group.Children.IndexOf (row) < OriginalRowCount (group)) {
					// Google uses the original slot to preserve metadata on the other entries.
					value.Text = string.Empty;
					row.IsVisible = false;
				} else {
					group.Children.Remove (row);
				}

				UpdateSave ();
			};

			return value;
		}

		int OriginalRowCount (StackPanel group)
		{
			return group == Phones ? baseline.Phones.Count : baseline.Websites.Count;
		}

		ContactField[] ReadRows (StackPanel group)
		{
			var fields = new List<ContactField> ();
			int originalSlots = PreservesProviderSlots ? OriginalRowCount (group) : 0;

			foreach (var row in group.Children.OfType<Grid> ()) {
				string value = ((TextBox) row.Children[1]).Text ?? string.Empty;

				if (fields.Count < originalSlots || !string.IsNullOrWhiteSpace (value)) {
					var picker = (FieldTypePicker) row.Children[0];

					fields.Add (new ContactField (picker.Label, string.IsNullOrWhiteSpace (value) ? string.Empty : value));
				}
			}

			return fields.ToArray ();
		}

		ContactChange ReadDetails ()
		{
			return baseline with {
				EmailFields = emailTypes.Select ((picker, index) => new ContactField (picker.Label,
					slots[index].Text?.Trim () ?? string.Empty)).Where (email => account != null || email.Value.Length > 0).ToArray (),
				Company = Company.Text ?? string.Empty,
				JobTitle = JobTitle.Text ?? string.Empty,
				Department = Department.Text ?? string.Empty,
				WorkLocation = WorkLocation.Text ?? string.Empty,
				CompanyNamePronunciation = CompanyNamePronunciation.Text ?? string.Empty,
				Notes = Notes.Text ?? string.Empty,
				Birthday = Birthday.Value ?? string.Empty,
				Anniversary = Anniversary.Value ?? string.Empty,
				SignificantOther = SignificantOther.Text ?? string.Empty,
				Phones = ReadRows (Phones), PostalAddresses = ReadPostalAddresses (),
				Websites = SupportsCustomFields ? ReadRows (Websites) :
					string.IsNullOrWhiteSpace (BusinessWebsite.Text) ? [] : [new ContactField ("Work", BusinessWebsite.Text)]
			};
		}

		bool ValidateDetails (ContactChange details)
		{
			if (Birthday.Value == null || Anniversary.Value == null) {
				var field = Birthday.Value == null ? Birthday : Anniversary;
				string name = field == Birthday ? "birthday" : "anniversary";

				OtherTab.IsSelected = true;
				field.Month.Focus ();
				Status.Text = $"Choose a valid {name} month and day" + (SupportsCustomFields ? "; the year is optional." : ", including the year.");
				return false;
			}

			if (!SupportsCustomFields && details.Phones.Count (phone => phone.Label == "Mobile") > 1) {
				InformationTab.IsSelected = true;
				Status.Text = "Microsoft contacts can have only one mobile number.";
				return false;
			}

			if (!SupportsCustomFields && details.PostalAddresses.GroupBy (address => address.Label).Any (group => group.Count () > 1)) {
				AddressTab.IsSelected = true;
				Status.Text = "Choose a different type for each Microsoft postal address: Home, Work or Other.";
				return false;
			}

			if (!slots.Any (field => !string.IsNullOrWhiteSpace (field.Text)) &&
				(InitialListMember != null || memberships.Any (choice => !choice.Group.IsCategory && !choice.Assigned && choice.Button.IsChecked == true))) {
				InformationTab.IsSelected = true;
				Status.Text = "Add an email address before adding this contact to a list.";
				return false;
			}

			return true;
		}

		void OnAddEmail (object? sender, RoutedEventArgs e)
		{
			AddEmail (string.Empty).Focus ();
		}

		/// <summary>
		/// Asks whether to remove the last email address and the affected list memberships.
		/// </summary>
		/// <remarks>
		/// No prompt is needed when no list is affected. Otherwise the warning names each list and defaults to
		/// No. This method does not save the changes.
		/// </remarks>
		/// <param name="owner">The window that owns the warning dialog.</param>
		/// <param name="lists">The editable lists that would lose the card.</param>
		/// <returns>A task whose result is <see langword="true"/> if no lists are affected or the user confirms removal.</returns>
		internal static async Task<bool> ConfirmListRemovalAsync (Window owner, ContactGroup[] lists)
		{
			if (lists.Length == 0)
				return true;

			var names = string.Join (Environment.NewLine, lists.Select (list => "• " + list.Name));
			var message = $"Removing this contact's last email address will remove them from the following contact lists:\n\n{names}\n\n" +
				"Are you sure you want to remove this contact's email address?";
			var answer = await MessageBox.ShowAsync (owner, message, "Remove email address", MessageBoxButton.YesNo,
				MessageBoxImage.Warning, MessageBoxResult.No);

			return answer == MessageBoxResult.Yes;
		}

		/// <summary>
		/// Applies the reviewed membership changes for a saved card.
		/// </summary>
		/// <remarks>
		/// Local list removals caused by deleting the last address are already committed with the card.
		/// Provider removals follow the confirmed contact update. A later failure does not undo earlier saves.
		/// </remarks>
		/// <param name="id">The saved card ID.</param>
		/// <param name="details">The current contact details, including its saved addresses.</param>
		/// <param name="contactSaved">True if the card itself was saved before updating memberships.</param>
		/// <param name="removedLists">The lists affected by removal of the last address.</param>
		/// <returns>A task that completes after the changes or any partial failure have been reported to the editor.</returns>
		async Task SaveMembershipsAsync (string id, ContactChange details, bool contactSaved, ContactGroup[] removedLists)
		{
			var changes = memberships.Where (choice => !choice.Group.IsReadOnly &&
					choice.Button.IsChecked != choice.Assigned && !removedLists.Contains (choice.Group))
				.OrderByDescending (choice => choice.Group.Key == InitialListMember?.List.Key).ToArray ();

			if (changes.Length == 0 && (account == null || removedLists.Length == 0))
				return;

			var person = new CachedContact (id, details.DisplayName, details.Addresses.Select (mailbox => mailbox.Address).ToArray ()) {
				AccountId = account?.Id ?? Guid.Empty
			};

			Status.Text = "Saving lists and categories...";

			try {
				if (account != null && removedLists.Length > 0)
					await Task.Run (() => AddressSuggestions.RemoveFromListsAsync (book, account, details, removedLists));

				foreach (var (group, assigned, _) in changes) {
					var member = InitialListMember is { } initial && initial.List.Key == group.Key ? initial.Member : null;
					var replacement = member != null ? ContactListRecipient.LinkMember (group, member, person) :
						ContactListRecipient.SetMembership (group, [person], account?.Provider, !assigned);
					var saved = await Task.Run (() => AddressSuggestions.SaveGroupAsync (book, account, group, replacement, CancellationToken.None));

					if (member != null) {
						if (saved == null || !saved.Members.Any (savedMember => savedMember.ContactId == id) || saved.Members.Contains (member))
							throw new InvalidOperationException ("The list did not confirm the new contact as a member.");
						LinkedToList = true;
					}
				}
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				var notice = contactSaved ? "The contact was saved, but not all membership changes were confirmed." :
					"Not all membership changes were confirmed.";

				var review = account == null ? "Review your lists and categories" : "Sync this address book and review your lists and categories";

				await MessageBox.ShowAsync (this, $"{notice} {review} before retrying.\n\n{ex.Message}", "Lists and categories");
			}
		}

		/// <summary>
		/// Saves or deletes a card in Local Contacts.
		/// </summary>
		/// <remarks>
		/// Removing the last address clears list links in the card transaction. Other membership changes are
		/// applied after the card is saved.
		/// </remarks>
		/// <param name="given">The edited given name.</param>
		/// <param name="family">The edited family name.</param>
		/// <param name="details">The contact fields to save.</param>
		/// <param name="removedLists">The lists whose links the card save removes.</param>
		/// <returns>A task that completes when the editor closes or reports a save error.</returns>
		async Task SaveLocalAsync (string given, string family, ContactChange details, ContactGroup[] removedLists)
		{
			Status.Text = deleting ? "Deleting local contact..." : "Saving local contact...";

			try {
				if (deleting) {
					await Task.Run (() => book.DeleteLocalContacts ([contact!]));
				} else {
					string name = contact != null && given == baseline.GivenName && family == baseline.FamilyName
						? contact.DisplayName : (given + " " + family).Trim ();

					details = details with {
						GivenName = given, FamilyName = family, DisplayName = name,
						Addresses = details.EmailFields.Select (email => new ContactAddress (name, email.Value)).ToArray ()
					};

					SavedContactId = await Task.Run (() => book.SaveLocalContact (details, contact));
				}
			} catch (Exception ex) when (ex is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException or
				InvalidOperationException or ArgumentException or JsonException or FormatException or NotSupportedException) {
				Status.Text = "Could not " + (deleting ? "delete" : "save") + " the local contact: " + ex.Message;
				Fields.IsEnabled = Save.IsEnabled = CancelEdit.IsEnabled = true;
				saving = false;
				return;
			}

			if (SavedContactId != null)
				await SaveMembershipsAsync (SavedContactId, details, true, removedLists);

			App.Current.RestartPhotos ();
			saving = false;
			Close (true);
		}

		async void OnSave (object? sender, RoutedEventArgs e)
		{
			if (saving || !Save.IsEnabled)
				return;

			var values = ReadAddresses ();
			string given = Given.Text ?? string.Empty, family = Family.Text ?? string.Empty;

			for (int i = 0; i < values.Length; i++) {
				var value = values[i];

				if (value.Length == 0 || (original != null && i < original.Addresses.Count && value == original.Addresses[i]))
					continue;

				if (!MailboxAddress.TryParse (value, out var mailbox) || mailbox.Address != value || string.IsNullOrEmpty (mailbox.Domain) || value.Any (char.IsControl)) {
					InformationTab.IsSelected = true;
					slots[i].Focus ();
					Status.Text = "Enter a single email address in each row.";
					return;
				}

				if (values.Count (item => item.Equals (value, StringComparison.OrdinalIgnoreCase)) > 1) {
					InformationTab.IsSelected = true;
					slots[i].Focus ();
					Status.Text = "The same email address appears more than once.";
					return;
				}
			}

			ContactGroup[] removedLists = [];
			var details = ReadDetails ();

			if (!deleting && !ValidateDetails (details))
				return;

			if (!deleting && contact != null && baseline.Addresses.Count > 0 && values.All (string.IsNullOrWhiteSpace)) {
				removedLists = ContactListRecipient.ListsForRemoval (memberships.Select (choice => choice.Group), contact.Id);

				if (!await ConfirmListRemovalAsync (this, removedLists))
					return;
			}

			saving = true;
			Fields.IsEnabled = Save.IsEnabled = CancelEdit.IsEnabled = false;

			if (!deleting && contact != null && !HasContactChanges ()) {
				SavedContactId = contact.Id;
				await SaveMembershipsAsync (contact.Id, baseline, false, []);
				saving = false;
				Close (true);
				return;
			}

			if (account == null) {
				await SaveLocalAsync (given, family, details, removedLists);
				return;
			}

			Status.Text = (deleting ? "Deleting contact from " : "Saving contact to ") + account.Login + "...";
			ContactChange change;
			string token;

			try {
				token = await AddressSuggestions.GetContactTokenAsync (account, CancellationToken.None);

				if (original == null)
					change = await AddressSuggestions.CreateContactAsync (account, token, given, family, values, details, CancellationToken.None);
				else if (deleting)
					change = await AddressSuggestions.DeleteContactAsync (account, token, original, CancellationToken.None);
				else
					change = await ProviderContactsApi.SaveEditAsync (account.Provider, token, original, given, family, values, details, CancellationToken.None);
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				Status.Text = ex is HttpRequestException { StatusCode: HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict }
					? "The contact changed at the provider. Refresh contacts and review the latest version."
					: "Could not confirm the change: " + ex.Message + " Refresh contacts before trying again. If contact permissions are missing, reconnect this account in Mail.";
				CancelEdit.Content = "Close";
				CancelEdit.IsEnabled = true;
				saving = false;
				return;
			}

			if (!deleting && details.Photo != null) {
				Status.Text = "Saving contact picture...";

				try {
					await AddressSuggestions.UploadContactPhotoAsync (account, token, change.Id, details.Photo, CancellationToken.None);
				} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
					await MessageBox.ShowAsync (this, "The contact was saved, but the picture update was not confirmed. " +
						"Reopen this contact before trying again.\n\n" + ex.Message, "Contact picture");
				}

				App.Current.RestartPhotos ();
			}

			try {
				if (original != null && !deleting)
					await AddressSuggestions.CacheEditAsync (account.Id, change);

				if (!deleting)
					SavedContactId = change.Id;
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				await MessageBox.ShowAsync (this, "The provider accepted the change, but the local cache could not be updated: " +
					ex.Message + " Use Refresh in People.", deleting ? "Contact deleted" : "Contact saved");
			}

			if (SavedContactId != null)
				await SaveMembershipsAsync (SavedContactId, change, true, removedLists);

			saving = false;
			Close (true);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}
	}
}
