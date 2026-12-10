// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits a hyperlink's caption and destination in the composer.
	/// </summary>
	/// <remarks>
	/// The caption can differ from the target URI. Leaving the caption empty uses the trimmed address as the visible text.
	/// </remarks>
	internal partial class ComposerLinkWindow : Window
	{
		/// <summary>
		/// Gets the accepted hyperlink target.
		/// </summary>
		/// <remarks>
		/// Read this property only after the dialog returns a positive result; editing the address does not commit a target.
		/// </remarks>
		/// <value>The validated absolute URI.</value>
		internal Uri Destination { get; private set; } = null!;
		/// <summary>
		/// Gets the text to display for the link.
		/// </summary>
		/// <remarks>
		/// An empty caption uses the trimmed address, so the inserted link still has visible text.
		/// </remarks>
		/// <value>The caption, or the address if no caption was entered.</value>
		internal string DisplayText {
			get {
				return Caption.Text.Length == 0 ? Address.Text.Trim () : Caption.Text;
			}
		}

		/// <summary>
		/// Opens the link editor with the supplied caption and target.
		/// </summary>
		/// <remarks>
		/// The initial text can describe an existing hyperlink; the target is validated when the user applies the edit.
		/// </remarks>
		/// <param name="caption">Initial link text.</param>
		/// <param name="address">Initial target address.</param>
		internal ComposerLinkWindow (string caption, string address)
		{
			InitializeComponent ();
			Caption.Text = caption;
			Address.Text = address;
		}

		/// <summary>
		/// Checks whether the composer supports the target's URI scheme.
		/// </summary>
		/// <remarks>
		/// This is a scheme check, not a network request or a guarantee that the destination exists.
		/// </remarks>
		/// <param name="uri">The absolute URI to check.</param>
		/// <returns>True for HTTP, HTTPS, FTP or mailto targets.</returns>
		/// <exception cref="InvalidOperationException">
		/// The URI is relative and has no scheme.
		/// </exception>
		internal static bool Allowed (Uri uri)
		{
			return uri.Scheme is "https" or "http" or "mailto" or "ftp";
		}

		void OnApply (object sender, RoutedEventArgs e)
		{
			if (!Uri.TryCreate (Address.Text.Trim (), UriKind.Absolute, out var uri) || !Allowed (uri)) {
				Error.Text = "Enter an http, https, ftp, or mailto address.";
				Address.Focus ();
				return;
			}

			Destination = uri;
			DialogResult = true;
		}
	}
}
