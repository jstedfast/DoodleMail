// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.CompilerServices;
using System.IO;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace DoodleMail.Desktop {
	internal partial class SettingsWindow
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

			if (visible == PreferenceFooter.IsVisible)
				return;

			PreferenceFooter.IsVisible = visible;

			if (visible && SystemTheme.ClientAreaAnimation)
				_ = SlideFooterAsync ();
		}

		Task SlideFooterAsync ()
		{
			var slide = new Animation {
				Duration = TimeSpan.FromMilliseconds (160),
				Children = {
					new KeyFrame { Cue = new Cue (0), Setters = { new Setter (TranslateTransform.YProperty, 44.0) } },
					new KeyFrame { Cue = new Cue (1), Setters = { new Setter (TranslateTransform.YProperty, 0.0) } }
				}
			};

			// Avalonia animates a transform through the visual that owns it, not the transform object itself.
			return slide.RunAsync (FooterButtons);
		}

		async Task<bool> SavePreferences ()
		{
			try {
				Preferences.User.Update (p => {
					foreach (var edit in pending.Values)
						edit.Write (p);
				});
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				await MessageBox.ShowAsync (this, "Cannot save settings: " + ex.Message, "Settings", MessageBoxButton.OK, MessageBoxImage.Error);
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

		async void OnSavePreferences (object? sender, RoutedEventArgs e)
		{
			await SavePreferences ();
		}

		void OnDiscardPreferences (object? sender, RoutedEventArgs e)
		{
			DiscardPreferences ();
		}

		async Task<bool> CanLeavePage ()
		{
			if (pending.Count == 0)
				return true;

			switch (await MessageBox.ShowAsync (this, "Save your changes before leaving this page?\nChoose No to discard them, or Cancel to keep editing.",
				"Settings", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)) {
			case MessageBoxResult.Yes: return await SavePreferences ();
			case MessageBoxResult.No: DiscardPreferences (); return true;
			default: return false;
			}
		}

		async void OnClosingWindow (object? sender, WindowClosingEventArgs e)
		{
			if (removingAccount) {
				e.Cancel = true;
				return;
			}

			if (e.Cancel || closeConfirmed || pending.Count == 0)
				return;

			// The confirmation is asynchronous: cancel this close and close again once the user has decided.
			e.Cancel = true;

			if (await CanLeavePage ()) {
				closeConfirmed = true;
				Close ();
			}
		}

		void OnCategoryChanged (object? sender, SelectionChangedEventArgs e)
		{
			if (e.Source != Categories || restoring || e.RemovedItems.Count == 0)
				return;

			if (pending.Count == 0) {
				CheckDigitalIdVisibility ();
				return;
			}

			var previous = e.RemovedItems[0];
			var target = Categories.SelectedItem;

			// Stay on the current category while the asynchronous prompt is open, then move if the user allows it.
			Dispatcher.UIThread.Post (async () => {
				SelectCategory (previous);

				if (await CanLeavePage ()) {
					SelectCategory (target);
					CheckDigitalIdVisibility ();
				}
			});
		}

		void SelectCategory (object? item)
		{
			restoring = true;

			try {
				Categories.SelectedItem = item;
			} finally {
				restoring = false;
			}
		}

		void SelectSubpage (Panel panel, RadioButton page)
		{
			restoring = true;

			try {
				page.IsChecked = true;
			} finally {
				restoring = false;
			}

			selectedPages[panel] = page;
		}

		void OnSubpageCheckedChanged (object? sender, RoutedEventArgs e)
		{
			if (sender is not RadioButton { IsChecked: true, Parent: Panel panel } page || restoring)
				return;

			if (!selectedPages.TryGetValue (panel, out var previous) || previous == page || pending.Count == 0) {
				selectedPages[panel] = page;
				return;
			}

			// Keep the previous page selected while the asynchronous prompt is open.
			Dispatcher.UIThread.Post (async () => {
				SelectSubpage (panel, previous);

				if (await CanLeavePage ())
					SelectSubpage (panel, page);
			});
		}
	}
}
