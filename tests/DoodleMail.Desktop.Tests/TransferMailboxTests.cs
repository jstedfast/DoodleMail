// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Text;
using DoodleMail.Storage;
using MailKit;
using MailKit.Security;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests
{
	public class TransferMailboxTests
	{
		const string Original = "Subject: Example\r\nMessage-Id: <one@example.test>\r\nContent-Type: text/plain\r\n\r\nA message.\r\n";
		readonly string directory = Path.GetFullPath ($"transfers-{Guid.NewGuid ():N}");

		string JournalPath => Path.Combine (directory, "transfers.db");

		/// <summary>
		/// Removes only this fixture's disposable mailboxes and journal.
		/// </summary>
		[TearDown]
		public void CleanUp ()
		{
			if (Directory.Exists (directory))
				Directory.Delete (directory, true);
		}

		sealed class Peer : IAsyncDisposable
		{
			readonly TcpListener listener = new TcpListener (IPAddress.Loopback, 0);
			readonly CancellationTokenSource timeout = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			readonly ReplicaImapClient client = new ReplicaImapClient ();
			readonly OfflineMailStore store;
			readonly string response;
			readonly bool gmail;
			readonly Task server;
			bool deleted;

			/// <summary>
			/// Starts a synthetic UIDPLUS mailbox. Only the source starts with a message.
			/// </summary>
			internal Peer (string directory, bool source, string response = "ok", bool gmail = false)
			{
				store = new OfflineMailStore (directory, Guid.NewGuid ());
				this.response = response;
				this.gmail = gmail;
				Message = source ? Original : null;
				listener.Start ();
				server = ServeAsync (timeout.Token);
			}

			/// <summary>
			/// Gets the retained message or null when the mailbox is empty.
			/// </summary>
			internal string? Message { get; private set; }

			/// <summary>
			/// Gets all observed commands, excluding literal data.
			/// </summary>
			internal List<string> Commands { get; } = [];

			/// <summary>
			/// Builds a genuine replica inventory and selects the peer for transfer.
			/// </summary>
			internal async Task<(TransferMailbox Mailbox, TransferMessage? Item)> SelectAsync (bool move)
			{
				var token = timeout.Token;
				var key = Guid.NewGuid ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await client.Inbox.OpenAsync (FolderAccess.ReadOnly, token);
				await store.SynchronizeImapFolderAsync (key, client.Inbox, client.Capabilities, token);

				var binding = store.ReadImapHierarchy ().Single ().Transfer!;
				var page = Message == null ? null : store.ReadImapPage ([key], 0, 1);
				var item = page == null ? null : TransferMailbox.Resolve (binding, page, [page.Messages.Single ().Memberships.Single ().Key]).Single ();
				var mailbox = await TransferMailbox.OpenAsync (client, store, binding, page, move, token);

				return (mailbox, item);
			}

			async Task ServeAsync (CancellationToken stop)
			{
				using var socket = await listener.AcceptTcpClientAsync (stop);
				using var stream = socket.GetStream ();
				using var reader = new StreamReader (stream, Encoding.ASCII);
				using var writer = new StreamWriter (stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
				var capabilities = gmail ? " X-GM-EXT-1" : string.Empty;
				int uid = Message == null ? 20 : 7;
				int reads = 0;

				await writer.WriteLineAsync ($"* PREAUTH [CAPABILITY IMAP4rev1 NAMESPACE UIDPLUS{capabilities}] ready");
				while (await reader.ReadLineAsync (stop) is { } line) {
					var parts = line.Split (' ', 2);
					var command = parts[1];
					var outcome = "done";

					Commands.Add (command);
					if (command == "NAMESPACE")
						await writer.WriteLineAsync ("* NAMESPACE ((\"\" \"/\")) NIL NIL");
					else if (command.StartsWith ("LIST "))
						await writer.WriteLineAsync ("* LIST () \"/\" INBOX");
					else if (command.StartsWith ("SELECT ") || command.StartsWith ("EXAMINE ")) {
						int count = Message == null ? 0 : 1;
						int validity = response == "replaced" && Message != null ? 18 : 17;

						await writer.WriteLineAsync ($"* {count} EXISTS\r\n* FLAGS (\\Seen \\Flagged \\Answered \\Deleted)\r\n* OK [UIDVALIDITY {validity}] valid\r\n* OK [UIDNEXT {uid + count}] next");
						outcome = command.StartsWith ("SELECT ") ? "[READ-WRITE] opened" : "[READ-ONLY] opened";
					} else if (command.StartsWith ("UID SEARCH ")) {
						await writer.WriteLineAsync (Message == null ? "* SEARCH" : $"* SEARCH {uid}");
					} else if (command.StartsWith ($"UID FETCH {uid} ") && Message != null) {
						if (response == "deleted later" && command.Contains ("FLAGS") && ++reads == 2)
							deleted = true;
						await writer.WriteLineAsync (Fetch (command, uid, Message));
					} else if (command.StartsWith ("APPEND ")) {
						int length = int.Parse (command[(command.LastIndexOf ('{') + 1)..^1]);
						var body = new char[length];

						await writer.WriteLineAsync ("+ send literal");
						Assert.That (await reader.ReadBlockAsync (body, stop), Is.EqualTo (length));
						Assert.That (await reader.ReadLineAsync (stop), Is.Empty);
						Message = new string (body);
						if (response == "disconnect")
							return;
						if (response == "altered")
							Message = Message.Replace ("message.", "mistake.");
						deleted = response == "deleted";
						outcome = response switch {
							"missing" => "appended",
							"wrong generation" => "[APPENDUID 18 20] appended",
							"old" => "[APPENDUID 17 19] appended",
							_ => "[APPENDUID 17 20] appended"
						};
					} else if (command == "UID STORE 7 +FLAGS.SILENT (\\Deleted)" && !gmail) {
						deleted = true;
						if (response == "drop store")
							return;
					} else if (command == "UID EXPUNGE 7" && deleted && !gmail ||
						command.StartsWith ("UID STORE 7 -X-GM-LABELS.SILENT ") && gmail) {
						Message = null;
						await writer.WriteLineAsync ("* 1 EXPUNGE");
					} else {
						throw new AssertionException (command);
					}

					await writer.WriteLineAsync ($"{parts[0]} OK {outcome}");
				}
			}

			string Fetch (string command, int uid, string message)
			{
				if (command.Contains ("BODY.PEEK[]"))
					return $"* 1 FETCH (UID {uid} BODY[] {{{message.Length}}}\r\n{message})";

				var flags = deleted ? "\\Deleted" : "\\Seen \\Flagged";
				var identity = gmail ? " X-GM-MSGID 700 X-GM-THRID 10 X-GM-LABELS (\\Inbox \"Keep\")" : string.Empty;
				var fields = $"UID {uid} FLAGS ({flags}) INTERNALDATE \"01-Jan-2026 00:07:00 +0000\" RFC822.SIZE {message.Length}{identity}";

				if (command.Contains ("ENVELOPE")) {
					var header = command[command.IndexOf ("HEADER.FIELDS", StringComparison.Ordinal)..command.IndexOf (']')];

					fields += " ENVELOPE (NIL \"Example\" ((\"Pat\" NIL \"pat\" \"example.test\")) NIL NIL NIL NIL NIL NIL \"<one@example.test>\")" +
						$" BODYSTRUCTURE (\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 12 1) BODY[{header}] {{2}}\r\n\r\n";
				}

				return $"* 1 FETCH ({fields})";
			}

			/// <summary>
			/// Releases the connection and observes server-side protocol assertions.
			/// </summary>
			public async ValueTask DisposeAsync ()
			{
				client.Dispose ();
				listener.Stop ();
				timeout.Dispose ();
				await server;
			}
		}

		/// <summary>
		/// A cross-replica move verifies the new UID before removing only the captured source.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task TwoReplicasUseIndependentSelections (bool move)
		{
			await using var from = new Peer (Path.Combine (directory, "from"), true);
			await using var to = new Peer (Path.Combine (directory, "to"), false);
			using var journal = new TransferJournal (JournalPath);
			var (source, item) = await from.SelectAsync (move);
			var (destination, _) = await to.SelectAsync (move);

			await source.TransferAsync (destination, item!, move, journal, 0, 1, CancellationToken.None);

			Assert.That (journal.Current, Is.Null);
			Assert.That (to.Message, Is.EqualTo (Original));
			Assert.That (from.Message, Is.EqualTo (move ? null : Original));
			Assert.That (from.Commands.Contains ("UID EXPUNGE 7"), Is.EqualTo (move));
			Assert.That (from.Commands, Does.Not.Contain ("EXPUNGE"));
		}

		/// <summary>
		/// Missing, reused and unverifiable APPENDUIDs leave the archive untouched and
		/// block a second append after reopening the progress database.
		/// </summary>
		[TestCase ("missing")]
		[TestCase ("wrong generation")]
		[TestCase ("old")]
		[TestCase ("deleted")]
		[TestCase ("deleted later")]
		[TestCase ("replaced")]
		[TestCase ("altered")]
		[TestCase ("disconnect")]
		public async Task InterruptedAppendRequiresExplicitReview (string response)
		{
			await using var to = new Peer (Path.Combine (directory, "to"), false, response);
			using var archive = new LocalStore (directory);
			using var original = new MemoryStream (Encoding.ASCII.GetBytes (Original));

			archive.Connect ("localhost");
			var row = archive.Inbox.Import (original);
			var item = new TransferMessage (new UniqueId (archive.Inbox.UidValidity, (uint) row.Uid), row.EmailId);
			var source = new TransferMailbox (archive.Inbox);
			var (destination, _) = await to.SelectAsync (true);

			using (var journal = new TransferJournal (JournalPath)) {
				Assert.CatchAsync (async () => await source.TransferAsync (destination, item, true, journal, 0, 1, CancellationToken.None));
			}

			using var reopened = new TransferJournal (JournalPath);

			Assert.That (reopened.Current, Is.Not.Null);
			Assert.That (reopened.Current!.Removing, Is.False);
			Assert.That (reopened.Current.Delivered, Is.EqualTo (response is "altered" or "deleted" or "deleted later" or "replaced" ? 20u : (uint?) null));
			Assert.Throws<InvalidOperationException> (() => reopened.Begin (reopened.Current));
			Assert.That (archive.Inbox.ReadRows ([row.Uid]).Single ().EmailId, Is.EqualTo (row.EmailId));
			Assert.That (to.Commands.Count (command => command.StartsWith ("APPEND ")), Is.EqualTo (1));
			reopened.Acknowledge ();
			Assert.That (reopened.Current, Is.Null);
		}

		/// <summary>
		/// A move whose source STORE lost its reply leaves a verified destination
		/// receipt after restart, without issuing an expunge or another append.
		/// </summary>
		[Test]
		public async Task InterruptedRemovalKeepsTheVerifiedCopy ()
		{
			await using var from = new Peer (Path.Combine (directory, "from"), true, "drop store");
			await using var to = new Peer (Path.Combine (directory, "to"), false);
			var (source, item) = await from.SelectAsync (true);
			var (destination, _) = await to.SelectAsync (true);

			using (var journal = new TransferJournal (JournalPath)) {
				Assert.CatchAsync (async () => await source.TransferAsync (destination, item!, true, journal, 0, 1, CancellationToken.None));
			}

			using var reopened = new TransferJournal (JournalPath);

			Assert.That (reopened.Current, Is.Not.Null);
			Assert.That (reopened.Current!.Removing, Is.True);
			Assert.That (reopened.Current.Delivered, Is.EqualTo (20));
			Assert.That (to.Message, Is.EqualTo (Original));
			Assert.That (to.Commands.Count (command => command.StartsWith ("APPEND ")), Is.EqualTo (1));
			Assert.That (from.Commands.Any (command => command.Contains ("EXPUNGE")), Is.False);
		}

		/// <summary>
		/// Cancelling a multi-message move between items preserves the confirmed
		/// prefix and does not remove or append the unstarted message.
		/// </summary>
		[Test]
		public async Task CancellationPreservesOnlyTheConfirmedPrefix ()
		{
			await using var to = new Peer (Path.Combine (directory, "to"), false);
			using var archive = new LocalStore (directory);
			var (destination, _) = await to.SelectAsync (true);

			archive.Connect ("localhost");
			var source = new TransferMailbox (archive.Inbox);
			using var original = new MemoryStream (Encoding.ASCII.GetBytes (Original));
			var first = archive.Inbox.Import (original);

			original.Position = 0;
			var second = archive.Inbox.Import (original);
			var one = new TransferMessage (new UniqueId (archive.Inbox.UidValidity, (uint) first.Uid), first.EmailId);
			var two = new TransferMessage (new UniqueId (archive.Inbox.UidValidity, (uint) second.Uid), second.EmailId);

			using (var journal = new TransferJournal (JournalPath)) {
				await source.TransferAsync (destination, one, true, journal, 0, 2, CancellationToken.None);
				Assert.CatchAsync<OperationCanceledException> (async () =>
					await source.TransferAsync (destination, two, true, journal, 1, 2, new CancellationToken (true)));
			}

			using var reopened = new TransferJournal (JournalPath);

			Assert.That (reopened.Current, Is.Not.Null);
			Assert.That (reopened.Current!.Finished, Is.True);
			Assert.That (reopened.Current.Completed, Is.EqualTo (1));
			Assert.That (archive.ReadPage ().Single ().EmailId, Is.EqualTo (second.EmailId));
			Assert.That (to.Commands.Count (command => command.StartsWith ("APPEND ")), Is.EqualTo (1));
		}

		/// <summary>
		/// Two archive entries may have identical MIME and Message-Id values. Neither
		/// an unrelated archive ID nor the right UID in another generation can remove one.
		/// </summary>
		[Test]
		public void LocalCleanupRequiresBothOriginalIdentities ()
		{
			using var archive = new LocalStore (directory);
			using var original = new MemoryStream (Encoding.ASCII.GetBytes (Original));

			archive.Connect ("localhost");
			var first = archive.Inbox.Import (original);

			original.Position = 0;
			var second = archive.Inbox.Import (original);
			var uid = new UniqueId (archive.Inbox.UidValidity, (uint) first.Uid);
			var stale = new UniqueId (uid.Validity + 1, uid.Id);

			archive.Inbox.Open (FolderAccess.ReadWrite);
			Assert.Throws<InvalidOperationException> (() => archive.Inbox.RemoveTransferred (uid, second.EmailId, CancellationToken.None));
			Assert.Throws<InvalidOperationException> (() => archive.Inbox.RemoveTransferred (stale, first.EmailId, CancellationToken.None));
			Assert.That (archive.ReadPage ().Select (row => row.EmailId), Is.EquivalentTo (new[] { first.EmailId, second.EmailId }));
		}

		/// <summary>
		/// A Gmail move to the archive removes only Inbox, preserving other labels
		/// and importing the exact original and supported flags.
		/// </summary>
		[Test]
		public async Task GmailToLocalRemovesOnlyOneLabel ()
		{
			await using var from = new Peer (Path.Combine (directory, "from"), true, gmail: true);
			using var archive = new LocalStore (directory);
			using var journal = new TransferJournal (JournalPath);
			var (source, item) = await from.SelectAsync (true);

			archive.Connect ("localhost");
			await source.TransferAsync (new TransferMailbox (archive.Inbox), item!, true, journal, 0, 1, CancellationToken.None);

			var row = archive.ReadPage ().Single ();
			using var content = new StreamReader (archive.Inbox.OpenMessage (row.Uid));

			Assert.That (await content.ReadToEndAsync (), Is.EqualTo (Original));
			Assert.That (row.Flagged, Is.True);
			Assert.That (row.Unread, Is.False);
			Assert.That (from.Commands.Single (command => command.StartsWith ("UID STORE ")), Does.EndWith ("(\\Inbox)"));
			Assert.That (from.Commands.Any (command => command.Contains ("EXPUNGE")), Is.False);
			Assert.That (journal.Current, Is.Null);
		}
	}
}
