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
	internal partial class MessageDetailsWindow : Window
	{
		/// <summary>
		/// Displays each signature and its fingerprint together. A locked message has no signature verdict.
		/// </summary>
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
