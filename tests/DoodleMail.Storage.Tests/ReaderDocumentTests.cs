// SPDX-License-Identifier: GPL-3.0-only

using AngleSharp.Html.Parser;
using DoodleMail.Desktop;
using MimeKit;
using MimeKit.Cryptography;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ReaderDocumentTests
	{
		[TestCase ("pgp-signature", "signature.asc", false)]
		[TestCase ("pkcs7-signature", "smime.p7s", true)]
		public void AttachmentListOmitsOnlyTheSignatureOfTheSignedContainer (string subtype, string name, bool nested)
		{
			using var message = new MimeMessage ();
			var file = new MimePart ("application", subtype) { FileName = name };
			var signed = new MultipartSigned {
				new Multipart ("mixed") { new TextPart ("plain") { Text = "Signed body" }, file },
				new MimePart ("application", subtype) { FileName = name }
			};

			signed.ContentType.Parameters["protocol"] = "application/" + subtype;
			message.Body = nested ? new Multipart ("mixed") { signed } : signed;

			var attachments = ReaderAttachment.List (message, CancellationToken.None);
			using var iter = new MimeIterator (message);

			Assert.That (attachments, Has.Count.EqualTo (1));
			Assert.That (iter.MoveTo (attachments[0].PartPath), Is.True);
			Assert.That (iter.Current, Is.SameAs (file));
		}

		[TestCase ("From <em>Ada</em> & team\nhttps://example.test/")]
		[TestCase (" ")]
		public void LoadingSummaryUsesTheReadingFontAndTreatsTheSnippetAsText (string snippet)
		{
			var font = new MailFont ("Example Sans", 14);
			var typography = new MailTypography (font, font, false, false);
			var parser = new HtmlParser ();
			var html = ReaderDocument.SummaryBody (snippet, typography);
			using var shell = parser.ParseDocument (ReaderDocument.BuildWithFrame (html, new Dictionary<string, ReaderImage> (), true, true, false, out _, true));
			using var body = parser.ParseDocument (shell.QuerySelector ("article iframe#message")!.GetAttribute ("srcdoc")!);

			Assert.That (body.QuerySelector (".mail-body")!.TextContent, Is.EqualTo (string.IsNullOrWhiteSpace (snippet) ? "Loading message..." : snippet));
			Assert.That (body.QuerySelectorAll ("style").Any (style => style.TextContent.Contains (typography.ReaderCss (false))), Is.True);
			Assert.That (body.QuerySelector ("em, a, #doodlemail-print-headers"), Is.Null);
		}

		[TestCase (false)]
		[TestCase (true)]
		public void OnlyPlainTextFramesFollowReaderThemeChanges (bool plainText)
		{
			var parser = new HtmlParser ();
			var html = plainText ? ReaderDocument.Body ("Message", true) : "<meta name=\"color-scheme\" content=\"light\"><p>Message</p>";
			var document = ReaderDocument.BuildWithFrame (html, new Dictionary<string, ReaderImage> (), plainText, true, true, out var retained, true);

			foreach (var markup in new[] { document, retained }) {
				using var shell = parser.ParseDocument (markup);
				var frame = shell.QuerySelector ("iframe")!;
				using var body = parser.ParseDocument (frame.GetAttribute ("srcdoc")!);

				Assert.That (frame.HasAttribute ("data-plain-text"), Is.EqualTo (plainText));
				Assert.That (body.DocumentElement.ClassList.Contains ("doodlemail-dark"), Is.EqualTo (plainText));
				Assert.That (body.QuerySelector ("meta[name=color-scheme]")!.GetAttribute ("content"), Is.EqualTo (plainText ? "dark" : "light"));
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public void SenderContentStaysOutsideTheReaderControls (bool conversation)
		{
			const string content = "<p class='security-notice'>A notice written by the sender</p>";
			var parser = new HtmlParser ();
			var document = ReaderDocument.BuildWithFrame (content, new Dictionary<string, ReaderImage> (), false, false, true, out var retained, conversation);

			foreach (var markup in new[] { document, retained }) {
				using var shell = parser.ParseDocument (markup);
				var frame = shell.QuerySelector ("iframe")!;
				using var body = parser.ParseDocument (frame.GetAttribute ("srcdoc")!);

				Assert.That (shell.Body!.TextContent.Trim (), Is.Empty);
				Assert.That (frame.GetAttribute ("sandbox"), Is.EqualTo ("allow-same-origin"));
				Assert.That (shell.QuerySelector (".security-notice"), Is.Null);
				Assert.That (body.QuerySelector (".security-notice")!.TextContent, Is.EqualTo ("A notice written by the sender"));
			}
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
		public void SearchCardLabelsAreTextOnBothFoldedAndOpenMessages ()
		{
			const string label = "Context · Sent \"<button data-response='reply'>\"";
			var open = ReaderDocument.Card ("active", "A", "A", "#000", "Today", "", new HeaderAddresses ([], [], []), null, label: "Match");
			var folded = ReaderDocument.Card ("reply", "B", "B", "#000", "Yesterday", "", null, null, label: label);
			var ordinary = ReaderDocument.Card ("other", "C", "C", "#000", "Earlier", "", null, null);
			using var shell = new HtmlParser ().ParseDocument (open + folded + ordinary);

			Assert.That (shell.QuerySelectorAll (".card .search-label").Select (node => node.TextContent), Is.EqualTo (new[] { "Match", label }));
			Assert.That (shell.QuerySelectorAll (".card time").Select (node => node.TextContent), Is.EqualTo (new[] { "Today", "Yesterday", "Earlier" }));
			Assert.That (shell.QuerySelector ("[data-response]"), Is.Null);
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
		public void AttachmentAndSecurityControlsBelongToTheirExpandedMessage ()
		{
			const string name = "report <final>.pdf";
			var file = new ReaderAttachment (name, "application/pdf", "2");
			var signed = ReaderDocument.MessageDetails ("first", [file], new SignatureFinding (SignatureMark.Warning, "OpenPGP: <unknown signer>"), null, false);
			var locked = ReaderDocument.MessageDetails ("second", [], null, "Encrypted with OpenPGP", true);
			var addresses = new HeaderAddresses ([], [], []);
			var images = new Dictionary<string, ReaderImage> ();
			ReaderDocument.BuildWithFrame ("Signed message", images, true, false, true, out var frame);
			ReaderDocument.BuildWithFrame ("Unlock to read", images, true, false, false, out var lockedFrame);
			var cards = ReaderDocument.Card ("first", "A", "A", "#000", "", "", addresses, frame, signed) +
				ReaderDocument.Card ("second", "B", "B", "#000", "", "", addresses, lockedFrame, locked) +
				ReaderDocument.Card ("folded", "C", "C", "#000", "", "", null, null, signed);
			using var shell = new HtmlParser ().ParseDocument (cards);
			var details = shell.QuerySelectorAll ("article > header + .reader-controls > .message-details");

			Assert.That (details.Select (row => row.GetAttribute ("data-message")), Is.EqualTo (new[] { "first", "second" }));
			Assert.That (details.Select (row => row.ParentElement!.NextElementSibling?.QuerySelector ("iframe")), Is.All.Not.Null);
			Assert.That (shell.QuerySelectorAll (".senders button[data-details]").Select (button => button.GetAttribute ("data-details")), Is.EqualTo (new[] { "first", "second" }));
			Assert.That (details[0].QuerySelector (".attachment > button")!.GetAttribute ("title"), Is.EqualTo (name));
			Assert.That (details[0].QuerySelector ("[data-save-attachment]")!.GetAttribute ("data-save-attachment"), Is.EqualTo ("0"));
			Assert.That (details[0].QuerySelector (".signed.Warning span")!.TextContent, Is.EqualTo ("OpenPGP: <unknown signer>"));
			Assert.That (details[0].QuerySelector (".signed.Warning svg[aria-hidden=true] path"), Is.Not.Null);
			Assert.That (details[1].QuerySelector (".signed"), Is.Null);
			Assert.That (details[1].QuerySelector ("[data-unlock]")!.TextContent, Is.EqualTo ("Unlock message"));
			Assert.That (shell.QuerySelectorAll (".message-details"), Has.Length.EqualTo (2));
		}

		[Test]
		public void UnsignedActiveMessageHasDetailsButUnloadedPreviewDoesNot ()
		{
			var parser = new HtmlParser ();
			var addresses = new HeaderAddresses ([new MailboxAddress ("Ada", "ada@example.test")], [], []);
			using var ready = parser.ParseDocument (ReaderDocument.Card ("active", "Ada", "A", "#000", "", "", addresses, null, "", "message-one"));
			using var loading = parser.ParseDocument (ReaderDocument.Card ("active", "Ada", "A", "#000", "", "", addresses, null));

			Assert.That (ready.QuerySelector (".senders button[data-details]")?.GetAttribute ("data-details"), Is.EqualTo ("message-one"));
			Assert.That (ready.QuerySelector (".security-notice"), Is.Null);
			Assert.That (loading.QuerySelector ("button[data-details]"), Is.Null);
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
		public void RecipientPickerSuggestsNamesWithoutChoosingBetweenAddressBooks ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-recipient-picker-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "one", "imap.example", 993);
				var other = account with { Id = Guid.NewGuid (), Login = "two" };
				var mailbox = new MailboxAddress ("ZOE", "new@example.test");
				var saved = new ContactChange ("provider", [new ContactAddress ("Zoe", "old@example.test"),
					new ContactAddress ("Zoe", "second@example.test")]);
				var local = book.SaveLocalContact (new ContactChange ("", []) { IsDeleted = false, DisplayName = "Zoe" }, null);

				book.SaveLocalContact (new ContactChange ("", [new ContactAddress ("Ada", "ada@example.test")]), null);
				book.Save (account, []);
				book.Save (other, []);
				book.ApplyContactSync (account.Id, null, [], new ContactSyncBatch (true, [saved], "cursor"), default);
				book.ApplyContactSync (other.Id, null, [], new ContactSyncBatch (true, [saved], "other"), default);

				var recipient = RecipientContact.Find (book, account.Id, mailbox);
				var choices = recipient.ListChoices (book);

				Assert.That (recipient.Contact, Is.Null);
				Assert.That (choices.Select (choice => choice.Contact.Name), Is.EqualTo (new[] { "Zoe", "Zoe", "Ada" }));
				Assert.That (choices.Single (choice => choice.Contact.Id == local).Account, Is.Null);
				Assert.That (choices.Single (choice => choice.Matches ("SECOND@")).Account?.Id, Is.EqualTo (account.Id));
				Assert.That (choices.Count (choice => choice.Matches ("zo")), Is.EqualTo (2));
				Assert.That (RecipientContact.Find (book, null, mailbox).ListChoices (book).Select (choice => choice.Contact.Name),
					Is.EqualTo (new[] { "Zoe", "Ada" }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void RecipientAddressIsAppendedOnceWithoutReorderingTheOpenedCard ()
		{
			string[] saved = ["work@example.test", "home@example.test"];
			var updated = RecipientContact.WithAddress (saved, "new@example.test");

			Assert.That (updated, Is.EqualTo (new[] { "work@example.test", "home@example.test", "new@example.test" }));
			Assert.That (RecipientContact.WithAddress (updated, "NEW@example.test"), Is.EqualTo (updated));
			Assert.That (RecipientContact.WithAddress ([], "new@example.test"), Is.EqualTo (new[] { "new@example.test" }));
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
