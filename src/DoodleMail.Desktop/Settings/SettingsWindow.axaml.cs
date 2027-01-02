// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DoodleMail.Desktop.Web;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using MimeKit.Text;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Manages saved accounts and reading-pane preferences.
	/// </summary>
	/// <remarks>
	/// Account changes are handed back to the host; the settings window also lets the user
	/// choose the remote folders used for sent mail and drafts.
	/// </remarks>
	internal partial class SettingsWindow : Window
	{
		/// <summary>
		/// Pairs an editable account with the labels and provider icon shown in the account list.
		/// </summary>
		/// <remarks>
		/// The address, service label and icon are presentation values. Account operations use the underlying profile rather than matching the displayed address.
		/// </remarks>
		/// <param name="Account">The account selected for editing or removal.</param>
		/// <param name="Address">Address label displayed for the account.</param>
		/// <param name="Service">Provider label, or the protocol and host for other accounts.</param>
		/// <param name="Icon">Provider image loaded from the application's Avalonia resources.</param>
		/// <param name="CanReorder">Whether another account is available to move this one past.</param>
		internal sealed record AccountRow (MailAccount Account, string Address, string Service, IImage Icon, bool CanReorder)
		{
			/// <summary>
			/// Gets the account description followed by its address, or just the address when no distinct description is set.
			/// </summary>
			/// <value>The address alone or a label of the form <c>description (address)</c>.</value>
			public string Title {
				get {
					var description = Account.Description.Trim ();

					return description.Length == 0 || StringComparer.OrdinalIgnoreCase.Equals (description, Address) ?
						Address : $"{description} ({Address})";
				}
			}
		}

		/// <summary>
		/// Identifies a searchable setting and the existing control to focus when it is chosen.
		/// </summary>
		/// <remarks>
		/// The page and control belong to this settings window. Search results navigate to those
		/// instances so the user can continue editing the same pending values.
		/// </remarks>
		/// <param name="Label">The navigation path displayed in search results.</param>
		/// <param name="Keywords">Additional terms that match this setting without appearing in its label.</param>
		/// <param name="Page">The tab to select before navigating to the setting.</param>
		/// <param name="Target">The control to bring into view and focus.</param>
		internal sealed record SearchEntry (string Label, string Keywords, TabItem Page, Control Target);

		/// <summary>
		/// Pairs a language or timestamp format with its display label.
		/// </summary>
		/// <remarks>
		/// Only the key is persisted. The label can change without changing the saved choice.
		/// </remarks>
		/// <param name="Key">The culture name or format string stored in preferences.</param>
		/// <param name="Value">The language name or sample timestamp displayed by the picker.</param>
		internal sealed record FormatChoice (string Key, string Value);

		SearchEntry[] searchEntries = [];

		readonly Func<MailAccount, byte[]?, byte[]?, bool, Task<List<MailAccount>>> saveAccount;
		readonly Func<Window, MailAccount, Task<List<MailAccount>>> deleteAccount;
		readonly Func<Window, Task<List<MailAccount>?>> addAccount;
		readonly Action applySenderPhotos;
		readonly Action<bool> setLayout;
		readonly AccountBook book;
		readonly LocalStore archive;

		readonly Dictionary<Guid, (MailSignature[] Saved, MailSignature[] Current)> accountSignatures = [];
		string[] savedImageHosts = [];
		bool showingTypography;
		bool smtpPrefilled;
		CancellationTokenSource? senderRefresh;

		bool closeConfirmed;
		bool removingAccount;
		TranslateTransform footerSlide = new TranslateTransform ();

		void OnSettingsOpened (object? sender, EventArgs e)
		{
			ThemePalette.ApplySettingsSurfaces (this);
		}

		void OnThemeVariantChanged (object? sender, EventArgs e)
		{
			// Includes system mode: the window's actual variant follows the platform when the app uses the default variant.
			Dispatcher.UIThread.Post (() => ThemePalette.ApplySettingsSurfaces (this));
		}

		/// <summary>
		/// Initializes account, reading pane, and composition preferences.
		/// </summary>
		/// <remarks>
		/// Account changes run through the host callbacks so the settings list can reflect the resulting profiles.
		/// </remarks>
		/// <param name="book">Account book used to populate the initial list.</param>
		/// <param name="archive">The host-owned local archive for POP3 rules and their destinations.</param>
		/// <param name="below">Whether the reader starts below the list.</param>
		/// <param name="setLayout">Applies the chosen reading pane position.</param>
		/// <param name="applySenderPhotos">Refreshes sender photos after the permissions are saved.</param>
		/// <param name="addAccount">Runs account setup with the dialog as owner.</param>
		/// <param name="saveAccount">Saves profile and credential changes and returns the refreshed account list.</param>
		/// <param name="deleteAccount">Removes a confirmed account and returns the resulting list.</param>
		internal SettingsWindow (AccountBook book, LocalStore archive, bool below, Action<bool> setLayout, Action applySenderPhotos, Func<Window, Task<List<MailAccount>?>> addAccount,
			Func<MailAccount, byte[]?, byte[]?, bool, Task<List<MailAccount>>> saveAccount, Func<Window, MailAccount, Task<List<MailAccount>>> deleteAccount)
		{
			InitializeComponent ();
			InitializeScout ();

			var providers = string.Join (' ', ScoutProvider.Items.OfType<ScoutProviderRow> ().Select (item => item.Name));

			searchEntries = [
				new SearchEntry (Localization.Settings.SearchContactFirstName, Localization.Settings.KeywordsContactFirstName, PeopleTab, ContactFirstName),
				new SearchEntry (Localization.Settings.SearchAddAccountButton, Localization.Settings.KeywordsAddAccountButton, AccountsTab, AddAccountButton),
				new SearchEntry (Localization.Settings.SearchDisplayLanguage, Localization.Settings.KeywordsDisplayLanguage, GeneralTab, DisplayLanguage),
				new SearchEntry (Localization.Settings.SearchDateFormat, Localization.Settings.KeywordsDateFormat, GeneralTab, DateFormat),
				new SearchEntry (Localization.Settings.SearchTimeFormat, Localization.Settings.KeywordsTimeFormat, GeneralTab, TimeFormat),
				new SearchEntry (Localization.Settings.SearchWindowsTimeZone, Localization.Settings.KeywordsWindowsTimeZone, GeneralTab, WindowsTimeZone),
				new SearchEntry (Localization.Settings.SearchAppearanceNav, Localization.Settings.KeywordsAppearanceNav, GeneralTab, AppearanceNav),
				new SearchEntry (Localization.Settings.SearchAccessibilityNav, Localization.Settings.KeywordsAccessibilityNav, GeneralTab, AccessibilityNav),
				new SearchEntry (Localization.Settings.SearchAppVersion, Localization.Settings.KeywordsAppVersion, GeneralTab, AppVersion),
				new SearchEntry (Localization.Settings.SearchNotificationsNav, Localization.Settings.KeywordsNotificationsNav, GeneralTab, NotificationsNav),
				new SearchEntry (Localization.Settings.SearchRightPane, Localization.Settings.KeywordsRightPane, MailTab, RightPane),
				new SearchEntry (Localization.Settings.SearchShowFavorites, Localization.Settings.KeywordsShowFavorites, MailTab, ShowFavorites),
				new SearchEntry (Localization.Settings.SearchAlphabeticalFolders, Localization.Settings.KeywordsAlphabeticalFolders, MailTab, AlphabeticalFolders),
				new SearchEntry (Localization.Settings.SearchAlwaysShowBcc, Localization.Settings.KeywordsAlwaysShowBcc, MailTab, AlwaysShowBcc),
				new SearchEntry (Localization.Settings.SearchAlwaysShowFrom, Localization.Settings.KeywordsAlwaysShowFrom, MailTab, AlwaysShowFrom),
				new SearchEntry (Localization.Settings.SearchOpenNeither, Localization.Settings.KeywordsOpenNeither, MailTab, OpenNeither),
				new SearchEntry (Localization.Settings.SearchImmediateRead, Localization.Settings.KeywordsImmediateRead, MailTab, ImmediateRead),
				new SearchEntry (Localization.Settings.SearchKeepUnreadInFilter, Localization.Settings.KeywordsKeepUnreadInFilter, MailTab, KeepUnreadInFilter),
				new SearchEntry (Localization.Settings.SearchAskReceipt, Localization.Settings.KeywordsAskReceipt, MailTab, AskReceipt),
				new SearchEntry (Localization.Settings.SearchActionConfirmations, Localization.Settings.KeywordsActionConfirmations, MailTab, ActionConfirmations),
				new SearchEntry (Localization.Rules.SearchPath, Localization.Rules.Keywords, MailTab, RuleScope),
				new SearchEntry (Localization.Rules.JunkPath, Localization.Rules.JunkKeywords, MailTab, JunkAccount),
				new SearchEntry (Localization.Settings.SearchEncryptByDefault, Localization.Settings.KeywordsEncryptByDefault, MailTab, EncryptByDefault),
				new SearchEntry (Localization.Settings.SearchSignByDefault, Localization.Settings.KeywordsSignByDefault, MailTab, SignByDefault),
				new SearchEntry (Localization.Settings.SearchOpenDigitalIdImport, Localization.Settings.KeywordsOpenDigitalIdImport, MailTab, OpenDigitalIdImport),
				new SearchEntry (Localization.Settings.SearchOpenDigitalIdExport, Localization.Settings.KeywordsOpenDigitalIdExport, MailTab, OpenDigitalIdExport),
				new SearchEntry (Localization.Settings.SearchAutoEncryptOpenPgp, Localization.Settings.KeywordsAutoEncryptOpenPgp, MailTab, AutoEncryptOpenPgp),
				new SearchEntry (Localization.Settings.SearchKeysHeading, Localization.Settings.KeywordsKeysHeading, MailTab, KeysHeading),
				new SearchEntry (Localization.Settings.SearchMediumDensity, Localization.Settings.KeywordsMediumDensity, MailTab, MediumDensity),
				new SearchEntry (Localization.Settings.SearchGroupConversations, Localization.Settings.KeywordsGroupConversations, MailTab, GroupConversations),
				new SearchEntry (Localization.Settings.SearchGroupThreads, Localization.Settings.KeywordsGroupThreads, MailTab, GroupThreads),
				new SearchEntry (Localization.Settings.SearchReaderShowAll, Localization.Settings.KeywordsReaderShowAll, MailTab, ReaderShowAll),
				new SearchEntry (Localization.Settings.SearchReaderNewestTop, Localization.Settings.KeywordsReaderNewestTop, MailTab, ReaderNewestTop),
				new SearchEntry (Localization.Settings.SearchSenderImages, Localization.Settings.KeywordsSenderImages, MailTab, SenderImages),
				new SearchEntry (Localization.Settings.SearchPreviewChoice, Localization.Settings.KeywordsPreviewChoice, MailTab, PreviewChoice),
				new SearchEntry (Localization.Settings.SearchSenderFirstChoice, Localization.Settings.KeywordsSenderFirstChoice, MailTab, SenderFirstChoice),
				new SearchEntry (Localization.Settings.SearchDateHeaders, Localization.Settings.KeywordsDateHeaders, MailTab, DateHeaders),
				new SearchEntry (Localization.Settings.SearchBimiLogos, Localization.Settings.KeywordsBimiLogos, MailTab, BimiLogos),
				new SearchEntry (Localization.Settings.SearchGravatarPhotos, Localization.Settings.KeywordsGravatarPhotos, MailTab, GravatarPhotos),
				new SearchEntry (Localization.Settings.SearchSenderFavicons, Localization.Settings.KeywordsSenderFavicons, MailTab, SenderFavicons),
				new SearchEntry (Localization.Settings.SearchImageHostName, Localization.Settings.KeywordsImageHostName, MailTab, ImageHostName),
				new SearchEntry (Localization.Settings.SearchGmailSearch, Localization.Settings.KeywordsGmailSearch, MailTab, GmailSearch),
				new SearchEntry (Localization.Settings.SearchSemanticSetup, Localization.Settings.KeywordsSemanticSetup, AiTab, SemanticSetup),
				new SearchEntry (Localization.Settings.SearchScout, $"{Localization.Settings.KeywordsScout} {providers}", AiTab, ScoutProvider),
				new SearchEntry (Localization.Settings.SearchAgentAccess, Localization.Settings.KeywordsAgentAccess, AiTab, AgentAccess),
				new SearchEntry (Localization.Settings.SearchSemanticHeading, Localization.Settings.KeywordsSemanticHeading, MailTab, SemanticHeading),
				new SearchEntry (Localization.Settings.SearchDownloadForSearch, Localization.Settings.KeywordsDownloadForSearch, MailTab, DownloadForSearch),
				new SearchEntry (Localization.Settings.SearchAutoShowRefinements, Localization.Settings.KeywordsAutoShowRefinements, MailTab, AutoShowRefinements),
				new SearchEntry (Localization.Settings.SearchChooseSearchHighlight, Localization.Settings.KeywordsChooseSearchHighlight, MailTab, ChooseSearchHighlight),
				new SearchEntry (Localization.Settings.SearchReadingFamily, Localization.Settings.KeywordsReadingFamily, MailTab, ReadingFamily),
				new SearchEntry (Localization.Settings.SearchHtmlFormat, Localization.Settings.KeywordsHtmlFormat, MailTab, HtmlFormat),
				new SearchEntry (Localization.Settings.SearchHtmlPasteChoice, Localization.Settings.KeywordsHtmlPasteChoice, MailTab, HtmlPasteChoice),
				new SearchEntry (Localization.Settings.SearchUndoSendDelay, Localization.Settings.KeywordsUndoSendDelay, MailTab, UndoSendDelay),
				new SearchEntry (Localization.Settings.SearchWarnMissingAttachment, Localization.Settings.KeywordsWarnMissingAttachment, MailTab, WarnMissingAttachment),
				new SearchEntry (Localization.Settings.SearchReadQuickAction, Localization.Settings.KeywordsReadQuickAction, MailTab, ReadQuickAction),
				new SearchEntry (Localization.Settings.SearchMoveQuickAction, Localization.Settings.KeywordsMoveQuickAction, MailTab, MoveQuickAction),
				new SearchEntry (Localization.Settings.SearchFlagQuickAction, Localization.Settings.KeywordsFlagQuickAction, MailTab, FlagQuickAction),
				new SearchEntry (Localization.Settings.SearchDeleteQuickAction, Localization.Settings.KeywordsDeleteQuickAction, MailTab, DeleteQuickAction),
				new SearchEntry (Localization.Settings.SearchArchiveQuickAction, Localization.Settings.KeywordsArchiveQuickAction, MailTab, ArchiveQuickAction),
				new SearchEntry (Localization.Settings.SearchCommaRecipientSeparator, Localization.Settings.KeywordsCommaRecipientSeparator, MailTab, CommaRecipientSeparator),
				new SearchEntry (Localization.Settings.SearchSignatureList, Localization.Settings.KeywordsSignatureList, AccountsTab, SignatureList),
				new SearchEntry (Localization.Settings.SearchNewSignatureDefault, Localization.Settings.KeywordsNewSignatureDefault, AccountsTab, NewSignatureDefault),
				new SearchEntry (Localization.Settings.SearchResponseSignatureDefault, Localization.Settings.KeywordsResponseSignatureDefault, AccountsTab, ResponseSignatureDefault),
				new SearchEntry (Localization.Settings.SearchComposeFamily, Localization.Settings.KeywordsComposeFamily, MailTab, ComposeFamily)
			];

			WindowSizePreference.Attach (this, "settingsWindowSize");

			ThemePalette.ApplySettingsSurfaces (this);
			Opened += OnSettingsOpened;
			ActualThemeVariantChanged += OnThemeVariantChanged;
			FooterButtons.RenderTransform = footerSlide;
			ChangeTimeZone.IsVisible = OperatingSystem.IsWindows ();

			SettingsSearch.AddHandler (KeyDownEvent, OnSearchKey, RoutingStrategies.Tunnel);
			SearchResults.AddHandler (KeyDownEvent, OnSearchKey, RoutingStrategies.Tunnel);
			SearchResults.Tapped += OnSearchResultClick;

			foreach (var page in SubpageButtons ()) {
				if (page.IsChecked == true && page.Parent is Panel panel)
					selectedPages[panel] = page;

				page.IsCheckedChanged += OnSubpageCheckedChanged;
			}

			SecureMailNav.IsCheckedChanged += (_, _) => CheckDigitalIdVisibility ();
			AgentsNav.IsCheckedChanged += async (_, _) => {
				if (AgentsNav.IsChecked == true && IsActive)
					await AssistantSetup.RefreshAsync ();
			};
			ComposeFamily.SelectionChanged += (_, _) => UpdateComposePreview ();

			AppVersion.Text = DisplayVersion (typeof (App).Assembly);
			AvaloniaVersion.Text = DisplayVersion (typeof (Avalonia.Application).Assembly);
			MailKitVersion.Text = DisplayVersion (typeof (MailKit.IMailFolder).Assembly);
			MimeKitVersion.Text = DisplayVersion (typeof (MimeKit.MimeMessage).Assembly);

			Servers.SmtpHost.TextChanged += OnOutgoingIdentityChanged;
			Servers.SmtpUser.TextChanged += OnOutgoingIdentityChanged;
			this.book = book;
			this.archive = archive;
			RulesNav.IsCheckedChanged += (_, _) => LoadRulesPage ();
			JunkNav.IsCheckedChanged += (_, _) => LoadJunkPage ();
			RuleList.AddHandler (KeyDownEvent, OnRuleKey, RoutingStrategies.Tunnel);
			Closed += (_, _) => {
				senderRefresh?.Cancel ();
				modelDownload?.Cancel ();
				scoutRequest?.Cancel ();
				ClearPasswords ();
			};
			this.setLayout = setLayout;
			savedBelow = below;
			this.applySenderPhotos = applySenderPhotos;
			ShowSenderPhotos (Preferences.User.SenderPhotos);
			ShowSearchSyntax (Preferences.User.SearchSyntax);
			ShowSemanticSetup ();
			AutoShowRefinements.IsChecked = Preferences.User.AutoShowRefinements;
			DownloadForSearch.IsChecked = Preferences.User.DownloadForSearch;
			SearchCacheSize.Minimum = Preferences.MinimumSearchCacheMiB;
			SearchCacheSize.Maximum = Preferences.MaximumSearchCacheMiB;
			SearchCacheSize.Value = Preferences.User.SearchCacheMiB;
			SearchCacheSize.ValueChanged += OnSearchCacheSize;
			SearchCacheSize.LostFocus += (_, _) => SearchCacheSize.Value ??= Preferences.User.SearchCacheMiB;
			FormattingOptionsMenu.AddHighlightSwatches (SearchHighlightMenu, SetSearchHighlight);
			this.addAccount = addAccount;
			this.saveAccount = saveAccount;
			this.deleteAccount = deleteAccount;
			SetAccounts (book.List ());
			BelowPane.IsChecked = below;
			RightPane.IsChecked = !below;
			ShowAfterMove ();
			ShowListDensity (Preferences.User.Density);
			ShowMessageGrouping (Preferences.User.ListGrouping);
			(Preferences.User.ShowReaderConversation ? ReaderShowAll : ReaderSelectedOnly).IsChecked = true;
			(Preferences.User.ReaderNewestOnTop ? ReaderNewestTop : ReaderNewestBottom).IsChecked = true;
			ShowSenderDisplay (Preferences.User.ListSenderDisplay);
			(Preferences.User.SubjectFirst ? SubjectFirstChoice : SenderFirstChoice).IsChecked = true;
			(Preferences.User.ContactLastNameFirst ? ContactLastName : ContactFirstName).IsChecked = true;
			DateHeaders.IsChecked = Preferences.User.ShowDateHeaders;
			ShowFavorites.IsChecked = Preferences.User.ShowFavorites;
			AlwaysShowBcc.IsChecked = Preferences.User.AlwaysShowBcc;
			AlwaysShowFrom.IsChecked = Preferences.User.AlwaysShowFrom;
			WarnMissingAttachment.IsChecked = Preferences.User.WarnMissingAttachment;
			ReadQuickAction.IsChecked = Preferences.User.ShowReadQuickAction;
			MoveQuickAction.IsChecked = Preferences.User.ShowMoveQuickAction;
			FlagQuickAction.IsChecked = Preferences.User.ShowFlagQuickAction;
			DeleteQuickAction.IsChecked = Preferences.User.ShowDeleteQuickAction;
			ArchiveQuickAction.IsChecked = Preferences.User.ShowArchiveQuickAction;
			UpdateQuickActionAvailability ();
			CommaRecipientSeparator.IsChecked = Preferences.User.UseCommaRecipientSeparator;
			HtmlPasteChoice.SelectedValue = Preferences.User.DefaultHtmlPaste;
			HtmlPasteChoice.SelectionChanged += OnHtmlPasteChanged;
			UndoSendDelay.ItemsSource = Preferences.UndoSendPeriods.Select (seconds => new ComboBoxItem {
				Content = seconds == 0 ? Localization.Settings.Off : Plural.Format (nameof (Localization.Counts.SecondsOther), seconds),
				Tag = seconds
			}).ToArray ();
			UndoSendDelay.SelectedValue = Preferences.User.UndoSendSeconds;
			UndoSendDelay.SelectionChanged += OnUndoSendDelay;
			(Preferences.User.SortFoldersAlphabetically ? AlphabeticalFolders : CustomFolders).IsChecked = true;
			ShowPreviewLayout ();
			SelectMode (Preferences.User.Appearance);
			InitializeAccentSwatches ();
			(Preferences.User.DesktopMailNotifications ? DesktopNotification : NoNotification).IsChecked = true;
			TaskbarEnvelope.IsChecked = Preferences.User.TaskbarEnvelope;
			MailSound.SelectedIndex = Preferences.User.PlayMailSound ? 1 : 0;
			MailSound.SelectionChanged += OnMailSoundChanged;

			DisplayLanguage.ItemsSource = Preferences.DisplayLanguages
				.Select (name => new FormatChoice (name, CultureInfo.GetCultureInfo (name).NativeName))
				.Prepend (new FormatChoice ("", Localization.Settings.SystemDefault)).ToArray ();
			DisplayLanguage.SelectedValue = Preferences.User.DisplayLanguage;
			DisplayLanguage.SelectionChanged += OnDisplayLanguageChanged;

			var sampleDate = new DateTime (2027, 9, 1);
			var selectedPattern = Preferences.User.ReceivedDatePattern;
			DateFormat.ItemsSource = Preferences.ReceivedDatePatterns.Append (selectedPattern).Distinct ()
				.Select (p => new FormatChoice (p, sampleDate.ToString (p, CultureInfo.InvariantCulture))).ToArray ();
			DateFormat.SelectedValue = selectedPattern;

			var morning = new TimeOnly (1, 1);
			var evening = new TimeOnly (23, 59);

			TimeFormat.ItemsSource = Preferences.ReceivedTimePatterns.Select (p => new FormatChoice (p,
				morning.ToString (p, CultureInfo.InvariantCulture) + " - " + evening.ToString (p, CultureInfo.InvariantCulture))).ToArray ();
			TimeFormat.SelectedValue = Preferences.User.ReceivedTimePattern;
			DateFormat.SelectionChanged += OnTimestampFormatChanged;
			TimeFormat.SelectionChanged += OnTimestampFormatChanged;
			Activated += async (_, _) => {
				TimeZoneInfo.ClearCachedData ();
				WindowsTimeZone.Text = TimeZoneInfo.Local.DisplayName;

				if (AiTab.IsSelected && AgentsNav.IsChecked == true)
					await AssistantSetup.RefreshAsync ();
			};

			int delay = Preferences.User.AutoReadSeconds;

			AutoReadDelay.ItemsSource = new[] { 1, 2, 3, 5, 10, 15, 30, 60, delay }.Distinct ().Order ().ToArray ();
			ShowAutoRead ();
			ShowReadReceipts ();
			savedImageHosts = Preferences.User.TrustedImageHosts;
			ShowImageHosts (savedImageHosts);
			ImageHostName.TextChanged += (_, _) => ImageHostError.Text = null;
			ActionConfirmations.IsChecked = Preferences.User.ShowActionConfirmations;
			EncryptByDefault.IsChecked = Preferences.User.EncryptByDefault;
			SignByDefault.IsChecked = Preferences.User.SignByDefault;
			AutoEncryptOpenPgp.IsChecked = Preferences.User.AutoEncryptOpenPgp;
			AutoReadDelay.SelectionChanged += OnAutoReadDelay;
			ShowComposeFormat ();
			ReadingFamily.ItemsSource = ComposeFamily.ItemsSource = MailFontChoices.Families;
			ReadingPoints.ItemsSource = ComposePoints.ItemsSource = MailFont.Sizes;
			ShowTypography ();

			foreach (var list in new[] { ReadingFamily, ReadingPoints, ComposeFamily, ComposePoints })
				list.SelectionChanged += OnTypography;

			Categories.SelectionChanged += OnCategoryChanged;
			Closing += OnClosingWindow;
			KeyDown += (_, e) => {
				if (e.Key == Key.Escape) {
					e.Handled = true;
					Close ();
				}
			};
		}

		IEnumerable<RadioButton> SubpageButtons ()
		{
			return [
				YourAccounts, SignaturesNav, LanguageNav, AppearanceNav, NotificationsNav, AccessibilityNav, AboutNav,
				MessageListNav, ReadingPaneNav, FolderPaneNav, ComposeNav, AttachmentsNav, CustomizeActionsNav, MessageHandlingNav,
				RulesNav, JunkNav, MailSearchNav, ImagesAndPrivacyNav, SecureMailNav, OpenPgpKeysNav, ModelsNav, ScoutNav, AgentsNav, PeopleViewNav
			];
		}

		void OnAboutSelected (object? sender, RoutedEventArgs e)
		{
			if (AboutNav.IsChecked != true)
				return;

			RuntimeVersion.Text = HtmlView.Runtime is { } info ? $"{info.Type} {info.Version}".TrimEnd () : Localization.Settings.NotInitialized;
		}

		async void OnOpenAboutLink (object? sender, RoutedEventArgs e)
		{
			e.Handled = true;

			if (sender is HyperlinkButton { Tag: string url } && !DesktopLauncher.Open (url))
				await MessageBox.ShowAsync (this, Localization.Settings.CannotOpenLinkInBrowser, Localization.Settings.AboutDoodleMail,
					MessageBoxButton.OK, MessageBoxImage.Error);
		}

		async void OnCopyVersionDetails (object? sender, RoutedEventArgs e)
		{
			var details = string.Join (Environment.NewLine,
				$"{AppVersionLabel.Content} {AppVersion.Text}", $"{AvaloniaVersionLabel.Content} {AvaloniaVersion.Text}",
				$"{MailKitVersionLabel.Content} {MailKitVersion.Text}",
				$"{MimeKitVersionLabel.Content} {MimeKitVersion.Text}", $"{RuntimeVersionLabel.Content} {RuntimeVersion.Text}",
				string.Format (Localization.Settings.WebViewVersion, DisplayVersion (typeof (NativeWebView).Assembly)));

			if (Clipboard is { } clipboard) {
				await clipboard.SetTextAsync (details);
				return;
			}

			await MessageBox.ShowAsync (this, Localization.Settings.CannotCopyVersionDetailsToTheClipboard, Localization.Settings.AboutDoodleMail,
				MessageBoxButton.OK, MessageBoxImage.Error);
		}

		static string DisplayVersion (Assembly assembly)
		{
			return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute> ()?.InformationalVersion
				?? assembly.GetName ().Version?.ToString () ?? Localization.Settings.Unavailable;
		}

		void OnSearchSettings (object? sender, TextChangedEventArgs e)
		{
			var terms = (SettingsSearch.Text ?? "").Split (' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

			if (terms.Length == 0) {
				SearchPopup.IsOpen = false;
				return;
			}

			var matches = searchEntries.Where (entry => entry.Page.IsEnabled &&
				(entry.Target != AddAccountButton || (YourAccounts.IsEnabled && AccountListPage.IsVisible)) &&
				terms.All (term => (entry.Label + " " + entry.Keywords).Contains (term, StringComparison.OrdinalIgnoreCase))).ToArray ();

			SearchResults.ItemsSource = matches;
			SearchResults.SelectedIndex = matches.Length > 0 ? 0 : -1;
			NoSearchResults.IsVisible = matches.Length == 0;
			SearchPopup.IsOpen = true;
		}

		void OnSearchKey (object? sender, KeyEventArgs e)
		{
			string text = SettingsSearch.Text ?? "";

			if (e.Key == Key.Escape && text.Length > 0) {
				SettingsSearch.Clear ();
				SettingsSearch.Focus ();
			} else if (e.Key == Key.Enter && SearchPopup.IsOpen) {
				OpenSearchResult ();
			} else if (e.Key == Key.Down && sender == SettingsSearch && SearchResults.ItemCount > 0 && text.Trim ().Length > 0) {
				SearchPopup.IsOpen = true;
				SearchResults.ContainerFromIndex (0)?.Focus ();
			} else {
				return;
			}
			e.Handled = true;
		}

		void OnSearchResultClick (object? sender, TappedEventArgs e)
		{
			if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem> (true) is { DataContext: SearchEntry entry }) {
				SearchResults.SelectedItem = entry;
				OpenSearchResult ();
				e.Handled = true;
			}
		}

		async void OpenSearchResult ()
		{
			if (SearchResults.SelectedItem is not SearchEntry entry)
				return;

			RadioButton page;

			if (entry.Page == AccountsTab) {
				page = entry.Target != AddAccountButton ? SignaturesNav : YourAccounts;
			} else if (entry.Page == PeopleTab) {
				page = PeopleViewNav;
			} else if (entry.Page == AiTab) {
				page = entry.Target == AgentAccess ? AgentsNav : entry.Target == ScoutProvider ? ScoutNav : ModelsNav;
			} else if (entry.Page == GeneralTab) {
				if (entry.Target == AppearanceNav)
					page = AppearanceNav;
				else if (entry.Target == NotificationsNav)
					page = NotificationsNav;
				else if (entry.Target == AccessibilityNav)
					page = AccessibilityNav;
				else if (entry.Target == AppVersion)
					page = AboutNav;
				else
					page = LanguageNav;
			} else {
				if (entry.Target == RightPane || entry.Target == OpenNeither || entry.Target == ReadingFamily ||
					entry.Target == ReaderShowAll || entry.Target == ReaderNewestTop)
					page = ReadingPaneNav;
				else if (entry.Target == ShowFavorites || entry.Target == AlphabeticalFolders)
					page = FolderPaneNav;
				else if (entry.Target == WarnMissingAttachment)
					page = AttachmentsNav;
				else if (entry.Target == ReadQuickAction || entry.Target == MoveQuickAction || entry.Target == FlagQuickAction ||
					entry.Target == DeleteQuickAction || entry.Target == ArchiveQuickAction)
					page = CustomizeActionsNav;
				else if (entry.Target == EncryptByDefault || entry.Target == SignByDefault ||
					entry.Target == OpenDigitalIdImport || entry.Target == OpenDigitalIdExport)
					page = SecureMailNav;
				else if (entry.Target == KeysHeading || entry.Target == AutoEncryptOpenPgp)
					page = OpenPgpKeysNav;
				else if (entry.Target == ImmediateRead || entry.Target == KeepUnreadInFilter || entry.Target == AskReceipt || entry.Target == ActionConfirmations)
					page = MessageHandlingNav;
				else if (entry.Target == RuleScope)
					page = RulesNav;
				else if (entry.Target == JunkAccount)
					page = JunkNav;
				else if (entry.Target == AlwaysShowBcc || entry.Target == AlwaysShowFrom || entry.Target == HtmlFormat ||
					entry.Target == ComposeFamily || entry.Target == HtmlPasteChoice || entry.Target == CommaRecipientSeparator || entry.Target == UndoSendDelay)
					page = ComposeNav;
				else if (entry.Target == MediumDensity || entry.Target == GroupConversations || entry.Target == GroupThreads || entry.Target == SenderImages ||
					entry.Target == PreviewChoice || entry.Target == SenderFirstChoice || entry.Target == DateHeaders)
					page = MessageListNav;
				else if (entry.Target == GmailSearch || entry.Target == SemanticHeading || entry.Target == AutoShowRefinements ||
					entry.Target == ChooseSearchHighlight || entry.Target == DownloadForSearch)
					page = MailSearchNav;
				else
					page = ImagesAndPrivacyNav;
			}

			SearchPopup.IsOpen = false;

			if ((!entry.Page.IsSelected || page.IsChecked != true) && !await CanLeavePage ())
				return;

			// Navigation was confirmed above, so the page and category handlers must not prompt again.
			restoring = true;

			try {
				SettingsSearch.Clear ();
				page.IsChecked = true;
				entry.Page.IsSelected = true;

				if (page.Parent is Panel panel)
					selectedPages[panel] = page;
			} finally {
				restoring = false;
			}

			if (page == SecureMailNav && DigitalIdPage.IsEnabled)
				CloseDigitalIdImport ();

			UpdateLayout ();
			entry.Target.Focus ();
			entry.Target.BringIntoView ();
		}

		/// <summary>
		/// Notifies the main window when a change to conversation grouping has been saved.
		/// </summary>
		internal event Action<MessageGrouping>? ConversationGroupingChanged;

		/// <summary>
		/// Notifies the host when a reading-pane conversation preference has been saved.
		/// </summary>
		internal event Action? ReaderConversationChanged;

		/// <summary>
		/// Notifies the reader after changes to automatic image downloads have been saved.
		/// </summary>
		internal event Action<string[]>? TrustedImageHostsChanged;

		void ShowImageHosts (string[] hosts)
		{
			ImageHosts.ItemsSource = hosts;
			EmptyImageHosts.IsVisible = hosts.Length == 0;
			ImageHostError.Text = null;
		}

		void EditImageHosts (string[] hosts)
		{
			var comparer = StringComparer.OrdinalIgnoreCase;
			var saved = savedImageHosts;
			var committed = saved;

			if (hosts.SequenceEqual (saved, comparer))
				hosts = saved;

			Edit (saved, hosts, (p, value) => committed = p.ChangeTrustedImageHosts (value.Except (saved, comparer), saved.Except (value, comparer)),
				ShowImageHosts, _ => {
					savedImageHosts = committed;
					ShowImageHosts (committed);
					TrustedImageHostsChanged?.Invoke (committed);
				});
			ShowImageHosts (hosts);
		}

		void AddImageHost ()
		{
			var host = ImageDomains.ParsePermission (ImageHostName.Text ?? string.Empty);
			var hosts = (string[]) ImageHosts.ItemsSource!;
			var comparer = StringComparer.OrdinalIgnoreCase;

			if (host == null) {
				ImageHostError.Text = Localization.Settings.EnterAnExactDomainSuchAsImagesExample;
				ImageHostName.Focus ();
			} else if (hosts.Contains (host, comparer)) {
				ImageHostError.Text = Localization.Settings.ThisDomainIsAlreadyOnTheList;
				ImageHosts.SelectedIndex = Array.FindIndex (hosts, item => comparer.Equals (item, host));
			} else {
				EditImageHosts (hosts.Append (host).Order (comparer).ToArray ());
				ImageHosts.SelectedItem = host;
				ImageHostName.Clear ();
				ImageHostName.Focus ();
			}
		}

		void OnAddImageHost (object? sender, RoutedEventArgs e) => AddImageHost ();

		void OnImageHostKey (object? sender, KeyEventArgs e)
		{
			if (e.Key == Key.Enter) {
				e.Handled = true;
				AddImageHost ();
			}
		}

		void OnRemoveImageHost (object? sender, RoutedEventArgs e)
		{
			if (sender is Button { DataContext: string host } && ImageHosts.ItemsSource is string[] hosts)
				EditImageHosts (hosts.Where (item => item != host).ToArray ());
		}

		/// <summary>
		/// Notifies the folder tree when the visibility preference for favorite shortcuts has been saved.
		/// </summary>
		internal event Action<bool>? FavoritesVisibilityChanged;

		/// <summary>
		/// Notifies the folder tree when the mailbox sort mode has been saved.
		/// </summary>
		internal event Action<bool>? FolderSortChanged;

		/// <summary>
		/// Notifies the main window after the folder search syntax has been saved.
		/// </summary>
		internal event Action<SearchSyntax>? SearchSyntaxChanged;

		void ShowSearchSyntax (SearchSyntax syntax)
		{
			(syntax == SearchSyntax.Outlook ? OutlookSearch : GmailSearch).IsChecked = true;
		}

		void OnSearchSyntax (object? sender, RoutedEventArgs e)
		{
			var syntax = sender == OutlookSearch ? SearchSyntax.Outlook : SearchSyntax.Gmail;

			Edit (Preferences.User.SearchSyntax, syntax, (p, v) => p.SearchSyntax = v,
				ShowSearchSyntax, v => SearchSyntaxChanged?.Invoke (v));
		}

		CancellationTokenSource? modelDownload;

		/// <summary>
		/// Requests cancellation and release of the current semantic results before removing stored vectors.
		/// </summary>
		internal event Action? ClearingSemanticIndex;

		/// <summary>
		/// Requests a fresh background pass with the current storage choices.
		/// </summary>
		internal event Action? SemanticStorageChanged;

		readonly Dictionary<Guid, (SemanticIndex Index, CheckBox Choice, TextBlock Details)> indexRows = [];

		/// <summary>
		/// Refreshes an account's disk usage and background progress without resetting
		/// its pending selection. Guid.Empty represents Local Folders.
		/// </summary>
		internal void ShowIndexProgress (Guid id, string? status)
		{
			if (!indexRows.TryGetValue (id, out var row))
				return;

			var size = (row.Index.Size + row.Index.Bodies.Size) / 1_000_000.0;
			var format = row.Index.Storage == SemanticStorage.Summaries ? Localization.Settings.SummaryIndexSize : Localization.Settings.IndexSize;

			row.Details.IsVisible = row.Index.Enabled;
			row.Details.Text = string.Format (format, size) + (status == null ? "" : $" · {status}");
		}

		void ShowSemanticSetup ()
		{
			bool installed = File.Exists (SemanticModel.FilePath);

			SemanticSetup.Content = installed ? Localization.Settings.RemoveMiniLM : Localization.Settings.DownloadMiniLM;
			ModelStatus.Text = installed ? Localization.Settings.InstalledOnThisComputer : Localization.Settings.NotInstalled;
			ModelProgress.IsVisible = false;
			EnableSemanticSearch.IsEnabled = installed;
			EnableSemanticSearch.IsChecked = Preferences.User.CanSearchByMeaning (installed);
			SearchModelStatus.Text = installed ? Localization.Settings.EmbeddingModelMiniLM : Localization.Settings.DownloadMiniLMInAISettingsToUseSemantic;
			IndexSettings.IsVisible = installed;
			IndexNewAccounts.IsChecked = Preferences.User.IndexNewAccounts;
			IndexAccounts.IsEnabled = !Preferences.User.SuggestSemanticIndexes;
		}

		void OnIndexNewAccounts (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.IndexNewAccounts, IndexNewAccounts.IsChecked == true,
				(p, value) => p.IndexNewAccounts = value, value => IndexNewAccounts.IsChecked = value);
		}

		async void OnOpenAiModels (object? sender, RoutedEventArgs e)
		{
			if (!await CanLeavePage ())
				return;

			AiTab.IsSelected = true;
			ModelsNav.IsChecked = true;
			UpdateLayout ();
			SemanticSetup.Focus ();
			SemanticSetup.BringIntoView ();
		}

		async void OnOpenMailSearch (object? sender, RoutedEventArgs e)
		{
			if (!await CanLeavePage ())
				return;

			MailTab.IsSelected = true;
			MailSearchNav.IsChecked = true;
			UpdateLayout ();
			SemanticHeading.Focus ();
			SemanticHeading.BringIntoView ();
		}

		void OnEnableSemanticSearch (object? sender, RoutedEventArgs e)
		{
			if (Preferences.User.SuggestSemanticIndexes) {
				IndexAccounts.IsEnabled = EnableSemanticSearch.IsChecked == true;
				if (!indexRows.Values.Any (row => row.Index.Enabled)) {
					foreach (var row in indexRows.Values)
						row.Choice.IsChecked = EnableSemanticSearch.IsChecked;
				}
			}

			EditSemanticSearch ();
		}

		static bool? IndexChoice (SemanticIndex index)
		{
			// Only an existing summary-only index can be mixed. New choices are always binary.
			return index.Storage switch {
				SemanticStorage.Memory => false,
				SemanticStorage.Passages => true,
				_ => null
			};
		}

		void EditSemanticSearch ()
		{
			bool changed = indexRows.Values.Any (row => row.Choice.IsChecked != IndexChoice (row.Index));

			RemoveAllIndexes.IsEnabled = !changed;
			Edit ((Enabled: SemanticModel.SearchEnabled, Changed: false), (Enabled: EnableSemanticSearch.IsChecked == true, Changed: changed),
				(p, value) => p.SetSearchByMeaning (value.Enabled), _ => {
					ShowSemanticSetup ();
					foreach (var row in indexRows.Values)
						row.Choice.IsChecked = IndexChoice (row.Index);
					RemoveAllIndexes.IsEnabled = true;
				}, value => ApplySemanticSearch (value.Enabled, value.Changed));
		}

		void ApplySemanticSearch (bool enabled, bool changed)
		{
			if (!enabled || changed)
				ClearingSemanticIndex?.Invoke ();

			IndexAccounts.IsEnabled = true;
			RemoveAllIndexes.IsEnabled = true;
			IndexStatus.Text = null;

			foreach (var (id, row) in indexRows) {
				if (row.Choice.IsChecked is not bool selected || selected == IndexChoice (row.Index))
					continue;

				try {
					row.Index.Storage = selected ? SemanticStorage.Passages : SemanticStorage.Memory;
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
					IndexStatus.Text = string.Format (Localization.Settings.CannotChangeTheSearchIndex, ex.Message);
					row.Choice.IsChecked = IndexChoice (row.Index);
				}

				ShowIndexProgress (id, null);
			}

			SemanticStorageChanged?.Invoke ();
		}

		void AddIndexAccount (Guid? account, string label)
		{
			var index = SemanticIndex.ForAccount (account);
			var labels = new StackPanel { Spacing = 3 };
			var details = new TextBlock { Classes = { "IndexDetails" }, TextWrapping = TextWrapping.Wrap };
			var choice = new CheckBox { Content = labels, IsChecked = IndexChoice (index) };

			Avalonia.Automation.AutomationProperties.SetName (choice, string.Format (Localization.Settings.IndexForSemanticSearch, label));
			labels.Children.Add (new TextBlock { Text = label, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap });
			labels.Children.Add (details);
			choice.Click += (_, _) => EditSemanticSearch ();
			IndexAccounts.Children.Add (new Border { Classes = { "IndexAccount" }, Child = choice });

			indexRows[account ?? Guid.Empty] = (index, choice, details);
			ShowIndexProgress (account ?? Guid.Empty, null);
		}

		void ShowIndexAccounts (IEnumerable<AccountRow> rows)
		{
			indexRows.Clear ();
			IndexAccounts.Children.Clear ();
			AddIndexAccount (null, Localization.Settings.LocalFoldersIncludingPOP3);
			foreach (var row in rows) {
				if (row.Account.Provider != MailHost.Pop3)
					AddIndexAccount (row.Account.Id, row.Title);
			}
		}

		void RemoveIndexes ()
		{
			ClearingSemanticIndex?.Invoke ();
			try {
				SemanticIndex.RemoveAll ();
				IndexStatus.Text = Localization.Settings.SearchIndexesRemoved;
			} finally {
				ShowIndexAccounts (AccountsList.Items.OfType<AccountRow> ());
				SemanticStorageChanged?.Invoke ();
			}
		}

		void OnRemoveIndexes (object? sender, RoutedEventArgs e)
		{
			try {
				RemoveIndexes ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				IndexStatus.Text = string.Format (Localization.Settings.CannotRemoveAllSearchIndexes, ex.Message);
			}
		}

		async void OnSemanticSetup (object? sender, RoutedEventArgs e)
		{
			if (modelDownload != null) {
				modelDownload.Cancel ();
				return;
			}

			if (File.Exists (SemanticModel.FilePath)) {
				try {
					Preferences.User.Update (edit => {
						edit.SetSearchByMeaning (false);
						edit.IndexNewAccounts = false;
					});
					RemoveIndexes ();
					File.Delete (SemanticModel.FilePath);
					ShowSemanticSetup ();
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
					ShowSemanticSetup ();
					ModelStatus.Text = string.Format (Localization.Settings.CannotRemoveTheModelAndSearchIndexes, ex.Message);
				}

				return;
			}

			using var request = new CancellationTokenSource (TimeSpan.FromMinutes (10));
			var progress = new Progress<int> (percent => {
				if (modelDownload == request) {
					ModelProgress.Value = percent;
					ModelStatus.Text = percent == 100 ? Localization.Settings.VerifyingTheModel : string.Format (Localization.Settings.DownloadingTheModel, percent);
				}
			});
			string? error = null;

			modelDownload = request;
			SemanticSetup.Content = Localization.Settings.CancelDownload;
			ModelProgress.Value = 0;
			ModelProgress.IsVisible = true;
			ModelStatus.Text = Localization.Settings.ConnectingToHuggingFace;
			SearchModelStatus.Text = Localization.Settings.DownloadingMiniLM;

			try {
				Preferences.User.PrepareSemanticModelDownload ();
				await Task.Run (() => SemanticModel.InstallAsync (SemanticModel.FilePath, progress, request.Token), request.Token);
			} catch (OperationCanceledException) {
				error = Localization.Settings.DownloadCanceledOrTimedOut;
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException) {
				error = string.Format (Localization.Settings.CannotInstallMiniLM, ex.Message);
			} catch (Exception ex) when (SemanticModel.IsRuntimeError (ex)) {
				error = string.Format (Localization.Settings.CannotRunMiniLMOnThisComputer, ex.Message);
			} finally {
				modelDownload = null;
				ShowSemanticSetup ();
			}

			if (error != null)
				ModelStatus.Text = error;
		}

		/// <summary>
		/// Signals that the user saved a change to background downloads for offline search.
		/// </summary>
		internal event Action? DownloadForSearchChanged;

		void OnDownloadForSearch (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.DownloadForSearch, DownloadForSearch.IsChecked == true,
				(p, v) => p.DownloadForSearch = v, v => DownloadForSearch.IsChecked = v, _ => DownloadForSearchChanged?.Invoke ());
		}

		void OnSearchCacheSize (object? sender, NumericUpDownValueChangedEventArgs e)
		{
			if (SearchCacheSize.Value is decimal size)
				Edit (Preferences.User.SearchCacheMiB, (long) size, (p, v) => p.SearchCacheMiB = v,
					v => SearchCacheSize.Value = v, _ => DownloadForSearchChanged?.Invoke ());
		}

		void OnAutoShowRefinements (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.AutoShowRefinements, AutoShowRefinements.IsChecked == true,
				(p, v) => p.AutoShowRefinements = v, v => AutoShowRefinements.IsChecked = v);
		}

		void OnSearchHighlightMenu (object? sender, RoutedEventArgs e)
		{
			SearchHighlightMenu.Open (ChooseSearchHighlight);
		}

		void SetSearchHighlight (string color)
		{
			Edit (Preferences.User.SearchHighlightColor, color, (p, v) => p.SearchHighlightColor = v,
				v => App.Current.ApplySearchHighlight (Color.Parse (v)));
			App.Current.ApplySearchHighlight (Color.Parse (color));
		}

		void OnFolderSort (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.SortFoldersAlphabetically, sender == AlphabeticalFolders, (p, v) => p.SortFoldersAlphabetically = v,
				v => (v ? AlphabeticalFolders : CustomFolders).IsChecked = true, v => FolderSortChanged?.Invoke (v));
		}

		void OnCommaRecipientSeparator (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.UseCommaRecipientSeparator, CommaRecipientSeparator.IsChecked == true, (p, v) => p.UseCommaRecipientSeparator = v,
				v => CommaRecipientSeparator.IsChecked = v);
		}

		void UpdateQuickActionAvailability ()
		{
			var choices = new[] { MoveQuickAction, ReadQuickAction, FlagQuickAction, ArchiveQuickAction, DeleteQuickAction };
			bool canAdd = choices.Count (choice => choice.IsChecked == true) < 4;

			foreach (var choice in choices)
				choice.IsEnabled = canAdd || choice.IsChecked == true;
		}

		void OnFlagQuickAction (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.ShowFlagQuickAction, FlagQuickAction.IsChecked == true, (p, v) => p.ShowFlagQuickAction = v,
				v => FlagQuickAction.IsChecked = v, v => App.Current.Resources["ShowFlagQuickAction"] = v);
			UpdateQuickActionAvailability ();
		}

		void OnQuickAction (object? sender, RoutedEventArgs e)
		{
			var check = (CheckBox) sender!;
			bool show = check.IsChecked == true;
			Action<bool> restore = v => check.IsChecked = v;
			Action<bool> apply = v => App.Current.SetQuickActionVisible (check.Name + "Visible", v);

			if (check == MoveQuickAction)
				Edit (Preferences.User.ShowMoveQuickAction, show, (p, v) => p.ShowMoveQuickAction = v, restore, apply, check.Name!);
			else if (check == DeleteQuickAction)
				Edit (Preferences.User.ShowDeleteQuickAction, show, (p, v) => p.ShowDeleteQuickAction = v, restore, apply, check.Name!);
			else if (check == ArchiveQuickAction)
				Edit (Preferences.User.ShowArchiveQuickAction, show, (p, v) => p.ShowArchiveQuickAction = v, restore, apply, check.Name!);
			else
				Edit (Preferences.User.ShowReadQuickAction, show, (p, v) => p.ShowReadQuickAction = v, restore, apply, check.Name!);

			UpdateQuickActionAvailability ();
		}

		void OnWarnMissingAttachment (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.WarnMissingAttachment, WarnMissingAttachment.IsChecked == true, (p, v) => p.WarnMissingAttachment = v,
				v => WarnMissingAttachment.IsChecked = v);
		}

		void OnAlwaysShowBcc (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.AlwaysShowBcc, AlwaysShowBcc.IsChecked == true, (p, v) => p.AlwaysShowBcc = v,
				v => AlwaysShowBcc.IsChecked = v);
		}

		void OnAlwaysShowFrom (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.AlwaysShowFrom, AlwaysShowFrom.IsChecked == true, (p, v) => p.AlwaysShowFrom = v,
				v => AlwaysShowFrom.IsChecked = v);
		}

		void OnShowFavorites (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.ShowFavorites, ShowFavorites.IsChecked == true, (p, v) => p.ShowFavorites = v,
				v => ShowFavorites.IsChecked = v, v => FavoritesVisibilityChanged?.Invoke (v));
		}

		void ShowMessageGrouping (MessageGrouping grouping)
		{
			(grouping switch {
				MessageGrouping.Conversation => GroupConversations,
				MessageGrouping.Thread => GroupThreads,
				_ => UngroupMessages
			}).IsChecked = true;
		}

		void OnConversationGrouping (object? sender, RoutedEventArgs e)
		{
			var grouping = sender == GroupConversations ? MessageGrouping.Conversation : sender == GroupThreads ? MessageGrouping.Thread : MessageGrouping.None;

			Edit (Preferences.User.ListGrouping, grouping, (p, v) => p.ListGrouping = v,
				ShowMessageGrouping, v => ConversationGroupingChanged?.Invoke (v));
		}

		void OnReaderOrder (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.ReaderNewestOnTop, sender == ReaderNewestTop, (p, v) => p.ReaderNewestOnTop = v,
				v => (v ? ReaderNewestTop : ReaderNewestBottom).IsChecked = true, _ => ReaderConversationChanged?.Invoke ());
		}

		void OnReaderConversation (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.ShowReaderConversation, sender == ReaderShowAll, (p, v) => p.ShowReaderConversation = v,
				v => (v ? ReaderShowAll : ReaderSelectedOnly).IsChecked = true, _ => ReaderConversationChanged?.Invoke ());
		}

		void ShowAfterMove ()
		{
			(Preferences.User.AfterMovingMessage switch {
				AfterMove.Next => OpenNext,
				AfterMove.Previous => OpenPrevious,
				_ => OpenNeither
			}).IsChecked = true;
		}

		void OnAfterMove (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.AfterMovingMessage, sender == OpenNext ? AfterMove.Next : sender == OpenPrevious ? AfterMove.Previous : AfterMove.None, (p, v) => p.AfterMovingMessage = v,
				_ => ShowAfterMove ());
		}

		void OnDateHeaders (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.ShowDateHeaders, DateHeaders.IsChecked == true, (p, v) => p.ShowDateHeaders = v,
				v => DateHeaders.IsChecked = v, v => App.Current.Resources["ShowDateHeaders"] = v);
		}

		void OnMessageDisplayOrder (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.SubjectFirst, sender == SubjectFirstChoice, (p, v) => p.SubjectFirst = v,
				v => (v ? SubjectFirstChoice : SenderFirstChoice).IsChecked = true, v => App.Current.Resources["SubjectFirst"] = v);
		}

		void OnContactNameOrder (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.ContactLastNameFirst, sender == ContactLastName, (p, v) => p.ContactLastNameFirst = v,
				v => (v ? ContactLastName : ContactFirstName).IsChecked = true, v => App.Current.Resources["ContactLastNameFirst"] = v);
		}

		void OnUndoSendDelay (object? sender, SelectionChangedEventArgs e)
		{
			if (UndoSendDelay.SelectedValue is int seconds)
				Edit (Preferences.User.UndoSendSeconds, seconds, (p, v) => p.UndoSendSeconds = v, v => UndoSendDelay.SelectedValue = v);
		}

		void OnHtmlPasteChanged (object? sender, SelectionChangedEventArgs e)
		{
			if (HtmlPasteChoice.SelectedValue is not HtmlPasteMode mode)
				return;

			Edit (Preferences.User.DefaultHtmlPaste, mode, (p, v) => p.DefaultHtmlPaste = v,
				v => HtmlPasteChoice.SelectedValue = v);
		}

		void ShowPreviewLayout ()
		{
			var layout = Preferences.User.ListPreviewLayout;
			PreviewTiles.Children.OfType<RadioButton> ().Single (tile => Equals (tile.CommandParameter, layout)).IsChecked = true;
		}

		void OnPreviewLayoutChanged (object? sender, RoutedEventArgs e)
		{
			if (sender is not RadioButton { CommandParameter: PreviewLayout layout })
				return;

			Edit (Preferences.User.ListPreviewLayout, layout, (p, v) => p.ListPreviewLayout = v,
				_ => ShowPreviewLayout (), App.Current.ApplyPreviewLayout);
		}

		void ShowSenderDisplay (SenderDisplay display)
		{
			(display == SenderDisplay.NameOnly ? SenderNameOnly : display == SenderDisplay.Checkboxes ? SenderCheckboxes : SenderImages).IsChecked = true;
		}

		void OnSenderDisplay (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.ListSenderDisplay, sender == SenderNameOnly ? SenderDisplay.NameOnly : sender == SenderCheckboxes ? SenderDisplay.Checkboxes : SenderDisplay.SenderImages, (p, v) => p.ListSenderDisplay = v,
				ShowSenderDisplay, v => App.Current.Resources["ListSenderDisplay"] = v);
		}

		void OnNotificationStyleClick (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.DesktopMailNotifications, sender == DesktopNotification, (p, v) => p.DesktopMailNotifications = v,
				v => (v ? DesktopNotification : NoNotification).IsChecked = true);
		}

		void OnMailSoundChanged (object? sender, SelectionChangedEventArgs e)
		{
			Edit (Preferences.User.PlayMailSound, WindowsMailSound.IsSelected, (p, v) => p.PlayMailSound = v,
				v => MailSound.SelectedIndex = v ? 1 : 0);
		}

		async void OnTestMailSound (object? sender, RoutedEventArgs e)
		{
			// The platform plays the new-mail sound together with a sample new-mail notification.
			if (MailAlert.Show (App.MainWindow ?? this, true) is { } failure)
				await MessageBox.ShowAsync (this, string.Format (Localization.Settings.SoundError, failure),
					Localization.Settings.TestMailSound, MessageBoxButton.OK, MessageBoxImage.Information);
		}

		void OnTaskbarEnvelopeClick (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.TaskbarEnvelope, TaskbarEnvelope.IsChecked == true, (p, v) => p.TaskbarEnvelope = v,
				v => TaskbarEnvelope.IsChecked = v, _ => TaskbarEnvelopeChanged?.Invoke ());
		}

		/// <summary>
		/// Signals that the taskbar envelope preference was saved.
		/// </summary>
		internal event Action? TaskbarEnvelopeChanged;

		void InitializeAccentSwatches ()
		{
			var selected = Preferences.User.AccentColor;
			var theme = (ControlTheme) this.FindResource ("AccentTile")!;

			foreach (var color in Enum.GetValues<AccentColorChoice> ()) {
				var name = color.ToString ();
				var tile = new RadioButton { Content = name, Tag = color, Theme = theme, IsChecked = selected == color };

				ToolTip.SetTip (tile, name);
				tile.Background = ThemePalette.Swatch (color);
				tile.Click += OnAccentClick;
				AccentSwatches.Children.Add (tile);
			}
		}

		void OnAccentClick (object? sender, RoutedEventArgs e)
		{
			var choice = (AccentColorChoice) ((RadioButton) sender!).Tag!;
			var app = App.Current;

			Edit (Preferences.User.AccentColor, choice, (p, v) => p.AccentColor = v, v => {
				foreach (RadioButton tile in AccentSwatches.Children)
					tile.IsChecked = Equals (tile.Tag, v);
				app.ApplyAccent (v);
			});

			app.ApplyAccent (choice);
		}

		void SelectMode (AppearanceMode mode)
		{
			(mode == AppearanceMode.Dark ? DarkMode : mode == AppearanceMode.Light ? LightMode : SystemMode).IsChecked = true;
		}

		void OnModeClick (object? sender, RoutedEventArgs e)
		{
			var mode = sender == DarkMode ? AppearanceMode.Dark : sender == LightMode ? AppearanceMode.Light : AppearanceMode.System;
			var app = App.Current;

			Edit (Preferences.User.Appearance, mode, (p, v) => p.Appearance = v, v => {
				SelectMode (v);
				app.ApplyAppearance (v);
			});

			app.ApplyAppearance (mode);
		}

		async void OnChangeWindowsTimeZone (object? sender, RoutedEventArgs e)
		{
			// Only shown on Windows: other desktops have no portable URI for their date and time settings.
			if (!DesktopLauncher.Open ("ms-settings:dateandtime"))
				await MessageBox.ShowAsync (this, Localization.Settings.CannotOpenWindowsDateTimeSettings, Localization.Common.Settings, MessageBoxButton.OK, MessageBoxImage.Error);
		}

		void OnDisplayLanguageChanged (object? sender, SelectionChangedEventArgs e)
		{
			if (DisplayLanguage.SelectedValue is string name)
				Edit (Preferences.User.DisplayLanguage, name, (p, v) => p.DisplayLanguage = v, v => DisplayLanguage.SelectedValue = v);
		}

		void OnTimestampFormatChanged (object? sender, SelectionChangedEventArgs e)
		{
			if (sender is not ComboBox picker || picker.SelectedValue is not string pattern)
				return;

			if (picker == TimeFormat)
				Edit (Preferences.User.ReceivedTimePattern, pattern, (p, v) => p.ReceivedTimePattern = v, v => picker.SelectedValue = v,
					v => App.Current.Resources["ReceivedTimePattern"] = v, picker.Name!);
			else
				Edit (Preferences.User.ReceivedDatePattern, pattern, (p, v) => p.ReceivedDatePattern = v, v => picker.SelectedValue = v,
					v => App.Current.Resources["ReceivedDatePattern"] = v, picker.Name!);
		}

		void ShowListDensity (ListDensity density)
		{
			SmallDensity.IsChecked = density == ListDensity.Small;
			MediumDensity.IsChecked = density == ListDensity.Medium;
			LargeDensity.IsChecked = density == ListDensity.Large;
		}

		/// <summary>
		/// Notifies the reader when the automatic read mode or its delay has been saved.
		/// </summary>
		internal event Action? AutoReadChanged;

		void ShowAutoRead ()
		{
			var mode = Preferences.User.AutomaticRead;

			ImmediateRead.IsChecked = mode == AutoReadMode.Immediately;
			DelayedRead.IsChecked = mode == AutoReadMode.AfterDelay;
			ReadOnLeave.IsChecked = mode == AutoReadMode.OnSelectionChange;
			NeverRead.IsChecked = mode == AutoReadMode.Never;
			KeepUnreadInFilter.IsChecked = Preferences.User.KeepUnreadInFilter;
			AutoReadDelay.SelectedItem = Preferences.User.AutoReadSeconds;
		}

		void ShowReadReceipts ()
		{
			(Preferences.User.ReadReceipts switch {
				ReadReceiptPolicy.Always => AlwaysReceipt,
				ReadReceiptPolicy.Never => NeverReceipt,
				_ => AskReceipt
			}).IsChecked = true;
		}

		void OnReadReceipts (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.ReadReceipts, sender == NeverReceipt ? ReadReceiptPolicy.Never : sender == AlwaysReceipt ? ReadReceiptPolicy.Always : ReadReceiptPolicy.Ask, (p, v) => p.ReadReceipts = v,
				_ => ShowReadReceipts ());
		}

		void OnEncryptByDefault (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.EncryptByDefault, EncryptByDefault.IsChecked == true, (p, v) => p.EncryptByDefault = v,
				v => EncryptByDefault.IsChecked = v);
		}

		async void OnOpenDigitalIdExport (object? sender, RoutedEventArgs e)
		{
			var dialog = new ExportDigitalIdWindow ();

			DigitalIdConfirmation.Text = await dialog.ShowDialog<bool?> (this) == true ? Localization.Settings.DigitalIDExportedTheOriginalRemainsInYour : "";
		}

		void OnKeyPageSelected (object? sender, RoutedEventArgs e)
		{
			if (sender is RadioButton { IsChecked: true } && KeyPageHost.Child == null)
				KeyPageHost.Child = new OpenPgpKeysPage (IncomingAutocrypt.Keys, book, this);
		}

		void OnOpenDigitalIdImport (object? sender, RoutedEventArgs e)
		{
			DigitalIdConfirmation.Text = "";
			SecurityOverview.IsVisible = false;
			DigitalIdPage.IsVisible = true;
			DigitalIdPath.Focus ();
		}

		void CloseDigitalIdImport ()
		{
			DigitalIdPassword.Clear ();
			DigitalIdPath.Clear ();
			DigitalIdStatus.Text = "";
			ImportDigitalId.IsEnabled = false;
			DigitalIdPage.IsVisible = false;
			SecurityOverview.IsVisible = true;
		}

		void CheckDigitalIdVisibility ()
		{
			// Leaving the S/MIME page (or the Mail category) abandons an import in progress instead of leaving it half filled in.
			if ((SecureMailNav.IsChecked != true || !MailTab.IsSelected) && DigitalIdPage.IsVisible && DigitalIdPage.IsEnabled)
				CloseDigitalIdImport ();
		}

		void OnDiscardDigitalId (object? sender, RoutedEventArgs e)
		{
			CloseDigitalIdImport ();
			OpenDigitalIdImport.Focus ();
		}

		async void OnBrowseDigitalId (object? sender, RoutedEventArgs e)
		{
			var files = await StorageProvider.OpenFilePickerAsync (new FilePickerOpenOptions {
				Title = Localization.Settings.ChooseADigitalID,
				FileTypeFilter = [new FilePickerFileType (Localization.Settings.DigitalIdFiles) { Patterns = ["*.pfx", "*.p12"] }]
			});

			if (files.Count > 0 && files[0].TryGetLocalPath () is { } path) {
				DigitalIdPath.Text = path;
				DigitalIdPassword.Clear ();
				DigitalIdStatus.Text = "";
				ImportDigitalId.IsEnabled = true;
				DigitalIdPassword.Focus ();
			}
		}

		async void OnImportDigitalId (object? sender, RoutedEventArgs e)
		{
			var path = DigitalIdPath.Text ?? "";
			var password = DigitalIdPassword.Password;

			DigitalIdPassword.Clear ();
			DigitalIdPage.IsEnabled = false;
			DigitalIdStatus.Text = Localization.Settings.ImportingDigitalID;

			try {
				await Task.Run (() => {
					using var context = MailSecurity.CreateContext ();
					MailSecurity.ImportDigitalId (context, path, password);
				});

				CloseDigitalIdImport ();
				DigitalIdConfirmation.Text = Localization.Settings.DigitalIDImportedIntoYourPersonalCertificateStore;
				OpenDigitalIdImport.Focus ();
			} catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException) {
				DigitalIdStatus.Text = string.Format (Localization.Settings.CannotImportTheDigitalID, ex.Message);
				DigitalIdPassword.Focus ();
			} finally {
				DigitalIdPage.IsEnabled = true;
			}
		}

		void OnAutoEncryptOpenPgp (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.AutoEncryptOpenPgp, AutoEncryptOpenPgp.IsChecked == true, (p, v) => p.AutoEncryptOpenPgp = v,
				v => AutoEncryptOpenPgp.IsChecked = v);
		}

		void OnSignByDefault (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.SignByDefault, SignByDefault.IsChecked == true, (p, v) => p.SignByDefault = v,
				v => SignByDefault.IsChecked = v);
		}

		void OnActionConfirmations (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.ShowActionConfirmations, ActionConfirmations.IsChecked == true, (p, v) => p.ShowActionConfirmations = v,
				v => ActionConfirmations.IsChecked = v);
		}

		void OnKeepUnreadInFilter (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.KeepUnreadInFilter, KeepUnreadInFilter.IsChecked == true, (p, v) => p.KeepUnreadInFilter = v,
				v => KeepUnreadInFilter.IsChecked = v, _ => AutoReadChanged?.Invoke ());
		}

		void OnAutoReadMode (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.AutomaticRead, sender == ImmediateRead ? AutoReadMode.Immediately : sender == NeverRead ? AutoReadMode.Never : sender == ReadOnLeave ? AutoReadMode.OnSelectionChange : AutoReadMode.AfterDelay, (p, v) => p.AutomaticRead = v,
				_ => ShowAutoRead (), _ => AutoReadChanged?.Invoke ());
		}

		void OnAutoReadDelay (object? sender, RoutedEventArgs e)
		{
			if (AutoReadDelay.SelectedItem is not int seconds)
				return;

			Edit (Preferences.User.AutoReadSeconds, seconds, (p, v) => p.AutoReadSeconds = v,
				v => AutoReadDelay.SelectedItem = v, _ => AutoReadChanged?.Invoke ());
		}

		void OnListDensity (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.Density, sender == SmallDensity ? ListDensity.Small : sender == LargeDensity ? ListDensity.Large : ListDensity.Medium, (p, v) => p.Density = v,
				ShowListDensity, App.Current.ApplyListDensity);
		}

		void ShowSenderPhotos ((bool Bimi, bool Gravatar, bool Favicons) options)
		{
			BimiLogos.IsChecked = options.Bimi;
			GravatarPhotos.IsChecked = options.Gravatar;
			SenderFavicons.IsChecked = options.Favicons;
		}

		void OnSenderPhotos (object? sender, RoutedEventArgs e)
		{
			var options = (Bimi: BimiLogos.IsChecked == true, Gravatar: GravatarPhotos.IsChecked == true, Favicons: SenderFavicons.IsChecked == true);

			Edit (Preferences.User.SenderPhotos, options, (p, v) => {
				p.Set ("bimiLogos", v.Bimi);
				p.Set ("gravatarPhotos", v.Gravatar);
				p.Set ("senderFavicons", v.Favicons);
			}, ShowSenderPhotos, _ => applySenderPhotos ());
		}

		void ShowTypography ()
		{
			showingTypography = true;

			var settings = Preferences.User.Typography;

			ReadingFamily.SelectedItem = MailFontChoices.Families.Contains (settings.Reading.Family) ? settings.Reading.Family : Preferences.User.DefaultTypography.Reading.Family;
			ComposeFamily.SelectedItem = MailFontChoices.Families.Contains (settings.Composing.Family) ? settings.Composing.Family : Preferences.User.DefaultTypography.Composing.Family;
			ReadingPoints.SelectedItem = settings.Reading.Points;
			ComposePoints.SelectedItem = settings.Composing.Points;
			ComposeFontPreview.FontSize = settings.Composing.Points * 96 / 72;
			UpdateComposePreview ();
			HtmlFamily.IsChecked = settings.OverrideHtmlFamily;
			HtmlSize.IsChecked = settings.OverrideHtmlSize;

			showingTypography = false;
		}

		void OnTypography (object? sender, RoutedEventArgs e)
		{
			if (showingTypography || ReadingFamily.SelectedItem is not string reading || ReadingPoints.SelectedItem is not double readSize ||
				ComposeFamily.SelectedItem is not string composing || ComposePoints.SelectedItem is not double composeSize)
				return;

			var value = new MailTypography (new MailFont (reading, readSize), new MailFont (composing, composeSize), HtmlFamily.IsChecked == true, HtmlSize.IsChecked == true);

			Edit (Preferences.User.Typography, value, (p, v) => p.Typography = v, _ => ShowTypography ());
			ComposeFontPreview.FontSize = composeSize * 96 / 72;
		}

		void UpdateComposePreview ()
		{
			if (ComposeFamily.SelectedItem is string family)
				ComposeFontPreview.FontFamily = new FontFamily (family);
		}

		void ShowComposeFormat ()
		{
			bool html = Preferences.User.DefaultComposeFormat == TextFormat.Html;

			HtmlFormat.IsChecked = html;
			PlainFormat.IsChecked = !html;
		}

		/// <summary>
		/// Selects the compose or signatures page without allowing changes to the open composer's accounts.
		/// </summary>
		/// <remarks>
		/// Call before showing the window. The signature list receives focus after the window opens and layout completes.
		/// </remarks>
		/// <param name="signatures">True to focus the signatures list; false to select composing preferences.</param>
		/// <param name="account">The sending account selected in the composer, if any.</param>
		internal void ShowComposerMailSettings (bool signatures, Guid? account)
		{
			if (SignatureAccount.Items.OfType<AccountRow> ().FirstOrDefault (row => row.Account.Id == account) is { } sender)
				SignatureAccount.SelectedItem = sender;

			YourAccounts.IsEnabled = false;
			SignaturesNav.IsChecked = true;
			(signatures ? AccountsTab : MailTab).IsSelected = true;

			if (!signatures) {
				ComposeNav.IsChecked = true;
				return;
			}

			Opened += (_, _) => Dispatcher.UIThread.Post (() => {
				SignatureList.Focus ();
				SignatureList.BringIntoView ();
			}, DispatcherPriority.Loaded);
		}

		/// <summary>
		/// Selects the message list preferences on the Mail tab of this window.
		/// </summary>
		internal void ShowMessageListSettings ()
		{
			MailTab.IsSelected = true;
			MessageListNav.IsChecked = true;
		}

		async void OnOpenMessageGrouping (object? sender, RoutedEventArgs e)
		{
			if (!await CanLeavePage ())
				return;

			ShowMessageListSettings ();
			UpdateLayout ();
			GroupConversations.Focus ();
			GroupConversations.BringIntoView ();
		}

		/// <summary>
		/// Selects the View page on the People tab of this window.
		/// </summary>
		internal void ShowPeopleSettings ()
		{
			PeopleTab.IsSelected = true;
			PeopleViewNav.IsChecked = true;
		}

		/// <summary>
		/// Selects the About Doodle Mail page on the General tab of this window.
		/// </summary>
		internal void ShowAboutPage ()
		{
			GeneralTab.IsSelected = true;
			AboutNav.IsChecked = true;
		}

		Guid? SignatureAccountId => (SignatureAccount.SelectedItem as AccountRow)?.Account.Id;

		void OnSignatureAccountChanged (object? sender, SelectionChangedEventArgs e)
		{
			LoadSignatures ();
		}

		async void LoadSignatures ()
		{
			var account = SignatureAccountId;
			var key = account ?? Guid.Empty;

			try {
				if (!accountSignatures.TryGetValue (key, out var list)) {
					var signatures = Preferences.User.GetSignatures (account);

					accountSignatures[key] = list = (signatures, signatures);
				}

				ShowSignatures (list.Current);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				ShowSignatures ([]);
				SignatureList.ItemsSource = null;
				if (IsVisible)
					await MessageBox.ShowAsync (this, ex.Message, Localization.Settings.Signatures, MessageBoxButton.OK, MessageBoxImage.Error);
				else
					Opened += async (_, _) => await MessageBox.ShowAsync (this, ex.Message, Localization.Settings.Signatures, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OnEditSignature (object? sender, RoutedEventArgs e)
		{
			var original = (sender as Button)?.DataContext as MailSignature;

			try {
				if (SignatureList.ItemsSource is not MailSignature[] signatures) {
					LoadSignatures ();
					return;
				}

				var others = signatures.Where (s => s.Name != original?.Name).ToList ();
				var editor = new SignatureWindow (original, others.Select (s => s.Name));

				if (await editor.ShowDialog<bool?> (this) != true || editor.Signature is not { } signature)
					return;

				for (int i = 0; i < others.Count; i++) {
					var other = others[i];

					others[i] = other with {
						DefaultForNewMessages = other.DefaultForNewMessages && !signature.DefaultForNewMessages,
						DefaultForResponses = other.DefaultForResponses && !signature.DefaultForResponses
					};
				}

				others.Insert (original == null ? others.Count : Array.FindIndex (signatures, s => s.Name == original.Name), signature);
				EditSignatures (others.ToArray ());
				SignatureList.SelectedItem = signature;
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) {
				await MessageBox.ShowAsync (this, string.Format (Localization.Settings.CannotEditSignature, ex.Message), Localization.Settings.Signatures, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		async void OnDeleteSignature (object? sender, RoutedEventArgs e)
		{
			if (sender is not Button { DataContext: MailSignature signature } ||
				await MessageBox.ShowAsync (this, string.Format (Localization.Settings.DeleteTheSignature, signature.Name), Localization.Settings.Signatures, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
				return;

			try {
				var current = (MailSignature[]) SignatureList.ItemsSource!;
				EditSignatures (current.Where (s => s.Name != signature.Name).ToArray ());
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				await MessageBox.ShowAsync (this, string.Format (Localization.Settings.CannotDeleteSignature, ex.Message), Localization.Settings.Signatures, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		void ShowSignatures (MailSignature[] signatures)
		{
			SignatureList.ItemsSource = signatures;

			var names = signatures.Select (s => s.Name).Prepend (Localization.Settings.NoSignature).ToArray ();

			foreach (var combo in new[] { NewSignatureDefault, ResponseSignatureDefault }) {
				combo.SelectionChanged -= OnSignatureDefault;
				combo.ItemsSource = names;
				combo.SelectedIndex = Array.FindIndex (signatures, s => combo == NewSignatureDefault ? s.DefaultForNewMessages : s.DefaultForResponses) + 1;
				combo.SelectionChanged += OnSignatureDefault;
			}

		}

		void EditSignatures (MailSignature[] signatures)
		{
			var account = SignatureAccountId;
			var key = account ?? Guid.Empty;
			var saved = accountSignatures[key].Saved;

			if (signatures.SequenceEqual (saved))
				signatures = saved;

			accountSignatures[key] = (saved, signatures);
			Edit (saved, signatures, (p, v) => p.SetSignatures (account, v), v => {
				accountSignatures[key] = (v, v);
				if (SignatureAccountId == account)
					ShowSignatures (v);
			}, v => accountSignatures[key] = (v, v), $"signatures:{key:N}");
			ShowSignatures (signatures);
		}

		async void OnSignatureDefault (object? sender, SelectionChangedEventArgs e)
		{
			if (SignatureList.ItemsSource is not MailSignature[] current || sender is not ComboBox combo || combo.SelectedIndex < 0)
				return;

			int index = combo.SelectedIndex - 1;
			var updated = current.Select ((s, i) => combo == NewSignatureDefault ?
				s with { DefaultForNewMessages = i == index } : s with { DefaultForResponses = i == index }).ToArray ();
			int selection = SignatureList.SelectedIndex;

			try {
				EditSignatures (updated);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				ShowSignatures (current);
				SignatureList.SelectedIndex = selection;
				await MessageBox.ShowAsync (this, string.Format (Localization.Settings.CannotSaveTheDefaultSignature, ex.Message), Localization.Settings.Signatures, MessageBoxButton.OK, MessageBoxImage.Error);
				return;
			}

			SignatureList.SelectedIndex = selection;
		}

		void OnComposeFormat (object? sender, RoutedEventArgs e)
		{
			Edit (Preferences.User.DefaultComposeFormat, HtmlFormat.IsChecked == true ? TextFormat.Html : TextFormat.Plain, (p, v) => p.DefaultComposeFormat = v,
				_ => ShowComposeFormat ());
		}

		void SetAccounts (IReadOnlyList<MailAccount> accounts)
		{
			var selected = SignatureAccountId;
			var rows = accounts.Select (account => Row (account, accounts.Count > 1)).ToArray ();

			AccountsList.ItemsSource = rows;
			ShowIndexAccounts (rows);
			EmptyNotice.IsVisible = accounts.Count == 0;
			SignatureAccount.SelectionChanged -= OnSignatureAccountChanged;
			SignatureAccount.ItemsSource = rows;
			SignatureAccount.SelectedItem = rows.FirstOrDefault (row => row.Account.Id == selected) ?? rows.FirstOrDefault ();
			SignatureAccount.IsEnabled = rows.Length > 1;
			SignatureAccount.SelectionChanged += OnSignatureAccountChanged;
			LoadSignatures ();
			LoadRulesPage ();
			LoadJunkPage ();
		}

		async void OnAddAccount (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.AddAccount");

			if (await addAccount (this) is { } accounts)
				SetAccounts (accounts);
		}

		static AccountRow Row (MailAccount account, bool canReorder)
		{
			string address = account.EmailAddress ?? account.Login;
			string host = account.Host.TrimEnd ('.').ToLowerInvariant ();
			bool outlook = address.Split ('@').Last ().ToLowerInvariant () is "outlook.com" or "hotmail.com" or "live.com" or "msn.com";
			string service, logo;

			switch (account.Provider, host) {
			case (MailHost.Gmail, _):
			case (_, "imap.gmail.com" or "imap.googlemail.com" or "pop.gmail.com"):
				(service, logo) = ("Gmail", "google");
				break;
			case (MailHost.Microsoft365, _):
			case (_, "outlook.office365.com" or "imap-mail.outlook.com"):
				(service, logo) = outlook ? ("Outlook.com", "outlook") : ("Microsoft 365", "office365");
				break;
			case (_, "imap.mail.yahoo.com" or "pop.mail.yahoo.com" or "imap.mail.yahoo.co.jp" or "pop.mail.yahoo.co.jp"):
				(service, logo) = ("Yahoo! Mail", "yahoo");
				break;
			default:
				var protocol = account.Provider == MailHost.Pop3 ? "POP3" : "IMAP";
				(service, logo) = ($"{protocol} · {account.Host}", "other");
				break;
			}

			return new AccountRow (account, address, service, ProviderLogos.Get (logo), canReorder);
		}

		async void OnManage (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.Manage");

			if (sender is not Control { DataContext: AccountRow row })
				return;

			ManagePage.DataContext = row;

			var account = row.Account;

			EmailAddress.Text = row.Address;
			AccountDescription.Text = account.Description;
			SenderIdentity.IsVisible = account.Provider is MailHost.Other or MailHost.Pop3;
			SendingIdentities.IsVisible = account.Provider is MailHost.Gmail or MailHost.Microsoft365;
			ManageGmailSenders.IsVisible = account.Provider == MailHost.Gmail;
			SenderHelp.Text = account.Provider == MailHost.Gmail
				? Localization.Settings.AddEditOrRemoveAddressesUnderSendMail
				: Localization.Settings.MicrosoftListsTheAliasesOnYourMailboxYour;
			SenderName.Text = account.DisplayName;
			ServerSection.IsExpanded = false;
			ServerSection.IsVisible = account.Provider != MailHost.Gmail;

			// Gmail-hosted IMAP keeps a collapsible section; every other provider shows the server fields inline.
			bool inline = row.Service != "Gmail";

			ServerSection.Classes.Set ("Inline", inline);
			ServerSection.Margin = inline ? new Thickness (0) : new Thickness (0, 10, 0, 0);

			try {
				if (SendingIdentities.IsVisible)
					LoadSenders (account, account.PreferredSender);

				if (account.Provider != MailHost.Gmail) {
					Servers.LoadAccount (account);

					// OAuth profiles store a token cache rather than an incoming password.
					if (Servers.IncomingPassword.IsEnabled)
						Servers.IncomingPassword.Password = AccountSignIn.UnprotectPassword (book.ReadCredential (account.Id), account.Id);

					if (book.ReadSmtpCredential (account.Id) is { } smtp) {
						Servers.SmtpPassword.Password = AccountSignIn.UnprotectPassword (smtp, account.Id);
						smtpPrefilled = true;
					}
				}
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or
				CryptographicException or KeyNotFoundException) {
				ClearPasswords ();
				await MessageBox.ShowAsync (this, string.Format (Localization.Settings.CannotLoadTheSavedAccountSettings, ex.Message), Localization.Settings.ManageAccount, MessageBoxButton.OK, MessageBoxImage.Error);

				return;
			}

			EditError.Text = string.Empty;
			FilingSection.IsVisible = account.Provider != MailHost.Pop3;
			AutoDownloadPop.IsVisible = account.Provider == MailHost.Pop3;
			AutoDownloadPop.IsChecked = account.AutoDownloadPop;

			if (FilingSection.IsVisible)
				LoadFilingFolders (account);

			ManageReplicaCache.IsVisible = DeveloperMode.IsEnabled && ReplicaCacheWindow.IsAvailable (account, ImapInbox.DirectoryFor (account));
			AccountListPage.IsVisible = false;
			ManagePage.IsVisible = true;
			EditScroll.ScrollToHome ();
			AccountDescription.Focus ();
		}

		void LoadSenders (MailAccount account, string? preferred)
		{
			var label = account.Provider == MailHost.Gmail ? Localization.Settings.UseGmailDefault : Localization.Settings.UsePrimaryAddress;
			var senders = book.GetSendingIdentities ([account]);
			var providerDefault = senders.Single (identity => identity.IsDefault);
			var choices = new List<ComboBoxItem> {
				new ComboBoxItem { Content = $"{label} ({providerDefault.Address})" }
			};

			foreach (var identity in senders.Where (identity => identity.IsProviderManaged))
				choices.Add (new ComboBoxItem { Content = identity.Label, Tag = identity.Address });

			DefaultSender.ItemsSource = choices;
			DefaultSender.SelectedItem = choices.FirstOrDefault (item => preferred != null &&
				preferred.Equals (item.Tag as string, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
			SenderStatus.Text = providerDefault.IsProviderManaged ? string.Empty : Localization.Settings.ChooseRefreshToRetrieveYourSendingIdentities;
		}

		void OnManageSenders (object? sender, RoutedEventArgs e)
		{
			if (!ManageActions.IsEnabled || ManagePage.DataContext is not AccountRow { Account.Provider: MailHost.Gmail } row)
				return;

			var login = Uri.EscapeDataString (row.Account.Login);

			SenderStatus.Text = DesktopLauncher.Open ($"https://mail.google.com/mail/?authuser={login}#settings/accounts")
				? Localization.Settings.ChooseRefreshAfterMakingChangesInGmail
				: Localization.Settings.CouldNotOpenGmailSettingsInYourBrowser;
		}

		async void OnRefreshSenders (object? sender, RoutedEventArgs e)
		{
			if (!ManageActions.IsEnabled || senderRefresh != null || ManagePage.DataContext is not AccountRow { Account.Provider: MailHost.Gmail or MailHost.Microsoft365 } row)
				return;

			using var stop = new CancellationTokenSource ();
			var preferred = (DefaultSender.SelectedItem as ComboBoxItem)?.Tag as string;

			senderRefresh = stop;
			RefreshSenders.IsEnabled = DefaultSender.IsEnabled = SaveAccountButton.IsEnabled = DeleteAccountButton.IsEnabled = false;
			SenderStatus.Text = Localization.Settings.RefreshingSendingIdentitiesFollowAnyPromptsInYour;

			try {
				await Task.Run (() => AccountSignIn.RefreshSendingIdentitiesAsync (book, row.Account, interactive: true, stop.Token), stop.Token);

				if (!stop.IsCancellationRequested) {
					LoadSenders (row.Account, preferred);
					SenderStatus.Text = Localization.Settings.SendingIdentitiesRefreshed;
				}
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// The account editor closed.
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex) || ex is System.ComponentModel.Win32Exception) {
				if (!stop.IsCancellationRequested)
					SenderStatus.Text = string.Format (Localization.Settings.CannotRefreshSendingIdentities, ex.Message);
			} finally {
				senderRefresh = null;
				RefreshSenders.IsEnabled = DefaultSender.IsEnabled = SaveAccountButton.IsEnabled = DeleteAccountButton.IsEnabled = true;
			}
		}

		void LoadFilingFolders (MailAccount account)
		{
			try {
				var choices = MailDiscovery.CachedFolders (account);

				FilingFolders.LoadAccount (account, choices);
				EditError.Text = choices.Names.Length == 0 ? Localization.Settings.NoFoldersHaveBeenSyncedReconnectToThis : string.Empty;
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or
				InvalidOperationException or JsonException) {
				FilingSection.IsVisible = false;
				EditError.Text = string.Format (Localization.Settings.CannotLoadTheSavedFolderList, ex.Message);
			}
		}

		/// <summary>
		/// Notifies the host that a local trim may have invalidated this account's body searches.
		/// </summary>
		internal event Action<Guid>? ReplicaContentRemoved;

		/// <summary>
		/// Requests a fresh view of the affected account after journal recovery.
		/// </summary>
		internal event Action<Guid>? ReplicaEditsChanged;

		/// <summary>
		/// Gets or sets the host's callback for synchronizing the reviewed store on the folder queue.
		/// </summary>
		internal Func<OfflineMailStore, CancellationToken, Task>? SyncReplicaEditsAsync { get; set; }

		async void OnManageReplicaCache (object? sender, RoutedEventArgs e)
		{
			if (ManagePage.DataContext is not AccountRow row || !ManageActions.IsEnabled)
				return;

			var dialog = new ReplicaCacheWindow (row.Account, ImapInbox.DirectoryFor (row.Account)) {
				SyncChangesAsync = ReplicaAccount.IsSelected (row.Account, ReplicaAccount.SelectedId) ? SyncReplicaEditsAsync : null
			};

			await dialog.ShowDialog (this);

			if (dialog.EditsChanged)
				ReplicaEditsChanged?.Invoke (row.Account.Id);
			else if (dialog.ContentRemoved)
				ReplicaContentRemoved?.Invoke (row.Account.Id);
		}

		async void OnDeleteAccount (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.DeleteAccount");

			if (!ManageActions.IsEnabled || ManagePage.DataContext is not AccountRow row)
				return;

			ManageActions.IsEnabled = false;
			EditError.Text = string.Empty;
			DeleteStatus.Text = Localization.Settings.CheckingForUnsyncedChanges;
			DeleteStatus.IsVisible = true;

			try {
				var account = row.Account;
				bool pending = await Task.Run (() => ImapInbox.HasPendingChanges (account) ||
					ReplicaAccount.HasPendingChanges (ImapInbox.DirectoryFor (account), account.Id));

				if (!IsVisible)
					return;

				string warning = string.Format (Localization.Settings.RemoveFromDoodleMailAndPermanentlyDeleteIts, account.EmailAddress ?? account.Login, account.Host);

				if (pending)
					warning += Localization.Settings.ThisCacheContainsUnsyncedChangesDeletingItWill;

				warning += Localization.Settings.MailOnTheServerMessagesInLocalInbox;

				DeleteStatus.IsVisible = false;

				if (await MessageBox.ShowAsync (this, warning, Localization.Settings.DeleteAccount, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;

				DeleteStatus.Text = Localization.Settings.RemovingAccountAndClearingItsOfflineCache;
				DeleteStatus.IsVisible = true;
				removingAccount = true;
				SetAccounts (await deleteAccount (this, account));
				OnBackToList (sender, e);
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or
				KeyNotFoundException or InvalidOperationException or NotSupportedException or FormatException or JsonException) {
				EditError.Text = string.Format (Localization.Settings.CannotDeleteAccount, ex.Message);
			} finally {
				removingAccount = false;
				DeleteStatus.IsVisible = false;
				ManageActions.IsEnabled = true;
			}
		}

		void OnOutgoingIdentityChanged (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.OutgoingIdentityChanged");

			if (!smtpPrefilled || ManagePage.DataContext is not AccountRow { Account.Smtp: { } smtp })
				return;

			if (StringComparer.OrdinalIgnoreCase.Equals (smtp.Host, (Servers.SmtpHost.Text ?? string.Empty).Trim ()) && smtp.Username == (Servers.SmtpUser.Text ?? string.Empty).Trim ())
				return;

			Servers.SmtpPassword.Clear ();
			smtpPrefilled = false;
		}

		void ClearPasswords ()
		{
			smtpPrefilled = false;
			Servers.IncomingPassword.Clear ();
			Servers.SmtpPassword.Clear ();
		}

		void OnBackToList (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.BackToList");

			senderRefresh?.Cancel ();
			ClearPasswords ();

			ManagePage.IsVisible = false;
			ManagePage.DataContext = null;
			AccountListPage.IsVisible = true;
			Dispatcher.UIThread.Post (() => AddAccountButton.Focus ());
		}

		async void OnSaveAccount (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("SettingsWindow.SaveAccount");

			if (ManagePage.DataContext is not AccountRow row)
				return;

			var account = row.Account;
			var updated = FilingSection.IsVisible && FilingFolders.HasChanges ? FilingFolders.Apply (account) : account;

			updated = updated with { Description = (AccountDescription.Text ?? string.Empty).Trim () };

			if (account.Provider == MailHost.Pop3)
				updated = updated with { AutoDownloadPop = AutoDownloadPop.IsChecked == true };

			if (account.Provider is MailHost.Other or MailHost.Pop3)
				updated = updated with { DisplayName = (SenderName.Text ?? string.Empty).Trim () };
			else if (account.Provider is MailHost.Gmail or MailHost.Microsoft365)
				updated = updated with { PreferredSender = (DefaultSender.SelectedItem as ComboBoxItem)?.Tag as string };

			string password = string.Empty;
			string outgoing = string.Empty;
			bool clear = false;

			if (account.Provider != MailHost.Gmail) {
				if (Servers.ValidateFields (requireSmtp: account.Smtp != null) is { } error) {
					ServerSection.IsExpanded = true;
					EditError.Text = error;

					return;
				}

				var smtp = Servers.ReadSmtp ();
				var security = (ConnectionSecurity) Servers.IncomingSecurity.SelectedIndex;

				if ((security == ConnectionSecurity.None && account.Security != security ||
					smtp?.Security == ConnectionSecurity.None && account.Smtp?.Security != smtp.Security) &&
					await MessageBox.ShowAsync (this, Localization.Settings.WithoutTLSSomeoneOnTheNetworkMayRead,
						Localization.Settings.UnencryptedConnection, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;

				updated = updated with { Port = int.Parse (Servers.IncomingPort.Text ?? string.Empty), Security = security, Smtp = smtp };
				password = Servers.IncomingPassword.Password;
				outgoing = Servers.SmtpPassword.Password;
				clear = outgoing.Length == 0;
			}

			IsEnabled = false;

			try {
				var accounts = await saveAccount (updated, password.Length == 0 ? null : AccountSignIn.ProtectPassword (password, account.Id),
					outgoing.Length == 0 ? null : AccountSignIn.ProtectPassword (outgoing, account.Id), clear);

				SetAccounts (accounts);
				OnBackToList (sender, e);
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or
				CryptographicException or KeyNotFoundException or InvalidOperationException) {
				EditError.Text = string.Format (Localization.Settings.CannotSaveAccountSettings, ex.Message);
			} finally {
				IsEnabled = true;
			}
		}

		void OnLayout (object? sender, RoutedEventArgs e)
		{
			Edit (savedBelow, BelowPane.IsChecked == true, (p, v) => p.Set ("readingPaneBelow", v),
				v => (v ? BelowPane : RightPane).IsChecked = true, v => {
					savedBelow = v;
					setLayout (v);
				});
		}
	}
}
