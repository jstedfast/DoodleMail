// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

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
				return string.IsNullOrEmpty (Caption.Text) ? (Address.Text ?? "").Trim () : Caption.Text;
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
			Opened += (_, _) => Address.Focus ();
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

		/// <summary>
		/// Unwraps the selected link while retaining and selecting its text.
		/// </summary>
		/// <param name="editor">The editor containing the link and receiving focus after removal.</param>
		internal static void Remove (HtmlEditor editor)
		{
			editor.RemoveLink ();
			editor.FocusEditor ();
		}

		/// <summary>
		/// Opens the link dialog to edit the current link or insert one at the selection.
		/// </summary>
		/// <remarks>
		/// The editor keeps its selection while the dialog is open; applying replaces the selected link or text and
		/// moves the caret after the link so that subsequent typing is unlinked.
		/// </remarks>
		/// <param name="editor">The editor whose selection supplies the initial caption and link target.</param>
		/// <returns>A task that completes after the dialog closes, or without an edit if the window or selection is unavailable.</returns>
		internal static async Task EditAsync (HtmlEditor editor)
		{
			if (TopLevel.GetTopLevel (editor) is not Window owner)
				return;

			(string Text, string? Href) link;

			try {
				link = await editor.GetLinkAsync ();
			} catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or InvalidOperationException) {
				return;
			}

			var address = link.Href ?? (Uri.TryCreate (link.Text, UriKind.Absolute, out var uri) && Allowed (uri) ? uri.AbsoluteUri : "");
			var dialog = new ComposerLinkWindow (link.Text, address);

			if (await dialog.ShowDialog<bool?> (owner) == true)
				editor.SetLink (dialog.DisplayText, dialog.Destination);

			editor.FocusEditor ();
		}

		void OnApply (object? sender, RoutedEventArgs e)
		{
			if (!Uri.TryCreate ((Address.Text ?? "").Trim (), UriKind.Absolute, out var uri) || !Allowed (uri)) {
				Error.Text = "Enter an http, https, ftp, or mailto address.";
				Address.Focus ();
				return;
			}

			Destination = uri;
			Close (true);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}
	}
}
