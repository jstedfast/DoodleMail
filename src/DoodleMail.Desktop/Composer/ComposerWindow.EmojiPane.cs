// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Desktop.Web;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		const string EmojiPage = "https://emoji.doodlemail.invalid/picker.html";
		/// <summary>
		/// Describes one Unicode emoji sequence or component offered by the composer picker.
		/// </summary>
		/// <remarks>
		/// The picker returns a catalog index, so the composer inserts the original sequence rather than text from the page.
		/// </remarks>
		/// <param name="Group">The Unicode category containing the entry.</param>
		/// <param name="Subgroup">The more specific classification within the group.</param>
		/// <param name="Glyph">The complete Unicode sequence to insert, including any modifiers or joiners.</param>
		/// <param name="Name">The English name from the bundled Unicode catalog.</param>
		/// <param name="Alias">The matching composer shortcut, or null if none is defined.</param>
		internal sealed record EmojiEntry (string Group, string Subgroup, string Glyph, string Name, string? Alias);
		static EmojiEntry[]? emojiCatalog;
		HtmlView? emojiBrowser;
		bool emojiPageLoaded;

		void UpdateEmojiTheme ()
		{
			// The page follows a light or dark color scheme chosen by the host rather than the system preference.
			if (emojiPageLoaded)
				emojiBrowser?.PostMessageAsJson (new JsonObject { ["dark"] = !SystemTheme.HighContrast && IsDarkCompose }.ToJsonString ());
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

			var browser = new HtmlView ();
			string html;

			try {
				emojiCatalog ??= LoadEmojiCatalog (folder);
				html = TrustedComposerPage.Emoji (folder, browser.ScriptNonce);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
				browser.Close ();
				CloseEmojiPane ();
				Status.Text = "Cannot open emoji picker: " + ex.Message;
				return;
			}

			browser.DocumentLoaded += OnEmojiLoaded;
			browser.DocumentFailed += (_, _) => {
				if (browser != emojiBrowser)
					return;

				DisposeEmojiBrowser ();
				CloseEmojiPane ();
				Status.Text = "Cannot open emoji picker: the native web view could not load.";
			};
			browser.MessageReceived += OnEmojiMessage;
			emojiBrowser = browser;
			EmojiBrowserHost.Children.Add (browser);
			browser.LoadHtml (EmojiPage, html);
		}

		/// <summary>
		/// Delivers the catalog after the installed picker's message listener is ready.
		/// </summary>
		void OnEmojiLoaded (object? sender, string address)
		{
			if (address != EmojiPage || sender != emojiBrowser || emojiBrowser is not { } browser)
				return;

			emojiPageLoaded = true;
			UpdateEmojiTheme ();
			browser.PostMessageAsJson (JsonSerializer.Serialize (emojiCatalog, ScriptJson.Default.EmojiEntryArray));

			if (EmojiPane.IsVisible)
				browser.FocusPage ();
		}

		void OnEmojiMessage (object? sender, HtmlMessageEventArgs e)
		{
			if (sender != emojiBrowser || emojiBrowser == null || emojiCatalog == null || e.TryGetString () is not { } value)
				return;

			if (EmojiPane.IsVisible && value == "close") {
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
			emojiPageLoaded = false;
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
