// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using DoodleMail.Desktop;
using MimeKit;
using MimeKit.Cryptography;
using NUnit.Framework;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class IncomingOpenPgpSignatureTests
	{
		const string Address = "Reader@example.invalid";
		const string Passphrase = "test only";
		DirectoryInfo directory = null!;
		OpenPgpKeyStore store = null!;
		PgpKeyPair primary = null!;
		PgpKeyPair subkey = null!;

		static PgpKeyPair CreateKey ()
		{
			var generator = GeneratorUtilities.GetKeyPairGenerator ("RSA");
			generator.Init (new KeyGenerationParameters (new SecureRandom (), 2048));
			return new PgpKeyPair (PublicKeyAlgorithmTag.RsaGeneral, generator.GenerateKeyPair (), DateTime.UtcNow.AddDays (-2));
		}

		[OneTimeSetUp]
		public void CreateKeys ()
		{
			CryptographyModule.Initialize ();
			primary = CreateKey ();
			subkey = CreateKey ();
		}

		[SetUp]
		public void SetUp ()
		{
			directory = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.WorkDirectory, "incoming-pgp-" + Guid.NewGuid ().ToString ("N")));
			store = new OpenPgpKeyStore (directory.FullName);
		}

		[TearDown]
		public void TearDown () => directory.Delete (true);

		PgpKeyRingGenerator Certificate (bool expired = false)
		{
			var packets = new PgpSignatureSubpacketGenerator ();
			if (expired)
				packets.SetKeyExpirationTime (false, 3600);

			var ring = new PgpKeyRingGenerator (PgpSignature.PositiveCertification, primary, Address,
				SymmetricKeyAlgorithmTag.Aes256, HashAlgorithmTag.Sha256, Passphrase.ToCharArray (), true, packets.Generate (), null, new SecureRandom ());
			ring.AddSubKey (subkey, HashAlgorithmTag.Sha256, HashAlgorithmTag.Sha256);
			return ring;
		}

		static MimeMessage Signed (PgpSecretKey key)
		{
			using var context = new OfflineOpenPgpContext (password: _ => Passphrase);
			using var body = new TextPart ("plain") { Text = "A signed body." };
			using var message = new MimeMessage ();
			using var bytes = new MemoryStream ();

			message.From.Add (MailboxAddress.Parse (Address));
			message.Body = MultipartSigned.Create (context, key, DigestAlgorithm.Sha256, body);
			message.WriteTo (bytes);
			bytes.Position = 0;
			return MimeMessage.Load (bytes);
		}

		string ClearSigned ()
		{
			var generator = new PgpSignatureGenerator (PublicKeyAlgorithmTag.RsaGeneral, HashAlgorithmTag.Sha256);
			using var signature = new MemoryStream ();

			generator.InitSign (PgpSignature.CanonicalTextDocument, primary.PrivateKey);
			generator.Update (Encoding.UTF8.GetBytes ("First line\r\n\r\n-Dash and café"));
			using (var armor = new ArmoredOutputStream (signature, false))
				generator.Generate ().Encode (armor);

			return "-----BEGIN PGP SIGNED MESSAGE-----\nHash: SHA256\n\nFirst line \t\n\n- -Dash and café\n" +
				Encoding.ASCII.GetString (signature.ToArray ()).ReplaceLineEndings ("\n").TrimEnd ();
		}

		/// <summary>
		/// The signed plain alternative is the only authenticated representation, even inside a list wrapper.
		/// </summary>
		[TestCase (ContentEncoding.QuotedPrintable)]
		[TestCase (ContentEncoding.Base64)]
		public void ClearSignedAlternativeChecksTheDisplayedBytes (ContentEncoding transfer)
		{
			using var original = new MimeMessage ();
			using var stream = new MemoryStream ();
			var signed = new TextPart ("plain") { Text = ClearSigned (), ContentTransferEncoding = transfer };

			original.From.Add (MailboxAddress.Parse (Address));
			original.Body = new Multipart ("mixed") {
				new MultipartAlternative { signed, new TextPart ("html") { Text = "<b>Unrelated HTML</b>" } },
				new TextPart ("plain") { Text = "List footer" }
			};
			original.WriteTo (stream);
			stream.Position = 0;
			using var message = MimeMessage.Load (stream, MimeContentStorage.Source);
			using var block = InlineOpenPgp.Find (message, default)!;
			var unknown = block.ReadSigned (message, store, default);
			Assert.That (unknown.Text, Is.EqualTo ("First line\r\n\r\n-Dash and café"));
			Assert.That (unknown.Signatures.Single ().Body.Text, Does.StartWith ("Unknown signer"));

			var fingerprint = store.Import (Certificate ().GeneratePublicKeyRing ().GetEncoded ()).Single ();
			store.SetVerification (store.List ().Single (), KeyVerification.Verified);
			var result = block.ReadSigned (message, store, default);
			Assert.That (ReaderSignature.Banner (result.Signatures)?.Mark, Is.EqualTo (SignatureMark.Passed));
			Assert.That (ReaderSignature.Banner (result.Signatures)?.Text, Does.Contain ("inline text only"));
			Assert.That (result.Signatures.Single ().PrimaryFingerprint, Is.EqualTo (fingerprint));
			Assert.That (message.HtmlBody, Does.Contain ("Unrelated HTML"));
			Assert.That (message.TextBody, Does.StartWith ("-----BEGIN PGP SIGNED MESSAGE-----"));
		}

		/// <summary>
		/// A verified inline signer cannot authenticate a prefix or footer appended outside the block.
		/// </summary>
		[Test]
		public void UnsignedFooterPreventsAnUnqualifiedPassingBanner ()
		{
			store.Import (Certificate ().GeneratePublicKeyRing ().GetEncoded ());
			store.SetVerification (store.List ().Single (), KeyVerification.Verified);
			using var message = new MimeMessage ();
			message.From.Add (MailboxAddress.Parse (Address));
			message.Body = new TextPart ("plain") { Text = ClearSigned () + "\nUnsigned footer" };

			using var block = InlineOpenPgp.Find (message, default)!;
			var result = block.ReadSigned (message, store, default);
			var banner = ReaderSignature.Banner (result.Signatures);

			Assert.That (result.Signatures.Single ().Body.Mark, Is.EqualTo (SignatureMark.Passed));
			Assert.That (banner?.Mark, Is.EqualTo (SignatureMark.Warning));
			Assert.That (banner?.Text, Does.Contain ("unsigned"));
			Assert.That (result.After, Is.EqualTo ("Unsigned footer"));
		}

		/// <summary>
		/// Preserve unsigned text around a changed block without allowing a successful verification.
		/// </summary>
		[Test]
		public void InlineTamperingAndUnsignedTextRemainVisible ()
		{
			store.Import (Certificate ().GeneratePublicKeyRing ().GetEncoded ());
			using var message = new MimeMessage ();
			var body = new TextPart ("plain") { Text = "Before\n" + ClearSigned ().Replace ("First", "Altered") + "\nAfter" };
			message.Body = body;
			using var block = InlineOpenPgp.Find (message, default)!;
			var result = block.ReadSigned (message, store, default);

			Assert.That (result.Signatures.Single ().Body.Mark, Is.EqualTo (SignatureMark.Failed));
			Assert.That (result.Text, Does.StartWith ("Altered"));
			Assert.That ((result.Before.Trim (), result.After), Is.EqualTo (("Before", "After")));
			body.Text = "-----BEGIN PGP SIGNED MESSAGE-----\n\nReadable\n-----BEGIN PGP SIGNATURE-----\n\nbad\n-----END PGP SIGNATURE-----";
			using var damaged = InlineOpenPgp.Find (message, default)!;
			var malformed = damaged.ReadSigned (message, store, default);
			Assert.That (malformed.Text, Is.EqualTo ("Readable"));
			Assert.That (malformed.Signatures.Single ().Body.Mark, Is.EqualTo (SignatureMark.Warning));
		}

		/// <summary>
		/// A signed literal packet uses the same armor as encrypted data but requires no unlock.
		/// </summary>
		[Test]
		public void OpaqueSignedMessageUsesTheSignedPayloadWithoutUnlock ()
		{
			var bytes = Encoding.UTF8.GetBytes ("Signed literal café\n<b>Not HTML</b>");
			var signer = new PgpSignatureGenerator (PublicKeyAlgorithmTag.RsaGeneral, HashAlgorithmTag.Sha256);
			using var buffer = new MemoryStream ();
			using var message = new MimeMessage ();

			signer.InitSign (PgpSignature.BinaryDocument, primary.PrivateKey);
			using (var armor = new ArmoredOutputStream (buffer, false)) {
				signer.GenerateOnePassVersion (false).Encode (armor);
				var literal = new PgpLiteralDataGenerator ();

				using (var data = literal.Open (armor, PgpLiteralData.Binary, "", bytes.Length, DateTime.UtcNow))
					data.Write (bytes);

				signer.Update (bytes);
				signer.Generate ().Encode (armor);
			}

			store.Import (Certificate ().GeneratePublicKeyRing ().GetEncoded ());
			store.SetVerification (store.List ().Single (), KeyVerification.Verified);
			message.From.Add (MailboxAddress.Parse (Address));
			message.Body = new MultipartAlternative {
				new TextPart ("plain") { Text = Encoding.ASCII.GetString (buffer.ToArray ()).TrimEnd () },
				new TextPart ("html") { Text = "Unrelated HTML" }
			};

			using var block = InlineOpenPgp.Find (message, default)!;
			var result = block.ReadSigned (message, store, default);

			Assert.That (block.IsEncrypted, Is.False);
			Assert.That (result.Text, Is.EqualTo (Encoding.UTF8.GetString (bytes)));
			Assert.That (ReaderSignature.Banner (result.Signatures)?.Mark, Is.EqualTo (SignatureMark.Passed));
		}

		/// <summary>
		/// Damaged message armor cannot justify a passphrase prompt or a switch to unrelated HTML.
		/// </summary>
		[Test]
		public void DamagedMessageRemainsVisibleWithoutUnlock ()
		{
			const string armor = "-----BEGIN PGP MESSAGE-----\n\nbad\n-----END PGP MESSAGE-----";
			using var message = new MimeMessage ();

			message.Body = new MultipartAlternative {
				new TextPart ("plain") { Text = armor },
				new TextPart ("html") { Text = "Unrelated HTML" }
			};

			using var block = InlineOpenPgp.Find (message, default)!;
			var result = block.ReadSigned (message, store, default);

			Assert.That (block.IsEncrypted, Is.False);
			Assert.That (result.Text, Is.EqualTo (armor));
			Assert.That (ReaderSignature.Banner (result.Signatures)?.Mark, Is.EqualTo (SignatureMark.Warning));
		}

		/// <summary>
		/// An interrupted candidate and a neighboring block remain outside the selected signature's scope.
		/// </summary>
		[Test]
		public void RecoveredBlockDoesNotAuthenticateOtherBlocks ()
		{
			const string prefix = "-----BEGIN PGP MESSAGE-----\ninterrupted\n";
			var signed = ClearSigned ();
			using var message = new MimeMessage ();

			store.Import (Certificate ().GeneratePublicKeyRing ().GetEncoded ());
			message.Body = new TextPart ("plain") { Text = prefix + signed + "\n" + signed };

			using var block = InlineOpenPgp.Find (message, default)!;
			var result = block.ReadSigned (message, store, default);

			Assert.That (result.Before, Is.EqualTo (prefix));
			Assert.That (result.After, Is.EqualTo (signed));
			Assert.That (result.Signatures.Single ().Body.Mark, Is.EqualTo (SignatureMark.Passed));
			Assert.That (result.Signatures.Single ().HasUnsignedText, Is.True);
		}

		/// <summary>
		/// Signed files, unrelated siblings, quoted blocks and HTML cannot claim the reader's signature banner.
		/// </summary>
		[Test]
		public void IgnoresArmorOutsideThePrimaryPlainBody ()
		{
			using var message = new MimeMessage ();
			var armor = ClearSigned ();
			var part = new TextPart ("plain") { Text = armor };
			var mixed = new Multipart ("mixed") { new TextPart ("html") { Text = armor }, part };

			message.Body = mixed;
			Assert.That (InlineOpenPgp.Find (message, default), Is.Null);
			mixed.RemoveAt (0);
			part.IsAttachment = true;
			Assert.That (InlineOpenPgp.Find (message, default), Is.Null);
			part.IsAttachment = false;
			part.Text = "> " + armor.Replace ("\n", "\n> ");
			Assert.That (InlineOpenPgp.Find (message, default), Is.Null);
			part.Text = armor;
			Assert.Throws<OperationCanceledException> (() => InlineOpenPgp.Find (message, new CancellationToken (true)));
		}

		[Test]
		public void BannerHighlightsTheMostSeriousFindingAcrossSigners ()
		{
			var valid = new SignatureFinding (SignatureMark.Passed, "Valid signature.");
			var match = new SignatureFinding (SignatureMark.Passed, "Address matches.");
			var verified = new ReaderSignature (valid, "fingerprint", match, new SignatureFinding (SignatureMark.Passed, "Key verified."));
			var unverified = verified with { LocalVerification = new SignatureFinding (SignatureMark.Warning, "Key not verified.") };
			var distrusted = verified with { LocalVerification = new SignatureFinding (SignatureMark.Failed, "Key distrusted.") };
			var invalid = new ReaderSignature (SignatureMark.Failed, "Bad signature.");

			Assert.That (ReaderSignature.Banner ([]), Is.Null);
			Assert.That (ReaderSignature.Banner ([verified])?.Mark, Is.EqualTo (SignatureMark.Passed));
			Assert.That (ReaderSignature.Banner ([verified with { FromHeader = null }])?.Mark, Is.EqualTo (SignatureMark.Warning));
			Assert.That (ReaderSignature.Banner ([verified with { LocalVerification = null }])?.Mark, Is.EqualTo (SignatureMark.Warning));
			Assert.That (ReaderSignature.Banner ([verified with { FromHeader = new SignatureFinding (SignatureMark.Warning, "Mismatch.") }])?.Mark, Is.EqualTo (SignatureMark.Warning));
			Assert.That (ReaderSignature.Banner ([verified, unverified]), Is.EqualTo (new SignatureFinding (SignatureMark.Warning, "OpenPGP (2 signatures): Valid signature. Key not verified.")));
			Assert.That (ReaderSignature.Banner ([distrusted, unverified])?.Mark, Is.EqualTo (SignatureMark.Failed));
			Assert.That (ReaderSignature.Banner ([verified, invalid]), Is.EqualTo (new SignatureFinding (SignatureMark.Failed, "OpenPGP (2 signatures): Bad signature.")));
		}

		[Test]
		public void SigningSubkeyUsesLocalDecisionForItsPrimaryFingerprintAndSingleFrom ()
		{
			var certificate = Certificate ();
			var secret = certificate.GenerateSecretKeyRing ().GetSecretKey (subkey.KeyId);
			using var message = Signed (secret);

			var unknown = IncomingOpenPgpSignature.Check (message, store).Single ();
			Assert.That (unknown.Body.Mark, Is.EqualTo (SignatureMark.Warning));
			Assert.That (unknown.Body.Text, Does.StartWith ("Unknown signer"));
			Assert.That (unknown.LocalVerification, Is.Null);
			var fingerprint = store.Import (certificate.GeneratePublicKeyRing ().GetEncoded ()).Single ();
			var unverified = IncomingOpenPgpSignature.Check (message, store).Single ();
			Assert.That (unverified.Body.Mark, Is.EqualTo (SignatureMark.Passed));
			Assert.That (unverified.FromHeader?.Mark, Is.EqualTo (SignatureMark.Passed));
			Assert.That (unverified.LocalVerification?.Mark, Is.EqualTo (SignatureMark.Warning));
			var identity = store.List ().Single ();
			store.SetVerification (identity, KeyVerification.Verified);
			message.Sender = MailboxAddress.Parse ("different@example.invalid");
			var verified = IncomingOpenPgpSignature.Check (message, store).Single ();
			Assert.That (verified.Body.Mark, Is.EqualTo (SignatureMark.Passed));
			Assert.That (verified.FromHeader?.Mark, Is.EqualTo (SignatureMark.Passed));
			Assert.That (verified.FromHeader!.Text, Is.EqualTo ($"The signing key matches {Address} in the From header."));
			Assert.That (verified.LocalVerification?.Mark, Is.EqualTo (SignatureMark.Passed));
			Assert.That (verified.PrimaryFingerprint, Is.EqualTo (fingerprint));

			message.From.Add (MailboxAddress.Parse ("other@example.invalid"));
			var ambiguous = IncomingOpenPgpSignature.Check (message, store).Single ();
			Assert.That (ambiguous.FromHeader?.Mark, Is.EqualTo (SignatureMark.Warning));
			Assert.That (ambiguous.LocalVerification, Is.Null);
			message.From.Clear ();
			message.From.Add (MailboxAddress.Parse ("reader@example.invalid"));
			var different = IncomingOpenPgpSignature.Check (message, store).Single ();
			Assert.That (different.FromHeader?.Mark, Is.EqualTo (SignatureMark.Warning));
			Assert.That (different.LocalVerification?.Mark, Is.EqualTo (SignatureMark.Warning));
			message.From.Clear ();
			message.From.Add (MailboxAddress.Parse ("Reader@EXAMPLE.INVALID"));
			store.SetVerification (identity, KeyVerification.Distrusted);
			var distrusted = IncomingOpenPgpSignature.Check (message, store).Single ();
			Assert.That (distrusted.FromHeader?.Mark, Is.EqualTo (SignatureMark.Passed));
			Assert.That (distrusted.LocalVerification?.Mark, Is.EqualTo (SignatureMark.Failed));
			Assert.That (distrusted.LocalVerification!.Text, Does.Contain ("distrusted"));
		}

		[Test]
		public void SubkeyWithoutAuthenticBindingCannotInheritVerifiedPrimary ()
		{
			var cert = Certificate ();
			var ring = cert.GeneratePublicKeyRing ();
			var key = ring.GetPublicKey (subkey.KeyId);
			foreach (var binding in key.GetSignaturesOfType (PgpSignature.SubkeyBinding))
				key = PgpPublicKey.RemoveCertification (key, binding);

			store.Import (PgpPublicKeyRing.InsertPublicKey (ring, key).GetEncoded ());
			store.SetVerification (store.List ().Single (), KeyVerification.Verified);
			using var message = Signed (cert.GenerateSecretKeyRing ().GetSecretKey (subkey.KeyId));

			var result = IncomingOpenPgpSignature.Check (message, store).Single ();
			Assert.That (result.Body.Mark, Is.EqualTo (SignatureMark.Warning));
			Assert.That (result.Body.Text, Does.Contain ("not authenticated"));
			Assert.That (result.LocalVerification, Is.Null);
		}

		[TestCase (true)]
		[TestCase (false)]
		public void RevokedOrExpiredPrimaryDoesNotAuthenticateTheSender (bool expired)
		{
			var cert = Certificate (expired);
			var ring = cert.GeneratePublicKeyRing ();
			if (!expired) {
				var signer = new PgpSignatureGenerator (PublicKeyAlgorithmTag.RsaGeneral, HashAlgorithmTag.Sha256);
				signer.InitSign (PgpSignature.KeyRevocation, primary.PrivateKey);
				var revoked = PgpPublicKey.AddCertification (ring.GetPublicKey (), signer.GenerateCertification (ring.GetPublicKey ()));
				ring = PgpPublicKeyRing.InsertPublicKey (ring, revoked);
			}

			store.Import (ring.GetEncoded ());
			store.SetVerification (store.List ().Single (), KeyVerification.Verified);
			using var message = Signed (cert.GenerateSecretKeyRing ().GetSecretKey ());

			var result = IncomingOpenPgpSignature.Check (message, store).Single ();
			Assert.That (result.Body.Mark, Is.EqualTo (expired ? SignatureMark.Warning : SignatureMark.Failed));
			Assert.That (result.Body.Text, Does.Contain (expired ? "expired" : "revoked"));
			Assert.That (result.LocalVerification, Is.Null);
		}

		[Test]
		public void TamperedAndMalformedBodiesRemainReadableAndUnsignedSiblingsAreNotEndorsed ()
		{
			var cert = Certificate ();
			store.Import (cert.GeneratePublicKeyRing ().GetEncoded ());
			using var message = Signed (cert.GenerateSecretKeyRing ().GetSecretKey ());
			var signed = (MultipartSigned) message.Body!;
			var text = (TextPart) signed[0];
			var original = text.Text;

			message.Body = new Multipart ("mixed") { new TextPart ("plain") { Text = "Not signed" }, signed };
			Assert.That (IncomingOpenPgpSignature.Check (message, store), Is.Empty);
			Assert.That (message.TextBody, Is.EqualTo ("Not signed"));
			message.Body = signed;
			signed.Add (new TextPart ("plain") { Text = "Unsigned extra" });
			var malformed = IncomingOpenPgpSignature.Check (message, store).Single ();
			Assert.That (malformed.Body.Mark, Is.EqualTo (SignatureMark.Warning));
			Assert.That (malformed.LocalVerification, Is.Null);
			Assert.That (message.TextBody, Is.EqualTo (original));
			signed.RemoveAt (2);
			text.Text = "Altered.";
			var tampered = IncomingOpenPgpSignature.Check (message, store).Single ();
			Assert.That (tampered.Body.Mark, Is.EqualTo (SignatureMark.Failed));
			Assert.That (tampered.LocalVerification, Is.Null);
			Assert.That (message.TextBody, Is.EqualTo ("Altered."));
		}
	}
}
