// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Text;
using NUnit.Framework;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;

namespace DoodleMail.Storage.Tests {
	public class OpenPgpKeyStoreTests
	{
		const string Identity = "Test User <test@example.invalid>";
		DirectoryInfo directory = null!;
		OpenPgpKeyStore store = null!;

		[TestCase (Identity, "test@example.invalid", "Test User")]
		[TestCase ("test@example.invalid", "test@example.invalid", "")]
		[TestCase ("Build signing key", null, "Build signing key")]
		public void DisplayNameDoesNotRepeatTheMailbox (string id, string? mailbox, string expected)
		{
			var identity = new OpenPgpIdentity ("", id, mailbox, KeyVerification.Unverified, false);

			Assert.That (identity.DisplayName, Is.EqualTo (expected));
		}

		static PgpKeyPair Key (PublicKeyAlgorithmTag algorithm)
		{
			var generator = GeneratorUtilities.GetKeyPairGenerator ("RSA");
			generator.Init (new KeyGenerationParameters (new SecureRandom (), 2048));
			return new PgpKeyPair (algorithm, generator.GenerateKeyPair (), DateTime.UtcNow);
		}

		static PgpKeyRingGenerator Certificate (PgpKeyPair key, PgpSignatureSubpacketVector? hashed = null)
		{
			return new PgpKeyRingGenerator (PgpSignature.PositiveCertification, key, Identity, SymmetricKeyAlgorithmTag.Aes256,
				HashAlgorithmTag.Sha256, "fixture only".ToCharArray (), true, hashed, null, new SecureRandom ());
		}

		[SetUp]
		public void SetUp ()
		{
			directory = Directory.CreateTempSubdirectory ("doodlemail-pgp-");
			store = new OpenPgpKeyStore (directory.FullName);
		}

		[TearDown]
		public void TearDown () => directory.Delete (true);

		[TestCase (0)]
		[TestCase (172800)]
		public void ListsPrimaryKeyValidityFromCertificate (long seconds)
		{
			var pair = Key (PublicKeyAlgorithmTag.RsaSign);
			var packets = new PgpSignatureSubpacketGenerator ();
			if (seconds != 0)
				packets.SetKeyExpirationTime (false, seconds);
			var ring = Certificate (pair, packets.Generate ()).GeneratePublicKeyRing ();

			store.Import (ring.GetEncoded ());
			var identity = store.List ().Single ();
			var created = new PgpPublicKeyRing (ring.GetEncoded ()).GetPublicKey ().CreationTime;
			Assert.That (identity.ValidFrom, Is.EqualTo (created));
			Assert.That (identity.ValidUntil, Is.EqualTo (seconds == 0 ? (DateTime?) null : created.AddSeconds (seconds)));
		}

		[Test]
		public void OlderCertificateCannotRemoveRevocationIdentityOrSubkey ()
		{
			var pair = Key (PublicKeyAlgorithmTag.RsaSign);
			var generator = Certificate (pair);
			var old = generator.GeneratePublicKeyRing ();
			var fingerprint = store.Import (old.GetEncoded ()).Single ();
			store.SetVerification (store.List ().Single (), KeyVerification.Verified);

			generator.AddSubKey (Key (PublicKeyAlgorithmTag.RsaEncrypt), HashAlgorithmTag.Sha256);
			var updated = generator.GeneratePublicKeyRing ();
			var primary = updated.GetPublicKey ();
			var signer = new PgpSignatureGenerator (PublicKeyAlgorithmTag.RsaSign, HashAlgorithmTag.Sha256);
			signer.InitSign (PgpSignature.PositiveCertification, pair.PrivateKey);
			const string alias = "Other <alias@example.invalid>";
			primary = PgpPublicKey.AddCertification (primary, alias, signer.GenerateCertification (alias, primary));
			signer.InitSign (PgpSignature.KeyRevocation, pair.PrivateKey);
			primary = PgpPublicKey.AddCertification (primary, signer.GenerateCertification (primary));
			store.Import (PgpPublicKeyRing.InsertPublicKey (updated, primary).GetEncoded ());
			store.Import (old.GetEncoded ());

			var reopened = new OpenPgpKeyStore (directory.FullName);
			var ring = new PgpPublicKeyRing (reopened.Export (fingerprint, false));
			Assert.That (ring.GetPublicKey ().HasRevocation (), Is.True);
			Assert.That (ring.GetPublicKeys ().Count (), Is.EqualTo (2));
			Assert.That (ring.GetPublicKey ().GetSignaturesForId (alias).Count (), Is.EqualTo (1));
			Assert.That (reopened.List ().Single (i => i.UserId == Identity).Verification, Is.EqualTo (KeyVerification.Verified));
			Assert.That (reopened.List ().Single (i => i.UserId == alias).Verification, Is.EqualTo (KeyVerification.Unverified));
		}

