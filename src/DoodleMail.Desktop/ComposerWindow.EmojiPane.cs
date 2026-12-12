// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Desktop.Web;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		const string EmojiHost = "emoji.doodlemail.invalid";
		const string EmojiPage = "https://" + EmojiHost + "/picker.html";
		sealed record EmojiEntry (string Group, string Subgroup, string Glyph, string Name, string? Alias);
		static EmojiEntry[]? emojiCatalog;
		HtmlView? emojiBrowser;

		void UpdateEmojiTheme ()
		{
			// The page follows a light or dark color scheme chosen by the host rather than the system preference.
			emojiBrowser?.PostMessageAsJson (JsonSerializer.Serialize (new { dark = !SystemTheme.HighContrast && IsDarkCompose }));
		}

		static EmojiEntry[] LoadEmojiCatalog (string folder)
		{
			var entries = new List<EmojiEntry> ();
			string group = "", subgroup = "";

			foreach (var line in File.ReadLines (Path.Combine (folder, "emoji-test.txt"))) {
				if (line.StartsWith ("# group: ", StringComparison.Ordinal)) {
					group = line[9..];
				} else if (line.StartsWith ("# subgroup: ", StringComparison.Ordinal)) {
					subgroup = line[12..];
				} else if (line.Length > 0 && line[0] != '#') {
					int separator = line.IndexOf (';');
					int comment = line.IndexOf ('#', separator + 1);

					if (separator < 0 || comment < 0 || group.Length == 0)
						throw new InvalidDataException ("Invalid Unicode emoji catalog entry.");

					if (line[(separator + 1)..comment].Trim () is not ("fully-qualified" or "component"))
						continue;

					// The comment contains the actual sequence, emoji version, and English name.
					var fields = line[(comment + 1)..].Trim ().Split (' ', 3, StringSplitOptions.RemoveEmptyEntries);

					if (fields.Length != 3)
						throw new InvalidDataException ("Missing Unicode emoji name.");

					entries.Add (new EmojiEntry (group, subgroup, fields[0], fields[2],
						emojiAliases.FirstOrDefault (alias => alias.Glyph == fields[0])?.Alias));
				}
			}
			return entries.Count > 0 ? entries.ToArray () : throw new InvalidDataException ("Empty Unicode emoji catalog.");
		}

		void OnToggleEmojiPane (object? sender, RoutedEventArgs e)
		{
			if (EmojiPane.IsVisible) {
				CloseEmojiPane ();
				return;
			}

			BodyGrid.ColumnDefinitions[1].Width = new GridLength (1, GridUnitType.Star);
			EmojiPane.IsVisible = true;

			if (emojiBrowser != null) {
				emojiBrowser.FocusPage ();
				return;
			}

			var folder = Path.Combine (AppContext.BaseDirectory, "Assets", "Emoji");

			try {
				emojiCatalog ??= LoadEmojiCatalog (folder);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
				CloseEmojiPane ();
				Status.Text = "Cannot open emoji picker: " + ex.Message;
				return;
			}

			var browser = new HtmlView (enableScripts: true, enableContextMenu: false);

			browser.ResourceRequested = request => ServeEmojiFile (folder, request);
			browser.NavigationStarting = navigation => navigation.Url == EmojiPage;
			browser.MessageReceived += OnEmojiMessage;
			emojiBrowser = browser;
			EmojiBrowserHost.Children.Add (browser);
			browser.Navigate (EmojiPage);
		}

		/// <summary>
		/// Serves the picker page, its script, styles and fonts from the Emoji asset folder, and nothing else.
		/// </summary>
		/// <remarks>
		/// Runs on a Chromium thread; it only reads files that never change while the application runs.
		/// </remarks>
		static HtmlResource? ServeEmojiFile (string folder, HtmlResourceRequest request)
		{
			if (!Uri.TryCreate (request.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != EmojiHost)
				return null;

			var name = uri.AbsolutePath.TrimStart ('/');

			if (name == "bridge.js")
				return new HtmlResource (Encoding.UTF8.GetBytes (HtmlView.BridgeScript), "text/javascript");

			var type = Path.GetExtension (name) switch {
				".html" => "text/html",
				".js" => "text/javascript",
				".css" => "text/css",
				".woff2" => "font/woff2",
				_ => null
			};

			if (type == null || name.Contains ('/') || name.Contains ('\\') || name.Contains (".."))
				return null;

			var path = Path.Combine (folder, name);

			return File.Exists (path) ? new HtmlResource (File.ReadAllBytes (path), type) : null;
		}

		void OnEmojiMessage (object? sender, HtmlMessageEventArgs e)
		{
			if (sender != emojiBrowser || emojiBrowser is not { } browser || emojiCatalog == null || e.TryGetString () is not { } value)
				return;

			if (value == "ready") {
				UpdateEmojiTheme ();
				browser.PostMessageAsJson (JsonSerializer.Serialize (emojiCatalog));

				if (EmojiPane.IsVisible)
					browser.FocusPage ();
			} else if (EmojiPane.IsVisible && value == "close") {
				CloseEmojiPane ();
			} else if (EmojiPane.IsVisible && int.TryParse (value, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < emojiCatalog.Length) {
				InsertEmoji (emojiCatalog[index].Glyph);
			}
		}

		void DisposeEmojiBrowser ()
		{
			if (emojiBrowser is not { } browser)
				return;

			emojiBrowser = null;
			EmojiBrowserHost.Children.Remove (browser);
			browser.Close ();
		}

		void CloseEmojiPane ()
		{
			EmojiPane.IsVisible = false;
			BodyGrid.ColumnDefinitions[1].Width = new GridLength (0);
			FocusBody ();
		}
	}
}
