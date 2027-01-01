// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		const int Pending = (int) OfflineImapOperationStatus.Pending;
		const int InFlight = (int) OfflineImapOperationStatus.InFlight;
		const int Uncertain = (int) OfflineImapOperationStatus.Uncertain;
		const int Conflict = (int) OfflineImapOperationStatus.Conflict;

		static string ValidHead (OfflineImapOperation op)
		{
			string source = op.MessageKey == Guid.Empty ? "1" :
				"EXISTS (SELECT 1 FROM members m WHERE m.member=h.source AND m.folder=f.id AND m.uid=h.bound_uid AND h.bound_uid>0)";
			string destination = op.DestinationKey == Guid.Empty ? "1" :
				$"EXISTS (SELECT 1 FROM folders WHERE stable=upper('{op.DestinationKey}') AND validity={op.DestinationValidity})";

			return $"""
				EXISTS (SELECT 1 FROM head h JOIN folders f ON f.stable=upper('{op.FolderKey}')
					WHERE h.operation=upper('{op.Key}') AND f.validity={op.ExpectedValidity}
					AND {source} AND {destination} AND (SELECT phase FROM handoff)=2)
				""";
		}

		static string ClaimSql (OfflineImapOperation op)
		{
			return $"""
				UPDATE journal SET status=CASE WHEN {ValidHead (op)} THEN {InFlight} ELSE {Conflict} END
				WHERE operation=upper('{op.Key}') AND status={Pending} AND seq=(SELECT seq FROM head)
					AND (SELECT phase FROM handoff)=2;
				""";
		}

		static void RecoverDispatch (SqliteConnection db)
		{
			ExecuteRecovery (db, $"UPDATE journal SET status={Uncertain} WHERE status={InFlight} AND receipt IS NULL AND (SELECT phase FROM handoff)=2");
		}

		static void ConfirmFlags (SqliteConnection db, OfflineImapOperation op)
		{
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = tx;
			cmd.CommandText = $"""
				UPDATE gmail SET flags=flags | {(int) op.Flags}
				WHERE id=(SELECT owner FROM targets JOIN head ON member=source) AND {ValidHead (op)};
				""";
			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidDataException ("Stale flag confirmation.");
			cmd.CommandText = $"""
				UPDATE journal SET receipt=bound_uid,status=NULL WHERE operation=upper('{op.Key}') AND status IN ({InFlight},{Uncertain});
				""";
			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidDataException ("Unexpected flag receipt.");
			cmd.CommandText = "UPDATE handoff SET revision=revision+1";
			cmd.ExecuteNonQuery ();
			tx.Commit ();
		}

		static string ConfirmMoveSql (OfflineImapOperation op, UniqueId uid)
		{
			// Capture the eligible head before replacing its source. A stale, duplicate or colliding
			// receipt must not change the source, release the pin or bind a dependent operation.
			return $"""
				BEGIN IMMEDIATE;
				CREATE TEMP TABLE verified AS SELECT h.seq,h.source,h.result,t.message,t.owner,t.flags,d.id AS folder
					FROM head h JOIN targets t ON t.member=h.source JOIN folders d ON d.stable=upper('{op.DestinationKey}')
					WHERE {ValidHead (op)} AND h.status IN ({InFlight},{Uncertain}) AND d.validity={uid.Validity}
					AND NOT EXISTS (SELECT 1 FROM members WHERE folder=d.id AND uid={uid.Id});
				INSERT INTO members(member,folder,uid,flags,message)
					SELECT result,folder,{uid.Id},flags & ~{(int) SharedFlags},message FROM verified;
				INSERT INTO labels SELECT owner,'Projects' FROM verified;
				DELETE FROM labels WHERE owner IN (SELECT owner FROM verified) AND name='Inbox';
				DELETE FROM members WHERE member IN (SELECT source FROM verified);
				UPDATE journal SET bound_uid={uid.Id} WHERE upper(intent->>'MessageKey') IN (SELECT result FROM verified)
					AND bound_uid=0 AND receipt IS NULL;
				UPDATE journal SET receipt={uid.Id},status=NULL WHERE seq IN (SELECT seq FROM verified);
				DELETE FROM pins WHERE owner IN (SELECT owner FROM verified) AND reason='pending move';
				UPDATE handoff SET revision=revision+1 WHERE EXISTS (SELECT 1 FROM verified);
				DROP TABLE verified;
				""";
		}

		static async Task<UniqueId?> ReplayHeadAsync (string path, Server server, CancellationToken token)
		{
			using var db = OpenCandidate (path);
			using var cmd = db.CreateCommand ();
			OfflineImapOperation op;
			int status;
			uint uid;

			RecoverDispatch (db);
			cmd.CommandText = "SELECT intent,status,bound_uid FROM head WHERE (SELECT phase FROM handoff)=2";
			using (var reader = cmd.ExecuteReader ()) {
				if (!reader.Read ())
					return null;
				op = JsonSerializer.Deserialize<OfflineImapOperation> (reader.GetString (0)) ?? throw new InvalidDataException ("Missing journal intent.");
				status = reader.GetInt32 (1);
				uid = (uint) reader.GetInt64 (2);
			}
			if (status == Conflict || (status == Uncertain && op.Kind != OfflineImapOperationKind.AddFlags))
				return null;
			if (status is not (Pending or Uncertain) || op.ExpectedFolderId != null || op.DestinationId != null ||
				op.UnchangedSince != null || op.Keywords.Count != 0)
				throw new NotSupportedException ("The replay fixture only supports unconditional, non-OBJECTID operations.");

			using var listener = new TcpListener (IPAddress.Loopback, 0);

			listener.Start ();
			var peer = server.ServeAsync (listener, token);

			try {
				using var client = new ImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				var folders = await client.GetFoldersAsync (client.PersonalNamespaces[0], cancellationToken: token);
				var projects = folders.Single (folder => folder.FullName == "Projects");
				var keys = ReadKeys (db, "SELECT stable FROM folders ORDER BY id");
				var folder = op.FolderKey == keys[0] ? client.Inbox : op.FolderKey == keys[1] ? projects :
					throw new InvalidDataException ("Unknown source mailbox.");

				if (op.Kind == OfflineImapOperationKind.Move) {
					Assert.That (op.DestinationKey, Is.EqualTo (keys[1]));
					await projects.OpenAsync (FolderAccess.ReadOnly, token);
					Assert.That (projects.UidValidity, Is.EqualTo (op.DestinationValidity));
				}
				await folder.OpenAsync (FolderAccess.ReadWrite, token);
				Assert.That (folder.UidValidity, Is.EqualTo (op.ExpectedValidity));
				if (status == Pending) {
					ExecuteRecovery (db, ClaimSql (op));
					if (Scalar (db, $"SELECT count(*) FROM head WHERE status={InFlight} AND operation=upper('{op.Key}')") != 1)
						return null;
				}

				switch (op.Kind) {
				case OfflineImapOperationKind.AddFlags:
					var id = new UniqueId (op.ExpectedValidity, uid);

					if (status == Uncertain) {
						var flags = await folder.FetchAsync (new[] { id }, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, token);

						if (flags.Count != 1 || flags[0].UniqueId != id || (flags[0].Flags & op.Flags) != op.Flags)
							return null;
					} else {
						await folder.AddFlagsAsync (id, op.Flags, true, token);
					}
					ConfirmFlags (db, op);
					return null;
				case OfflineImapOperationKind.Move:
					return await folder.MoveToAsync (new UniqueId (op.ExpectedValidity, uid), projects, token);
				case OfflineImapOperationKind.Append:
					cmd.CommandText = "SELECT mime FROM journal JOIN head USING(seq) WHERE journal.operation=head.operation";
					using (var stream = new MemoryStream ((byte[]) (cmd.ExecuteScalar () ?? throw new InvalidDataException ("Missing local-only MIME."))))
					using (var message = MimeMessage.Load (stream, token))
						return await folder.AppendAsync (new AppendRequest (message, op.Flags), token);
				default:
					throw new NotSupportedException (op.Kind.ToString ());
				}
			} finally {
				await peer;
			}
		}

		static void CheckMove (string path, OfflineImapOperation move, uint uid, bool committed)
		{
			using var db = OpenCandidate (path);

			RecoverDispatch (db);
			Assert.That (Scalar (db, "SELECT revision FROM handoff"), Is.EqualTo (committed ? 3 : 2));
			Assert.That (Scalar (db, "SELECT count(*) FROM pins"), Is.EqualTo (committed ? 0 : 1));
			Assert.That (Scalar (db, "SELECT seq FROM head"), Is.EqualTo (committed ? 2 : 1));
			Assert.That (Scalar (db, "SELECT status FROM head"), Is.EqualTo (committed ? Pending : Uncertain));
			Assert.That (Scalar (db, "SELECT bound_uid FROM journal WHERE seq=2"), Is.EqualTo (committed ? uid : 0));
			Assert.That (Scalar (db, "SELECT coalesce(receipt,0) FROM journal WHERE seq=1"), Is.EqualTo (committed ? uid : 0));
			Assert.That (ReadKeys (db, $"SELECT member FROM members WHERE (folder=0 AND uid=2) OR (folder=1 AND uid={uid})"),
				Is.EqualTo (new[] { committed ? move.ResultKey : move.MessageKey }));
			Assert.That (ReadTotals (db, true).Originals, Is.EqualTo (committed ? 1 : 0));
			Assert.That (ReadTotals (db, false).Originals, Is.EqualTo (1));
		}

		static async Task CheckBlockedDispatchAsync (string path, Server peer, OfflineImapOperation edit, CancellationToken token)
		{
			// Branch the same closed checkpoint to test blocked heads without authorizing a retry.
			foreach (bool reset in new[] { false, true }) {
				string branch = Directory.CreateDirectory (Path.Combine (path, reset ? "reset" : "unverified")).FullName;
				string change = reset ? "UPDATE folders SET validity=validity+1 WHERE id=0;" : string.Empty;
				int expected = reset ? Conflict : InFlight;

				File.Copy (Path.Combine (path, "account.db"), Path.Combine (branch, "account.db"));
				await InterruptWriterAsync (branch, reset ? "generation conflict" : "claim committed before transmission",
					"BEGIN IMMEDIATE;" + change + ClaimSql (edit) + "COMMIT;", $"(SELECT status FROM head)={expected}", token);
				for (int i = 0; i < 2; i++) {
					await ReplayHeadAsync (branch, peer, token);
					using var db = OpenCandidate (branch);

					Assert.That (Scalar (db, "SELECT status FROM head"), Is.EqualTo (reset ? Conflict : Uncertain));
					Assert.That (Scalar (db, "SELECT count(*) FROM journal WHERE receipt IS NULL"), Is.EqualTo (4));
					Assert.That (Scalar (db, "SELECT count(*) FROM pins"), Is.EqualTo (1));
					Assert.That ((peer.Stores, peer.Moves, peer.Appends), Is.EqualTo ((0, 0, 0)));
				}
			}
		}

		static async Task CheckReplayAsync (string path, OfflineImapOperation[] ops, int count, CancellationToken token)
		{
			var peer = new Server (count, objectId: false) { Gmail = true, Replay = true, InterruptStore = true };
			var move = ops[1];
			uint uid = (uint) (count / 5 + 1);

			await CheckBlockedDispatchAsync (path, peer, ops[0], token);
			await InterruptWriterAsync (path, "before dispatch claim commit", "BEGIN IMMEDIATE;" + ClaimSql (ops[0]),
				$"(SELECT status FROM head)={InFlight}", token);
			for (int i = 0; i < 2; i++) {
				using var db = OpenCandidate (path);

				RecoverDispatch (db);
				Assert.That (Scalar (db, "SELECT status FROM head"), Is.EqualTo (Pending));
			}
			Assert.ThrowsAsync<ImapProtocolException> (async () => await ReplayHeadAsync (path, peer, token));
			Assert.That (peer.Stores, Is.EqualTo (1));
			peer.InterruptStore = false;
			await ReplayHeadAsync (path, peer, token);
			Assert.That (peer.Stores, Is.EqualTo (1));
			using (var db = OpenCandidate (path)) {
				Assert.That (Scalar (db, "SELECT seq FROM head"), Is.EqualTo (1));
				Assert.That (Scalar (db, $"SELECT flags & {(int) MessageFlags.Seen} FROM targets WHERE folder=0 AND uid=1"), Is.Not.Zero);
			}

			var receipt = await ReplayHeadAsync (path, peer, token);

			Assert.That (receipt, Is.EqualTo (new UniqueId (Validity + 1, uid)));
			Assert.That (peer.Moves, Is.EqualTo (1));
			string confirm = ConfirmMoveSql (move, receipt ?? throw new InvalidDataException ("No COPYUID."));

			await InterruptWriterAsync (path, "after COPYUID before mapping commit", confirm, "(SELECT seq FROM head)=2", token);
			for (int i = 0; i < 2; i++) {
				await ReplayHeadAsync (path, peer, token);
				CheckMove (path, move, uid, false);
			}
			Assert.That (peer.Moves, Is.EqualTo (1));
			using (var db = OpenCandidate (path)) {
				ExecuteRecovery (db, "UPDATE policy SET since=NULL");
				Assert.That (EvictUnwanted (db), Is.Zero);
				ExecuteRecovery (db, ConfirmMoveSql (move, new UniqueId (Validity, uid)) + "COMMIT;");
				ExecuteRecovery (db, ConfirmMoveSql (move, new UniqueId (Validity + 1, 1)) + "COMMIT;");
			}
			CheckMove (path, move, uid, false);

			// Only the harness retained the observed COPYUID. Model explicit reconciliation,
			// not inference from disappearance or a matching Message-Id after a real crash.
			await InterruptWriterAsync (path, "after verified mapping commit", confirm + "COMMIT;", "(SELECT seq FROM head)=2", token);
			CheckMove (path, move, uid, true);
			using (var db = OpenCandidate (path))
				ExecuteRecovery (db, confirm + "COMMIT;");
			CheckMove (path, move, uid, true);
			await ReplayHeadAsync (path, peer, token);
			Assert.That (peer.Stores, Is.EqualTo (2));

			Assert.ThrowsAsync<ImapProtocolException> (async () => await ReplayHeadAsync (path, peer, token));
			using (var db = OpenCandidate (path)) {
				Assert.That (EvictUnwanted (db), Is.EqualTo (1));
				Assert.That (ReadTotals (db, true).Missing, Is.EqualTo (1));
			}
			for (int i = 0; i < 2; i++) {
				await ReplayHeadAsync (path, peer, token);
				using var db = OpenCandidate (path);
				using var cmd = db.CreateCommand ();

				Assert.That (Scalar (db, "SELECT status FROM head"), Is.EqualTo (Uncertain));
				Assert.That (ReadKeys (db, "SELECT operation FROM head").Single (), Is.EqualTo (ops[3].Key));
				cmd.CommandText = "SELECT mime FROM journal WHERE seq=3";
				Assert.That (cmd.ExecuteScalar () is byte[] bytes && bytes.AsSpan ().SequenceEqual (File.ReadAllBytes (Path.Combine (path, "append.eml"))), Is.True);
				Assert.That (Scalar (db, $"SELECT flags & {(int) MessageFlags.Flagged} FROM targets WHERE folder=1 AND uid={uid}"), Is.Not.Zero);
				Assert.That (Scalar (db, "SELECT count(*) FROM members"), Is.EqualTo (count + count / 5));
				CheckTotals (db);
			}
			Assert.That ((peer.Stores, peer.Moves, peer.Appends), Is.EqualTo ((2, 1, 1)));
			TestContext.Progress.WriteLine ("Two STOREs, one MOVE, one APPEND; ambiguous APPEND retained for review.");
		}
	}
}
