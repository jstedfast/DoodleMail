// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Media;
using Path = Avalonia.Controls.Shapes.Path;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shows the reader's local signature checks for one message, separately from its authored content.
	/// </summary>
	/// <remarks>
	/// The window presents findings already collected by the reader. Opening it does not
	/// decrypt the message, retrieve keys or repeat verification.
	/// </remarks>
	internal partial class MessageDetailsWindow : Window
	{
		/// <summary>
		/// Initializes the details dialog with each signature and its fingerprint together.
		/// </summary>
		/// <remarks>
		/// With no findings, the dialog prompts the reader to unlock a locked message
		/// rather than reporting that it is unsigned.
		/// </remarks>
		/// <param name="signatures">Signature findings for the selected message, in display order.</param>
		/// <param name="encryption">Encryption status text, or null if there is no encryption notice.</param>
		/// <param name="locked">True if the message still requires decryption.</param>
		internal MessageDetailsWindow (IReadOnlyList<ReaderSignature> signatures, string? encryption, bool locked)
		{
			InitializeComponent ();

			DataTemplates.Add (new FuncDataTemplate<SignatureFinding> ((finding, _) => FindingRow (finding)));
			Encryption.Text = encryption;
			Signatures.ItemsSource = signatures;
			Signatures.IsVisible = signatures.Count > 0;
			NoSignature.IsVisible = signatures.Count == 0;
			NoSignature.Text = locked ? "Unlock the message to check its signature." : "Not signed.";
		}

		static Grid FindingRow (SignatureFinding finding)
		{
			var row = new Grid { ColumnDefinitions = new ColumnDefinitions ("Auto,*"), ColumnSpacing = 9 };
			var icon = new Path { Data = Geometry.Parse (finding.IconPath), Classes = { "signature-finding", finding.Mark.ToString () } };
			var text = new SelectableTextBlock { Text = finding.Text, TextWrapping = TextWrapping.Wrap };

			Grid.SetColumn (text, 1);
			row.Children.Add (icon);
			row.Children.Add (text);
			return row;
		}

		void OnDismiss (object? sender, RoutedEventArgs e) => Close ();
	}
}
