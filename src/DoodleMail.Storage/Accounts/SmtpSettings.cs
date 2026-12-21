// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Specifies how to connect to the outgoing mail server. Passwords are stored separately.
	/// </summary>
	/// <remarks>
	/// The outgoing host and username need not match the incoming account.
	/// A separately protected submission credential can be retrieved using <see cref="AccountBook.ReadSmtpCredential"/>.
	/// </remarks>
	/// <param name="Host">The mail server hostname.</param>
	/// <param name="Port">The TCP port to connect to.</param>
	/// <param name="Security">The TLS requirement for submission.</param>
	/// <param name="Username">The SMTP username.</param>
	public sealed record SmtpSettings (string Host, int Port, ConnectionSecurity Security, string Username);
}
