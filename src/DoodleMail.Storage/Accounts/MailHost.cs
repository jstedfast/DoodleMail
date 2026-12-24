// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Identifies the incoming service and sign-in flow for an account.
	/// </summary>
	/// <remarks>
	/// Gmail and Microsoft 365 use IMAP with provider-specific OAuth sign-in. POP3 has
	/// no server folder hierarchy, so Doodle Mail files its drafts and sent messages locally.
	/// </remarks>
	public enum MailHost
	{
		/// <summary>
		/// Microsoft-hosted IMAP with Microsoft identity authentication.
		/// </summary>
		Microsoft365,

		/// <summary>
		/// Gmail IMAP with Google authentication.
		/// </summary>
		Gmail,

		/// <summary>
		/// An IMAP server configured with a username and password.
		/// </summary>
		Other,

		/// <summary>
		/// A POP3 server from which messages can be imported into the local Inbox.
		/// </summary>
		Pop3
	}
}
