// SPDX-License-Identifier: GPL-3.0-only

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
		public void AutomaticReadModePreservesTheDelayWhenSwitchedOffOrSetToImmediate ()
		{
			var preferences = new Preferences (path);
			Assert.That (preferences.AutomaticRead, Is.EqualTo (AutoReadMode.AfterDelay));
			Assert.That (preferences.AutoReadSeconds, Is.EqualTo (5));
			preferences.AutoReadSeconds = 17;
			Assert.That (new Preferences (path).AutoReadSeconds, Is.EqualTo (17));
			foreach (var mode in new[] { AutoReadMode.Never, AutoReadMode.Immediately, AutoReadMode.AfterDelay }) {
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
			Assert.That (reopened.Typography, Is.EqualTo (MailTypography.Default));
			reopened.Set ("listDensity", "unknown");
			Assert.That (reopened.Density, Is.EqualTo (ListDensity.Medium));
		}

		[Test]
		public void ReadingAndCompositionTypographyPersistIndependently ()
		{
			var preferences = new Preferences (path);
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
			var settings = MailTypography.Default with { Reading = new MailFont ("A'\\</style>", 12) };
			Assert.That (settings.ReaderCss (false), Does.Contain (@"A\'\\\3c /style>").And.Not.Contain ("</style>"));
		}

		[Test]
		public void ResetPreservesOtherPreferences ()
		{
			var store = new Preferences (path);
			Assert.That (store.Get<string[]> ("trustedImageHosts"), Is.Null);
			store.Set ("trustedImageHosts", new[] { "images.example" });
			store.Set ("threaded", true);
			store.Set ("messageColumnWidths", new { From = 0.3, Received = 0.2 });
			store.Set<object?> ("messageColumnWidths", null);

			var reopened = new Preferences (path);
			Assert.That (reopened.Get<bool> ("threaded"), Is.True);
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
			Assert.Throws<IOException> (() => store.Set ("threaded", true));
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

			store.Set ("messageSort", new { Field = "Size", Descending = true });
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
