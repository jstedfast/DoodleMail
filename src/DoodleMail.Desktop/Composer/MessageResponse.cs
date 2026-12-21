// SPDX-License-Identifier: GPL-3.0-only

using System.Text;

using MimeKit;
using MimeKit.Text;
using MimeKit.Utils;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Selects how to address a response and include the original message.
	/// </summary>
	/// <remarks>
	/// Replies retain conversation headers and can quote a selection. Forwards leave recipients blank and
	/// either copy the message text or attach the original MIME message.
	/// </remarks>
	internal enum ResponseKind {
		/// <summary>
		/// Quote the message in a reply to its author or reply address.
		/// </summary>
		Reply,

		/// <summary>
		/// Also include the original To and Cc recipients, excluding the user's own addresses and duplicates.
		/// </summary>
		ReplyAll,

		/// <summary>
		/// Copy the original headers and text into an editable plain-text forward.
		/// </summary>
		Forward,

		/// <summary>
		/// Wrap the original message in a <see cref="MessagePart"/> to preserve its MIME structure.
		/// </summary>
		ForwardAttachment
	}

	/// <summary>
	/// Builds the initial MIME message for a reply or forward.
	/// </summary>
	/// <remarks>
	/// Reply addressing and conversation headers come from the original message, while the draft body may quote just the user's selected text.
	/// </remarks>
	internal static class MessageResponse
	{
		/// <summary>
		/// Creates the editable initial message; the composer supplies the sending identity.
		/// </summary>
		/// <remarks>
		/// ForwardAttachment embeds and takes ownership of the original. Disposing the
		/// response disposes the embedded message. Keep any caller-owned backing stream open
		/// and unchanged until the composer has finished serializing the attachment.
		/// </remarks>
		/// <param name="original">Original message to reply to or forward.</param>
		/// <param name="kind">Reply or forwarding mode.</param>
		/// <param name="selection">Optional selected text to quote in a reply.</param>
		/// <param name="ownAddresses">The user's addresses to exclude from reply recipients.</param>
		/// <returns>An editable MIME message for the composer.</returns>
		/// <exception cref="ArgumentNullException">
		/// The original message or address collection is null.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The response kind is not supported.
		/// </exception>
		internal static MimeMessage Create (MimeMessage original, ResponseKind kind, string? selection, IEnumerable<string> ownAddresses)
		{
			ArgumentNullException.ThrowIfNull (original);
			ArgumentNullException.ThrowIfNull (ownAddresses);
			if (!Enum.IsDefined (kind))
				throw new ArgumentOutOfRangeException (nameof (kind));

			bool reply = kind is ResponseKind.Reply or ResponseKind.ReplyAll;
			var subject = original.Subject?.Trim () ?? string.Empty;
			var prefix = reply ? "Re:" : "Fwd:";
			bool prefixed = subject.StartsWith (prefix, StringComparison.OrdinalIgnoreCase) ||
				(!reply && subject.StartsWith ("Fw:", StringComparison.OrdinalIgnoreCase));

			var message = new MimeMessage {
				Subject = prefixed ? subject : (prefix + " " + subject)
			};

			if (reply) {
				// Reply or Reply All
				AddRecipients (message, original, kind == ResponseKind.ReplyAll, ownAddresses);
				AddThreadHeaders (message, original);

				var text = string.IsNullOrEmpty (selection) ? OriginalText (original) : selection;
				var author = original.From.Count > 0 ? original.From.ToString () : original.Sender?.ToString () ?? "Sender";
				var attribution = original.Date == DateTimeOffset.MinValue ? $"{author} wrote:" : $"On {original.Date.ToLocalTime ():f}, {author} wrote:";
				var quoted = text.ReplaceLineEndings ("\n").TrimEnd ('\n').Replace ("\n", Environment.NewLine + "> ");

				message.Body = new TextPart ("plain") {
					Text = Environment.NewLine + Environment.NewLine + attribution + Environment.NewLine + "> " + quoted
				};
			} else if (kind == ResponseKind.ForwardAttachment) {
				// Forward as attachment
				message.Body = new Multipart ("mixed") {
					new TextPart ("plain") {
						Text = ""
					},
					new MessagePart {
						Message = original,
						ContentDisposition = new ContentDisposition (ContentDisposition.Attachment) {
							FileName = "Forwarded message.eml"
						}
					}
				};
			} else {
				// Forward
				var text = new StringBuilder ().AppendLine ().AppendLine ().AppendLine ("-----Original Message-----")
					.Append ("From: ").AppendLine (original.From.ToString ());

				if (original.Date != DateTimeOffset.MinValue)
					text.Append ("Sent: ").AppendLine (original.Date.ToLocalTime ().ToString ("f"));

				text.Append ("To: ").AppendLine (original.To.ToString ());

				if (original.Cc.Count > 0)
					text.Append ("Cc: ").AppendLine (original.Cc.ToString ());

				text.Append ("Subject: ").AppendLine (original.Subject).AppendLine ().Append (OriginalText (original));
				message.Body = new TextPart ("plain") { Text = text.ToString () };
			}

			return message;
		}

		static string OriginalText (MimeMessage original)
		{
			return original.TextBody ?? (original.HtmlBody is string html ? new HtmlToText ().Convert (html) : "");
		}

		static void AddUniqueRecipients (InternetAddressList target, IEnumerable<MailboxAddress> addresses, HashSet<string> seen)
		{
			foreach (var mailbox in addresses) {
				if (seen.Add (mailbox.Address))
					target.Add (mailbox);
			}
		}

		static void AddRecipients (MimeMessage response, MimeMessage original, bool all, IEnumerable<string> ownAddresses)
		{
			var seen = new HashSet<string> (ownAddresses, StringComparer.OrdinalIgnoreCase);
			var authors = original.ReplyTo.Count > 0 ? original.ReplyTo : original.From;

			AddUniqueRecipients (response.To, authors.Mailboxes, seen);

			if (authors.Count == 0 && original.Sender != null)
				AddUniqueRecipients (response.To, [original.Sender], seen);

			// A reply to a sent copy goes to its recipients, not back to the sending account.
			if (all || (response.To.Count == 0 && original.From.Mailboxes.Any (m => seen.Contains (m.Address))))
				AddUniqueRecipients (response.To, original.To.Mailboxes, seen);

			if (all)
				AddUniqueRecipients (response.Cc, original.Cc.Mailboxes, seen);
		}

		static void AddThreadHeaders (MimeMessage response, MimeMessage original)
		{
			StringBuilder references = new StringBuilder ();

			if (original.References.Count > 0) {
				// Note: to prevent the resulting References: header from getting overly long
				// in extended reply chains, only take the last ~9 msg-id tokens and add our
				// parent as the 10th msg-id.
				int take = Math.Min (original.References.Count, 9);

				foreach (var msgid in original.References.TakeLast (take)) {
					if (references.Length > 0)
						references.Append (' ');

					references.Append ($"<{msgid}>");
				}
			} else if (original.Headers[HeaderId.InReplyTo] is string inreplyto) {
				var parents = MimeUtils.EnumerateReferences (inreplyto).Take (2).ToArray ();

				if (parents.Length == 1)
					references.Append ($"<{parents[0]}>");
			}

			if (original.MessageId is string id) {
				if (references.Length > 0)
					references.Append (' ');

				references.Append ($"<{id}>");

				response.Headers[HeaderId.InReplyTo] = $"<{id}>";
				response.Headers[HeaderId.References] = references.ToString ();
			}
		}
	}
}
