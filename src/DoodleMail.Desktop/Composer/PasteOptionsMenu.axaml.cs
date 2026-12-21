// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using AngleSharp.Html.Parser;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Offers plain and formatted paste for the text box or HTML editor that had the keyboard focus.
	/// </summary>
	/// <remarks>
	/// Pastes typed into the HTML editor arrive through <see cref="HtmlEditor.PasteRequested"/>; the owner passes them to
	/// <see cref="PasteIntoEditor"/> with its paste preference. The menu's own commands read the system clipboard.
	/// </remarks>
	public partial class PasteOptionsMenu : ContextMenu
	{
		static readonly string[] htmlFormats = ["text/html", "HTML Format"];
		static readonly string[] rtfFormats = ["text/rtf", "Rich Text Format"];

		HtmlEditor? editor;

		/// <summary>
		/// Initializes the shared clipboard menu.
		/// </summary>
		/// <remarks>
		/// Clipboard formats are checked when the menu opens, not at construction. Attach the editor before opening the menu.
		/// </remarks>
		public PasteOptionsMenu ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Gets the context menu style key, so that the menu keeps the theme's context menu appearance.
		/// </summary>
		/// <value>The <see cref="ContextMenu"/> type.</value>
		protected override Type StyleKeyOverride => typeof (ContextMenu);

		/// <summary>
		/// Reports clipboard errors for display in the owning window.
		/// </summary>
		internal event Action<string>? PasteFailed;

		/// <summary>
		/// Gets or sets the element that had the keyboard focus when the menu was opened.
		/// </summary>
		/// <remarks>
		/// A text box receives plain text; anything else, including the editor page, targets the attached editor.
		/// </remarks>
		/// <value>The previously focused element, or null to use the attached editor if visible.</value>
		internal IInputElement? Target { get; set; }

		/// <summary>
		/// Sets the HTML editor that formatted pastes go to.
		/// </summary>
		/// <param name="editor">The editor whose window provides the clipboard for the menu.</param>
		internal void Attach (HtmlEditor editor)
		{
			this.editor = editor;
		}

		TextBox? TextTarget => Target as TextBox ?? (Target as Control)?.FindAncestorOfType<TextBox> ();

		HtmlEditor? EditorTarget => TextTarget == null && editor is { IsVisible: true } ? editor : null;

		/// <summary>
		/// Checks clipboard formats when the paste menu opens directly or as a submenu of More.
		/// </summary>
		/// <param name="sender">The paste menu or its submenu in More.</param>
		/// <param name="e">The menu opening event.</param>
		internal async void OnPasteOpened (object? sender, RoutedEventArgs e)
		{
			bool formatted = false, text = false;

			KeepPaste.IsEnabled = MergePaste.IsEnabled = false;
			TextOnlyPaste.IsEnabled = TextTarget != null || EditorTarget != null;

			if (TopLevel.GetTopLevel (editor)?.Clipboard is not { } clipboard)
				return;

			try {
				var formats = await FormatNamesAsync (clipboard);

				text = formats.Any (format => format is "text/plain" or "UTF8_STRING" or "STRING" or "TEXT" or "Text" or "UnicodeText" or "public.utf8-plain-text");
				formatted = EditorTarget != null && formats.Any (format => htmlFormats.Contains (format) || rtfFormats.Contains (format));
			} catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.ExternalException) {
				PasteFailed?.Invoke ("Cannot read the clipboard: " + ex.Message);
			}

			KeepPaste.IsEnabled = MergePaste.IsEnabled = formatted;
			TextOnlyPaste.IsEnabled = text && (TextTarget != null || EditorTarget != null);
		}

		async void OnTextOnlyPaste (object? sender, RoutedEventArgs e)
		{
			if (TextTarget is { } box) {
				box.Paste ();
				return;
			}

			if (EditorTarget is not { } target || TopLevel.GetTopLevel (target)?.Clipboard is not { } clipboard)
				return;

			try {
				var text = await clipboard.TryGetTextAsync ();

				PasteIntoEditor (target, "", text ?? "", HtmlPasteMode.TextOnly);
			} catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.ExternalException) {
				PasteFailed?.Invoke ("Cannot paste clipboard text: " + ex.Message);
			}
		}

		async void OnFormattedPaste (object? sender, RoutedEventArgs e)
		{
			if (EditorTarget is not { } target)
				return;

			await PasteClipboardAsync (target, sender == MergePaste ? HtmlPasteMode.MergeFormatting : HtmlPasteMode.KeepSourceFormatting);
		}

		/// <summary>
		/// Pastes the system clipboard into an editor with the given mode, falling back to plain text.
		/// </summary>
		/// <remarks>
		/// Formatted paste prefers HTML and converts RTF if HTML is unavailable. Unsupported content and clipboard
		/// read failures are reported through <see cref="PasteFailed"/>.
		/// </remarks>
		/// <param name="target">The editor whose window supplies the clipboard and whose selection receives the paste.</param>
		/// <param name="mode">Whether to preserve source formatting, merge formatting or insert only plain text.</param>
		/// <returns>A task that completes after the paste attempt, or immediately if the editor has no clipboard.</returns>
		internal async Task PasteClipboardAsync (HtmlEditor target, HtmlPasteMode mode)
		{
			if (TopLevel.GetTopLevel (target)?.Clipboard is not { } clipboard)
				return;

			try {
				var html = mode == HtmlPasteMode.TextOnly ? null : await ReadHtmlAsync (clipboard);
				var text = await clipboard.TryGetTextAsync ();

				PasteIntoEditor (target, html ?? "", text ?? "", mode);
			} catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or FormatException or System.Runtime.InteropServices.ExternalException) {
				PasteFailed?.Invoke ("Cannot paste formatted text: " + ex.Message);
			}
		}

		/// <summary>
		/// Applies a paste preference to clipboard data, falling back to plain text when there is no usable formatted text.
		/// </summary>
		/// <param name="target">The editor receiving the paste.</param>
		/// <param name="html">The clipboard HTML, possibly with a Windows clipboard header, or an empty string.</param>
		/// <param name="text">The clipboard text, or an empty string.</param>
		/// <param name="mode">Whether to keep the source formatting, merge it with the formatting at the caret, or paste text only.</param>
		internal void PasteIntoEditor (HtmlEditor target, string html, string text, HtmlPasteMode mode)
		{
			if (mode != HtmlPasteMode.TextOnly && Fragment (html) is { } fragment) {
				target.InsertHtml (fragment, null, mode == HtmlPasteMode.MergeFormatting);
				target.FocusEditor ();
			} else if (text.Length > 0) {
				target.InsertText (text.ReplaceLineEndings ("\n"));
				target.FocusEditor ();
			} else {
				PasteFailed?.Invoke ("The clipboard does not contain supported text.");
			}
		}

		/// <summary>
		/// Extracts the pasted fragment from clipboard HTML, or returns null when it has no text.
		/// </summary>
		static string? Fragment (string markup)
		{
			if (string.IsNullOrWhiteSpace (markup))
				return null;

			const string startMarker = "<!--StartFragment-->", endMarker = "<!--EndFragment-->";
			int start = markup.IndexOf (startMarker, StringComparison.OrdinalIgnoreCase);
			int end = markup.LastIndexOf (endMarker, StringComparison.OrdinalIgnoreCase);
			int tag = markup.IndexOf ('<');
			string html;

			if (start >= 0 && end >= start + startMarker.Length)
				html = markup[(start + startMarker.Length)..end];
			else if (markup.StartsWith ("Version:", StringComparison.OrdinalIgnoreCase) && tag >= 0)
				html = markup[tag..];
			else
				html = markup;

			using var parsed = new HtmlParser ().ParseDocument (html);

			return string.IsNullOrWhiteSpace (parsed.Body?.TextContent) ? null : html;
		}

		static async Task<string?> ReadHtmlAsync (IClipboard clipboard)
		{
			var formats = await FormatNamesAsync (clipboard);

			foreach (var format in htmlFormats) {
				if (formats.Contains (format) && Decode (await clipboard.TryGetValueAsync (DataFormat.CreateBytesPlatformFormat (format))) is { } html)
					return html;
			}

			foreach (var format in rtfFormats) {
				if (formats.Contains (format) && Decode (await clipboard.TryGetValueAsync (DataFormat.CreateBytesPlatformFormat (format))) is { } rtf)
					return new RtfToHtml { OutputHtmlFragment = true }.Convert (rtf);
			}

			return null;
		}

		// Platform format names such as text/html, plus "Text" when the clipboard offers Avalonia's text format.
		static async Task<List<string>> FormatNamesAsync (IClipboard clipboard)
		{
			var formats = await clipboard.GetDataFormatsAsync ();
			var names = formats.Select (format => format.Identifier).ToList ();
			if (formats.Contains (DataFormat.Text))
				names.Add ("Text");
			return names;
		}

		static string? Decode (object? data)
		{
			return data switch {
				string text => text,
				byte[] { Length: >= 2 } bytes when bytes[0] == 0xFF && bytes[1] == 0xFE => Encoding.Unicode.GetString (bytes, 2, bytes.Length - 2),
				byte[] bytes => Encoding.UTF8.GetString (bytes).TrimEnd ('\0'),
				_ => null
			};
		}
	}
}
