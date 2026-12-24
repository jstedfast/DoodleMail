// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Reflection;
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

		static readonly string OwnType = typeof (ParserErrorLog).FullName!;
		static readonly string? OwnAssembly = typeof (ParserErrorLog).Assembly.GetName ().Name;
		static readonly HashSet<string?> LibraryAssemblies = [
			typeof (MimeMessage).Assembly.GetName ().Name, typeof (IMailFolder).Assembly.GetName ().Name, typeof (OfflineImapAccount).Assembly.GetName ().Name
		];

		static string? AssemblyNameOf (string? displayName)
		{
			try {
				return displayName is { Length: > 0 } ? new AssemblyName (displayName).Name : null;
			} catch (Exception ex) when (ex is FileLoadException or ArgumentException) {
				return null;
			}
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
					// DiagnosticMethodInfo stays available under trimming and Native AOT, unlike StackFrame.GetMethod.
					var method = DiagnosticMethodInfo.Create (frame);
					if (method?.DeclaringTypeName is not { } type || type == OwnType || AssemblyNameOf (method.DeclaringAssemblyName) is not { } assembly)
						continue;
					if (LibraryAssemblies.Contains (assembly))
						foundLibrary = true;
					else if (!foundLibrary || assembly != OwnAssembly)
						continue;

					frames.Add ($"{type}.{method.Name}");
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
								Trace.TraceWarning ("Doodle Mail parser log retention: {0}", ex.GetType ().Name);
							}
						}
					}
					file.WriteLine ($"{DateTime.UtcNow:O}\t{entry}");
					file.Flush ();
				}
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Doodle Mail parser log unavailable: {0}", ex.GetType ().Name);
			} finally {
				entries.Writer.TryComplete ();
				try {
					file?.Dispose ();
				} catch (IOException ex) {
					Trace.TraceWarning ("Doodle Mail parser log flush failed: {0}", ex.GetType ().Name);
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
