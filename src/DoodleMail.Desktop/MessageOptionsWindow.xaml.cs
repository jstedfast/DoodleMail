// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits the sensitivity marking and receipt requests for the current message.
	/// </summary>
	internal partial class MessageOptionsWindow : Window
	{
		/// <summary>
		/// Opens the options with the current sensitivity and independent receipt preferences.
		/// </summary>
		internal MessageOptionsWindow (string? sensitivity, bool requestReadReceipt, bool requestDeliveryReceipt)
		{
			InitializeComponent ();
			SensitivityList.SelectedValue = sensitivity?.Trim ().ToLowerInvariant () ?? "normal";
			ReadReceipt.IsChecked = requestReadReceipt;
			DeliveryReceipt.IsChecked = requestDeliveryReceipt;
		}

		void OnAccept (object sender, RoutedEventArgs e)
		{
			DialogResult = true;
		}
	}
}
