// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using AngleSharp.Html.Parser;
using MimeKit.Text;

namespace DoodleMail.Desktop
{
	internal partial class ComposerWindow
	{
		/// <summary>
		/// Marks the wrapper element that <see cref="DraftDocument"/> puts around the editor fragment.
		/// </summary>
		const string DraftBodyAttribute = "data-doodlemail-body";

		/// <summary>
		/// Loads a saved draft's HTML body into the editor.
		/// </summary>
		/// <remarks>
		/// The editor sanitizes the markup as the reader does: scripts, forms, frames and event attributes are removed,
		/// and only <c>cid:</c> pictures saved with the draft are shown; remote images stay blocked.
		/// </remarks>
		/// <param name="html">The draft's HTML body.</param>
		/// <param name="pictures">The draft's inline pictures, referenced by <c>cid:</c> URLs.</param>
		/// <returns>Whether the body came from this editor, so that it loads without simplification.</returns>
		bool LoadDraftHtml (string html, IEnumerable<ComposerPicture> pictures)
		{
			// Parse markup as data; do not navigate, load resources or run scripts from it.
			using var parsed = new HtmlParser ().ParseDocument (html);
			var body = parsed.Body;
			bool own = false;

			if (body is { ChildElementCount: 1 } && body.FirstElementChild is { LocalName: "div" } wrapper && wrapper.HasAttribute (DraftBodyAttribute)) {
				html = wrapper.InnerHtml;
				own = true;
			}

			HtmlField.SetHtml (html, pictures);

			return own || (initial != null && ComposerMessage.DraftRichText (initial) != null);
		}

		/// <summary>
		/// Gets a signature's body as an HTML fragment whose pictures are <c>cid:</c> references to its pictures.
		/// </summary>
		/// <remarks>
		/// Signatures saved by the Windows rich-text editor are RTF with text markers in place of pictures; they are
		/// converted with MimeKit's <see cref="RtfToHtml"/>. Signatures saved since are UTF-8 HTML.
		/// </remarks>
		internal static string SignatureHtml (MailSignature signature)
		{
			var bytes = signature.Rtf;
			string html;

			if (bytes.AsSpan ().StartsWith (@"{\rtf"u8)) {
				html = new RtfToHtml { OutputHtmlFragment = true }.Convert (Encoding.ASCII.GetString (bytes));

				foreach (var picture in signature.Pictures)
					html = html.Replace (picture.Marker, $"<img src=\"cid:{picture.ContentId}\" alt=\"Picture\">", StringComparison.Ordinal);
			} else {
				html = Encoding.UTF8.GetString (bytes);
			}

			return html;
		}

		/// <summary>
		/// Converts a signature fragment to plain text, with <c>[Picture]</c> in place of its pictures.
		/// </summary>
		internal static string SignatureText (string html)
		{
			using var parsed = new HtmlParser ().ParseDocument (html);

			foreach (var image in parsed.QuerySelectorAll ("img").ToArray ())
				image.Replace (parsed.CreateTextNode ("[Picture]"));

			return new HtmlToText ().Convert (parsed.Body?.InnerHtml ?? "").TrimEnd ('\r', '\n');
		}
	}
}
