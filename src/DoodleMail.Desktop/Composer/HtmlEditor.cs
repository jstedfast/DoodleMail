// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using DoodleMail.Desktop.Web;
using Ganss.Xss;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes the formatting at the caret or selection of an <see cref="HtmlEditor"/>.
	/// </summary>
	/// <remarks>
	/// Each selection report replaces the previous snapshot. A collapsed selection describes the formatting
	/// for subsequent typing; it does not imply that the document is blank.
	/// </remarks>
	/// <param name="Bold">Whether the selection is bold.</param>
	/// <param name="Italic">Whether the selection is italic.</param>
	/// <param name="Underline">Whether the selection is underlined.</param>
	/// <param name="Strike">Whether the selection is struck through.</param>
	/// <param name="Subscript">Whether the selection is subscript.</param>
	/// <param name="Superscript">Whether the selection is superscript.</param>
	/// <param name="Bullets">Whether the caret is in a bulleted list.</param>
	/// <param name="Numbering">Whether the caret is in a numbered list.</param>
	/// <param name="Family">The first CSS font family at the caret, unquoted.</param>
	/// <param name="Size">The font size at the caret in points, rounded to half points.</param>
	/// <param name="Link">Whether the caret or the whole selection is inside a hyperlink.</param>
	/// <param name="Empty">Whether the selection is collapsed to a caret.</param>
	/// <param name="Align">The CSS text alignment of the caret's block.</param>
	/// <param name="RightToLeft">Whether the caret's block reads right to left.</param>
	/// <param name="Color">The text color at the caret as <c>#rrggbb</c>.</param>
	internal sealed record HtmlEditorState (bool Bold, bool Italic, bool Underline, bool Strike, bool Subscript, bool Superscript,
		bool Bullets, bool Numbering, string Family, double Size, bool Link, bool Empty, string Align, bool RightToLeft, string Color);

	/// <summary>
	/// A detached snapshot of an <see cref="HtmlEditor"/> body.
	/// </summary>
	/// <remarks>
	/// Both renderings come from the same read of the page. The picture array keeps referenced resources available
	/// for MIME serialization even after the editor closes.
	/// </remarks>
	/// <param name="Html">The body fragment; editor pictures are referenced as <c>cid:</c> URLs of their <see cref="ComposerPicture.ContentId"/>.</param>
	/// <param name="Text">The plain-text rendering, with <c>[Picture]</c> in place of editor pictures.</param>
	/// <param name="Pictures">The distinct editor pictures the fragment references, in document order.</param>
	internal sealed record HtmlEditorContent (string Html, string Text, ComposerPicture[] Pictures);

	/// <summary>
	/// Reports the text typed before the caret so that the owner can offer emoji completions.
	/// </summary>
	/// <remarks>
	/// The text and position are a snapshot. Use <see cref="HtmlEditor.ReplaceBeforeCaretAsync"/> to check
	/// that a suggested completion still applies before replacing the typed shortcut.
	/// </remarks>
	internal sealed class HtmlEmojiQueryEventArgs : EventArgs
	{
		/// <summary>
		/// Creates the event data for one typed letter.
		/// </summary>
		/// <remarks>
		/// The page supplies the text and coordinates together; constructing the event does not query the editor.
		/// </remarks>
		/// <param name="before">The end of the text run preceding the caret, including the new letter.</param>
		/// <param name="caret">The caret bounds in the editor's coordinate system.</param>
		internal HtmlEmojiQueryEventArgs (string before, Rect caret)
		{
			Before = before;
			Caret = caret;
		}

		/// <summary>
		/// Gets the text available for matching an emoji shortcut.
		/// </summary>
		/// <value>Up to 32 characters preceding the caret in the same text run.</value>
		internal string Before { get; }

		/// <summary>
		/// Gets the anchor for the emoji suggestions popup.
		/// </summary>
		/// <value>The caret rectangle relative to the editor control, in device-independent pixels.</value>
		internal Rect Caret { get; }
	}

	/// <summary>
	/// Carries clipboard data that the user pasted into an <see cref="HtmlEditor"/>.
	/// </summary>
	/// <remarks>
	/// The page suppresses its own paste action. The owner chooses which representation to insert and
	/// passes any HTML through the editor's sanitizer.
	/// </remarks>
	internal sealed class HtmlPasteEventArgs : EventArgs
	{
		/// <summary>
		/// Creates the event data for one paste.
		/// </summary>
		/// <remarks>
		/// The two representations are stored as supplied; neither is derived from the other.
		/// </remarks>
		/// <param name="html">The raw clipboard markup, or an empty string if unavailable.</param>
		/// <param name="text">The plain-text alternative, or an empty string if unavailable.</param>
		internal HtmlPasteEventArgs (string html, string text)
		{
			Html = html;
			Text = text;
		}

		/// <summary>
		/// Gets the formatted representation offered for paste.
		/// </summary>
		/// <value>The unsanitized clipboard HTML, or an empty string if absent.</value>
		internal string Html { get; }

		/// <summary>
		/// Gets the unformatted representation offered for paste.
		/// </summary>
		/// <value>The clipboard's plain text, or an empty string if absent.</value>
		internal string Text { get; }
	}

	/// <summary>
	/// Edits a message body as HTML in a <c>contenteditable</c> page hosted in an <see cref="HtmlView"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The native view hosts a self-contained document. Only nonce-authorized application scripts can run;
	/// no remote images or other network resources can load. Inline pictures are displayed from memory using
	/// data URLs. Each picture retains its separate MIME identity; only its <c>cid:</c> reference is serialized.
	/// </para>
	/// <para>
	/// Methods that only change the document queue their script until the page has loaded. Methods that read the
	/// document are asynchronous and wait for the page. Events are raised on the UI thread.
	/// </para>
	/// </remarks>
	internal sealed class HtmlEditor : Border
	{
		const string PageUrl = "https://doodlemail-editor.invalid/editor.html";

		static readonly HtmlSanitizer sanitizer = CreateSanitizer ();
		static readonly Regex opaqueColor = new Regex (@"rgba\((\s*\d+\s*,\s*\d+\s*,\s*\d+\s*),\s*1\s*\)", RegexOptions.CultureInvariant);
		static readonly string[] formattingProperties = ["font-family", "font-size", "color", "background-color", "background"];

		readonly HtmlView view = new HtmlView ();
		readonly Dictionary<string, ComposerPicture> pictures = new Dictionary<string, ComposerPicture> (StringComparer.OrdinalIgnoreCase);
		readonly TaskCompletionSource ready = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
		readonly List<string> pending = new List<string> ();
		bool closed;

		/// <summary>
		/// Creates the editor and starts loading its page.
		/// </summary>
		/// <remarks>
		/// The editor owns the native view. The containing window must call <see cref="Close"/> when it closes,
		/// even if the page is still loading.
		/// </remarks>
		public HtmlEditor ()
		{
			this.Bind (BackgroundProperty, this.GetResourceObservable ("ApplicationBackgroundBrush"));
			view.DocumentLoaded += OnDocumentLoaded;
			view.DocumentFailed += (_, reason) => {
				pending.Clear ();
				ready.TrySetException (new InvalidOperationException (reason));
			};
			view.MessageReceived += OnMessage;
			PropertyChanged += (_, e) => {
				if (e.Property == BackgroundProperty)
					ApplyDefaults ();
			};
			Child = view;
			view.LoadHtml (PageUrl, TrustedComposerPage.Editor (view.ScriptNonce));
			ActualThemeVariantChanged += (_, _) => ApplyDefaults ();
		}

		/// <summary>
		/// Raised when the formatting at the caret may have changed.
		/// </summary>
		internal event EventHandler<HtmlEditorState>? StateChanged;

		/// <summary>
		/// Raised after the user or a command changed the document.
		/// </summary>
		internal event EventHandler? ContentChanged;

		/// <summary>
		/// Raised after a letter was typed, with the text before the caret, for emoji completion.
		/// </summary>
		internal event EventHandler<HtmlEmojiQueryEventArgs>? EmojiQuery;

		/// <summary>
		/// Raised when an emoji completion offered for an earlier <see cref="EmojiQuery"/> no longer applies.
		/// </summary>
		internal event EventHandler? EmojiClosed;

		/// <summary>
		/// Raised when the user pastes; the page inserts nothing itself, so the owner applies its paste mode.
		/// </summary>
		internal event EventHandler<HtmlPasteEventArgs>? PasteRequested;

		/// <summary>
		/// Gets the cached formatting state without querying the page.
		/// </summary>
		/// <value>The latest selection report, or null before the first <see cref="StateChanged"/> event.</value>
		internal HtmlEditorState? State { get; private set; }

		/// <summary>
		/// Gets the default font family for unformatted text.
		/// </summary>
		/// <value>The configured font family, initially <c>sans-serif</c>.</value>
		internal string DefaultFamily { get; private set; } = "sans-serif";

		/// <summary>
		/// Gets the default font size, in points, for unformatted text.
		/// </summary>
		/// <value>The configured size, initially 12 points.</value>
		internal double DefaultPoints { get; private set; } = 12;

		/// <summary>
		/// Sets the default font of unformatted text, as the composing font preference does.
		/// </summary>
		/// <param name="family">The family to use where the document specifies no font.</param>
		/// <param name="points">The default type size in points.</param>
		internal void SetDefaultFont (string family, double points)
		{
			DefaultFamily = family;
			DefaultPoints = points;
			ApplyDefaults ();
		}

		/// <summary>
		/// Configures the automatic formatting applied while typing.
		/// </summary>
		/// <remarks>
		/// The options mirror the Auto format options dialog; emoji suggestions only control whether <see cref="EmojiQuery"/> is raised.
		/// </remarks>
		/// <param name="ordinals">Whether to superscript ordinal suffixes.</param>
		/// <param name="dashes">Whether to replace typed hyphens with dashes.</param>
		/// <param name="fractions">Whether to convert typed fractions to fraction characters.</param>
		/// <param name="bullets">Whether bullet markers start bulleted lists.</param>
		/// <param name="numbering">Whether number markers start numbered lists.</param>
		/// <param name="lines">Whether repeated punctuation inserts a horizontal rule.</param>
		/// <param name="emoji">Whether to notify the owner of potential emoji shortcuts.</param>
		internal void SetAutoFormat (bool ordinals, bool dashes, bool fractions, bool bullets, bool numbering, bool lines, bool emoji)
		{
			Run ("editor.setOptions(" + new JsonObject { ["ordinals"] = ordinals, ["dashes"] = dashes, ["fractions"] = fractions, ["bullets"] = bullets, ["numbering"] = numbering,
				["lines"] = lines, ["emoji"] = emoji }.ToJsonString () + ");");
		}

		/// <summary>
		/// Routes Up and Down to the host only while it is showing selectable emoji completions.
		/// </summary>
		/// <param name="visible">True for suggestion navigation; false to resume normal caret movement.</param>
		internal void SetSuggestionsVisible (bool visible)
		{
			Run (visible ? "editor.setSuggestionsVisible(true);" : "editor.setSuggestionsVisible(false);");
		}

		/// <summary>
		/// Replaces the document with sanitized HTML and places the caret at the start.
		/// </summary>
		/// <param name="html">A fragment or complete document. Scripts, frames, forms and unsupported attributes are removed.</param>
		/// <param name="pictures">Pictures that <c>cid:</c> references in <paramref name="html"/> may name.</param>
		internal void SetHtml (string html, IEnumerable<ComposerPicture>? pictures = null)
		{
			Run ("editor.setHtml(" + ScriptJson.Quote (Import (html, pictures, false, true)) + ");");
		}

		/// <summary>
		/// Replaces the document with plain text, one block per line.
		/// </summary>
		/// <param name="text">The new body, including any literal markup characters and blank lines.</param>
		internal void SetText (string text)
		{
			Run ("editor.setHtml(" + ScriptJson.Quote (TextToHtml (text)) + ");");
		}

		/// <summary>
		/// Converts plain text to editor blocks, one <c>div</c> per line.
		/// </summary>
		/// <param name="text">The plain text to encode, with any standard line endings.</param>
		/// <returns>An HTML fragment that preserves blank lines and runs of spaces without interpreting markup.</returns>
		internal static string TextToHtml (string text)
		{
			var html = new StringBuilder ();

			foreach (var line in text.ReplaceLineEndings ("\n").Split ('\n')) {
				var encoded = System.Net.WebUtility.HtmlEncode (line);

				// Keep runs of spaces visible, as the plain-text editor showed them.
				encoded = encoded.Replace ("  ", "  ");
				html.Append ("<div>").Append (encoded.Length == 0 ? "<br>" : encoded).Append ("</div>");
			}

			return html.ToString ();
		}

		/// <summary>
		/// Reads the document as a detached snapshot for saving or sending.
		/// </summary>
		/// <remarks>
		/// Inline pictures are included once in document order. Preserved remote image URLs remain in the markup
		/// but do not cause a download or add a MIME resource.
		/// </remarks>
		/// <returns>A task yielding the HTML fragment, plain text and referenced inline pictures.</returns>
		/// <exception cref="InvalidOperationException">
		/// The editor page failed to load or could not return the document.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// The page did not become ready or return the document in time.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The editor closed before the snapshot was read.
		/// </exception>
		internal async Task<HtmlEditorContent> CaptureAsync ()
		{
			var json = await EvaluateAsync<string> ("return JSON.stringify({ html: editor.getHtml(), text: editor.getText(false) });");
			using var data = JsonDocument.Parse (json);
			var html = data.RootElement.GetProperty ("html").GetString () ?? "";
			var text = data.RootElement.GetProperty ("text").GetString () ?? "";

			using var document = new HtmlParser ().ParseDocument ("<!doctype html><html><body>" + html + "</body></html>");
			var used = new List<ComposerPicture> ();

			foreach (var image in document.QuerySelectorAll ("img[src]")) {
				var src = image.GetAttribute ("src")!;

				if (!src.StartsWith ("cid:", StringComparison.OrdinalIgnoreCase) || !pictures.TryGetValue (src[4..], out var picture)) {
					if (!IsRemoteImage (src))
						image.Remove ();
					continue;
				}

				image.SetAttribute ("src", "cid:" + picture.ContentId);

				if (!used.Contains (picture))
					used.Add (picture);
			}

			return new HtmlEditorContent (document.Body!.InnerHtml, text, used.ToArray ());
		}

		/// <summary>
		/// Reads the plain-text rendering of the document.
		/// </summary>
		/// <param name="excludeQuotes">Whether to omit block quotes, such as quoted replies.</param>
		/// <returns>A task yielding the body text with <c>[Picture]</c> for inline pictures and alternative text for other images.</returns>
		/// <exception cref="InvalidOperationException">
		/// The editor page failed to load or could not return the text.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// The page did not become ready or return the text in time.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The editor closed before the text was read.
		/// </exception>
		internal Task<string> GetTextAsync (bool excludeQuotes = false)
		{
			return EvaluateAsync<string> ("return editor.getText(" + (excludeQuotes ? "true" : "false") + ");");
		}

		/// <summary>
		/// Checks whether the document has no text, pictures, tables or lines.
		/// </summary>
		/// <returns>A task yielding true if the document contains only empty formatting or whitespace.</returns>
		/// <exception cref="InvalidOperationException">
		/// The editor page failed to load or could not inspect the body.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// The page did not become ready or report whether the body was blank in time.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The editor closed before the check completed.
		/// </exception>
		internal Task<bool> IsBlankAsync ()
		{
			return EvaluateAsync<bool> ("return editor.isBlank();");
		}

		/// <summary>
		/// Runs an editing command on the selection or caret.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Besides <c>document.execCommand</c> names such as <c>bold</c>, <c>italic</c>, <c>underline</c>, <c>strikeThrough</c>,
		/// <c>fontName</c>, <c>foreColor</c>, <c>hiliteColor</c>, <c>justifyLeft</c>, <c>insertUnorderedList</c>, <c>indent</c>,
		/// <c>removeFormat</c>, <c>undo</c> and <c>redo</c>, the editor accepts <c>fontSize</c> (a size in points),
		/// <c>lineHeight</c> (a CSS line-height for the selected blocks), <c>direction</c> (<c>ltr</c> or <c>rtl</c>) and
		/// <c>style</c> (Normal, Heading 1–3, Quote or Clear formatting).
		/// </para>
		/// </remarks>
		/// <param name="name">The command understood by the editor page.</param>
		/// <param name="value">The string, Boolean or numeric argument, or null when the command takes no argument.</param>
		/// <exception cref="NotSupportedException">
		/// The script serializer does not support the argument type.
		/// </exception>
		internal void ExecCommand (string name, object? value = null)
		{
			Run ("editor.exec(" + ScriptJson.Quote (name) + "," + ScriptJson.Value (value) + ");");
		}

		/// <summary>
		/// Replaces the selection with sanitized HTML.
		/// </summary>
		/// <param name="html">The fragment to insert.</param>
		/// <param name="pictures">Pictures that <c>cid:</c> references in <paramref name="html"/> may name.</param>
		/// <param name="merge">Whether to drop fonts, sizes and colors so that the text takes the formatting at the caret.</param>
		internal void InsertHtml (string html, IEnumerable<ComposerPicture>? pictures = null, bool merge = false)
		{
			Run ("editor.insertHtml(" + ScriptJson.Quote (Import (html, pictures, merge, false)) + ");");
		}

		/// <summary>
		/// Sets the automatic signature, leaving a manually edited or deleted signature alone.
		/// </summary>
		/// <param name="signature">The sending account's default, or null to remove the previous default.</param>
		/// <param name="response">Whether to place the signature above the quoted message.</param>
		internal void SetDefaultSignature (MailSignature? signature, bool response)
		{
			var html = signature == null ? "" : Import (signature.Html, signature.Pictures, false, false);

			Run ("editor.setDefaultSignature(" + ScriptJson.Quote (html) + "," + ScriptJson.Value (response) + ");");
		}

		/// <summary>
		/// Replaces the selection with plain text.
		/// </summary>
		/// <param name="text">The literal text to insert without interpreting it as HTML.</param>
		internal void InsertText (string text)
		{
			Run ("editor.insertText(" + ScriptJson.Quote (text) + ");");
		}

		/// <summary>
		/// Inserts a picture at the caret, scaled down to at most 800 pixels wide.
		/// </summary>
		/// <remarks>
		/// Only the displayed width is limited. The editor keeps the original bytes for use in the outgoing MIME part.
		/// </remarks>
		/// <param name="picture">The picture to register under its MIME content identifier.</param>
		/// <param name="pixelWidth">The original image width in pixels.</param>
		internal void InsertPicture (ComposerPicture picture, int pixelWidth)
		{
			pictures[picture.ContentId] = picture;
			Run ("editor.insertImage(" + ScriptJson.Quote (PictureUrl (picture)) + "," + ScriptJson.Quote (picture.ContentId) + "," +
				Math.Min (pixelWidth, 800).ToString (CultureInfo.InvariantCulture) + ");");
		}

		/// <summary>
		/// Inserts an empty bordered table and moves the caret into its first cell.
		/// </summary>
		/// <param name="rows">The number of rows to create.</param>
		/// <param name="columns">The number of cells in each row.</param>
		internal void InsertTable (int rows, int columns)
		{
			Run (FormattableString.Invariant ($"editor.insertTable({rows},{columns});"));
		}

		/// <summary>
		/// Reads the link at the caret or selection.
		/// </summary>
		/// <returns>A task yielding the link's text and destination, or the selected text and null outside a link.</returns>
		/// <exception cref="InvalidOperationException">
		/// The editor page failed to load or could not return the selection.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// The page did not become ready or return the selection in time.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The editor closed before the selection was read.
		/// </exception>
		internal async Task<(string Text, string? Href)> GetLinkAsync ()
		{
			using var data = JsonDocument.Parse (await EvaluateAsync<string> ("return editor.getLink();"));

			return (data.RootElement.GetProperty ("text").GetString () ?? "", data.RootElement.GetProperty ("href").GetString ());
		}

		/// <summary>
		/// Replaces the selected link, or the selection, with a link and moves the caret after it.
		/// </summary>
		/// <param name="text">The caption displayed in the body.</param>
		/// <param name="destination">The absolute URI validated by the link dialog.</param>
		/// <exception cref="InvalidOperationException">
		/// The destination is a relative URI.
		/// </exception>
		internal void SetLink (string text, Uri destination)
		{
			Run ("editor.setLink(" + ScriptJson.Quote (text) + "," + ScriptJson.Quote (destination.AbsoluteUri) + ");");
		}

		/// <summary>
		/// Unwraps the selected link, keeping and selecting its text.
		/// </summary>
		internal void RemoveLink ()
		{
			Run ("editor.removeLink();");
		}

		/// <summary>
		/// Turns a web or email address typed just before the caret into a link.
		/// </summary>
		internal void CompleteUrl ()
		{
			Run ("editor.completeUrl();");
		}

		/// <summary>
		/// Reads up to 32 characters before a collapsed caret in the same text run.
		/// </summary>
		/// <returns>A task yielding the preceding text, or an empty string when the selection is not a caret in text.</returns>
		/// <exception cref="InvalidOperationException">
		/// The editor page failed to load or could not inspect the caret.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// The page did not become ready or return the preceding text in time.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The editor closed before the caret was inspected.
		/// </exception>
		internal Task<string> GetTextBeforeCaretAsync ()
		{
			return EvaluateAsync<string> ("return editor.textBefore(32);");
		}

		/// <summary>
		/// Replaces the text typed just before the caret when it still matches.
		/// </summary>
		/// <param name="expected">The text that must still immediately precede the caret.</param>
		/// <param name="replacement">The text to substitute, such as the selected emoji.</param>
		/// <returns>A task yielding true if the text matched and was replaced, or false if the edit no longer applied.</returns>
		/// <exception cref="InvalidOperationException">
		/// The editor page failed to load or could not report the replacement result.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// The page did not become ready or report the result in time.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The editor closed before the replacement result was available.
		/// </exception>
		internal Task<bool> ReplaceBeforeCaretAsync (string expected, string replacement)
		{
			return EvaluateAsync<bool> ("return editor.replaceBeforeCaret(" + ScriptJson.Quote (expected) + "," + ScriptJson.Quote (replacement) + ");");
		}

		/// <summary>
		/// Gives keyboard focus to the document, keeping its selection.
		/// </summary>
		internal void FocusEditor ()
		{
			view.FocusPage ();
			Run ("editor.focus();");
		}

		/// <summary>
		/// Prints the document below a header, or prints plain text instead of the document.
		/// </summary>
		/// <param name="owner">The composer that owns the detached Windows preview.</param>
		/// <param name="headerHtml">Trusted HTML shown above the body only when printing.</param>
		/// <param name="plainText">Text to print instead of the document, or null to print the document.</param>
		/// <returns>A task yielding false if the print interface could not be prepared. A true result does not confirm printing.</returns>
		/// <exception cref="InvalidOperationException">
		/// The editor page failed to load or could not prepare the printable content.
		/// </exception>
		/// <exception cref="TimeoutException">
		/// The page did not become ready or prepare the printable content in time.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The editor closed while preparing the document for printing.
		/// </exception>
		internal async Task<bool> PrintAsync (Window owner, string headerHtml, string? plainText)
		{
			if (OperatingSystem.IsWindows ()) {
				var body = plainText == null ? await EvaluateAsync<string> ("return editor.getHtml(true);") :
					"<div style=\"white-space:pre-wrap\">" + WebUtility.HtmlEncode (plainText) + "</div>";
				var images = pictures.Values.ToDictionary (p => "cid:" + p.ContentId, p => new ReaderImage ("image/" + p.Subtype, p.Bytes), StringComparer.OrdinalIgnoreCase);
				var html = "<style>body{overflow-wrap:break-word}img,table{max-width:100%}img{height:auto}</style>" +
					"<div style=\"margin-bottom:14px\">" + headerHtml + "</div>" + body;

				return await MessageReaderView.ShowPrintPreviewAsync (owner, "Print draft", ReaderDocument.Build (html, images, false, false));
			}

			await EvaluateAsync<bool> ("editor.setPrint(" + ScriptJson.Quote (headerHtml) + "," + ScriptJson.Quote (plainText) + "); return true;");

			return await view.PrintAsync ();
		}

		/// <summary>
		/// Releases the browser. Owners call this when their window closes.
		/// </summary>
		/// <remarks>
		/// Closing discards queued edits and releases the editor's picture references. Capture the body first
		/// if it must be saved. Repeated calls have no effect.
		/// </remarks>
		internal void Close ()
		{
			if (closed)
				return;

			closed = true;
			ready.TrySetCanceled ();
			pending.Clear ();
			pictures.Clear ();
			view.Close ();
		}

		/// <summary>
		/// Sanitizes HTML for the editor and maps known <c>cid:</c> references to in-memory pictures.
		/// </summary>
		/// <param name="html">A fragment or document.</param>
		/// <param name="supplied">Pictures to register for <c>cid:</c> references.</param>
		/// <param name="merge">Whether to remove fonts, sizes and colors and replace images with their alternative text.</param>
		/// <param name="keepRemoteImages">
		/// Whether to keep web images, as a reopened draft does so that they are sent again; the page still never loads them.
		/// Otherwise they are replaced by their alternative text, as pasted pictures were in the former editor.
		/// </param>
		/// <returns>The sanitized body fragment for display, with recognized inline pictures embedded as data URLs when formatting is retained.</returns>
		internal string Import (string html, IEnumerable<ComposerPicture>? supplied, bool merge, bool keepRemoteImages)
		{
			var known = new Dictionary<string, ComposerPicture> (StringComparer.OrdinalIgnoreCase);

			foreach (var picture in supplied ?? []) {
				pictures[picture.ContentId] = picture;
				known[picture.ContentId] = picture;
			}

			using var document = sanitizer.SanitizeDom (html);

			foreach (var image in document.QuerySelectorAll ("img").ToArray ()) {
				var src = image.GetAttribute ("src") ?? "";

				if (!merge && src.StartsWith ("cid:", StringComparison.OrdinalIgnoreCase) && known.TryGetValue (Uri.UnescapeDataString (src[4..]), out var picture)) {
					image.SetAttribute ("src", PictureUrl (picture));
					image.SetAttribute ("data-doodle-cid", picture.ContentId);
				} else if (!merge && keepRemoteImages && IsRemoteImage (src)) {
					// Preserve the draft reference without ever asking the browser to resolve it.
					image.SetAttribute ("data-doodle-remote", src);
					image.RemoveAttribute ("src");
				} else {
					// Like the former rich-text editor, show an unavailable picture as its alternative text.
					image.Replace (document.CreateTextNode (image.GetAttribute ("alt") ?? ""));
				}
			}

			foreach (var link in document.QuerySelectorAll ("a").ToArray ()) {
				if (!Uri.TryCreate (link.GetAttribute ("href"), UriKind.Absolute, out var uri) || !ComposerLinkWindow.Allowed (uri)) {
					link.Replace (link.ChildNodes.ToArray ());
				}
			}

			// The sanitizer writes opaque colors as rgba(), which some mail readers ignore.
			foreach (var element in document.QuerySelectorAll ("[style]"))
				element.SetAttribute ("style", opaqueColor.Replace (element.GetAttribute ("style") ?? "", "rgb($1)"));

			if (merge) {
				foreach (var element in document.QuerySelectorAll ("[style]")) {
					var kept = (element.GetAttribute ("style") ?? "").Split (';')
						.Where (declaration => !formattingProperties.Contains (declaration.Split (':', 2)[0].Trim ().ToLowerInvariant ()));

					element.SetAttribute ("style", string.Join (";", kept));
				}

				foreach (var element in document.QuerySelectorAll ("font, [bgcolor]")) {
					element.RemoveAttribute ("face");
					element.RemoveAttribute ("size");
					element.RemoveAttribute ("color");
					element.RemoveAttribute ("bgcolor");
				}
			}

			return document.Body?.InnerHtml ?? "";
		}

		static string PictureUrl (ComposerPicture picture)
		{
			return "data:image/" + picture.Subtype + ";base64," + Convert.ToBase64String (picture.Bytes);
		}

		static bool IsRemoteImage (string src)
		{
			return Uri.TryCreate (src, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
		}

		static HtmlSanitizer CreateSanitizer ()
		{
			var result = new HtmlSanitizer ();

			result.AllowedTags.Clear ();
			result.AllowedTags.UnionWith ("a abbr address article aside b big blockquote br caption center cite code col colgroup dd del dfn div dl dt em figcaption figure font footer h1 h2 h3 h4 h5 h6 header hr i img ins kbd li main mark nav ol p pre q s samp section small span strike strong sub sup table tbody td tfoot th thead time tr tt u ul var wbr".Split (' '));
			result.AllowedAttributes.Clear ();
			result.AllowedAttributes.UnionWith ("align alt bgcolor border cellpadding cellspacing color colspan dir face height href lang rowspan size src start style title valign width".Split (' '));
			result.AllowedSchemes.Clear ();
			result.AllowedSchemes.UnionWith (["http", "https", "mailto", "ftp", "cid"]);

			return result;
		}

		void ApplyDefaults ()
		{
			var settings = new JsonObject {
				["family"] = MailFont.CssFamily (DefaultFamily),
				["size"] = DefaultPoints,
				["composer"] = TopLevel.GetTopLevel (this) is ComposerWindow,
				["dark"] = ActualThemeVariant == ThemeVariant.Dark,
				["paper"] = Background is ISolidColorBrush brush ? CssColor (brush.Color) : CssColor ("ApplicationBackgroundBrush", Colors.White),
				["ink"] = CssColor ("TextFillColorPrimaryBrush", Colors.Black),
				["border"] = CssColor ("MessageTableBorder", Color.FromRgb (0xA0, 0xA0, 0xA0))
			};

			Run ("editor.setDefaults(" + settings.ToJsonString () + ");");
		}

		string CssColor (string key, Color fallback)
		{
			var color = this.TryFindResource (key, ActualThemeVariant, out var value) ? value switch {
				ISolidColorBrush brush => brush.Color,
				Color plain => plain,
				_ => fallback
			} : fallback;

			return CssColor (color);
		}

		static string CssColor (Color color)
		{
			return $"#{color.R:x2}{color.G:x2}{color.B:x2}";
		}

		void Run (string script)
		{
			if (closed)
				return;

			if (ready.Task.IsCompletedSuccessfully)
				view.ExecuteScript (script);
			else if (!ready.Task.IsCompleted)
				pending.Add (script);
		}

		async Task<T> EvaluateAsync<T> (string script)
		{
			await ready.Task.WaitAsync (TimeSpan.FromSeconds (30));

			return await view.EvaluateAsync<T> (script);
		}

		void OnDocumentLoaded (object? sender, string address)
		{
			if (closed || address != PageUrl || ready.Task.IsCompleted)
				return;

			ApplyDefaults ();
			var scripts = pending.ToArray ();
			pending.Clear ();

			foreach (var script in scripts)
				view.ExecuteScript (script);

			ready.TrySetResult ();
		}

		void OnMessage (object? sender, HtmlMessageEventArgs e)
		{
			if (!e.IsJson || closed)
				return;

			using var data = JsonDocument.Parse (e.Payload);
			var message = data.RootElement;

			switch (message.GetProperty ("type").GetString ()) {
			case "shortcut":
				// Key presses in a native child need not tunnel through its Avalonia window.
				var (key, modifiers) = message.GetProperty ("key").GetString () switch {
					"save" => (Key.S, KeyModifiers.Control),
					"link" => (Key.K, KeyModifiers.Control),
					"attach" => (Key.A, KeyModifiers.Alt),
					"insertLink" => (Key.L, KeyModifiers.Alt),
					"picture" => (Key.P, KeyModifiers.Alt),
					"next" => (Key.Tab, KeyModifiers.None),
					"previous" => (Key.Tab, KeyModifiers.Shift),
					"escape" => (Key.Escape, KeyModifiers.None),
					"suggestPrevious" => (Key.Up, KeyModifiers.None),
					"suggestNext" => (Key.Down, KeyModifiers.None),
					_ => (Key.None, KeyModifiers.None)
				};
				if (key != Key.None && IsEffectivelyEnabled) {
					view.FocusPage ();
					RaiseEvent (new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = key, KeyModifiers = modifiers });
				}
				break;
			case "state":
				State = new HtmlEditorState (message.GetProperty ("bold").GetBoolean (), message.GetProperty ("italic").GetBoolean (),
					message.GetProperty ("underline").GetBoolean (), message.GetProperty ("strike").GetBoolean (),
					message.GetProperty ("subscript").GetBoolean (), message.GetProperty ("superscript").GetBoolean (),
					message.GetProperty ("bullets").GetBoolean (), message.GetProperty ("numbering").GetBoolean (),
					message.GetProperty ("family").GetString () ?? "", message.GetProperty ("size").GetDouble (),
					message.GetProperty ("link").GetBoolean (), message.GetProperty ("empty").GetBoolean (),
					message.GetProperty ("align").GetString () ?? "", message.GetProperty ("rtl").GetBoolean (),
					message.GetProperty ("color").GetString () ?? "");
				StateChanged?.Invoke (this, State);
				break;
			case "changed":
				ContentChanged?.Invoke (this, EventArgs.Empty);
				break;
			case "emoji":
				var caret = new Rect (message.GetProperty ("x").GetDouble (), message.GetProperty ("y").GetDouble (), 1, message.GetProperty ("height").GetDouble ());
				EmojiQuery?.Invoke (this, new HtmlEmojiQueryEventArgs (message.GetProperty ("before").GetString () ?? "", caret));
				break;
			case "emojiClose":
				EmojiClosed?.Invoke (this, EventArgs.Empty);
				break;
			case "paste":
				PasteRequested?.Invoke (this, new HtmlPasteEventArgs (message.GetProperty ("html").GetString () ?? "", message.GetProperty ("text").GetString () ?? ""));
				break;
			}
		}
	}
}
