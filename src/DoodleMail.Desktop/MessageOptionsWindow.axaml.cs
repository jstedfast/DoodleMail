// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits the sensitivity marking and receipt requests for the current message.
	/// </summary>
	/// <remarks>
	/// Show it with <c>ShowDialog&lt;bool?&gt;</c>; it closes with <see langword="true"/> when accepted. The caller then
	/// reads <c>SensitivityList.SelectedValue</c> (the lower-case sensitivity keyword, <c>normal</c> for none) and the
	/// <c>ReadReceipt</c> and <c>DeliveryReceipt</c> check boxes.
	/// </remarks>
	internal partial class MessageOptionsWindow : Window
	{
		/// <summary>
		/// Creates the dialog for the XAML previewer; the composer uses the overload that takes the current options.
		/// </summary>
		public MessageOptionsWindow () : this (null, false, false)
		{
		}

		/// <summary>
		/// Opens the options with the current sensitivity and independent receipt preferences.
		/// </summary>
		internal MessageOptionsWindow (string? sensitivity, bool requestReadReceipt, bool requestDeliveryReceipt)
		{
			InitializeComponent ();

			var value = sensitivity?.Trim ().ToLowerInvariant () ?? "normal";

			SensitivityList.SelectedItem = SensitivityList.Items.OfType<ComboBoxItem> ().FirstOrDefault (i => Equals (i.Tag, value));
			ReadReceipt.IsChecked = requestReadReceipt;
			DeliveryReceipt.IsChecked = requestDeliveryReceipt;
		}

		void OnAccept (object? sender, RoutedEventArgs e)
		{
			Close (true);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}
	}
}
