// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using MailKit;
using MailKit.Net.Imap.Offline;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Records distinct first-chance parsing failures involving MimeKit or MailKit.
	/// </summary>
	/// <remarks>
	/// The normal log records exception types and selected method names. Developer mode additionally records exception messages and MimeKit parse offsets.
	/// </remarks>
	internal sealed class ParserErrorLog : IDisposable
	{
		[ThreadStatic]
		static bool capturing;
		readonly Channel<string> entries = Channel.CreateBounded<string> (64);
		readonly bool includeDetails;
		readonly Task writer;

		/// <summary>
		/// Starts collecting first-chance parser failures for diagnostic logging.
		/// </summary>
		/// <remarks>
		/// Subscribes to process-wide notifications immediately. The writer creates a file only when it processes a qualifying failure; dispose to unsubscribe.
		/// </remarks>
		/// <param name="directory">Directory for the rotating parser diagnostic files.</param>
		internal ParserErrorLog (string directory)
		{
			includeDetails = DeveloperMode.IsEnabled;
			writer = Task.Run (() => WriteAsync (directory));
			AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;
		}

		void OnFirstChanceException (object? sender, FirstChanceExceptionEventArgs e)
		{
			if (capturing || e.Exception is not (FormatException or ArgumentException or ProtocolException))
				return;

			capturing = true;
			try {
				// A first-chance exception hasn't unwound yet. Capture the throwing thread,
				// not Exception.StackTrace, and retain only method names from known assemblies.
				var frames = new List<string> ();
				bool foundLibrary = false;
				foreach (var frame in new StackTrace (false).GetFrames ()) {
					var method = frame.GetMethod ();
					if (method?.DeclaringType is not { } type || type == typeof (ParserErrorLog))
						continue;
					if (type.Assembly == typeof (MimeMessage).Assembly ||
						type.Assembly == typeof (IMailFolder).Assembly ||
						type.Assembly == typeof (OfflineImapAccount).Assembly)
						foundLibrary = true;
					else if (!foundLibrary || type.Assembly != typeof (ParserErrorLog).Assembly)
						continue;

					frames.Add ($"{type.FullName}.{method.Name}");
					if (frames.Count == 32)
						break;
				}

				if (foundLibrary) {
					var entry = $"{e.Exception.GetType ().FullName}\t{string.Join (" <- ", frames)}";
					if (includeDetails) {
						var message = e.Exception.Message;
						if (message.Length > 4096)
							message = message[..4096] + "…";
						entry += "\t" + message.Replace ("\\", "\\\\").Replace ("\t", "\\t").Replace ("\r", "\\r").Replace ("\n", "\\n");
						entry += e.Exception is ParseException parse ? $"\t{parse.TokenIndex}\t{parse.ErrorIndex}" : "\t\t";
					}
					entries.Writer.TryWrite (entry);
				}
			} finally {
				capturing = false;
			}
		}

		async Task WriteAsync (string directory)
		{
			var seen = new HashSet<string> (StringComparer.Ordinal);
			StreamWriter? file = null;
			try {
				await foreach (var entry in entries.Reader.ReadAllAsync ().ConfigureAwait (false)) {
					if (seen.Count >= 128 || !seen.Add (entry))
						continue;
					if (file == null) {
						Directory.CreateDirectory (directory);
						var path = Path.Combine (directory, $"parser-errors-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Environment.ProcessId}.tsv");
						file = new StreamWriter (new FileStream (path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
						file.WriteLine (includeDetails ? "utc\texception\tstack\tmessage\ttoken_index\terror_index" : "utc\texception\tstack");
						foreach (var old in Directory.GetFiles (directory, "parser-errors-*.tsv").OrderDescending (StringComparer.Ordinal).Skip (8)) {
							try {
								File.Delete (old);
							} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
								Trace.TraceWarning ("DoodleMail parser log retention: {0}", ex.GetType ().Name);
							}
						}
					}
					file.WriteLine ($"{DateTime.UtcNow:O}\t{entry}");
					file.Flush ();
				}
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("DoodleMail parser log unavailable: {0}", ex.GetType ().Name);
			} finally {
				entries.Writer.TryComplete ();
				try {
					file?.Dispose ();
				} catch (IOException ex) {
					Trace.TraceWarning ("DoodleMail parser log flush failed: {0}", ex.GetType ().Name);
				}
			}
		}

		/// <summary>
		/// Unsubscribes from exception notifications and allows up to two seconds for queued entries to drain.
		/// </summary>
		/// <remarks>
		/// Stops collecting new failures before signaling the background writer; a slow flush need not hold up shutdown indefinitely.
		/// </remarks>
		public void Dispose ()
		{
			AppDomain.CurrentDomain.FirstChanceException -= OnFirstChanceException;
			entries.Writer.TryComplete ();
			writer.Wait (TimeSpan.FromSeconds (2));
		}
	}
}
