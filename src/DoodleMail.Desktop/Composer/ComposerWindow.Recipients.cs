// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using DoodleMail.Storage;
using MimeKit;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		readonly OpenPgpKeyStore recipientKeys = new OpenPgpKeyStore (System.IO.Path.Combine (
			Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail"));
		EncryptionPlan? displayedPlan;
		EncryptionPlan? recipientPreview;
		PgpEncryptionMode pgpMode;
		int lookupVersion;

		/// <summary>
		/// Records the keys and certificates found for one snapshot of the recipient fields.
		/// </summary>
		/// <remarks>
		/// A preview drives the recipient indicators. Submission resolves the addresses again before using any keys.
		/// </remarks>
		sealed class EncryptionPlan
		{
			/// <summary>
			/// Maps recipient mailbox addresses to usable OpenPGP keys and their verification and encryption preferences.
			/// </summary>
			internal readonly Dictionary<string, OpenPgpEncryptionKey> Recipients = new Dictionary<string, OpenPgpEncryptionKey> (StringComparer.Ordinal);
			/// <summary>
			/// Maps addresses to OpenPGP public keys, including the sender's personal key when the plan enables encryption.
			/// </summary>
			internal readonly Dictionary<string, PgpPublicKey> Keys = new Dictionary<string, PgpPublicKey> (StringComparer.Ordinal);
			/// <summary>
			/// Contains the mailbox addresses for which key resolution reported explicit distrust.
			/// </summary>
			internal readonly HashSet<string> Distrusted = new HashSet<string> (StringComparer.Ordinal);
			/// <summary>
			/// Maps each checked recipient address to whether it has a usable S/MIME encryption certificate.
			/// </summary>
			internal readonly Dictionary<string, bool> Certificates = new Dictionary<string, bool> (StringComparer.Ordinal);
			/// <summary>
			/// Indicates that the message is eligible for S/MIME encryption and certificates cover all recipients and the sender.
			/// </summary>
			internal bool EncryptWithCertificates;
			/// <summary>
			/// Indicates that the OpenPGP policy and available keys permit encryption of the entire message.
			/// </summary>
			internal bool Encrypt;
		}

		static void CheckCertificates (EncryptionPlan plan, MailAccount? account, IReadOnlyList<MailboxAddress> addresses,
			bool eligible, EncryptionPlan? previous, CancellationToken token = default)
		{
			if (addresses.Count == 0)
				return;

			using var context = MailSecurity.CreateContext ();

			foreach (var mailbox in addresses.DistinctBy (m => m.Address)) {
				plan.Certificates[mailbox.Address] = previous != null && previous.Certificates.TryGetValue (mailbox.Address, out var cached)
					? cached : context.CanEncrypt (mailbox, token);
			}

			plan.EncryptWithCertificates = eligible && plan.Certificates.Values.All (valid => valid) && account != null &&
				MailboxAddress.TryParse (account.EmailAddress ?? account.Login, out var from) && context.CanEncrypt (from, token);
		}

		(EncryptionPlan Plan, List<string> Problems) CheckSubmission (ComposerMessage message, EncryptionPlan? preview, CancellationToken token)
		{
			var addresses = message.EncryptionRecipients ();
			bool visibleRecipientsOnly = string.IsNullOrWhiteSpace (message.Bcc);
			bool require = message.EncryptionMode == PgpEncryptionMode.Require;
			var plan = message.Encrypt ? new EncryptionPlan () : ResolvePlan (message.Account, addresses, visibleRecipientsOnly, require);
			var problems = new List<string> ();

			if (message.Encrypt)
				CheckCertificates (plan, message.Account, addresses, visibleRecipientsOnly, null, token);

			if (require || message.Encrypt) {
				foreach (var address in addresses) {
					if (message.Encrypt && !plan.Certificates.GetValueOrDefault (address.Address))
						problems.Add (address.Address + " — no usable S/MIME encryption certificate");
					else if (!message.Encrypt && !plan.Keys.ContainsKey (address.Address))
						problems.Add (address.Address + (plan.Distrusted.Contains (address.Address) ? " — OpenPGP key marked as distrusted" : " — no usable OpenPGP encryption key"));
				}

				if (!visibleRecipientsOnly)
					problems.Add ("Send to blind recipients separately to protect their privacy.");

				if (addresses.Count > 0 && problems.Count == 0 && !plan.Encrypt && !plan.EncryptWithCertificates)
					problems.Add (message.Encrypt ? "The sending account needs a trusted S/MIME encryption certificate." :
						"Select a usable personal OpenPGP encryption key for the sending account.");
			}

			if (problems.Count == 0 && !message.Encrypt && preview?.Encrypt == true && (!plan.Encrypt || preview.Keys.Count != plan.Keys.Count ||
				preview.Keys.Any (pair => !plan.Keys.TryGetValue (pair.Key, out var key) || !key.HasFingerprint (pair.Value.GetFingerprint ()))))
				throw new InvalidOperationException ("The OpenPGP encryption decision changed. Review the recipient locks before sending again.");

			return (plan, problems);
		}

		EncryptionPlan ResolvePlan (MailAccount? account, IEnumerable<MailboxAddress> addresses, bool eligible, bool require,
			EncryptionPlan? previous = null)
		{
			var plan = new EncryptionPlan ();
			var seen = new HashSet<string> (StringComparer.Ordinal);

			foreach (var address in addresses) {
				if (!seen.Add (address.Address))
					continue;

				bool distrusted = false;
				var key = previous?.Recipients.GetValueOrDefault (address.Address) ??
					recipientKeys.ResolveEncryptionKey (address, out distrusted, accountId: account?.Id);

				if (key != null) {
					plan.Recipients.Add (address.Address, key);
					plan.Keys.Add (address.Address, key.Key);
				} else if (distrusted) {
					plan.Distrusted.Add (address.Address);
				}
			}

			if (!eligible || account == null || seen.Count == 0 || seen.Count != plan.Keys.Count ||
				(!require && (!Preferences.User.AutoEncryptOpenPgp || plan.Recipients.Values.Any (key => !key.PrefersEncryption))) ||
				!MailboxAddress.TryParse (account.EmailAddress ?? account.Login, out var from) ||
				recipientKeys.GetPreferredFingerprint (account.Id) is not { } fingerprint)
				return plan;

			var personal = recipientKeys.ResolvePersonalEncryptionKey (account.Id, from, fingerprint, OpenPgpProfile.UnprotectSecret);

			if (personal == null || (plan.Keys.TryGetValue (from.Address, out var self) && !self.HasFingerprint (personal.Key.GetFingerprint ())))
				return plan;

			plan.Keys[from.Address] = personal.Key;
			plan.Encrypt = true;

			return plan;
		}

		void ShowRecipientLocks (EncryptionPlan? plan, bool pending = false)
		{
			displayedPlan = pending ? null : plan;

			bool encrypted = displayedPlan?.Encrypt == true;

			foreach (var row in new[] { ToRow, CcRow, BccFieldRow }) {
				foreach (var chip in row.Children.OfType<Border> ()) {
					var address = (InternetAddress) chip.Tag!;
					var members = address is MailboxAddress mailbox ? new[] { mailbox } : ((GroupAddress) address).Members.Mailboxes.ToArray ();
					bool pgp = plan != null && members.Length > 0 && members.All (m => plan.Recipients.ContainsKey (m.Address));
					bool smime = plan != null && members.Length > 0 && members.All (m => plan.Certificates.GetValueOrDefault (m.Address));
					bool verified = pgp && members.All (m => plan!.Recipients[m.Address].Verified);
					var distrusted = members.FirstOrDefault (m => plan?.Distrusted.Contains (m.Address) == true);
					bool warning = distrusted != null;
					var indicator = ((StackPanel) chip.Child!).Children.OfType<RecipientLock> ().Single ();
					var description = address.ToString ();

					if (pgp) {
						var key = verified ? "Verified OpenPGP key" : "Unverified OpenPGP key";
						description += "\n" + key + (encrypted ? " — will encrypt" : " available");
					} else if (distrusted != null) {
						description += "\nYou marked the OpenPGP key for " + distrusted.Address + " as distrusted.";
					}

					if (smime)
						description += "\nTrusted S/MIME certificate" + (!pending && plan!.EncryptWithCertificates ? " — will encrypt" : " available");

					if (plan != null && (encrypt || pgpMode == PgpEncryptionMode.Require)) {
						var missing = members.FirstOrDefault (m => encrypt
							? plan.Certificates.TryGetValue (m.Address, out bool valid) && !valid
							: !pending && !plan.Recipients.ContainsKey (m.Address));

						if (missing != null) {
							warning = true;
							description += "\n" + missing.Address + (encrypt ? ": No usable S/MIME encryption certificate." : ": No usable OpenPGP encryption key.");
						}
					}

					indicator.SetState (!warning && (pgp || smime), encrypted || (!pending && plan?.EncryptWithCertificates == true), !warning && verified, warning);
					ToolTip.SetTip (chip, description);
					AutomationProperties.SetName (chip, description);
				}
			}

			UpdateSecurityLabel ();
		}

		async void RefreshRecipientLocks (bool keepPreview = false, bool recipientsEdited = false)
		{
			int version = ++lookupVersion;

			if (!recipientsEdited)
				recipientPreview = null;

			if (!keepPreview)
				ShowRecipientLocks (recipientPreview, pending: true);

			await Task.Delay (180);

			if (version != lookupVersion)
				return;

			var account = AccountList.SelectedItem as MailAccount;
			var addresses = new List<MailboxAddress> ();
			bool require = pgpMode == PgpEncryptionMode.Require;
			bool smimeRequired = encrypt;
			bool checkSmime = encrypt || (OperatingSystem.IsWindows () && !require && !pgpSign);
			bool pgpEligible = pgpMode != PgpEncryptionMode.Off && !encrypt && !sign;
			bool eligible = !HasRecipient (BccField);

			foreach (var field in new[] { ToField, CcField, BccField }) {
				foreach (var chip in RecipientRow (field).Children.OfType<Border> ()) {
					if (chip.Tag is MailboxAddress mailbox)
						addresses.Add (mailbox);
					else if (chip.Tag is GroupAddress group)
						addresses.AddRange (group.Members.Mailboxes);
				}

				if (!string.IsNullOrWhiteSpace (field.Text)) {
					if (ComposerMessage.TryParseRecipients (field.Text, out var pending))
						addresses.AddRange (pending.Mailboxes);
					else
						eligible = false;
				}
			}

			try {
				var previous = recipientPreview;
				var plan = await Task.Run (() => {
					var result = smimeRequired ? new EncryptionPlan () : ResolvePlan (account, addresses, eligible && pgpEligible, require, previous);

					if (checkSmime && !result.Encrypt)
						CheckCertificates (result, account, addresses, eligible && smimeRequired, previous);

					return result;
				});

				if (version == lookupVersion) {
					recipientPreview = plan;
					ShowRecipientLocks (plan);
				}
			} catch (Exception ex) when (OpenPgpProfile.IsKeyError (ex)) {
				if (version == lookupVersion) {
					recipientPreview = null;
					ShowRecipientLocks (null);
					Status.Text = "Cannot check OpenPGP keys: " + ex.Message;
				}
			}
		}

		static WrapPanel RecipientRow (TextBox field)
		{
			return (WrapPanel) field.Parent!;
		}

		static bool HasRecipient (TextBox field)
		{
			return !string.IsNullOrWhiteSpace (field.Text) || RecipientRow (field).Children.OfType<Border> ().Any ();
		}

		void UpdateSendActions (bool recipientsEdited = true)
		{
			SendActions.IsEnabled = AccountList.SelectedItem != null && (HasRecipient (ToField) || HasRecipient (CcField) || HasRecipient (BccField));
			RefreshRecipientLocks (recipientsEdited: recipientsEdited);
		}

		static string RecipientText (TextBox field)
		{
			var chips = RecipientRow (field).Children.OfType<Border> ().Select (chip => ComposerMessage.FormatRecipient ((InternetAddress) chip.Tag!));
			var text = field.Text ?? string.Empty;

			return string.Join (", ", text.Length == 0 ? chips : chips.Append (text));
		}

		Control RecipientAvatar (InternetAddress address)
		{
			if (address is not MailboxAddress mailbox) {
				return new PathIcon {
					Data = (Geometry?) App.Current.Resource ("PeopleWorkspaceGlyph"),
					Width = 16, Height = 16,
					VerticalAlignment = VerticalAlignment.Center,
					Margin = new Thickness (2, 0, 7, 0),
					IsHitTestVisible = false
				};
			}

			var avatar = new ContentControl {
				ContentTemplate = (IDataTemplate) App.Current.Resources["SenderAvatar"]!,
				Width = 20, Height = 20,
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness (0, 0, 5, 0),
				IsHitTestVisible = false
			};

			avatar.Bind (ContentControl.ContentProperty, AccountList.GetObservable (ComboBox.SelectedItemProperty,
				account => SenderBadge.ForRecipient (SenderBadge.NameOf (mailbox), mailbox.Address, (account as MailAccount)?.Id)));

			return avatar;
		}

		bool CommitRecipients (TextBox field, bool restore = false)
		{
			string text = field.Text ?? "";
			string remainder = "";

			if (!ComposerMessage.TryParseRecipients (text, out var addresses)) {
				// Our snapshots join committed chips and the pending input with a comma and space.
				int separator = restore ? text.LastIndexOf (", ", StringComparison.Ordinal) : -1;

				if (separator < 0 || !ComposerMessage.TryParseRecipients (text[..separator], out addresses))
					return false;

				remainder = text[(separator + 2)..];
			}

			var row = RecipientRow (field);

			foreach (var address in addresses) {
				var name = address is GroupAddress group ? $"{group.Name} ({group.Members.Count})" : SenderBadge.NameOf ((MailboxAddress) address);
				var label = new TextBlock {
					Text = name.Length > 0 ? name : address.ToString (),
					TextTrimming = TextTrimming.CharacterEllipsis,
					VerticalAlignment = VerticalAlignment.Center,
					MaxWidth = 240
				};
				var icon = new Avalonia.Controls.Shapes.Path { Classes = { "glyph" } };
				var remove = new Button { Content = icon, MinHeight = 20, Padding = new Thickness (5, 0, 5, 0), Focusable = false };
				var contents = new StackPanel { Orientation = Orientation.Horizontal };
				var chip = new Border {
					Tag = address,
					Classes = { "recipient-chip" },
					BorderThickness = new Thickness (1),
					CornerRadius = new CornerRadius (3),
					Padding = new Thickness (2, 0, 0, 0),
					Margin = new Thickness (2),
					Child = contents
				};

				icon.Bind (Avalonia.Controls.Shapes.Path.DataProperty, icon.GetResourceObservable ("CloseGlyph"));
				ToolTip.SetTip (chip, address.ToString ());
				chip.Bind (Border.BorderBrushProperty, chip.GetResourceObservable ("SurfaceStrokeColorDefaultBrush"));
				AutomationProperties.SetName (remove, "Remove " + (address is GroupAddress ? name : address.ToString ()));

				remove.Click += (_, _) => {
					row.Children.Remove (chip);
					UpdateSendActions ();
					editVersion++;
					field.Focus ();
				};

				contents.Children.Add (RecipientAvatar (address));
				contents.Children.Add (label);
				contents.Children.Add (new RecipientLock ());
				contents.Children.Add (remove);
				row.Children.Insert (row.Children.Count - 1, chip);
			}

			field.Text = remainder;
			UpdateSendActions ();

			return true;
		}

		void OnRecipientKey (object? sender, KeyEventArgs e)
		{
			if (e.KeyModifiers != KeyModifiers.None)
				return;

			var field = (TextBox) sender!;

			if (e.Key == Key.Enter) {
				e.Handled = CommitRecipients (field);
			} else if (e.Key == Key.Back && string.IsNullOrEmpty (field.Text)) {
				var row = RecipientRow (field);

				if (row.Children.Count < 2 || row.Children[^2] is not Border { Tag: InternetAddress address } chip)
					return;

				row.Children.Remove (chip);
				field.SelectedText = ComposerMessage.FormatRecipient (address);
				e.Handled = true;
			}
		}

		void OnRecipientText (object? sender, TextInputEventArgs e)
		{
			var field = (TextBox) sender!;
			var text = field.Text ?? "";

			if (field.SelectionStart == field.SelectionEnd && field.CaretIndex == text.Length &&
				(e.Text == ";" || (e.Text == "," && Preferences.User.UseCommaRecipientSeparator)))
				e.Handled = CommitRecipients (field);
		}

		void OnRecipientRowClick (object? sender, PointerPressedEventArgs e)
		{
			if (e.Source == sender && sender is WrapPanel row && row.Children[^1] is TextBox field)
				e.Handled = field.Focus ();
		}
	}
}
