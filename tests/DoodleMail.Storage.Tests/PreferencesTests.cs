// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Nodes;
using DoodleMail.Desktop;
using MimeKit.Text;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class PreferencesTests
	{
		string path = null!;

		[SetUp]
		public void SetUp ()
		{
			path = Path.Combine (Path.GetTempPath (), Guid.NewGuid ().ToString ("N") + ".json");
		}

		[TearDown]
		public void TearDown ()
		{
			File.Delete (path);
		}

		/// <summary>
		/// A 1080p laptop with a taskbar must fit the entire window, not just its client area.
		/// The monitor scale applies to physical pixels but not to the measured frame in logical units.
		/// </summary>
		[TestCase (1.0, 1032, 1904, 993)]
		[TestCase (1.25, 1020, 1520, 777)]
		[TestCase (1.5, 1008, 1264, 633)]
		[TestCase (1.75, 996, 1081, 530)]
		[TestCase (2.0, 984, 944, 453)]
		public void WindowClientFitsScaledWorkArea (double scale, int workHeight, int width, int height)
		{
			var limit = WindowDimensions.ClientLimit (1920, workHeight, scale, 16, 39);

			Assert.That (limit, Is.EqualTo (new WindowDimensions (width, height)));
		}

		[Test]
		public void FirstRunReadsDefaultsWithoutMissingFileExceptions ()
		{
			var preferences = new Preferences (path);
			int missing = 0;
			EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> observe = (_, args) => {
				if (args.Exception is FileNotFoundException ex && ex.FileName == path)
					Interlocked.Increment (ref missing);
			};

			AppDomain.CurrentDomain.FirstChanceException += observe;
			try {
				Assert.That (preferences.Appearance, Is.EqualTo (AppearanceMode.System));
				Assert.That (preferences.Signatures, Is.Empty);
			} finally {
				AppDomain.CurrentDomain.FirstChanceException -= observe;
			}

			Assert.That (missing, Is.Zero);
			Assert.That (File.Exists (path), Is.False);
		}

		/// <summary>
		/// Neither existing Gravatar consent nor enabling one logo source authorizes the other.
		/// </summary>
		[Test]
		public void SenderLogosRequireSeparateConsentEvenWithGravatarEnabled ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.SenderPhotos, Is.EqualTo ((false, false, false)));
			preferences.Set ("gravatarPhotos", true);
			Assert.That (preferences.SenderPhotos, Is.EqualTo ((false, true, false)));
			preferences.Set ("bimiLogos", true);
			Assert.That (new Preferences (path).SenderPhotos, Is.EqualTo ((true, true, false)));
			preferences.Set ("senderFavicons", true);
			preferences.Set ("bimiLogos", false);
			Assert.That (new Preferences (path).SenderPhotos, Is.EqualTo ((false, true, true)));
		}

		[Test]
		public void SavedSearchesRetainScopeAndQueryAcrossRestarts ()
		{
			var preferences = new Preferences (path) { SearchSyntax = SearchSyntax.Outlook };
			var area = new SearchArea (SearchScope.Subfolders, true);
			var search = new SavedSearch ("Receipts", "subject:receipt newer_than:30d", SearchSyntax.Gmail, area, "local/12",
				FolderFilter.Unread, MailSortField.Size, true);
			var other = search with { Name = "Invoices", Text = "subject:invoice", Anchor = "local/13" };

			preferences.AddSavedSearch (search with { Name = " Receipts " });
			new Preferences (path).AddSavedSearch (other);

			var reopened = new Preferences (path);

			Assert.That (reopened.SearchSyntax, Is.EqualTo (SearchSyntax.Outlook));
			Assert.That (reopened.SavedSearches, Is.EqualTo (new[] { search, other }));
			Assert.Throws<ArgumentException> (() => reopened.AddSavedSearch (other with { Name = "receipts" }));
			Assert.Throws<ArgumentException> (() => reopened.AddSavedSearch (other with { Name = "Incomplete", Text = " " }));
			Assert.Throws<IOException> (() => reopened.RemoveSavedSearch (search with { Anchor = "local/14" }));
			Assert.That (reopened.SavedSearches, Is.EqualTo (new[] { search, other }));

			preferences.RemoveSavedSearch (search);
			Assert.That (new Preferences (path).SavedSearches, Is.EqualTo (new[] { other }));
		}

		[TestCase ("""{"savedSearches":[{"name":"Existing"}]}""")]
		[TestCase ("""{"savedSearches":null}""")]
		public void SavingDoesNotOverwriteMalformedSearches (string malformed)
		{
			var preferences = new Preferences (path);
			var search = new SavedSearch ("Unread", "is:unread", SearchSyntax.Gmail, default, "local/1", FolderFilter.All, MailSortField.Date, false);

			File.WriteAllText (path, malformed);
			Assert.Throws<IOException> (() => preferences.AddSavedSearch (search));
			Assert.Throws<IOException> (() => preferences.RemoveSavedSearch (search));
			Assert.That (File.ReadAllText (path), Is.EqualTo (malformed));
		}

		[Test]
		public void SmartFolderPinsAndShortcutsSurviveReloadWithoutChangingTheSearch ()
		{
			var preferences = new Preferences (path);
			var search = new SavedSearch ("Receipts", "subject:receipt", SearchSyntax.Gmail, new SearchArea (SearchScope.Subfolders, true),
				"local/12", FolderFilter.Flagged, MailSortField.Size, true);
			var other = search with { Name = "Invoices", Text = "subject:invoice", Pinned = true };

			preferences.AddSavedSearch (search);
			preferences.AddSavedSearch (other);
			preferences.SetSmartFolder (search, true, 3);

			var reopened = new Preferences (path);
			var pinned = search with { Pinned = true, Shortcut = 3 };

			Assert.That (reopened.SavedSearches, Is.EqualTo (new[] { pinned, other }));
			Assert.Throws<ArgumentException> (() => reopened.SetSmartFolder (other, true, 3));
			Assert.Throws<ArgumentException> (() => reopened.SetSmartFolder (other, true, 10));
			Assert.Throws<IOException> (() => preferences.SetSmartFolder (search, true));
			Assert.That (reopened.SavedSearches, Is.EqualTo (new[] { pinned, other }));

			reopened.SetSmartFolder (pinned, false);
			preferences.SetSmartFolder (other, true, 3);
			Assert.That (reopened.SavedSearches, Is.EqualTo (new[] { search, other with { Shortcut = 3 } }));
		}

		[Test]
		public void ExistingSavedSearchesStartUnpinned ()
		{
			var preferences = new Preferences (path);

			File.WriteAllText (path, """
				{"savedSearches":[{"name":"Receipts","text":"subject:receipt","syntax":0,
				 "area":{"scope":0,"includeJunkAndTrash":false},"anchor":"local/12","filter":0,"field":1,"descending":true}]}
				""");

			var search = preferences.SavedSearches.Single ();

			Assert.That (search.Pinned, Is.False);
			Assert.That (search.Shortcut, Is.Zero);
			preferences.SetSmartFolder (search, true);
			Assert.That (preferences.SavedSearches.Single (), Is.EqualTo (search with { Pinned = true }));
		}

		[Test]
		public void UndoSendDefaultsToTenSecondsAndPersistsOffAndDelays ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.UndoSendSeconds, Is.EqualTo (10));
			foreach (int seconds in new[] { 0, 5, 10, 20, 30 }) {
				preferences.Update (edit => edit.UndoSendSeconds = seconds);
				Assert.That (new Preferences (path).UndoSendSeconds, Is.EqualTo (seconds));
			}

			Assert.Throws<ArgumentOutOfRangeException> (() => preferences.UndoSendSeconds = -1);
			preferences.Set ("undoSendSeconds", 999);
			Assert.That (new Preferences (path).UndoSendSeconds, Is.EqualTo (10));
		}

		[TestCase (TextFormat.Html, "html")]
		[TestCase (TextFormat.Plain, "plain")]
		public void DefaultComposeFormatRoundTripsAsString (TextFormat format, string serialized)
		{
			var preferences = new Preferences (path);
			Assert.That (preferences.DefaultComposeFormat, Is.EqualTo (TextFormat.Html));
			preferences.DefaultComposeFormat = format;
			var reopened = new Preferences (path);
			Assert.That (reopened.Get<string> ("defaultComposeFormat"), Is.EqualTo (serialized));
			Assert.That (reopened.DefaultComposeFormat, Is.EqualTo (format));
		}

		[Test]
		public void GroupingChoicesPersistAsOneSetting ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.ListGrouping, Is.EqualTo (MessageGrouping.None));
			foreach (var grouping in new[] { MessageGrouping.Thread, MessageGrouping.None, MessageGrouping.Conversation }) {
				preferences.ListGrouping = grouping;
				var settings = JsonNode.Parse (File.ReadAllText (path))!.AsObject ();

				Assert.That (settings.Count, Is.EqualTo (1));
				Assert.That ((string?) settings["messageGrouping"], Is.EqualTo (grouping.ToString ()));
				Assert.That (new Preferences (path).ListGrouping, Is.EqualTo (grouping));
			}
		}

		[Test]
		public void ObsoleteGroupingFlagsAreIgnoredAndRemovedOnSave ()
		{
			var preferences = new Preferences (path);

			File.WriteAllText (path, """{"threaded":true,"indentConversations":true,"playMailSound":true}""");
			Assert.That (preferences.ListGrouping, Is.EqualTo (MessageGrouping.None));
			preferences.ListGrouping = MessageGrouping.Conversation;

			var settings = JsonNode.Parse (File.ReadAllText (path))!.AsObject ();

			Assert.That (settings.ContainsKey ("threaded") || settings.ContainsKey ("indentConversations"), Is.False);
			Assert.That ((string?) settings["messageGrouping"], Is.EqualTo ("Conversation"));
			Assert.That ((bool?) settings["playMailSound"], Is.True);
		}

		[Test]
		public void FolderSearchSyntaxDefaultsToGmailAndPersistsTheSavedChoice ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.SearchSyntax, Is.EqualTo (SearchSyntax.Gmail));
			preferences.Update (edit => edit.SearchSyntax = SearchSyntax.Outlook);
			Assert.That (new Preferences (path).SearchSyntax, Is.EqualTo (SearchSyntax.Outlook));

			preferences.Set ("searchSyntax", "Unknown");
			Assert.That (new Preferences (path).SearchSyntax, Is.EqualTo (SearchSyntax.Gmail));
		}

		[Test]
		public void OfflineSearchCacheSizePersistsInWholeMiB ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.SearchCacheMiB, Is.EqualTo (100));
			Assert.Throws<ArgumentOutOfRangeException> (() => preferences.SearchCacheMiB = 9);
			Assert.Throws<ArgumentOutOfRangeException> (() => preferences.SearchCacheMiB = long.MaxValue);

			preferences.Update (edit => edit.SearchCacheMiB = 4096);
			Assert.That (new Preferences (path).SearchCacheMiB, Is.EqualTo (4096));
			preferences.SearchCacheMiB = 10;
			Assert.That (new Preferences (path).SearchCacheMiB, Is.EqualTo (10));
		}

		[Test]
		public void BackgroundSearchDownloadsRequireOptIn ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.DownloadForSearch, Is.False);
			preferences.Update (edit => edit.DownloadForSearch = true);
			Assert.That (new Preferences (path).DownloadForSearch, Is.True);
			preferences.Update (edit => edit.DownloadForSearch = false);
			Assert.That (new Preferences (path).DownloadForSearch, Is.False);
		}

		[Test]
		public void SearchRefinementsOpenByDefaultAndCanBeDisabledAcrossRestarts ()
		{
			var preferences = new Preferences (path) { SearchSyntax = SearchSyntax.Outlook };

			Assert.That (preferences.AutoShowRefinements, Is.True);
			preferences.Update (edit => edit.AutoShowRefinements = false);

			var reopened = new Preferences (path);

			Assert.That (reopened.AutoShowRefinements, Is.False);
			Assert.That (reopened.SearchSyntax, Is.EqualTo (SearchSyntax.Outlook));
			Assert.That (reopened.ExpandedRefinements, Is.Null);
			reopened.ExpandedRefinements = ["Dates", "Contacts"];
			Assert.That (new Preferences (path).ExpandedRefinements, Is.EqualTo (new[] { "Dates", "Contacts" }));
			reopened.ExpandedRefinements = [];
			Assert.That (new Preferences (path).ExpandedRefinements, Is.Empty);
		}

		[Test]
		public void SearchHighlightDefaultsToMagentaAndPersistsOnlyPaletteColors ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.SearchHighlightColor, Is.EqualTo ("#FF00FF"));
			preferences.Update (edit => edit.SearchHighlightColor = "#80FFFF");
			Assert.That (new Preferences (path).SearchHighlightColor, Is.EqualTo ("#80FFFF"));

			Assert.Throws<ArgumentOutOfRangeException> (() => preferences.SearchHighlightColor = "#0099FF");
			Assert.That (preferences.SearchHighlightColor, Is.EqualTo ("#80FFFF"));
			preferences.SearchHighlightColor = "#FF00FF";
			Assert.That (new Preferences (path).SearchHighlightColor, Is.EqualTo ("#FF00FF"));

			preferences.Set ("searchHighlightColor", "#0099FF");
			Assert.That (new Preferences (path).SearchHighlightColor, Is.EqualTo ("#FF00FF"));
		}

		[Test]
		public void ImageDomainEditsPreserveReaderPermissionsChangedSinceOpeningSettings ()
		{
			var preferences = new Preferences (path);

			preferences.Set ("trustedImageHosts", new[] { "remove.example", "keep.example" });
			preferences.ChangeTrustedImageHosts (["reader.example"], ["keep.example"]);
			preferences.Update (p => p.ChangeTrustedImageHosts (["settings.example", "READER.example"], ["REMOVE.example"]));

			Assert.That (new Preferences (path).TrustedImageHosts, Is.EqualTo (new[] { "reader.example", "settings.example" }));
		}

		[Test]
		public void PageSavePreservesOtherSettingsAndCommitsOnlyACompleteEdit ()
		{
			var preferences = new Preferences (path);

			preferences.PlayMailSound = true;
			Assert.Throws<ArgumentOutOfRangeException> (() => preferences.Update (edit => {
				edit.Appearance = AppearanceMode.Dark;
				edit.AccentColor = (AccentColorChoice) (-1);
			}));
			Assert.That (preferences.Appearance, Is.EqualTo (AppearanceMode.System));

			preferences.Update (edit => {
				edit.Appearance = AppearanceMode.Dark;
				edit.AccentColor = AccentColorChoice.Purple;
			});
			var reopened = new Preferences (path);

			Assert.That (reopened.Appearance, Is.EqualTo (AppearanceMode.Dark));
			Assert.That (reopened.AccentColor, Is.EqualTo (AccentColorChoice.Purple));
			Assert.That (reopened.PlayMailSound, Is.True);
		}

		[Test]
		public void RowQuickActionsPreserveTheirIndependentDefaultsAndOverrides ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.ShowMoveQuickAction || preferences.ShowReadQuickAction, Is.False);
			Assert.That (preferences.ShowFlagQuickAction, Is.True);
			Assert.That (preferences.ShowDeleteQuickAction, Is.True);
			Assert.That (preferences.ShowArchiveQuickAction, Is.False);
			preferences.ShowFlagQuickAction = false;
			preferences.ShowMoveQuickAction = true;
			var reopened = new Preferences (path);

			Assert.That (reopened.ShowMoveQuickAction, Is.True);
			Assert.That (reopened.ShowReadQuickAction, Is.False);
			Assert.That (reopened.ShowDeleteQuickAction, Is.True);
			reopened.ShowDeleteQuickAction = false;
			reopened.ShowArchiveQuickAction = true;
			reopened.ShowReadQuickAction = true;
			reopened.ShowMoveQuickAction = false;

			var updated = new Preferences (path);
			Assert.That (updated.ShowMoveQuickAction, Is.False);
			Assert.That (updated.ShowReadQuickAction, Is.True);
			Assert.That (updated.ShowFlagQuickAction, Is.False);
			Assert.That (updated.ShowDeleteQuickAction, Is.False);
			Assert.That (updated.ShowArchiveQuickAction, Is.True);
		}

		[Test]
		public void ReadingOnlyTheSelectedMessagePreservesConversationOrder ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.ShowReaderConversation && preferences.ReaderNewestOnTop, Is.True);
			preferences.ReaderNewestOnTop = false;
			preferences.ShowReaderConversation = false;

			var saved = new Preferences (path);

			Assert.That (saved.ShowReaderConversation, Is.False);
			saved.ShowReaderConversation = true;
			Assert.That (new Preferences (path).ReaderNewestOnTop, Is.False);
		}

		[Test]
		public void MovingAMessageLeavesTheReaderEmptyUnlessANeighborIsRequested ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.AfterMovingMessage, Is.EqualTo (AfterMove.None));
			foreach (var action in new[] { AfterMove.Next, AfterMove.Previous, AfterMove.None }) {
				preferences.AfterMovingMessage = action;
				Assert.That (new Preferences (path).AfterMovingMessage, Is.EqualTo (action));
			}
		}

		[Test]
		public void WindowsMailSoundIsOptInAndSurvivesDisablingDesktopAlerts ()
		{
			var preferences = new Preferences (path);

			preferences.DesktopMailNotifications = true;
			Assert.That (preferences.PlayMailSound, Is.False);
			preferences.PlayMailSound = true;
			preferences.DesktopMailNotifications = false;

			var reopened = new Preferences (path);
			Assert.That (reopened.PlayMailSound, Is.True);
			Assert.That (reopened.DesktopMailNotifications, Is.False);
		}

		[Test]
		public void TaskbarEnvelopeDefaultsOnIndependentlyOfDesktopNotifications ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.TaskbarEnvelope, Is.True);
			Assert.That (preferences.DesktopMailNotifications, Is.False);

			preferences.DesktopMailNotifications = true;
			preferences.TaskbarEnvelope = false;

			var reopened = new Preferences (path);
			Assert.That (reopened.DesktopMailNotifications, Is.True);
			Assert.That (reopened.TaskbarEnvelope, Is.False);
		}

		[Test]
		public void AccentColorCanBeChangedAndResetIndependentlyOfAppearance ()
		{
			var preferences = new Preferences (path);
			preferences.Appearance = AppearanceMode.Dark;
			Assert.That (preferences.AccentColor, Is.EqualTo (AccentColorChoice.Blue));

			preferences.AccentColor = AccentColorChoice.Purple;
			var reopened = new Preferences (path);
			Assert.That (reopened.AccentColor, Is.EqualTo (AccentColorChoice.Purple));
			reopened.AccentColor = AccentColorChoice.Blue;
			Assert.That (preferences.AccentColor, Is.EqualTo (AccentColorChoice.Blue));
			Assert.That (preferences.Get<string> ("accentColor"), Is.EqualTo ("Blue"));
			Assert.That (preferences.Appearance, Is.EqualTo (AppearanceMode.Dark));
		}

		[TestCase ("Windows")]
		[TestCase ("LightGray")]
		[TestCase ("Blue")]
		[TestCase ("Gray")]
		[TestCase ("Neutral")]
		public void DefaultAndLegacyAccentNamesUseBlue (string name)
		{
			var preferences = new Preferences (path);

			preferences.Set ("accentColor", name);
			Assert.That (new Preferences (path).AccentColor, Is.EqualTo (AccentColorChoice.Blue));
		}

		[Test]
		public void AppearanceFollowsWindowsUntilAnOverrideIsSaved ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.Appearance, Is.EqualTo (AppearanceMode.System));
			preferences.Appearance = AppearanceMode.Dark;
			Assert.That (new Preferences (path).Appearance, Is.EqualTo (AppearanceMode.Dark));
			preferences.Appearance = AppearanceMode.System;
			Assert.That (new Preferences (path).Appearance, Is.EqualTo (AppearanceMode.System));
		}

		[Test]
		public void ReceivedDateFormatDefaultsToIsoAndRetainsTheSelectedPattern ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.ReceivedDatePattern, Is.EqualTo ("yyyy-MM-dd"));
			preferences.ReceivedDatePattern = "d/M/yyyy";
			Assert.That (new Preferences (path).ReceivedDatePattern, Is.EqualTo ("d/M/yyyy"));
			Assert.Throws<ArgumentOutOfRangeException> (() => preferences.ReceivedDatePattern = "invalid");
		}

		[Test]
		public void ReceivedTimeFormatHonorsLegacyClockUntilANewPatternIsSaved ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.ReceivedTimePattern, Is.EqualTo ("h:mm tt"));
			preferences.Set ("use24HourTime", true);
			Assert.That (preferences.ReceivedTimePattern, Is.EqualTo ("HH:mm"));

			foreach (var pattern in new[] { "H:mm", "hh:mm tt" }) {
				preferences.ReceivedTimePattern = pattern;
				Assert.That (new Preferences (path).ReceivedTimePattern, Is.EqualTo (pattern));
			}
		}

		[Test]
		public void NamedSignaturesPreserveRichTextAndOtherPreferences ()
		{
			var preferences = new Preferences (path);
			const string formatted = "<b>Regards</b>";
			var logo = new ComposerPicture (Guid.NewGuid (), "gif", "GIF89a"u8.ToArray (), "logo.gif");
			preferences.Density = ListDensity.Large;
			preferences.Signatures = [new MailSignature ("Work", formatted) { DefaultForResponses = true, Pictures = [logo] }, new MailSignature ("Personal", formatted) { DefaultForNewMessages = true }];

			var reopened = new Preferences (path);
			Assert.That (reopened.Signatures.Select (s => s.Name), Is.EqualTo (new[] { "Work", "Personal" }));
			Assert.That (reopened.Signatures[0].Html, Is.EqualTo (formatted));
			var picture = reopened.Signatures[0].Pictures.Single ();
			Assert.That (picture.Marker, Is.EqualTo (logo.Marker));
			Assert.That (picture.Bytes, Is.EqualTo (logo.Bytes));
			Assert.That (picture.Name, Is.EqualTo (logo.Name));
			Assert.That (reopened.Signatures.Single (s => s.DefaultForNewMessages).Name, Is.EqualTo ("Personal"));
			Assert.That (reopened.Signatures.Single (s => s.DefaultForResponses).Name, Is.EqualTo ("Work"));
			reopened.Signatures = [reopened.Signatures[1] with { Name = "Home" }];
			Assert.That (preferences.Signatures.Single ().Name, Is.EqualTo ("Home"));
			Assert.That (preferences.Signatures.Single ().DefaultForNewMessages, Is.True);
			Assert.That (preferences.Signatures.Any (s => s.DefaultForResponses), Is.False);
			Assert.That (preferences.Density, Is.EqualTo (ListDensity.Large));
		}

		/// <summary>
		/// Checks that the initial inline signature can be edited or removed for one account without affecting another.
		/// </summary>
		[Test]
		public void NewAccountSignaturesAreIndependentAndStayDeleted ()
		{
			var settings = new Preferences (path);
			var work = Guid.NewGuid ();
			var home = Guid.NewGuid ();
			using var image = new MemoryStream ([137, 80, 78, 71, 13, 10, 26, 10]);

			settings.InitializeSignatures (work, image);
			image.Position = 0;
			settings.InitializeSignatures (home, image);

			var signature = settings.GetSignatures (work).Single ();
			var picture = signature.Pictures.Single ();

			Assert.That (signature.DefaultForNewMessages, Is.True);
			Assert.That (signature.DefaultForResponses, Is.False);
			Assert.That (signature.Html, Does.Contain ($"cid:{picture.ContentId}").And.Contain ("The Dood"));
			Assert.That (signature.Html, Does.Contain ("Sent by <a href=\"https://doodlemail.app\">Doodle Mail</a>"));
			Assert.That (picture.Bytes, Is.EqualTo (image.ToArray ()));

			settings.SetSignatures (work, [signature with { Name = "Office", DefaultForNewMessages = false, DefaultForResponses = true }]);
			settings.SetSignatures (home, []);
			settings.InitializeSignatures (home, image);

			var reopened = new Preferences (path);

			Assert.That (reopened.GetSignatures (home), Is.Empty);
			Assert.That (reopened.GetSignatures (work).Single (s => s.DefaultForResponses).Name, Is.EqualTo ("Office"));
			Assert.That (reopened.GetSignatures (work).Any (s => s.DefaultForNewMessages), Is.False);
		}

		/// <summary>
		/// Existing accounts keep their shared defaults until edited, including an explicit choice to remove them all.
		/// </summary>
		[Test]
		public void AccountSignatureChangesDoNotOverwriteLegacyDefaults ()
		{
			var settings = new Preferences (path);
			var first = Guid.NewGuid ();
			var second = Guid.NewGuid ();

			settings.Signatures = [new MailSignature ("Personal", "Regards") { DefaultForNewMessages = true }];
			Assert.That (settings.GetSignatures (first).Single ().Name, Is.EqualTo ("Personal"));
			settings.SetSignatures (first, []);
			Assert.That (settings.GetSignatures (first), Is.Empty);
			Assert.That (settings.GetSignatures (second).Single ().DefaultForNewMessages, Is.True);
		}

		[Test]
		public void SavedSignatureRequiresHtml ()
		{
			var preferences = new Preferences (path);
			preferences.Set ("signatures", new JsonArray (new JsonObject { ["name"] = "Work", ["rtf"] = Convert.ToBase64String ("<b>Regards</b>"u8) }));

			Assert.That (() => preferences.Signatures, Throws.TypeOf<IOException> ());
		}

		[Test]
		public void ActionConfirmationsAreEnabledUnlessExplicitlyTurnedOff ()
		{
			var preferences = new Preferences (path);

			Assert.That (preferences.ShowActionConfirmations, Is.True);
			preferences.ShowActionConfirmations = false;
			Assert.That (new Preferences (path).ShowActionConfirmations, Is.False);
		}

		[Test]
		public void IncomingReadReceiptsRequireConsentUnlessConfiguredOtherwise ()
		{
			var preferences = new Preferences (path);
			Assert.That (preferences.ReadReceipts, Is.EqualTo (ReadReceiptPolicy.Ask));
			foreach (var policy in Enum.GetValues<ReadReceiptPolicy> ()) {
				preferences.ReadReceipts = policy;
				Assert.That (new Preferences (path).ReadReceipts, Is.EqualTo (policy));
			}
		}

		[Test]
		public void UnreadFilterOverrideIsIndependentOfTheAutomaticReadMode ()
		{
			var preferences = new Preferences (path);

			preferences.AutomaticRead = AutoReadMode.Immediately;
			Assert.That (preferences.KeepUnreadInFilter, Is.True);
			preferences.KeepUnreadInFilter = false;

			var reopened = new Preferences (path);
			Assert.That (reopened.KeepUnreadInFilter, Is.False);
			Assert.That (reopened.AutomaticRead, Is.EqualTo (AutoReadMode.Immediately));
		}

		[Test]
		public void AutomaticReadModePreservesTheDelayWhenSwitchedOffOrSetToImmediate ()
		{
			var preferences = new Preferences (path);
			Assert.That (preferences.AutomaticRead, Is.EqualTo (AutoReadMode.AfterDelay));
			Assert.That (preferences.AutoReadSeconds, Is.EqualTo (5));
			preferences.AutoReadSeconds = 17;
			Assert.That (new Preferences (path).AutoReadSeconds, Is.EqualTo (17));
			foreach (var mode in new[] { AutoReadMode.Never, AutoReadMode.Immediately, AutoReadMode.OnSelectionChange, AutoReadMode.AfterDelay }) {
				preferences.AutomaticRead = mode;
				var reopened = new Preferences (path);
				Assert.That (reopened.AutomaticRead, Is.EqualTo (mode));
				Assert.That (reopened.AutoReadSeconds, Is.EqualTo (17));
			}
		}

		[Test]
		public void LegacyZeroDelayKeepsAutomaticMarkingOff ()
		{
			var preferences = new Preferences (path);
			preferences.Set ("autoReadSeconds", 0);
			Assert.That (preferences.AutomaticRead, Is.EqualTo (AutoReadMode.Never));
			Assert.That (preferences.AutoReadSeconds, Is.EqualTo (5));
		}

		[Test]
		public void ListDensityDefaultsToMediumAndPersistsIndependentlyOfMailFonts ()
		{
			var preferences = new Preferences (path);
			Assert.That (preferences.Density, Is.EqualTo (ListDensity.Medium));
			preferences.Density = ListDensity.Large;

			var reopened = new Preferences (path);
			Assert.That (reopened.Density, Is.EqualTo (ListDensity.Large));
			Assert.That (reopened.Typography, Is.EqualTo (reopened.DefaultTypography));
			reopened.Set ("listDensity", "unknown");
			Assert.That (reopened.Density, Is.EqualTo (ListDensity.Medium));
		}

		[TestCase ("Calibri,Aptos", "Aptos")]
		[TestCase ("Calibri", "Calibri")]
		[TestCase ("Arial", "Segoe UI")]
		public void ComposerDefaultsPreferInstalledOfficeFonts (string installed, string expected)
		{
			var preferences = new Preferences (path) { DefaultTypography = MailTypography.CreateDefault (installed.Split (',')) };

			Assert.That (preferences.Typography.Composing, Is.EqualTo (new MailFont (expected, 11)));
		}

		[Test]
		public void ReadingAndCompositionTypographyPersistIndependently ()
		{
			var preferences = new Preferences (path);
			Assert.That (preferences.Typography.ReaderCss (false), Does.Contain ("'Consolas'").And.Contain ("12pt"));
			Assert.That (preferences.Typography.ReaderCss (true), Is.Empty);
			preferences.Typography = new MailTypography (new MailFont ("Consolas", 10.5), new MailFont ("Cambria", 18), false, true);
			var saved = new Preferences (path).Typography;
			Assert.That (saved.Composing, Is.EqualTo (new MailFont ("Cambria", 18)));
			Assert.That (saved.ReaderCss (true), Is.EqualTo ("font-size:10.5pt!important;"));
			Assert.That (saved.ReaderCss (false), Does.Contain ("'Consolas'").And.Contain ("10.5pt"));
			Assert.That ((saved with { OverrideHtmlFamily = true, OverrideHtmlSize = false }).ReaderCss (true),
				Does.Contain ("'Consolas'").And.Not.Contain ("font-size"));
		}

		[Test]
		public void FontNamesCannotTerminateTheReaderStylesheet ()
		{
			var settings = MailTypography.CreateDefault ([]) with { Reading = new MailFont ("A'\\</style>", 12) };
			Assert.That (settings.ReaderCss (false), Does.Contain (@"A\'\\\3c /style>").And.Not.Contain ("</style>"));
		}

		[Test]
		public void ResetPreservesOtherPreferences ()
		{
			var store = new Preferences (path);
			Assert.That (store.Get<string[]> ("trustedImageHosts"), Is.Null);
			store.Set ("trustedImageHosts", new[] { "images.example" });
			store.ListGrouping = MessageGrouping.Thread;
			store.Set ("messageColumnWidths", new MessageColumnWidths (0.3, 0.2));
			store.Set<object?> ("messageColumnWidths", null);

			var reopened = new Preferences (path);
			Assert.That (reopened.ListGrouping, Is.EqualTo (MessageGrouping.Thread));
			Assert.That (reopened.Get<string[]> ("trustedImageHosts"), Is.EqualTo (new[] { "images.example" }));
			Assert.That (reopened.Get<object> ("messageColumnWidths"), Is.Null);
			Assert.That (reopened.Get<object> ("messageSort"), Is.Null);
		}

		[TestCase ("{")]
		[TestCase ("[]")]
		[TestCase ("{\"trustedImageHosts\":[],\"trustedImageHosts\":[\"images.example\"]}")]
		public void DamagedDocumentGrantsNoTrustAndIsNotOverwritten (string json)
		{
			File.WriteAllText (path, json);
			var store = new Preferences (path);
			Assert.That (store.Get<string[]> ("trustedImageHosts"), Is.Null);
			Assert.Throws<IOException> (() => store.ListGrouping = MessageGrouping.Thread);
			Assert.That (File.ReadAllText (path), Is.EqualTo (json));
		}

		[Test]
		public void FolderSortOverridesAreIsolatedAcrossFoldersAndAccounts ()
		{
			var store = new Preferences (path);
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", "example.org", 993);
			var inbox = FolderSortPreference.Account (account, "INBOX");
			var archive = FolderSortPreference.Account (account, "Archive");
			var secondInbox = FolderSortPreference.Account (account with { Id = Guid.NewGuid () }, "INBOX");
			var local = FolderSortPreference.Local (LocalMailbox.Inbox);

			store.Set ("messageSort", new FolderSortPreference.SavedSort ("Size", true));
			Assert.That (inbox.Read (store), Is.Null);
			Assert.That (inbox.DefaultField, Is.EqualTo (MailSortField.Index));
			Assert.That (local.DefaultField, Is.EqualTo (MailSortField.Date));
			inbox.Save (store, MailSortField.Subject, false);
			archive.Save (store, MailSortField.Size, true);
			local.Save (store, MailSortField.From, false);

			var reopened = new Preferences (path);
			Assert.That (inbox.Read (reopened), Is.EqualTo ((MailSortField.Subject, false)));
			Assert.That (secondInbox.Read (reopened), Is.Null);
			Assert.That (FolderSortPreference.Local (LocalMailbox.Outbox).Read (reopened), Is.Null);
			inbox.Save (reopened, null, true);
			Assert.That (inbox.Read (store), Is.Null);
			Assert.That (archive.Read (store), Is.EqualTo ((MailSortField.Size, true)));
			Assert.That (local.Read (store), Is.EqualTo ((MailSortField.From, false)));
		}
	}
}
