// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Previews CSV columns and lets the user assign each one a contact field or skip it.
	/// </summary>
	/// <remarks>
	/// The user must select at least one field and cannot assign two columns to the same field.
	/// After confirmation, the caller uses <see cref="Mapping"/> to import the captured rows.
	/// </remarks>
	internal partial class CsvMappingWindow : Window
	{
		readonly List<ComboBox> choices = [];

		/// <summary>
		/// Creates the empty mapping window for the XAML previewer.
		/// </summary>
		/// <remarks>
		/// No columns are available and the user cannot continue until a mapping is supplied.
		/// </remarks>
		public CsvMappingWindow ()
		{
			InitializeComponent ();
			UpdateHint ();
		}

		/// <summary>
		/// Preselects recognized headers and displays a sample from the captured file.
		/// </summary>
		/// <remarks>
		/// Unrecognized columns initially remain unassigned. Samples are shortened for display
		/// without changing the values that will be imported.
		/// </remarks>
		/// <param name="csv">The captured import whose headers and sample values define the preview.</param>
		internal CsvMappingWindow (OutlookCsvImport csv) : this ()
		{
			string[] options = ["Skip column", .. OutlookCsvImport.Fields];

			for (int i = 0; i < csv.Headers.Count; i++) {
				var name = string.IsNullOrWhiteSpace (csv.Headers[i]) ? $"Column {i + 1}" : csv.Headers[i];
				var row = new Grid { ColumnDefinitions = new ColumnDefinitions ("*,210"), ColumnSpacing = 10 };
				var label = new StackPanel ();
				var sample = csv.Sample[i];
				var choice = new ComboBox { ItemsSource = options, HorizontalAlignment = HorizontalAlignment.Stretch,
					SelectedIndex = Math.Max (0, Array.IndexOf (options, OutlookCsvImport.SuggestField (name))) };

				label.Children.Add (new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
				label.Children.Add (new TextBlock { Text = sample[..Math.Min (120, sample.Length)].ReplaceLineEndings (" "), Opacity = 0.7,
					TextTrimming = TextTrimming.CharacterEllipsis });
				AutomationProperties.SetName (choice, $"Contact field for {name}");
				Grid.SetColumn (choice, 1);
				row.Children.Add (label);
				row.Children.Add (choice);
				Rows.Children.Add (row);
				choices.Add (choice);
				choice.SelectionChanged += (_, _) => UpdateHint ();
			}

			UpdateHint ();
		}

		/// <summary>
		/// Gets the selected destinations in source column order; null means skip.
		/// </summary>
		/// <value>A snapshot containing the selected field name or <see langword="null"/> for each source column.</value>
		internal string?[] Mapping => choices.Select (choice => choice.SelectedIndex > 0 ? choice.SelectedItem as string : null).ToArray ();

		void UpdateHint ()
		{
			var selected = Mapping.OfType<string> ().ToArray ();
			var duplicate = selected.GroupBy (name => name).FirstOrDefault (group => group.Count () > 1);

			Hint.Text = duplicate != null ? $"More than one column maps to {duplicate.Key}. Choose a different field or skip a column." :
				selected.Length == 0 ? "Choose at least one contact field." : $"{selected.Length} of {choices.Count} columns will be imported.";
			ContinueButton.IsEnabled = selected.Length > 0 && duplicate == null;
		}

		void OnContinue (object? sender, RoutedEventArgs e) => Close (true);

		void OnCancel (object? sender, RoutedEventArgs e) => Close (false);
	}
}
