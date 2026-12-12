// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using MimeKit;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		static WrapPanel RecipientRow (TextBox field)
		{
			return (WrapPanel) field.Parent!;
		}

		static bool HasRecipient (TextBox field)
		{
			return !string.IsNullOrWhiteSpace (field.Text) || RecipientRow (field).Children.OfType<Border> ().Any ();
		}

		void UpdateSendActions ()
		{
			SendActions.IsEnabled = AccountList.SelectedItem != null && (HasRecipient (ToField) || HasRecipient (CcField) || HasRecipient (BccField));
		}

		static string RecipientText (TextBox field)
		{
			var chips = RecipientRow (field).Children.OfType<Border> ().Select (chip => ((InternetAddress) chip.Tag!).ToString ());
			var text = field.Text ?? "";

			return string.Join (", ", text.Length == 0 ? chips : chips.Append (text));
		}

		bool CommitRecipients (TextBox field, bool restore = false)
		{
			string text = field.Text ?? "";
			string remainder = "";

			if (!ComposerMessage.TryParseRecipients (text, out var addresses)) {
				// Our snapshots join committed chips and the pending input with a comma and space.
				int separator = restore ? text.LastIndexOf (", ", StringComparison.Ordinal) : -1;

				if (separator < 0 || !ComposerMessage.TryParseRecipients (text[..separator], out addresses))
					return false;

				remainder = text[(separator + 2)..];
			}

			var row = RecipientRow (field);

			foreach (var address in addresses) {
				var label = new TextBlock {
					Text = string.IsNullOrEmpty (address.Name) ? address.ToString () : address.Name,
					TextTrimming = TextTrimming.CharacterEllipsis,
					VerticalAlignment = VerticalAlignment.Center,
					MaxWidth = 240
				};
				var icon = new Avalonia.Controls.Shapes.Path { Classes = { "glyph" } };
				var remove = new Button { Content = icon, MinHeight = 20, Padding = new Thickness (5, 0, 5, 0), Focusable = false };
				var contents = new StackPanel { Orientation = Orientation.Horizontal };
				var chip = new Border {
					Tag = address,
					VerticalAlignment = VerticalAlignment.Center,
					BorderThickness = new Thickness (1),
					CornerRadius = new CornerRadius (3),
					Padding = new Thickness (5, 0, 0, 0),
					Margin = new Thickness (2),
					Child = contents
				};

				icon.Bind (Avalonia.Controls.Shapes.Path.DataProperty, icon.GetResourceObservable ("CloseGlyph"));
				ToolTip.SetTip (chip, address.ToString ());
				chip.Bind (Border.BorderBrushProperty, chip.GetResourceObservable ("SurfaceStrokeColorDefaultBrush"));
				AutomationProperties.SetName (remove, "Remove " + address);

				remove.Click += (_, _) => {
					row.Children.Remove (chip);
					UpdateSendActions ();
					editVersion++;
					field.Focus ();
				};

				contents.Children.Add (label);
				contents.Children.Add (remove);
				row.Children.Insert (row.Children.Count - 1, chip);
			}

			field.Text = remainder;
			return true;
		}

		void OnRecipientKey (object? sender, KeyEventArgs e)
		{
			if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
				e.Handled = CommitRecipients ((TextBox) sender!);
		}

		void OnRecipientText (object? sender, TextInputEventArgs e)
		{
			var field = (TextBox) sender!;
			var text = field.Text ?? "";

			if (field.SelectionStart == field.SelectionEnd && field.CaretIndex == text.Length &&
				(e.Text == ";" || (e.Text == "," && Preferences.User.UseCommaRecipientSeparator)))
				e.Handled = CommitRecipients (field);
		}

		void OnRecipientRowClick (object? sender, PointerPressedEventArgs e)
		{
			if (e.Source == sender && sender is WrapPanel row && row.Children[^1] is TextBox field)
				e.Handled = field.Focus ();
		}
	}
}
