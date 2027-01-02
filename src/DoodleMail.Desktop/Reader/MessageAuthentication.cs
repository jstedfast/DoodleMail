// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Cryptography;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Distinguishes a negative verdict from a missing check or insufficient evidence.
	/// </summary>
	internal enum AuthenticationStatus
	{
		Unknown,
		Absent,
		Passed,
		Failed
	}

	/// <summary>
	/// Describes one locally checked signature without retaining the original MIME source.
	/// </summary>
	internal sealed record DkimFinding (string? Domain, AuthenticationStatus Status, string? Selector, string? Reason);

	/// <summary>
	/// Combines local signature checks with delivery results from the receiving account's verified ARC set.
	/// </summary>
	/// <remarks>
	/// A local alignment check can establish a pass, but cannot reconstruct a missing SPF result.
	/// Only an explicit DMARC failure for the signed From domain can warrant a warning.
	/// </remarks>
	internal sealed record MessageAuthentication (string? Author, DkimFinding[] Dkim, AuthenticationStatus Arc,
		string? Receiver, AuthenticationStatus Spf, AuthenticationStatus Dmarc, bool LocalPass)
	{
		/// <summary>
		/// Gets the findings for a message with neither DKIM nor ARC headers.
		/// </summary>
		internal static MessageAuthentication Unsigned { get; } = new MessageAuthentication (null, [], AuthenticationStatus.Absent,
			null, AuthenticationStatus.Unknown, AuthenticationStatus.Unknown, false);

		/// <summary>
		/// Identifies DKIM and ARC fields that require the original bytes. Only a complete
		/// header block can establish their absence, never an envelope or selected fields.
		/// </summary>
		internal static bool HasSignatures (HeaderList headers)
		{
			return headers.Any (h => h.Id is HeaderId.DkimSignature or HeaderId.ArcSeal or HeaderId.ArcMessageSignature or HeaderId.ArcAuthenticationResults);
		}

		/// <summary>
		/// Gets whether the receiving provider reported a failure uncontradicted by aligned authentication.
		/// </summary>
		internal bool Warn => Receiver != null && Author != null && Dmarc == AuthenticationStatus.Failed && !LocalPass;

		/// <summary>
		/// Gets the reason the forwarding chain could not be verified, without retaining headers or exceptions.
		/// </summary>
		internal string? ArcReason { get; private init; }

		// MimeKit has already validated the tag syntax and uniqueness. Read the signed bytes,
		// not Header.Value, which can interpret encoded words.
		static string? Tag (Header header, string name)
		{
			foreach (var field in Encoding.ASCII.GetString (header.RawValue).Split (';')) {
				var parts = field.Split ('=', 2, StringSplitOptions.TrimEntries);

				if (parts.Length == 2 && parts[0] == name)
					return parts[1];
			}

			return null;
		}

		static AuthenticationResults? DeliveryReport (MimeMessage message, MailHost? provider, ArcValidationResult arc)
		{
			string? domain = provider switch {
				MailHost.Gmail => "google.com",
				MailHost.Microsoft365 => "microsoft.com",
				_ => null
			};

			if (domain == null || arc.Chain != ArcSignatureValidationResult.Pass || arc.Seals is not { Length: > 0 } seals ||
				arc.MessageSignature is not { IsExpired: not true } signature)
				return null;

			// An earlier hop can describe a different message. Only the newest AMS was
			// checked against these bytes, and the seal must authenticate that same set.
			if (!domain.Equals (Tag (seals[^1].Header, "d"), StringComparison.OrdinalIgnoreCase) ||
				!domain.Equals (Tag (signature.Header, "d"), StringComparison.OrdinalIgnoreCase) ||
				Tag (signature.Header, "h")?.Split (':', StringSplitOptions.TrimEntries).Contains ("from", StringComparer.OrdinalIgnoreCase) != true)
				return null;

			foreach (var header in message.Headers) {
				if (header.Id == HeaderId.ArcAuthenticationResults && AuthenticationResults.TryParse (header.RawValue, out var report) &&
					report.Instance == seals.Length && ("mx." + domain).Equals (report.AuthenticationServiceIdentifier, StringComparison.OrdinalIgnoreCase))
					return report;
			}

			return null;
		}

		static AuthenticationMethodResult? Method (AuthenticationResults? report, string name)
		{
			var matches = report?.Results.Where (result => name.Equals (result.Method, StringComparison.OrdinalIgnoreCase)).ToArray ();

			return matches is [var method] ? method : null;
		}

		static string? Property (AuthenticationMethodResult? method, string type, string name)
		{
			var matches = method?.Properties.Where (p => type.Equals (p.PropertyType, StringComparison.OrdinalIgnoreCase) &&
				name.Equals (p.Property, StringComparison.OrdinalIgnoreCase)).ToArray ();

			return matches is [var property] ? property.Value : null;
		}

		static AuthenticationStatus Verdict (AuthenticationMethodResult? method)
		{
			return method?.Result.ToLowerInvariant () switch {
				"pass" => AuthenticationStatus.Passed,
				"fail" => AuthenticationStatus.Failed,
				"none" => AuthenticationStatus.Absent,
				_ => AuthenticationStatus.Unknown
			};
		}

		static DkimFinding Finding (DkimSignatureValidationResult result)
		{
			var domain = result.Domain == null ? null : RemoteImageDownload.ParseHost (result.Domain);
			var selector = result.Selector is { Length: > 0 and <= 253 } name && name.All (c => char.IsAsciiLetterOrDigit (c) || c is '.' or '-' or '_')
				? name : null;
			var status = result.Status switch {
				DkimSignatureStatus.Pass => AuthenticationStatus.Passed,
				DkimSignatureStatus.Fail => AuthenticationStatus.Failed,
				_ => AuthenticationStatus.Unknown
			};
			// MimeKit's diagnostic can contain exception text or raw header values. Only display known explanations.
			var reason = result.Status switch {
				DkimSignatureStatus.Pass => null,
				DkimSignatureStatus.TempError => Localization.Reader.KeyLookupUnavailable,
				DkimSignatureStatus.Fail when result.Reason == "body hash did not verify" => Localization.Reader.BodyHashMismatch,
				DkimSignatureStatus.Fail => Localization.Reader.SignatureMismatch,
				DkimSignatureStatus.Policy => Localization.Reader.SignaturePolicy,
				_ when result.IsExpired == true => Localization.Reader.SignatureExpired,
				_ => Localization.Reader.SignatureOrKeyInvalid
			};

			return new DkimFinding (domain, status, selector, reason);
		}

		static string? ChainReason (ArcValidationErrors errors)
		{
			if ((errors & ArcValidationErrors.DnsTemporaryFailure) != 0)
				return Localization.Reader.KeyLookupUnavailable;

			if ((errors & ArcValidationErrors.MessageSignatureValidationFailed) != 0)
				return Localization.Reader.ArcSignatureInvalid;

			if ((errors & ArcValidationErrors.SealValidationFailed) != 0)
				return Localization.Reader.ArcSealInvalid;

			return errors == ArcValidationErrors.None ? null : Localization.Reader.ArcChainInvalid;
		}

		/// <summary>
		/// Verifies the original message, independently of rendering, decryption and sender logos.
		/// </summary>
		/// <remarks>
		/// The caller owns the seekable stream and must keep it open until verification completes.
		/// No unsealed Authentication-Results field is used, even if it claims the right service name.
		/// </remarks>
		/// <param name="source">Original MIME bytes positioned at the beginning.</param>
		/// <param name="provider">Receiving account provider, or null for local mail.</param>
		/// <param name="dns">Resolver for public keys and current domain policy.</param>
		/// <param name="cancellationToken">Cancels parsing and lookups when the selection changes.</param>
		/// <returns>Local findings and any authenticated delivery verdicts.</returns>
		internal static async Task<MessageAuthentication> VerifyAsync (Stream source, MailHost? provider, IDnsResolver dns, CancellationToken cancellationToken)
		{
			using var message = MimeMessage.Load (source, MimeContentStorage.Source, cancellationToken);
			var dkim = await new DkimVerifier (dns).VerifyAsync (message, cancellationToken).ConfigureAwait (false);
			var arc = await new ArcVerifier (dns).VerifyAsync (message, cancellationToken).ConfigureAwait (false);
			var chain = arc.Chain switch {
				ArcSignatureValidationResult.None => AuthenticationStatus.Absent,
				ArcSignatureValidationResult.Pass => AuthenticationStatus.Passed,
				_ when (arc.ChainErrors & ArcValidationErrors.DnsTemporaryFailure) != 0 => AuthenticationStatus.Unknown,
				_ => AuthenticationStatus.Failed
			};
			var author = message.From is [MailboxAddress from] && message.Headers.Count (h => h.Id == HeaderId.From) == 1
				? RemoteImageDownload.ParseHost (from.Domain) : null;
			var report = author == null ? null : DeliveryReport (message, provider, arc);
			var dmarc = Method (report, "dmarc");
			var spf = Method (report, "spf");
			var sender = Property (spf, "smtp", "mailfrom");
			SpfCheckResult? alignedCandidate = null;
			bool localPass = false;

			if (author == null || !author.Equals (Property (dmarc, "header", "from"), StringComparison.OrdinalIgnoreCase))
				dmarc = null;

			if (Verdict (spf) == AuthenticationStatus.Passed && sender != null) {
				var domain = sender.Contains ('@') && MailboxAddress.TryParse (sender, out var mailbox) ? mailbox.Domain : sender;

				if (RemoteImageDownload.ParseHost (domain) is { } host)
					alignedCandidate = new SpfCheckResult (SpfStatus.Pass, host);
			}

			if (author != null && Verdict (dmarc) != AuthenticationStatus.Passed &&
				(alignedCandidate != null || dkim.Any (result => result.Status == DkimSignatureStatus.Pass))) {
				var local = await new DmarcVerifier (dns).VerifyAsync (message, dkim, alignedCandidate, cancellationToken).ConfigureAwait (false);

				localPass = local.Status == DmarcStatus.Pass;
			}

			return new MessageAuthentication (author, Array.ConvertAll (dkim, Finding), chain, report?.AuthenticationServiceIdentifier,
				Verdict (spf), Verdict (dmarc), localPass) {
				ArcReason = ChainReason (arc.ChainErrors)
			};
		}
	}
}
