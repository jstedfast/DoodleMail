// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text.RegularExpressions;

namespace DoodleMail.Desktop.Web {
	/// <summary>
	/// Packages the application's editor and picker assets without exposing a file or network origin to either page.
	/// </summary>
	/// <remarks>
	/// Only bundled templates and scripts belong in these pages. Both pages receive the host
	/// message bridge and must use the script nonce of the view that will load them.
	/// </remarks>
	internal static class TrustedComposerPage
	{
		/// <summary>
		/// Builds the editor's empty document. Message content is inserted separately, after sanitization.
		/// </summary>
		/// <param name="nonce">Script nonce from the destination <see cref="HtmlView"/>.</param>
		/// <returns>The editor template with its styles, script and message bridge embedded.</returns>
		/// <exception cref="IOException">
		/// An editor asset is missing or could not be read.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to an editor asset was denied.
		/// </exception>
		internal static string Editor (string nonce)
		{
			var folder = Path.Combine (AppContext.BaseDirectory, "Assets", "Editor");

			return Build (folder, "editor", File.ReadAllText (Path.Combine (folder, "editor.css")), nonce);
		}

		/// <summary>
		/// Builds the picker document with the bundled emoji font subsets embedded in its stylesheet.
		/// </summary>
		/// <param name="folder">Trusted asset directory containing the picker template, script, stylesheets and font subsets.</param>
		/// <param name="nonce">Script nonce from the destination <see cref="HtmlView"/>.</param>
		/// <returns>A self-contained picker document with data URLs for the referenced font subsets.</returns>
		/// <exception cref="IOException">
		/// A picker asset or referenced font subset is missing or could not be read.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to a picker asset or font subset was denied.
		/// </exception>
		internal static string Emoji (string folder, string nonce)
		{
			var font = File.ReadAllText (Path.Combine (folder, "font.css"));
			var css = Regex.Replace (font, @"url\((noto-[0-9]+\.woff2)\)", match =>
				"url(data:font/woff2;base64," + Convert.ToBase64String (File.ReadAllBytes (Path.Combine (folder, match.Groups[1].Value))) + ")");

			return Build (folder, "picker", css + "\n" + File.ReadAllText (Path.Combine (folder, "picker.css")), nonce);
		}

		static string Build (string folder, string name, string css, string nonce)
		{
			var template = File.ReadAllText (Path.Combine (folder, name + ".html"));
			var script = File.ReadAllText (Path.Combine (folder, name + ".js"));

			return template.Replace ("{{nonce}}", nonce)
				.Replace ("/* bridge */", HtmlView.BridgeScript)
				.Replace ("/* script */", script)
				.Replace ("/* styles */", css);
		}
	}
}
