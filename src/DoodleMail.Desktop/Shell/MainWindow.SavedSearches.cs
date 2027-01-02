// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly List<SavedSearch> savedSearches = new List<SavedSearch> ();
		SearchArea? areaBeforeSavedSearch;

		static MenuItem SavedSearchItem (SavedSearch saved, string? icon)
		{
			var label = new TextBlock { Text = saved.Name, MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis };
			var item = new MenuItem { Header = label, Icon = icon != null ? MenuIcon (icon) : null };

			AutomationProperties.SetName (item, saved.Name);
			ToolTip.SetTip (item, saved.Text);
			return item;
		}

		async void OnSavedSearches (object? sender, RoutedEventArgs e)
		{
			var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
			var save = new MenuItem { Header = Localization.Shell.SaveCurrentSearch, Icon = MenuIcon ("Save"),
				IsEnabled = !searchMode.NaturalLanguage && !string.IsNullOrWhiteSpace (SearchBox.Text) };
			var pins = new MenuItem { Header = Localization.Shell.PinToSmartFolders, Icon = MenuIcon ("PinGlyph") };
			var remove = new MenuItem { Header = Localization.Shell.DeleteSavedSearch, Icon = MenuIcon ("Delete") };
			SavedSearch[] searches;

			CloseSearchSuggestions ();

			try {
				searches = ReadSavedSearches ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotReadSavedSearches, MessageBoxButton.OK, MessageBoxImage.Error);
				return;
			}

			save.Click += (_, _) => SaveSearch (this, location, SearchBox.Text?.Trim () ?? string.Empty, ScopePicker.Area, searchSyntax);
			menu.Items.Add (save);

			if (searches.Length > 0) {
				menu.Items.Add (new Separator ());

				foreach (var saved in searches.OrderBy (item => item.Name, StringComparer.CurrentCultureIgnoreCase)) {
					var open = SavedSearchItem (saved, "Search");
					var pin = SavedSearchItem (saved, null);
					var delete = SavedSearchItem (saved, "Delete");

					pin.ToggleType = MenuItemToggleType.CheckBox;
					pin.IsChecked = saved.Pinned;
					pin.Click += (_, _) => ChangeSmartFolder (saved, saved.Pinned ? null : 0);
					open.Click += (_, _) => OpenSavedSearch (saved);
					delete.Click += (_, _) => DeleteSavedSearch (saved);
					menu.Items.Add (open);
					pins.Items.Add (pin);
					remove.Items.Add (delete);
				}

				menu.Items.Add (new Separator ());
				menu.Items.Add (pins);
				menu.Items.Add (remove);
			}

			menu.ShowAt (SavedSearchesButton);
		}

		async void SaveSearch (Window owner, Location target, string text, SearchArea area, SearchSyntax syntax)
		{
			if (location != target || FolderTree.SelectedLocation != target || !FolderTree.ContainsLocation (target)) {
				await MessageBox.ShowAsync (owner, Localization.Shell.SelectAFolderBeforeSavingTheSearch, Localization.Shell.SaveSearch);
				return;
			}

			try {
				ParseListQuery (target, area, text, Messages.SortField, Messages.Descending, Messages.Filter, syntax, area.CanSearchRemote (CanSearchImap));
			} catch (FormatException ex) {
				await MessageBox.ShowAsync (owner, ex.Message, Localization.Shell.CannotSaveSearch, MessageBoxButton.OK, MessageBoxImage.Warning);
				return;
			}

			var anchor = FolderTree.SearchAnchor (target, area);
			var saved = new SavedSearch (string.Empty, text, syntax, area, anchor, Messages.Filter, Messages.SortField, Messages.Descending);
			var account = target.Account?.Label ?? "Local Folders";
			var folder = target.Account == null ? FolderTree.FolderLabel (target) : target.Folder;
			var scope = area.Scope switch {
				SearchScope.AllAccounts => "All accounts",
				_ when target.Kind == Destination.UnifiedInbox => "Unified Inbox",
				SearchScope.CurrentAccount => anchor == "local" ? "Local Folders" : account,
				SearchScope.Subfolders => $"{account} / {folder} and subfolders",
				_ => $"{account} / {folder}"
			};
			var dialog = new SaveSearchWindow (saved, scope);

			if (await dialog.ShowDialog<bool?> (owner) == true)
				ReloadSmartFolders (reveal: dialog.Pinned);
		}

		async void DeleteSavedSearch (SavedSearch saved)
		{
			if (await MessageBox.ShowAsync (this, string.Format (Localization.Shell.DeleteTheSavedSearchNoMessagesWillBe, saved.Name),
				Localization.Shell.DeleteSavedSearch, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			try {
				Preferences.User.RemoveSavedSearch (saved);

				ReloadSmartFolders ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotDeleteSavedSearch, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		SavedSearch[] ReadSavedSearches ()
		{
			var searches = Preferences.User.SavedSearches;

			savedSearches.Clear ();
			savedSearches.AddRange (searches);
			return searches;
		}

		void ReloadSmartFolders (bool reveal = false)
		{
			try {
				var searches = ReadSavedSearches ();

				FolderTree.SetSmartFolders (searches, reveal);
				UpdateFolderHeader ();
				UpdateEmptyButton ();
				ScheduleSmartFolderCounts ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Status.Text = string.Format (Localization.Shell.CannotLoadSmartFolders, ex.Message);
			}
		}

		async void ChangeSmartFolder (SavedSearch saved, int? shortcut)
		{
			try {
				Preferences.User.SetSmartFolder (saved, shortcut.HasValue, shortcut ?? 0);
				ReloadSmartFolders (reveal: !saved.Pinned);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) {
				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotChangeSmartFolder, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void LeaveSmartFolder ()
		{
			if (FolderTree.SelectedSmartFolder == null)
				return;

			if (FolderTree.ContainsLocation (location))
				FolderTree.SelectSearchTarget (location);
			else
				FolderTree.SelectSmartFolderHeading ();

			UpdateFolderHeader ();
			UpdateEmptyButton ();
		}

		async void OpenSavedSearch (SavedSearch saved)
		{
			var target = FolderTree.SearchTarget (saved, location);

			if (target == null || archive == null || target == emptyingFolder) {
				if (FolderTree.SelectedSmartFolder == saved)
					LeaveSmartFolder ();

				await MessageBox.ShowAsync (this, Localization.Shell.TheOriginalFolderOrAccountIsUnavailable, Localization.Shell.CannotOpenSavedSearch);
				return;
			}

			try {
				bool remote = target.Kind == Destination.UnifiedInbox || target.Account is { Provider: not MailHost.Pop3 };

				var query = ParseListQuery (target, saved.Area, saved.Text, saved.Field, saved.Descending, saved.Filter, saved.Syntax, saved.Area.CanSearchRemote (remote));

				if (query.Natural != null && !SemanticModel.SearchEnabled)
					throw new FormatException (Localization.Shell.EnableSemanticSearchInSettingsMailSearch);
			} catch (FormatException ex) {
				if (FolderTree.SelectedSmartFolder == saved)
					LeaveSmartFolder ();

				await MessageBox.ShowAsync (this, ex.Message, Localization.Shell.CannotOpenSavedSearch, MessageBoxButton.OK, MessageBoxImage.Warning);
				return;
			}

			FolderTree.SelectSearchTarget (target, saved);
			OpenFolder (target, saved);
		}

		void LeaveSavedSearch ()
		{
			if (areaBeforeSavedSearch is not { } area)
				return;

			areaBeforeSavedSearch = null;
			ScopePicker.Area = area;
			UpdateSearchHint (Preferences.User.SearchSyntax);
			Messages.RestoreFolderView ();
		}
	}
}
