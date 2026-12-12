// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Offers a return to the editor before a message is queued for delivery.
	/// </summary>
	/// <remarks>
	/// Show it with <c>ShowDialog&lt;bool?&gt;</c>; it closes with <see langword="true"/> only for Send anyway. Review,
	/// Enter, Escape and closing the window all return to the editor.
	/// </remarks>
	internal partial class SendReviewWindow : Window
	{
		/// <summary>
		/// Creates the dialog for the XAML previewer; the composer uses the overload that takes its text.
		/// </summary>
		public SendReviewWindow () : this ("", "")
		{
		}

		/// <summary>
		/// Displays a pre-send warning with Review as the default action.
		/// </summary>
		internal SendReviewWindow (string title, string explanation)
		{
			InitializeComponent ();
			Title = title;
			Explanation.Text = explanation;
			Opened += (_, _) => Review.Focus ();
		}

		void OnReview (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}

		void OnSendAnyway (object? sender, RoutedEventArgs e)
		{
			Close (true);
		}
	}
}
