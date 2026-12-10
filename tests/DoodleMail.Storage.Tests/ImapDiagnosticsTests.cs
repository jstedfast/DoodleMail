// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MailKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[NonParallelizable]
	[TestFixture]
	public class ImapDiagnosticsTests
	{
		[TestCase (null, null)]
		[TestCase ("1", null)]
		[TestCase (null, "1")]
		[TestCase ("1", "1")]
		public void CaptureRequiresBothSwitchesAndStopsAtLimit (string? developer, string? trace)
		{
			const string modeKey = "DOODLEMAIL_DEVELOPER";
			const string traceKey = "DOODLEMAIL_IMAP_PROTOCOL_LOG";
			var oldMode = Environment.GetEnvironmentVariable (modeKey);
			var oldTrace = Environment.GetEnvironmentVariable (traceKey);
			string? path = null;

			try {
				Environment.SetEnvironmentVariable (modeKey, developer);
				Environment.SetEnvironmentVariable (traceKey, trace);
				using var client = ImapDiagnostics.CreateClient ();

				if (developer != "1" || trace != "1") {
					Assert.That (client.ProtocolLogger, Is.Not.InstanceOf<ProtocolLogger> ());
					return;
				}

				var logger = (ProtocolLogger) client.ProtocolLogger;
				var stream = (FileStream) logger.Stream;
				var payload = new byte[8 * 1024 * 1024];
				path = stream.Name;

				Assert.That (logger.RedactSecrets, Is.True);
				logger.LogConnect (new Uri ("imaps://example.invalid"));
				logger.LogServer (payload, 0, payload.Length);
				logger.LogClient ("DONE\r\n"u8.ToArray (), 0, 6);
				Assert.That (stream.Length, Is.EqualTo (payload.Length));
				client.Dispose ();

				using var reader = File.OpenText (path);
				Assert.That (reader.ReadLine (), Does.Match (@"\d{2}:\d{2}:\d{2}\.\d{3}Z"));
				Assert.That (reader.ReadToEnd (), Does.EndWith ("[IMAP transcript size limit reached]\r\n"));
			} finally {
				Environment.SetEnvironmentVariable (modeKey, oldMode);
				Environment.SetEnvironmentVariable (traceKey, oldTrace);
				if (path != null)
					File.Delete (path);
			}
		}
	}
}
