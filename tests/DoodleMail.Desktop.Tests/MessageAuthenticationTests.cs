// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Cryptography;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace DoodleMail.Desktop.Tests {
	public class MessageAuthenticationTests
	{
		const string Failure = "dmarc=fail header.from=example.test; spf=fail smtp.mailfrom=example.test";

		sealed class Resolver : IDnsResolver
		{
			readonly Ed25519PrivateKeyParameters key = new Ed25519PrivateKeyParameters (new SecureRandom ());

			/// <summary>
			/// Simulates a resolver outage for both signature types.
			/// </summary>
			internal bool Offline { get; init; }

			/// <summary>
			/// Returns only the test key and the author's DMARC policy.
			/// </summary>
			public DnsTxtResponse QueryTxt (string domain, CancellationToken cancellationToken = default)
			{
				cancellationToken.ThrowIfCancellationRequested ();

				if (Offline)
					return new DnsTxtResponse (DnsQueryStatus.TemporaryFailure);

				if (domain.StartsWith ("test._domainkey.", StringComparison.Ordinal))
					return new DnsTxtResponse (["v=DKIM1; k=ed25519; p=" + Convert.ToBase64String (key.GeneratePublicKey ().GetEncoded ())]);

				if (domain == "_dmarc.example.test")
					return new DnsTxtResponse (["v=DMARC1; p=reject"]);

				return new DnsTxtResponse (DnsQueryStatus.NonExistentDomain);
			}

			/// <summary>
			/// Resolves a test key or policy without contacting a DNS server.
			/// </summary>
			public Task<DnsTxtResponse> QueryTxtAsync (string domain, CancellationToken cancellationToken = default)
			{
				return Task.FromResult (QueryTxt (domain, cancellationToken));
			}

			/// <summary>
			/// Signs the current subject and author so a subsequent subject change invalidates just this signature.
			/// </summary>
			internal void Sign (MimeMessage message)
			{
				var signer = new DkimSigner (key, "example.test", "test", DkimSignatureAlgorithm.Ed25519Sha256);

				signer.Sign (message, [HeaderId.From, HeaderId.Subject]);
			}

			/// <summary>
			/// Adds a signed hop with independently specified signer and reporting service.
			/// </summary>
			internal void Seal (MimeMessage message, string results = Failure, string domain = "google.com", string service = "mx.google.com")
			{
				var report = AuthenticationResults.Parse (Encoding.ASCII.GetBytes ($"{service}; {results}"));
				var signer = new TestSigner (key, domain, report);

				signer.Sign (message, [HeaderId.From, HeaderId.Subject]);
			}
		}

		sealed class TestSigner : ArcSigner
		{
			readonly AuthenticationResults report;

			/// <summary>
			/// Uses a fresh test key and the supplied delivery findings.
			/// </summary>
			internal TestSigner (Ed25519PrivateKeyParameters key, string domain, AuthenticationResults report)
				: base (key, domain, "test", DkimSignatureAlgorithm.Ed25519Sha256)
			{
				this.report = report;
			}

			/// <summary>
			/// Supplies this hop's report without consulting any message headers.
			/// </summary>
			protected override AuthenticationResults GenerateArcAuthenticationResults (FormatOptions options, MimeMessage message, CancellationToken cancellationToken)
			{
				return report;
			}

			/// <summary>
			/// Supplies the same report for asynchronous signing.
			/// </summary>
			protected override Task<AuthenticationResults> GenerateArcAuthenticationResultsAsync (FormatOptions options, MimeMessage message, CancellationToken cancellationToken)
			{
				return Task.FromResult (report);
			}
		}

		static MimeMessage CreateMessage ()
		{
			var message = new MimeMessage { Subject = "Original", Body = new TextPart ("plain") { Text = "Test\r\n" } };

			message.From.Add (MailboxAddress.Parse ("author@example.test"));
			message.Prepare (EncodingConstraint.SevenBit);
			return message;
		}

		static Stream Open (MimeMessage message)
		{
			var stream = new MemoryStream ();

			message.WriteTo (stream);
			stream.Position = 0;
			return stream;
		}

		static async Task<MessageAuthentication> VerifyAsync (MimeMessage message, Resolver dns, MailHost provider = MailHost.Gmail)
		{
			using var stream = Open (message);

			return await MessageAuthentication.VerifyAsync (stream, provider, dns, default);
		}

		/// <summary>
		/// Ordinary Authentication-Results can neither authenticate nor condemn an unsigned message.
		/// </summary>
		[Test]
		public async Task UnsignedMessageIgnoresUnsealedResults ()
		{
			using var message = CreateMessage ();

			message.Headers.Add (HeaderId.AuthenticationResults, "mx.google.com; " + Failure);

			var result = await VerifyAsync (message, new Resolver ());

			Assert.That (result.Dkim, Is.Empty);
			Assert.That (result.Arc, Is.EqualTo (AuthenticationStatus.Absent));
			Assert.That (result.Dmarc, Is.EqualTo (AuthenticationStatus.Unknown));
			Assert.That (result.Warn, Is.False);
		}

		/// <summary>
		/// A failed signature does not invalidate a second aligned signature or prove failure on its own.
		/// </summary>
		[Test]
		public async Task DirectMailCanPassLocallyDespiteABrokenSignature ()
		{
			using var message = CreateMessage ();
			var dns = new Resolver ();

			dns.Sign (message);
			message.Subject = "Changed";

			var broken = await VerifyAsync (message, dns);

			Assert.That (broken.Dkim.Single ().Status, Is.EqualTo (AuthenticationStatus.Failed));
			Assert.That (broken.Warn, Is.False);
			dns.Sign (message);

			var result = await VerifyAsync (message, dns);

			Assert.That (result.Dkim.Select (s => s.Status), Is.EquivalentTo (new[] { AuthenticationStatus.Passed, AuthenticationStatus.Failed }));
			Assert.That (result.LocalPass, Is.True);
			Assert.That (result.Spf, Is.EqualTo (AuthenticationStatus.Unknown));
			Assert.That (result.Warn, Is.False);
		}

		/// <summary>
		/// A provider's verified assessment takes precedence over a forwarder's report and a damaged signature.
		/// </summary>
		[Test]
		public async Task ForwardedMailUsesOnlyTheNewestReceivingHop ()
		{
			using var message = CreateMessage ();
			var dns = new Resolver ();

			dns.Sign (message);
			dns.Seal (message, domain: "forwarder.test", service: "mx.forwarder.test");
			message.Subject = "Forwarded";
			dns.Seal (message, "spf=pass smtp.mailfrom=sender@example.test; dmarc=pass header.from=example.test");

			var result = await VerifyAsync (message, dns);

			Assert.That (result.Dkim.Single ().Status, Is.EqualTo (AuthenticationStatus.Failed));
			Assert.That (result.Arc, Is.EqualTo (AuthenticationStatus.Passed));
			Assert.That (result.Spf, Is.EqualTo (AuthenticationStatus.Passed));
			Assert.That (result.Dmarc, Is.EqualTo (AuthenticationStatus.Passed));
			Assert.That (result.Warn, Is.False);
		}

		/// <summary>
		/// A verified envelope sender can establish alignment even when no DKIM signature survives.
		/// </summary>
		[TestCase ("example.test")]
		[TestCase ("sender@example.test")]
		public async Task AlignedSpfPreventsAContradictoryWarning (string sender)
		{
			using var message = CreateMessage ();
			var dns = new Resolver ();

			dns.Seal (message, $"spf=pass smtp.mailfrom={sender}; dmarc=fail header.from=example.test");

			var result = await VerifyAsync (message, dns);

			Assert.That (result.Dmarc, Is.EqualTo (AuthenticationStatus.Failed));
			Assert.That (result.LocalPass, Is.True);
			Assert.That (result.Warn, Is.False);
		}

		/// <summary>
		/// An intact message signature does not compensate for a changed report or a later, untrusted hop.
		/// </summary>
		[Test]
		public async Task AReportMustBeIntactAndFromTheFinalHop ()
		{
			using var message = CreateMessage ();
			var dns = new Resolver ();

			dns.Seal (message);
			dns.Seal (message, domain: "forwarder.test", service: "mx.forwarder.test");

			var forwarded = await VerifyAsync (message, dns);

			Assert.That (forwarded.Arc, Is.EqualTo (AuthenticationStatus.Passed));
			Assert.That (forwarded.Receiver, Is.Null);
			Assert.That (forwarded.Warn, Is.False);
			message.Headers[HeaderId.ArcAuthenticationResults] = "i=2; mx.google.com; " + Failure;

			var altered = await VerifyAsync (message, dns);

			Assert.That (altered.Arc, Is.EqualTo (AuthenticationStatus.Failed));
			Assert.That (altered.Warn, Is.False);
		}

		/// <summary>
		/// Authentic seals from other services and conflicting author results are not grounds for a warning.
		/// </summary>
		[TestCase ("other.test", "mx.google.com", Failure, MailHost.Gmail)]
		[TestCase ("google.com", "mx.other.test", Failure, MailHost.Gmail)]
		[TestCase ("google.com", "mx.google.com", Failure, MailHost.Microsoft365)]
		[TestCase ("google.com", "mx.google.com", Failure, MailHost.Other)]
		[TestCase ("google.com", "mx.google.com", "dmarc=fail header.from=other.test", MailHost.Gmail)]
		[TestCase ("google.com", "mx.google.com", "dmarc=fail header.from=example.test; dmarc=pass header.from=example.test", MailHost.Gmail)]
		public async Task ValidChainAloneCannotEstablishFailure (string domain, string service, string report, MailHost provider)
		{
			using var message = CreateMessage ();
			var dns = new Resolver ();

			dns.Seal (message, report, domain, service);

			var result = await VerifyAsync (message, dns, provider);

			Assert.That (result.Arc, Is.EqualTo (AuthenticationStatus.Passed));
			Assert.That (result.Dmarc, Is.EqualTo (AuthenticationStatus.Unknown));
			Assert.That (result.Warn, Is.False);
		}

		/// <summary>
		/// A report ceases to be usable when the signed message changes.
		/// </summary>
		[Test]
		public async Task MicrosoftFailureRequiresAnIntactMessage ()
		{
			using var message = CreateMessage ();
			var dns = new Resolver ();

			dns.Seal (message, domain: "microsoft.com", service: "mx.microsoft.com 1");

			var result = await VerifyAsync (message, dns, MailHost.Microsoft365);

			Assert.That (result.Warn, Is.True);
			message.Subject = "Modified";

			var modified = await VerifyAsync (message, dns, MailHost.Microsoft365);

			Assert.That (modified.Arc, Is.EqualTo (AuthenticationStatus.Failed));
			Assert.That (modified.Warn, Is.False);
		}

		/// <summary>
		/// A transient DNS failure makes both checks inconclusive and invalidates the reported failure.
		/// </summary>
		[Test]
		public async Task TemporaryDnsFailureIsNotABadSignature ()
		{
			using var message = CreateMessage ();
			var dns = new Resolver { Offline = true };

			dns.Sign (message);
			dns.Seal (message);

			var result = await VerifyAsync (message, dns);

			Assert.That (result.Dkim.Single ().Status, Is.EqualTo (AuthenticationStatus.Unknown));
			Assert.That (result.Arc, Is.EqualTo (AuthenticationStatus.Unknown));
			Assert.That (result.Warn, Is.False);
		}

		/// <summary>
		/// Missing delivery evidence gets one explanation, while individual DKIM checks retain their diagnostics.
		/// </summary>
		[AvaloniaTest]
		public async Task DetailsKeepSignatureDiagnosticsSeparateFromDelivery ()
		{
			using var message = CreateMessage ();
			var dns = new Resolver ();

			dns.Sign (message);
			message.Subject = "Changed";
			dns.Sign (message);

			var result = await VerifyAsync (message, dns);
			var dialog = new MessageDetailsWindow ([], null, false, Task.FromResult<MessageAuthentication?> (result));

			dialog.Show ();
			try {
				var rows = dialog.SenderChecks.Children.OfType<Grid> ()
					.Where (row => row.Children.OfType<TextBlock> ().Any (label => label.Text == "DKIM")).ToArray ();
				var verdicts = rows.SelectMany (row => row.Children.OfType<TextBlock> ()).Select (label => label.Text);

				Assert.That (rows, Has.Length.EqualTo (2));
				Assert.That (verdicts, Does.Contain (Localization.Reader.CheckFailed).And.Contain (Localization.Reader.CheckPassed));
				Assert.That (dialog.Receiver.Text, Is.EqualTo (Localization.Reader.NoDeliveryReport));
				Assert.That (dialog.DeliveryCard.IsVisible, Is.False);
				Assert.That (dialog.TechnicalDetails.IsVisible, Is.True);
				Assert.That (dialog.TechnicalDetails.IsExpanded, Is.False);
				dialog.TechnicalDetails.IsExpanded = true;
				Assert.That (dialog.SignatureDetails.Text, Does.Contain (string.Format (Localization.Reader.KeySelector, "test")));
				Assert.That (dialog.SignatureDetails.Text, Does.Contain (Localization.Reader.SignatureMismatch));
			} finally {
				dialog.Close ();
			}
		}

		/// <summary>
		/// A fingerprint stays with its signer and signed scope warnings remain visible when collapsed.
		/// </summary>
		[AvaloniaTest]
		public void OpenPgpFingerprintIsOptionalButScopeIsNot ()
		{
			var signature = new ReaderSignature (SignatureMark.Passed, "Valid signature", "1234 ABCD") { Inline = true, HasUnsignedText = true };
			var dialog = new MessageDetailsWindow ([signature], null, false, Task.FromResult<MessageAuthentication?> (MessageAuthentication.Unsigned));

			dialog.Show ();
			try {
				var fingerprint = dialog.Signatures.GetVisualDescendants ().OfType<Expander> ().Single ();
				var labels = dialog.Signatures.GetVisualDescendants ().OfType<TextBlock> ().Where (label => label.IsEffectivelyVisible);

				Assert.That (dialog.NoSignature.IsVisible, Is.False);
				Assert.That (dialog.TechnicalDetails.IsVisible, Is.False);
				Assert.That (labels.Select (label => label.Text), Does.Contain (Localization.Reader.AdditionalTextOutsideTheBlockIsUnsigned));
				Assert.That (fingerprint.IsExpanded, Is.False);
				fingerprint.IsExpanded = true;
				Assert.That (((SelectableTextBlock) fingerprint.Content!).Text, Is.EqualTo (signature.PrimaryFingerprint));
			} finally {
				dialog.Close ();
			}
		}

		/// <summary>
		/// An envelope cannot establish that authentication headers were absent or supply bytes for a check.
		/// </summary>
		[AvaloniaTest]
		public async Task BodyOnlyChecksRemainUnavailable ()
		{
			var view = new MessageReaderView ();
			var headers = MessageHeaders.FromEnvelope (null) with {
				IsBodyOnly = true, AuthenticationSource = (MailHost.Gmail, () => throw new AssertionException ("Unexpected original read."))
			};

			Assert.That (await view.CheckAuthenticationAsync (headers), Is.Null);
			Assert.That (await view.CheckAuthenticationAsync (headers with { HasAuthenticationHeaders = true }), Is.Null);
		}

		/// <summary>
		/// A displayed subtree has no authentication verdict until the original arrives.
		/// A late stream from the previous selection must be discarded even if its fetch ignored cancellation.
		/// </summary>
		[AvaloniaTest]
		public async Task DeferredOriginalUpdatesOnlyTheSelectedCard ()
		{
			using var message = CreateMessage ();
			var dns = new Resolver ();
			var view = new MessageReaderView ();
			var pending = new TaskCompletionSource<Stream?> (TaskCreationOptions.RunContinuationsAsynchronously);
			var headers = MessageHeaders.FromEnvelope (null) with {
				IsBodyOnly = true, MessageKey = Guid.NewGuid (),
				DeferredAuthentication = (MailHost.Gmail, _ => pending.Task)
			};

			dns.Seal (message);
			var authentication = view.CheckAuthenticationAsync (headers, dns);
			var dialog = new MessageDetailsWindow ([], null, false, authentication, bodyOnly: true);

			Assert.That (authentication.IsCompleted, Is.False);
			Assert.That (dialog.AuthenticationNotice.Text, Is.EqualTo (Localization.Reader.CheckingAuthentication));
			Assert.That (dialog.SenderCard.IsVisible, Is.False);
			pending.SetResult (Open (message));
			Assert.That ((await authentication)?.Warn, Is.True);
			Dispatcher.UIThread.RunJobs ();
			Assert.That (dialog.AuthenticationNotice.IsVisible, Is.False);
			Assert.That (dialog.Receiver.Text, Does.Contain ("mx.google.com"));
			Assert.That (view.AuthenticationWarning.IsVisible, Is.True);
			dialog.Close ();
			view.ShowEmpty ();

			pending = new TaskCompletionSource<Stream?> (TaskCreationOptions.RunContinuationsAsynchronously);
			var late = view.CheckAuthenticationAsync (headers, dns);
			using var stream = Open (message);

			view.ShowEmpty ();
			pending.SetResult (stream);
			Assert.That (await late, Is.Null);
			Assert.That (stream.CanRead, Is.False);
			Assert.That (view.AuthenticationWarning.IsVisible, Is.False);
		}

		/// <summary>
		/// Dismissing a verified warning affects only this stored message, not other mail from that sender.
		/// </summary>
		[AvaloniaTest]
		public async Task DismissalAndPendingChecksFollowTheSelection ()
		{
			using var message = CreateMessage ();
			var dns = new Resolver ();
			var view = new MessageReaderView ();
			var headers = new MessageHeaders (message.Subject ?? string.Empty, new HeaderAddresses (message.From, message.To, message.Cc), null) {
				MessageKey = Guid.NewGuid (), HasAuthenticationHeaders = true, AuthenticationSource = (MailHost.Gmail, () => Open (message))
			};

			dns.Seal (message);
			var authentication = view.CheckAuthenticationAsync (headers, dns);
			var dialog = new MessageDetailsWindow ([], null, false, authentication);

			await authentication;
			Dispatcher.UIThread.RunJobs ();
			Assert.That (view.AuthenticationWarning.IsVisible, Is.True);
			Assert.That (view.AuthenticationWarningText.Text, Does.Contain ("example.test"));
			Assert.That (dialog.Receiver.Text, Does.Contain ("mx.google.com"));
			Assert.That (dialog.DeliveryCard.IsVisible, Is.True);
			Assert.That (dialog.DeliveryDetails.IsVisible, Is.True);
			Assert.That (dialog.DmarcFailure.IsVisible, Is.True);

			var dmarc = dialog.DeliveryChecks.Children.OfType<Grid> ().Single (row => row.Children.OfType<TextBlock> ().Any (label => label.Text == "DMARC"));

			Assert.That (dmarc.Children.OfType<TextBlock> ().Select (label => label.Text), Does.Contain (Localization.Reader.CheckFailed));
			dialog.Close ();
			view.DismissAuthentication.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
			Assert.That (view.AuthenticationWarning.IsVisible, Is.False);
			view.ShowEmpty ();
			await view.CheckAuthenticationAsync (headers, dns);
			Assert.That (view.AuthenticationWarning.IsVisible, Is.False);

			var other = headers with { MessageKey = Guid.NewGuid () };
			using var pending = new ManualResetEventSlim ();
			var check = view.CheckAuthenticationAsync (other with {
				AuthenticationSource = (MailHost.Gmail, () => {
					pending.Wait (TimeSpan.FromSeconds (5));
					return Open (message);
				})
			}, dns);

			view.ShowEmpty ();
			pending.Set ();
			await check;
			Assert.That (view.AuthenticationWarning.IsVisible, Is.False);
			await view.CheckAuthenticationAsync (other, dns);
			Assert.That (view.AuthenticationWarning.IsVisible, Is.True);
		}
	}
}
