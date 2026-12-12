// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		/// <summary>
		/// Builds the subject and recipient lines printed above the body.
		/// </summary>
		string PrintHeaderHtml ()
		{
			var headers = new StringBuilder ("<b>Subject: </b>").Append (WebUtility.HtmlEncode (SubjectField.Text ?? ""));

			foreach (var (label, text) in new[] { ("To", RecipientText (ToField)), ("Cc", RecipientText (CcField)), ("Bcc", RecipientText (BccField)) }) {
				if (text.Length == 0)
					continue;

				headers.Append ("<br><b>").Append (label).Append (": </b>").Append (WebUtility.HtmlEncode (text));
			}

			return headers.ToString ();
		}

		async void OnPrintDraft (object? sender, RoutedEventArgs e)
		{
			bool rich = FormatList.SelectedIndex == 0;
			bool printed;

			// Chromium prints the editor page: the formatted body, or the plain text in its place.
			try {
				printed = await HtmlField.PrintAsync (PrintHeaderHtml (), rich ? null : BodyField.Text ?? "");
			} catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or InvalidOperationException) {
				printed = false;
			}

			if (!printed)
				await MessageBox.ShowAsync (this, "Cannot print draft: the message could not be prepared for printing.", "Print draft", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}
}
