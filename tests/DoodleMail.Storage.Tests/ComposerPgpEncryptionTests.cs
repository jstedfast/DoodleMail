// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Text;
using DoodleMail.Desktop;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Text;
using NUnit.Framework;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ComposerPgpEncryptionTests
	{
		const string Sender = "sender@example.invalid", Reader = "Reader@example.invalid", Passphrase = "fixture";
		readonly MailAccount account = new MailAccount (Guid.NewGuid (), MailHost.Pop3, Sender, "example.invalid", 995);
		PgpSecretKey sender = null!, reader = null!;
		PgpPublicKeyRing senderCertificate = null!;
		PgpSecretKeyRing senderRing = null!;
		DirectoryInfo directory = null!;

		static PgpKeyRingGenerator Certificate (string mailbox)
		{
			var generator = GeneratorUtilities.GetKeyPairGenerator ("RSA");
			generator.Init (new KeyGenerationParameters (new SecureRandom (), 2048));
			var pair = new PgpKeyPair (PublicKeyAlgorithmTag.RsaGeneral, generator.GenerateKeyPair (), DateTime.UtcNow);
			var certification = new PgpSignatureSubpacketGenerator ();
			certification.SetPreferredSymmetricAlgorithms (false, [(int) SymmetricKeyAlgorithmTag.Aes256, (int) SymmetricKeyAlgorithmTag.Aes128]);

			return new PgpKeyRingGenerator (PgpSignature.PositiveCertification, pair, mailbox, SymmetricKeyAlgorithmTag.Aes256,
				HashAlgorithmTag.Sha256, Passphrase.ToCharArray (), true, certification.Generate (), null, new SecureRandom ());
		}

		[OneTimeSetUp]
		public void CreateKeys ()
		{
			CryptographyModule.Initialize ();
			var certificate = Certificate (Sender);

			senderCertificate = certificate.GeneratePublicKeyRing ();
			senderRing = certificate.GenerateSecretKeyRing ();
			sender = senderRing.GetSecretKey ();
			reader = Certificate (Reader).GenerateSecretKeyRing ().GetSecretKey ();
		}

		[SetUp]
		public void SetUp () => directory = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.WorkDirectory, Path.GetRandomFileName ()));

		[TearDown]
		public void TearDown () => directory.Delete (true);

		[TestCase (false)]
		[TestCase (true)]
		public void EncryptedDraftReopensWithIncompleteRecipientsAndIntactAttachments (bool reopened)
		{
			using var attachment = new TextPart ("plain") { Text = "Private attachment.", FileName = "private.txt" };
			var composer = new ComposerMessage (account, "unfinished@", "", "", "Draft subject", "Private body.", TextFormat.Plain,
				[new ComposerAttachment ("private.txt", null, attachment, null)], null) {
				SignWithOpenPgp = true,
				OriginalDraftUsesPgp = reopened ? true : null,
				EncryptionMode = reopened ? PgpEncryptionMode.Off : PgpEncryptionMode.Require,
				ProtectDraftBody = (pgp, body, token) => pgp ? ComposerMessage.EncryptOpenPgp (body, [sender.PublicKey], token) :
					throw new AssertionException ("Unexpected S/MIME request.")
			};
			using var bytes = new MemoryStream ();
			composer.WriteTo (bytes, true, default);
			Assert.That (Encoding.ASCII.GetString (bytes.ToArray ()), Does.Not.Contain ("Private body.").And.Not.Contain ("private.txt"));
			bytes.Position = 0;
			using var draft = MimeMessage.Load (bytes);
			Assert.That (draft.Headers[ComposerMessage.SigningDraftHeader], Is.EqualTo ("openpgp"));
			var envelope = draft.Body;
			using var wrong = new OfflineOpenPgpContext ();
			Assert.Throws<PrivateKeyNotFoundException> (() => ComposerMessage.DecryptDraft (draft, wrong, default));
			Assert.That (draft.Body, Is.SameAs (envelope));

			using var context = new OfflineOpenPgpContext (personal: senderRing, password: _ => Passphrase);
			draft.Headers[ComposerMessage.EncryptionDraftHeader] = "yes";
			draft.Headers[ComposerMessage.PgpEncryptionDraftHeader] = "off";
			ComposerMessage.DecryptDraft (draft, context, default);
			Assert.That (ComposerMessage.ReadEncryptionMode (draft), Is.EqualTo (PgpEncryptionMode.Require));
			Assert.That (draft.Headers[ComposerMessage.EncryptionDraftHeader], Is.EqualTo ("no"));
			Assert.That (draft.TextBody?.TrimEnd (), Is.EqualTo ("Private body."));
			Assert.That (ComposerMessage.DraftAddresses (draft, HeaderId.To), Is.EqualTo ("unfinished@"));
			Assert.That (((TextPart) draft.Attachments.Single ()).Text.TrimEnd (), Is.EqualTo ("Private attachment."));
		}

		static MimeEntity Decrypt (MultipartEncrypted encrypted, PgpSecretKey recipient)
		{
			using var armor = new MemoryStream ();
			((MimePart) encrypted[1]).Content!.DecodeTo (armor);
			armor.Position = 0;
			using var binary = PgpUtilities.GetDecoderStream (armor);
			var list = (PgpEncryptedDataList) new PgpObjectFactory (binary).NextPgpObject ();
			var packets = list.GetEncryptedDataObjects ().Cast<PgpPublicKeyEncryptedData> ().ToArray ();
			Assert.That (packets, Has.Length.EqualTo (2));
			var packet = packets.Single (item => item.KeyId == recipient.KeyId);
			using var plain = packet.GetDataStream (recipient.ExtractPrivateKeyUtf8 (Passphrase.ToCharArray ()));
			var data = new PgpObjectFactory (plain).NextPgpObject ();
			using var uncompressed = (data as PgpCompressedData)?.GetDataStream ();
			var literal = (PgpLiteralData) (uncompressed == null ? data : new PgpObjectFactory (uncompressed).NextPgpObject ());
			using var bytes = new MemoryStream ();

			literal.GetInputStream ().CopyTo (bytes);
			Assert.That (packet.Verify (), Is.True);
			bytes.Position = 0;
			return MimeEntity.Load (bytes);
		}

		[Test]
		public void ReaderMatchesCiphertextRecipientsInsteadOfOuterAddresses ()
		{
			var store = new OpenPgpKeyStore (directory.FullName);
			using var message = new MimeMessage ();
			using var body = new TextPart ("plain") { Text = "Private body" };
			message.To.Add (MailboxAddress.Parse (Reader));
			message.Body = ComposerMessage.EncryptOpenPgp (body, [sender.PublicKey], default);

			Assert.Throws<InvalidOperationException> (() => OfflineOpenPgpContext.FindRecipient (message, store, default));
			var fingerprint = store.ImportPersonalKey (account.Id, Sender, senderRing.GetEncoded (), Passphrase.ToCharArray (), data => data);
			Assert.That (OfflineOpenPgpContext.FindRecipient (message, store, default).Fingerprint, Is.EqualTo (fingerprint));
			using var context = new OfflineOpenPgpContext (personal: senderRing, password: _ => Passphrase);
			using var decrypted = ((MultipartEncrypted) message.Body).Decrypt (context);
			Assert.That (((TextPart) decrypted).Text.TrimEnd (), Is.EqualTo (body.Text));
		}

		/// <summary>
		/// Inline literal data stays plain text even if it resembles MIME. The HTML alternative is not the decrypted body.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public void UnlocksInlineTextWithTheAddressedPersonalKey (bool sign)
		{
			const string text = "Content-Type: text/html\r\n\r\n<b>Private café</b>";
			var store = new OpenPgpKeyStore (directory.FullName);
			using var message = new MimeMessage ();
			using var context = new OfflineOpenPgpContext ([senderCertificate], _ => Passphrase, senderRing);
			using var clear = new MemoryStream (Encoding.UTF8.GetBytes (text));
			using var encrypted = sign ? context.SignAndEncrypt (sender, DigestAlgorithm.Sha256, [sender.PublicKey], clear)
				: context.Encrypt ([sender.PublicKey], clear);
			using var armor = new MemoryStream ();

			encrypted.Content!.DecodeTo (armor);
			var body = new TextPart ("plain") { Text = Encoding.ASCII.GetString (armor.ToArray ()).TrimEnd () };
			message.From.Add (MailboxAddress.Parse (Sender));
			message.Body = new MultipartAlternative { body, new TextPart ("html") { Text = "Unsigned HTML" } };
			using var block = InlineOpenPgp.Find (message, default)!;
			Assert.That (block.IsEncrypted, Is.True);
			Assert.Throws<InvalidOperationException> (() => OfflineOpenPgpContext.FindRecipient (message, store, default));
			var fingerprint = store.ImportPersonalKey (account.Id, Sender, senderRing.GetEncoded (), Passphrase.ToCharArray (), data => data);
			Assert.That (OfflineOpenPgpContext.FindRecipient (message, store, default).Fingerprint, Is.EqualTo (fingerprint));
			using var wrong = new OfflineOpenPgpContext ();
			Assert.Throws<PrivateKeyNotFoundException> (() => block.Decrypt (wrong, default));

			store.SetVerification (store.List ().Single (), KeyVerification.Verified);
			using var unlock = OfflineOpenPgpContext.ForReading (message, store, default, senderRing, _ => Passphrase);
			var result = block.Decrypt (unlock, default);
			Assert.That (result.Text, Is.EqualTo (text));
			Assert.That (result.Signatures.Count, Is.EqualTo (sign ? 1 : 0));
			if (sign) {
				Assert.That (result.Signatures.Single ().PrimaryFingerprint, Is.EqualTo (fingerprint));
				Assert.That (ReaderSignature.Banner (result.Signatures)?.Mark, Is.EqualTo (SignatureMark.Passed));
			}
			Assert.That (body.Text, Does.StartWith ("-----BEGIN PGP MESSAGE-----"));
		}

		[TestCase (false)]
		[TestCase (true)]
		public void QueueProtectsTheCompleteMessageForTheRecipientAndSender (bool sign)
		{
			using var local = new LocalStore (directory.FullName);
			using var attachment = new TextPart ("plain") { Text = "Private attachment bytes.", FileName = "private.txt" };
			var composer = new ComposerMessage (account, Reader, Reader, "", "Public subject", "Private body.", TextFormat.Plain,
				[new ComposerAttachment ("private.txt", null, attachment, null)], null) { EncryptWithOpenPgp = true, SignWithOpenPgp = sign };
			var keys = new Dictionary<string, PgpPublicKey> { [Reader] = reader.PublicKey, [Sender] = sender.PublicKey };
			var queued = composer.Save (local, false, directory.FullName, default, sign ? DateTimeOffset.UtcNow.AddHours (1) : null,
				pgpSigner: (body, token) => ComposerMessage.SignOpenPgp (body, sender, Passphrase.ToCharArray (), token), pgpRecipientKeys: keys);
			using var stream = local.Outbox.OpenMessage (queued.Uid);
			using var bytes = new MemoryStream ();
			stream.CopyTo (bytes);
			Assert.That (Encoding.ASCII.GetString (bytes.ToArray ()), Does.Not.Contain ("Private body.").And.Not.Contain ("private.txt"));
			bytes.Position = 0;
			using var queuedMessage = MimeMessage.Load (bytes);
			var encrypted = (MultipartEncrypted) queuedMessage.Body!;

			Assert.That (queuedMessage.Headers.Contains (ComposerMessage.PgpEncryptionDraftHeader), Is.False);
			Assert.That (encrypted.ContentType.Parameters["protocol"], Is.EqualTo ("application/pgp-encrypted"));
			foreach (var recipient in new[] { reader, sender }) {
				using var clear = Decrypt (encrypted, recipient);
				var body = clear;
				if (sign) {
					var signed = (MultipartSigned) clear;
					using var context = new OfflineOpenPgpContext ([senderCertificate]);
					Assert.That (signed.Verify (context).Single ().Verify (), Is.True);
					body = signed[0];
				}

				var mixed = (Multipart) body;
				Assert.That (((TextPart) mixed[0]).Text.TrimEnd (), Is.EqualTo ("Private body."));
				Assert.That (((TextPart) mixed[1]).Text.TrimEnd (), Is.EqualTo ("Private attachment bytes."));
			}
		}

		[Test]
		public void InvalidProtectionCannotQueueEvenWhenScheduled ()
		{
			using var local = new LocalStore (directory.FullName);
			var composer = new ComposerMessage (account, Reader, "", "", "", "Private", TextFormat.Plain, [], null) { EncryptionMode = PgpEncryptionMode.Require };
			var keys = new Dictionary<string, PgpPublicKey> { [Sender] = sender.PublicKey, [Reader] = reader.PublicKey };
			var later = DateTimeOffset.UtcNow.AddHours (1);

			Assert.Throws<InvalidOperationException> (() => composer.Save (local, false, directory.FullName, default, later));
			foreach (var invalid in new[] { composer with { Bcc = Sender }, composer with { Sign = true }, composer with { Encrypt = true },
				composer with { SignWithOpenPgp = true }, composer with { Cc = Reader.ToLowerInvariant () },
				composer with { EncryptWithOpenPgp = true, EncryptionMode = PgpEncryptionMode.Off } }) {
				Assert.Throws<InvalidOperationException> (() => invalid.Save (local, false, directory.FullName, default, later, pgpRecipientKeys: keys));
			}

			keys.Remove (Sender);
			Assert.Throws<InvalidOperationException> (() => composer.Save (local, false, directory.FullName, default, later, pgpRecipientKeys: keys));
			Assert.That (local.ReadPage (mailbox: LocalMailbox.Outbox), Is.Empty);
		}

		void Run (string executable, params string[] arguments)
		{
			var info = new ProcessStartInfo (executable) { WorkingDirectory = directory.FullName, UseShellExecute = false };
			foreach (var argument in arguments)
				info.ArgumentList.Add (argument);

			using var process = Process.Start (info)!;
			process.WaitForExit ();
			Assert.That (process.ExitCode, Is.Zero);
		}

		[Test, Explicit ("Requires GnuPG and gpgconf on PATH.")]
		public void GnuPgDecryptsQueuedMime ()
		{
			var composer = new ComposerMessage (account, Reader, "", "", "", "GnuPG interop", TextFormat.Plain, [], null) { EncryptionMode = PgpEncryptionMode.Require };
			using var local = new LocalStore (directory.FullName);
			var keys = new Dictionary<string, PgpPublicKey> { [Reader] = reader.PublicKey, [Sender] = sender.PublicKey };
			var row = composer.Save (local, false, directory.FullName, default, pgpRecipientKeys: keys);
			using var stream = local.Outbox.OpenMessage (row.Uid);
			using var queued = MimeMessage.Load (stream);
			var cipher = (MimePart) ((MultipartEncrypted) queued.Body!)[1];

			using (var file = File.Create (Path.Combine (directory.FullName, "cipher.asc")))
				cipher.Content!.DecodeTo (file);
			File.WriteAllBytes (Path.Combine (directory.FullName, "key.pgp"), reader.GetEncoded ());
			try {
				Run ("gpg", "--no-options", "--homedir", ".", "--batch", "--import", "key.pgp");
				Run ("gpg", "--no-options", "--homedir", ".", "--batch", "--pinentry-mode", "loopback", "--passphrase", Passphrase,
					"--output", "body.mime", "--decrypt", "cipher.asc");

				using var clear = MimeEntity.Load (Path.Combine (directory.FullName, "body.mime"));
				Assert.That (((TextPart) clear).Text.TrimEnd (), Is.EqualTo ("GnuPG interop"));
			} finally {
				Run ("gpgconf", "--homedir", ".", "--kill", "gpg-agent");
			}
		}

		[TestCase ("Automatic")]
		[TestCase ("Off")]
		public void DraftPreservesEncryptionPolicyWithoutResolvingOrUnlockingKeys (string name)
		{
			var mode = Enum.Parse<PgpEncryptionMode> (name);
			var composer = new ComposerMessage (null, "", "", "", "", "Editable", TextFormat.Plain, [], null) { EncryptionMode = mode, SignWithOpenPgp = true };
			using var bytes = new MemoryStream ();

			composer.WriteTo (bytes, true, default, pgpSigner: (_, _) => throw new AssertionException ("Unexpected passphrase request."));
			bytes.Position = 0;
			using var draft = MimeMessage.Load (bytes);
			Assert.That (draft.TextBody?.TrimEnd (), Is.EqualTo ("Editable"));
			Assert.That (ComposerMessage.ReadEncryptionMode (draft), Is.EqualTo (mode));
		}

		[TestCase (false)]
		[TestCase (true)]
		public void RequiredDraftEncryptionNeverWritesPlaintextWithoutProtection (bool pgp)
		{
			var composer = new ComposerMessage (account, "", "", "", "", "Private", TextFormat.Plain, [], null) {
				Encrypt = !pgp, EncryptionMode = pgp ? PgpEncryptionMode.Require : PgpEncryptionMode.Off
			};
			using var bytes = new MemoryStream ();

			Assert.Throws<InvalidOperationException> (() => composer.WriteTo (bytes, true, default));
			Assert.That (bytes.Length, Is.Zero);
		}
	}
}
