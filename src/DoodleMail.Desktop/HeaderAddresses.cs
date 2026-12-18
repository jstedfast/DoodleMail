// SPDX-License-Identifier: GPL-3.0-only

using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Keeps the original From, To and Cc lists so the reader can display names without losing mailbox identities or groups.
	/// </summary>
	internal sealed record HeaderAddresses (InternetAddressList From, InternetAddressList To, InternetAddressList Cc)
	{
		/// <summary>
		/// Gets the mailbox addressed by a zero-based header button index, in From, To, Cc order.
		/// </summary>
		internal MailboxAddress? MailboxAt (int index) => From.Mailboxes.Concat (To.Mailboxes).Concat (Cc.Mailboxes).ElementAtOrDefault (index);

		/// <summary>
		/// Yields mailbox labels interleaved with non-interactive separators and group labels.
		/// </summary>
		internal static IEnumerable<(string Text, MailboxAddress? Mailbox)> Parts (InternetAddressList list)
		{
			for (int i = 0; i < list.Count; i++) {
				if (i > 0)
					yield return (", ", null);

				if (list[i] is MailboxAddress mailbox) {
					yield return (string.IsNullOrWhiteSpace (mailbox.Name) ? mailbox.Address : mailbox.Name, mailbox);
				} else if (list[i] is GroupAddress group) {
					yield return (group.Name + (group.Members.Count > 0 ? ": " : ":"), null);

					foreach (var part in Parts (group.Members))
						yield return part;

					yield return (";", null);
				}
			}
		}
	}
}
