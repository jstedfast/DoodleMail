// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Desktop {
	internal partial class SettingsWindow
	{
		readonly TranslateTransform accountGhostOffset = new TranslateTransform ();
		IPointer? accountPointer;
		Point accountPress, accountGrab;

		/// <summary>
		/// Raised after a move is saved, with all account identifiers in display order.
		/// </summary>
		internal event Action<Guid[]>? AccountOrderChanged;

		void OnAccountPress (object? sender, PointerPressedEventArgs e)
		{
			if (sender is not Border { DataContext: AccountRow row } handle || accountPointer != null ||
				!e.GetCurrentPoint (handle).Properties.IsLeftButtonPressed || AccountsList.ContainerFromItem (row) is not { } container)
				return;

			handle.Focus ();
			accountPress = e.GetPosition (AccountScroll);
			accountGrab = e.GetPosition (container);
			accountPointer = e.Pointer;
			accountPointer.Capture (handle);
			e.Handled = true;
		}

		void OnAccountCaptureLost (object? sender, PointerCaptureLostEventArgs e)
		{
			if (accountPointer == e.Pointer) {
				accountPointer = null;
				AccountGhost.IsVisible = false;
				AccountGhostRow.Background = null;
				AccountDropLine.IsVisible = false;
			}
		}

		int AccountDropIndex (PointerEventArgs e, int from, out double line)
		{
			var point = e.GetPosition (AccountScroll);

			line = 0;

			if (AccountScroll.Bounds.Height < AccountDropLine.Height || !new Rect (AccountScroll.Bounds.Size).Contains (point))
				return -1;

			for (int i = 0; i < AccountsList.ItemCount; i++) {
				if (AccountsList.ContainerFromIndex (i) is not { } row || row.TranslatePoint (default, AccountScroll) is not Point origin)
					return -1;

				if (point.Y < origin.Y + row.Bounds.Height / 2) {
					line = origin.Y;
					return i > from ? i - 1 : i;
				}

				line = origin.Y + row.Bounds.Height;
			}

			return AccountsList.ItemCount - 1;
		}

		void OnAccountMove (object? sender, PointerEventArgs e)
		{
			if (accountPointer != e.Pointer || sender is not Border { DataContext: AccountRow row })
				return;

			var point = e.GetPosition (AccountScroll);
			int from = AccountsList.Items.IndexOf (row);

			if (!AccountGhost.IsVisible) {
				var delta = point - accountPress;
				var threshold = this.GetPlatformSettings ()!.GetTapSize (e.Pointer.Type);

				if (Math.Abs (delta.X) < threshold.Width && Math.Abs (delta.Y) < threshold.Height)
					return;

				if (AccountsList.ContainerFromIndex (from) is not { } container)
					return;

				AccountGhost.Width = container.Bounds.Width;
				AccountGhost.Height = container.Bounds.Height;
				AccountGhostRow.Background = new VisualBrush (container);
				AccountGhost.RenderTransform = accountGhostOffset;
				AccountGhost.IsVisible = true;
			}

			accountGhostOffset.X = point.X - accountGrab.X;
			accountGhostOffset.Y = point.Y - accountGrab.Y;

			int to = AccountDropIndex (e, from, out double line);

			if (to >= 0 && point.Y < 16)
				AccountScroll.LineUp ();
			else if (to >= 0 && point.Y > AccountScroll.Bounds.Height - 16)
				AccountScroll.LineDown ();

			AccountDropLine.IsVisible = to >= 0 && to != from;

			if (AccountDropLine.IsVisible) {
				double height = AccountDropLine.Height;

				AccountDropLine.RenderTransform = new TranslateTransform (0, Math.Clamp (line - height / 2, 0, AccountScroll.Bounds.Height - height));
			}

			e.Handled = true;
		}

		void OnAccountRelease (object? sender, PointerReleasedEventArgs e)
		{
			if (accountPointer != e.Pointer || sender is not Border { DataContext: AccountRow row })
				return;

			int from = AccountsList.Items.IndexOf (row);
			int to = AccountGhost.IsVisible ? AccountDropIndex (e, from, out _) : -1;

			e.Pointer.Capture (null);
			e.Handled = true;
			MoveAccount (from, to);
		}

		void OnAccountKey (object? sender, KeyEventArgs e)
		{
			if (accountPointer != null) {
				if (e.Key == Key.Escape) {
					accountPointer.Capture (null);
					e.Handled = true;
				}
				return;
			}

			if (sender is not Border { DataContext: AccountRow row } || e.Key is not (Key.Up or Key.Down))
				return;

			int from = AccountsList.Items.IndexOf (row);

			e.Handled = true;
			MoveAccount (from, from + (e.Key == Key.Up ? -1 : 1));
		}

		async void MoveAccount (int from, int to)
		{
			if (from < 0 || to < 0 || to >= AccountsList.ItemCount || from == to)
				return;

			var rows = AccountsList.Items.Cast<AccountRow> ().ToList ();
			var moved = rows[from];

			rows.RemoveAt (from);
			rows.Insert (to, moved);

			var order = rows.Select (row => row.Account.Id).ToArray ();

			try {
				book.SetAccountOrder (order);
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException) {
				await MessageBox.ShowAsync (this, ex.Message, "Cannot save account order", MessageBoxButton.OK, MessageBoxImage.Error);
				return;
			}

			AccountsList.ItemsSource = rows;
			AccountOrderChanged?.Invoke (order);
			Dispatcher.UIThread.Post (() => {
				var container = AccountsList.ContainerFromIndex (to);

				container?.GetVisualDescendants ().OfType<Border> ().FirstOrDefault (item => item.Name == "AccountHandle")?.Focus ();
			}, DispatcherPriority.Loaded);
		}
	}
}
