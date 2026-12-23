// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DoodleMail.Desktop;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Text;
using NUnit.Framework;
using VCardKit;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ComposerMessageTests
	{
		readonly MailAccount account = new MailAccount (Guid.NewGuid (), MailHost.Other, "alice@example.org", "example.org", 993) { DisplayName = "Alice", Description = "Personal mail" };
		readonly ComposerMessage blank = new ComposerMessage (null, "", "", "", "", "", TextFormat.Plain, [], null);

		/// <summary>
		/// Replies use a matching mailbox on the receiving account and omit all of the user's addresses.
		/// </summary>
		[Test]
		public void ReplySelectsTheReceivingAliasAndExcludesOwnAddresses ()
		{
			var primary = SendingIdentity.FromAccount (account);
			var alias = new SendingIdentity (account, "team@example.org", "Team", null, false, true);
			var other = alias with { Account = account with { Id = Guid.NewGuid () } };
			SendingIdentity[] identities = [other, primary, alias];
			using var original = new MimeMessage ();

			original.From.Add (MailboxAddress.Parse ("writer@example.org"));
			original.To.Add (MailboxAddress.Parse ("TEAM@example.org"));
			original.Cc.Add (MailboxAddress.Parse (account.Login));
			original.Cc.Add (MailboxAddress.Parse ("reader@example.org"));

			Assert.That (ComposerMessage.SelectSender (identities, account.Id, null, null), Is.SameAs (primary));
			Assert.That (ComposerMessage.SelectSender (identities, account.Id, null, original), Is.SameAs (alias));

			using var reply = MessageResponse.Create (original, ResponseKind.ReplyAll, null, identities.Select (identity => identity.Address));

			Assert.That (reply.To.Mailboxes.Single ().Address, Is.EqualTo ("writer@example.org"));
			Assert.That (reply.Cc.Mailboxes.Single ().Address, Is.EqualTo ("reader@example.org"));
		}

		/// <summary>
		/// Reopening a draft restores the alias rather than the default. Scheduling preserves the MIME
		/// sender while the owning account supplies the SMTP login and filing settings.
		/// </summary>
		[Test]
		public void AliasSurvivesDraftAndScheduledSubmission ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				var owner = account with { Provider = MailHost.Gmail, Sent = "Sent", Drafts = "Drafts" };
				var primary = SendingIdentity.FromAccount (owner);
				var alias = new SendingIdentity (owner, "work@example.org", "Work", "replies@example.org", false, true);
				var composer = blank with { Account = owner, Identity = alias, To = "reader@example.org", RequestReadReceipt = true };
				using var draft = RoundTrip (composer, true);
				var selected = ComposerMessage.SelectSender ([primary, alias], owner.Id, draft, null);

				Assert.That (selected, Is.SameAs (alias));
				Assert.That (ComposerMessage.SelectSender ([primary], owner.Id, draft, null), Is.Null);
				Assert.That (ComposerMessage.SelectSender ([alias], null, draft, null), Is.Null);
				Assert.Throws<FormatException> (() => RoundTrip (composer with { Account = owner with { Id = Guid.NewGuid () } }, false));

				var reopened = composer with { Initial = draft, Identity = selected };
				using var changed = RoundTrip (reopened with { Identity = primary }, false);
				using var store = new LocalStore (root.FullName);
				var saved = (reopened with { Identity = null }).Save (store, true, root.FullName, default);
				using var savedStream = store.OpenMessage (saved.EmailId);
				using var autosaved = MimeMessage.Load (savedStream);
				var row = reopened.Save (store, false, root.FullName, default, DateTimeOffset.UtcNow.AddHours (1));
				using var stream = store.OpenMessage (row.EmailId);
				using var queued = MimeMessage.Load (stream);

				Assert.That (changed.ReplyTo, Is.Empty);
				Assert.That (store.GetDraftAccount (saved.EmailId, saved.Uid), Is.EqualTo (owner.Id));
				Assert.That (autosaved.From.Mailboxes.Single ().Address, Is.EqualTo (alias.Address));
				Assert.That (autosaved.ReplyTo.Mailboxes.Single ().Address, Is.EqualTo (alias.ReplyTo));
				Assert.That (store.GetSendingAccount (row.EmailId), Is.EqualTo (owner.Id));
				Assert.That (AccountSignIn.SubmissionSettings (owner).Username, Is.EqualTo (owner.Login));
				Assert.That (queued.From.Mailboxes.Single ().Address, Is.EqualTo (alias.Address));
				Assert.That (queued.From.Mailboxes.Single ().Name, Is.EqualTo (alias.DisplayName));
				Assert.That (queued.ReplyTo.Mailboxes.Single ().Address, Is.EqualTo (alias.ReplyTo));
				Assert.That (queued.Headers[HeaderId.DispositionNotificationTo], Is.EqualTo (alias.Address));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Each contact stays a separate To recipient when a pre-addressed message goes through the composer.
		/// </summary>
		[Test]
		public void ComposeToMultipleContacts ()
		{
			using var initial = ComposerMessage.CreateContactMessage ([
				new ContactAddress ("Lovelace, Ada", "ada@example.org"), new ContactAddress ("bob@example.org", "bob@example.org")
			]);
			using var message = RoundTrip (blank with { Account = account, Initial = initial, To = initial.To.ToString () }, false);

			Assert.That (message.To.Mailboxes.Select (m => (m.Name, m.Address)), Is.EqualTo (new[] {
				("Lovelace, Ada", "ada@example.org"), ("", "bob@example.org")
			}));
		}

		/// <summary>
		/// A list stays a single recipient through editing and draft reload, but its name is private on submission.
		/// </summary>
		[Test]
		public void ContactListSurvivesDraftAndExpandsOnSend ()
		{
			const string name = "Friends, \"Family\" & Co.";
			using var initial = ComposerMessage.CreateContactMessage ([
				new ContactAddress ("Lovelace, Ada", "ada@example.org"), new ContactAddress ("Bob", "bob@example.org")
			], name);
			var text = ComposerMessage.FormatRecipients (initial.To);

			Assert.That (ComposerMessage.TryParseRecipients (text, out var chips), Is.True);
			var chip = chips!.Single ();

			Assert.That (chip, Is.TypeOf<GroupAddress> ());
			Assert.That (chip.Name, Is.EqualTo (name));

			var composer = blank with { Account = account, To = "first@example.org, " + text + ", last@example.org",
				Cc = "Team: copy@example.org;", Bcc = "Private: hidden@example.org;" };
			using var draft = RoundTrip (composer, true);
			var reopened = composer with {
				Initial = draft,
				To = ComposerMessage.DraftAddresses (draft, HeaderId.To),
				Cc = ComposerMessage.DraftAddresses (draft, HeaderId.Cc),
				Bcc = ComposerMessage.DraftAddresses (draft, HeaderId.Bcc)
			};

			Assert.That (ComposerMessage.TryParseRecipients (reopened.To, out var restored), Is.True);
			Assert.That (restored!, Has.Count.EqualTo (3));
			Assert.That (restored![1], Is.TypeOf<GroupAddress> ());
			Assert.That (restored[1].Name, Is.EqualTo (name));
			Assert.That (draft.Cc.Single (), Is.TypeOf<GroupAddress> ());
			Assert.That (draft.Bcc.Single (), Is.TypeOf<GroupAddress> ());

			using var sent = RoundTrip (reopened, false);

			Assert.That (sent.To, Is.All.TypeOf<MailboxAddress> ());
			Assert.That (sent.To.Mailboxes.Select (m => m.Address), Is.EqualTo (new[] {
				"first@example.org", "ada@example.org", "bob@example.org", "last@example.org"
			}));
			Assert.That (sent.To[1].Name, Is.EqualTo ("Lovelace, Ada"));
			Assert.That (sent.Cc.Single (), Is.TypeOf<MailboxAddress> ());
			Assert.That (sent.Cc.Mailboxes.Single ().Address, Is.EqualTo ("copy@example.org"));
			Assert.That (sent.Bcc.Single (), Is.TypeOf<MailboxAddress> ());
			Assert.That (sent.Bcc.Mailboxes.Single ().Address, Is.EqualTo ("hidden@example.org"));
		}

		/// <summary>
		/// Empty groups used as placeholders for blind delivery remain in the visible header.
		/// </summary>
		[Test]
		public void SendingBlindListPreservesUndisclosedRecipients ()
		{
			var composer = blank with { Account = account, To = "undisclosed-recipients:;", Bcc = "Family: ada@example.org;" };
			using var sent = RoundTrip (composer, false);

			Assert.That (sent.To.Single (), Is.TypeOf<GroupAddress> ());
			Assert.That (sent.To[0].Name, Is.EqualTo ("undisclosed-recipients"));
			Assert.That (sent.Bcc.Single (), Is.TypeOf<MailboxAddress> ());
			Assert.That (sent.Bcc.Mailboxes.Single ().Address, Is.EqualTo ("ada@example.org"));
		}

		/// <summary>
		/// A list name cannot add another recipient header.
		/// </summary>
		[Test]
		public void RejectsLineBreaksInListNames ()
		{
			Assert.Throws<FormatException> (() => ComposerMessage.CreateContactMessage ([
				new ContactAddress ("Ada", "ada@example.org")
			], "Team\r\nCc: other@example.org"));
		}

		[TestCase (true)]
		[TestCase (false)]
		public void SharedContactSurvivesComposerAsOneVCardAttachment (bool multiple)
		{
			var person = new CachedContact ("private-id", "Ada, A.", multiple ? ["one@example.org", "two@example.org"] : []) {
				GivenName = "Ada", FamilyName = "A.", Company = new string ('é', 50) + ";Lab\\West\r\nOffice", Notes = "Private note"
			};
			var other = new CachedContact ("other-id", "Grace", []) { Notes = "Also private" };
			using var initial = ComposerMessage.CreateContactShare (multiple ? [person, other] : [person]);
			var attachments = ComposerAttachment.FromMessage (initial).ToArray ();
			using var sent = RoundTrip (blank with { Account = account, To = "recipient@example.org", Attachments = attachments }, false);
			var part = (MimePart) sent.Attachments.Single ();
			using var bytes = new MemoryStream ();

			Assert.That (initial.To, Is.Empty);
			Assert.That (part.FileName, Is.EqualTo (multiple ? "contacts.vcf" : "Ada, A.vcf"));
			Assert.That (part.ContentType.MimeType, Is.EqualTo ("text/vcard"));
			part.Content!.DecodeTo (bytes);
			string text = new UTF8Encoding (false, true).GetString (bytes.ToArray ()).ReplaceLineEndings ("\n");
			Assert.That (text.Split ('\n').All (line => Encoding.UTF8.GetByteCount (line) <= 75), Is.True);
			string emails = string.Concat (person.Addresses.Select (address => $"EMAIL:{address}\n"));
			var unfolded = text.Replace ("\n ", "");
			Assert.That (unfolded, Does.StartWith ("BEGIN:VCARD\nVERSION:3.0\n"));
			Assert.That (unfolded, Does.Contain ("FN:Ada\\, A.\n").And.Contain ("N:A.;Ada;;;\n"));
			Assert.That (unfolded, Does.Contain ("ORG:" + new string ('é', 50) + "\\;Lab\\\\West\\nOffice\n"));
			Assert.That (unfolded, Does.Not.Contain ("NOTE:").And.Not.Contain ("private-id"));
			if (multiple)
				Assert.That (unfolded, Does.Contain (emails).And.Contain ("FN:Grace\n").And.Contain ("N:;;;;\n"));
		}

		[TestCase ("--02-29", "BDAY:--0229")]
		[TestCase ("2000-02-29", "BDAY:20000229")]
		[TestCase ("early April", "BDAY;VALUE=text:early April")]
		public void SavedContactCardIncludesOfflineDetails (string birthday, string birthdayLine)
		{
			var person = new CachedContact ("local-id", "Ada", []) {
				Company = "Engine", Department = "Research", JobTitle = "Engineer", Birthday = birthday,
				Phones = [new ContactField ("Work", "+1 555")], PostalAddresses = [new ContactField ("Home", "A St\nLondon")],
				Websites = [new ContactField ("Work", "example.org")], Notes = "First\nSecond, last"
			};
			var second = new CachedContact ("second-id", "Grace", []) { Notes = "Second card" };
			using var file = new MemoryStream ();

			ComposerMessage.WriteExportCard (file, person, null, VCardVersion.V4_0, default);
			ComposerMessage.WriteExportCard (file, second, null, VCardVersion.V4_0, default);
			var text = Encoding.UTF8.GetString (file.ToArray ());
			var lines = text.Split ("\r\n");

			Assert.That (text, Does.EndWith ("END:VCARD\r\nBEGIN:VCARD\r\nVERSION:4.0\r\nFN:Grace\r\nNOTE:Second card\r\nEND:VCARD\r\n"));
			Assert.That (lines, Does.Contain (birthdayLine));
			Assert.That (lines, Is.SupersetOf (new[] { "FN:Ada", "ORG:Engine;Research", "TITLE:Engineer", "TEL;VALUE=text:+1 555",
				"ADR:;;A St\\nLondon;;;;", "URL:https://example.org/", "NOTE:First\\nSecond\\, last", "END:VCARD" }));

			file.Position = 0;
			var imported = ContactCardImport.Read (file);

			Assert.That (imported.Select (c => c.DisplayName), Is.EqualTo (new[] { "Ada", "Grace" }));
			Assert.That (imported[0].Birthday, Is.EqualTo (birthday));
			Assert.That (imported[0].PostalAddresses.Single ().Value.ReplaceLineEndings ("\n"), Is.EqualTo ("A St\nLondon"));
			Assert.That (imported[0].Department, Is.EqualTo ("Research"));
			Assert.That (imported[0].Notes.ReplaceLineEndings ("\n"), Is.EqualTo (person.Notes));
			Assert.That (imported[0].IsDeleted, Is.False);
		}

		[TestCase (VCardVersion.V3_0, false)]
		[TestCase (VCardVersion.V3_0, true)]
		[TestCase (VCardVersion.V4_0, false)]
		[TestCase (VCardVersion.V4_0, true)]
		public void ExportEmbedsTheOriginalPortraitOnlyOnItsOwnCard (VCardVersion version, bool png)
		{
			using var bitmap = new SkiaSharp.SKBitmap (2, 1);
			using var jpeg = bitmap.Encode (SkiaSharp.SKEncodedImageFormat.Jpeg, 90);
			var photo = png ? Convert.FromBase64String (VCardKitTests.PhotoPng) : jpeg.ToArray ();
			var format = png ? "png" : "jpeg";
			using var file = new MemoryStream ();

			ComposerMessage.WriteExportCard (file, new CachedContact ("one", "Ada", []), photo, version, default);
			ComposerMessage.WriteExportCard (file, new CachedContact ("two", "Grace", []), null, version, default);
			file.Position = 0;
			var cards = VCardReader.Read (file);
			var field = cards[0].Properties.Single (p => p.Name == "PHOTO");

			if (version == VCardVersion.V3_0) {
				Assert.That (field.Parameters["TYPE"], Is.EqualTo (new[] { format }));
				Assert.That (field.Binary, Is.EqualTo (photo));
			} else {
				Assert.That (field.Value, Is.EqualTo ($"data:image/{format};base64,{Convert.ToBase64String (photo)}"));
			}
			Assert.That (cards[1].Properties.Any (p => p.Name == "PHOTO"), Is.False);
			file.Position = 0;
			Assert.That (ContactCardImport.Read (file)[0].Photo, Is.EqualTo (photo));
		}

		[Test]
		public void ImportsFoldedV3ContactWithTypedAddressesAndPhones ()
		{
			using var stream = new MemoryStream (Encoding.UTF8.GetBytes ("BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Ada Example\r\nN:Example;Ada;;;\r\n" +
				"item1.EMAIL;TYPE=WORK;X-LABEL=\"Office: HQ; Main\":ada@exam\r\n ple.org\r\nTEL;TYPE=CELL:+1555\r\nEND:VCARD\r\n"));
			var contact = ContactCardImport.Read (stream).Single ();

			Assert.That (contact.GivenName, Is.EqualTo ("Ada"));
			Assert.That (contact.FamilyName, Is.EqualTo ("Example"));
			Assert.That (contact.EmailFields.Single (), Is.EqualTo (new ContactField ("Work", "ada@example.org")));
			Assert.That (contact.Phones.Single (), Is.EqualTo (new ContactField ("Mobile", "+1555")));
		}

		[TestCase ("not a vCard")]
		[TestCase ("BEGIN:VCARD\r\nVERSION:1.0\r\nFN:Ada\r\nEND:VCARD")]
		[TestCase ("BEGIN:VCARD\r\nVERSION:3.0\r\nFN;ENCODING=QUOTED-PRINTABLE:Ada\r\nEND:VCARD")]
		[TestCase ("BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Ada\r\nEND:VCARD\r\nBEGIN:VCARD\r\nVERSION:4.0\r\nFN:Grace")]
		[TestCase ("BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Ada\r\nEMAIL:not an address\r\nEND:VCARD")]
		public void RejectsUnusableContactFiles (string text)
		{
			using var stream = new MemoryStream (Encoding.UTF8.GetBytes (text));
			Assert.Throws<InvalidDataException> (() => ContactCardImport.Read (stream));
		}

		[Test]
		public void EncryptionPreflightIncludesGroupsAndBlindRecipientsWithoutDuplicateWarnings ()
		{
			var composer = blank with {
				To = "Team: a@example.invalid, b@example.invalid;",
				Cc = "A <a@example.invalid>",
				Bcc = "hidden@example.invalid"
			};

			Assert.That (composer.EncryptionRecipients ().Select (m => m.Address),
				Is.EqualTo (new[] { "a@example.invalid", "b@example.invalid", "hidden@example.invalid" }));
			Assert.Throws<FormatException> (() => (composer with { Cc = "unfinished@" }).EncryptionRecipients ());
		}

		static MimeMessage RoundTrip (ComposerMessage composer, bool draft)
		{
			using var bytes = new MemoryStream ();
			composer.WriteTo (bytes, draft, default);
			bytes.Position = 0;
			return MimeMessage.Load (bytes);
		}

		[TestCase ("I’ve attached the invoice.", true)]
		[TestCase ("Thanks!\r\nOn Friday, Sam wrote:\r\n> See attached.", false)]
		[TestCase ("> Earlier message\nPlease find the attachment below.", true)]
		[TestCase ("FYI\n-----Original Message-----\nSubject: See attached", false)]
		[TestCase ("See attachmentless examples.", false)]
		public void AttachmentReminderChecksAuthoredLines (string text, bool expected)
		{
			Assert.That (ComposerMessage.MentionsAttachment (text), Is.EqualTo (expected));
		}

		[Test]
		public void EnvelopedDraftKeepsItsHeadersAndRejectsAnUneditableDecryptedBody ()
		{
			using var rsa = RSA.Create (2048);
			var request = new CertificateRequest ("CN=Alice,E=alice@example.org", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			using var certificate = request.CreateSelfSigned (DateTimeOffset.UtcNow.AddDays (-1), DateTimeOffset.UtcNow.AddDays (1));
			using var context = new TemporarySecureMimeContext ();
			using var pfx = new MemoryStream (certificate.Export (X509ContentType.Pfx, "test"));
			context.Import (pfx, "test");
			var recipients = new CmsRecipientCollection { new CmsRecipient (certificate) };
			using var draft = new MimeMessage { Subject = "Still editing" };
			using var unsupported = new MimePart ("application", "octet-stream");
			draft.Body = ApplicationPkcs7Mime.Encrypt (context, recipients, unsupported);
			using var envelope = draft.Body;
			Assert.Throws<NotSupportedException> (() => ComposerMessage.DecryptDraft (draft, context, default));
			Assert.That (draft.Body, Is.SameAs (envelope));

			using var html = new TextPart ("html") { Text = "<p>Continue here</p>" };
			draft.Body = ApplicationPkcs7Mime.Encrypt (context, recipients, html);
			draft.Headers[ComposerMessage.EncryptionDraftHeader] = "no";
			draft.Headers[ComposerMessage.PgpEncryptionDraftHeader] = "require";
			ComposerMessage.DecryptDraft (draft, context, default);
			Assert.That (draft.Headers[ComposerMessage.EncryptionDraftHeader], Is.EqualTo ("yes"));
			Assert.That (ComposerMessage.ReadEncryptionMode (draft), Is.EqualTo (PgpEncryptionMode.Off));
			Assert.That (draft.HtmlBody?.TrimEnd (), Is.EqualTo (html.Text));
			Assert.That (draft.Subject, Is.EqualTo ("Still editing"));
		}

		[TestCase (false, true)]
		[TestCase (true, false)]
		[TestCase (true, true)]
		public void OutgoingProtectionCoversTheCompleteBodyAndFailsClosed (bool sign, bool encrypt)
		{
			using var key = RSA.Create (2048);
			var request = new CertificateRequest ("CN=Alice,E=alice@example.org", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			request.CertificateExtensions.Add (new X509KeyUsageExtension (System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyEncipherment |
				System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.DigitalSignature, true));
			using var cert = request.CreateSelfSigned (DateTimeOffset.UtcNow.AddDays (-1), DateTimeOffset.UtcNow.AddDays (1));
			using var context = new TemporarySecureMimeContext ();
			using var pfx = new MemoryStream (cert.Export (X509ContentType.Pfx, "test"));
			context.Import (pfx, "test");
			context.Import (Org.BouncyCastle.Security.DotNetUtilities.FromX509Certificate (cert), trusted: true);

			using var attachment = new TextPart ("plain") { Text = "Private attachment" };
			var composer = blank with { Account = account, To = account.Login, Text = "Private body", Sign = sign, Encrypt = encrypt,
				Bcc = encrypt ? "" : "hidden@example.org",
				ProtectDraftBody = (pgp, body, token) => !pgp && encrypt ?
					ApplicationPkcs7Mime.Encrypt (context, new CmsRecipientCollection { new CmsRecipient (cert) }, body, token) :
					throw new AssertionException ("Unexpected draft encryption request."),
				Attachments = [new ComposerAttachment ("private.txt", null, attachment, 18)] };
			using var draft = RoundTrip (composer, true);
			using var bytes = new MemoryStream ();
			composer.WriteTo (bytes, false, default, context);
			bytes.Position = 0;
			using var prepared = MimeMessage.Load (bytes);

			Assert.That (draft.Headers[ComposerMessage.EncryptionDraftHeader], Is.EqualTo (encrypt ? "yes" : "no"));
			if (encrypt)
				Assert.That (draft.Body, Is.TypeOf<ApplicationPkcs7Mime> ());
			Assert.That (draft.Headers[ComposerMessage.SigningDraftHeader], Is.EqualTo (sign ? "yes" : "no"));
			Assert.That (prepared.Headers.Contains (ComposerMessage.EncryptionDraftHeader), Is.False);
			Assert.That (prepared.Headers.Contains (ComposerMessage.SigningDraftHeader), Is.False);
			using var decrypted = encrypt ? ((ApplicationPkcs7Mime) prepared.Body!).Decrypt (context) : null;
			var body = decrypted ?? prepared.Body!;
			if (sign) {
				var signed = (MultipartSigned) body;
				var signatures = signed.Verify (context);
				Assert.That (signatures.Single ().Verify (), Is.True);
				body = signed[0];
			}
			var mixed = (Multipart) body;
			Assert.That (((TextPart) mixed[0]).Text.TrimEnd (), Is.EqualTo ("Private body"));
			Assert.That (((TextPart) mixed[1]).Text.TrimEnd (), Is.EqualTo ("Private attachment"));

			bytes.SetLength (0);
			if (encrypt) {
				Assert.Throws<InvalidOperationException> (() => (composer with { Cc = "missing@example.org" }).WriteTo (bytes, false, default, context));
				Assert.Throws<InvalidOperationException> (() => (composer with { Bcc = "hidden@example.org" }).WriteTo (bytes, false, default, context));
			}
			if (sign) {
				using var missingKey = new TemporarySecureMimeContext ();
				Assert.Throws<InvalidOperationException> (() => composer.WriteTo (bytes, false, default, missingKey));
			}
			Assert.That (bytes.Length, Is.Zero);
		}

		[Test]
		public void MimeKitAndComposerResolveTheRegisteredWindowsBackend ()
		{
			MailSecurity.RegisterBackend ();
			using var signature = CryptographyContext.Create ("application/pkcs7-signature");
			using var composer = MailSecurity.CreateContext ();

			Assert.That (signature, Is.TypeOf<OutgoingSecureMimeContext> ());
			Assert.That (composer, Is.TypeOf<OutgoingSecureMimeContext> ().And.Not.SameAs (signature));
		}

		[Test]
		public void ExportBacksUpOnlyTheSelectedKeyAndPreservesTheFileOnFailure ()
		{
			using var key = RSA.Create (2048);
			var request = new CertificateRequest ("CN=Backup Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			using var identity = request.CreateSelfSigned (DateTimeOffset.UtcNow.AddDays (-1), DateTimeOffset.UtcNow.AddDays (1));
			using var publicOnly = X509CertificateLoader.LoadCertificate (identity.RawData);
			var path = Path.GetTempFileName ();

			try {
				MailSecurity.ExportDigitalId (identity, path, "test password");
				Assert.Throws<InvalidDataException> (() => MailSecurity.ExportDigitalId (publicOnly, path, "test password"));
				Assert.Throws<ArgumentException> (() => MailSecurity.ExportDigitalId (identity, path, " "));
				Assert.Catch<CryptographicException> (() => X509CertificateLoader.LoadPkcs12FromFile (path, "wrong", X509KeyStorageFlags.EphemeralKeySet));

				using var restored = X509CertificateLoader.LoadPkcs12FromFile (path, "test password", X509KeyStorageFlags.EphemeralKeySet);
				using var restoredKey = restored.GetRSAPrivateKey ();
				Assert.That (restored.Thumbprint, Is.EqualTo (identity.Thumbprint));
				Assert.That (restoredKey, Is.Not.Null);
			} finally {
				File.Delete (path);
			}
		}

		[Test]
		public void DigitalIdImportRequiresTheExportPasswordAndAPrivateKey ()
		{
			using var key = RSA.Create (2048);
			var request = new CertificateRequest ("CN=Import Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			using var identity = request.CreateSelfSigned (DateTimeOffset.UtcNow.AddDays (-1), DateTimeOffset.UtcNow.AddDays (1));
			using var publicOnly = X509CertificateLoader.LoadCertificate (identity.RawData);
			using var context = new TemporarySecureMimeContext ();
			var path = Path.GetTempFileName ();
			try {
				File.WriteAllBytes (path, identity.Export (X509ContentType.Pfx, "test"));
				Assert.Catch<CryptographicException> (() => MailSecurity.ImportDigitalId (context, path, "incorrect"));
				MailSecurity.ImportDigitalId (context, path, "test");

				File.WriteAllBytes (path, publicOnly.Export (X509ContentType.Pfx));
				Assert.Throws<InvalidDataException> (() => MailSecurity.ImportDigitalId (context, path, ""));
			} finally {
				File.Delete (path);
			}
		}

		[TestCase (null)]
		[TestCase ("personal")]
		[TestCase ("private")]
		[TestCase ("company-confidential")]
		public void SensitivitySurvivesSavingAndQueuing (string? value)
		{
			var composer = blank with { Sensitivity = value, Account = account, To = "reader@example.org" };
			using var draft = RoundTrip (composer, true);
			using var queued = RoundTrip (composer with { Initial = draft }, false);
			using var cleared = RoundTrip (composer with { Initial = draft, Sensitivity = null }, false);

			Assert.That (draft.Headers[HeaderId.Sensitivity], Is.EqualTo (value));
			Assert.That (queued.Headers[HeaderId.Sensitivity], Is.EqualTo (value));
			Assert.That (cleared.Headers.Contains (HeaderId.Sensitivity), Is.False);
		}

		[Test]
		public void ReadReceiptRequestSurvivesAccountlessDraftAndUsesCurrentSender ()
		{
			using var draft = RoundTrip (blank with { RequestReadReceipt = true }, true);
			Assert.That (ComposerMessage.RequestsReadReceipt (draft), Is.True);
			Assert.That (draft.Headers.Contains (HeaderId.DispositionNotificationTo), Is.False);

			var composer = blank with { Account = account, To = "reader@example.org", Initial = draft, RequestReadReceipt = true };
			using var exported = RoundTrip (composer, true);
			Assert.That (exported.Headers[HeaderId.DispositionNotificationTo], Is.EqualTo ("alice@example.org"));

			exported.Headers[HeaderId.DispositionNotificationTo] = "old@example.org";
			using var queued = RoundTrip (composer with { Initial = exported }, false);
			using var cleared = RoundTrip (composer with { Initial = exported, RequestReadReceipt = false }, false);
			Assert.That (queued.Headers[HeaderId.DispositionNotificationTo], Is.EqualTo ("alice@example.org"));
			Assert.That (queued.Headers.Contains ("X-DoodleMail-Request-Read-Receipt"), Is.False);
			Assert.That (ComposerMessage.RequestsReadReceipt (cleared), Is.False);
		}

		[Test]
		public void DeliveryReceiptPersistsIndependentlyOfReadReceipt ()
		{
			var composer = blank with { RequestDeliveryReceipt = true, Account = account, To = "reader@example.org" };
			using var draft = RoundTrip (composer, true);
			using var queued = RoundTrip (composer with { Initial = draft }, false);
			using var cleared = RoundTrip (composer with { Initial = draft, RequestDeliveryReceipt = false }, false);

			Assert.That (draft.Headers[AccountSignIn.DeliveryReceiptHeader], Is.EqualTo ("yes"));
			Assert.That (queued.Headers[AccountSignIn.DeliveryReceiptHeader], Is.EqualTo ("yes"));
			Assert.That (ComposerMessage.RequestsReadReceipt (queued), Is.False);
			Assert.That (cleared.Headers.Contains (AccountSignIn.DeliveryReceiptHeader), Is.False);
		}

		[TestCase (MessageImportance.High, "high")]
		[TestCase (MessageImportance.Low, "low")]
		public void ImportanceSurvivesSavingAndQueuingButCanBeCleared (MessageImportance importance, string header)
		{
			var composer = blank with { Importance = importance, Account = account, To = "reader@example.org" };
			using var draft = RoundTrip (composer, true);
			using var queued = RoundTrip (composer with { Initial = draft }, false);
			using var normal = RoundTrip (composer with { Initial = draft, Importance = MessageImportance.Normal }, false);

			Assert.That (draft.Importance, Is.EqualTo (importance));
			Assert.That (queued.Headers[HeaderId.Importance], Is.EqualTo (header));
			Assert.That (normal.Headers.Contains (HeaderId.Importance), Is.False);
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
		public void ExportIncludesDraftEditsAndPreservesEarlierFileOnAttachmentFailure ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			var path = Path.Combine (directory.FullName, "draft.eml");
			var attachment = Path.Combine (directory.FullName, "note.txt");

			try {
				File.WriteAllText (attachment, "attachment contents");
				var composer = blank with { Subject = "Unsaved subject", To = "unfinished@", Text = "Current body",
					Attachments = [ComposerAttachment.FromFile (attachment)] };
				composer.ExportTo (path, default);
				using var message = MimeMessage.Load (path);
				using var decoded = new MemoryStream ();
				((MimePart) message.Attachments.Single ()).Content!.DecodeTo (decoded);

				Assert.That (message.Subject, Is.EqualTo (composer.Subject));
				Assert.That (ComposerMessage.DraftAddresses (message, HeaderId.To), Is.EqualTo (composer.To));
				Assert.That (message.TextBody!.TrimEnd (), Is.EqualTo (composer.Text));
				Assert.That (Encoding.UTF8.GetString (decoded.ToArray ()), Is.EqualTo ("attachment contents"));

				var original = File.ReadAllBytes (path);
				File.Delete (attachment);
				Assert.Throws<FileNotFoundException> (() => composer.ExportTo (path, default));
				Assert.That (File.ReadAllBytes (path), Is.EqualTo (original));
				Assert.That (Directory.GetFiles (directory.FullName), Is.EqualTo (new[] { path }));
			} finally {
				directory.Delete (true);
			}
		}

		[Test]
		public void DraftKeepsCompletedRecipientAndUnfinishedTail ()
		{
			const string value = "\"Sender, Test\" <sender@example.org>, unfinished@";
			var composer = blank with { Account = account, To = value };
			using var draft = RoundTrip (composer, true);

			Assert.That (ComposerMessage.DraftAddresses (draft, HeaderId.To), Is.EqualTo (value));
			Assert.Throws<FormatException> (() => RoundTrip (composer, false));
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
		public void UndoSendAllowsEditingAndResendingAReplyWithoutReusingTheRetiredDraft ()
		{
			var dir = Directory.CreateTempSubdirectory ();
			try {
				using var store = new LocalStore (dir.FullName);
				var target = new ReplyTarget (null, Guid.NewGuid (), "Inbox", 7, 42);
				using var part = new TextPart ("plain") { Text = "attachment" };
				var reply = blank with {
					Account = account with { Provider = MailHost.Pop3 }, To = "alice@example.org",
					Attachments = [new ComposerAttachment ("note.txt", null, part, null)]
				};
				var delay = TimeSpan.FromSeconds (10);
				var (draft, draftDeadline) = reply.SaveWithDelay (store, true, dir.FullName, default, delay, target: target);
				var previous = new DraftRevision (draft.EmailId, draft.Uid);
				var (queued, deadline) = reply.SaveWithDelay (store, false, dir.FullName, default, delay, target: target, previous: previous);

				Assert.That (draftDeadline, Is.Null);
				Assert.That (deadline, Is.Not.Null);
				Assert.That (store.TryCancelSubmission (queued.EmailId, deadline!.Value), Is.True);
				Assert.That (store.GetPendingAnswered (), Is.Empty);
				Assert.That (store.ReadPage (mailbox: LocalMailbox.Drafts), Is.Empty);

				var scheduled = DateTimeOffset.UtcNow.AddHours (1);
				var edited = reply with { Text = "Correction" };
				var (resent, undoUntil) = edited.SaveWithDelay (store, false, dir.FullName, default, delay, scheduled, target);
				using var stream = store.OpenMessage (resent.EmailId);
				using var content = MimeMessage.Load (stream);

				Assert.That (undoUntil, Is.Null);
				Assert.That (content.TextBody, Does.Contain ("Correction"));
				Assert.That (((TextPart) ((Multipart) content.Body!)[1]).Text, Does.Contain ("attachment"));
				Assert.That (store.ClaimDueSubmission (scheduled.AddTicks (-1)), Is.Null);
				Assert.That (store.ClaimDueSubmission (scheduled)?.EmailId, Is.EqualTo (resent.EmailId));
				Assert.That (store.AcceptSubmission (resent.EmailId), Is.EqualTo (target));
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
		public void EmptyDividerParagraphKeepsItsBorderInHtml ()
		{
			var rich = blank with {
				Text = "First\n\nLast", Format = TextFormat.Html,
				Rtf = Encoding.ASCII.GetBytes (@"{\rtf1\ansi First\par\par Last\par}"),
				ParagraphFormats = [(null, null, false, false), (null, null, false, true), (null, null, false, false)]
			};
			using var draft = RoundTrip (rich, true);

			Assert.That (draft.HtmlBody, Does.Match (@"(?s)<div>First</div>\s*<div style=""border-bottom:1px solid gray;"">.*?</div>\s*<div>Last</div>"));
		}

		[Test]
		public void ParagraphSpacingPreservesAlignmentAndPlainAlternative ()
		{
			var rich = blank with {
				Text = "First\nSecond", Format = TextFormat.Html, DefaultFamily = "Cambria",
				Rtf = Encoding.ASCII.GetBytes (@"{\rtf1\ansi First\par\qc Second\par}"),
				ParagraphFormats = [(null, null, false, false), (1.15, null, false, false)]
			};
			using var draft = RoundTrip (rich, true);

			Assert.That (draft.HtmlBody, Does.Contain ("<div>First</div>"));
			Assert.That (draft.HtmlBody, Does.Contain ("<div style=\"line-height:1.15;text-align: center;\">Second</div>"));
			Assert.That (draft.TextBody!.ReplaceLineEndings ("\n"), Is.EqualTo (rich.Text));
		}

		[Test]
		public void ParagraphAlignmentSurvivesWpfWritingAlignmentAfterParagraphText ()
		{
			var rich = blank with {
				Text = "First\nSecond", Format = TextFormat.Html, DefaultFamily = "Cambria",
				Rtf = Encoding.ASCII.GetBytes (@"{\rtf1\ansi\ql{First\qc\par}{Second\qr\par}}"),
				ParagraphFormats = [(null, "center", false, false), (1.5, "right", false, false)]
			};
			using var draft = RoundTrip (rich, true);

			Assert.That (draft.HtmlBody, Does.Contain ("<div style=\"text-align: center;\">First</div>"));
			Assert.That (draft.HtmlBody, Does.Contain ("<div style=\"line-height:1.5;text-align: right;\">Second</div>"));
		}

		[Test]
		public void RightToLeftParagraphKeepsItsLeftAlignment ()
		{
			var rich = blank with {
				Text = "First\nSecond", Format = TextFormat.Html, DefaultFamily = "Cambria",
				Rtf = Encoding.ASCII.GetBytes (@"{\rtf1\ansi First\par Second\par}"),
				ParagraphFormats = [(null, "left", true, false), (null, "left", false, false)]
			};
			using var draft = RoundTrip (rich, true);

			Assert.That (draft.HtmlBody, Does.Contain ("<div dir=\"rtl\" style=\"text-align: left;\">First</div>"));
			Assert.That (draft.HtmlBody, Does.Contain ("<div style=\"text-align: left;\">Second</div>"));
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

		[TestCase ("png", "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl6lxcAAAAASUVORK5CYII=")]
		[TestCase ("gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==")]
		public void InlinePictureIsSharedByTheDraftSnapshotAndHtmlButNotListedAsAnAttachment (string subtype, string encoded)
		{
			var bytes = Convert.FromBase64String (encoded);
			string name = $"Example image.{subtype}";
			using var file = new MemoryStream (bytes);
			var picture = ComposerPicture.Read (Guid.NewGuid (), file, Path.Combine ("private", name));
			var composer = blank with {
				Account = account, To = "reader@example.org", Format = TextFormat.Html, Text = "before [Picture] after",
				Rtf = Encoding.ASCII.GetBytes (@"{\rtf1\ansi before " + picture.Marker + " after}"), Pictures = [picture]
			};

			using var draft = RoundTrip (composer, true);
			Assert.That (ComposerMessage.CanEditDraft (draft), Is.True);
			var restored = ComposerMessage.ReadDraftPictures (draft).Single ();
			Assert.That (restored.Bytes, Is.EqualTo (bytes));
			Assert.That (restored.ContentId, Is.EqualTo (picture.ContentId));
			Assert.That (restored.Name, Is.EqualTo (name));
			using var sent = RoundTrip (composer with { Pictures = [restored] }, false);
			var related = (MultipartRelated) ((MultipartAlternative) sent.Body!)[1];
			Assert.That (sent.HtmlBody, Does.Contain ($"before <img src=\"cid:{picture.ContentId}\" alt=\"Picture\"> after"));
			Assert.That (related[1].ContentId, Is.EqualTo (picture.ContentId));
			Assert.That (related[1].ContentType.IsMimeType ("image", subtype), Is.True);
			Assert.That (related[1].ContentType.Name, Is.EqualTo (name));
			Assert.That (related[1].ContentDisposition?.Disposition, Is.EqualTo (ContentDisposition.Inline));
			Assert.That (sent.Attachments, Is.Empty);
			Assert.That (ComposerMessage.DraftRichText (sent), Is.Null);
		}

		[Test]
		public void EditorHtmlKeepsItsPictureReferencesAndReopensWithoutSnapshot ()
		{
			var bytes = Convert.FromBase64String ("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl6lxcAAAAASUVORK5CYII=");
			using var file = new MemoryStream (bytes);
			var picture = ComposerPicture.Read (Guid.NewGuid (), file, "dot.png");
			var html = $"<html><body><div><b>Hello</b> <img src=\"cid:{picture.ContentId}\" width=\"1\"></div></body></html>";
			var composer = blank with { Account = account, To = "reader@example.org", Format = TextFormat.Html, Text = "Hello [Picture]", Html = html, Pictures = [picture] };

			using var draft = RoundTrip (composer, true);
			Assert.That (ComposerMessage.CanEditDraft (draft), Is.True);
			Assert.That (ComposerMessage.DraftRichText (draft), Is.Null);
			Assert.That (draft.HtmlBody, Is.EqualTo (html));
			Assert.That (draft.TextBody!.TrimEnd (), Is.EqualTo ("Hello [Picture]"));
			var restored = ComposerMessage.ReadDraftPictures (draft).Single ();
			Assert.That (restored.Bytes, Is.EqualTo (bytes));
			Assert.That (restored.ContentId, Is.EqualTo (picture.ContentId));

			var missing = composer with { Html = "<html><body>No picture</body></html>" };
			Assert.Throws<FormatException> (() => RoundTrip (missing, false));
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
