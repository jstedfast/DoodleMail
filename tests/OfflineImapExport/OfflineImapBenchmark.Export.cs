// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Security;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		/// <summary>
		/// Imports the confirmed replica and pending edits from a closed 250,000-message schema 1 account.
		/// </summary>
		/// <remarks>
		/// Only the isolated Export.targets build supplies the probe. The capture made before queuing
		/// edits is an independent oracle, never input to publication or replay.
		/// </remarks>
		[Test, Explicit ("Measures a schema 1 export from an already edited offline account for #67.")]
		public Task CandidateExport ()
		{
			return ExerciseExportAsync (250000);
		}

		/// <summary>
		/// Checks a small offline handoff, a lost legacy STORE reply and missing local-only content.
		/// </summary>
		[Test, Explicit ("Exercises the test-only schema 1 reader and recovery gates.")]
		public Task SmokeExport ()
		{
			return ExerciseExportAsync (2000);
		}

		static void CopyFrozenAccount (string legacy, string copy)
		{
			long start = Stopwatch.GetTimestamp ();
			long bytes = 0;

			foreach (string file in Directory.EnumerateFiles (legacy, "*", SearchOption.AllDirectories)) {
				string target = Path.Combine (copy, Path.GetRelativePath (legacy, file));

				Directory.CreateDirectory (Path.GetDirectoryName (target)!);
				File.Copy (file, target);
				bytes += new FileInfo (target).Length;
			}
			TestContext.Progress.WriteLine ($"Closed account copy: {Stopwatch.GetElapsedTime (start).TotalMilliseconds:F2} ms, {bytes} bytes");
		}

		static void CheckOriginal (string copy, Guid key, string file)
		{
			// OpenContent validates the reference syntax, not the blob. This fixture uses unprotected .ref originals.
			string expected = File.ReadAllText (Path.Combine (copy, "messages", $"{key:N}.ref"));
			using var stream = File.OpenRead (file);

			if (Convert.ToHexStringLower (SHA256.HashData (stream)) != expected)
				throw new InvalidDataException ("Exported MIME does not match the frozen content reference.");
		}

		static (OfflineImapFolder[] Folders, OfflineImapOperation[] Intent) ReadExportHeader (OfflineImapState baseline)
		{
			var ops = baseline.Operations.ToArray ();
			var inbox = baseline.Folders.Single (f => f.FullName == "INBOX");
			var projects = baseline.Folders.Single (f => f.FullName == "Projects");

			if (ops.Length != 4 || ops[0].Kind != OfflineImapOperationKind.AddFlags || ops[1].Kind != OfflineImapOperationKind.Move ||
				ops[2].Kind != OfflineImapOperationKind.AddFlags || ops[3].Kind != OfflineImapOperationKind.Append ||
				ops[2].MessageKey != ops[1].ResultKey || ops[2].ExpectedUid != 0)
				throw new InvalidDataException ("Unsupported legacy journal for this replay fixture.");

			if (inbox.UidValidity != Validity || projects.UidValidity != Validity + 1)
				throw new InvalidDataException ("Unexpected mailbox generation in the recovery fixture.");

			return ([inbox, projects], ops);
		}

		static void ExportOriginals (OfflineImapAccount source, string copy, string path, OfflineImapOperation[] ops)
		{
			CopyLegacyOriginals (source, path, ops);
			CheckOriginal (copy, ops[1].MessageKey, Path.Combine (path, "move.eml"));
			CheckOriginal (copy, ops[3].ResultKey, Path.Combine (path, "append.eml"));
			WriteLegacyIntent (path, ops);
		}

		static LabelInput ExportMembership (OfflineImapMessage message, OfflineImapFolder folder, int i, int index)
		{
			if ((message.Fields & MessageSummaryItems.Flags) == 0)
				throw new InvalidDataException ("Missing confirmed flags.");

			return ConfirmedRow (OfflineImapAccount.ExportSchema1Summary (message, folder.UidValidity, index), i);
		}

		static LegacyExport ExportFrozenAccount (string copy, string path, CancellationToken token)
		{
			if (!File.Exists (Path.Combine (copy, "account.db")))
				throw new InvalidDataException ("Missing legacy account; do not create a replacement.");

			using var meter = new WalMeter (copy);
			long allocated = GC.GetAllocatedBytesForCurrentThread ();
			long start = Stopwatch.GetTimestamp ();
			using var source = new OfflineImapAccount (copy, AccountId, deferMessageLoad: true);
			var baseline = source.ExportSchema1Baseline (token);
			var (folders, ops) = ReadExportHeader (baseline);
			var loaded = Stopwatch.GetElapsedTime (start);
			long loadBytes = GC.GetAllocatedBytesForCurrentThread () - allocated;
			var rows = new LabelInput[baseline.Messages.Count];
			int offset = 0;

			for (int i = 0; i < folders.Length; i++) {
				var folder = folders[i];
				int index = 0;

				foreach (var message in baseline.Messages.Where (m => m.FolderKey == folder.Key).OrderBy (m => m.Uid)) {
					token.ThrowIfCancellationRequested ();
					rows[offset++] = ExportMembership (message, folder, i, index++);
				}
			}
			if (offset != rows.Length)
				throw new InvalidDataException ("Unmapped mailbox in the two-folder export fixture.");

			ExportOriginals (source, copy, path, ops);

			var elapsed = Stopwatch.GetElapsedTime (start);
			long totalBytes = GC.GetAllocatedBytesForCurrentThread () - allocated;

			TestContext.Progress.WriteLine ($"Open + committed metadata: {loaded.TotalMilliseconds:F2} ms, {loadBytes} thread-allocated bytes");
			TestContext.Progress.WriteLine ($"Open through conversion and MIME verification: {elapsed.TotalMilliseconds:F2} ms, " +
				$"{totalBytes} thread-allocated bytes, {rows.Length} memberships ({rows.Length / elapsed.TotalSeconds:F0}/s), " +
				$"{meter.CacheMisses ()} pager misses, {meter.Pages ()} pager writes");
			return new LegacyExport (rows, [folders[0].Key, folders[1].Key], ops);
		}

		static void CheckExport (LegacyExport expected, LegacyExport actual)
		{
			Assert.That (actual.Folders, Is.EqualTo (expected.Folders));
			Assert.That (JsonSerializer.Serialize (actual.Intent), Is.EqualTo (JsonSerializer.Serialize (expected.Intent)));
			Assert.That (actual.Rows, Has.Length.EqualTo (expected.Rows.Length));
			for (int i = 0; i < actual.Rows.Length; i++) {
				var before = expected.Rows[i].Item.Row;
				var after = actual.Rows[i].Item.Row;

				// Logical IDs are allocated by the new store, not legacy membership keys.
				if (expected.Rows[i].Remote != actual.Rows[i].Remote || !before.References.SequenceEqual (after.References) ||
					before != (after with { LogicalId = before.LogicalId, References = before.References }))
					throw new InvalidDataException ($"Export changed confirmed membership at index {i}.");
			}
		}

		static async Task CheckUncertainExportAsync (string copy, string path, LegacyExport pending, int count, CancellationToken token)
		{
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var server = new Server (count, objectId: false) { Gmail = true, InterruptStore = true };
			OfflineImapOperation[] interrupted;

			using (var source = new OfflineImapAccount (copy, AccountId, true)) {
				CheckProjection (source.GetSnapshot (), pending.Rows, pending.Intent);
				listener.Start ();
				var peer = server.ServeAsync (listener, token);

				try {
					using var client = new ImapClient ();

					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					await source.ReplayFlagChangesAsync (client, token);
				} finally {
					await peer;
				}

				interrupted = source.GetSnapshot ().Operations.ToArray ();
			}

			Assert.That (server.Stores, Is.EqualTo (1));
			Assert.That (interrupted.Select (op => op.Key), Is.EqualTo (pending.Intent.Select (op => op.Key)));
			Assert.That (interrupted[0].Status, Is.EqualTo (OfflineImapOperationStatus.Uncertain));
			using (var reopened = new OfflineImapAccount (copy, AccountId, true)) {
				var baseline = reopened.ExportSchema1Baseline (token);
				var head = baseline.Operations[0];

				Assert.That (head.Status, Is.EqualTo (OfflineImapOperationStatus.Uncertain));
				Assert.That (baseline.Messages.Single (m => m.Key == head.MessageKey).IsSeen, Is.False);
				Assert.That (reopened.GetSnapshot ().Messages.Single (m => m.Key == head.MessageKey).IsSeen, Is.True);
				head.Status = OfflineImapOperationStatus.Pending;
				baseline.Messages.Clear ();
				Assert.That (reopened.ExportSchema1Baseline (token).Operations[0].Status, Is.EqualTo (OfflineImapOperationStatus.Uncertain));
			}

			var exported = ExportFrozenAccount (copy, path, token);
			var uncertain = exported.Intent[0];

			CheckExport (pending with { Intent = interrupted }, exported);
			StageReplica (path, exported.Folders, exported.Rows, count, token);
			await InterruptWriterAsync (path, "publish previously uncertain STORE",
				CopyOriginal + CopyJournal + "COMMIT; BEGIN IMMEDIATE;" + Activate + "COMMIT;", "(SELECT phase FROM handoff)=2", token);
			using var db = OpenCandidate (path);

			ExecuteRecovery (db, ClaimSql (uncertain));
			Assert.That (Scalar (db, "SELECT status FROM head"), Is.EqualTo (Uncertain));
			Assert.That (Scalar (db, "SELECT count(*) FROM journal WHERE receipt IS NULL"), Is.EqualTo (4));
		}

		static void CheckDamagedDraft (DirectoryInfo directory, string copy, string path, CancellationToken token)
		{
			using var draft = File.OpenRead (Path.Combine (path, "append.eml"));
			string digest = Convert.ToHexStringLower (SHA256.HashData (draft));
			string blob = Path.Combine (copy, "messages", digest + ".blob");
			string corrupt = directory.CreateSubdirectory ("corrupt").FullName;
			string missing = directory.CreateSubdirectory ("missing").FullName;

			using (var stream = File.Open (blob, FileMode.Open, FileAccess.Write))
				stream.WriteByte (0);
			Assert.Throws<InvalidDataException> (() => ExportFrozenAccount (copy, corrupt, token));
			Assert.That (File.Exists (Path.Combine (corrupt, "intent.json")), Is.False);

			File.Delete (blob);
			Assert.Throws<FileNotFoundException> (() => ExportFrozenAccount (copy, missing, token));
			Assert.That (File.Exists (Path.Combine (missing, "move.eml")), Is.True);
			Assert.That (File.Exists (Path.Combine (missing, "intent.json")), Is.False);
		}

		static async Task ExerciseExportAsync (int count)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (1));
			var directory = Directory.CreateTempSubdirectory ("doodlemail-export-");
			string legacy = directory.CreateSubdirectory ("source").FullName;
			string copy = directory.CreateSubdirectory ("frozen").FullName;
			string path = directory.CreateSubdirectory ("candidate").FullName;

			try {
				var expected = await PrepareLegacyAsync (legacy, count, stop.Token);

				CopyFrozenAccount (legacy, copy);
				CheckExport (expected, ExportFrozenAccount (copy, directory.CreateSubdirectory ("first").FullName, stop.Token));

				var actual = ExportFrozenAccount (copy, path, stop.Token);

				CheckExport (expected, actual);
				StageReplica (path, actual.Folders, actual.Rows, count, stop.Token);
				await CheckCutoverAsync (path, actual.Intent, count, stop.Token);
				await CheckReplayAsync (path, actual.Intent, count, stop.Token);

				if (count == 2000) {
					await CheckUncertainExportAsync (copy, directory.CreateSubdirectory ("uncertain").FullName, actual, count, stop.Token);
					CheckDamagedDraft (directory, copy, path, stop.Token);
				}
			} finally {
				directory.Delete (true);
			}
		}
	}
}
