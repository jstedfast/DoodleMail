// SPDX-License-Identifier: GPL-3.0-only

using AngleSharp.Html.Parser;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ReaderDocumentTests
	{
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
