// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Accepts TCP port numbers from 1 through 65535.
	/// </summary>
	/// <remarks>
	/// Typing and pasting validate the resulting text after replacing the selection.
	/// The up and down keys, and the spinner buttons shown inside the text box, step the value without crossing the port limits.
	/// The control keeps the standard Avalonia text box theme.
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
			PastingFromClipboard += OnPaste;
		}

		/// <summary>
		/// Gets the style key that selects the text box control theme.
		/// </summary>
		/// <remarks>
		/// Without this override the derived type would have no control theme of its own and would render nothing.
		/// </remarks>
		/// <value>The <see cref="TextBox"/> type used for Avalonia theme lookup.</value>
		protected override Type StyleKeyOverride => typeof (TextBox);

		bool CanInsert (string? input)
		{
			string text = Text ?? "";
			int start = Math.Min (SelectionStart, SelectionEnd);
			int length = Math.Abs (SelectionEnd - SelectionStart);

			if (string.IsNullOrEmpty (input) || text.Length - length + (long) input.Length > 5 || !input.All (char.IsAsciiDigit))
				return false;

			string result = text.Remove (start, length).Insert (start, input);

			return int.TryParse (result, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535;
		}

		/// <summary>
		/// Checks a proposed text insertion before the port editor accepts it.
		/// </summary>
		/// <remarks>
		/// Rejects insertions that would leave a nonnumeric or out-of-range port.
		/// </remarks>
		/// <param name="e">The typed text and the event's handled state.</param>
		protected override void OnTextInput (TextInputEventArgs e)
		{
			if (!CanInsert (e.Text))
				e.Handled = true;
			else
				base.OnTextInput (e);
		}

		async void OnPaste (object? sender, RoutedEventArgs e)
		{
			// The text box reads the clipboard after this event; take over the paste so the text can be validated first.
			e.Handled = true;

			var clipboard = TopLevel.GetTopLevel (this)?.Clipboard;

			if (clipboard == null)
				return;

			string? text = await clipboard.TryGetTextAsync ();

			if (CanInsert (text))
				SelectedText = text!;
		}

		/// <summary>
		/// Handles port adjustment keys before normal text box processing.
		/// </summary>
		/// <remarks>
		/// The arrow keys step within the port range and spaces are suppressed.
		/// </remarks>
		/// <param name="e">The key press to handle or pass to the text box.</param>
		protected override void OnKeyDown (KeyEventArgs e)
		{
			switch (e.Key) {
			case Key.Up: Step (1); break;
			case Key.Down: Step (-1); break;
			case Key.Space: break;
			default: base.OnKeyDown (e); return;
			}

			e.Handled = true;
		}

		void OnIncrement (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("PortBox.Increment");
			Step (1);
		}

		void OnDecrement (object? sender, RoutedEventArgs e)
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
