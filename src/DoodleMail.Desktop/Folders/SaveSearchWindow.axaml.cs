// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Names a validated search and persists its definition without running it.
	/// </summary>
	internal partial class SaveSearchWindow : Window
	{
		/// <summary>
		/// Gets whether the named search should also appear in the folder tree.
		/// </summary>
		internal bool Pinned {
			get { return PinSearch.IsChecked == true; }
		}

		/// <summary>
		/// Initializes the name editor for the XAML loader.
		/// </summary>
		public SaveSearchWindow ()
		{
			InitializeComponent ();

			Opened += (_, _) => SearchName.Focus ();
			CancelButton.Click += (_, _) => Close (false);
			SearchName.TextChanged += (_, _) => {
				ErrorText.Text = string.Empty;
				SaveButton.IsEnabled = !string.IsNullOrWhiteSpace (SearchName.Text);
			};
		}

		/// <summary>
		/// Shows the captured scope and query and keeps the editor open if the name or settings write fails.
		/// </summary>
		/// <param name="search">The unnamed definition, including the original mailbox identity.</param>
		/// <param name="scope">Human-readable folder or account description.</param>
		internal SaveSearchWindow (SavedSearch search, string scope) : this ()
		{
			ScopeLabel.Text = scope;
			Expression.Text = search.Text;
			SaveButton.Click += (_, _) => {
				try {
					Preferences.User.AddSavedSearch (search with { Name = SearchName.Text ?? string.Empty, Pinned = Pinned });
					Close (true);
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) {
					ErrorText.Text = ex.Message;
					SearchName.Focus ();
				}
			};
		}
	}
}
