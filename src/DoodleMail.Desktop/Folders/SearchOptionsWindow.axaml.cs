// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits optional restrictions on a folder search without changing the owner until confirmed.
	/// </summary>
	/// <remarks>
	/// The dialog closes with <see langword="true"/> after <see cref="Query"/> has been built and parsed.
	/// </remarks>
	internal partial class SearchOptionsWindow : Window
	{
		readonly SearchSyntax syntax;

		/// <summary>
		/// Creates an empty search dialog for the XAML loader.
		/// </summary>
		/// <remarks>
		/// Defaults to Gmail syntax. Supply the active expression and dialect when opening the dialog for a folder.
		/// </remarks>
		public SearchOptionsWindow () : this (string.Empty, SearchSyntax.Gmail)
		{
		}

		/// <summary>
		/// Initializes options for the current search text and syntax preference.
		/// </summary>
		/// <remarks>
		/// Only the sender and list ID are copied from the seed. Multiple alternatives belong
		/// in the editable base expression rather than in separate fields that would narrow the search.
		/// </remarks>
		/// <param name="text">Editable base expression from the folder search box.</param>
		/// <param name="syntax">Dialect used for the generated expression.</param>
		/// <param name="seed">Suggested sender or mailing list from the selected messages.</param>
		internal SearchOptionsWindow (string text, SearchSyntax syntax, FolderSearchOptions? seed = null)
		{
			this.syntax = syntax;
			InitializeComponent ();

			BaseQuery.Text = text;
			SenderText.Text = seed?.From ?? string.Empty;
			ListIdText.Text = seed?.ListId ?? string.Empty;

			if (seed is { From.Length: 0, ListId.Length: 0 } && text.Length == 0)
				ErrorText.Text = "No mailing list ID or sender address was found. Enter your own search criteria.";

			Opened += (_, _) => (seed is { ListId.Length: > 0 } ? ListIdText : seed != null && text.Length != 0 ? BaseQuery : SenderText).Focus ();
		}

		/// <summary>
		/// Gets the expression to submit when the dialog is accepted.
		/// </summary>
		/// <value>The current-folder query in the selected dialect.</value>
		internal string Query { get; private set; } = string.Empty;

		async void OnInvalidDate (object? sender, CalendarDatePickerDateValidationErrorEventArgs e)
		{
			await MessageBox.ShowAsync (this, "Enter a valid received date or choose one from the calendar.", Title ?? string.Empty, MessageBoxButton.OK, MessageBoxImage.Warning);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}

		void OnSearch (object? sender, RoutedEventArgs e)
		{
			var unit = (ComboBoxItem) SizeUnit.SelectedItem!;
			var interval = (ComboBoxItem) DateWindow.SelectedItem!;
			var options = new FolderSearchOptions (SenderText.Text ?? string.Empty, RecipientText.Text ?? string.Empty, SubjectText.Text ?? string.Empty,
				IncludeText.Text ?? string.Empty, ExcludeText.Text ?? string.Empty, Unread.IsChecked == true, Attachments.IsChecked == true,
				SizeText.Text ?? string.Empty, (string) unit.Content!, SizeComparison.SelectedIndex == 1, ReceivedDate.SelectedDate,
				int.Parse ((string) interval.Tag!, CultureInfo.InvariantCulture), ListIdText.Text ?? string.Empty);

			if (options.Days != 0 && !options.Date.HasValue) {
				ErrorText.Text = "Choose a received date for the selected interval.";
				ReceivedDate.Focus ();
				return;
			}

			try {
				Query = FolderQuery.AddFilters (BaseQuery.Text ?? string.Empty, options, syntax);
				MailSearchPlan.Parse (Query.Trim (), syntax);
			} catch (UnsupportedSearchOperatorException) {
				// The folder's capabilities decide whether this native Gmail expression can run.
			} catch (FormatException ex) {
				ErrorText.Text = ex.Message;
				return;
			}

			Close (true);
		}
	}
}
