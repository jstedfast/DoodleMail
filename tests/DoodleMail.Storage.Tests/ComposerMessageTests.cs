// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using DoodleMail.Desktop;
using MimeKit;
using MimeKit.Text;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ComposerMessageTests
	{
		readonly MailAccount account = new MailAccount (Guid.NewGuid (), MailHost.Other, "alice@example.org", "example.org", 993) { DisplayName = "Alice" };
		readonly ComposerMessage blank = new ComposerMessage (null, "", "", "", "", "", TextFormat.Plain, [], null);

		static MimeMessage RoundTrip (ComposerMessage composer, bool draft)
		{
			using var bytes = new MemoryStream ();
			composer.WriteTo (bytes, draft, default);
			bytes.Position = 0;
			return MimeMessage.Load (bytes);
		}

		[Test]
		public void ScheduleUsesTheSelectedLocalMinute ()
		{
			TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById ("America/New_York");
			DateTime date = new DateTime (2026, 7, 15);
			DateTimeOffset now = new DateTimeOffset (2026, 7, 15, 13, 0, 56, TimeSpan.Zero);
			DateTimeOffset result = ComposerSchedule.Resolve (date, new TimeOnly (9, 30), zone, now);
			Assert.That (result.UtcDateTime, Is.EqualTo (new DateTime (2026, 7, 15, 13, 30, 0, DateTimeKind.Utc)));
			Assert.That (result.Offset, Is.EqualTo (TimeSpan.FromHours (-4)));
			Assert.Throws<FormatException> (() => ComposerSchedule.Resolve (date, new TimeOnly (9, 0), zone, now));
			Assert.Throws<FormatException> (() => ComposerSchedule.Resolve (date, new TimeOnly (9, 30), zone, result));
		}

		[TestCase (3, 8, 2, "does not exist")]
		[TestCase (11, 1, 1, "occurs twice")]
		[TestCase (2, 1, null, "Select a time")]
		public void ScheduleRejectsInvalidLocalInputs (int month, int day, int? hour, string reason)
		{
			TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById ("America/New_York");
			TimeOnly? time = hour.HasValue ? new TimeOnly (hour.Value, 30) : null;

			Assert.That (() => ComposerSchedule.Resolve (new DateTime (2026, month, day), time, zone, DateTimeOffset.UnixEpoch),
				Throws.TypeOf<FormatException> ().With.Message.Contains (reason));
		}

		[Test]
		public void DraftCanBeEmptyOrHaveAnUnfinishedRecipient ()
		{
			using var empty = RoundTrip (blank, true);
			Assert.That (empty.From, Is.Empty);
			Assert.That (empty.To, Is.Empty);
			Assert.That (empty.HtmlBody, Is.Null);
			using var partial = RoundTrip (blank with { To = "alice@" }, true);
			Assert.That (partial.Headers[HeaderId.To], Is.EqualTo ("alice@"));
			Assert.That (ComposerMessage.DraftAddresses (partial, HeaderId.To), Is.EqualTo ("alice@"));
		}

		[Test]
		public void ReopenedHtmlDraftKeepsAlternativesAndOmitsPrivateMarker ()
		{
			using var initial = new MimeMessage { Body = new BodyBuilder { HtmlBody = "<b>Rich</b>", TextBody = "Separate fallback" }.ToMessageBody () };
			var id = Guid.NewGuid ();
			initial.Headers.Add (AccountSignIn.FilingHeader, id.ToString ("N"));

			Assert.That (ComposerMessage.CanEditDraft (initial), Is.True);
			Assert.That (ComposerMessage.TakeFilingId (initial), Is.EqualTo (id));
			var composer = blank with { Account = account, Bcc = "alice@example.org", Initial = initial, DraftHtml = initial.HtmlBody };
			using var saved = RoundTrip (composer, false);
			Assert.That (saved.HtmlBody, Is.EqualTo (initial.HtmlBody));
			Assert.That (saved.TextBody, Is.EqualTo (initial.TextBody));
			Assert.That (saved.Headers.Contains (AccountSignIn.FilingHeader), Is.False);
			using var edited = RoundTrip (composer with { DraftHtml = "<i>Updated</i>" }, true);
			Assert.That (edited.HtmlBody, Does.Contain ("<i>Updated</i>"));
			Assert.That (edited.TextBody, Does.Contain ("Updated").And.Not.Contain ("Separate fallback"));
		}

		[Test]
		public void AmbiguousFilingMarkersAndUnrepresentableBodiesAreNotTrusted ()
		{
			using var initial = new MimeMessage { Body = new MultipartRelated { new TextPart ("html"), new MimePart ("image", "png") } };
			initial.Headers.Add (AccountSignIn.FilingHeader, Guid.NewGuid ().ToString ("N"));
			initial.Headers.Add (AccountSignIn.FilingHeader, Guid.NewGuid ().ToString ("N"));
			Assert.That (ComposerMessage.TakeFilingId (initial), Is.Null);
			Assert.That (initial.Headers.Contains (AccountSignIn.FilingHeader), Is.False);
			Assert.That (ComposerMessage.CanEditDraft (initial), Is.False);
		}

		[Test]
		public void AutosavedDraftSurvivesInvalidSendAndIsRetiredWhenQueued ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				using var store = new LocalStore (dir.FullName);
				var draft = blank with { Account = account with { Provider = MailHost.Pop3 }, CompositionId = "autosave@example.org", To = "alice@" };
				var first = draft.Save (store, true, dir.FullName, default);
				var second = (draft with { Text = "Revised" }).Save (store, true, dir.FullName, default,
					previous: new DraftRevision (first.EmailId, first.Uid));
				var revision = new DraftRevision (second.EmailId, second.Uid);
				var folder = store.GetFolder (LocalMailbox.Drafts);

				Assert.Throws<FormatException> (() => draft.Save (store, false, dir.FullName, default, previous: revision));
				Assert.That (folder.Query ("", MailSortField.Index, false, default), Is.EqualTo (new[] { second.Uid }));
				using var saved = folder.OpenMessage (second.Uid);
				using var message = MimeMessage.Load (saved);
				Assert.That (message.TextBody, Does.Contain ("Revised"));
				Assert.That (ComposerMessage.DraftAddresses (message, HeaderId.To), Is.EqualTo ("alice@"));

				var queued = (draft with { To = "alice@example.org", Text = "Final" }).Save (store, false, dir.FullName, default, previous: revision);
				Assert.That (folder.Query ("", MailSortField.Index, false, default), Is.Empty);
				using var outgoing = store.Outbox.OpenMessage (queued.Uid);
				using var final = MimeMessage.Load (outgoing);
				Assert.That (final.MessageId, Is.EqualTo (message.MessageId));
				Assert.That (final.TextBody, Does.Contain ("Final"));
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public void UploadedReplyDraftQueuesAgainstOriginalMembershipWhenSenderChanges ()
		{
			var dir = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N")));
			try {
				using var store = new LocalStore (dir.FullName);
				var reply = blank with { Account = account with { Drafts = "Drafts" }, To = "bob@example.org" };
				var target = new ReplyTarget (null, Guid.NewGuid (), "Projects", 4321, 21);
				reply.Save (store, true, dir.FullName, default, target: target);

				var staged = store.GetRemoteDrafts ().Single ();
				Assert.That (store.GetDraftAccount (staged.EmailId), Is.EqualTo (account.Id));
				store.CompleteRemoteFiling (staged.EmailId, true);
				var recovered = store.GetDraftReplyTarget (staged.EmailId, account.Id);
				var send = reply with { Account = account with { Id = Guid.NewGuid (), Provider = MailHost.Pop3 } };
				send.Save (store, false, dir.FullName, default, target: recovered);
				var claimed = store.ClaimDueSubmission (DateTimeOffset.UtcNow)!;
				Assert.That (claimed.AccountId, Is.EqualTo (send.Account!.Id));
				Assert.That (store.AcceptSubmission (claimed.EmailId), Is.EqualTo (target));
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public void QueueRequiresIdentityAndValidRecipients ()
		{
			Assert.Throws<FormatException> (() => RoundTrip (blank with { To = "bob@example.org" }, false));
			Assert.Throws<FormatException> (() => RoundTrip (blank with { Account = account }, false));
			Assert.Throws<FormatException> (() => RoundTrip (blank with { Account = account, To = "alice@", Cc = "bob@example.org" }, false));
			Assert.Throws<FormatException> (() => RoundTrip (blank with { Account = account, To = "nobody:;" }, false));
		}

		[TestCase (false)]
		[TestCase (true)]
		public void FilingQueuesOnlyForSelectedAccountAndSavesIncompleteDraftSeparately (bool schedule)
		{
			var dir = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N")));
			var spool = Path.Combine (dir.FullName, "composition");
			try {
				using var store = new LocalStore (dir.FullName);
				blank.Save (store, true, spool, default);
				Assert.Throws<FormatException> (() => blank.Save (store, false, spool, default));
				ComposerMessage send = blank with { Account = account with { Sent = "Sent Items" }, Bcc = "reader@example.org", Subject = "From composer" };
				DateTimeOffset? when = schedule ? DateTimeOffset.UtcNow.AddDays (1) : null;
				Assert.Throws<FormatException> (() => send.Save (store, false, spool, default, DateTimeOffset.UnixEpoch));
				send.Save (store, false, spool, default, when);
				Assert.That (Directory.GetFiles (spool), Is.Empty);
				using var reopened = new LocalStore (dir.FullName);
				var uids = reopened.Outbox.Query ("", MailSortField.Date, false, default);
				var row = reopened.Outbox.ReadRows (uids).Single ();
				Assert.That (reopened.GetSendingAccount (row.EmailId), Is.EqualTo (account.Id));
				if (when.HasValue)
					Assert.That (reopened.GetSubmission (row.EmailId)!.SendAt, Is.EqualTo (when.Value));
				else
					Assert.That (reopened.ClaimDueSubmission (DateTimeOffset.UtcNow)?.EmailId, Is.EqualTo (row.EmailId));
				using var stream = reopened.Outbox.OpenMessage (row.Uid);
				using var queued = MimeMessage.Load (stream);
				Assert.That (queued.Bcc.Mailboxes.Single ().Address, Is.EqualTo (send.Bcc));
				Assert.That (reopened.GetFolder (LocalMailbox.Drafts).Query ("", MailSortField.Date, false, default), Has.Length.EqualTo (1));
				Assert.That (reopened.GetFolder (LocalMailbox.Sent).Query ("", MailSortField.Date, false, default), Is.Empty);
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public void RemoteRolesAreRequiredIndependentlyAndOnlyImapDraftsAreStaged ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				using var store = new LocalStore (dir.FullName);
				var message = blank with { Account = account, To = "reader@example.org" };
				Assert.That (() => message.Save (store, false, dir.FullName, default), Throws.TypeOf<FormatException> ().With.Message.Contains ("remote Sent"));
				Assert.That (() => message.Save (store, true, dir.FullName, default), Throws.TypeOf<FormatException> ().With.Message.Contains ("remote Drafts"));
				(message with { Account = account with { Drafts = "Brouillons" } }).Save (store, true, dir.FullName, default);
				(message with { Account = account with { Provider = MailHost.Pop3 } }).Save (store, true, dir.FullName, default);
				Assert.That (store.GetRemoteDrafts ().Single ().AccountId, Is.EqualTo (account.Id));
				Assert.That (store.ReadPage (mailbox: LocalMailbox.Drafts), Has.Count.EqualTo (2));
				Assert.That (store.ReadPage (mailbox: LocalMailbox.Outbox), Is.Empty);
			} finally {
				dir.Delete (true);
			}
		}

		[Test]
		public void ReplyCanBeQueuedWithLenientlyParsedThreadReferences ()
		{
			using var original = new MimeMessage { MessageId = "parent@example.org" };
			original.From.Add (new MailboxAddress ("Bob", "bob@example.org"));
			original.Headers[HeaderId.References] = "<before@example.org> <<broken> <after@example.org>";
			using var initial = MessageResponse.Create (original, ResponseKind.Reply, "selected", []);
			using var queued = RoundTrip (blank with { Account = account, To = initial.To.ToString (), Initial = initial }, false);
			Assert.That (queued.References, Is.EqualTo (original.References.Append (original.MessageId)));
		}

		[Test]
		public void HtmlReplyPreservesThreadAndBccOnlyEnvelope ()
		{
			using var initial = new MimeMessage { InReplyTo = "parent@example.org" };
			initial.References.Add ("root@example.org");
			initial.References.Add ("parent@example.org");
			var reply = blank with { Account = account, Bcc = "\"Bob, B.\" <bob@example.org>", Text = "A <test> & reply", Format = TextFormat.Html, Initial = initial };
			using var message = RoundTrip (reply, false);
			Assert.That (message.Body, Is.InstanceOf<MultipartAlternative> ());
			Assert.That (message.TextBody, Is.EqualTo (reply.Text));
			Assert.That (message.HtmlBody, Does.Contain ("&lt;test&gt;").And.Not.Contain ("<test>"));
			Assert.That (message.From.Mailboxes.Single ().Name, Is.EqualTo ("Alice"));
			Assert.That (message.Bcc.Mailboxes.Single ().Address, Is.EqualTo ("bob@example.org"));
			Assert.That (message.References, Is.EqualTo (initial.References));
			Assert.That (message.InReplyTo, Is.EqualTo (initial.InReplyTo));
		}

		[Test]
		public void RichTextDraftPreservesFormattingAndReadableAlternative ()
		{
			var rtf = Encoding.ASCII.GetBytes (@"{\rtf1\ansi Review {\b today}}");
			var rich = blank with { Text = "Review today", Format = TextFormat.Html, Rtf = rtf, DefaultFamily = "Cambria" };
			using var draft = RoundTrip (rich, true);
			using var snapshot = new MemoryStream ();

			Assert.That (ComposerMessage.CanEditDraft (draft), Is.True);
			ComposerMessage.DraftRichText (draft)!.Content!.DecodeTo (snapshot);
			Assert.That (snapshot.ToArray (), Is.EqualTo (rtf));
			Assert.That (draft.HtmlBody, Does.Contain ("Cambria"));
			Assert.That (draft.TextBody, Is.EqualTo ("Review today"));
			Assert.That (draft.HtmlBody, Does.Match ("(?i)(<b>|<strong>|font-weight:\\s*(bold|700))"));
			Assert.That (draft.HtmlBody, Does.Contain ("today"));

			using var sent = RoundTrip (rich with { Initial = draft, Account = account, To = "reader@example.org" }, false);
			Assert.That (sent.BodyParts.Any (p => p.ContentType.IsMimeType ("text", "rtf")), Is.False);
		}

		[Test]
		public void FileAndForwardedMessageSurviveRetryWithoutConsumingOriginal ()
		{
			var path = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid () + ".bin");
			using var initial = new MimeMessage {
				Body = new Multipart ("mixed") {
					new TextPart ("plain") { Text = "" },
					new MessagePart { ContentDisposition = new ContentDisposition ("attachment"), Message = new MimeMessage {
						Subject = "Original", Body = new TextPart ("plain") { Text = "forwarded body\r\n" }
					} }
				}
			};
			try {
				File.WriteAllBytes (path, [0, 127, 255]);
				var items = ComposerAttachment.FromMessage (initial).Append (ComposerAttachment.FromFile (path)).ToArray ();
				var forward = blank with { Initial = initial, Attachments = items, Text = "See attached" };
				File.Delete (path);
				Assert.Throws<FileNotFoundException> (() => RoundTrip (forward, true));
				File.WriteAllBytes (path, [0, 127, 255]);
				using var message = RoundTrip (forward, true);
				var mixed = (Multipart) message.Body!;
				Assert.That (mixed, Has.Count.EqualTo (3));
				Assert.That (((MessagePart) mixed[1]).Message!.TextBody?.ReplaceLineEndings ("\n"), Is.EqualTo ("forwarded body\n"));
				var file = (MimePart) mixed[2];
				Assert.That (file.FileName, Is.EqualTo (Path.GetFileName (path)));
				using var decoded = new MemoryStream ();
				file.Content!.DecodeTo (decoded);
				Assert.That (decoded.ToArray (), Is.EqualTo (new byte[] { 0, 127, 255 }));
			} finally {
				File.Delete (path);
			}
		}
	}
}
