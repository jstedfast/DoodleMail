// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Accepts TCP port numbers from 1 through 65535.
	/// </summary>
	/// <remarks>
	/// Typing and pasting validate the resulting text after replacing the selection.
	/// The up and down keys step the value without crossing the port limits.
	/// </remarks>
	public partial class PortBox : TextBox
	{
		/// <summary>
		/// Creates the port editor and installs validation for pasted text.
		/// </summary>
		/// <remarks>
		/// Pastes are checked against the text that would remain after replacing the current selection.
		/// </remarks>
		public PortBox ()
		{
			InitializeComponent ();
			DataObject.AddPastingHandler (this, OnPaste);
		}

		bool CanInsert (string input)
		{
			if (input.Length == 0 || Text.Length - SelectionLength + (long) input.Length > 5 || !input.All (char.IsAsciiDigit))
				return false;

			string result = Text.Remove (SelectionStart, SelectionLength).Insert (SelectionStart, input);

			return int.TryParse (result, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535;
		}

		/// <summary>
		/// Checks a proposed text insertion before the port editor accepts it.
		/// </summary>
		/// <remarks>
		/// Rejects insertions that would leave a nonnumeric or out-of-range port.
		/// </remarks>
		/// <param name="e">The composed text and the event's handled state.</param>
		protected override void OnPreviewTextInput (TextCompositionEventArgs e)
		{
			if (!CanInsert (e.Text))
				e.Handled = true;
			else
				base.OnPreviewTextInput (e);
		}

		void OnPaste (object sender, DataObjectPastingEventArgs e)
		{
			if (e.DataObject.GetData (DataFormats.UnicodeText) is string text && CanInsert (text))
				e.FormatToApply = DataFormats.UnicodeText;
			else
				e.CancelCommand ();
		}

		/// <summary>
		/// Handles port adjustment keys before normal text box processing.
		/// </summary>
		/// <remarks>
		/// The arrow keys step within the port range and spaces are suppressed.
		/// </remarks>
		/// <param name="e">The key press to handle or pass to the text box.</param>
		protected override void OnPreviewKeyDown (KeyEventArgs e)
		{
			switch (e.Key) {
			case Key.Up: Step (1); break;
			case Key.Down: Step (-1); break;
			case Key.Space: break;
			default: base.OnPreviewKeyDown (e); return;
			}

			e.Handled = true;
		}

		void OnIncrement (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("PortBox.Increment");
			Step (1);
		}

		void OnDecrement (object sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("PortBox.Decrement");
			Step (-1);
		}

		void Step (int delta)
		{
			int.TryParse (Text, out int current);
			Text = Math.Clamp (current + delta, 1, 65535).ToString (CultureInfo.InvariantCulture);
			Focus ();
			CaretIndex = Text.Length;
		}
	}
}
