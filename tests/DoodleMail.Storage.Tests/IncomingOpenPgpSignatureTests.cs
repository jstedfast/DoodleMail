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
		public void SigningSubkeyUsesLocalDecisionForItsPrimaryFingerprintAndSingleFrom ()
		{
			var certificate = Certificate ();
			var secret = certificate.GenerateSecretKeyRing ().GetSecretKey (subkey.KeyId);
			using var message = Signed (secret);

			Assert.That (IncomingOpenPgpSignature.Check (message, store), Does.StartWith ("Unknown signer"));
			var fingerprint = store.Import (certificate.GeneratePublicKeyRing ().GetEncoded ()).Single ();
			Assert.That (IncomingOpenPgpSignature.Check (message, store), Does.Contain ("not verified"));
			var identity = store.List ().Single ();
			store.SetVerification (identity, KeyVerification.Verified);
			Assert.That (IncomingOpenPgpSignature.Check (message, store), Does.Contain ("verified From mailbox").And.Contain (fingerprint));

			message.From.Add (MailboxAddress.Parse ("other@example.invalid"));
			Assert.That (IncomingOpenPgpSignature.Check (message, store), Does.Contain ("not verified"));
			message.From.Clear ();
			message.From.Add (MailboxAddress.Parse ("reader@example.invalid"));
			Assert.That (IncomingOpenPgpSignature.Check (message, store), Does.Contain ("not verified"));
			message.From.Clear ();
			message.From.Add (MailboxAddress.Parse ("Reader@EXAMPLE.INVALID"));
			store.SetVerification (identity, KeyVerification.Distrusted);
			Assert.That (IncomingOpenPgpSignature.Check (message, store), Does.Contain ("distrusted"));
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

			Assert.That (IncomingOpenPgpSignature.Check (message, store), Does.Contain ("not authenticated").And.Not.Contain ("verified From"));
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

			Assert.That (IncomingOpenPgpSignature.Check (message, store), Does.Contain (expired ? "expired" : "revoked").And.Not.Contain ("verified From"));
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
			Assert.That (IncomingOpenPgpSignature.Check (message, store), Is.Null);
			Assert.That (message.TextBody, Is.EqualTo ("Not signed"));
			message.Body = signed;
			signed.Add (new TextPart ("plain") { Text = "Unsigned extra" });
			Assert.That (IncomingOpenPgpSignature.Check (message, store), Does.StartWith ("Cannot verify"));
			Assert.That (message.TextBody, Is.EqualTo (original));
			signed.RemoveAt (2);
			text.Text = "Altered.";
			Assert.That (IncomingOpenPgpSignature.Check (message, store), Does.StartWith ("Bad signature"));
			Assert.That (message.TextBody, Is.EqualTo ("Altered."));
		}
	}
}
