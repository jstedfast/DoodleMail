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
		SearchArea? areaBeforeSavedSearch;

		static MenuItem SavedSearchItem (SavedSearch saved, string icon)
		{
			var label = new TextBlock { Text = saved.Name, MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis };
			var item = new MenuItem { Header = label, Icon = MenuIcon (icon) };

			AutomationProperties.SetName (item, saved.Name);
			ToolTip.SetTip (item, saved.Text);
			return item;
		}

		async void OnSavedSearches (object? sender, RoutedEventArgs e)
		{
			var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
			var save = new MenuItem { Header = "Save current search...", Icon = MenuIcon ("Save"), IsEnabled = !string.IsNullOrWhiteSpace (SearchBox.Text) };
			var remove = new MenuItem { Header = "Delete saved search", Icon = MenuIcon ("Delete") };
			SavedSearch[] searches;

			CloseSearchSuggestions ();
			try {
				searches = Preferences.User.SavedSearches;
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				await MessageBox.ShowAsync (this, ex.Message, "Cannot read saved searches", MessageBoxButton.OK, MessageBoxImage.Error);
				return;
			}

			save.Click += (_, _) => SaveSearch (this, location, SearchBox.Text?.Trim () ?? string.Empty, ScopePicker.Area, searchSyntax);
			menu.Items.Add (save);

			if (searches.Length > 0) {
				menu.Items.Add (new Separator ());
				foreach (var saved in searches.OrderBy (item => item.Name, StringComparer.CurrentCultureIgnoreCase)) {
					var open = SavedSearchItem (saved, "Search");
					var delete = SavedSearchItem (saved, "Delete");

					open.Click += (_, _) => OpenSavedSearch (saved);
					delete.Click += (_, _) => DeleteSavedSearch (saved);
					menu.Items.Add (open);
					remove.Items.Add (delete);
				}

				menu.Items.Add (new Separator ());
				menu.Items.Add (remove);
			}

			menu.ShowAt (SavedSearchesButton);
		}

		async void SaveSearch (Window owner, Location target, string text, SearchArea area, SearchSyntax syntax)
		{
			if (location != target || FolderTree.SelectedLocation != target || !FolderTree.ContainsLocation (target)) {
				await MessageBox.ShowAsync (owner, "Select a folder before saving the search.", "Save search");
				return;
			}

			try {
				FolderQuery.Parse (text, Messages.SortField, Messages.Descending, Messages.Filter, syntax, area.CanSearchRemote (IsRemote));
			} catch (FormatException ex) {
				await MessageBox.ShowAsync (owner, ex.Message, "Cannot save search", MessageBoxButton.OK, MessageBoxImage.Warning);
				return;
			}

			var anchor = FolderTree.SearchAnchor (target, area);
			var saved = new SavedSearch (string.Empty, text, syntax, area, anchor, Messages.Filter, Messages.SortField, Messages.Descending);
			var account = target.Account?.Label ?? "Local Folders";
			var folder = target.Account == null ? FolderTree.FolderLabel (target) : target.Folder;
			var scope = area.Scope switch {
				SearchScope.AllAccounts => "All accounts",
				SearchScope.CurrentAccount => anchor == "local" ? "Local Folders" : account,
				SearchScope.Subfolders => $"{account} / {folder} and subfolders",
				_ => $"{account} / {folder}"
			};
			var dialog = new SaveSearchWindow (saved, scope);

			await dialog.ShowDialog<bool?> (owner);
		}

		async void DeleteSavedSearch (SavedSearch saved)
		{
			if (await MessageBox.ShowAsync (this, $"Delete the saved search \"{saved.Name}\"? No messages will be deleted.",
				"Delete saved search", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			try {
				Preferences.User.RemoveSavedSearch (saved);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				await MessageBox.ShowAsync (this, ex.Message, "Cannot delete saved search", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OpenSavedSearch (SavedSearch saved)
		{
			var target = FolderTree.SearchTarget (saved);

			if (target == null || archive == null || target == emptyingFolder) {
				await MessageBox.ShowAsync (this, "The original folder or account is unavailable.", "Cannot open saved search");
				return;
			}

			try {
				bool remote = target.Account is { Provider: not MailHost.Pop3 };

				FolderQuery.Parse (saved.Text, saved.Field, saved.Descending, saved.Filter, saved.Syntax, saved.Area.CanSearchRemote (remote));
			} catch (FormatException ex) {
				await MessageBox.ShowAsync (this, ex.Message, "Cannot open saved search", MessageBoxButton.OK, MessageBoxImage.Warning);
				return;
			}

			FolderTree.SelectSearchTarget (target);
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
