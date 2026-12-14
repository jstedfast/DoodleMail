// SPDX-License-Identifier: GPL-3.0-only

using MimeKit;
using MimeKit.Cryptography;
using NUnit.Framework;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;

namespace DoodleMail.Storage.Tests {
	public class OpenPgpEncryptionKeyTests
	{
		const string Identity = "Pat <pat@example.invalid>";
		static readonly MailboxAddress Pat = MailboxAddress.Parse (Identity);
		static readonly DateTime Created = DateTime.UtcNow.AddDays (-60);
		PgpKeyPair primary = null!, subkey = null!, other = null!;
		DirectoryInfo directory = null!;
		OpenPgpKeyStore store = null!;

		static PgpKeyPair Generate ()
		{
			var generator = GeneratorUtilities.GetKeyPairGenerator ("RSA");
			generator.Init (new KeyGenerationParameters (new SecureRandom (), 2048));
			return new PgpKeyPair (PublicKeyAlgorithmTag.RsaGeneral, generator.GenerateKeyPair (), Created);
		}

		[OneTimeSetUp]
		public void GenerateKeys ()
		{
			primary = Generate ();
			subkey = Generate ();
			other = Generate ();
		}

		[SetUp]
		public void SetUp ()
		{
			directory = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ()));
			store = new OpenPgpKeyStore (directory.FullName);
		}

		[TearDown]
		public void TearDown () => directory.Delete (true);

		static PgpSignatureSubpacketVector Packets (int flags, bool expired = false)
		{
			var packets = new PgpSignatureSubpacketGenerator ();

			packets.SetSignatureCreationTime (false, Created);
			packets.SetKeyFlags (false, flags);
			if (expired)
				packets.SetKeyExpirationTime (false, 60);

			return packets.Generate ();
		}

		static PgpKeyRingGenerator Certificate (PgpKeyPair primary, int flags = PgpKeyFlags.CanSign, bool expired = false)
		{
			return new PgpKeyRingGenerator (PgpSignature.PositiveCertification, primary, Identity, SymmetricKeyAlgorithmTag.Aes256,
				HashAlgorithmTag.Sha256, "fixture".ToCharArray (), true, Packets (flags, expired), null, new SecureRandom ());
		}

		PgpPublicKeyRing BoundRing (PgpKeyPair signer, bool expired = false, int flags = PgpKeyFlags.CanEncryptCommunications)
		{
			var generator = Certificate (signer);
			generator.AddSubKey (subkey, Packets (flags, expired), null, HashAlgorithmTag.Sha256);
			return new PgpPublicKeyRing (generator.GeneratePublicKeyRing ().GetEncoded ());
		}

		[Test]
		public void ThirdPartyCertificationDoesNotHideAnUnverifiedEncryptionKey ()
		{
			var ring = BoundRing (primary);
			var key = ring.GetPublicKey ();
			var generator = GeneratorUtilities.GetKeyPairGenerator ("ECDSA");
			generator.Init (new KeyGenerationParameters (new SecureRandom (), 256));
			var thirdParty = new PgpKeyPair (PublicKeyAlgorithmTag.ECDsa, generator.GenerateKeyPair (), DateTime.UtcNow);
			var signer = new PgpSignatureGenerator (PublicKeyAlgorithmTag.ECDsa, HashAlgorithmTag.Sha256);
			signer.InitSign (PgpSignature.PositiveCertification, thirdParty.PrivateKey);
			key = PgpPublicKey.AddCertification (key, Identity, signer.GenerateCertification (Identity, key));
			store.Import (PgpPublicKeyRing.InsertPublicKey (ring, key).GetEncoded ());

			var selected = store.ResolveEncryptionKey (Pat);
			Assert.That (selected?.Key.KeyId, Is.EqualTo (subkey.KeyId));
			Assert.That (selected!.Verified, Is.False);
		}

		[Test]
		public void AmbiguityRequiresAnExactPinAndDecisionsNeverFollowAnotherKey ()
		{
			string first = store.Import (BoundRing (primary).GetEncoded ()).Single ();
			var identity = store.List ().Single ();
			store.SetVerification (identity, KeyVerification.Verified);
			string second = store.Import (Certificate (other, PgpKeyFlags.CanEncryptCommunications).GeneratePublicKeyRing ().GetEncoded ()).Single ();

			Assert.That (store.ResolveEncryptionKey (Pat), Is.Null);
			var selected = store.ResolveEncryptionKey (Pat, first);
			Assert.That (selected!.Key.GetFingerprint (), Is.EqualTo (subkey.PublicKey.GetFingerprint ()));
			Assert.That (selected.Verified, Is.True);
			Assert.That (store.ResolveEncryptionKey (Pat, second)!.Verified, Is.False);
			Assert.That (store.ResolveEncryptionKey (Pat, second[^16..]), Is.Null);
			store.SetVerification (identity, KeyVerification.Distrusted);
			Assert.That (store.ResolveEncryptionKey (Pat, out bool distrusted, first), Is.Null);
			Assert.That (distrusted, Is.True);
			Assert.That (store.ResolveEncryptionKey (Pat, out distrusted)!.Fingerprint, Is.EqualTo (second));
			Assert.That (distrusted, Is.False);
			Assert.That (store.ResolveEncryptionKey (MailboxAddress.Parse ("other@example.invalid"), out distrusted), Is.Null);
			Assert.That (distrusted, Is.False);
		}

		[TestCase ("sign-only")]
		[TestCase ("storage-only")]
		[TestCase ("expired subkey")]
		[TestCase ("expired primary")]
		[TestCase ("revoked primary")]
		[TestCase ("revoked subkey")]
		[TestCase ("unbound subkey")]
		[TestCase ("uncertified mailbox")]
		public void UnusableCertificateIsNeverSelectedEvenWhenLocallyVerified (string defect)
		{
			var ring = BoundRing (primary, defect == "expired subkey", defect switch {
				"sign-only" => PgpKeyFlags.CanSign,
				"storage-only" => PgpKeyFlags.CanEncryptStorage,
				_ => PgpKeyFlags.CanEncryptCommunications
			});
			var key = ring.GetPublicKey ();
			var encryption = ring.GetPublicKeys ().Last ();
			var signer = new PgpSignatureGenerator (PublicKeyAlgorithmTag.RsaGeneral, HashAlgorithmTag.Sha256);

			switch (defect) {
			case "expired primary":
				ring = PgpPublicKeyRing.InsertPublicKey (ring, Certificate (primary, expired: true).GeneratePublicKeyRing ().GetPublicKey ());
				break;
			case "revoked primary":
				signer.InitSign (PgpSignature.KeyRevocation, primary.PrivateKey);
				ring = PgpPublicKeyRing.InsertPublicKey (ring, PgpPublicKey.AddCertification (key, signer.GenerateCertification (key)));
				break;
			case "revoked subkey":
				signer.InitSign (PgpSignature.SubkeyRevocation, primary.PrivateKey);
				ring = PgpPublicKeyRing.InsertPublicKey (ring, PgpPublicKey.AddCertification (encryption, signer.GenerateCertification (key, encryption)));
				break;
			case "unbound subkey":
				ring = PgpPublicKeyRing.InsertPublicKey (ring, BoundRing (other).GetPublicKeys ().Last ());
				break;
			case "uncertified mailbox":
				signer.InitSign (PgpSignature.PositiveCertification, other.PrivateKey);
				key = PgpPublicKey.RemoveCertification (key, Identity);
				key = PgpPublicKey.AddCertification (key, Identity, signer.GenerateCertification (Identity, key));
				ring = PgpPublicKeyRing.InsertPublicKey (ring, key);
				break;
			}

			string fp = store.Import (ring.GetEncoded ()).Single ();
			store.SetVerification (store.List ().Single (), KeyVerification.Verified);
			Assert.That (store.ResolveEncryptionKey (Pat, fp), Is.Null);
		}

		[Test]
		public void SenderCannotSelectAPublicOnlySubkeyAddedAfterPrivateImport ()
		{
			var account = Guid.NewGuid ();
			var generator = Certificate (primary);
			string fingerprint = store.ImportPersonalKey (account, Pat.Address, generator.GenerateSecretKeyRing ().GetEncoded (),
				"fixture".ToCharArray (), bytes => bytes.ToArray ());
			generator.AddSubKey (subkey, Packets (PgpKeyFlags.CanEncryptCommunications), null, HashAlgorithmTag.Sha256);
			store.Import (generator.GeneratePublicKeyRing ().GetEncoded ());

			Assert.That (store.ResolveEncryptionKey (Pat, fingerprint)!.Key.KeyId, Is.EqualTo (subkey.KeyId));
			Assert.That (store.ResolvePersonalEncryptionKey (account, Pat, fingerprint, bytes => bytes.ToArray ()), Is.Null);

			var restored = new OpenPgpKeyStore (Path.Combine (directory.FullName, "complete"));
			restored.ImportPersonalKey (account, Pat.Address, generator.GenerateSecretKeyRing ().GetEncoded (), "fixture".ToCharArray (), bytes => bytes.ToArray ());
			Assert.That (restored.ResolvePersonalEncryptionKey (account, Pat, fingerprint, bytes => bytes.ToArray ())!.Key.KeyId, Is.EqualTo (subkey.KeyId));
			Assert.That (restored.ResolvePersonalEncryptionKey (Guid.NewGuid (), Pat, fingerprint, _ => throw new AssertionException ("Unexpected unprotect")), Is.Null);
		}

		void Advertise (Guid account, PgpPublicKeyRing ring, DateTimeOffset date)
		{
			var data = AutocryptKey.Export (ring, Identity, subkey.PublicKey.GetFingerprint (), DateTimeOffset.UtcNow);
			using var message = new MimeMessage ();
			message.From.Add (Pat);
			message.Date = date;
			message.Headers.Add (new Autocrypt (Pat.Address, data, AutocryptPreference.Mutual).ToHeader ());
			store.ObserveAutocrypt (account, message, date);
		}

		[Test]
		public void DirectRecommendationIsScopedToTheAccountAndCannotReplaceVerifiedOrRevokedKeys ()
		{
			var account = Guid.NewGuid ();
			var advertised = BoundRing (other);
			var date = DateTimeOffset.UtcNow.AddDays (-38);
			Advertise (account, advertised, date);

			var selected = store.ResolveEncryptionKey (Pat, accountId: account);
			Assert.That (selected, Is.Not.Null);
			Assert.That (selected!.Verified, Is.False);
			Assert.That (selected.PrefersEncryption, Is.True);
			Assert.That (store.ResolveEncryptionKey (Pat, accountId: Guid.NewGuid ()), Is.Null);

			using var newer = new MimeMessage { Date = date.AddDays (37) };
			newer.From.Add (Pat);
			store.ObserveAutocrypt (account, newer, newer.Date);
			Assert.That (store.ResolveEncryptionKey (Pat, accountId: account)!.PrefersEncryption, Is.False);

			store.Import (BoundRing (primary).GetEncoded ());
			store.SetVerification (store.List ().Single (), KeyVerification.Verified);
			Assert.That (store.ResolveEncryptionKey (Pat, accountId: account), Is.Null);

			store.SetVerification (store.List ().Single (), KeyVerification.Unverified);
			var signer = new PgpSignatureGenerator (PublicKeyAlgorithmTag.RsaGeneral, HashAlgorithmTag.Sha256);
			var key = advertised.GetPublicKey ();
			signer.InitSign (PgpSignature.KeyRevocation, other.PrivateKey);
			store.Import (PgpPublicKeyRing.InsertPublicKey (advertised, PgpPublicKey.AddCertification (key, signer.GenerateCertification (key))).GetEncoded ());
			Assert.That (store.ResolveEncryptionKey (Pat, selected.Fingerprint, account), Is.Null);
		}
	}
}
