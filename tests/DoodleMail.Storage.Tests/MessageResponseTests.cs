// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class MessageResponseTests
	{
		static MimeMessage Original ()
		{
			var message = new MimeMessage {
				Subject = "Status", MessageId = "status@example.net",
				Body = new TextPart ("plain") { Text = "Full message" }
			};
			message.From.Add (MailboxAddress.Parse ("writer@example.net"));
			message.ReplyTo.Add (MailboxAddress.Parse ("team@example.net"));
			message.To.AddRange (InternetAddressList.Parse ("me@example.net, TEAM@example.net, colleague@example.net"));
			message.Cc.AddRange (InternetAddressList.Parse ("copy@example.net, COLLEAGUE@example.net, alias@example.net"));
			message.Bcc.Add (MailboxAddress.Parse ("secret@example.net"));
			return message;
		}

		[TestCase (false)]
		[TestCase (true)]
		public void ReplyUsesReplyToAndQuotesOnlySelectedLines (bool all)
		{
			using var original = Original ();
			original.References.Add ("ancestor@example.net");
			original.Subject = "RE: Status";
			using var reply = MessageResponse.Create (original, all ? ResponseKind.ReplyAll : ResponseKind.Reply,
				"Selected\rSecond", ["ME@example.net", "alias@example.net"]);

			Assert.That (reply.To.Mailboxes.Select (m => m.Address), Is.EqualTo (all
				? new[] { "team@example.net", "colleague@example.net" } : new[] { "team@example.net" }));
			Assert.That (reply.Cc.Mailboxes.Select (m => m.Address), Is.EqualTo (all ? new[] { "copy@example.net" } : Array.Empty<string> ()));
			Assert.That (reply.Bcc, Is.Empty);
			Assert.That (reply.Subject, Is.EqualTo ("RE: Status"));
			Assert.That (reply.InReplyTo, Is.EqualTo (original.MessageId));
			Assert.That (reply.References, Is.EqualTo (new[] { "ancestor@example.net", "status@example.net" }));
			Assert.That (reply.TextBody!.ReplaceLineEndings ("\n"), Does.EndWith ("> Selected\n> Second").And.Not.Contain ("Full message"));
		}

		[Test]
		public void ReplyToSentCopyAddressesOtherRecipientsAndUsesParentThreadFallback ()
		{
			using var original = Original ();
			original.ReplyTo.Clear ();
			original.InReplyTo = "ancestor@example.net";
			using var reply = MessageResponse.Create (original, ResponseKind.Reply, null, ["writer@example.net", "me@example.net"]);
			Assert.That (reply.To.Mailboxes.Select (m => m.Address), Is.EqualTo (new[] { "TEAM@example.net", "colleague@example.net" }));
			Assert.That (reply.References, Is.EqualTo (new[] { "ancestor@example.net", "status@example.net" }));
			Assert.That (reply.Subject, Is.EqualTo ("Re: Status"));
			Assert.That (reply.TextBody, Does.EndWith ("> Full message"));
		}

		[Test]
		public void InlineForwardUsesOriginalHeadersAndConvertsHtmlWithoutActiveContent ()
		{
			using var original = Original ();
			original.Body = new TextPart ("html") { Text = "<p>Fish &amp; chips</p><script>hidden()</script>" };
			using var forward = MessageResponse.Create (original, ResponseKind.Forward, "unrelated selection", []);
			Assert.That (forward.Subject, Is.EqualTo ("Fwd: Status"));
			Assert.That (forward.To.Concat (forward.Cc).Concat (forward.Bcc), Is.Empty);
			Assert.That (forward.References, Is.Empty);
			Assert.That (forward.InReplyTo, Is.Null);
			Assert.That (forward.HtmlBody, Is.Null);
			Assert.That (forward.TextBody, Does.Contain ("From: writer@example.net").And.Contain ("Subject: Status").And.Contain ("Fish & chips")
				.And.Not.Contain ("secret@example.net").And.Not.Contain ("unrelated selection").And.Not.Contain ("hidden()"));
		}

		[Test]
		public void ForwardAttachmentRoundTripsOriginalBesideEditableText ()
		{
			using var original = Original ();
			((TextPart) original.Body!).Text = "Full message\r\n";
			original.Subject = "FW: Status";
			using var forward = MessageResponse.Create (original, ResponseKind.ForwardAttachment, "ignore", []);
			using var stream = new MemoryStream ();
			forward.WriteTo (stream);
			stream.Position = 0;
			using var parsed = MimeMessage.Load (stream);

			Assert.That (parsed.Subject, Is.EqualTo ("FW: Status"));
			Assert.That (parsed.TextBody, Is.Empty);
			var attachment = (MessagePart) parsed.Attachments.Single ();
			Assert.That (attachment.ContentType.MimeType, Is.EqualTo ("message/rfc822"));
			Assert.That (attachment.Message!.MessageId, Is.EqualTo (original.MessageId));
			Assert.That (attachment.Message.TextBody, Is.EqualTo (original.TextBody));
		}
	}
}
