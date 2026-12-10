// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using MailKit;
using MailKit.Net.Imap;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Applies the desktop protocol tracing policy to new IMAP connections.
	/// </summary>
	internal static class ImapDiagnostics
	{
		/// <summary>
		/// Creates an IMAP client with a private local transcript only when both diagnostic switches are enabled.
		/// </summary>
		/// <remarks>
		/// Disposing the client closes its transcript. Authentication secrets are redacted, not message data.
		/// </remarks>
		/// <returns>A disconnected client owned by the caller.</returns>
		internal static ImapClient CreateClient ()
		{
			if (!DeveloperMode.IsEnabled || Environment.GetEnvironmentVariable ("DOODLEMAIL_IMAP_PROTOCOL_LOG") != "1")
				return new ImapClient ();

			var directory = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Logs");
			var name = $"imap-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}-{Guid.NewGuid ():N}.log";

			Directory.CreateDirectory (directory);

			var logger = new ProtocolLogger (new Transcript (Path.Combine (directory, name))) {
				LogTimestamps = true,
				TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ",
				RedactSecrets = true
			};

			return new ImapClient (logger);
		}

		sealed class Transcript : FileStream
		{
			static readonly byte[] truncated = "\r\n[IMAP transcript size limit reached]\r\n"u8.ToArray ();
			const int Limit = 8 * 1024 * 1024;
			int remaining = Limit - truncated.Length;

			/// <summary>
			/// Opens a new transcript without overwriting an existing capture.
			/// </summary>
			/// <param name="path">Path of the new capture file.</param>
			internal Transcript (string path) : base (path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)
			{
			}

			/// <summary>
			/// Writes protocol data up to the transcript limit, then records truncation once without interrupting mail traffic.
			/// </summary>
			/// <param name="buffer">Formatted transcript bytes from the protocol logger.</param>
			/// <param name="offset">Zero-based offset of the first byte to record.</param>
			/// <param name="count">Number of bytes offered for recording.</param>
			public override void Write (byte[] buffer, int offset, int count)
			{
				if (remaining < 0)
					return;

				int take = Math.Min (remaining, count);

				base.Write (buffer, offset, take);

				remaining -= take;

				if (take < count) {
					base.Write (truncated, 0, truncated.Length);
					remaining = -1;
				}
			}

			/// <summary>
			/// Writes a protocol separator within the same size limit as a buffer.
			/// </summary>
			/// <param name="value">Byte offered for recording.</param>
			public override void WriteByte (byte value)
			{
				Write ([value], 0, 1);
			}
		}
	}
}
