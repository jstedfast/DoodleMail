// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Diagnostics;

using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Dispatches due messages and retries outstanding folder filing for one archive.
	/// </summary>
	/// <remarks>
	/// SMTP acceptance and filing are separate durable steps. Recovering an accepted message retries the Sent copy, not SMTP submission.
	/// </remarks>
	internal sealed class OutboxDispatcher
	{
		static readonly TimeSpan rescan = TimeSpan.FromSeconds (30);

		readonly Func<Guid, Guid, CancellationToken, Task<(uint Validity, uint Uid)?>>? uploadDraft;
		readonly Func<Guid, Guid, bool, CancellationToken, Task<bool>>? fileRemote;
		readonly Func<ReplyTarget, CancellationToken, Task<bool>>? answerRemote;
		readonly Func<DraftRevision, CancellationToken, Task>? deleteDraft;
		readonly Func<OutboxSubmission, CancellationToken, Task> send;
		readonly SemaphoreSlim signal = new SemaphoreSlim (0, 1);
		readonly Func<Exception, bool> expectedFailure;
		readonly Action<ReplyTarget>? answered;
		readonly Action<string, bool> report;
		readonly LocalStore store;
		readonly string lockPath;

		/// <summary>
		/// Configures dispatch and filing callbacks for a single local archive.
		/// </summary>
		/// <remarks>
		/// The archive directory supplies a cross-process ownership lock. Construction does not start delivery;
		/// call <see cref="RunAsync"/> to begin claiming due work. The caller owns the store and must keep it
		/// available until the dispatch task completes.
		/// </remarks>
		/// <param name="store">Local store containing submissions and filing state.</param>
		/// <param name="archiveDirectory">Directory shared by instances using the same archive.</param>
		/// <param name="send">Submits a claimed item and completes successfully only after acceptance.</param>
		/// <param name="report">Receives a status message and whether it reports success.</param>
		/// <param name="expectedFailure">Classifies failures that should be reported and handled by the dispatcher.</param>
		/// <param name="fileRemote">Optional callback taking the archive ID, account ID, draft flag and cancellation token. False selects local Sent filing but leaves a remote draft pending.</param>
		/// <param name="answerRemote">Marks the original IMAP membership, returning false if the captured target no longer exists.</param>
		/// <param name="answered">Notifies the list after the original membership has been marked.</param>
		/// <param name="uploadDraft">Uploads to the pinned destination; returns null for canceled work or (0,0) if filed without APPENDUID.</param>
		/// <param name="deleteDraft">Removes only the supplied UID in its captured mailbox generation.</param>
		internal OutboxDispatcher (LocalStore store, string archiveDirectory, Func<OutboxSubmission, CancellationToken, Task> send,
			Action<string, bool> report, Func<Exception, bool> expectedFailure,
			Func<Guid, Guid, bool, CancellationToken, Task<bool>>? fileRemote = null,
			Func<ReplyTarget, CancellationToken, Task<bool>>? answerRemote = null, Action<ReplyTarget>? answered = null,
			Func<Guid, Guid, CancellationToken, Task<(uint Validity, uint Uid)?>>? uploadDraft = null,
			Func<DraftRevision, CancellationToken, Task>? deleteDraft = null)
		{
			lockPath = Path.Combine (archiveDirectory, "outbox.lock");

			this.store = store;
			this.send = send;
			this.fileRemote = fileRemote;
			this.answerRemote = answerRemote;
			this.answered = answered;
			this.uploadDraft = uploadDraft;
			this.deleteDraft = deleteDraft;
			this.report = report;
			this.expectedFailure = expectedFailure;
		}

		void OnQueued (object? sender, EventArgs e)
		{
			lock (signal) {
				if (signal.CurrentCount == 0)
					signal.Release ();
			}
		}

		FileStream? TryOwnQueue ()
		{
			try {
				return new FileStream (lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
			} catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) {
				return null; // Another Doodle Mail instance is responsible for this archive.
			}
		}

		/// <summary>
		/// Processes due submissions and pending filing until the dispatcher is stopped.
		/// </summary>
		/// <remarks>
		/// Only the archive lock owner dispatches. A known SMTP acceptance is recorded before filing; an unconfirmed
		/// send is left for review rather than automatically retried. Cancellation releases the lock and removes the
		/// queue notification handler. Pending uploads, filing and draft cleanup remain in the archive for the next run.
		/// </remarks>
		/// <param name="cancellationToken">Cancellation token for dispatch, filing, and waits between queue scans.</param>
		/// <returns>A task that normally completes when cancellation stops the loop.</returns>
		internal async Task RunAsync (CancellationToken cancellationToken)
		{
			store.SubmissionQueued += OnQueued;

			try {
				while (!cancellationToken.IsCancellationRequested) {
					try {
						using var owner = TryOwnQueue ();

						if (owner != null) {
							store.RecoverSubmissions ();
							await DispatchAsync (cancellationToken).ConfigureAwait (false);
						}
					} catch (Exception ex) when (expectedFailure (ex) && !cancellationToken.IsCancellationRequested) {
						report ("Cannot process Outbox: " + ex.Message, false);
					}

					await signal.WaitAsync (rescan, cancellationToken).ConfigureAwait (false);
				}
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			} finally {
				store.SubmissionQueued -= OnQueued;
			}
		}

		async Task DispatchAsync (CancellationToken cancellationToken)
		{
			var attemptedCleanup = new HashSet<DraftRevision> ();
			var attemptedDrafts = new HashSet<Guid> ();
			long lastScan = 0;

			while (true) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (lastScan == 0 || Stopwatch.GetElapsedTime (lastScan) >= rescan) {
					lastScan = Stopwatch.GetTimestamp ();
					attemptedCleanup.Clear ();
					attemptedDrafts.Clear ();

					foreach (var pending in store.GetPendingAnswered ()) {
						cancellationToken.ThrowIfCancellationRequested ();
						await AnswerAsync (pending.EmailId, pending.Target, cancellationToken).ConfigureAwait (false);
					}

					foreach (var id in store.GetAcceptedSubmissions ()) {
						cancellationToken.ThrowIfCancellationRequested ();

						if (store.GetSubmission (id) is { } accepted)
							await FileAsync (id, accepted.AccountId, false, cancellationToken).ConfigureAwait (false);
					}
				}

				var item = store.ClaimDueSubmission (DateTimeOffset.UtcNow);

				if (item == null) {
					foreach (var draft in store.GetRemoteDrafts ()) {
						cancellationToken.ThrowIfCancellationRequested ();

						if (attemptedDrafts.Add (draft.EmailId))
							await FileAsync (draft.EmailId, draft.AccountId, true, cancellationToken).ConfigureAwait (false);
					}

					if (deleteDraft != null) {
						foreach (var revision in store.GetDraftCleanup ()) {
							cancellationToken.ThrowIfCancellationRequested ();

							if (!attemptedCleanup.Add (revision))
								continue;

							try {
								await deleteDraft (revision, cancellationToken).ConfigureAwait (false);
								store.CompleteDraftCleanup (revision);
								report ("Previous draft removed.", true);
							} catch (Exception ex) when (!cancellationToken.IsCancellationRequested && expectedFailure (ex)) {
								report ("Previous draft cleanup will be retried: " + ex.Message, false);
							}
						}
					}

					// Recheck periodically for clock changes, wake from sleep and other instances' inserts.
					var delay = store.NextSubmissionTime () - DateTimeOffset.UtcNow ?? rescan;

					if (delay > TimeSpan.Zero)
						await signal.WaitAsync (delay < rescan ? delay : rescan, cancellationToken).ConfigureAwait (false);

					continue;
				}

				try {
					await send (item, cancellationToken).ConfigureAwait (false);
				} catch (Exception ex) when (expectedFailure (ex) || ex is OperationCanceledException) {
					store.FailSubmission (item.EmailId, ex is OperationCanceledException
						? "Delivery was interrupted. Check whether the message arrived before retrying." : ex.Message);
					report ("Delivery not confirmed. Review the message in Outbox before retrying.", false);
					continue;
				}

				// Do not abandon the known outcome on a transient write failure or try SMTP again.
				ReplyTarget? target;

				while (true) {
					try {
						target = store.AcceptSubmission (item.EmailId);
						break;
					} catch (Exception ex) when (expectedFailure (ex)) {
						report ("SMTP accepted a message, but recording acceptance failed: " + ex.Message, false);
						await Task.Delay (rescan, cancellationToken).ConfigureAwait (false);
					}
				}

				if (target?.LocalMailboxId != null)
					answered?.Invoke (target);
				else if (target != null)
					await AnswerAsync (item.EmailId, target, cancellationToken).ConfigureAwait (false);

				await FileAsync (item.EmailId, item.AccountId, false, cancellationToken).ConfigureAwait (false);
			}
		}

		async Task AnswerAsync (Guid id, ReplyTarget target, CancellationToken cancellationToken)
		{
			try {
				if (answerRemote == null)
					throw new InvalidOperationException ("No IMAP flag writer is available.");

				bool applied = await answerRemote (target, cancellationToken).ConfigureAwait (false);
				store.CompleteAnswered (id);

				if (applied)
					answered?.Invoke (target);
				else
					report ("Reply sent; the original message is no longer available to mark as answered.", false);
			} catch (Exception ex) when (!cancellationToken.IsCancellationRequested && expectedFailure (ex)) {
				report ("Reply sent; marking the original as answered will be retried: " + ex.Message, false);
			}
		}

		async Task FileAsync (Guid id, Guid accountId, bool draft, CancellationToken cancellationToken)
		{
			try {
				if (draft && uploadDraft != null) {
					var receipt = await uploadDraft (id, accountId, cancellationToken).ConfigureAwait (false);
					if (receipt == null)
						return;

					while (true) {
						try {
							store.CompleteDraftUpload (id, receipt.Value.Validity, receipt.Value.Uid);
							break;
						} catch (Exception ex) when (expectedFailure (ex)) {
							report ("Draft uploaded, but recording its receipt failed: " + ex.Message, false);
							await Task.Delay (rescan, cancellationToken).ConfigureAwait (false);
						}
					}
				} else if (fileRemote != null && await fileRemote (id, accountId, draft, cancellationToken).ConfigureAwait (false))
					store.CompleteRemoteFiling (id, draft);
				else if (!draft)
					store.CompleteSubmission (id);
				else
					throw new InvalidOperationException ("No remote Drafts destination is available.");
			} catch (Exception ex) when (!cancellationToken.IsCancellationRequested && expectedFailure (ex)) {
				report ((draft ? "Draft remains in local Drafts; upload failed: " : "Message sent, but filing in Sent failed: ") + ex.Message, false);
				return;
			}

			report (draft ? "Draft saved to the account's Drafts folder." : "Message sent.", true);
		}
	}
}
