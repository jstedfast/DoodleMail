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
		/// <remarks>
		/// The preview starts at normal sensitivity with neither receipt requested.
		/// </remarks>
		public MessageOptionsWindow () : this (null, false, false)
		{
		}

		/// <summary>
		/// Initializes the options with the current sensitivity and independent receipt preferences.
		/// </summary>
		/// <remarks>
		/// The dialog trims the sensitivity keyword and ignores its case. An unrecognized keyword leaves the list unselected.
		/// </remarks>
		/// <param name="sensitivity">The message's sensitivity keyword, or null for normal sensitivity.</param>
		/// <param name="requestReadReceipt">Whether to ask recipients to acknowledge reading the message.</param>
		/// <param name="requestDeliveryReceipt">Whether to ask the mail system to report delivery.</param>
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
