// SPDX-License-Identifier: GPL-3.0-only

using MimeKit;
using MimeKit.Cryptography;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	public class AutocryptPeerTests
	{
		static readonly MailboxAddress sender = new MailboxAddress ("Sender", "sender@example.org");
		static readonly Guid account = Guid.NewGuid ();
		static readonly DateTimeOffset receipt = DateTimeOffset.FromUnixTimeSeconds (1700000000);
		DirectoryInfo directory = null!;
		OpenPgpKeyStore store = null!;

		[SetUp]
		public void SetUp ()
		{
			directory = Directory.CreateDirectory (Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N")));
			store = new OpenPgpKeyStore (directory.FullName);
		}

		[TearDown]
		public void TearDown () => directory.Delete (true);

		static byte[] NewKey ()
		{
			return AutocryptAccount.Generate (sender.Address, AutocryptPreference.Mutual, "test".ToCharArray (), out _).Key.KeyData.ToArray ();
		}

		static MimeMessage Message (DateTimeOffset date, byte[]? key = null, AutocryptPreference preference = AutocryptPreference.Mutual)
		{
			var message = new MimeMessage { Date = date };
			message.From.Add (sender);

			if (key != null)
				message.Headers.Add (new Autocrypt (sender.Address, key, preference).ToHeader ());

			return message;
		}

		[Test]
		public void NewestValidAdvertisementSurvivesReplaysWithoutChangingVerifiedKeys ()
		{
			var original = NewKey ();
			var replacement = NewKey ();
			store.Import (original);
			var identity = store.List ().Single ();
			store.SetVerification (identity, KeyVerification.Verified);

			using var first = Message (receipt.AddDays (-1), original);
			using var second = Message (receipt.AddYears (20), replacement, AutocryptPreference.NoPreference);
			using var tied = Message (receipt, original);
			store.ObserveAutocrypt (account, first, receipt);
			store.ObserveAutocrypt (account, second, receipt);
			store.ObserveAutocrypt (account, tied, receipt);
			store.ObserveAutocrypt (account, first, receipt);

			var reopened = new OpenPgpKeyStore (directory.FullName);
			var peer = reopened.ReadAutocryptPeer (account, sender)!;

			Assert.That (peer.DirectTimestamp, Is.EqualTo (receipt));
			Assert.That (peer.DirectKey!.KeyData.ToArray (), Is.EqualTo (replacement));
			Assert.That (peer.Preference, Is.EqualTo (AutocryptPreference.NoPreference));
			Assert.That (reopened.ReadAutocryptPeer (Guid.NewGuid (), sender), Is.Null);
			Assert.That (reopened.List ().Single (), Is.EqualTo (identity with { Verification = KeyVerification.Verified }));
		}

		[Test]
		public void MissingAndMalformedHeadersAdvanceLastSeenWithoutReplacingTheLastValidKey ()
		{
			var bytes = NewKey ();
			using var older = Message (receipt.AddDays (-36), bytes);
			using var missing = Message (receipt.AddDays (-1));
			using var invalid = Message (receipt, [1, 2, 3]);
			store.ObserveAutocrypt (account, missing, receipt);
			store.ObserveAutocrypt (account, older, receipt);
			store.ObserveAutocrypt (account, invalid, receipt);

			var peer = store.ReadAutocryptPeer (account, sender)!;
			var recommendation = AutocryptRecommendation.Evaluate (AutocryptPreference.Mutual, [sender],
				new Dictionary<string, AutocryptPeerState> { [peer.Address] = peer }, DateTimeOffset.UtcNow, false);

			Assert.That (peer.DirectTimestamp, Is.EqualTo (older.Date));
			Assert.That (peer.LastSeen, Is.EqualTo (receipt));
			Assert.That (peer.Preference, Is.EqualTo (AutocryptPreference.Mutual));
			Assert.That (recommendation.Level, Is.EqualTo (AutocryptRecommendationLevel.Discourage));
			Assert.That (store.List (), Is.Empty);
		}

		[Test]
		public void OnlyAnUnambiguousDirectAdvertisementIsRecorded ()
		{
			var bytes = NewKey ();
			using var message = Message (receipt, bytes);
			message.Headers.Add (new Autocrypt (sender.Address, bytes).ToHeader ());
			store.ObserveAutocrypt (account, message, receipt);
			Assert.That (store.ReadAutocryptPeer (account, sender)!.DirectKey, Is.Null);

			message.Headers.RemoveAll (HeaderId.Autocrypt);
			message.Headers.Add (HeaderId.AutocryptGossip, $"addr={sender.Address}; keydata={Convert.ToBase64String (bytes)}");
			message.Headers.Add (new Autocrypt ("other@example.org", bytes).ToHeader ());
			store.ObserveAutocrypt (account, message, receipt);
			var peer = store.ReadAutocryptPeer (account, sender)!;

			Assert.That (peer.DirectKey, Is.Null);
			Assert.That (peer.GossipKey, Is.Null);

			message.Headers.Add (new Autocrypt (sender.Address, bytes).ToHeader ());
			message.Headers.Add (HeaderId.AutocryptSetupMessage, "v1");
			store.ObserveAutocrypt (account, message, receipt);
			Assert.That (store.ReadAutocryptPeer (account, sender)!.DirectKey, Is.Null);
		}
	}
}
