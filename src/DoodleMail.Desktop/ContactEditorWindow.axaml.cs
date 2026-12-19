// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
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
	internal partial class ContactEditorWindow : Window
	{
		readonly List<FieldTypePicker> emailTypes = new List<FieldTypePicker> ();
		readonly List<TextBox> slots = new List<TextBox> ();
		readonly CachedContact? contact;
		readonly MailAccount? account;
		readonly AccountBook? book;
		readonly bool deleting;

		ContactChange baseline = new ContactChange (string.Empty, []) { IsDeleted = false };
		CancellationTokenSource? connecting;
		ContactEditSnapshot? original;
		bool saving;

		bool SupportsCustomFields => book != null || account?.Provider == MailHost.Gmail;
		bool PreservesProviderSlots => original?.Provider == MailHost.Gmail;

		/// <summary>
		/// Prepares a provider contact for creation, editing or deletion using the account's sign-in.
		/// </summary>
		internal ContactEditorWindow (MailAccount account, CachedContact? contact = null, bool delete = false)
			: this (account, null, contact, delete)
		{
		}

		/// <summary>
		/// Prepares a device-local contact for creation, editing or deletion without opening a provider session.
		/// </summary>
		internal ContactEditorWindow (AccountBook book, CachedContact? contact = null, bool delete = false)
			: this (null, book, contact, delete)
		{
		}

		ContactEditorWindow (MailAccount? account, AccountBook? book, CachedContact? contact, bool delete)
		{
			if (delete && contact == null)
				throw new ArgumentNullException (nameof (contact));

			if (account == null && book == null)
				throw new ArgumentException ("A contact store is required.");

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

			Closing += (_, e) => {
				if (saving)
					e.Cancel = true;
				else
					connecting?.Cancel ();
			};
		}

		/// <summary>
		/// Gets the identity of a successfully saved contact so People can select its row.
		/// </summary>
		internal string? SavedContactId { get; private set; }

		/// <summary>
		/// Supplies editable initial name and email fields when creating a contact from a message.
		/// </summary>
		internal MailboxAddress? InitialRecipient { get; init; }

		async Task<byte[]?> ReadPictureAsync (CancellationToken cancellationToken)
		{
			if (baseline.Photo != null || contact == null)
				return baseline.Photo;

			if (account == null)
				return await Task.Run (() => book!.ReadLocalContactPhoto (contact.Id), cancellationToken);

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
			if (account == null || contact == null) {
				if (contact != null)
					baseline = LocalDetails (contact);

				ShowFields ();
				return;
			}

			using var request = new CancellationTokenSource ();

			connecting = request;
			Status.Text = "Loading the latest contact...";

			try {
				var access = await AddressSuggestions.GetContactTokenAsync (account, request.Token);
				var snapshot = await AddressSuggestions.OpenContactAsync (account, access, contact, request.Token);

				request.Token.ThrowIfCancellationRequested ();

				original = snapshot;

				if (snapshot.Details != null)
					baseline = snapshot.Details;

				ShowFields ();
			} catch (OperationCanceledException) when (request.IsCancellationRequested) {
				// Closing the editor cancels the read, never a submitted write.
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				Status.Text = "Cannot load this contact: " + ex.Message + " If contact permissions are missing, reconnect this account in Mail.";
			} finally {
				connecting = null;
			}
		}

		static ContactChange LocalDetails (CachedContact person)
		{
			return new ContactChange (person.Id, person.Addresses.Select (address => new ContactAddress (person.Name, address)).ToArray ()) {
				IsDeleted = false, GivenName = person.GivenName, FamilyName = person.FamilyName,
				Company = person.Company, JobTitle = person.JobTitle, Department = person.Department,
				WorkLocation = person.WorkLocation, CompanyNamePronunciation = person.CompanyNamePronunciation,
				EmailFields = person.EmailFields, Phones = person.Phones, PostalAddresses = person.PostalAddresses,
				Websites = person.Websites, Birthday = person.Birthday, Anniversary = person.Anniversary,
				SignificantOther = person.SignificantOther, Notes = person.Notes, CreatedAt = person.AddedAt
			};
		}

		void ShowFields ()
		{
			var addresses = original?.Addresses ?? contact?.Addresses ?? [];

			if (deleting && contact != null) {
				var name = original == null ? contact.Name : (original.GivenName + " " + original.FamilyName).Trim ();

				DeleteSummary.Text = string.Join (Environment.NewLine, new[] { name }.Concat (addresses).Where (s => s.Length > 0));
				DeleteSummary.IsVisible = true;
				Status.Text = account == null ? "Delete this contact from this device?" : "Delete this contact from " + account.Login + " and all devices that sync it?";
				Save.IsEnabled = true;
				CancelEdit.Focus ();
				return;
			}

			Given.Text = original?.GivenName ?? InitialRecipient?.Name ?? baseline.GivenName;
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
				AddPostalAddress (new ContactField ("Home", ""));

			AddWebsite.IsVisible = Websites.IsVisible = SupportsCustomFields;
			BusinessWebsite.IsVisible = !SupportsCustomFields;

			if (SupportsCustomFields) {
				foreach (var website in baseline.Websites)
					AddDetailRow (Websites, website);

				if (baseline.Websites.Count == 0)
					AddDetailRow (Websites, new ContactField ("Work", ""));
			} else {
				WebsiteHeading.Text = "Business website";
				BusinessWebsite.Text = baseline.Websites.SingleOrDefault ()?.Value;
			}

			if (addresses.Count == 0) {
				AddEmail (InitialRecipient?.Address ?? "");
			} else {
				foreach (string address in addresses)
					AddEmail (address);
			}

			Fields.IsVisible = true;
			Status.Text = string.Empty;
			UpdateSave ();
			Given.Focus ();
		}

		void OnChanged (object? sender, TextChangedEventArgs e)
		{
			UpdateSave ();
		}

		string[] ReadAddresses ()
		{
			return slots.Select ((field, i) => original != null && i < original.Addresses.Count && field.Text == original.Addresses[i]
				? original.Addresses[i] : field.Text?.Trim () ?? "").ToArray ();
		}

		void UpdateSave ()
		{
			if (!Fields.IsVisible || saving)
				return;

			var details = ReadDetails ();
			bool detailsChanged = (contact != null && details.Photo != null) || details.Company != baseline.Company || details.JobTitle != baseline.JobTitle ||
				details.Department != baseline.Department || details.WorkLocation != baseline.WorkLocation ||
				details.CompanyNamePronunciation != baseline.CompanyNamePronunciation || Birthday.Value != baseline.Birthday || Anniversary.Value != baseline.Anniversary ||
				details.SignificantOther != baseline.SignificantOther || details.Notes != baseline.Notes ||
				!details.Phones.SequenceEqual (baseline.Phones) || !details.PostalAddresses.SequenceEqual (baseline.PostalAddresses) ||
				!details.Websites.SequenceEqual (baseline.Websites);

			if (book != null) {
				Save.IsEnabled = detailsChanged || (contact == null
					? !string.IsNullOrWhiteSpace (Given.Text) || !string.IsNullOrWhiteSpace (Family.Text)
					: (Given.Text ?? "") != baseline.GivenName || (Family.Text ?? "") != baseline.FamilyName) ||
					!details.EmailFields.SequenceEqual (baseline.EmailFields);
				return;
			}

			detailsChanged |= details.EmailFields.Take (baseline.EmailFields.Count)
				.Where ((email, i) => email.Value.Length > 0 && email.Label != baseline.EmailFields[i].Label).Any ();

			var values = ReadAddresses ();

			if (original == null) {
				Save.IsEnabled = !string.IsNullOrWhiteSpace (Given.Text) || !string.IsNullOrWhiteSpace (Family.Text) || values.Any (value => value.Length > 0) || detailsChanged;
				return;
			}

			Save.IsEnabled = deleting || detailsChanged || (Given.Text ?? "") != original.GivenName || (Family.Text ?? "") != original.FamilyName ||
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
					type = raw.GetString () ?? "";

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
				field.Text = "";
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

		void OnAddPhone (object? sender, RoutedEventArgs e) => AddDetailRow (Phones, new ContactField ("Work", "")).Focus ();
		void OnAddWebsite (object? sender, RoutedEventArgs e) => AddDetailRow (Websites, new ContactField ("Work", "")).Focus ();

		void OnAddAddress (object? sender, RoutedEventArgs e)
		{
			var used = PostalAddresses.Children.OfType<ContactAddressField> ().Where (row => row.IsVisible);
			var label = new[] { "Home", "Work", "Other" }.FirstOrDefault (type => !used.Any (row => row.Label == type)) ?? "Other";

			AddPostalAddress (new ContactField (label, "")).Street.Focus ();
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

		sealed class FieldTypePicker : ComboBox
		{
			readonly (string Caption, string Type)[] types;
			readonly string initialCaption, initialLabel;

			/// <summary>
			/// Uses the active theme's standard combo box template.
			/// </summary>
			protected override Type StyleKeyOverride => typeof (ComboBox);

			/// <summary>
			/// Presents supported provider types, allowing free text only for providers that store custom labels.
			/// </summary>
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

				PropertyChanged += (_, e) => {
					if (e.Property == (editable ? TextProperty : SelectedItemProperty))
						changed ();
				};
			}

			/// <summary>
			/// Gets the provider label, retaining its original spelling when the displayed choice is unchanged.
			/// </summary>
			internal string Label {
				get {
					string caption = (IsEditable ? Text : SelectedItem as string) ?? "";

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
					value.Text = "";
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
				string value = ((TextBox) row.Children[1]).Text ?? "";

				if (fields.Count < originalSlots || !string.IsNullOrWhiteSpace (value)) {
					var picker = (FieldTypePicker) row.Children[0];

					fields.Add (new ContactField (picker.Label, string.IsNullOrWhiteSpace (value) ? "" : value));
				}
			}

			return fields.ToArray ();
		}

		ContactChange ReadDetails ()
		{
			return baseline with {
				EmailFields = emailTypes.Select ((picker, i) => new ContactField (picker.Label,
					slots[i].Text?.Trim () ?? "")).Where (email => book == null || email.Value.Length > 0).ToArray (),
				Company = Company.Text ?? "", JobTitle = JobTitle.Text ?? "", Department = Department.Text ?? "",
				WorkLocation = WorkLocation.Text ?? "", CompanyNamePronunciation = CompanyNamePronunciation.Text ?? "",
				Notes = Notes.Text ?? "", Birthday = Birthday.Value ?? "", Anniversary = Anniversary.Value ?? "",
				SignificantOther = SignificantOther.Text ?? "",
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

			return true;
		}

		void OnAddEmail (object? sender, RoutedEventArgs e)
		{
			AddEmail (string.Empty).Focus ();
		}

		async Task SaveLocalAsync (AccountBook localBook, string given, string family, ContactChange details)
		{
			Status.Text = deleting ? "Deleting local contact..." : "Saving local contact...";

			try {
				if (deleting) {
					await Task.Run (() => localBook.DeleteLocalContacts ([contact!]));
				} else {
					string name = contact != null && given == baseline.GivenName && family == baseline.FamilyName
						? contact.DisplayName : (given + " " + family).Trim ();
					var change = details with {
						GivenName = given, FamilyName = family, DisplayName = name,
						Addresses = details.EmailFields.Select (email => new ContactAddress (name, email.Value)).ToArray ()
					};

					SavedContactId = await Task.Run (() => localBook.SaveLocalContact (change, contact));
				}
			} catch (Exception ex) when (ex is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException or
				InvalidOperationException or ArgumentException or JsonException or FormatException or NotSupportedException) {
				Status.Text = "Could not " + (deleting ? "delete" : "save") + " the local contact: " + ex.Message;
				Fields.IsEnabled = Save.IsEnabled = CancelEdit.IsEnabled = true;
				saving = false;
				return;
			}

			App.Current.RestartPhotos ();
			saving = false;
			Close (true);
		}

		async void OnSave (object? sender, RoutedEventArgs e)
		{
			if (saving || !Save.IsEnabled)
				return;

			var values = ReadAddresses ();
			string given = Given.Text ?? "", family = Family.Text ?? "";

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

			var details = ReadDetails ();

			if (!deleting && !ValidateDetails (details))
				return;

			saving = true;
			Fields.IsEnabled = Save.IsEnabled = CancelEdit.IsEnabled = false;

			if (account == null) {
				await SaveLocalAsync (book!, given, family, details);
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
			} finally {
				saving = false;
			}

			Close (true);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}
	}
}
