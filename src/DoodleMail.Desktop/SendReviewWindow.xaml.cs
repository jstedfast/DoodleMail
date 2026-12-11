// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Offers a return to the editor before a message is queued for delivery.
	/// </summary>
	internal partial class SendReviewWindow : Window
	{
		/// <summary>
		/// Displays a pre-send warning with Review as the default action.
		/// </summary>
		internal SendReviewWindow (string title, string explanation)
		{
			InitializeComponent ();
			Title = title;
			Explanation.Text = explanation;
		}

		void OnSendAnyway (object sender, RoutedEventArgs e)
		{
			DialogResult = true;
		}
	}
}
