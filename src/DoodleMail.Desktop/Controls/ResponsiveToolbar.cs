// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Keeps a toolbar on one line, hiding labels before moving trailing actions into More.
	/// </summary>
	/// <remarks>
	/// A horizontal stack groups a split action so its arrow always stays with its primary button.
	/// The original controls remain in the window to retain their bindings and menu anchors.
	/// </remarks>
	internal sealed class ResponsiveToolbar : Panel
	{
		readonly ObservableCollection<Control> menuItems = new ObservableCollection<Control> ();
		readonly Button more;

		/// <summary>
		/// Creates the More button and builds its menu from the current actions each time it opens.
		/// </summary>
		public ResponsiveToolbar ()
		{
			// Avalonia creates the presenter before Opening, so it needs a live source up front.
			var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight, ItemsSource = menuItems };

			more = new Button {
				Theme = (ControlTheme?) App.Current.Resource ("EditorToolbarButton"),
				Content = new PathIcon { Data = (Geometry?) App.Current.Resource ("More"), Width = 16, Height = 16 },
				Width = 32, Padding = new Thickness (4), Flyout = menu
			};

			ToolTip.SetTip (more, "More");
			AutomationProperties.SetName (more, "More");

			menu.Opening += (_, _) => PopulateMenu ();
			menu.Closed += (_, _) => RestoreSubmenus ();
		}

		/// <summary>
		/// Gets or sets the horizontal gap between adjacent actions.
		/// </summary>
		public double Spacing { get; set; }

		/// <summary>
		/// Dismisses More and its submenus when their selection is no longer current.
		/// </summary>
		internal void CloseOverflow ()
		{
			more.Flyout?.Hide ();
		}

		/// <summary>
		/// Places More last in keyboard navigation order, after the declared actions.
		/// </summary>
		protected override void OnInitialized ()
		{
			base.OnInitialized ();
			Children.Add (more);
		}

		void SetCompact (bool compact)
		{
			if (Classes.Contains ("compact") == compact)
				return;

			Classes.Set ("compact", compact);

			// A label's size normally propagates up the button template over several layout passes.
			// Both measurements must see the new size in this pass.
			foreach (var label in this.GetVisualDescendants ().OfType<TextBlock> ()) {
				if (!label.Classes.Contains ("toolbarLabel"))
					continue;

				for (var parent = label.GetVisualParent () as Control; parent != null && parent != this; parent = parent.GetVisualParent () as Control)
					parent.InvalidateMeasure ();
			}
		}

		Size MeasureActions (Size availableSize)
		{
			var constraint = new Size (double.PositiveInfinity, availableSize.Height);
			double width = 0, height = 0;

			foreach (var child in Children) {
				if (child == more || !child.IsVisible)
					continue;

				child.Measure (constraint);
				width += child.DesiredSize.Width + (width > 0 ? Spacing : 0);
				height = Math.Max (height, child.DesiredSize.Height);
			}

			return new Size (width, height);
		}

		/// <summary>
		/// Measures visible actions at their natural widths and retries without labels if needed.
		/// </summary>
		/// <param name="availableSize">Space available inside the toolbar surface.</param>
		/// <returns>The width of the row and the height of its tallest control.</returns>
		protected override Size MeasureOverride (Size availableSize)
		{
			SetCompact (false);

			var size = MeasureActions (availableSize);

			if (size.Width > availableSize.Width) {
				SetCompact (true);
				size = MeasureActions (availableSize);
			}

			more.IsVisible = size.Width > availableSize.Width;
			more.Measure (availableSize);

			return new Size (Math.Min (size.Width, availableSize.Width), Math.Max (size.Height, more.DesiredSize.Height));
		}

		int FirstOverflow (double width)
		{
			int end = 0;

			for (int i = 0; i < Children.Count; i++) {
				var child = Children[i];

				if (child == more || !child.IsVisible)
					continue;

				width -= child.DesiredSize.Width + Spacing;

				if (width < 0)
					break;

				if (!child.Classes.Contains ("ActionDivider"))
					end = i + 1;
			}

			return end;
		}

		/// <summary>
		/// Fits complete actions in order, reserving room for More only when needed.
		/// </summary>
		/// <param name="finalSize">The allocated toolbar size.</param>
		/// <returns>The allocated size of the single row.</returns>
		protected override Size ArrangeOverride (Size finalSize)
		{
			int overflow = more.IsVisible ? FirstOverflow (finalSize.Width - more.DesiredSize.Width) : Children.Count;
			double x = 0;

			for (int i = 0; i < Children.Count; i++) {
				var child = Children[i];

				if (child == more)
					continue;

				child.Classes.Set ("overflowed", child.IsVisible && i >= overflow);

				if (!child.IsVisible)
					continue;

				child.Arrange (new Rect (x, 0, i < overflow ? child.DesiredSize.Width : 0, finalSize.Height));

				if (i < overflow)
					x += child.DesiredSize.Width + Spacing;
			}

			more.Arrange (new Rect (x, 0, more.DesiredSize.Width, finalSize.Height));

			return finalSize;
		}

		void PopulateMenu ()
		{
			bool divider = false;

			foreach (var child in Children) {
				if (!child.IsVisible || !child.Classes.Contains ("overflowed"))
					continue;

				if (child.Classes.Contains ("ActionDivider")) {
					divider = menuItems.Count > 0;
					continue;
				}

				if (divider) {
					menuItems.Add (new Separator ());
					divider = false;
				}

				if (child is StackPanel { Children: [Button primary, Button options] })
					AddAction (primary, options);
				else
					AddAction (child);
			}
		}

		// Menu items can have only one logical parent. Keep the original handlers, checked
		// states and palette styles by lending the entries to More until the flyout closes.
		static void MoveMenuItems (ItemCollection source, ItemCollection destination)
		{
			var items = source.ToArray ();

			source.Clear ();

			foreach (var item in items)
				destination.Add (item);
		}

		static void MoveStyles (Control source, Control destination)
		{
			var styles = source.Styles.ToArray ();

			source.Styles.Clear ();
			destination.Styles.AddRange (styles);
		}

		void RestoreSubmenus ()
		{
			foreach (var item in menuItems.OfType<MenuItem> ()) {
				if (item.Tag is ContextMenu menu) {
					if (menu is PasteOptionsMenu)
						item.Items.RemoveAt (0);

					MoveMenuItems (item.Items, menu.Items);
					MoveStyles (item, menu);
				} else if (item.Tag is MenuFlyout flyout) {
					MoveMenuItems (item.Items, flyout.Items);
				}
			}

			menuItems.Clear ();
		}

		static Control? MenuIcon (Control action)
		{
			if (action.Tag is Geometry geometry)
				return new PathIcon { Data = geometry, Width = 16, Height = 16 };

			if (action is not ContentControl { Content: Control glyph })
				return null;

			// The glyph precedes any label or dropdown arrow. Draw it without reparenting it.
			if (glyph is StackPanel panel)
				glyph = panel.Children[0];

			return new Border {
				Width = 16, Height = 16,
				Background = new VisualBrush (glyph) { Stretch = Stretch.Uniform }
			};
		}

		void AddAction (Control action, Button? options = null)
		{
			var source = options ?? action;
			var flyout = source is SplitButton split ? split.Flyout : (source as Button)?.Flyout;
			var item = new MenuItem { Header = AutomationProperties.GetName (action), Icon = MenuIcon (action) };

			item[!IsEnabledProperty] = action[!IsEffectivelyEnabledProperty];

			// The table grid needs its own template and keyboard navigation.
			if (source.ContextMenu is { } submenu and not TablePickerMenu) {
				item.Tag = submenu;
				item.ItemsPanel = submenu.ItemsPanel;
				MoveStyles (submenu, item);
				MoveMenuItems (submenu.Items, item.Items);

				if (submenu is ToolbarMenu dynamicMenu) {
					dynamicMenu.Prepare (item);
				} else if (submenu is PasteOptionsMenu paste) {
					var primary = new MenuItem { Header = item.Header };

					primary.Click += (_, _) => Dispatcher.UIThread.Post (() => InvokeAction (action));
					item.Items.Insert (0, primary);
					paste.Target = TopLevel.GetTopLevel (this)?.FocusManager?.GetFocusedElement ();
					item.SubmenuOpened += paste.OnPasteOpened;
				}
			} else if (flyout is MenuFlyout menu) {
				item.Tag = menu;
				MoveMenuItems (menu.Items, item.Items);
			} else if (action is ComboBox picker) {
				foreach (var value in picker.Items) {
					var choice = new MenuItem {
						Header = value, ToggleType = MenuItemToggleType.Radio,
						IsChecked = Equals (picker.SelectedItem, value)
					};

					choice.Click += (_, _) => picker.SelectedItem = value;
					item.Items.Add (choice);
				}
			} else {
				if (action is ToggleButton toggle) {
					item.ToggleType = MenuItemToggleType.CheckBox;
					item.IsChecked = toggle.IsChecked == true;
				}

				// Allow More to close before a command opens its own menu or dialog.
				item.Click += (_, _) => Dispatcher.UIThread.Post (() => InvokeAction (action));
			}

			menuItems.Add (item);
		}

		void InvokeAction (Control action)
		{
			if (!action.IsEffectivelyEnabled || !action.IsEffectivelyVisible)
				return;

			if (action is Button button) {
				if (button is ToggleButton toggle)
					toggle.IsChecked = toggle.IsChecked != true;

				button.Flyout?.ShowAt (more);
				button.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
			}
		}
	}
}
