// SPDX-License-Identifier: GPL-3.0-only

using AngleSharp.Html.Parser;
using DoodleMail.Desktop;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ReaderDocumentTests
	{
		[TestCase ("From <em>Ada</em> & team\nhttps://example.test/")]
		[TestCase (" ")]
		public void LoadingSummaryUsesTheReadingFontAndTreatsTheSnippetAsText (string snippet)
		{
			var font = new MailFont ("Example Sans", 14);
			var typography = new MailTypography (font, font, false, false);
			var parser = new HtmlParser ();
			var html = ReaderDocument.SummaryBody (snippet, typography);
			using var shell = parser.ParseDocument (ReaderDocument.BuildWithFrame (html, new Dictionary<string, ReaderImage> (), true, true, false, out _, true));
			using var body = parser.ParseDocument (shell.QuerySelector ("article > iframe#message")!.GetAttribute ("srcdoc")!);

			Assert.That (body.QuerySelector (".mail-body")!.TextContent, Is.EqualTo (string.IsNullOrWhiteSpace (snippet) ? "Loading message..." : snippet));
			Assert.That (body.QuerySelectorAll ("style").Any (style => style.TextContent.Contains (typography.ReaderCss (false))), Is.True);
			Assert.That (body.QuerySelector ("em, a, #doodlemail-print-headers"), Is.Null);
		}

		[Test]
		public void OnlyPreparedPictureKeysCanReceiveDownloadedBytes ()
		{
			string key = Guid.NewGuid ().ToString ("N");
			var html = $"<img src='{key}'><img src='https://example.test/unapproved' data-picture-key='{key}'>";
			var parser = new HtmlParser ();
			using var shell = parser.ParseDocument (ReaderDocument.Build (html, new Dictionary<string, ReaderImage> (), false, false, true));
			using var message = parser.ParseDocument (shell.QuerySelector ("iframe")!.GetAttribute ("srcdoc")!);

			Assert.That (message.QuerySelectorAll ("img").Select (img => img.GetAttribute ("data-picture-key")), Is.EqualTo (new string?[] { key, null }));
			Assert.That (message.QuerySelector ("img[src]"), Is.Null);
		}

		[Test]
		public void ExpandedCardsKeepSeparateSandboxedBodiesAndTreatSummaryFieldsAsText ()
		{
			var parser = new HtmlParser ();
			var images = new Dictionary<string, ReaderImage> ();
			const string sender = "Jane <jane@example.test>";
			const string preview = "<button data-response='forward'>Not a command</button>";
			string conversation = "";

			foreach (var id in new[] { "first", "second", "third" }) {
				ReaderDocument.BuildWithFrame ($"<p>{id}</p>", images, false, false, true, out var frame);
				bool open = id != "second";
				conversation += ReaderDocument.Card (id, sender, "J", "#008080", "", preview, open ? new HeaderAddresses ([], [], []) : null, open ? frame : null);
			}

			using var shell = parser.ParseDocument (conversation);
			var frames = shell.QuerySelectorAll ("iframe");

			Assert.That (frames, Has.Length.EqualTo (2));
			Assert.That (frames.Select (f => f.GetAttribute ("sandbox")), Is.All.EqualTo ("allow-same-origin"));
			Assert.That (frames.Select (f => parser.ParseDocument (f.GetAttribute ("srcdoc")!).Body!.TextContent), Is.EqualTo (new[] { "first", "third" }));
			Assert.That (shell.QuerySelectorAll (".card strong").Select (s => s.TextContent), Is.All.EqualTo (sender));
			Assert.That (shell.QuerySelector ("button[data-card=second] .snippet")!.TextContent, Is.EqualTo (preview));
			Assert.That (shell.QuerySelectorAll (".actions").Select (b => b.GetAttribute ("data-owner")), Is.EqualTo (new[] { "first", "third" }));
			Assert.That (shell.QuerySelector ("[data-response]"), Is.Null);
		}

		[Test]
		public void UnsavedRecipientUsesOnlyAnEnabledMessageAccountForCreation ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-recipient-editor-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Microsoft365, "one", "imap.example", 993);
				var mailbox = new MailboxAddress ("Ada", "ada@example.test");

				book.Save (account, []);
				Assert.That (RecipientContact.Find (book, account.Id, mailbox).Account, Is.Null);
				book.ApplyContactSync (account.Id, null, [], new ContactSyncBatch (true, [], "cursor"), default);

				var recipient = RecipientContact.Find (book, account.Id, mailbox);
				Assert.That (recipient.Account?.Id, Is.EqualTo (account.Id));
				Assert.That (recipient.Contact, Is.Null);
				Assert.That (recipient.Mailbox, Is.SameAs (mailbox));
				Assert.That (RecipientContact.Find (book, null, mailbox).Account, Is.Null);

				book.SaveLocalContact (new ContactChange ("", [new ContactAddress ("Local Ada", mailbox.Address)]), null);
				recipient = RecipientContact.Find (book, account.Id, mailbox);
				Assert.That (recipient.Account, Is.Null);
				Assert.That (recipient.Contact?.Name, Is.EqualTo ("Local Ada"));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void ExpandedHeaderRoutesFromToAndCcByMailboxNotDisplayName ()
		{
			var ada = new MailboxAddress ("Lovelace, Ada <Research>", "ada@example.test");
			var author = new MailboxAddress (ada.Name, "author@example.test");
			var coauthor = new MailboxAddress ("", "coauthor@example.test");
			var copy = new MailboxAddress ("", "copy@example.test");
			var addresses = new HeaderAddresses ([author, coauthor], [new GroupAddress ("Team & Co", [ada]), new GroupAddress ("Undisclosed")], [copy]);
			var parser = new HtmlParser ();
			using var shell = parser.ParseDocument (ReaderDocument.Card ("one", "Sender", "S", "#123456", "", "preview", addresses, "<iframe></iframe>"));
			var buttons = shell.QuerySelectorAll ("button[data-recipient]");

			Assert.That (shell.QuerySelectorAll (".recipients > div").Select (row => row.TextContent),
				Is.EqualTo (new[] { $"To: Team & Co: {ada.Name};, Undisclosed:;", "Cc: " + copy.Address }));
			Assert.That (shell.QuerySelector ("button.card button, .header-addresses research"), Is.Null);
			Assert.That (shell.QuerySelector (".senders")!.TextContent, Is.EqualTo ($"{author.Name}, {coauthor.Address}"));
			Assert.That (buttons.Select (b => b.TextContent), Is.EqualTo (new[] { author.Name, coauthor.Address, ada.Name, copy.Address }));
			Assert.That (buttons.Select (b => b.GetAttribute ("aria-description")), Is.EqualTo (new[] { author.Address, coauthor.Address, ada.Address, copy.Address }));
			foreach (var button in buttons) {
				var index = int.Parse (button.GetAttribute ("data-recipient")!);
				var address = addresses.MailboxAt (index)!.Address;

				Assert.That (button.GetAttribute ("aria-description"), Is.EqualTo (address));
				if (!OperatingSystem.IsLinux ())
					Assert.That (button.GetAttribute ("title"), Is.EqualTo (address));
			}
			Assert.That (addresses.MailboxAt (4), Is.Null);
		}

		[Test]
		public void OnlyApprovedLinksCanBeActivatedAndOnlyInTheReader ()
		{
			var parser = new HtmlParser ();
			var html = """
				<a href="https://example.test/a?b=1&amp;c=2">Web</a><a href="mailto:?subject=Hi">Mail</a>
				<a href="file:///C:/test">File</a><a href="//example.test">Relative</a>
				<a data-reader-link="https://example.test/">Forged</a><a href="javascript:void(0)">Script</a>
				""";

			foreach (var interactive in new[] { false, true }) {
				using var shell = parser.ParseDocument (ReaderDocument.Build (html, new Dictionary<string, ReaderImage> (), false, false, interactive));
				using var frame = parser.ParseDocument (shell.QuerySelector ("iframe")!.GetAttribute ("srcdoc")!);

				Assert.That (frame.QuerySelector ("[href]"), Is.Null);
				Assert.That (frame.QuerySelectorAll ("[data-reader-link]").Select (a => a.GetAttribute ("data-reader-link")),
					Is.EqualTo (interactive ? new[] { "https://example.test/a?b=1&c=2", "mailto:?subject=Hi" } : Array.Empty<string> ()));
			}
		}

		[Test]
		public void MailtoPreparesOnlyEditableFieldsAndDecodesExactlyOnce ()
		{
			using var message = ReaderLink.CreateMessage ("mailto:one+tag@example.test,two@example.test?to=three@example.test&cc=copy@example.test" +
				"&bcc=blind@example.test&subject=C%2B%2B%20%26%20caf%C3%A9&body=One%0D%0ATwo%2520%26three&from=other@example.test&attach=file:///private");

			Assert.That (message.To.Mailboxes.Select (m => m.Address), Is.EqualTo (new[] { "one+tag@example.test", "two@example.test", "three@example.test" }));
			Assert.That (message.Cc.Mailboxes.Single ().Address, Is.EqualTo ("copy@example.test"));
			Assert.That (message.Bcc.Mailboxes.Single ().Address, Is.EqualTo ("blind@example.test"));
			Assert.That (message.Subject, Is.EqualTo ("C++ & caf\u00e9"));
			// MimeKit stores text with the platform line ending, so compare without it.
			Assert.That (message.TextBody?.ReplaceLineEndings ("\n"), Is.EqualTo ("One\nTwo%20&three"));
			Assert.That (message.From, Is.Empty);
			Assert.That (message.Attachments, Is.Empty);
		}

		[TestCase ("mailto:?subject=Hi%0D%0ABcc:other@example.test")]
		[TestCase ("mailto:?cc=user@example.test%0Aother@example.test")]
		public void MailtoRejectsMultilineHeaderFields (string link)
		{
			Assert.Throws<FormatException> (() => ReaderLink.CreateMessage (link));
		}

		[Test]
		public void DraftPreviewEmbedsOnlyKnownContentIds ()
		{
			var parser = new HtmlParser ();
			var images = new Dictionary<string, ReaderImage> { ["cid:photo@example.test"] = new ReaderImage ("image/png", [1, 2, 3]) };
			const string body = "<b>Rich draft</b><img src='cid:photo@example.test'><img src='cid:missing'><img src='https://example.test/remote'>";

			using var shell = parser.ParseDocument (ReaderDocument.Build (body, images, false, false));
			using var draft = parser.ParseDocument (shell.QuerySelector ("iframe")!.GetAttribute ("srcdoc")!);

			Assert.That (draft.QuerySelector ("b")!.TextContent, Is.EqualTo ("Rich draft"));
			Assert.That (draft.QuerySelectorAll ("img").Select (img => img.GetAttribute ("src")),
				Is.EqualTo (new string?[] { "data:image/png;base64,AQID", null, null }));
		}

		[Test]
		public void OnlyApprovedImagesGetSourcesInsideTheSandbox ()
		{
			var parser = new HtmlParser ();
			var key = Guid.NewGuid ().ToString ("N");
			var missing = Guid.NewGuid ().ToString ("N");
			var images = new Dictionary<string, ReaderImage> { [key] = new ReaderImage ("image/png", [1, 2, 3]) };
			var html = $"""
				<img src="{key}" alt="{key}"><img src="{missing}"><img src="https://example.invalid/a" srcset="https://example.invalid/b">
				<a href="https://example.invalid/" target="_self" download ping="https://example.invalid/p">Link</a><p>&lt;/iframe&gt;</p>
				""";

			using var shell = parser.ParseDocument (ReaderDocument.Build (html, images, false, false));
			var frame = shell.QuerySelector ("iframe")!;
			using var message = parser.ParseDocument (frame.GetAttribute ("srcdoc")!);
			var pictures = message.QuerySelectorAll ("img");

			Assert.That (shell.Body!.ChildElementCount, Is.EqualTo (1));
			Assert.That (frame.GetAttribute ("sandbox"), Is.EqualTo ("allow-same-origin"));
			Assert.That (pictures.Select (img => img.GetAttribute ("src")), Is.EqualTo (new string?[] { "data:image/png;base64,AQID", null, null }));
			Assert.That (pictures[0].GetAttribute ("alt"), Is.EqualTo (key));
			Assert.That (message.QuerySelector ("[href],[srcset],[download],[ping]"), Is.Null);
			Assert.That (message.QuerySelector ("p")!.TextContent, Is.EqualTo ("</iframe>"));
			var policy = message.Head!.QuerySelector ("meta[http-equiv=Content-Security-Policy]")!.GetAttribute ("content")!.Split (';', StringSplitOptions.TrimEntries);
			Assert.That (policy, Is.SupersetOf (new[] { "default-src 'none'", "script-src 'none'", "frame-src 'none'", "img-src data:" }));
		}
	}
}
