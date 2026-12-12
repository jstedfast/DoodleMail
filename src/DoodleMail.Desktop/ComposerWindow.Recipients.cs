// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MimeKit;

namespace DoodleMail.Desktop {
	public partial class ComposerWindow
	{
		static bool HasRecipient (TextBox field)
		{
			return !string.IsNullOrWhiteSpace (field.Text) || ((WrapPanel) field.Parent).Children.OfType<Border> ().Any ();
		}

		void UpdateSendActions ()
		{
			SendActions.IsEnabled = AccountList.SelectedItem != null && (HasRecipient (ToField) || HasRecipient (CcField) || HasRecipient (BccField));
		}

		static string RecipientText (TextBox field)
		{
			var chips = ((WrapPanel) field.Parent).Children.OfType<Border> ().Select (chip => ((InternetAddress) chip.Tag).ToString ());

			return string.Join (", ", field.Text.Length == 0 ? chips : chips.Append (field.Text));
		}

		bool CommitRecipients (TextBox field, bool restore = false)
		{
			string text = field.Text;
			string remainder = "";

			if (!ComposerMessage.TryParseRecipients (text, out var addresses)) {
				// Our snapshots join committed chips and the pending input with a comma and space.
				int separator = restore ? text.LastIndexOf (", ", StringComparison.Ordinal) : -1;

				if (separator < 0 || !ComposerMessage.TryParseRecipients (text[..separator], out addresses))
					return false;

				remainder = text[(separator + 2)..];
			}

			var row = (WrapPanel) field.Parent;

			foreach (var address in addresses) {
				var label = new TextBlock {
					Text = string.IsNullOrEmpty (address.Name) ? address.ToString () : address.Name,
					TextTrimming = TextTrimming.CharacterEllipsis, 
					VerticalAlignment = VerticalAlignment.Center,
					MaxWidth = 240
				};
				var remove = new Button { Content = FindResource ("RemoveRecipientIcon"), MinHeight = 20, Padding = new Thickness (5, 0, 5, 0) };
				var contents = new StackPanel { Orientation = Orientation.Horizontal };
				var chip = new Border {
					Tag = address, ToolTip = address.ToString (),
					VerticalAlignment = VerticalAlignment.Center,
					BorderThickness = new Thickness (1),
					CornerRadius = new CornerRadius (3),
					Padding = new Thickness (5, 0, 0, 0),
					Margin = new Thickness (2),
					Child = contents
				};

				chip.SetResourceReference (Border.BorderBrushProperty, "SurfaceStrokeColorDefaultBrush");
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

		void OnRecipientKey (object sender, KeyEventArgs e)
		{
			if (e.Key == Key.Return && Keyboard.Modifiers == ModifierKeys.None)
				e.Handled = CommitRecipients ((TextBox) sender);
		}

		void OnRecipientText (object sender, TextCompositionEventArgs e)
		{
			var field = (TextBox) sender;

			if (field.SelectionLength == 0 && field.CaretIndex == field.Text.Length &&
				(e.Text == ";" || (e.Text == "," && Preferences.User.UseCommaRecipientSeparator)))
				e.Handled = CommitRecipients (field);
		}

		void OnRecipientRowClick (object sender, MouseButtonEventArgs e)
		{
			if (e.OriginalSource == sender && sender is WrapPanel row && row.Children[row.Children.Count - 1] is TextBox field)
				e.Handled = field.Focus ();
		}
	}
}
