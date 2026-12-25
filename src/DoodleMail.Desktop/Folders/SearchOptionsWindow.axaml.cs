// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia;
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
		readonly SearchValueLookup? lookup;
		readonly IReadOnlyList<SavedSearch> searches;
		readonly SearchSyntax syntax;
		readonly bool remoteFolder;
		RuleGroup? rules;
		(string Original, string Remaining, string Rules)? imported;

		/// <summary>
		/// Creates an empty search dialog for the XAML loader.
		/// </summary>
		/// <remarks>
		/// Defaults to Gmail syntax. Supply the active expression and dialect when opening the dialog for a folder.
		/// </remarks>
		public SearchOptionsWindow () : this (string.Empty, SearchSyntax.Gmail, false, default)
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
		/// <param name="remoteFolder">Whether the selected folder belongs to an IMAP account.</param>
		/// <param name="area">The initial search scope and special-folder preference.</param>
		/// <param name="seed">Suggested sender or mailing list from the selected messages.</param>
		/// <param name="lookup">Provides cached address and mailing list suggestions for the chosen scope.</param>
		/// <param name="searches">Saved definitions for choosing and validating query: references.</param>
		/// <param name="unified">Whether the selected folder spans Inboxes rather than a single account.</param>
		internal SearchOptionsWindow (string text, SearchSyntax syntax, bool remoteFolder, SearchArea area, FolderSearchOptions? seed = null,
			SearchValueLookup? lookup = null, IReadOnlyList<SavedSearch>? searches = null, bool unified = false)
		{
			this.syntax = syntax;
			this.remoteFolder = remoteFolder;
			this.lookup = lookup;
			this.searches = searches ?? [];

			InitializeComponent ();

			if (unified) {
				foreach (var item in ScopePicker.Items.OfType<ComboBoxItem> ()) {
					if (item.Tag is SearchScope.Subfolders or SearchScope.CurrentAccount)
						item.IsEnabled = false;
				}
			}

			Area = area;
			ScopePicker.SelectedValue = area.Scope;
			IncludeJunkAndTrash.IsChecked = area.IncludeJunkAndTrash;
			IncludeJunkAndTrash.IsEnabled = area.Scope != SearchScope.CurrentFolder;
			ScopePicker.SelectionChanged += OnScopeChanged;
			IncludeJunkAndTrash.IsCheckedChanged += OnScopeChanged;

			QueryLabel.Content = $"{syntax} query";
			BaseQuery.Text = text;
			SenderText.Text = seed?.From ?? string.Empty;
			ListIdText.Text = seed?.ListId ?? string.Empty;

			foreach (var field in new[] { BaseQuery, SenderText, RecipientText, SubjectText, IncludeText, ExcludeText, SizeText, ListIdText })
				field.PropertyChanged += OnTextChanged;

			WatchSearchValue (SenderText, () => SearchValueKind.Address);
			WatchSearchValue (RecipientText, () => SearchValueKind.Address);
			WatchSearchValue (ListIdText, () => SearchValueKind.ListId);

			ValuePopup.Accepted += (editor, suggestion) => {
				editor.SelectAll ();
				editor.SelectedText = suggestion.Text;
				editor.CaretIndex = suggestion.Text.Length;
				ValuePopup.Dismiss ();
			};

			Deactivated += (_, _) => ValuePopup.Dismiss ();

			Preview.PropertyChanged += (_, e) => {
				if (!Preview.IsReadOnly && e.Property == TextBox.TextProperty)
					UpdatePreview ();
			};

			foreach (var choice in new[] { SizeComparison, SizeUnit, DateWindow })
				choice.SelectionChanged += (_, _) => UpdatePreview ();

			ReceivedDate.SelectedDateChanged += (_, _) => UpdatePreview ();
			Unread.IsCheckedChanged += (_, _) => UpdatePreview ();
			Attachments.IsCheckedChanged += (_, _) => UpdatePreview ();
			UpdatePreview ();

			if (seed is { From.Length: 0, ListId.Length: 0 } && text.Length == 0)
				ErrorText.Text = "No mailing list ID or sender address was found. Enter your own search criteria.";

			Opened += (_, _) => (seed is { ListId.Length: > 0 } ? ListIdText : seed != null && text.Length != 0 ? BaseQuery : SenderText).Focus ();
		}

		/// <summary>
		/// Gets the expression to submit when the dialog is accepted.
		/// </summary>
		/// <value>The query for the selected scope and dialect.</value>
		internal string Query { get; private set; } = string.Empty;

		/// <summary>
		/// Gets the pending scope to apply with the query only when the dialog is accepted.
		/// </summary>
		internal SearchArea Area { get; private set; }

		/// <summary>
		/// Requests a name for the current valid preview without submitting or closing the dialog.
		/// </summary>
		internal event Action<string, SearchArea>? SaveRequested;

		bool AllowsRemote {
			get { return Area.CanSearchRemote (remoteFolder); }
		}

		void OnScopeChanged (object? sender, RoutedEventArgs e)
		{
			if (ScopePicker.SelectedValue is not SearchScope scope)
				return;

			var previous = AllowsRemote;

			ValuePopup.Dismiss ();
			Area = new SearchArea (scope, IncludeJunkAndTrash.IsChecked == true);
			IncludeJunkAndTrash.IsEnabled = scope != SearchScope.CurrentFolder;

			if (AllowsRemote != previous)
				rules?.UpdateScope ();

			UpdatePreview ();
		}

		void WatchSearchValue (TextBox editor, Func<SearchValueKind> getKind)
		{
			editor.AddHandler (KeyDownEvent, (_, e) => ValuePopup.HandleKey (e), RoutingStrategies.Tunnel);
			editor.LostFocus += (_, _) => ValuePopup.Dismiss ();
			editor.PropertyChanged += async (_, e) => {
				if (e.Property != TextBox.TextProperty || !editor.IsFocused || lookup == null)
					return;

				var kind = getKind ();
				var prefix = editor.Text?.Trim ();

				if (!string.IsNullOrEmpty (prefix) && kind is SearchValueKind.Address or SearchValueKind.ListId or SearchValueKind.MessageId
					or SearchValueKind.Account or SearchValueKind.Folder)
					await ValuePopup.SuggestValuesAsync (editor, Area, new SearchValueRequest (0, null, prefix, kind), lookup);
				else
					ValuePopup.Dismiss ();
			};
		}

		async void OnInvalidDate (object? sender, CalendarDatePickerDateValidationErrorEventArgs e)
		{
			await MessageBox.ShowAsync (this, "Enter a valid received date or choose one from the calendar.", Title ?? string.Empty, MessageBoxButton.OK, MessageBoxImage.Warning);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}

		void OnSwitchOptions (object? sender, RoutedEventArgs e)
		{
			if (rules == null) {
				var text = BaseQuery.Text ?? string.Empty;
				var (remaining, group) = FolderQuery.SplitRules (text, syntax, AllowsRemote);

				rules = new RuleGroup (this, null, group);
				AdvancedOptions.Content = rules;

				if (group != null) {
					string? missingField = null;

					imported = (text, remaining, rules.Expression (ref missingField));
					BaseQuery.Text = remaining;
				}
			}

			AdvancedOptions.IsVisible = !AdvancedOptions.IsVisible;
			BasicOptions.IsVisible = !AdvancedOptions.IsVisible;
			SwitchOptions.Content = AdvancedOptions.IsVisible ? "Basic options" : "Advanced options";
			UpdatePreview ();
		}

		string BuildBasicQuery ()
		{
			var unit = (ComboBoxItem) SizeUnit.SelectedItem!;
			var interval = (ComboBoxItem) DateWindow.SelectedItem!;
			var options = new FolderSearchOptions (SenderText.Text ?? string.Empty, RecipientText.Text ?? string.Empty, SubjectText.Text ?? string.Empty,
				IncludeText.Text ?? string.Empty, ExcludeText.Text ?? string.Empty, Unread.IsChecked == true, Attachments.IsChecked == true,
				SizeText.Text ?? string.Empty, (string) unit.Content!, SizeComparison.SelectedIndex == 1, ReceivedDate.SelectedDate,
				int.Parse ((string) interval.Tag!, CultureInfo.InvariantCulture), ListIdText.Text ?? string.Empty);

			if (options.Days != 0 && !options.Date.HasValue)
				throw new FormatException ("Choose a received date for the selected interval.");

			return FolderQuery.AddFilters (BaseQuery.Text ?? string.Empty, options, syntax, searches: searches);
		}

		string BuildAdvancedQuery (string advanced)
		{
			var text = BaseQuery.Text ?? string.Empty;

			if (imported is { } source && source.Remaining == text) {
				// Opening the editor alone must not rewrite aliases, quoting or native Gmail syntax.
				if (source.Rules == advanced)
					return source.Original;

				// The remainder already consists of independent operands. Don't wrap it again on each edit.
				return text.Length == 0 ? advanced : advanced.Length == 0 ? text : text + " " + advanced;
			}

			return FolderQuery.AddFilters (text, new FolderSearchOptions (), syntax, advanced, searches);
		}

		void OnTextChanged (object? sender, AvaloniaPropertyChangedEventArgs e)
		{
			if (e.Property == TextBox.TextProperty && Preview.IsReadOnly)
				UpdatePreview ();
		}

		void OnEditQuery (object? sender, RoutedEventArgs e)
		{
			Preview.IsReadOnly = !Preview.IsReadOnly;
			Form.IsEnabled = Preview.IsReadOnly;
			UpdatePreview ();

			if (!Preview.IsReadOnly)
				Preview.Focus ();
		}

		void UpdatePreview ()
		{
			string? expression = null;
			string? missingField = null;

			OptionsHint.Text = AdvancedOptions.IsVisible ? "Only the current query and advanced rules apply." :
				"Only the current query and basic filters apply.";

			try {
				if (!Preview.IsReadOnly)
					expression = Preview.Text ?? string.Empty;
				else if (AdvancedOptions.IsVisible && rules != null)
					expression = BuildAdvancedQuery (rules.Expression (ref missingField));
				else
					expression = BuildBasicQuery ();

				var query = FolderQuery.Parse (expression.Trim (), MailSortField.Date, false, FolderFilter.All, syntax, AllowsRemote, searches);

				ErrorText.Text = missingField != null ? $"Enter a value for {missingField} or remove the condition." :
					query.Unsupported != null ? "This search requires an online Gmail folder." :
					query.Plan?.RequiresFuzzy == true ? "This search requires an IMAP server with SEARCH=FUZZY." : string.Empty;
				SearchButton.IsEnabled = missingField == null;
			} catch (FormatException ex) {
				ErrorText.Text = ex.Message;
				SearchButton.IsEnabled = false;
			}

			if (Preview.IsReadOnly)
				Preview.Text = expression ?? string.Empty;

			EditQuery.IsEnabled = expression != null && missingField == null;
			SaveSearchButton.IsEnabled = SearchButton.IsEnabled && !string.IsNullOrWhiteSpace (expression);
		}

		void OnSaveSearch (object? sender, RoutedEventArgs e)
		{
			UpdatePreview ();

			if (SaveSearchButton.IsEnabled && Preview.Text is { } text)
				SaveRequested?.Invoke (text.Trim (), Area);
		}

		void OnSearch (object? sender, RoutedEventArgs e)
		{
			UpdatePreview ();

			if (!SearchButton.IsEnabled)
				return;

			Query = Preview.Text ?? string.Empty;
			Close (true);
		}
	}
}
