// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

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

		/// <summary>
		/// Finds the link containing the given text position.
		/// </summary>
		internal static Hyperlink? LinkAt (TextPointer position)
		{
			for (var element = position.Parent as TextElement; element != null; element = element.Parent as TextElement) {
				if (element is Hyperlink link)
					return link;
			}

			return null;
		}

		/// <summary>
		/// Moves the insertion point past the link so subsequent typing is unlinked.
		/// </summary>
		internal static void AfterLink (RichTextBox editor, Hyperlink link)
		{
			editor.CaretPosition = new Run ("", link.ElementEnd).ContentStart;
		}

		/// <summary>
		/// Gets the hyperlink containing the caret or entire selection.
		/// </summary>
		internal static Hyperlink? SelectedLink (RichTextBox editor)
		{
			var selection = editor.Selection;
			var link = LinkAt (selection.Start);

			if (link == null && !selection.IsEmpty)
				link = LinkAt (selection.Start.GetInsertionPosition (LogicalDirection.Forward));

			return link != null && selection.End.CompareTo (link.ElementEnd) <= 0 ? link : null;
		}

		/// <summary>
		/// Unwraps the selected link while retaining its inline content.
		/// </summary>
		internal static void Remove (RichTextBox editor)
		{
			if (SelectedLink (editor) is not { } link)
				return;

			using (editor.DeclareChangeBlock ()) {
				var siblings = link.SiblingInlines;
				var contents = link.Inlines.ToArray ();

				foreach (var inline in contents) {
					link.Inlines.Remove (inline);
					siblings.InsertBefore (link, inline);
				}

				siblings.Remove (link);

				if (contents.Length > 0)
					editor.Selection.Select (contents[0].ContentStart, contents[^1].ContentEnd);
			}

			editor.Focus ();
		}

		/// <summary>
		/// Opens the link dialog to edit the current link or insert one at the selection.
		/// </summary>
		internal static void Edit (RichTextBox editor)
		{
			var selection = editor.Selection;
			var existing = SelectedLink (editor);
			var text = existing == null ? selection.Text : new TextRange (existing.ContentStart, existing.ContentEnd).Text;
			var dialog = new ComposerLinkWindow (text, existing?.NavigateUri?.AbsoluteUri ?? (Uri.TryCreate (text, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : "")) { Owner = Window.GetWindow (editor) };

			if (dialog.ShowDialog () != true)
				return;

			using (editor.DeclareChangeBlock ()) {
				if (existing == null) {
					selection.Text = "";

					var position = LinkAt (selection.Start)?.ElementEnd ?? selection.Start;
					existing = new Hyperlink (new Run (), position);
				}

				existing.Inlines.Clear ();
				existing.Inlines.Add (new Run (dialog.DisplayText));
				existing.NavigateUri = dialog.Destination;
				AfterLink (editor, existing);
			}

			editor.Focus ();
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
