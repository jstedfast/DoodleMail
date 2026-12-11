// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.CompilerServices;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DoodleMail.Desktop {
	public partial class SettingsWindow
	{
		sealed record PendingEdit (Action<Preferences> Write, Action Restore, Action? Applied);

		readonly Dictionary<Panel, RadioButton> selectedPages = [];
		readonly Dictionary<string, PendingEdit> pending = [];
		bool restoring;
		bool savedBelow;

		void Edit<T> (T saved, T value, Action<Preferences, T> write, Action<T> restore, Action<T>? applied = null,
			[CallerMemberName] string key = "")
		{
			if (restoring)
				return;

			if (EqualityComparer<T>.Default.Equals (saved, value))
				pending.Remove (key);
			else
				pending[key] = new PendingEdit (p => write (p, value), () => restore (saved), applied == null ? null : () => applied (value));

			UpdateFooter ();
		}

		void UpdateFooter ()
		{
			bool visible = pending.Count != 0;

			if (visible == (PreferenceFooter.Visibility == Visibility.Visible))
				return;

			PreferenceFooter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

			if (visible && SystemParameters.ClientAreaAnimation)
				FooterSlide.BeginAnimation (TranslateTransform.YProperty, new DoubleAnimation (44, 0, TimeSpan.FromMilliseconds (160)));
		}

		bool SavePreferences ()
		{
			try {
				Preferences.User.Update (p => {
					foreach (var edit in pending.Values)
						edit.Write (p);
				});
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				MessageBox.Show (this, "Cannot save settings: " + ex.Message, "Settings", MessageBoxButton.OK, MessageBoxImage.Error);
				return false;
			}

			foreach (var edit in pending.Values)
				edit.Applied?.Invoke ();

			pending.Clear ();
			UpdateFooter ();
			return true;
		}

		void DiscardPreferences ()
		{
			restoring = true;

			try {
				foreach (var edit in pending.Values)
					edit.Restore ();
			} finally {
				restoring = false;
			}

			pending.Clear ();
			UpdateQuickActionAvailability ();
			UpdateFooter ();
		}

		void OnSavePreferences (object sender, RoutedEventArgs e)
		{
			SavePreferences ();
		}

		void OnDiscardPreferences (object sender, RoutedEventArgs e)
		{
			DiscardPreferences ();
		}

		bool CanLeavePage ()
		{
			if (pending.Count == 0)
				return true;

			switch (MessageBox.Show (this, "Save your changes before leaving this page?\nChoose No to discard them, or Cancel to keep editing.",
				"Settings", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)) {
			case MessageBoxResult.Yes: return SavePreferences ();
			case MessageBoxResult.No: DiscardPreferences (); return true;
			default: return false;
			}
		}

		void OnCategoryChanged (object sender, SelectionChangedEventArgs e)
		{
			if (e.OriginalSource == Categories && !restoring && e.RemovedItems.Count != 0 && !CanLeavePage ()) {
				restoring = true;
				Categories.SelectedItem = e.RemovedItems[0];
				restoring = false;
			}
		}

		void OnSubpageUnchecked (object sender, RoutedEventArgs e)
		{
			if (!restoring && sender is RadioButton { Parent: Panel panel } page)
				selectedPages[panel] = page;
		}

		void OnSubpageChecked (object sender, RoutedEventArgs e)
		{
			if (sender is not RadioButton { Parent: Panel panel } page || restoring)
				return;

			if (selectedPages.TryGetValue (panel, out var previous) && previous != page && !CanLeavePage ()) {
				restoring = true;
				previous.IsChecked = true;
				restoring = false;
			} else {
				selectedPages[panel] = page;
			}
		}
	}
}
