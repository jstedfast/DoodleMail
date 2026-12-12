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
		/// Creates an empty dialog for the XAML loader; use the other constructor.
		/// </summary>
		public SearchOptionsWindow () : this ("", SearchSyntax.Gmail)
		{
		}

		/// <summary>
		/// Initializes options for the current search text and syntax preference.
		/// </summary>
		/// <param name="text">Editable base expression from the folder search box.</param>
		/// <param name="syntax">Dialect used for the examples and generated expression.</param>
		internal SearchOptionsWindow (string text, SearchSyntax syntax)
		{
			this.syntax = syntax;
			InitializeComponent ();

			BaseQuery.Text = text;
			var date = syntax == SearchSyntax.Outlook ? "received:06/01/2026..06/30/2026" : "after:2026/06/01 before:2026/07/01";
			Examples.Text = $"{syntax}-style examples:\nReceived in June 2026: {date}\nSubject phrase: subject:\"release notes\"\nEither sender: from:amy OR from:lee";
			Opened += (_, _) => SenderText.Focus ();
		}

		/// <summary>
		/// Gets the expression to submit when the dialog is accepted.
		/// </summary>
		/// <value>The current-folder query in the selected dialect.</value>
		internal string Query { get; private set; } = "";

		async void OnInvalidDate (object? sender, CalendarDatePickerDateValidationErrorEventArgs e)
		{
			await MessageBox.ShowAsync (this, "Enter a valid received date or choose one from the calendar.", Title ?? "", MessageBoxButton.OK, MessageBoxImage.Warning);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}

		void OnSearch (object? sender, RoutedEventArgs e)
		{
			var unit = (ComboBoxItem) SizeUnit.SelectedItem!;
			var interval = (ComboBoxItem) DateWindow.SelectedItem!;
			var options = new FolderSearchOptions (SenderText.Text ?? "", RecipientText.Text ?? "", SubjectText.Text ?? "", IncludeText.Text ?? "", ExcludeText.Text ?? "",
				Unread.IsChecked == true, Attachments.IsChecked == true, SizeText.Text ?? "", (string) unit.Content!, SizeComparison.SelectedIndex == 1,
				ReceivedDate.SelectedDate, int.Parse ((string) interval.Tag!, CultureInfo.InvariantCulture));

			if (options.Days != 0 && !options.Date.HasValue) {
				ErrorText.Text = "Choose a received date for the selected interval.";
				ReceivedDate.Focus ();
				return;
			}

			try {
				Query = FolderQuery.AddFilters (BaseQuery.Text ?? "", options, syntax);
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
