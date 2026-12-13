// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using DoodleMail.Desktop;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Text;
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

		[Test]
		public void KeyserverListsDistinctKeysForTheSameMailbox ()
		{
			var a = new string ('A', 40);
			var b = new string ('B', 40);
			var matches = KeyserverLookup.ParseIndex ($"info:1:2\npub:{a}:1:3072:1::\nuid:Test%3A User <test@example.invalid>:::\nuid:Alias:::\npub:{b}:1:2048:1::\nuid:test@example.invalid:::");

			Assert.That (matches, Is.EqualTo (new[] { new KeyserverMatch (a, "Test: User <test@example.invalid>; Alias"), new KeyserverMatch (b, "test@example.invalid") }));
		}

		[Test]
		public void DomainDirectoryUsesMailboxLocatorAndReturnsOnlyMatchingCertificates ()
		{
			Assert.That (KeyserverLookup.DomainUri ("wk@gnupg.org", true).AbsoluteUri, Is.EqualTo (
				"https://openpgpkey.gnupg.org/.well-known/openpgpkey/gnupg.org/hu/nq6t9teux7edsnwdksswydu4o9i5es3f?l=wk"));
			Assert.That (KeyserverLookup.IsDomainQuery ("a name"), Is.False);
			var ring = Certificate (Key (PublicKeyAlgorithmTag.RsaSign)).GeneratePublicKeyRing ();
			var bytes = ring.GetEncoded ();
			Assert.That (KeyserverLookup.DomainMatches (bytes, "other@example.invalid"), Is.Empty);
			var match = KeyserverLookup.DomainMatches (bytes, "test@example.invalid").Single ();
			Assert.That (store.Import (match.Certificate!), Is.EqualTo (new[] { match.Fingerprint }));
			Assert.That (match.Identities, Is.EqualTo (Identity));
		}

		[Test]
		public void DirectoryLookupRequiresMatchingPrimaryFingerprintOrMailbox ()
		{
			var ring = Certificate (Key (PublicKeyAlgorithmTag.RsaSign)).GeneratePublicKeyRing ();
			var bytes = ring.GetEncoded ();
			var fingerprint = Convert.ToHexString (ring.GetPublicKey ().GetFingerprint ());

			Assert.That (KeyserverLookup.DirectoryMatch (bytes, null, "test@example.invalid").Fingerprint, Is.EqualTo (fingerprint));
			Assert.That (KeyserverLookup.DirectoryMatch (bytes, fingerprint, fingerprint).Certificate, Is.EqualTo (bytes));
			Assert.That (() => KeyserverLookup.DirectoryMatch (bytes, null, "other@example.invalid"), Throws.TypeOf<InvalidDataException> ());
			Assert.That (() => KeyserverLookup.DirectoryMatch (bytes, new string ('0', 40), ""), Throws.TypeOf<InvalidDataException> ());
		}

		sealed class PublicationServer : HttpMessageHandler
		{
			internal readonly List<string> Paths = [];
			internal readonly List<JsonElement> Payloads = [];

			protected override async Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken token)
			{
				Paths.Add (request.RequestUri!.AbsolutePath);
				Payloads.Add (await request.Content!.ReadFromJsonAsync<JsonElement> (token));
				var bytes = Convert.FromBase64String (Payloads[0].GetProperty ("keytext").GetString ()!);
				var fp = Convert.ToHexString (new PgpPublicKeyRing (bytes).GetPublicKey ().GetFingerprint ());
				return new HttpResponseMessage (HttpStatusCode.OK) {
					Content = JsonContent.Create (new { key_fpr = fp, token = "test-token", status = new Dictionary<string, string> {
						["test@example.invalid"] = Paths.Count == 1 ? "unpublished" : "pending"
					} })
				};
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task PublicationRequestsEmailOnlyOnOptIn (bool optIn)
		{
			var ring = Certificate (Key (PublicKeyAlgorithmTag.RsaSign)).GeneratePublicKeyRing ();
			using var server = new PublicationServer ();
			using var client = new HttpClient (server);

			var result = await KeyserverLookup.PublishAsync (ring, optIn ? ["test@example.invalid"] : [], client);
			Assert.That (server.Paths, Is.EqualTo (optIn ? new[] { "/vks/v1/upload", "/vks/v1/request-verify" } : new[] { "/vks/v1/upload" }));
			if (optIn) {
				Assert.That (server.Payloads[1].GetProperty ("addresses").EnumerateArray ().Single ().GetString (), Is.EqualTo ("test@example.invalid"));
				Assert.That (result, Does.Contain ("verification pending"));
			}
		}

		[Test]
		public void KeyserverDownloadMustMatchSelectedFingerprint ()
		{
			var key = Certificate (Key (PublicKeyAlgorithmTag.RsaSign)).GeneratePublicKeyRing ();
			var fingerprint = Convert.ToHexString (key.GetPublicKey ().GetFingerprint ());
			var bytes = key.GetEncoded ();

			Assert.That (() => KeyserverLookup.SelectedCertificate (bytes, new string ('0', 40)), Throws.TypeOf<InvalidDataException> ());
			Assert.That (() => KeyserverLookup.SelectedCertificate ([..bytes, ..bytes], fingerprint), Throws.TypeOf<InvalidDataException> ());
			Assert.That (store.Import (KeyserverLookup.SelectedCertificate (bytes, fingerprint)), Is.EqualTo (new[] { fingerprint }));
			Assert.That (store.List ().Single ().Verification, Is.EqualTo (KeyVerification.Unverified));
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

		string RunGpg (params string[] args) => RunGpgWithInput (null, args);

		string RunGpgWithInput (string? input, params string[] args)
		{
			var info = new ProcessStartInfo ("gpg") { WorkingDirectory = directory.FullName, RedirectStandardOutput = true,
				RedirectStandardInput = input != null, UseShellExecute = false };
			if (input != null)
				info.StandardInputEncoding = new UTF8Encoding (false);
			foreach (var arg in new[] { "--no-options", "--homedir", ".", "--batch" }.Concat (args))
				info.ArgumentList.Add (arg);
			using var process = Process.Start (info)!;
			if (input != null) {
				process.StandardInput.Write (input + "\n");
				process.StandardInput.Close ();
			}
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

		// Represents a separate OS user per instance: only the protector that issued a handle can open it.
		sealed class ProfileProtection
		{
			readonly Dictionary<Guid, byte[]> vault = new Dictionary<Guid, byte[]> ();

			public byte[] Protect (byte[] bytes)
			{
				var id = Guid.NewGuid ();
				vault.Add (id, bytes.ToArray ());
				return id.ToByteArray ();
			}

			public byte[] Unprotect (byte[] handle) => vault[new Guid (handle)].ToArray ();
		}

		static byte[] EncryptNote (PgpPublicKey key, byte[] note)
		{
			using var packets = new MemoryStream ();
			using var output = new MemoryStream ();
			var generator = new PgpEncryptedDataGenerator (SymmetricKeyAlgorithmTag.Aes256, true, new SecureRandom ());
			using (var literal = new PgpLiteralDataGenerator ().Open (packets, PgpLiteralData.Binary, "note", note.Length, DateTime.UtcNow))
				literal.Write (note);

			generator.AddMethod (key);
			using (var cipher = generator.Open (output, packets.Length))
				cipher.Write (packets.ToArray ());
			return output.ToArray ();
		}

		ComposerMessage PrepareSignedComposition (out PgpSecretKey signer, out string fingerprint)
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Pop3, "test@example.invalid", "example.invalid", 995);
			var profile = new ProfileProtection ();
			var ring = Certificate (Key (PublicKeyAlgorithmTag.RsaSign)).GenerateSecretKeyRing ();
			fingerprint = store.ImportPersonalKey (account.Id, account.Login, ring.GetEncoded (), "fixture only".ToCharArray (), profile.Protect);
			signer = store.GetPersonalSigningKey (account.Id, account.Login, fingerprint, profile.Unprotect);
			var file = Path.Combine (directory.FullName, "small.txt");
			File.WriteAllText (file, "Attached text.");

			return new ComposerMessage (account, "recipient@example.invalid", "", "", "Signed message", "Plain alternative", TextFormat.Html,
				[ComposerAttachment.FromFile (file)], null) { SignWithOpenPgp = true, Html = "<b>Rich alternative</b>" };
		}

		[Test]
		public void DraftDoesNotUnlockAndFailedSigningCannotQueue ()
		{
			var message = PrepareSignedComposition (out var key, out var fingerprint);
			using var local = new LocalStore (directory.FullName);
			using var bytes = new MemoryStream ();
			message.WriteTo (bytes, true, default);
			bytes.Position = 0;
			using var draft = MimeMessage.Load (bytes);

			Assert.That (draft.Headers[ComposerMessage.SigningDraftHeader], Is.EqualTo ("openpgp"));
			Assert.Throws<InvalidOperationException> (() => message.Save (local, false, directory.FullName, default));
			Assert.Throws<InvalidOperationException> (() => message.Save (local, false, directory.FullName, default,
				pgpSigner: (body, token) => ComposerMessage.SignOpenPgp (body, key, "wrong passphrase".ToCharArray (), token)));
			Assert.That (local.ReadPage (mailbox: LocalMailbox.Outbox), Is.Empty);

			Assert.Throws<InvalidDataException> (() => store.GetPersonalSigningKey (message.Account!.Id, "other@example.invalid",
				fingerprint, _ => throw new AssertionException ("A key for another mailbox was unwrapped.")));
			store.SetVerification (store.List ().Single (), KeyVerification.Distrusted);
			Assert.Throws<InvalidDataException> (() => store.GetPersonalSigningKey (message.Account!.Id, message.Account.Login,
				fingerprint, _ => throw new AssertionException ("A distrusted key was unwrapped.")));
		}

		[Test, Explicit ("Requires GnuPG on PATH.")]
		public void GnuPgVerifiesTheQueuedBodyAndAttachment ()
		{
			var composer = PrepareSignedComposition (out var key, out var fingerprint);
			using var local = new LocalStore (directory.FullName);
			var queued = composer.Save (local, false, directory.FullName, default, DateTimeOffset.UtcNow.AddHours (1),
				pgpSigner: (body, token) => ComposerMessage.SignOpenPgp (body, key, "fixture only".ToCharArray (), token));
			using var stream = local.Outbox.OpenMessage (queued.Uid);
			using var message = MimeMessage.Load (stream);
			var signed = (MultipartSigned) message.Body!;
			var format = FormatOptions.Default.Clone ();
			format.NewLineFormat = NewLineFormat.Dos;

			Assert.That (message.Headers.Contains (ComposerMessage.SigningDraftHeader), Is.False);
			Assert.That (((Multipart) signed[0])[0], Is.TypeOf<MultipartAlternative> ());
			Assert.That (((MimePart) ((Multipart) signed[0])[1]).FileName, Is.EqualTo ("small.txt"));
			using (var entity = File.Create (Path.Combine (directory.FullName, "body.mime")))
				signed[0].WriteTo (format, entity);
			using (var signature = File.Create (Path.Combine (directory.FullName, "signature.asc")))
				((MimePart) signed[1]).Content!.DecodeTo (signature);

			File.WriteAllBytes (Path.Combine (directory.FullName, "public.asc"), store.Export (fingerprint, true));
			RunGpg ("--no-autostart", "--import", "public.asc");
			var status = RunGpg ("--no-autostart", "--status-fd", "1", "--verify", "signature.asc", "body.mime");
			Assert.That (status, Does.Contain ("[GNUPG:] VALIDSIG " + fingerprint));
		}

		[Test, Explicit ("Requires GnuPG and gpgconf on PATH.")]
		public void ReaderVerifiesAnIndependentGnuPgSignature ()
		{
			const string entity = "Content-Type: text/plain; charset=utf-8\r\n\r\nA signed body.";
			File.WriteAllText (Path.Combine (directory.FullName, "body.mime"), entity);
			try {
				RunGpgWithInput ("fixture", "--pinentry-mode", "loopback", "--passphrase-fd", "0", "--quick-generate-key", Identity, "rsa2048", "sign", "1d");
				RunGpgWithInput ("fixture", "--pinentry-mode", "loopback", "--passphrase-fd", "0", "--armor", "--output", "signature.asc", "--detach-sign", "body.mime");
				RunGpg ("--output", "public.pgp", "--export", "test@example.invalid");
				var fp = store.Import (File.ReadAllBytes (Path.Combine (directory.FullName, "public.pgp"))).Single ();
				store.SetVerification (store.List ().Single (), KeyVerification.Verified);
				var wire = $"From: {Identity}\r\nMIME-Version: 1.0\r\nContent-Type: multipart/signed; boundary=example; " +
					"protocol=\"application/pgp-signature\"; micalg=pgp-sha256\r\n\r\n--example\r\n" + entity +
					"\r\n--example\r\nContent-Type: application/pgp-signature\r\n\r\n" +
					File.ReadAllText (Path.Combine (directory.FullName, "signature.asc")) + "\r\n--example--\r\n";

				CryptographyModule.Initialize ();
				using var stream = new MemoryStream (Encoding.ASCII.GetBytes (wire));
				using var received = MimeMessage.Load (stream);
				var status = IncomingOpenPgpSignature.Check (received, store);
				Assert.That (status, Does.Contain (fp));
				Assert.That (status, Does.Contain ("verified").IgnoreCase);
			} finally {
				StopTestGpgAgent ();
			}
		}

		void StopTestGpgAgent ()
		{
			var info = new ProcessStartInfo ("gpgconf") { WorkingDirectory = directory.FullName, UseShellExecute = false };
			foreach (string arg in new[] { "--homedir", ".", "--kill", "gpg-agent" })
				info.ArgumentList.Add (arg);
			using var process = Process.Start (info)!;
			process.WaitForExit ();
		}

		[Test]
		public void FreshProfileRestoresPortableBackupAndDecryptsOriginalMessage ()
		{
			var account = Guid.NewGuid ();
			var passphrase = "fixture-only passphrase \u00e9".ToCharArray ();
			var first = new ProfileProtection ();
			var fp = store.GeneratePersonalKey (account, "Test User", "test@example.invalid", passphrase, DateTime.UtcNow.AddYears (1), first.Protect);
			var certificate = new PgpPublicKeyRing (store.Export (fp, false));
			var key = certificate.GetPublicKeys ().Single (k => !k.IsMasterKey && k.IsEncryptionKey);
			var note = "A recovery test message"u8.ToArray ();
			var encrypted = EncryptNote (key, note);
			Assert.That (store.GetPreferredFingerprint (account), Is.EqualTo (fp));
			Assert.That (store.List ().Single ().HasSecretKey, Is.True);
			Assert.That (store.List ().Single ().Verification, Is.EqualTo (KeyVerification.Verified));
			Assert.That (certificate.GetValidSeconds (key), Is.GreaterThan (0));

			var backup = store.BackupPersonalKey (fp, first.Unprotect);
			Assert.That (Encoding.ASCII.GetString (backup), Does.StartWith ("-----BEGIN PGP PRIVATE KEY BLOCK-----"));
			var restoredAccount = Guid.NewGuid ();
			var second = new ProfileProtection ();
			var fresh = new OpenPgpKeyStore (Path.Combine (directory.FullName, "recovered"));
			Assert.That (() => fresh.ImportPersonalKey (restoredAccount, "test@example.invalid", backup, "incorrect".ToCharArray (), second.Protect), Throws.InstanceOf<PgpException> ());
			Assert.That (fresh.List (), Is.Empty);
			Assert.That (fresh.GetPreferredFingerprint (restoredAccount), Is.Null);
			Assert.That (fresh.ImportPersonalKey (restoredAccount, "test@example.invalid", backup, passphrase, second.Protect), Is.EqualTo (fp));
			Assert.That (fresh.List ().Single ().Verification, Is.EqualTo (KeyVerification.Unverified));
			Assert.That (fresh.GetPreferredFingerprint (restoredAccount), Is.EqualTo (fp));
			Assert.That (fresh.GetPreferredFingerprint (account), Is.Null);

			using var armored = new MemoryStream (fresh.BackupPersonalKey (fp, second.Unprotect));
			using var binary = PgpUtilities.GetDecoderStream (armored);
			var secret = new PgpSecretKeyRing (binary).GetSecretKey (key.GetFingerprint ());
			Assert.That (secret.KeyEncryptionAlgorithm, Is.Not.EqualTo (SymmetricKeyAlgorithmTag.Null));
			var message = (PgpEncryptedDataList) new PgpObjectFactory (encrypted).NextPgpObject ();
			var recipient = (PgpPublicKeyEncryptedData) message[0];
			using var plain = recipient.GetDataStream (secret.ExtractPrivateKeyUtf8 (passphrase));
			var literal = (PgpLiteralData) new PgpObjectFactory (plain).NextPgpObject ();
			using var recovered = new MemoryStream ();
			literal.GetInputStream ().CopyTo (recovered);
			Assert.That (recovered.ToArray (), Is.EqualTo (note));
			Assert.That (recipient.Verify (), Is.True);

			var another = Guid.NewGuid ();
			Assert.That (() => fresh.SetPreferredFingerprint (another, "other@example.invalid", fp), Throws.TypeOf<InvalidDataException> ());
			Assert.That (fresh.GetPreferredFingerprint (another), Is.Null);
			fresh.SetPreferredFingerprint (another, "test@example.invalid", fp);
			Assert.That (fresh.GetPreferredFingerprint (another), Is.EqualTo (fp));
		}

		[Test]
		public void ProtectionFailureLeavesVersionOnePublicIdentityIntact ()
		{
			var generator = Certificate (Key (PublicKeyAlgorithmTag.RsaSign));
			generator.AddSubKey (Key (PublicKeyAlgorithmTag.RsaEncrypt), HashAlgorithmTag.Sha256);
			var publicRing = generator.GeneratePublicKeyRing ();
			var fp = Convert.ToHexString (publicRing.GetPublicKey ().GetFingerprint ());
			using (var db = new SqliteConnection ($"Data Source={Path.Combine (directory.FullName, "openpgp.db")};Pooling=False")) {
				db.Open ();
				using var cmd = db.CreateCommand ();
				cmd.CommandText = """
					CREATE TABLE certificates (fingerprint TEXT PRIMARY KEY NOT NULL, packets BLOB NOT NULL);
					CREATE TABLE verification (fingerprint TEXT NOT NULL REFERENCES certificates, mailbox TEXT NOT NULL,
						decision INTEGER NOT NULL CHECK(decision IN (1,2)), decided_utc INTEGER NOT NULL, PRIMARY KEY(fingerprint,mailbox));
					INSERT INTO certificates VALUES ($fp,$key);
					INSERT INTO verification VALUES ($fp,'test@example.invalid',1,unixepoch());
					PRAGMA user_version=1;
					""";
				cmd.Parameters.AddWithValue ("$fp", fp);
				cmd.Parameters.AddWithValue ("$key", publicRing.GetEncoded ());
				cmd.ExecuteNonQuery ();
			}

			var account = Guid.NewGuid ();
			Assert.That (() => store.ImportPersonalKey (account, "test@example.invalid", generator.GenerateSecretKeyRing ().GetEncoded (),
				"fixture only".ToCharArray (), _ => throw new CryptographicException ("Protection unavailable")), Throws.TypeOf<CryptographicException> ());
			var preserved = store.List ().Single ();
			Assert.That (preserved.Verification, Is.EqualTo (KeyVerification.Verified));
			Assert.That (preserved.HasSecretKey, Is.False);
			Assert.That (store.GetPreferredFingerprint (account), Is.Null);
		}

		[Test, Explicit ("Requires GnuPG and gpgconf on PATH.")]
		public void GnuPgDecryptsWithTheBackupAndExportsARestorableSecretKey ()
		{
			const string passphrase = "isolated recovery test passphrase";
			var profile = new ProfileProtection ();
			var fp = store.GeneratePersonalKey (Guid.NewGuid (), "Test User", "test@example.invalid", passphrase.ToCharArray (),
				null, profile.Protect);
			var publicRing = new PgpPublicKeyRing (store.Export (fp, false));
			var recipient = publicRing.GetPublicKeys ().Single (k => !k.IsMasterKey && k.IsEncryptionKey);
			var note = "cross-client recovery"u8.ToArray ();
			File.WriteAllBytes (Path.Combine (directory.FullName, "note.pgp"), EncryptNote (recipient, note));
			File.WriteAllBytes (Path.Combine (directory.FullName, "backup.asc"), store.BackupPersonalKey (fp, profile.Unprotect));

			try {
				RunGpgWithInput (passphrase, "--pinentry-mode", "loopback", "--passphrase-fd", "0", "--import", "backup.asc");
				RunGpgWithInput (passphrase, "--pinentry-mode", "loopback", "--passphrase-fd", "0", "--output", "note.txt", "--decrypt", "note.pgp");
				Assert.That (File.ReadAllBytes (Path.Combine (directory.FullName, "note.txt")), Is.EqualTo (note));
				RunGpgWithInput (passphrase, "--pinentry-mode", "loopback", "--passphrase-fd", "0", "--output", "returned.gpg", "--export-secret-keys", fp);

				var restored = new OpenPgpKeyStore (Path.Combine (directory.FullName, "restored"));
				var exported = File.ReadAllBytes (Path.Combine (directory.FullName, "returned.gpg"));
				Assert.That (restored.ImportPersonalKey (Guid.NewGuid (), "test@example.invalid", exported, passphrase.ToCharArray (), profile.Protect), Is.EqualTo (fp));
			} finally {
				StopTestGpgAgent ();
			}
		}
	}
}
