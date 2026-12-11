// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace DoodleMail.Desktop {
	public partial class ComposerWindow
	{
		FlowDocument CreatePrintDocument (double width, double height)
		{
			bool rich = FormatList.SelectedIndex == 0;
			var padding = new Thickness (Math.Min (48, width / 8), Math.Min (48, height / 8), Math.Min (48, width / 8), Math.Min (48, height / 8));
			var document = new FlowDocument {
				FontFamily = rich ? HtmlField.Document.FontFamily : BodyField.FontFamily,
				FontSize = rich ? HtmlField.Document.FontSize : BodyField.FontSize,
				PagePadding = padding,
				PageHeight = height,
				PageWidth = width,
				ColumnWidth = width,
			};
			var body = new TextRange (document.ContentStart, document.ContentEnd);

			if (rich) {
				// Copy the live body, including embedded pictures, without repaginating the editor itself.
				using var stream = new MemoryStream ();

				RichContent.Save (stream, DataFormats.XamlPackage);
				stream.Position = 0;
				body.Load (stream, DataFormats.XamlPackage);

				foreach (var container in Elements<InlineUIContainer> (document)) {
					if (container.Child is Image image)
						image.MaxWidth = width - padding.Left - padding.Right;
				}
			} else {
				body.Text = BodyField.Text;
			}

			var headers = new Paragraph { Margin = new Thickness (0, 0, 0, 14), KeepWithNext = true };
			headers.Inlines.Add (new Bold (new Run ("Subject: ")));
			headers.Inlines.Add (new Run (SubjectField.Text));

			foreach (var (label, text) in new[] { ("To", RecipientText (ToField)), ("Cc", RecipientText (CcField)), ("Bcc", RecipientText (BccField)) }) {
				if (text.Length == 0)
					continue;

				headers.Inlines.Add (new LineBreak ());
				headers.Inlines.Add (new Bold (new Run (label + ": ")));
				headers.Inlines.Add (new Run (text));
			}

			if (document.Blocks.FirstBlock is { } first)
				document.Blocks.InsertBefore (first, headers);
			else
				document.Blocks.Add (headers);

			return document;
		}

		void OnPrintDraft (object sender, RoutedEventArgs e)
		{
			try {
				var dialog = new PrintDialog ();

				if (dialog.ShowDialog () != true)
					return;

				IDocumentPaginatorSource draft = CreatePrintDocument (dialog.PrintableAreaWidth, dialog.PrintableAreaHeight);
				dialog.PrintDocument (draft.DocumentPaginator, "DoodleMail draft");
			} catch (Exception ex) when (ex is PrintSystemException or IOException or InvalidOperationException or NotSupportedException) {
				MessageBox.Show (this, "Cannot print draft: " + ex.Message, "Print draft", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}
	}
}
