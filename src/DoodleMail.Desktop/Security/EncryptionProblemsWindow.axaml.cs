// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Lists the problems preventing an encrypted submission without offering a plaintext override.
	/// </summary>
	/// <remarks>
	/// Dismissing the dialog does not retry submission or change the composer's encryption requirement.
	/// </remarks>
	internal partial class EncryptionProblemsWindow : Window
	{
		/// <summary>
		/// Creates the dialog for the selected protocol and the results of the submission-time check.
		/// </summary>
		/// <remarks>
		/// The dialog enumerates the problems immediately and shows them in the order supplied.
		/// </remarks>
		/// <param name="protocol">The display name of the required encryption protocol.</param>
		/// <param name="problems">Explanations of the issues to resolve before sending or scheduling.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="problems"/> is <see langword="null"/>.
		/// </exception>
		internal EncryptionProblemsWindow (string protocol, IEnumerable<string> problems)
		{
			InitializeComponent ();
			Explanation.Text = protocol + " encryption is required. Resolve the following before sending or scheduling:";
			Problems.Text = string.Join ("\n", problems);
		}

		void OnDismiss (object? sender, RoutedEventArgs e) => Close ();
	}
}