		[Test]
		public void LocalDecisionsNeitherFollowReplacementKeysNorTravelWithArmoredExports ()
		{
			store.Import (Certificate (Key (PublicKeyAlgorithmTag.RsaSign)).GeneratePublicKeyRing ().GetEncoded ());
			var first = store.List ().Single ();
			store.SetVerification (first, KeyVerification.Distrusted);
			var replacement = store.Import (Certificate (Key (PublicKeyAlgorithmTag.RsaSign)).GeneratePublicKeyRing ().GetEncoded ()).Single ();

			Assert.That (store.List ().Single (i => i.Fingerprint == replacement).Verification, Is.EqualTo (KeyVerification.Unverified));
			var armored = store.Export (first.Fingerprint, true);
			Assert.That (Encoding.ASCII.GetString (armored), Does.StartWith ("-----BEGIN PGP PUBLIC KEY BLOCK-----"));
			var other = new OpenPgpKeyStore (Path.Combine (directory.FullName, "other"));
			Assert.That (() => other.Import (armored.Concat (armored).ToArray ()), Throws.TypeOf<InvalidDataException> ());
			Assert.That (other.Import (armored).Single (), Is.EqualTo (first.Fingerprint));
			Assert.That (other.List ().Single ().Verification, Is.EqualTo (KeyVerification.Unverified));
			store.SetVerification (first, KeyVerification.Unverified);
			Assert.That (store.List ().Single (i => i.Fingerprint == first.Fingerprint).Verification, Is.EqualTo (KeyVerification.Unverified));
		}

		[Test]
		public void MixedPublicAndSecretPacketsRollBackWholeImport ()
		{
			var generator = Certificate (Key (PublicKeyAlgorithmTag.RsaSign));
			var mixed = generator.GeneratePublicKeyRing ().GetEncoded ().Concat (generator.GenerateSecretKeyRing ().GetEncoded ()).ToArray ();

			Assert.That (() => store.Import (mixed), Throws.TypeOf<InvalidDataException> ());
			Assert.That (store.List (), Is.Empty);
		}

		string RunGpg (params string[] args)
		{
			var info = new ProcessStartInfo ("gpg") { WorkingDirectory = directory.FullName, RedirectStandardOutput = true, UseShellExecute = false };
			foreach (var arg in new[] { "--no-options", "--homedir", ".", "--batch" }.Concat (args))
				info.ArgumentList.Add (arg);
			using var process = Process.Start (info)!;
			var output = process.StandardOutput.ReadToEnd ();
			process.WaitForExit ();

			Assert.That (process.ExitCode, Is.Zero);
			return output;
		}

		[Test, Explicit ("Requires GnuPG on PATH.")]
		public void GnuPgRoundTripsExportedPublicCertificate ()
		{
			var fp = store.Import (Certificate (Key (PublicKeyAlgorithmTag.RsaSign)).GeneratePublicKeyRing ().GetEncoded ()).Single ();
			File.WriteAllBytes (Path.Combine (directory.FullName, "export.asc"), store.Export (fp, true));

			RunGpg ("--import", "export.asc");
			var output = RunGpg ("--with-colons", "--list-keys", fp);
			Assert.That (output, Does.Contain (":" + fp + ":"));
			Assert.That (output, Does.Contain (Identity));
			RunGpg ("--output", "returned.pgp", "--export", fp);
			var other = new OpenPgpKeyStore (Path.Combine (directory.FullName, "roundtrip"));
			Assert.That (other.Import (File.ReadAllBytes (Path.Combine (directory.FullName, "returned.pgp"))), Is.EqualTo (new[] { fp }));
			Assert.That (other.List ().Single ().UserId, Is.EqualTo (Identity));
		}
	}
}
