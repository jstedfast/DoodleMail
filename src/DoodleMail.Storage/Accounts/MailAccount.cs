// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Describes the incoming server, identity, and optional submission settings for a saved account.
	/// </summary>
	/// <remarks>
	/// Folder assignments use server folder names. The account identifier, not the login or display label,
	/// associates a queued message with its sending account. The incoming login may differ from the From address
	/// on a <see cref="MimeKit.MimeMessage"/> and from the username used for SMTP authentication.
	/// </remarks>
	/// <param name="Id">The stable account identifier.</param>
	/// <param name="Provider">The incoming service and sign-in flow.</param>
	/// <param name="Login">The incoming account username.</param>
	/// <param name="Host">The mail server hostname.</param>
	/// <param name="Port">The TCP port to connect to.</param>
	public sealed record MailAccount (Guid Id, MailHost Provider, string Login, string Host, int Port)
	{
		/// <summary>
		/// Gets the login and incoming hostname as a display label.
		/// </summary>
		/// <remarks>
		/// Intended for presentation. Persist the account ID rather than the label when associating a draft or submission with this identity.
		/// </remarks>
		/// <value>The label in the form <c>login (host)</c>.</value>
		public string Label {
			get {
				return $"{Login} ({Host})";
			}
		}

		/// <summary>
		/// Gets the configured email address, or null when only the login is known.
		/// </summary>
		/// <remarks>
		/// An incoming login can be a username rather than an email address. Configure this property when the From address differs from the login.
		/// </remarks>
		/// <value>The address to use when composing, or <see langword="null"/> to use the login.</value>
		public string? EmailAddress { get; init; }

		/// <summary>
		/// Gets the configured sender name; an empty string means no name was specified.
		/// </summary>
		/// <remarks>
		/// This name decorates the From mailbox; it is not an SMTP username and does not select credentials.
		/// </remarks>
		/// <value>The display name for the From header, without the address.</value>
		public string DisplayName { get; init; } = "";

		/// <summary>
		/// Gets the preferred From address on this device, or null to follow the provider's default.
		/// </summary>
		/// <remarks>
		/// This choice never changes the login, the submission credentials or the destination for sent mail.
		/// </remarks>
		public string? PreferredSender { get; init; }

		/// <summary>
		/// Gets the local account description shown in settings and the folder tree.
		/// </summary>
		/// <value>An optional label that is never included in outgoing mail.</value>
		public string Description { get; init; } = "";

		/// <summary>
		/// Gets the TLS requirement for the incoming connection.
		/// </summary>
		/// <remarks>
		/// The incoming TLS mode applies to the IMAP or POP3 connection. Changing it does not configure encryption for the outgoing SMTP endpoint.
		/// </remarks>
		/// <value>The security mode for IMAP or POP3; SMTP uses its own settings.</value>
		public ConnectionSecurity Security { get; init; }

		/// <summary>
		/// Gets the explicitly configured submission settings.
		/// </summary>
		/// <remarks>
		/// A custom relay can have a different hostname and authentication identity. Its protected password is stored separately in the account book.
		/// </remarks>
		/// <value>The SMTP endpoint and identity, or <see langword="null"/> if no explicit endpoint is saved.
		/// Supported providers can supply a default endpoint.</value>
		public SmtpSettings? Smtp { get; init; }

		/// <summary>
		/// Gets the selected server folder name for sent mail, or null if unassigned.
		/// </summary>
		/// <remarks>
		/// Persist the full name, not a translated UI label. IMAP servers without a discoverable
		/// Sent role can still use a folder explicitly selected by the user.
		/// </remarks>
		/// <value>The full remote Sent folder name, or <see langword="null"/>.</value>
		public string? Sent { get; init; }

		/// <summary>
		/// Gets whether the submission server saves its own Sent copy.
		/// </summary>
		/// <remarks>
		/// Enable this when the submission service creates its own Sent copy. It suppresses an additional client append, not SMTP delivery.
		/// </remarks>
		/// <value><see langword="true"/> to skip appending a second copy after SMTP acceptance.
		/// Gmail and Microsoft 365 accounts enable this by default.</value>
		public bool ServerSavesSent { get; init; } = Provider is MailHost.Gmail or MailHost.Microsoft365;

		/// <summary>
		/// Gets the selected server folder name for drafts, or null if unassigned.
		/// </summary>
		/// <remarks>
		/// The full server mailbox name can differ from its leaf label or be localized. An unassigned IMAP Drafts role must be configured before saving drafts for that account.
		/// </remarks>
		/// <value>The full remote Drafts folder name, or <see langword="null"/>.</value>
		public string? Drafts { get; init; }

		/// <summary>
		/// Gets the account's configured IMAP archive destination.
		/// </summary>
		/// <remarks>
		/// Use the full server mailbox name, not its display label. Leaving it unset allows the client
		/// to discover an archive destination; it does not guarantee that the server provides one.
		/// </remarks>
		/// <value>The full remote mailbox name, or <see langword="null"/> if no override is configured.</value>
		public string? Archive { get; init; }

		/// <summary>
		/// Gets whether the account's folder assignments have been configured.
		/// </summary>
		/// <remarks>
		/// A reviewed but unassigned role is intentional. Folder discovery must not silently replace that choice with a name-based suggestion.
		/// </remarks>
		/// <value><see langword="true"/> if the assignments have been reviewed, even if a role was explicitly left unassigned.</value>
		public bool FoldersConfigured { get; init; }
	}
}
