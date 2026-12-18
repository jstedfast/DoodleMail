// SPDX-License-Identifier: GPL-3.0-only

using AngleSharp.Html.Parser;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ReaderDocumentTests
	{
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
				conversation += ReaderDocument.Card (id, sender, "J", "#008080", "", preview, open ? "To: Team" : null, open ? frame : null);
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
