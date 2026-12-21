// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Specifies when to negotiate TLS with a mail server.
	/// </summary>
	/// <remarks>
	/// <see cref="StartTls"/> requires a successful TLS upgrade; it is not opportunistic.
	/// In MailKit terms, this corresponds to <see cref="MailKit.Security.SecureSocketOptions.StartTls"/>,
	/// not <see cref="MailKit.Security.SecureSocketOptions.StartTlsWhenAvailable"/>.
	/// </remarks>
	public enum ConnectionSecurity
	{
		/// <summary>
		/// Negotiate TLS as soon as the connection is established.
		/// </summary>
		SslTls = 0,

		/// <summary>
		/// Require the server to upgrade the connection to TLS before authentication.
		/// </summary>
		StartTls = 1,

		/// <summary>
		/// Connect without TLS; credentials and messages may be exposed.
		/// </summary>
		None = 2
	}
}
