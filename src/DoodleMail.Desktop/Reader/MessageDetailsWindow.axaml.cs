// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Path = Avalonia.Controls.Shapes.Path;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shows sender authentication and OpenPGP findings separately from the authored message.
	/// </summary>
	/// <remarks>
	/// The window presents findings already collected by the reader. Opening it does not
	/// decrypt the message, retrieve keys or repeat verification.
	/// </remarks>
	internal partial class MessageDetailsWindow : Window
	{
		/// <summary>
		/// Initializes the details dialog with each signature and its fingerprint together.
		/// </summary>
		/// <remarks>
		/// With no findings, the dialog prompts the reader to unlock a locked message
		/// rather than reporting that it is unsigned.
		/// </remarks>
		/// <param name="signatures">Signature findings for the selected message, in display order.</param>
		/// <param name="encryption">Encryption status text, or null if there is no encryption notice.</param>
		/// <param name="locked">True if the message still requires decryption.</param>
		/// <param name="authentication">The selected card's background checks, which may still be running.</param>
		/// <param name="bodyOnly">True when the original was unavailable for signature checks.</param>
		internal MessageDetailsWindow (IReadOnlyList<ReaderSignature> signatures, string? encryption, bool locked, Task<MessageAuthentication?> authentication,
			bool bodyOnly = false)
		{
			InitializeComponent ();

			DataTemplates.Add (new FuncDataTemplate<SignatureFinding> ((finding, _) => FindingRow (finding)));
			Encryption.Text = encryption;
			Signatures.ItemsSource = signatures;
			Signatures.IsVisible = signatures.Count > 0;
			NoSignature.IsVisible = signatures.Count == 0;
			SignatureStatus.Text = bodyOnly ? Localization.Reader.OriginalRequired : locked ? Localization.Reader.UnlockTheMessageToCheckItsSignature : Localization.Reader.NotSigned;
			_ = ShowAuthenticationAsync (authentication);
		}

		static string Status (AuthenticationStatus status)
		{
			return status switch {
				AuthenticationStatus.Passed => Localization.Reader.CheckPassed,
				AuthenticationStatus.Failed => Localization.Reader.CheckFailed,
				AuthenticationStatus.Absent => Localization.Reader.CheckAbsent,
				_ => Localization.Reader.CheckUnknown
			};
		}

		static Path FindingIcon (SignatureFinding finding)
		{
			return new Path { Data = Geometry.Parse (finding.IconPath), Classes = { "signature-finding", finding.Mark.ToString () } };
		}

		static Grid CheckRow (string protocol, string help, string? context, AuthenticationStatus status)
		{
			var row = new Grid { ColumnDefinitions = new ColumnDefinitions ("20,Auto,*,Auto"), ColumnSpacing = 10 };
			var text = Status (status);
			var verdict = new TextBlock { Text = text, MaxWidth = 132, TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap };
			var icon = status switch {
				AuthenticationStatus.Passed => FindingIcon (new SignatureFinding (SignatureMark.Passed, text)),
				AuthenticationStatus.Failed => FindingIcon (new SignatureFinding (SignatureMark.Failed, text)),
				_ => new Path { Classes = { "signature-finding", "neutral" } }
			};
			var name = new TextBlock { Text = protocol, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
			var description = new SelectableTextBlock {
				Text = context, Classes = { "secondary" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
			};

			row.ColumnDefinitions[1].SharedSizeGroup = "Protocol";
			ToolTip.SetTip (name, help);
			ToolTip.SetTip (description, context);
			icon.VerticalAlignment = verdict.VerticalAlignment = VerticalAlignment.Center;

			if (status is AuthenticationStatus.Absent or AuthenticationStatus.Unknown)
				verdict.Classes.Add ("secondary");

			Grid.SetColumn (name, 1);
			Grid.SetColumn (description, 2);
			Grid.SetColumn (verdict, 3);
			row.Children.Add (icon);
			row.Children.Add (name);
			row.Children.Add (description);
			row.Children.Add (verdict);
			return row;
		}

		static string TechnicalSummary (MessageAuthentication result)
		{
			var sections = new List<string> ();

			foreach (var signature in result.Dkim) {
				var lines = new List<string> { string.Format (Localization.Reader.DkimStatus, Status (signature.Status)) };

				if (signature.Domain != null)
					lines.Add (string.Format (Localization.Reader.SigningDomain, signature.Domain));
				if (signature.Selector != null)
					lines.Add (string.Format (Localization.Reader.KeySelector, signature.Selector));
				if (signature.Reason != null)
					lines.Add (signature.Reason);

				sections.Add (string.Join (Environment.NewLine, lines));
			}

			if (result.ArcReason != null)
				sections.Add (string.Format (Localization.Reader.ArcStatus, result.ArcReason));

			return string.Join (Environment.NewLine + Environment.NewLine, sections);
		}

		async Task ShowAuthenticationAsync (Task<MessageAuthentication?> authentication)
		{
			var result = await authentication;

			if (result == null) {
				AuthenticationNotice.Text = Localization.Reader.AuthenticationUnavailable;
				return;
			}

			if (result.Dkim.Length == 0)
				SenderChecks.Children.Add (CheckRow ("DKIM", Localization.Reader.DkimExplanation, null, AuthenticationStatus.Absent));

			foreach (var signature in result.Dkim)
				SenderChecks.Children.Add (CheckRow ("DKIM", Localization.Reader.DkimExplanation, signature.Domain, signature.Status));

			SenderChecks.Children.Add (CheckRow ("ARC", Localization.Reader.ArcExplanation, Localization.Reader.ForwardingChain, result.Arc));

			if (result.LocalPass)
				SenderChecks.Children.Add (CheckRow ("DMARC", Localization.Reader.DmarcExplanation,
					string.Format (Localization.Reader.CurrentPolicy, result.Author), AuthenticationStatus.Passed));

			SignatureDetails.Text = TechnicalSummary (result);
			TechnicalDetails.IsVisible = !string.IsNullOrEmpty (SignatureDetails.Text);
			AuthenticationNotice.IsVisible = false;
			SenderCard.IsVisible = true;

			DeliverySection.IsVisible = true;

			if (result.Receiver == null) {
				Receiver.Text = Localization.Reader.NoDeliveryReport;
				return;
			}

			Receiver.Text = string.Format (Localization.Reader.DeliveryReport, result.Receiver);
			DeliveryChecks.Children.Add (CheckRow ("SPF", Localization.Reader.SpfExplanation, null, result.Spf));
			DeliveryChecks.Children.Add (CheckRow ("DMARC", Localization.Reader.DmarcExplanation, result.Author, result.Dmarc));
			SpfFailure.IsVisible = result.Spf == AuthenticationStatus.Failed;
			DmarcFailure.IsVisible = result.Dmarc == AuthenticationStatus.Failed;
			DeliveryDetails.IsVisible = SpfFailure.IsVisible || DmarcFailure.IsVisible;
			DeliveryCard.IsVisible = true;
		}

		static Grid FindingRow (SignatureFinding finding)
		{
			var row = new Grid { ColumnDefinitions = new ColumnDefinitions ("Auto,*"), ColumnSpacing = 9 };
			var icon = FindingIcon (finding);
			var text = new SelectableTextBlock { Text = finding.Text, TextWrapping = TextWrapping.Wrap };

			Grid.SetColumn (text, 1);
			row.Children.Add (icon);
			row.Children.Add (text);
			return row;
		}

		void OnDismiss (object? sender, RoutedEventArgs e) => Close ();
	}
}
