// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays the search bar's scope and lets the user change it from a compact menu.
	/// </summary>
	internal partial class SearchScopeButton : Button
	{
		/// <summary>
		/// Starts with the current folder selected.
		/// </summary>
		public SearchScopeButton ()
		{
			InitializeComponent ();
			Area = default;
		}

		/// <summary>
		/// Gets the standard button theme key for the scope selector.
		/// </summary>
		protected override Type StyleKeyOverride {
			get { return typeof (Button); }
		}

		/// <summary>
		/// Raised when the user changes the scope from the menu, not when applying Search options.
		/// </summary>
		internal event EventHandler? AreaChanged;

		/// <summary>
		/// Requests cached text counts for the displayed scope without submitting a query.
		/// </summary>
		internal event EventHandler? CoverageRequested;

		void OnCoverage (object? sender, RoutedEventArgs e)
		{
			CoverageRequested?.Invoke (this, EventArgs.Empty);
		}

		/// <summary>
		/// Restricts a virtual Inbox to its own mailboxes or all accounts.
		/// </summary>
		internal void SetUnifiedInbox (bool unified)
		{
			foreach (var item in ((MenuFlyout) Flyout!).Items.OfType<MenuItem> ()) {
				if (item.CommandParameter is SearchScope.Subfolders or SearchScope.CurrentAccount)
					item.IsVisible = !unified;
			}

			if (unified && Area.Scope is SearchScope.Subfolders or SearchScope.CurrentAccount)
				Area = Area with { Scope = SearchScope.CurrentFolder };
		}

		/// <summary>
		/// Gets or sets the displayed scope and the Junk and Trash preference for broader searches.
		/// </summary>
		internal SearchArea Area {
			get;
			set {
				field = value;

				foreach (var item in ((MenuFlyout) Flyout!).Items.OfType<MenuItem> ()) {
					if (item.CommandParameter is not SearchScope scope)
						continue;

					item.IsChecked = scope == value.Scope;
					if (item.IsChecked)
						ScopeLabel.Text = item.Header?.ToString ();
				}

				IncludeJunkAndTrash.IsEnabled = value.Scope != SearchScope.CurrentFolder;
				IncludeJunkAndTrash.IsChecked = value.IncludeJunkAndTrash;
			}
		}

		void OnSelection (object? sender, RoutedEventArgs e)
		{
			var previous = Area;
			var scope = sender is MenuItem { CommandParameter: SearchScope selected } ? selected : previous.Scope;

			Area = new SearchArea (scope, IncludeJunkAndTrash.IsChecked);

			if (Area != previous)
				AreaChanged?.Invoke (this, EventArgs.Empty);
		}
	}
}
