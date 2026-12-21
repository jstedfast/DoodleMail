// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class PeopleView
	{
		static readonly DataFormat<string> contactDragFormat = DataFormat.CreateStringApplicationFormat ("doodlemail-contact-selection");

		readonly HashSet<string> dropGroups = [];
		(ListBoxItem Row, CachedContact Person, Point Start, PointerPressedEventArgs Press, bool Deferred)? contactPress;
		TreeViewItem? dropCue;
		TreeViewItem? droppedRow;
		bool draggingContacts;

		static string BookLabel (ContactSource target)
		{
			if (target.Account is not { } account)
				return "Local Contacts";

			return string.IsNullOrEmpty (account.Description) || account.Description == account.Login
				? account.Login : $"{account.Description} ({account.Login})";
		}

		MenuItem CopyMenu (CachedContact[] selected, Func<bool> current)
		{
			var icon = new PathIcon { Width = 16, Height = 16, Data = (Geometry?) App.Current.Resource ("Copy") };
			var menu = new MenuItem { Header = "Copy to...", Icon = icon };

			foreach (var root in Folders.Items.OfType<TreeViewItem> ()) {
				if (root.Tag is not ContactSource target || target.Id == source?.Id)
					continue;

				var item = new MenuItem { Header = BookLabel (target) };

				item.Click += async (_, _) => {
					if (current ())
						await CopyContactsAsync (selected, target);
				};
				menu.Items.Add (item);
			}

			menu.IsEnabled = menu.ItemCount > 0;
			return menu;
		}

		async Task CopyContactsAsync (CachedContact[] contacts, ContactSource target)
		{
			if (!IsEnabled || book is not { } store || source is not { } from || target.Id == from.Id ||
				contacts.Length == 0 || contacts.Any (contact => contact.AccountId != from.Id) || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			string destination = BookLabel (target);
			string count = contacts.Length == 1 ? "1 contact" : $"{contacts.Length} contacts";
			string photoNotice = target.Account?.Provider == MailHost.Microsoft365
				? " Microsoft only supports saving pictures for work or school accounts." : string.Empty;
			int request = version, saved = 0, skipped = 0;
			bool writing = false, updatingLists = false, uploading = false, photosChanged = false, canceled = false;
			using var stop = new CancellationTokenSource ();
			EventHandler closed = (_, _) => stop.Cancel ();

			IsEnabled = false;
			owner.Closed += closed;

			try {
				if (await MessageBox.ShowAsync (owner, $"Copy {count} from {BookLabel (from)} to {destination}?\n\n" +
					"You can review possible duplicates before changing the destination. Originals will not change." + photoNotice,
					"Copy contacts", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;

				if (version != request || !IsEffectivelyVisible)
					return;

				CheckedStatus.Text = $"Checking contacts in {destination}...";

				var index = await AddressSuggestions.ReadCopyIndexAsync (store, target.Account, stop.Token);
				var readToken = from.Account == null ? null : await AddressSuggestions.GetContactTokenAsync (from.Account, stop.Token);
				var writeToken = target.Account == null ? null : await AddressSuggestions.GetContactTokenAsync (target.Account, stop.Token);

				foreach (var person in contacts) {
					stop.Token.ThrowIfCancellationRequested ();

					if (version != request || !IsEffectivelyVisible)
						throw new InvalidOperationException ("The contact folder changed. Copy stopped.");

					CheckedStatus.Text = $"Copying contact {saved + skipped + 1} of {contacts.Length} to {destination}...";

					var details = await AddressSuggestions.ReadCopyAsync (store, from.Account, readToken, person, stop.Token);
					ReviewedContact? reviewed = null;
					ContactGroup[] removedLists = [];
					var matches = index.Find (details);

					stop.Token.ThrowIfCancellationRequested ();

					if (version != request || !IsEffectivelyVisible)
						throw new InvalidOperationException ("The contact folder changed. Copy stopped.");

					if (matches.Length > 0) {
						var dialog = new ContactDuplicateWindow (person.Name, destination, details, matches, target.Account?.Provider,
							(id, ct) => AddressSuggestions.ReviewCopyTargetAsync (store, target.Account, writeToken, id, details.Photo != null, ct));
						var decision = await dialog.ShowDialog<ContactCopyDecision?> (owner);

						if (decision == null) {
							canceled = true;
							break;
						}

						if (decision.Skip) {
							skipped++;
							continue;
						}

						reviewed = decision.Target;
						details = decision.Fields!;

						if (reviewed != null && reviewed.Fields.Addresses.Count > 0 && details.Addresses.Count == 0) {
							var lists = await Task.Run (() => store.ListContactGroups (target.Id), stop.Token);

							stop.Token.ThrowIfCancellationRequested ();
							removedLists = ContactListRecipient.ListsForRemoval (lists, reviewed.Fields.Id);

							if (!await ContactEditorWindow.ConfirmListRemovalAsync (owner, removedLists)) {
								skipped++;
								continue;
							}
						}

						stop.Token.ThrowIfCancellationRequested ();

						if (version != request || !IsEffectivelyVisible)
							throw new InvalidOperationException ("The contact folder changed. Copy stopped.");
					}

					writing = true;

					var confirmed = reviewed == null ? await AddressSuggestions.SaveNewContactAsync (store, target.Account, writeToken, details) :
						await AddressSuggestions.SaveReviewedContactAsync (store, target.Account, writeToken, reviewed, details);

					writing = false;
					saved++;
					index.Put (confirmed);

					if (target.Account != null && removedLists.Length > 0) {
						updatingLists = true;
						await Task.Run (() => AddressSuggestions.RemoveFromListsAsync (store, target.Account, confirmed, removedLists));
						updatingLists = false;
					}

					if (details.Photo == null)
						continue;

					if (target.Account != null) {
						uploading = true;
						await AddressSuggestions.UploadContactPhotoAsync (target.Account, writeToken!, confirmed.Id, details.Photo, CancellationToken.None);
						uploading = false;
					}

					photosChanged = true;
				}

				if (version == request && owner.IsVisible)
					ShowNotice ((canceled ? "Copy canceled. " : string.Empty) + $"{saved} of {count} copied to {destination}." +
						(skipped > 0 ? $" Skipped {skipped}." : string.Empty));
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// Closing the owner stops new copies, never replays an in-flight write.
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				if (owner.IsVisible) {
					var result = $"{saved} of {contacts.Length} contacts confirmed in {destination}.";

					if (updatingLists)
						result += " The last contact was saved, but not all list removals were confirmed. Sync and review the destination lists.";
					else if (uploading)
						result += " The last contact was saved, but its picture update was not confirmed. Check it before retrying.";
					else if (writing && target.Account != null)
						result += " Sync the destination before retrying; the last change may already have been applied.";

					await MessageBox.ShowAsync (owner, result + "\n\n" + ex.Message, "Cannot complete copy", MessageBoxButton.OK, MessageBoxImage.Error);
				}
			} finally {
				owner.Closed -= closed;
				IsEnabled = true;
				CheckedStatus.Text = string.Empty;

				if (photosChanged)
					App.Current.RestartPhotos ();
			}
		}

		ListBoxItem? ContactRow (object? element)
		{
			for (var visual = element as Visual; visual != null && visual != Contacts; visual = visual.GetVisualParent ()) {
				if (visual is ListBoxItem row && Contacts.IndexFromContainer (row) >= 0)
					return row;
			}

			return null;
		}

		void EnableContactDragging ()
		{
			Contacts.AddHandler (PointerPressedEvent, OnContactPress, RoutingStrategies.Tunnel);
			Contacts.AddHandler (PointerMovedEvent, OnContactMotion, RoutingStrategies.Tunnel);
			Contacts.AddHandler (PointerReleasedEvent, OnContactRelease, RoutingStrategies.Tunnel);
			DragDrop.SetAllowDrop (Folders, true);
			DragDrop.AddDragOverHandler (Folders, OnContactDragOver);
			DragDrop.AddDragLeaveHandler (Folders, (_, _) => SetDropCue (null));
			DragDrop.AddDropHandler (Folders, OnContactDrop);
		}

		void OnContactPress (object? sender, PointerPressedEventArgs e)
		{
			contactPress = null;

			if (ContactRow (e.Source) is not { Content: CachedContact person } row)
				return;

			var buttons = e.GetCurrentPoint (Contacts).Properties;
			if (buttons.IsRightButtonPressed) {
				// The context request selects its target without collapsing an existing multi-selection.
				e.Handled = true;
				return;
			}

			if (!buttons.IsLeftButtonPressed || e.ClickCount != 1 || e.KeyModifiers != KeyModifiers.None || e.Pointer.Type != PointerType.Mouse)
				return;

			for (var visual = e.Source as Visual; visual != null && visual != row; visual = visual.GetVisualParent ()) {
				if (visual is Button)
					return;
			}

			bool defer = row.IsSelected && Contacts.Selection.Count > 1;

			contactPress = (row, person, e.GetPosition (Contacts), e, defer);

			if (defer) {
				e.Handled = true;
				row.Focus ();
				e.Pointer.Capture (row);
			}
		}

		void OnContactRelease (object? sender, PointerReleasedEventArgs e)
		{
			var pressed = contactPress;

			contactPress = null;

			if (pressed is not { Deferred: true } drag)
				return;

			e.Handled = true;
			e.Pointer.Capture (null);

			if (ReferenceEquals (drag.Row.Content, drag.Person) && ContactRow (Contacts.InputHitTest (e.GetPosition (Contacts))) == drag.Row)
				Contacts.SelectedIndex = Contacts.IndexFromContainer (drag.Row);
		}

		async void OnContactMotion (object? sender, PointerEventArgs e)
		{
			if (contactPress is not { } drag || !e.GetCurrentPoint (Contacts).Properties.IsLeftButtonPressed || draggingContacts)
				return;

			var delta = e.GetPosition (Contacts) - drag.Start;
			var size = this.GetPlatformSettings ()!.GetTapSize (PointerType.Mouse);

			if (Math.Abs (delta.X) < size.Width && Math.Abs (delta.Y) < size.Height)
				return;

			contactPress = null;

			if (drag.Deferred)
				e.Pointer.Capture (null);

			if (!ReferenceEquals (drag.Row.Content, drag.Person) || Contacts.IndexFromContainer (drag.Row) < 0)
				return;

			if (!drag.Row.IsSelected)
				Contacts.SelectedIndex = Contacts.IndexFromContainer (drag.Row);

			var contacts = SelectedContacts;

			if (contacts.Any (contact => contact.Id.Length == 0))
				return;

			int request = version;
			using var data = new DataTransfer ();

			data.Add (DataTransferItem.Create (contactDragFormat, "contacts"));
			e.Handled = true;

			BeginContactDrag (contacts);

			try {
				await DragDrop.DoDragDropAsync (drag.Press, data, DragDropEffects.Copy);
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				ShowNotice ("Cannot drag contacts: " + ex.Message);
				return;
			} finally {
				draggingContacts = false;
				dropGroups.Clear ();
				SetDropCue (null);
			}

			if (version == request)
				await ApplyContactDropAsync (contacts);
		}

		/// <summary>
		/// Records the writable groups that can accept the dragged cards.
		/// </summary>
		/// <remarks>
		/// A target must gain at least one member. Lists require email for every dragged card, but categories
		/// accept cards without addresses.
		/// </remarks>
		/// <param name="contacts">The saved cards in the drag selection.</param>
		void BeginContactDrag (CachedContact[] contacts)
		{
			draggingContacts = true;
			droppedRow = null;

			if (loading != null)
				return;

			var ids = contacts.Select (contact => contact.Id).ToHashSet ();
			bool canRoute = contacts.All (contact => contact.HasEmailAddress);

			foreach (var group in groups) {
				if (!group.IsReadOnly && (canRoute || group.IsCategory) && !ids.IsSubsetOf (group.Members.Select (member => member.ContactId)))
					dropGroups.Add (group.Key);
			}
		}

		/// <summary>
		/// Applies the recorded drop after the drag operation ends.
		/// </summary>
		/// <remarks>
		/// Dropping on another address book copies the cards. Dropping on a group in the same book adds
		/// missing memberships without copying the cards.
		/// </remarks>
		/// <param name="contacts">The cards captured at the start of the drag.</param>
		/// <returns>A task that completes after the copy or membership change, or immediately for an unused target.</returns>
		async Task ApplyContactDropAsync (CachedContact[] contacts)
		{
			var row = droppedRow;

			droppedRow = null;

			if (row?.Tag is ContactSource target) {
				await CopyContactsAsync (contacts, target);
			} else if (row?.Tag is GroupFolder { Group: var group } && groups.Contains (group)) {
				var replacement = ContactListRecipient.SetMembership (group, contacts, source?.Account?.Provider, true);

				if (replacement != group)
					await SaveGroupAsync (group, replacement, false, row);
			}
		}

		TreeViewItem? DropRow (DragEventArgs e)
		{
			if (!draggingContacts || !e.DataTransfer.Contains (contactDragFormat))
				return null;

			for (var visual = Folders.InputHitTest (e.GetPosition (Folders)) as Visual; visual != null && visual != Folders; visual = visual.GetVisualParent ()) {
				if (visual is not Border { Name: "PART_Header", TemplatedParent: TreeViewItem row })
					continue;

				return row.Tag switch {
					GroupFolder folder when folder.Source == source && dropGroups.Contains (folder.Group.Key) => row,
					ContactSource target when target.Id != source?.Id && !row.Classes.Contains ("favorites") && !row.Classes.Contains ("lists") => row,
					_ => null
				};
			}

			return null;
		}

		void SetDropCue (TreeViewItem? row)
		{
			if (dropCue == row)
				return;

			dropCue?.Classes.Remove ("drop-inside");
			dropCue = row;
			row?.Classes.Add ("drop-inside");
		}

		void OnContactDragOver (object? sender, DragEventArgs e)
		{
			var row = DropRow (e);

			SetDropCue (row);
			e.DragEffects = row == null ? DragDropEffects.None : DragDropEffects.Copy;
			e.Handled = true;
		}

		void OnContactDrop (object? sender, DragEventArgs e)
		{
			droppedRow = DropRow (e);
			e.DragEffects = droppedRow == null ? DragDropEffects.None : DragDropEffects.Copy;
			e.Handled = true;
			SetDropCue (null);
		}
	}
}
