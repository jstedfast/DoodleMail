// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		void OnViewSettings (object sender, RoutedEventArgs e)
		{
			ShowSettings (this, settings => settings.ShowMessageListSettings ());
		}

		void OnViewMenu (object? sender, RoutedEventArgs e)
		{
			if (sender is Button button)
				button.ContextMenu?.Open (button);
		}

		void OnViewMenuOpened (object? sender, RoutedEventArgs e)
		{
			if (sender is not ContextMenu menu)
				return;

			menu.Items.Clear ();

			if (menu == ZoomMenu) {
				foreach (int percent in new[] { 75, 90, 100, 110, 125, 150, 200 })
					AddViewChoice (menu, $"{percent}%", Body.ZoomPercent == percent, () => {
						Preferences.User.Set ("readerZoomPercent", percent);
						Body.ZoomPercent = percent;
					});
			} else if (menu == FolderPaneMenu) {
				bool alphabetical = Preferences.User.SortFoldersAlphabetically;

				menu.Items.Add (new MenuItem { Header = "Sort folders", FontWeight = FontWeight.SemiBold, IsEnabled = false });
				AddViewChoice (menu, "Order folders A to Z", alphabetical, () => SetFolderOrder (true));
				AddViewChoice (menu, "Custom folder order", !alphabetical, () => SetFolderOrder (false));
			} else if (menu == DensityMenu || menu == PeopleWorkspace.PeopleDensityMenu) {
				var current = Preferences.User.Density;

				foreach (var (label, density) in new[] { ("Roomy", ListDensity.Large), ("Cozy", ListDensity.Medium), ("Compact", ListDensity.Small) })
					AddViewChoice (menu, label, current == density, () => {
						Preferences.User.Density = density;
						App.Current.ApplyListDensity (density);
					});
			}
		}

		void OnMessagesMenuOpened (object? sender, RoutedEventArgs e)
		{
			if (sender is not ContextMenu menu)
				return;

			var preferences = Preferences.User;

			Threaded.IsChecked = preferences.GroupByConversation;
			Ungrouped.IsChecked = !preferences.GroupByConversation;
			ClassicIndent.IsEnabled = preferences.GroupByConversation;
			ClassicIndent.IsChecked = preferences.IndentConversations;
			ReaderShowAll.IsEnabled = ReaderSelectedOnly.IsEnabled = preferences.GroupByConversation;
			ReaderNewestTop.IsEnabled = ReaderNewestBottom.IsEnabled = preferences.GroupByConversation && preferences.ShowReaderConversation;
			ReaderShowAll.IsChecked = preferences.ShowReaderConversation;
			ReaderSelectedOnly.IsChecked = !ReaderShowAll.IsChecked;
			ReaderNewestTop.IsChecked = preferences.ReaderNewestOnTop;
			ReaderNewestBottom.IsChecked = !ReaderNewestTop.IsChecked;

			var activeLayout = App.Current.Resources[BelowLayout.IsChecked ? "TablePreviewLayout" : "CardPreviewLayout"];

			foreach (var item in menu.Items.OfType<MenuItem> ()) {
				if (item.CommandParameter is PreviewLayout layout)
					item.IsChecked = Equals (layout, activeLayout);
			}
		}

		void OnMessagePreview (object sender, RoutedEventArgs e)
		{
			if (sender is not MenuItem { CommandParameter: PreviewLayout layout } || Preferences.User.ListPreviewLayout == layout)
				return;

			try {
				Preferences.User.ListPreviewLayout = layout;
				App.Current.ApplyPreviewLayout (layout);
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = $"Cannot change view: {ex.Message}";
			}
		}

		void OnClassicIndent (object sender, RoutedEventArgs e)
		{
			try {
				Preferences.User.IndentConversations = ClassicIndent.IsChecked;
				App.Current.Resources["IndentConversations"] = ClassicIndent.IsChecked;
			} catch (Exception ex) when (IsMailError (ex)) {
				ClassicIndent.IsChecked = Preferences.User.IndentConversations;
				Status.Text = $"Cannot change conversation indentation: {ex.Message}";
			}

		}

		void OnReaderConversation (object sender, RoutedEventArgs e)
		{
			try {
				if (sender == ReaderShowAll || sender == ReaderSelectedOnly)
					Preferences.User.ShowReaderConversation = sender == ReaderShowAll;
				else
					Preferences.User.ReaderNewestOnTop = sender == ReaderNewestTop;

				ApplyReaderConversation ();
			} catch (Exception ex) when (IsMailError (ex)) {
				Status.Text = $"Cannot change conversation reader: {ex.Message}";
			}
		}

		void AddViewChoice (ItemsControl menu, string label, bool selected, Action apply)
		{
			var item = new MenuItem { Header = label, ToggleType = MenuItemToggleType.Radio, IsChecked = selected };

			item.Click += async (_, _) => {
				if (selected)
					return;

				try {
					apply ();
				} catch (Exception ex) when (IsMailError (ex)) {
					if (PeopleWorkspace.IsVisible)
						await MessageBox.ShowAsync (this, $"Cannot change view: {ex.Message}", "People", MessageBoxButton.OK, MessageBoxImage.Error);
					else
						Status.Text = $"Cannot change view: {ex.Message}";
				}
			};

			menu.Items.Add (item);
		}

		void SetFolderOrder (bool alphabetical)
		{
			Preferences.User.SortFoldersAlphabetically = alphabetical;
			FolderTree.SetAlphabeticalOrder (alphabetical);
		}

		void UpdateConversationButton ()
		{
			var root = Messages.SelectedConversationRoot;

			CollapseConversation.IsEnabled = root != null;
			CollapseConversation.Content = root is { Expanded: false } ? "Expand conversation" : "Collapse conversation";
		}

		void OnCollapseConversation (object sender, RoutedEventArgs e)
		{
			Messages.ToggleSelectedConversation ();
			UpdateConversationButton ();
		}
	}
}
