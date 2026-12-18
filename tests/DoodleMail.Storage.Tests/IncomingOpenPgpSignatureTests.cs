// SPDX-License-Identifier: GPL-3.0-only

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
