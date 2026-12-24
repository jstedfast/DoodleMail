// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	internal partial class SearchOptionsWindow
	{
		static Button RemoveButton (string label)
		{
			var icon = new PathIcon { Data = (Geometry?) App.Current.Resource ("Delete"), Width = 16, Height = 16 };
			var button = new Button { Content = icon, Width = 32, Padding = new Thickness (4), Background = Brushes.Transparent };

			AutomationProperties.SetName (button, label);
			ToolTip.SetTip (button, label);
			return button;
		}

		sealed class RuleGroup : StackPanel
		{
			readonly SearchOptionsWindow dialog;
			readonly StackPanel rows = new StackPanel { Spacing = 6 };
			readonly ComboBox match = new ComboBox { ItemsSource = new[] { "Match all", "Match any" }, SelectedIndex = 0 };
			readonly CheckBox negate = new CheckBox { Content = "Negate group" };

			/// <summary>
			/// Creates a group whose conditions are independent of the simple form. Only nested groups can be removed.
			/// </summary>
			internal RuleGroup (SearchOptionsWindow dialog, RuleGroup? parent, MailSearchExpression? initial = null)
			{
				var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
				var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
				var add = new Button { Classes = { "MailAction", "add-condition" }, Content = "Add condition" };
				var group = new Button { Classes = { "MailAction", "add-group" }, Content = "Add group" };

				this.dialog = dialog;
				Spacing = 6;

				if (initial != null) {
					match.SelectedIndex = initial.MatchAny ? 1 : 0;
					negate.IsChecked = initial.Negated;

					foreach (var operand in initial.Operands)
						AddOperand (operand);
				}

				AutomationProperties.SetName (match, "Match conditions in this group");
				match.SelectionChanged += (_, _) => dialog.UpdatePreview ();
				negate.IsCheckedChanged += (_, _) => dialog.UpdatePreview ();
				header.Children.Add (match);
				header.Children.Add (negate);

				if (parent != null) {
					var remove = RemoveButton ("Remove group");

					Margin = new Thickness (16, 4, 0, 4);
					remove.Click += (_, _) => parent.Remove (this);
					header.Children.Add (remove);
				}

				add.Click += (_, _) => AddCondition ();
				group.Click += (_, _) => {
					var child = new RuleGroup (dialog, this);

					rows.Children.Add (child);
					child.AddCondition ();
				};

				buttons.Children.Add (add);
				buttons.Children.Add (group);
				Children.Add (header);
				Children.Add (rows);
				Children.Add (buttons);
			}

			void AddOperand (MailSearchExpression operand)
			{
				if (operand.Operands.Count > 0) {
					rows.Children.Add (new RuleGroup (dialog, this, operand));
				} else if (operand.Negated && operand.Field?.ValueKind == SearchValueKind.SizeComparison) {
					// NOT greater-than includes equality, so it cannot be replaced with less-than.
					var group = new MailSearchExpression (operand.Text, null, null, true, false, [operand with { Negated = false }]);

					rows.Children.Add (new RuleGroup (dialog, this, group));
				} else {
					rows.Children.Add (new RuleCondition (dialog, this, operand));
				}
			}

			void AddCondition ()
			{
				var condition = new RuleCondition (dialog, this);

				rows.Children.Add (condition);
				dialog.UpdatePreview ();
				Dispatcher.UIThread.Post (() => condition.BringIntoView ());
			}

			/// <summary>
			/// Refreshes the available fields and values in every nested group without rebuilding the rules.
			/// </summary>
			internal void UpdateScope ()
			{
				foreach (var row in rows.Children) {
					if (row is RuleGroup group)
						group.UpdateScope ();
					else
						((RuleCondition) row).UpdateScope ();
				}
			}

			/// <summary>
			/// Removes one condition or a whole nested group and recomputes the displayed expression.
			/// </summary>
			internal void Remove (Control row)
			{
				rows.Children.Remove (row);
				dialog.UpdatePreview ();
			}

			/// <summary>
			/// Formats completed rows in display order, retaining subgroup boundaries and negation.
			/// </summary>
			/// <param name="missingField">The first field still awaiting a value, or null if none has been found.</param>
			internal string Expression (ref string? missingField)
			{
				var operands = new List<string> (rows.Children.Count);

				foreach (var row in rows.Children) {
					var text = row is RuleGroup group ? group.Expression (ref missingField) : ((RuleCondition) row).Expression (ref missingField);

					operands.Add (text);
				}

				return FolderQuery.Group (operands, match.SelectedIndex == 1, negate.IsChecked == true, dialog.syntax);
			}
		}

		sealed class RuleCondition : Grid
		{
			readonly SearchOptionsWindow dialog;
			readonly ComboBox field = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
			readonly ComboBox comparison = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
			readonly ComboBox choices = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
			readonly TextBox input = new TextBox ();
			MailSearchOperator?[] fields = [];
			bool updatingScope;

			/// <summary>
			/// Creates a field, comparison and value row for the selected dialect and folder scope.
			/// </summary>
			internal RuleCondition (SearchOptionsWindow dialog, RuleGroup parent, MailSearchExpression? initial = null)
			{
				var remove = RemoveButton ("Remove condition");

				this.dialog = dialog;
				ColumnDefinitions = new ColumnDefinitions ("170,210,*,Auto");
				ColumnSpacing = 6;
				MinWidth = 560;
				SetColumn (comparison, 1);
				SetColumn (input, 2);
				SetColumn (choices, 2);
				SetColumn (remove, 3);
				Children.Add (field);
				Children.Add (comparison);
				Children.Add (input);
				Children.Add (choices);
				Children.Add (remove);

				AutomationProperties.SetName (field, "Search field");
				AutomationProperties.SetName (comparison, "Comparison");
				SetFields (initial == null ? MailSearchOperator.Find ("from") : initial.Field);
				UpdateField ();

				if (initial?.Value is { } value) {
					if (initial.Field?.ValueKind == SearchValueKind.SizeComparison) {
						comparison.SelectedIndex = value[0] == '<' ? 1 : 0;
						value = value[1..];
					} else {
						comparison.SelectedIndex = (initial.IsRegex ? 2 : 0) + (initial.Negated ? 1 : 0);
					}

					if (input.IsVisible)
						input.Text = value;
					else if (choices.IsEditable)
						choices.Text = value;
					else
						choices.SelectedItem = value.ToLowerInvariant ();
				}

				remove.Click += (_, _) => parent.Remove (this);
				field.SelectionChanged += (_, _) => {
					if (updatingScope)
						return;

					UpdateField ();
					dialog.UpdatePreview ();
				};
				comparison.SelectionChanged += (_, _) => dialog.UpdatePreview ();
				input.PropertyChanged += dialog.OnTextChanged;
				dialog.WatchSearchValue (input, () => comparison.SelectedIndex >= 2 ? SearchValueKind.Regex :
					fields[field.SelectedIndex]?.ValueKind ?? SearchValueKind.Text);
				choices.PropertyChanged += (_, e) => {
					if (!updatingScope && e.Property == (choices.IsEditable ? ComboBox.TextProperty : ComboBox.SelectedItemProperty))
						dialog.UpdatePreview ();
				};
			}

			void SetFields (MailSearchOperator? selected)
			{
				var available = MailSearchOperator.ForSyntax (dialog.syntax);

				fields = [null, .. available.Where (item => item.ValueKind is not (SearchValueKind.Thread or SearchValueKind.Regex) &&
					(dialog.AllowsRemote || item.Requirement == SearchRequirement.None || item == selected))];
				field.ItemsSource = fields.Select (FieldLabel).ToArray ();
				field.SelectedIndex = Array.IndexOf (fields, selected);
			}

			string[] Values (MailSearchOperator? selected, string? current = null)
			{
				if (selected == null)
					return [];

				if (selected.ValueKind == SearchValueKind.SavedSearch)
					return dialog.searches.Select (item => item.Name).Order (StringComparer.CurrentCultureIgnoreCase).ToArray ();

				return selected.PortableSuggestions.Concat (selected.GmailOnlyValues.Where (item => dialog.AllowsRemote || item.Value == current))
					.Select (item => item.Value).ToArray ();
			}

			/// <summary>
			/// Keeps an unavailable selection visible so validation can explain it instead of silently changing the query.
			/// </summary>
			internal void UpdateScope ()
			{
				var selected = fields[field.SelectedIndex];

				updatingScope = true;
				SetFields (selected);

				if (selected?.GmailOnlyValues.Count > 0) {
					var value = choices.SelectedItem as string;

					choices.ItemsSource = Values (selected, value);
					choices.SelectedItem = value;
				}

				updatingScope = false;
			}

			/// <summary>
			/// Measures the row at its minimum width when the scroll viewer offers unlimited space.
			/// The value column stretches during arrangement instead of widening the row as the user types.
			/// </summary>
			protected override Size MeasureOverride (Size availableSize)
			{
				if (double.IsPositiveInfinity (availableSize.Width))
					availableSize = availableSize.WithWidth (MinWidth);

				return base.MeasureOverride (availableSize);
			}

			static string FieldLabel (MailSearchOperator? field)
			{
				if (field == null)
					return "Anywhere";

				return field.Name switch {
					"replyto" => "Reply-To",
					"query" => "Saved search",
					"listid" => "Mailing list ID",
					"messageid" => "Message-ID",
					"references" => "References or In-Reply-To",
					"filename" => "Attachment name",
					"ext" => "File extension",
					"mimetype" => "MIME type",
					"messagesize" or "size" => "Message size",
					"larger" => "Larger than",
					"smaller" => "Smaller than",
					"after" => "Received on or after",
					"before" => "Received before",
					"newer_than" => "Received within",
					"older_than" => "Older than",
					"hasattachment" => "Has attachments",
					"deliveredto" => "Delivered to",
					"is" or "has" or "category" or "in" => field.Description,
					_ => char.ToUpperInvariant (field.Name[0]) + field.Name[1..].Replace ('_', ' ')
				};
			}

			Button CreateDateButton ()
			{
				var button = new Button { Classes = { "search-calendar" } };

				AutomationProperties.SetName (button, "Choose a date");
				ToolTip.SetTip (button, "Choose a date");
				button.Click += (_, _) => {
					var picker = new SearchDateFlyout (dialog.syntax, input.Text, value => {
						input.Text = value;
						input.CaretIndex = value.Length;
						input.Focus ();
					});

					picker.ShowAt (input);
				};

				return button;
			}

			void UpdateField ()
			{
				var selected = fields[field.SelectedIndex];
				var kind = selected?.ValueKind ?? SearchValueKind.Text;
				var description = selected?.Description ?? "Text in the subject, sender or body";
				var example = selected == null ? "release notes" : selected.Example[(selected.Name.Length + 1)..].Trim ('"');

				ToolTip.SetTip (field, description + " (" + (selected?.Example ?? FolderQuery.Quote (example)) + ")");
				var comparisons = kind switch {
					SearchValueKind.Address or SearchValueKind.Text or SearchValueKind.Account => new[] { "contains", "doesn't contain" },
					SearchValueKind.FileName or SearchValueKind.FuzzyText or SearchValueKind.SavedSearch => new[] { "matches", "doesn't match" },
					SearchValueKind.Date or SearchValueKind.Age or SearchValueKind.Size => new[] { "include", "exclude" },
					SearchValueKind.SizeComparison => new[] { "greater than", "less than" },
					_ => new[] { "is", "is not" }
				};
				comparison.ItemsSource = selected == null || selected.SupportsRegex ?
					[.. comparisons, "matches regex", "doesn't match regex"] : comparisons;
				comparison.SelectedIndex = 0;

				input.Text = string.Empty;
				input.InnerRightContent = kind is SearchValueKind.Date or SearchValueKind.DateRange ? CreateDateButton () : null;
				input.PlaceholderText = kind == SearchValueKind.SizeComparison ? example[1..] : example;
				choices.ItemsSource = Values (selected);
				choices.IsEditable = kind is SearchValueKind.Extension or SearchValueKind.MimeType or SearchValueKind.SavedSearch;
				choices.PlaceholderText = example;
				choices.IsVisible = choices.ItemCount > 0;
				input.IsVisible = !choices.IsVisible;
				choices.SelectedIndex = choices.IsEditable || !choices.IsVisible ? -1 : 0;

				if (choices.IsEditable)
					choices.Text = string.Empty;

				AutomationProperties.SetName (input, description);
				AutomationProperties.SetName (choices, description);
			}

			/// <summary>
			/// Reads one value and applies the comparison chosen for its field.
			/// </summary>
			/// <param name="missingField">Records this field if it is the first blank condition in the form.</param>
			internal string Expression (ref string? missingField)
			{
				var selected = fields[field.SelectedIndex];
				var value = input.IsVisible ? input.Text : choices.IsEditable ? choices.Text : choices.SelectedItem as string;
				bool negative = comparison.SelectedIndex is 1 or 3;

				if (selected?.ValueKind == SearchValueKind.SizeComparison && !string.IsNullOrWhiteSpace (value)) {
					value = (negative ? "<" : ">") + value.Trim ();
					negative = false;
				}

				var text = FolderQuery.Condition (selected, value ?? string.Empty, negative, dialog.syntax, comparison.SelectedIndex >= 2);

				if (text.Length == 0)
					missingField ??= FieldLabel (selected);

				return text;
			}
		}
	}
}
