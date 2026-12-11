// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace DoodleMail.Desktop {
	public partial class ComposerWindow
	{
		const string EmojiHost = "emoji.doodlemail.invalid";
		const string EmojiPage = "https://" + EmojiHost + "/picker.html";
		sealed record EmojiEntry (string Group, string Subgroup, string Glyph, string Name, string? Alias);
		static EmojiEntry[]? emojiCatalog;
		WebView2? emojiBrowser;

		void UpdateEmojiTheme ()
		{
			if (emojiBrowser?.CoreWebView2 is { } core)
				core.Profile.PreferredColorScheme = SystemParameters.HighContrast ? CoreWebView2PreferredColorScheme.Auto :
					IsDarkCompose ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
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

		async void OnToggleEmojiPane (object sender, RoutedEventArgs e)
		{
			if (EmojiPane.IsVisible) {
				CloseEmojiPane ();
				return;
			}

			EmojiColumn.Width = new GridLength (1, GridUnitType.Star);
			EmojiPane.Visibility = Visibility.Visible;

			if (emojiBrowser != null) {
				emojiBrowser.Focus ();
				return;
			}

			var folder = Path.Combine (AppContext.BaseDirectory, "Assets", "Emoji");
			var browser = new WebView2 {
				AllowExternalDrop = false,
				CreationProperties = new CoreWebView2CreationProperties {
					ProfileName = "EmojiPicker",
					UserDataFolder = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "ReaderWebView")
				}
			};

			emojiBrowser = browser;
			EmojiBrowserHost.Children.Add (browser);

			try {
				emojiCatalog ??= LoadEmojiCatalog (folder);

				await browser.EnsureCoreWebView2Async ();

				if (emojiBrowser != browser)
					return;

				var core = browser.CoreWebView2;

				UpdateEmojiTheme ();

				core.Settings.AreHostObjectsAllowed = false;
				core.Settings.AreDevToolsEnabled = false;
				core.Settings.AreDefaultContextMenusEnabled = false;
				core.SetVirtualHostNameToFolderMapping (EmojiHost, folder, CoreWebView2HostResourceAccessKind.Deny);
				core.NavigationStarting += (_, args) => args.Cancel = args.Uri != EmojiPage;
				core.NewWindowRequested += (_, args) => args.Handled = true;
				core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
				core.DownloadStarting += (_, args) => args.Cancel = true;
				core.NavigationCompleted += (_, args) => {
					if (!args.IsSuccess && emojiBrowser == browser)
						Status.Text = "Cannot display emoji picker: " + args.WebErrorStatus;
				};
				core.WebMessageReceived += OnEmojiMessage;
				core.Navigate (EmojiPage);
			} catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or COMException or WebView2RuntimeNotFoundException or InvalidDataException) {
				if (emojiBrowser == browser) {
					DisposeEmojiBrowser ();
					CloseEmojiPane ();
					Status.Text = "Cannot open emoji picker: " + ex.Message;
				}
			}
		}

		void OnEmojiMessage (object? sender, CoreWebView2WebMessageReceivedEventArgs e)
		{
			if (e.Source != EmojiPage || emojiBrowser?.CoreWebView2 is not { } core || emojiCatalog == null)
				return;

			string value = e.TryGetWebMessageAsString ();

			if (value == "ready") {
				core.PostWebMessageAsJson (JsonSerializer.Serialize (emojiCatalog));

				if (EmojiPane.IsVisible)
					emojiBrowser.Focus ();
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
			browser.Dispose ();
		}

		void CloseEmojiPane ()
		{
			EmojiPane.Visibility = Visibility.Collapsed;
			EmojiColumn.Width = new GridLength (0);

			if (FormatList.SelectedIndex == 0)
				HtmlField.Focus ();
			else
				BodyField.Focus ();
		}
	}
}
