// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MailKit.Net.Imap;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Records elapsed times and row counts for stages of one desktop action.
	/// </summary>
	/// <remarks>
	/// Stage names describe code paths, not message or account data. Records are queued without blocking the action.
	/// </remarks>
	internal sealed class ActionTiming : IDisposable
	{
		static readonly Channel<string> lines = Channel.CreateBounded<string> (1024);
		static readonly Task writer = Task.Run (WriteAsync);
		static readonly AsyncLocal<ActionTiming?> current = new AsyncLocal<ActionTiming?> ();
		static readonly ConditionalWeakTable<ImapClient, ActionTiming> connections = new ConditionalWeakTable<ImapClient, ActionTiming> ();
		static readonly MeterListener imapTransport = new MeterListener ();
		static readonly ActivityListener uidPages = new ActivityListener {
			ShouldListenTo = source => source.Name == "MailKit.Net.Imap.Offline.UidPage",
			Sample = (ref ActivityCreationOptions<ActivityContext> _) => current.Value?.action == "imap.connection" ?
				ActivitySamplingResult.AllData : ActivitySamplingResult.None,
			ActivityStopped = activity => current.Value?.Record (activity.OperationName, activity.Duration.TotalMilliseconds)
		};
		static long nextId, dropped;
		readonly long id = Interlocked.Increment (ref nextId);
		readonly long started = Stopwatch.GetTimestamp ();
		readonly string action;
		IDisposable? context;

		static ActionTiming ()
		{
			ActivitySource.AddActivityListener (uidPages);

			imapTransport.InstrumentPublished = static (instrument, listener) => {
				if (instrument.Meter.Name == MailKit.Telemetry.ImapClient.MeterName &&
					instrument.Name == "mailkit.net.imap.client.connection.duration")
					listener.EnableMeasurementEvents (instrument);
			};

			imapTransport.SetMeasurementEventCallback<double> (static (_, _, tags, _) => {
				foreach (var tag in tags) {
					if (tag.Key != "error.type" || tag.Value is not string reason)
						continue;

					using var fallback = current.Value == null ? Start ("imap.transport") : null;

					(current.Value ?? fallback!).Mark ($"transport.thread-{Environment.CurrentManagedThreadId}.{reason}");
				}
			});

			imapTransport.Start ();

			MailKit.Telemetry.ImapClient.Configure ();
		}

		ActionTiming (string action)
		{
			this.action = action;
			Mark ("start");
		}

		// Names must describe code paths, never user input or mail data.
		/// <summary>
		/// Starts a diagnostic action without changing the active timing scope.
		/// </summary>
		/// <remarks>
		/// Use this for an action passed explicitly between operations. Action names are logged and must not contain mail or user data.
		/// </remarks>
		/// <param name="action">Code-path label for the action.</param>
		/// <returns>The action to mark and dispose when finished.</returns>
		internal static ActionTiming Start (string action)
		{
			return new ActionTiming (action);
		}

		/// <summary>
		/// Gets the process-local diagnostic action for one IMAP client, independent of the current UI action.
		/// </summary>
		/// <param name="client">The client whose operations should share a timing identifier.</param>
		/// <returns>The shared timing for that client. The association does not keep the client alive.</returns>
		internal static ActionTiming Connection (ImapClient client)
		{
			return connections.GetValue (client, static _ => Start ("imap.connection"));
		}

		/// <summary>
		/// Records a new reader or sync client's role and subsequent disconnect without logging its endpoint.
		/// </summary>
		/// <param name="client">The caller-owned client whose disconnect events should be recorded.</param>
		/// <param name="role">A code-path label free of account, server and message data.</param>
		internal static void TrackConnection (ImapClient client, string role)
		{
			var timing = Connection (client);

			timing.Mark (role);
			client.Disconnected += (_, e) => {
				timing.Mark (e.IsRequested ? "disconnect.requested" : "disconnect.unexpected");

				if (!e.IsRequested) {
					// MailKit records the transport metric immediately before raising this event on the same thread.
					var scope = current.Value;

					timing.Mark ($"disconnect.thread-{Environment.CurrentManagedThreadId}.{scope?.action ?? "unscoped"}.{scope?.id}");
				}
			};
		}

		/// <summary>
		/// Starts an action and makes it current for asynchronous work.
		/// </summary>
		/// <remarks>
		/// Dispose in the same logical scope to restore its predecessor.
		/// </remarks>
		/// <param name="action">Diagnostic label without user or message data.</param>
		/// <returns>The active action scope.</returns>
		internal static ActionTiming Begin (string action)
		{
			var timing = Start (action);
			timing.context = timing.Activate ();
			return timing;
		}

		/// <summary>
		/// Restores the previous timing context when a scoped action ends.
		/// </summary>
		/// <remarks>
		/// Nested operations can record timings against the active action without losing the enclosing action when control returns to it.
		/// </remarks>
		sealed class Context : IDisposable
		{
			readonly ActionTiming? previous;

			/// <summary>
			/// Remembers which timing scope to restore on exit.
			/// </summary>
			/// <remarks>
			/// The previous action is borrowed, not ended when the nested scope exits.
			/// </remarks>
			/// <param name="previous">The enclosing asynchronous scope, or null if none was active.</param>
			public Context (ActionTiming? previous)
			{
				this.previous = previous;
			}

			/// <summary>
			/// Restores the previous timing scope in this asynchronous context.
			/// </summary>
			/// <remarks>
			/// Dispose nested contexts in reverse activation order so subsequent marks reach the enclosing action.
			/// </remarks>
			public void Dispose ()
			{
				current.Value = previous;
			}
		}

		/// <summary>
		/// Makes this action current in the calling asynchronous context.
		/// </summary>
		/// <remarks>
		/// The scope controls where implicit measurements go; it does not control the lifetime of the action itself.
		/// </remarks>
		/// <returns>A scope that restores the previous action on disposal.</returns>
		internal IDisposable Activate ()
		{
			var scope = new Context (current.Value);
			current.Value = this;
			return scope;
		}

		/// <summary>
		/// Measures a named phase of an action.
		/// </summary>
		/// <remarks>
		/// The interval begins when the phase is created and ends on disposal, so a using scope can include time spent awaiting asynchronous work.
		/// </remarks>
		sealed class Phase : IDisposable
		{
			readonly ActionTiming owner;
			readonly string name;
			readonly int? requested;
			readonly long begin = Stopwatch.GetTimestamp ();

			/// <summary>
			/// Starts measuring a named part of an action.
			/// </summary>
			/// <remarks>
			/// The phase remains attached to this owner even if the active timing scope changes.
			/// </remarks>
			/// <param name="owner">The action that will receive the elapsed time.</param>
			/// <param name="name">A diagnostic code-path label without user or message data.</param>
			/// <param name="requested">Number of input rows, when known.</param>
			public Phase (ActionTiming owner, string name, int? requested)
			{
				this.owner = owner;
				this.name = name;
				this.requested = requested;
			}

			/// <summary>
			/// Records the phase duration against its owning action.
			/// </summary>
			/// <remarks>
			/// Dispose once at the end of the measured work; each call emits a measurement.
			/// </remarks>
			public void Dispose ()
			{
				owner.Record (name, Stopwatch.GetElapsedTime (begin).TotalMilliseconds, requested: requested);
			}
		}

		/// <summary>
		/// Starts a timed phase of the current action, if one is active.
		/// </summary>
		/// <remarks>
		/// A using scope includes time spent awaiting work before disposal.
		/// </remarks>
		/// <param name="name">Diagnostic phase name without user data.</param>
		/// <param name="requested">Number of input rows, when known.</param>
		/// <returns>A phase to dispose, or null outside an active action.</returns>
		internal static IDisposable? Measure (string name, int? requested = null)
		{
			return current.Value is { } owner ? new Phase (owner, name, requested) : null;
		}

		/// <summary>
		/// Records the message count observed when selecting a mailbox.
		/// </summary>
		/// <remarks>
		/// No record is emitted when mailbox selection runs outside an active action.
		/// </remarks>
		/// <param name="count">Number of messages in the selected mailbox.</param>
		internal static void FolderSelected (int count)
		{
			current.Value?.Mark ("mailbox-selected", folderCount: count);
		}

		/// <summary>
		/// Awaits a unit of work and records its elapsed time against the current action.
		/// </summary>
		/// <remarks>
		/// The work runs even without an active action. Failures propagate; an active action still records elapsed time when work fails.
		/// </remarks>
		/// <typeparam name="T">Type produced by the measured operation.</typeparam>
		/// <param name="name">Diagnostic phase name without user data.</param>
		/// <param name="work">Operation to invoke once.</param>
		/// <param name="folderCount">Optional size of the mailbox.</param>
		/// <param name="requested">Optional number of rows requested.</param>
		/// <param name="returned">Optional function counting rows in a successful result.</param>
		/// <returns>The result of the measured operation.</returns>
		internal static async Task<T> MeasureAsync<T> (string name, Func<Task<T>> work, int? folderCount = null,
			int? requested = null, Func<T, int>? returned = null)
		{
			var owner = current.Value;
			var begin = Stopwatch.GetTimestamp ();
			int? rows = null;

			try {
				var result = await work ().ConfigureAwait (false);

				rows = returned?.Invoke (result);

				return result;
			} finally {
				owner?.Record (name, Stopwatch.GetElapsedTime (begin).TotalMilliseconds, folderCount, requested, rows);
			}
		}

		/// <summary>
		/// Records a milestone and any known counts for this action.
		/// </summary>
		/// <remarks>
		/// A milestone records elapsed time since the action began, not a separate phase duration. Leave unknown counts unset.
		/// </remarks>
		/// <param name="stage">Code-path label without user or message data.</param>
		/// <param name="folderCount">Number of messages in the mailbox.</param>
		/// <param name="requested">Number of rows requested.</param>
		/// <param name="returned">Number of rows obtained.</param>
		/// <param name="messageBytes">Size of the message in bytes, if known.</param>
		internal void Mark (string stage, int? folderCount = null, int? requested = null, int? returned = null, long? messageBytes = null)
		{
			Record (stage, null, folderCount, requested, returned, messageBytes);
		}

		/// <summary>
		/// Records a stage duration from a monotonic timestamp, including time spent waiting for dispatch.
		/// </summary>
		/// <param name="stage">The code-path label for the measured stage.</param>
		/// <param name="timestamp">The value of <see cref="Stopwatch.GetTimestamp"/> captured when the stage began.</param>
		internal void MarkSince (string stage, long timestamp)
		{
			Record (stage, Stopwatch.GetElapsedTime (timestamp).TotalMilliseconds);
		}

		/// <summary>
		/// Records cumulative work time and row counts across several local page probes.
		/// </summary>
		/// <param name="stage">The code-path label for the scan.</param>
		/// <param name="elapsed">The combined duration of the probes.</param>
		/// <param name="requested">The total number of rows requested.</param>
		/// <param name="returned">The total number of rows found.</param>
		internal void MarkScan (string stage, TimeSpan elapsed, int requested, int returned)
		{
			Record (stage, elapsed.TotalMilliseconds, requested: requested, returned: returned);
		}

		void Record (string stage, double? phaseMs, int? folderCount = null, int? requested = null, int? returned = null, long? messageBytes = null)
		{
			var line = string.Create (CultureInfo.InvariantCulture,
				$"{DateTime.UtcNow:O}\t{id}\t{action}\t{stage}\t{Stopwatch.GetElapsedTime (started).TotalMilliseconds:F1}\t{phaseMs:F1}\t{folderCount}\t{requested}\t{returned}\t{messageBytes}");

			if (!lines.Writer.TryWrite (line))
				Interlocked.Increment (ref dropped);
		}

		/// <summary>
		/// Restores any enclosing context and records the end of the action.
		/// </summary>
		/// <remarks>
		/// Only actions created by <see cref="Begin"/> own an implicit activation scope.
		/// </remarks>
		public void Dispose ()
		{
			context?.Dispose ();
			Mark ("end");
		}

		/// <summary>
		/// Stops accepting timing records and waits briefly for the writer.
		/// </summary>
		/// <remarks>
		/// Intended for application shutdown; draining the queue is limited to two seconds.
		/// </remarks>
		internal static void Shutdown ()
		{
			uidPages.Dispose ();
			imapTransport.Dispose ();
			lines.Writer.TryComplete ();
			writer.Wait (TimeSpan.FromSeconds (2));
		}

		static async Task WriteAsync ()
		{
			var dir = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Logs");
			StreamWriter? file = null;

			try {
				Directory.CreateDirectory (dir);

				while (await lines.Reader.WaitToReadAsync ().ConfigureAwait (false)) {
					if (file == null || file.BaseStream.Length >= 1024 * 1024) {
						file?.Dispose ();

						var path = Path.Combine (dir, $"actions-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Environment.ProcessId}.tsv");

						file = new StreamWriter (new FileStream (path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
						file.WriteLine ("utc\tid\taction\tstage\telapsed_ms\tphase_ms\tfolder_count\trequested\treturned\tmessage_bytes");

						foreach (var old in Directory.GetFiles (dir, "actions-*.tsv").OrderDescending (StringComparer.Ordinal).Skip (8)) {
							try {
								File.Delete (old);
							} catch (IOException ex) {
								Trace.TraceWarning ("Doodle Mail timing log retention: {0}", ex.GetType ().Name);
							}
						}
					}

					long lost = Interlocked.Exchange (ref dropped, 0);

					if (lost != 0)
						file.WriteLine (FormattableString.Invariant ($"# dropped {lost} timing records"));

					for (int i = 0; i < 128 && lines.Reader.TryRead (out var line); i++) {
						Debug.WriteLine (line);
						file.WriteLine (line);
					}

					file.Flush ();
				}
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Doodle Mail timing log unavailable: {0}", ex.GetType ().Name);
			} finally {
				lines.Writer.TryComplete ();

				try {
					file?.Dispose ();
				} catch (IOException ex) {
					Trace.TraceWarning ("Doodle Mail timing log flush failed: {0}", ex.GetType ().Name);
				}
			}
		}
	}
}
