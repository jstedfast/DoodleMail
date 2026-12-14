// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Lists the problems preventing an encrypted submission without offering a plaintext override.
	/// </summary>
	internal partial class EncryptionProblemsWindow : Window
	{
		/// <summary>
		/// Creates the dialog for the selected protocol and the results of the submission-time check.
		/// </summary>
		internal EncryptionProblemsWindow (string protocol, IEnumerable<string> problems)
		{
			InitializeComponent ();
			Explanation.Text = protocol + " encryption is required. Resolve the following before sending or scheduling:";
			Problems.Text = string.Join ("\n", problems);
		}

		void OnDismiss (object? sender, RoutedEventArgs e) => Close ();
	}
}
