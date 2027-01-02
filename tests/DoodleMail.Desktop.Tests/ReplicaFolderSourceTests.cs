// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests
{
	public class ReplicaFolderSourceTests
	{
		const string Original = "Subject: Parent\r\nMessage-Id: <m4@example.test>\r\nContent-Type: text/plain\r\n\r\nOffline original\r\n";

		sealed class ReplicaEncoder : ISemanticEncoder
		{
			/// <summary>
			/// Gets the test vector space used by both the worker and foreground search.
			/// </summary>
			public EmbeddingProfile Profile { get; } = new EmbeddingProfile ("replica-test", 2);

			/// <summary>
			/// Gets the inputs that were not already present in the index.
			/// </summary>
			internal List<string> Encoded { get; } = [];

			/// <summary>
			/// Gets the number of text parts split rather than reused from the passage cache.
			/// </summary>
			internal int PartsSplit { get; private set; }

			/// <summary>
			/// Separates the HTML topic from unrelated summaries.
			/// </summary>
			public float[] Encode (string text)
			{
				Encoded.Add (text);
				return text.Contains ("Cached", StringComparison.Ordinal) ? [1, 0] : [0, 1];
			}

			/// <summary>
			/// Keeps each short fixture part in one passage.
			/// </summary>
			public IEnumerable<string> Passages (string text, CancellationToken cancellationToken)
			{
				cancellationToken.ThrowIfCancellationRequested ();
				PartsSplit++;
				return [text.Trim ()];
			}

			/// <summary>
			/// Releases no native model resources.
			/// </summary>
			public void Dispose ()
			{
			}
		}

		sealed class DownloadPeer
		{
			const string Plain = "Plain alternative";
			const string Html = "<b>Cached =C3=A9</b><script>unsafe()</script><img src=3D\"cid:logo@example.test\">" +
				"<img src=3D\"https://example.test/logo.gif\"><img src=3D\"https://example.test/remote.gif\">";
			const string Image = "R0lGODlh";
			readonly CancellationTokenSource? handoff;
			readonly string alternative = Plain.PadRight (262150);
			readonly string file = "b25l";
			readonly string headers = string.Empty;

			/// <summary>
			/// Requests a graceful handoff during the first large literal.
			/// </summary>
			internal DownloadPeer (CancellationTokenSource handoff)
			{
				this.handoff = handoff;
			}

			/// <summary>
			/// Supplies the same message as an original and as independently addressable parts.
			/// </summary>
			internal DownloadPeer (int fileBytes, bool signed)
			{
				alternative = Plain;
				file = new string ('A', fileBytes);
				headers = "Subject: Update\r\nFrom: Pat <pat@example.test>\r\nMessage-Id: <m7@example.test>\r\n" +
					(signed ? "DKIM-Signature: v=1; a=rsa-sha256; d=example.test; s=test; b=invalid\r\n" : string.Empty) +
					"Content-Type: multipart/mixed; boundary=m\r\n\r\n";
				Message = headers + "--m\r\nContent-Type: multipart/alternative; boundary=a\r\n\r\n" +
					"--a\r\nContent-Type: text/plain\r\n\r\n" + Plain + "\r\n" +
					"--a\r\nContent-Type: multipart/related; boundary=r; start=\"<root@example.test>\"\r\n\r\n" +
					"--r\r\nContent-Type: image/gif\r\nContent-ID: <logo@example.test>\r\nContent-Location: https://example.test/logo.gif\r\n" +
					"Content-Transfer-Encoding: base64\r\n\r\n" + Image + "\r\n" +
					"--r\r\nContent-Type: text/html; charset=utf-8\r\nContent-ID: <root@example.test>\r\n" +
					"Content-Transfer-Encoding: quoted-printable\r\n\r\n" + Html + "\r\n--r--\r\n--a--\r\n" +
					FileBody (file) + FileBody ("dHdv") + "--m--\r\n";
			}

			static string FileBody (string data)
			{
				return "--m\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=same.bin\r\n" +
					"Content-Transfer-Encoding: base64\r\n\r\n" + data + "\r\n";
			}

			static string FilePart (int size)
			{
				return $"(\"APPLICATION\" \"OCTET-STREAM\" NIL NIL NIL \"BASE64\" {size} NIL (\"ATTACHMENT\" (\"FILENAME\" \"same.bin\")))";
			}

			/// <summary>
			/// Gets the original when the peer supports whole-message requests.
			/// </summary>
			internal string? Message { get; }

			/// <summary>
			/// Gets the number of BODY FETCH replies and the encoded literal octets sent.
			/// </summary>
			internal (int Rounds, int Bytes) Transfer { get; private set; }

			/// <summary>
			/// Simulates 40 ms per command and 4 MiB/s of literal throughput.
			/// </summary>
			internal bool Throttle { get; init; }

			/// <summary>
			/// Signals that the second original range was requested, after a durable first range.
			/// </summary>
			internal TaskCompletionSource? Interrupt { get; init; }

			/// <summary>
			/// Describes nested alternatives, a second-position related root and duplicate filenames.
			/// </summary>
			internal string Structure => $"(((\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" {alternative.Length} 1)" +
				$"((\"IMAGE\" \"GIF\" NIL \"<logo@example.test>\" NIL \"BASE64\" {Image.Length} NIL NIL NIL \"https://example.test/logo.gif\")" +
				$"(\"TEXT\" \"HTML\" (\"CHARSET\" \"UTF-8\") \"<root@example.test>\" NIL \"QUOTED-PRINTABLE\" {Html.Length} 1)" +
				" \"RELATED\" (\"START\" \"<root@example.test>\")) \"ALTERNATIVE\")" +
				FilePart (file.Length) + FilePart (4) + " \"MIXED\")";

			/// <summary>
			/// Supplies verified encoded ranges and counts actual transferred literals, including duplicates.
			/// </summary>
			internal async Task<string> ReplyAsync (string command, CancellationToken cancellationToken)
			{
				var items = command.Split (' ', 4);
				int index = items[2] switch { "4" or "5" => 1, "7" => 2, "8" => 3, _ => throw new AssertionException (command) };

				if (items[3] == "(BODY.PEEK[HEADER])" && Message != null) {
					if (Throttle)
						await Task.Delay (40, cancellationToken);

					Transfer = (Transfer.Rounds + 1, Transfer.Bytes + headers.Length);
					return $"* {index} FETCH (UID {items[2]} BODY[HEADER] {{{headers.Length}}}\r\n{headers})";
				}

				int end = items[3].IndexOf ("]<", StringComparison.Ordinal);
				var section = items[3]["(BODY.PEEK[".Length..end];
				var range = items[3][(end + 2)..^2].Split ('.');
				int offset = int.Parse (range[0]);
				var data = section switch {
					"" when Message != null => Message,
					"1" => "A plain message.\r\n",
					"1.1" => alternative,
					"1.2.1" => Image,
					"1.2.2" => Html,
					"2" => file,
					"3" => "dHdv",
					_ => throw new AssertionException (command)
				};
				int count = Math.Min (int.Parse (range[1]), data.Length - offset);

				if (Throttle)
					await Task.Delay (TimeSpan.FromMilliseconds (40 + 1000.0 * count / (4 * 1024 * 1024)), cancellationToken);

				Transfer = (Transfer.Rounds + 1, Transfer.Bytes + count);
				if (section == "1.1" && offset == 0)
					handoff?.Cancel ();

				return $"* {index} FETCH (UID {items[2]} BODY[{section}]<{offset}> {{{count}}}\r\n{data.Substring (offset, count)})";
			}
		}

		static string Fetch (string fields, int index, int uid, string subject, string flags, int? gmailId = null, bool gmail = true, int? modSeq = null,
			int? copiedFrom = null, DownloadPeer? content = null, string? listHeaders = null)
		{
			string headers = listHeaders ?? "List-Id: Updates <updates.example.test>\r\n\r\n";
			const string text = "(\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 18 1)";
			const string pdf = "(\"APPLICATION\" \"PDF\" NIL NIL NIL \"BASE64\" 64 NIL (\"ATTACHMENT\" (\"FILENAME\" \"report.pdf\")))";
			string structure = content?.Structure ?? ((copiedFrom ?? uid) == 7 ? $"({text}{pdf} \"MIXED\")" : text);
			string identity = gmail ? $" X-GM-MSGID {gmailId ?? uid} X-GM-THRID {ulong.MaxValue} X-GM-LABELS (\"Work\")" : string.Empty;
			string version = modSeq.HasValue ? $" MODSEQ ({modSeq})" : string.Empty;

			return $"* {index} FETCH (UID {uid} FLAGS ({flags}){identity}{version} " +
				$"INTERNALDATE \"01-Jan-2026 00:0{uid}:00 +0000\" RFC822.SIZE {content?.Message?.Length ?? (content == null ? Original.Length : 264000)} PREVIEW \"Preview {uid}\" " +
				$"ENVELOPE (NIL \"{subject}\" ((\"Pat\" NIL \"pat\" \"example.test\")) NIL NIL NIL NIL NIL NIL \"<m{copiedFrom ?? uid}@example.test>\") " +
				$"BODYSTRUCTURE {structure} BODY[{fields}] {{{headers.Length}}}\r\n{headers})";
		}

		static async Task ServeAsync (TcpListener listener, CancellationToken cancellationToken, List<string>? commands = null, bool writable = true,
			bool repeated = false, bool gmail = true, bool uidPlus = false, bool interruptCopy = false, TaskCompletionSource? idling = null,
			bool replaceDuringFetch = false, CancellationTokenSource? yieldAfterAll = null, bool rejectDiscovery = false, DownloadPeer? content = null,
			Func<bool>? filed = null, Func<string, string, string?>? search = null, Func<int, string>? listHeaders = null)
		{
			using var socket = await listener.AcceptTcpClientAsync (cancellationToken);
			using var stream = socket.GetStream ();
			using var reader = new StreamReader (stream, Encoding.ASCII);
			using var writer = new StreamWriter (stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
			string flags = "\\Flagged \\Answered";
			string labels = "\"Work\"";
			string selected = string.Empty;
			bool copied = false;
			bool replaced = false;
			string capabilities = (gmail ? " X-GM-EXT-1" : string.Empty) + (uidPlus ? " UIDPLUS" : string.Empty);

			if (idling != null)
				capabilities += " IDLE";
			if (search != null)
				capabilities += " SEARCH=FUZZY";
			if (yieldAfterAll != null)
				capabilities += " SPECIAL-USE";
			await writer.WriteLineAsync ($"* PREAUTH [CAPABILITY IMAP4rev1 NAMESPACE{capabilities} PREVIEW] ready");

			while (await reader.ReadLineAsync (cancellationToken) is { } line) {
				var parts = line.Split (' ', 2);
				var command = parts[1];

				commands?.Add (command);
				if (command == "NAMESPACE")
					await writer.WriteLineAsync ("* NAMESPACE ((\"\" \"/\")) NIL NIL");
				else if (command.StartsWith ("LIST ")) {
					if (rejectDiscovery && selected.Length != 0) {
						await writer.WriteLineAsync ($"* LIST () \"/\" Partial\r\n{parts[0]} NO Listing denied");
						continue;
					}
					await writer.WriteLineAsync ("* LIST (\\HasNoChildren) \"/\" INBOX\r\n* LIST () \"/\" Projects\r\n* LIST (\\Trash) \"/\" Bin");
					if (yieldAfterAll != null)
						await writer.WriteLineAsync ("* LIST (\\All) \"/\" Tous\r\n* LIST (\\Junk) \"/\" Indesirables");
				} else if (command.StartsWith ("STATUS ")) {
					var name = command.Split (' ')[1].Trim ('"');

					Assert.That (name, Is.Not.EqualTo (selected));
					await writer.WriteLineAsync ($"* STATUS {name} (UNSEEN {(name == "Projects" ? 12 : 0)})");
				} else if (command.StartsWith ("EXAMINE ") || command.StartsWith ("SELECT ")) {
					string access = writable && command.StartsWith ("SELECT ") ? "READ-WRITE" : "READ-ONLY";

					selected = command.Split (' ')[1].Trim ('"');
					if (selected == "Indesirables") {
						await writer.WriteLineAsync ($"{parts[0]} NO Spam disabled");
						continue;
					}
					bool inbox = selected == "INBOX";

					if (selected == "Projects" && filed != null)
						copied = filed ();

					int count = inbox ? 3 : (selected == "Tous" || copied && selected == "Projects") ? 1 : 0;

					await writer.WriteLineAsync ($"* {count} EXISTS\r\n* FLAGS (\\Seen \\Flagged \\Answered \\Deleted)\r\n* OK [UIDVALIDITY {(inbox ? 17 : 18)}] valid\r\n* OK [UIDNEXT {(inbox ? 9 : 5 + count)}] next");
					await writer.WriteLineAsync ($"{parts[0]} OK [{access}] selected");
					continue;
				} else if (command == "IDLE" && idling != null) {
					await writer.WriteLineAsync ("+ idling");
					idling.SetResult ();
					Assert.That (await reader.ReadLineAsync (cancellationToken), Is.EqualTo ("DONE"));
					flags = "\\Seen";
					labels = "\"Review\"";
					await writer.WriteLineAsync ($"* 2 FETCH (UID 7 FLAGS ({flags}) X-GM-LABELS ({labels}))");
				} else if (command == "NOOP" && selected == "INBOX" && !gmail && !replaced && !replaceDuringFetch) {
					replaced = true;
					await writer.WriteLineAsync ("* 1 EXPUNGE\r\n* 3 EXISTS\r\n* OK [UIDNEXT 10] next");
				} else if ((selected == "Tous" || selected == "Projects" && copied) && command == "UID SEARCH ALL")
					await writer.WriteLineAsync ("* SEARCH 5");
				else if (selected == "Tous" && command.StartsWith ("UID FETCH 5 ") && command.Contains ("INTERNALDATE")) {
					Assert.That (command, Does.Not.Contain ("ENVELOPE"));
					yieldAfterAll?.Cancel ();
					await writer.WriteLineAsync ($"* 1 FETCH (UID 5 FLAGS ({flags}) X-GM-MSGID 7 X-GM-THRID {ulong.MaxValue} X-GM-LABELS ({labels}) INTERNALDATE \"01-Jan-2026 00:07:00 +0000\")");
				} else if (selected == "Tous" && command.StartsWith ("UID FETCH 5 ") && command.Contains ("FLAGS")) {
					await writer.WriteLineAsync ($"* 1 FETCH (UID 5 FLAGS ({flags}) X-GM-MSGID 7 X-GM-THRID {ulong.MaxValue} X-GM-LABELS ({labels}))");
				} else if (command == "UID SEARCH ALL")
					await writer.WriteLineAsync (selected != "INBOX" ? "* SEARCH" : replaced ? "* SEARCH 7 8 9" : "* SEARCH 4 7 8");
				else if (selected == "INBOX" && command == "UID SEARCH UID 7")
					await writer.WriteLineAsync ("* SEARCH 7");
				else if (search != null && command.StartsWith ("UID SEARCH ")) {
					var reply = search (selected, command);

					if (reply == null)
						return;
					await writer.WriteLineAsync (reply);
				} else if (selected == "INBOX" && command == "UID COPY 7 Projects") {
					if (interruptCopy)
						return;
					copied = true;
					await writer.WriteLineAsync ($"{parts[0]} OK [COPYUID 18 7 5] copied");
					continue;
				} else if (command.StartsWith ("UID FETCH ") && command.Contains ("ENVELOPE")) {
					var fields = command[command.IndexOf ("HEADER.FIELDS", StringComparison.Ordinal)..command.IndexOf (']')];

					if (selected == "Projects" && filed != null && copied) {
						await writer.WriteLineAsync (Fetch (fields, 1, 5, "Parent", "\\Seen", gmail: false, copiedFrom: 4));
					} else if (selected == "Projects" && copied) {
						await writer.WriteLineAsync (Fetch (fields, 1, 5, "Update", flags, gmail: false, copiedFrom: 7));
					} else if (replaced) {
						Assert.That (command, Does.StartWith ("UID FETCH 9 "));
						await writer.WriteLineAsync (Fetch (fields, 3, 9, "Arrival", string.Empty, gmail: false));
					} else {
						await writer.WriteLineAsync (Fetch (fields, 1, 4, "Parent", "\\Seen", gmail: gmail, listHeaders: listHeaders?.Invoke (4)));
						await writer.WriteLineAsync (Fetch (fields, 2, 7, "Update", flags, repeated ? 4 : 7, gmail, content: content, listHeaders: listHeaders?.Invoke (7)));
						await writer.WriteLineAsync (Fetch (fields, 3, 8, "Discard", "\\Deleted", gmail: gmail, listHeaders: listHeaders?.Invoke (8)));
					}
				} else if (content?.Interrupt is { } interrupt && command.Contains ("BODY.PEEK[]<262144.")) {
					interrupt.SetResult ();
					Assert.That (await reader.ReadLineAsync (cancellationToken), Is.Null);
					return;
				} else if (content != null && command.Contains ("(BODY.PEEK["))
					await writer.WriteLineAsync (await content.ReplyAsync (command, cancellationToken));
				else if (command.StartsWith ("UID FETCH 4 (BODY.PEEK[]<0."))
					await writer.WriteLineAsync ($"* 1 FETCH (UID 4 BODY[]<0> {{{Original.Length}}}\r\n{Original})");
				else if (selected == "Projects" && filed != null && copied && command.StartsWith ("UID FETCH 5 (BODY.PEEK[]<0."))
					await writer.WriteLineAsync ($"* 1 FETCH (UID 5 BODY[]<0> {{{Original.Length}}}\r\n{Original})");
				else if (command.StartsWith ("UID FETCH ") && command.Contains ("FLAGS")) {
					if (!UniqueIdSet.TryParse (command.Split (' ')[2], out var ids))
						throw new AssertionException ("Invalid UID set: " + command);

					foreach (var id in ids) {
						var (index, state) = id.Id switch {
							4 => (1, "\\Seen"),
							7 => (2, flags),
							8 => (3, "\\Deleted"),
							_ => throw new AssertionException ("Unknown UID: " + id.Id)
						};

						string names = id.Id == 7 ? labels : "\"Work\"";
						string identity = gmail ? $" X-GM-MSGID {id.Id} X-GM-THRID {ulong.MaxValue} X-GM-LABELS ({names})" : string.Empty;

						await writer.WriteLineAsync ($"* {index - (replaced ? 1 : 0)} FETCH (UID {id.Id} FLAGS ({state}){identity})");
					}
					if (replaceDuringFetch && !replaced) {
						replaced = true;
						await writer.WriteLineAsync ("* 1 EXPUNGE\r\n* 3 EXISTS\r\n* OK [UIDNEXT 10] next");
					}
				} else if (writable && command == "UID STORE 7 +FLAGS.SILENT (\\Seen)")
					flags += " \\Seen";
				else if (writable && command == "UID STORE 7 +FLAGS.SILENT (\\Deleted)")
					flags += " \\Deleted";
				else if (writable && command == "UID STORE 7 -FLAGS.SILENT (\\Flagged)")
					flags = flags.Replace ("\\Flagged ", string.Empty);
				else if (writable && command == "UID STORE 7 +X-GM-LABELS.SILENT (\"Needs review\")")
					labels += " \"Needs review\"";
				else if (writable && command == "UID STORE 7 -X-GM-LABELS.SILENT (\"Needs review\")")
					labels = labels.Replace (" \"Needs review\"", string.Empty);
				else
					throw new AssertionException ("Unexpected IMAP command: " + command);

				await writer.WriteLineAsync ($"{parts[0]} OK done");
			}
		}

		/// <summary>
		/// The selected Inbox is usable before the background pass. A handoff after All Mail
		/// preserves its checkpoint, and a rejected Spam selection does not prevent Trash or IDLE.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public async Task GmailWatchRestoresInboxAfterDiscoveredBackgroundFolders (bool interrupt)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var handoff = CancellationTokenSource.CreateLinkedTokenSource (stop.Token);
			using var watch = CancellationTokenSource.CreateLinkedTokenSource (stop.Token);
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var idling = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var source = new ReplicaFolderSource (owner, "INBOX", true);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);

			listener.Start ();
			var peer = ServeAsync (listener, token, commands, idling: idling, yieldAfterAll: handoff);
			try {
				using var client = new ReplicaImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await owner.KeepAsync (client, token);
				await owner.SynchronizeAsync ("INBOX", token);
				var before = await source.QueryCachedAsync (query, token);
				var original = (await before.ReadReplicaSelectionAsync (1, 1, token)).Messages.Single ();
				var (store, inbox) = owner.Bind ("INBOX");

				Assert.That (store.FindImapFolderKey ("Tous"), Is.Null);
				Assert.That (before.FilingTargets!.Special (SpecialFolder.Trash), Is.Null);
				var listed = await owner.DiscoverAfterSelectionAsync (token);

				Assert.That (listed.Single (folder => folder.FullName == "Projects").Unread, Is.EqualTo (12));
				Assert.That (listed.Single (folder => folder.FullName == "Tous").HasInventory, Is.False);
				Assert.That (store.ReadImapFilingFolders ().Folders.Select (folder => folder.Name), Is.EqualTo (new[] { "INBOX" }));
				if (interrupt) {
					Assert.CatchAsync<OperationCanceledException> (() => owner.WaitForUpdateAsync ("INBOX", handoff.Token, token));
					Assert.That (store.ReadImapPage ([owner.Bind ("Tous").Key], 0, 1).IsComplete, Is.True);
					Assert.That (owner.ReadFolders ().Single (folder => folder.FullName == "Bin").HasInventory, Is.False);
					await owner.WaitForUpdateAsync ("INBOX", token, token);
					Assert.That (client.Inbox.IsOpen, Is.True);
				}

				await owner.WaitForUpdateAsync ("INBOX", token, token);
				var after = await source.QueryCachedAsync (query, token);
				var all = store.ReadImapPage ([inbox, owner.Bind ("Tous").Key], 0, 3);
				var shared = all.Messages.Single (message => message.Key == original.Key);

				Assert.That (all.IsComplete, Is.True);
				Assert.That (shared.Memberships.Select (member => member.UniqueId.Id), Is.EquivalentTo (new uint[] { 5, 7 }));
				Assert.That (owner.BackgroundProblem, Does.Contain ("Spam disabled"));
				Assert.That (after.FilingTargets!.Special (SpecialFolder.Trash)?.Destination?.Name, Is.EqualTo ("Bin"));
				Assert.That (owner.ReadFolders ().Single (folder => folder.FullName == "Projects").HasInventory, Is.False);
				Assert.That (client.Inbox.IsOpen, Is.True);

				await owner.DiscoverAsync (client, ["Projects"], token);
				await owner.WaitForUpdateAsync ("INBOX", token, token);
				Assert.That (client.Inbox.IsOpen, Is.True);
				Assert.That (owner.ReadFolders ().Single (folder => folder.FullName == "Tous").Unread, Is.EqualTo (1));

				var idle = owner.WaitForUpdateAsync ("INBOX", watch.Token, token);

				await idling.Task.WaitAsync (token);
				watch.Cancel ();
				Assert.CatchAsync<OperationCanceledException> (async () => await idle);
				Assert.That (commands.Where (c => c.StartsWith ("EXAMINE ") && c != "EXAMINE INBOX"),
					Is.EqualTo (new[] { "EXAMINE Tous", "EXAMINE Indesirables", "EXAMINE Bin",
						"EXAMINE Tous", "EXAMINE Indesirables", "EXAMINE Bin" }));
				Assert.That (commands.Count (c => c.Contains ("ENVELOPE")), Is.EqualTo (1));

				var current = store.ReadImapPage ([inbox], 0, 3);

				store.QueueImapFlag (current, current.Messages.Single (m => m.Key == original.Key).Memberships.Single ().Key, MessageFlags.Seen, true);
				var saved = new OfflineMailStore (directory.FullName, account.Id).ReadImapHierarchy ();

				Assert.That (saved.Single (f => f.FullName == "Tous").Unread, Is.Zero);
				Assert.That (saved.Single (f => f.FullName == "INBOX").Unread, Is.EqualTo (1));
				Assert.That (saved.Single (f => f.FullName == "INBOX").Count, Is.EqualTo (3));

				store.SaveImapHierarchy ([(inbox, "INBOX", '/', client.Inbox.Attributes, null)], token);
				Assert.That (store.ReadImapFilingFolders ().Folders.Select (f => f.Name), Is.EqualTo (new[] { "INBOX" }));
				Assert.That (store.ReadImapPage ([owner.Bind ("Tous").Key], 0, 1).IsComplete, Is.False);
				Assert.That (store.ReadOldestImapEdit (), Is.Not.Null);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A confirmed subtree move follows mailbox keys, while a missing LIST entry only hides
		/// the path. Neither path changes nor cancellation may lose an unrelated queued edit.
		/// </summary>
		[AvaloniaTest]
		public async Task ReplicaHierarchySurvivesRenameAndInterruptedDiscovery ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var (store, inbox) = owner.Bind ("INBOX");
			var parent = owner.Bind ("A%").Key;
			var child = owner.Bind ("A%.Work").Key;
			var sibling = owner.Bind ("AB.Work").Key;
			var token = stop.Token;

			try {
				using var archive = new LocalStore (directory.FullName);
				var tree = new FolderTreeView (new Preferences (Path.Combine (directory.FullName, "settings.json")));
				var target = new Location (Destination.Account, account, "A%.Work");

				archive.Connect ("localhost");
				tree.Populate ([account], archive.GetFolders (), []);
				await PopulateAsync (store, inbox, token, gmail: false);
				var area = new SearchArea (SearchScope.CurrentAccount, false);
				var query = FolderQuery.Parse ("folder:Work", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Outlook, true);
				var initial = owner.ReadFolders ();

				tree.UpdateBranches (account, initial);
				Assert.That (tree.SearchFolders (target, area, query), Is.Empty);
				Assert.That (ReplicaSearch.NeedsListing (account, initial, target, area, query), Is.True);
				Assert.That (ReplicaSearch.NeedsListing (account, initial, target, default, query), Is.False);
				Assert.That (ReplicaAccount.HasPendingChanges (directory.FullName, account.Id), Is.False);
				var page = store.ReadImapPage ([inbox], 0, 3);
				var member = page.Messages.Single (m => m.Memberships.Single ().UniqueId.Id == 7).Memberships.Single ();
				var edit = store.QueueImapFlag (page, member.Key, MessageFlags.Seen, true);

				store.SaveImapHierarchy ([(inbox, "INBOX", '.', FolderAttributes.Inbox, 7), (parent, "A%", '.', FolderAttributes.NoSelect, null),
						(child, "A%.Work", '.', FolderAttributes.None, 9), (sibling, "AB.Work", '.', FolderAttributes.None, 2)], token);
				tree.UpdateBranches (account, owner.ReadFolders ());
				tree.Select (target);
				Assert.That (tree.FolderLabel (target), Is.EqualTo ("Work"));
				Assert.That (tree.ContainsLocation (target with { Folder = "A%" }), Is.False);
				Assert.That (tree.SearchFolders (target, area, query).Select (item => item.Target.Folder),
					Is.EquivalentTo (new[] { "A%.Work", "AB.Work" }));

				owner.RenameFolder ("A%", "New", '.');
				var renamed = owner.ReadFolders ();

				tree.UpdateBranches (account, renamed);
				Assert.That (tree.SelectedLocation, Is.EqualTo (target with { Folder = "New.Work" }));
				Assert.That (owner.Bind ("New.Work").Key, Is.EqualTo (child));
				Assert.That (owner.Bind ("A%.Work").Key, Is.Not.EqualTo (child));
				Assert.That (owner.Bind ("AB.Work").Key, Is.EqualTo (sibling));
				Assert.Catch<OperationCanceledException> (() => store.SaveImapHierarchy ([(inbox, "INBOX", '.', FolderAttributes.Inbox, null)],
					new CancellationToken (true)));
				Assert.That (owner.ReadFolders (), Is.EqualTo (renamed));

				store.SaveImapHierarchy ([(inbox, "INBOX", '.', FolderAttributes.Inbox, null), (parent, "New", '.', FolderAttributes.NoSelect, null),
						(child, "New.Work", '.', FolderAttributes.None, null)], token);
				var restored = new OfflineMailStore (directory.FullName, account.Id);
				var folders = restored.ReadImapHierarchy ();

				Assert.That (ReplicaSearch.NeedsListing (account, folders, target, area, query), Is.False);
				Assert.That (ReplicaSearch.NeedsListing (account, folders, target, area, query, refresh: true), Is.True);
				Assert.That (folders.Select (f => f.FullName), Is.EquivalentTo (new[] { "INBOX", "New", "New.Work" }));
				Assert.That (folders.Single (f => f.Key == child).Unread, Is.EqualTo (9));
				Assert.That (folders.Single (f => f.Key == inbox).Unread, Is.EqualTo (1));
				Assert.That (restored.ReadOldestImapEdit ()?.Id, Is.EqualTo (edit));

				await owner.QueueFolderReadAsync ("INBOX", token);
				Assert.That (restored.ReadPendingImapEdits ().Select (item => item.UniqueId.Id), Is.EqualTo (new uint[] { 7, 8 }));
				Assert.That (restored.ReadImapHierarchy ().Single (f => f.Key == inbox).Unread, Is.Zero);
				Assert.That (ReplicaAccount.HasPendingChanges (directory.FullName, account.Id), Is.True);
				Assert.Throws<InvalidDataException> (() => ReplicaAccount.HasPendingChanges (directory.FullName, Guid.NewGuid ()));
				Assert.That (File.Exists (Path.Combine (directory.FullName, "account.db")), Is.False);
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A refused LIST with partial data must not replace a previously committed hierarchy
		/// or disturb the foreground selection on an interactively retained client.
		/// </summary>
		[Test]
		public async Task RejectedDiscoveryPreservesTheOfflineTree ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var (store, inbox) = owner.Bind ("INBOX");

			listener.Start ();
			var peer = ServeAsync (listener, token, gmail: false, rejectDiscovery: true);
			try {
				using var client = new ReplicaImapClient ();

				store.SaveImapHierarchy ([(inbox, "INBOX", '/', FolderAttributes.Inbox, null),
					(Guid.NewGuid (), "Saved", '/', FolderAttributes.None, 4)], token);
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				reader.Keep (account.Id, client);
				await owner.SynchronizeAsync ("INBOX", token);
				var before = owner.ReadFolders ();

				Assert.That (owner.NeedsDiscovery, Is.True);
				Assert.That (await owner.DiscoverAfterSelectionAsync (token), Is.EqualTo (before));
				Assert.That (owner.BackgroundProblem, Does.Contain ("Listing denied"));
				Assert.That (owner.NeedsDiscovery, Is.False);
				Assert.That (client.Inbox.IsOpen, Is.True);
				Assert.That (store.FindImapFolderKey ("Partial"), Is.Null);
				Assert.That (owner.ReadFolders ().Single (f => f.FullName == "Saved").Unread, Is.EqualTo (4));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// An expunge and arrival during polling or a refresh after borrowing the connection
		/// can leave the count unchanged. Only the surviving membership follows the refresh.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public async Task WatchReconcilesSameCountReplacementByUid (bool duringFetch)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var source = new ReplicaFolderSource (owner, "INBOX", false);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook, false);

			listener.Start ();
			var peer = ServeAsync (listener, token, commands, gmail: false, replaceDuringFetch: duringFetch);
			try {
				using var client = new ReplicaImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await owner.KeepAsync (client, token);
				await owner.SynchronizeAsync ("INBOX", token);
				var before = await source.QueryCachedAsync (query, token);
				var selected = (InboxRow) (await before.ReadRangeAsync (1, 1, token))[1];
				var target = new Location (Destination.Account, account, "INBOX");
				var inbox = new ReplicaSearch (owner, [(target, "Inbox", query)], false, token);
				var (validity, keys) = inbox.ReadInboxKeys (token);
				var retired = (InboxRow) ((SearchHit) inbox.ReadInboxRows ([4], token)[4]).Entry;
				var merged = new UnifiedInboxIndex ([[(7, 7, null)], keys], false, token);
				var range = merged.SelectedUids ([(0, 3)]);

				Assert.That (range[1], Is.EqualTo (new long[] { 4, 7 }));
				Assert.That (source.IsContentPinned (retired), Is.False);
				var unloaded = inbox.Resolve ([(target, new UniqueId (validity, 7), null)], token);

				Assert.That (unloaded.Keys.Single (), Is.EqualTo (selected.Key));
				Assert.Throws<MailboxPositionsChangedException> (() => inbox.Resolve ([(target, new UniqueId (validity + 1, 7), null)], token));

				if (duringFetch) {
					var other = await client.GetFolderAsync ("Projects", token);

					await other.OpenAsync (FolderAccess.ReadOnly, token);
				}
				Assert.That (await owner.WaitForUpdateAsync ("INBOX", token, token), Is.Null);
				var after = await source.QueryCachedAsync (query, token);
				var rows = await after.ReadRangeAsync (0, after.Count, token);

				Assert.That (client.Inbox.IsOpen, Is.True);
				Assert.That (after.CoverageWarning, Is.Null);
				Assert.That (after.Count, Is.EqualTo (before.Count));
				Assert.That (after.Replica!.FindPosition (before.Replica!, 0), Is.EqualTo (-1));
				Assert.That (after.Replica.FindPosition (before.Replica!, 1), Is.Zero);
				Assert.That (((InboxRow) rows[0]).Key, Is.EqualTo (selected.Key));
				Assert.That (((InboxRow) rows[2]).Uid.Id, Is.EqualTo (9));
				Assert.Throws<InvalidOperationException> (() => source.SetContentPinned (retired, true));
				Assert.That (source.IsContentPinned ((InboxRow) rows[0]), Is.False);
				Assert.That (inbox.ReadInboxRows ([4, 7], token).Keys, Is.EqualTo (new long[] { 7 }));
				Assert.Throws<MailboxPositionsChangedException> (() => inbox.Resolve ([(target, selected.Uid, selected)], token));
				var refreshed = new ReplicaSearch (owner, [(target, "Inbox", query)], false, token);

				Assert.That (refreshed.ReadInboxKeys (token).Keys.Select (item => item.Uid), Is.EqualTo (new long[] { 7, 8, 9 }));
				Assert.That (((SearchHit) refreshed.ReadInboxRows ([9], token)[9]).Subject, Is.EqualTo ("Arrival"));
				Assert.ThrowsAsync<InvalidOperationException> (() => before.ReadReplicaSelectionAsync (0, 1, token));
				Assert.That (commands.Count (command => command == "NOOP"), Is.EqualTo (duringFetch ? 0 : 1));
				Assert.That (commands.Count (command => command == "UID SEARCH ALL"), Is.EqualTo (duringFetch ? 3 : 2));
				Assert.That (File.Exists (Path.Combine (directory.FullName, "account.db")), Is.False);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Changes received while ending IDLE belong to the next owner even though the canceled
		/// wait returns no events. Saved rows must remain readable while IDLE owns the connection.
		/// </summary>
		[Test]
		public async Task WatchRetainsGmailChangesDuringHandoff ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var watch = CancellationTokenSource.CreateLinkedTokenSource (stop.Token);
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var idling = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var source = new ReplicaFolderSource (owner, "INBOX", true);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);

			listener.Start ();
			var peer = ServeAsync (listener, token, commands, idling: idling);
			try {
				using var client = new ReplicaImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await owner.KeepAsync (client, token);
				await owner.SynchronizeAsync ("INBOX", token);
				var idle = owner.WaitForUpdateAsync ("INBOX", watch.Token, token);

				await idling.Task.WaitAsync (token);
				var before = await source.QueryCachedAsync (query, token);
				var saved = (InboxRow) (await before.ReadRangeAsync (1, 1, token))[1];

				Assert.That (saved.Unread, Is.True);
				watch.Cancel ();
				Assert.CatchAsync<OperationCanceledException> (async () => await idle);
				Assert.That (reader.For (account.Id), Is.SameAs (client));
				Assert.That (await owner.WaitForUpdateAsync ("INBOX", token, token), Is.Null);
				var after = await source.QueryCachedAsync (query, token);
				var current = (InboxRow) (await after.ReadRangeAsync (1, 1, token))[1];

				Assert.That (current.Key, Is.EqualTo (saved.Key));
				Assert.That (current.Unread, Is.False);
				Assert.That (await source.ReadGmailLabelsAsync (after, current, token), Is.EqualTo (new[] { "Review" }));
				Assert.That (commands.Count (command => command == "IDLE"), Is.EqualTo (1));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		static async Task ServeCheckpointAsync (TcpListener listener, CancellationToken cancellationToken, List<string> commands,
			bool enable, TaskCompletionSource? selecting = null, Task? resume = null)
		{
			using var socket = await listener.AcceptTcpClientAsync (cancellationToken);
			using var stream = socket.GetStream ();
			using var reader = new StreamReader (stream, Encoding.ASCII);
			using var writer = new StreamWriter (stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
			int version = selecting == null ? 10 : 11;

			await writer.WriteLineAsync ("* PREAUTH [CAPABILITY IMAP4rev1 NAMESPACE ENABLE CONDSTORE QRESYNC PREVIEW] ready");
			while (await reader.ReadLineAsync (cancellationToken) is { } line) {
				var parts = line.Split (' ', 2);
				string command = parts[1];

				commands.Add (command);
				if (command == "NAMESPACE")
					await writer.WriteLineAsync ("* NAMESPACE ((\"\" \"/\")) NIL NIL");
				else if (command.StartsWith ("LIST "))
					await writer.WriteLineAsync ("* LIST (\\HasNoChildren) \"/\" INBOX");
				else if (command == "ENABLE QRESYNC CONDSTORE") {
					if (!enable) {
						await writer.WriteLineAsync ($"{parts[0]} NO unavailable");
						continue;
					}
					await writer.WriteLineAsync ("* ENABLED QRESYNC CONDSTORE");
				} else if (command.StartsWith ("EXAMINE INBOX")) {
					selecting?.TrySetResult ();
					if (resume != null)
						await resume.WaitAsync (cancellationToken);
					await writer.WriteLineAsync ($"* 1 EXISTS\r\n* OK [UIDVALIDITY 17] valid\r\n* OK [UIDNEXT 8] next\r\n* OK [HIGHESTMODSEQ {version}] version");
					if (command.Contains ("QRESYNC"))
						await writer.WriteLineAsync ("* 1 FETCH (UID 7 FLAGS (\\Seen) MODSEQ (11))");
					await writer.WriteLineAsync ($"{parts[0]} OK [READ-ONLY] selected");
					continue;
				} else if (command == "UID SEARCH ALL")
					await writer.WriteLineAsync ("* SEARCH 7");
				else if (command.StartsWith ("UID FETCH 7 ") && command.Contains ("ENVELOPE")) {
					var fields = command[command.IndexOf ("HEADER.FIELDS", StringComparison.Ordinal)..command.IndexOf (']')];

					await writer.WriteLineAsync (Fetch (fields, 1, 7, "Update", string.Empty, gmail: false, modSeq: version));
				} else if (command.StartsWith ("UID FETCH 7 ") && command.Contains ("FLAGS"))
					await writer.WriteLineAsync ("* 1 FETCH (UID 7 FLAGS (\\Seen) MODSEQ (11))");
				else if (command == "NOOP")
					return;
				else
					throw new AssertionException ("Unexpected IMAP command: " + command);

				await writer.WriteLineAsync ($"{parts[0]} OK done");
			}
		}

		/// <summary>
		/// Reads the saved page while a replacement connection is blocked in EXAMINE. Only a
		/// successful ENABLE permits QRESYNC; a refusal still reconciles with UID SEARCH.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task ReconnectShowsSavedMailBeforeRefreshingTheCheckpoint (bool enable)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var source = new ReplicaFolderSource (owner, "INBOX", false);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook, false);
			var selecting = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var resume = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			listener.Start ();
			int port = ((IPEndPoint) listener.LocalEndpoint).Port;
			var peer = ServeCheckpointAsync (listener, token, commands, enable);
			try {
				using var first = new ReplicaImapClient ();

				await first.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.None, token);
				await owner.KeepAsync (first, token);
				await owner.SynchronizeAsync ("INBOX", token);
				var error = Assert.ThrowsAsync<ImapProtocolException> (() => owner.WaitForUpdateAsync ("INBOX", token, token));

				Assert.That (ImapWatchRecovery.IsTransportFailure (error!), Is.True);
				Assert.That (reader.For (account.Id), Is.Null);
				await peer;
				commands.Clear ();
				peer = ServeCheckpointAsync (listener, token, commands, enable, selecting, resume.Task);
				using var second = new ReplicaImapClient ();

				await second.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.None, token);
				await owner.KeepAsync (second, token);
				var refresh = owner.WaitForUpdateAsync ("INBOX", token, token);

				await selecting.Task.WaitAsync (token);
				var cached = await source.QueryCachedAsync (query, token);
				var before = (InboxRow) (await cached.ReadRangeAsync (0, 1, token))[0];

				Assert.That (before.Unread, Is.True);
				Assert.That (refresh.IsCompleted, Is.False);
				resume.SetResult ();
				await refresh;
				var current = await source.QueryCachedAsync (query, token);
				var after = (InboxRow) (await current.ReadRangeAsync (0, 1, token))[0];

				Assert.That (after.Key, Is.EqualTo (before.Key));
				Assert.That (after.Unread, Is.False);
				Assert.That (commands.IndexOf ("ENABLE QRESYNC CONDSTORE"), Is.InRange (0, commands.FindIndex (c => c.StartsWith ("EXAMINE ")) - 1));
				Assert.That (commands.Contains ("EXAMINE INBOX (QRESYNC (17 10))"), Is.EqualTo (enable));
				Assert.That (commands.Contains ("UID SEARCH ALL"), Is.EqualTo (!enable));
				Assert.That (commands.Any (c => c.Contains ("ENVELOPE")), Is.False);

				// Notifications consumed by the reselect must not cause another inventory loop.
				Assert.ThrowsAsync<ImapProtocolException> (() => owner.WaitForUpdateAsync ("INBOX", token, token));
				Assert.That (commands.Last (), Is.EqualTo ("NOOP"));
			} finally {
				resume.TrySetResult ();
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A mapped folder without a special-use attribute is inventoried in the background.
		/// Delivery on another connection can then add or remove a UID while the reader has
		/// that folder open. Neither observation may send unrelated queued edits.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task DeliveryRefreshObservesTheMappedMailboxWithoutReplayingEdits (bool draft)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "test", "example.test", 993) {
				Drafts = draft ? "Projects" : null,
				Sent = draft ? null : "Projects",
				ServerSavesSent = !draft
			};
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var name = FilingFolder.For (account, draft)!;
			var source = new ReplicaFolderSource (owner, name, true);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook, false);
			bool filed = false;

			listener.Start ();
			var peer = ServeAsync (listener, token, commands, gmail: false, uidPlus: true, filed: () => Volatile.Read (ref filed));
			try {
				using var client = new ReplicaImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await owner.KeepAsync (client, token);
				await owner.SynchronizeAsync ("INBOX", token);
				await owner.DiscoverAfterSelectionAsync (token);
				await owner.WaitForUpdateAsync ("INBOX", token, token);

				Assert.That (owner.ReadFolders ().Single (folder => folder.FullName == name).Count, Is.Zero);
				await owner.SynchronizeAsync (name, token);

				var inbox = owner.Store.ReadImapPage ([owner.Bind ("INBOX").Key], 0, 3);
				var key = inbox.Messages.Single (m => m.Memberships.Single ().UniqueId.Id == 7).Memberships.Single ().Key;
				var edit = owner.Store.QueueImapFlag (inbox, key, MessageFlags.Seen, true);

				Volatile.Write (ref filed, true);
				await owner.RefreshDeliveryAsync (name, token);

				var result = await source.QueryCachedAsync (query, token);
				var row = (InboxRow) (await result.ReadRangeAsync (0, 1, token))[0];

				Assert.That (row.Uid.Validity, Is.EqualTo (18));
				Assert.That (row.Uid.Id, Is.EqualTo (5));
				using (var stream = await source.OpenSectionAsync (row, string.Empty, token))
				using (var message = MimeMessage.Load (stream))
					Assert.That (message.Subject, Is.EqualTo ("Parent"));

				var reopened = new ReplicaFolderSource (new OfflineMailStore (directory.FullName, account.Id), owner.Bind (name).Key, name, true);

				using (var stream = reopened.OpenContent (row))
					Assert.That (stream.Length, Is.EqualTo (Original.Length));

				Volatile.Write (ref filed, false);
				await owner.RefreshDeliveryAsync (name, token);

				Assert.That ((await source.QueryCachedAsync (query, token)).Count, Is.Zero);
				Assert.Throws<FileNotFoundException> (() => reopened.OpenContent (row));
				Assert.That (owner.Store.ReadOldestImapEdit ()?.Id, Is.EqualTo (edit));
				Assert.That (commands.Any (command => command.StartsWith ("UID STORE ") || command.StartsWith ("APPEND ")), Is.False);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Queues against the exact destination after restart. A lost reply stays uncertain across
		/// verification passes even when the original UID still exists.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public async Task OfflineCopyRequiresVerifiedDelivery (bool interrupt)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "test", "example.test", 993) { Archive = "Projects" };
			var book = new AccountBook (directory.FullName);
			var owner = new ReplicaAccount (account, directory.FullName, book, reader);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook, false);
			var destination = new Location (Destination.Account, account, "Projects");

			listener.Start ();
			try {
				var peer = ServeAsync (listener, token, commands, gmail: false, uidPlus: true);
				try {
					using var client = new ReplicaImapClient ();

					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					reader.Keep (account.Id, client);
					await owner.SynchronizeAsync ("INBOX", token);
					var before = await new ReplicaFolderSource (owner, "INBOX", true).QueryCachedAsync (query, token);

					Assert.That (before.FilingTargets!.Special (SpecialFolder.Archive), Is.Null);
					Assert.That (before.FilingTargets.Transfer (destination, false), Is.Null);
					await owner.SynchronizeAsync ("Projects", token);
				} finally {
					await peer;
				}

				var reopened = new ReplicaAccount (account, directory.FullName, book, reader);
				var source = new ReplicaFolderSource (reopened, "INBOX", true);
				var store = reopened.Bind ("INBOX").Store;
				var result = await source.QueryCachedAsync (query, token);
				var targets = result.FilingTargets!;
				var copy = targets.Transfer (destination, false)!;

				Assert.That (targets.Transfer (destination with { Account = account with { Id = Guid.NewGuid () } }, true), Is.Null);
				Assert.That (targets.Transfer (destination with { Folder = "INBOX" }, false), Is.Null);
				Assert.That (targets.Special (SpecialFolder.Archive), Is.EqualTo (copy with { Move = true }));
				var refreshed = await source.QueryCachedAsync (query, token);

				Assert.ThrowsAsync<InvalidOperationException> (() => source.QueueFilingAsync (refreshed, [(1, 2)], [], [], copy, token));
				var subset = result.SelectPositions! ([1], token);
				var operation = (await source.QueueFilingAsync (subset, [(0, 1)], [], [], copy, token))!.Value;

				Assert.That ((await reopened.ReplayAsync (token))?.Filing?.OperationId, Is.EqualTo (operation));
				Assert.That (source.FilingWarning (copy, operation, 1), Is.Not.Null);
				Assert.ThrowsAsync<InvalidOperationException> (() => source.QueueFilingAsync (result, [(0, 1)], [], [], copy, token));
				Assert.That (store.ReadPendingImapEdits (), Has.Count.EqualTo (1));

				for (int attempt = 0; attempt < (interrupt ? 2 : 1); attempt++) {
					peer = ServeAsync (listener, token, commands, gmail: false, uidPlus: true, interruptCopy: interrupt);
					try {
						using var client = new ReplicaImapClient ();
						var restart = new ReplicaAccount (account, directory.FullName, book, reader);

						await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
						reader.Keep (account.Id, client);
						if (interrupt && attempt == 0)
							Assert.ThrowsAsync<MailKit.Net.Imap.ImapProtocolException> (() => restart.ReplayAsync (token));
						else if (interrupt)
							Assert.That ((await restart.ReplayAsync (token))?.State, Is.EqualTo (ImapEditState.Uncertain));
						else
							Assert.That (await restart.ReplayAsync (token), Is.Null);
					} finally {
						await peer;
					}
				}

				var receipt = store.ReadImapFiling (operation).Single ();

				Assert.That (receipt.SourceUid.Id, Is.EqualTo (7));
				Assert.That (receipt.DestinationValidity, Is.EqualTo (18));
				Assert.That (receipt.Delivered, Is.EqualTo (!interrupt));
				Assert.That (source.FilingWarning (copy, operation, 1) != null, Is.EqualTo (interrupt));
				Assert.That (commands.Count (command => command.StartsWith ("UID COPY ")), Is.EqualTo (1));
				Assert.That (commands.Count (command => command == "UID SEARCH UID 7"), Is.EqualTo (1));
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Gmail filing works on logical messages. Reject stale hidden replies atomically and
		/// distinguish moving to a label from removing Inbox or trashing the whole message.
		/// </summary>
		[TestCase (GmailFilingAction.Copy)]
		[TestCase (GmailFilingAction.Move)]
		[TestCase (GmailFilingAction.Archive)]
		[TestCase (GmailFilingAction.Trash)]
		public async Task GmailFilingUsesExactLabelRolesAndReplies (GmailFilingAction action)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var source = new ReplicaFolderSource (owner, "INBOX", true);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var projects = new Location (Destination.Account, account, "Projects");

			listener.Start ();
			var peer = ServeAsync (listener, token);
			try {
				try {
					using var client = new ReplicaImapClient ();

					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					reader.Keep (account.Id, client);
					await owner.SynchronizeAsync ("INBOX", token);
					await owner.SynchronizeAsync ("Projects", token);
					await owner.SynchronizeAsync ("Bin", token);
				} finally {
					await peer;
				}

				var store = owner.Bind ("INBOX").Store;
				var result = await source.QueryCachedAsync (query, token);
				var targets = result.FilingTargets!;
				var row = (InboxRow) (await result.ReadRangeAsync (0, 1, token))[0];
				var filing = action switch {
					GmailFilingAction.Archive => targets.Special (SpecialFolder.Archive),
					GmailFilingAction.Trash => targets.Special (SpecialFolder.Trash),
					_ => targets.Transfer (projects, action == GmailFilingAction.Move)
				};

				Assert.That (targets.Transfer (projects with { Folder = "Bin" }, false), Is.Null);
				Assert.That (filing?.GmailAction, Is.EqualTo (action));
				Assert.ThrowsAsync<InvalidOperationException> (() => source.QueueFilingAsync (result, [], [row], [(1, new UniqueId (18, 7))], filing!, token));
				Assert.That (store.ReadPendingImapEdits (), Is.Empty);
				var id = (await source.QueueFilingAsync (result, [], [row], [(1, new UniqueId (17, 7))], filing!, token))!.Value;
				var items = store.ReadGmailFiling (id);

				Assert.That (items.Select (item => item.SourceUid.Id), Is.EqualTo (new uint[] { 4, 7 }));
				Assert.That (items.All (item => item.Action == action && item.ResultUid == null), Is.True);
				Assert.That (items[0].AddLabel, Is.EqualTo (action == GmailFilingAction.Archive ? null : action == GmailFilingAction.Trash ? "\\Trash" : "Projects"));
				Assert.That (items[0].RemoveLabel, Is.EqualTo (action is GmailFilingAction.Move or GmailFilingAction.Archive ? "\\Inbox" : null));
			} finally {
				directory.Delete (true);
			}
		}

		static async Task WithSearchAccountAsync (bool gmail, Func<string, string, string?>? search, Func<int, string>? listHeaders,
			Func<ReplicaAccount, ReplicaFolderSource, string, List<string>, CancellationToken, Task> exercise,
			bool repeated = false, bool uidPlus = true)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var account = new MailAccount (Guid.NewGuid (), gmail ? MailHost.Gmail : MailHost.Other, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);

			listener.Start ();
			var peer = ServeAsync (listener, token, commands, repeated: repeated, gmail: gmail, uidPlus: uidPlus, search: search, listHeaders: listHeaders);
			try {
				using var client = new ReplicaImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				reader.Keep (account.Id, client);
				await owner.SynchronizeAsync ("INBOX", token);
				await owner.SynchronizeAsync ("Bin", token);
				await exercise (owner, new ReplicaFolderSource (owner, "INBOX", true), directory.FullName, commands, token);
			} finally {
				try {
					await peer;
				} finally {
					directory.Delete (true);
				}
			}
		}

		/// <summary>
		/// An offline Empty Folder confirmation needs the saved UIDPLUS capability and
		/// the original special-use mailbox binding, even when the mailbox is empty.
		/// </summary>
		[TestCase (false), TestCase (true)]
		public Task ReplicaEmptyFolderChecksSavedCapability (bool uidPlus)
		{
			return WithSearchAccountAsync (false, null, null, async (owner, _, _, commands, token) => {
				var folders = owner.ReadFolders (token);
				var trash = folders.Single (folder => folder.FullName == "Bin");
				var inbox = folders.Single (folder => folder.FullName == "INBOX");
				int start = commands.Count;

				Assert.That (trash.SupportsUidPlus, Is.EqualTo (uidPlus));
				Assert.ThrowsAsync<MailboxPositionsChangedException> (() => owner.CaptureEmptyFolderAsync ("Bin", inbox.Key, token));
				Assert.ThrowsAsync<InvalidOperationException> (() => owner.CaptureEmptyFolderAsync ("INBOX", inbox.Key, token));

				if (uidPlus) {
					var page = await owner.CaptureEmptyFolderAsync ("Bin", trash.Key, token);

					Assert.That (page.IsComplete, Is.True);
					Assert.That (page.Messages, Is.Empty);
				} else {
					Assert.ThrowsAsync<InvalidOperationException> (() => owner.CaptureEmptyFolderAsync ("Bin", trash.Key, token));
				}

				Assert.That (commands, Has.Count.EqualTo (start));
				Assert.That (owner.Store.ReadPendingImapEdits (), Is.Empty);
			}, uidPlus: uidPlus);
		}

		/// <summary>
		/// Count undeleted peers outside the filtered view without authorizing a mutation.
		/// A changed generation on the displayed occurrence or a changed revision after
		/// confirmation must not select replacement messages.
		/// </summary>
		[TestCase ("identifier", 2)]
		[TestCase ("same link", 2)]
		[TestCase ("different token", 1)]
		[TestCase ("ambiguous identifier", 1)]
		public Task ReplicaListCleanupBindsTheConfirmedMatches (string match, int count)
		{
			const string link = "List-Unsubscribe: <https://example.test/leave?private=one>\r\n\r\n";
			const string id = "List-Id: Updates <updates.example.test>\r\n";
			var headers = match == "identifier" ? id + link : link;

			return WithSearchAccountAsync (false, null, uid => uid != 4 ? headers : match switch {
				"different token" => link.Replace ("one", "two"),
				"ambiguous identifier" => id + id + link,
				"identifier" => id.ToUpperInvariant () + link.Replace ("one", "two"),
				_ => headers
			}, async (owner, source, _, commands, token) => {
				var query = FolderQuery.Parse ("subject:Update", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
				var result = await source.QueryCachedAsync (query, token);
				var row = (InboxRow) (await result.ReadRangeAsync (0, 1, token))[0];
				using var stream = new MemoryStream (Encoding.ASCII.GetBytes (headers));
				var command = ListUnsubscribe.FromHeaders (HeaderList.Load (stream))!;
				var filing = result.FilingTargets!.Special (SpecialFolder.Trash)!;
				var page = source.CaptureList (result, row, command, token);

				Assert.That (result.Count, Is.EqualTo (1));
				Assert.That (result.FilingTargets.HasListHeaders, Is.True);
				Assert.That (page.Messages, Has.Count.EqualTo (count));
				Assert.That (owner.Store.ReadPendingImapEdits (), Is.Empty);
				Assert.Throws<MailboxPositionsChangedException> (() =>
					source.CaptureList (result, row with { Uid = new UniqueId (42, row.Uid.Id) }, command, token));
				Assert.That (commands.Any (line => line.Contains ("private=")), Is.False);

				var operation = source.QueueListCleanup (result, page, filing, token);
				var selected = owner.Store.ReadImapFiling (operation!.Value).Select (item => item.SourceUid.Id);

				Assert.That (selected, Is.EquivalentTo (count == 2 ? new uint[] { 4, 7 } : new uint[] { 7 }));
				Assert.Throws<InvalidOperationException> (() => source.QueueListCleanup (result, page, filing, token));
			});
		}

		/// <summary>
		/// Repeated Gmail occurrences count as one message in the confirmation and one
		/// shared Trash label change in the journal.
		/// </summary>
		[Test]
		public Task ReplicaListCleanupTrashesOneGmailMessageOnce ()
		{
			return WithSearchAccountAsync (true, null, null, async (owner, source, _, _, token) => {
				var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
				var result = await source.QueryCachedAsync (query, token);
				var row = (InboxRow) (await result.ReadRangeAsync (0, 1, token))[0];
				var command = new ListUnsubscribe ("https://example.test/leave", null, "updates.example.test");
				var filing = result.FilingTargets!.Special (SpecialFolder.Trash)!;
				var page = source.CaptureList (result, row, command, token);
				var operation = source.QueueListCleanup (result, page, filing, token);
				var item = owner.Store.ReadGmailFiling (operation!.Value).Single ();

				Assert.That (page.Messages.Single ().Memberships, Has.Count.EqualTo (2));
				Assert.That (item.Action, Is.EqualTo (GmailFilingAction.Trash));
				Assert.That (item.MessageKey, Is.EqualTo (row.ReplicaMessageKey));
			}, repeated: true);
		}

		/// <summary>
		/// An older summary set without both fields must disable cleanup even for an exact ID hit.
		/// </summary>
		[Test]
		public Task ReplicaListCleanupRequiresFolderHeaderCoverage ()
		{
			return WithSearchAccountAsync (false, null, null, async (owner, source, directory, _, token) => {
				using var db = new SqliteConnection ($"Data Source={Path.Combine (directory, "replica.db")};Pooling=False");
				using var cmd = db.CreateCommand ();

				db.Open ();
				cmd.CommandText = """
					INSERT INTO header_sets(names) VALUES('["List-Id"]');
					UPDATE message_summaries SET header_set=last_insert_rowid() WHERE message=(SELECT message FROM imap_members WHERE uid=4);
					""";
				cmd.ExecuteNonQuery ();
				var query = FolderQuery.Parse ("subject:Update", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
				var result = await source.QueryCachedAsync (query, token);
				var row = (InboxRow) (await result.ReadRangeAsync (0, 1, token))[0];
				var command = new ListUnsubscribe ("https://example.test/leave", null, "updates.example.test");

				Assert.That (result.FilingTargets!.HasListHeaders, Is.False);
				Assert.Throws<InvalidOperationException> (() => source.CaptureList (result, row, command, token));
				Assert.That (owner.Store.ReadPendingImapEdits (), Is.Empty);
			});
		}

		/// <summary>
		/// Combine live decisions with local attachment, flag and Boolean predicates before
		/// paging. The selected UID remains a journalable occurrence, not a server position.
		/// </summary>
		[TestCase ("fuzzy:receipt has:attachment", "FUZZY", false)]
		[TestCase ("older_than:3m", "X-GM-RAW", true)]
		[TestCase ("category:updates", "X-GM-RAW", true)]
		[TestCase ("budget AROUND 1 forecast", "X-GM-RAW", true)]
		[TestCase ("body:receipt", "BODY", false)]
		[TestCase ("header:X-Mailer:Thunderbird", "HEADER", false)]
		[TestCase ("thread:(fuzzy:receipt) subject:Update", "FUZZY", false)]
		public Task ReplicaSearchBindsLiveResults (string text, string expected, bool gmail)
		{
			return WithSearchAccountAsync (gmail, (_, _) => "* SEARCH 4 7 8", null, async (owner, source, _, commands, token) => {
				var local = gmail ? MailSearchPlan.ParseGmailReplica (text, SearchSyntax.Gmail, []) : null;
				var query = local == null ? FolderQuery.Parse (text, MailSortField.Index, false, FolderFilter.Unread, SearchSyntax.Gmail, true) :
					FolderQuery.ForGmailReplica (owner.Account.Id, local, false, text, MailSortField.Index, false, FolderFilter.Unread, SearchSyntax.Gmail, []);
				var result = await source.QueryServerAsync (query, token);
				var row = (InboxRow) (await result.ReadRangeAsync (0, 1, token))[0];

				Assert.That (commands.Count (command => command.StartsWith ("UID SEARCH " + expected)), Is.EqualTo (1));
				Assert.That (result.Count, Is.EqualTo (1));
				Assert.That (result.CoverageWarning, Is.Null);
				Assert.That (row.Uid.Validity, Is.EqualTo (17));
				Assert.That (row.Uid.Id, Is.EqualTo (7));
				await source.QueueFlagsAsync (result, [], [row], MessageFlags.Seen, true, token);
				Assert.That (owner.Store.ReadPendingImapEdits ().Single ().MembershipKey, Is.EqualTo (row.Key));
				Assert.ThrowsAsync<InvalidOperationException> (() => result.ReadReplicaSelectionAsync (0, 1, token));
			});
		}

		/// <summary>
		/// A negative HEADER condition uses the server only for unchecked fields, not
		/// to overturn a confirmed local match or expose a replica label expression.
		/// </summary>
		[Test]
		public Task ReplicaSearchCompletesOnlyMissingHeaderEvidence ()
		{
			return WithSearchAccountAsync (true, (_, _) => "* SEARCH 4", null, async (owner, source, _, commands, token) => {
				const string text = "header:List-Id:updates -header:X-Mailer:Thunderbird";
				var query = FolderQuery.Parse (text, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
				var cached = await source.QueryCachedAsync (query, token);
				var result = await source.QueryServerAsync (query, token);
				var row = (InboxRow) (await result.ReadRangeAsync (0, 1, token))[0];

				Assert.That (cached.UnknownCount, Is.EqualTo (2));
				Assert.That (query.NeedsReplicaServer (null, true), Is.True);
				Assert.That (query.NeedsReplicaServer (null, false), Is.False);
				Assert.That (result.UnknownCount, Is.Zero);
				Assert.That (result.Count, Is.EqualTo (1));
				Assert.That (row.Uid.Id, Is.EqualTo (7));

				var labels = query.WithPlan (MailSearchPlan.ParseGmailReplica ("label:Work " + text, SearchSyntax.Gmail, [])!);

				Assert.That (labels.NeedsReplicaServer (null, true), Is.False);
				Assert.ThrowsAsync<InvalidOperationException> (() => source.QueryServerAsync (labels, token));
				Assert.That (commands.Any (line => line.Contains ("label:Work")), Is.False);
			});
		}

		/// <summary>
		/// A negative live predicate is evaluated separately for each mailbox. Reusing the
		/// selected mailbox must not repeat inventory or let old UID answers survive an edit.
		/// </summary>
		[Test]
		public Task ReplicaSearchKeepsMailboxDecisionsSeparate ()
		{
			return WithSearchAccountAsync (false, (folder, _) => folder == "INBOX" ? "* SEARCH 4" : "* SEARCH", null,
				async (owner, source, _, commands, token) => {
					var query = FolderQuery.Parse ("-fuzzy:receipt", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
					var inbox = new Location (Destination.Account, owner.Account, "INBOX");
					var bin = inbox with { Folder = "Bin" };
					var combined = await ReplicaSearch.QueryServerAsync (owner, [(bin, "Bin", query), (inbox, "Inbox", query)], true, token);
					var hit = combined.ReadHits (token).Single ();

					Assert.That (hit.Folder, Is.EqualTo (inbox));
					Assert.That (((InboxRow) hit.Entry).Uid.Id, Is.EqualTo (7));
					Assert.That (commands.Count (command => command.StartsWith ("UID SEARCH FUZZY")), Is.EqualTo (2));

					var current = await source.QueryServerAsync (query, token);
					int start = commands.Count;
					var plans = await owner.ResolveSearchAsync ([(inbox, "Inbox", query)], token);
					var key = owner.Bind ("INBOX").Key;
					var plan = plans[key].Single ();

					Assert.That (commands.Skip (start), Has.Exactly (1).StartsWith ("UID SEARCH FUZZY"));
					Assert.That (commands.Skip (start).Any (line => line.StartsWith ("UID FETCH ") || line == "UID SEARCH ALL"), Is.False);
					Assert.Throws<InvalidOperationException> (() => owner.Store.CaptureImapResults ([owner.Bind ("Bin").Key], query.Field, false, plan));
					await source.QueueFlagsAsync (current, [(0, 1)], [], MessageFlags.Seen, true, token);
					Assert.Throws<InvalidOperationException> (() => owner.Store.CaptureImapResults ([key], query.Field, false, plan));
				});
		}

		/// <summary>
		/// Unsupported, interrupted and displaced searches never produce an exact-match fallback
		/// or treat unverified server UIDs as negative evidence.
		/// </summary>
		[TestCase ("unsupported")]
		[TestCase ("disconnected")]
		[TestCase ("replaced")]
		[TestCase ("unknown")]
		public Task ReplicaSearchRejectsUnverifiedEvidence (string failure)
		{
			return WithSearchAccountAsync (false, failure == "unsupported" ? null : (_, _) => failure switch {
				"replaced" => "* 1 EXPUNGE\r\n* 3 EXISTS\r\n* SEARCH 7",
				"unknown" => "* SEARCH 6",
				_ => null
			}, null, (owner, source, _, commands, token) => {
				var query = FolderQuery.Parse ("-fuzzy:receipt", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);

				Assert.ThrowsAsync<InvalidOperationException> (() => source.QueryCachedAsync (query, token));
				if (failure == "unsupported") {
					var error = Assert.ThrowsAsync<InvalidOperationException> (() => source.QueryServerAsync (query, token));

					Assert.That (error!.Message, Does.Contain ("SEARCH=FUZZY"));
					Assert.That (commands.Any (line => line.Contains ("receipt")), Is.False);
				} else if (failure == "disconnected") {
					Assert.ThrowsAsync<ImapProtocolException> (() => source.QueryServerAsync (query, token));
				} else if (failure == "unknown") {
					Assert.ThrowsAsync<InvalidDataException> (() => source.QueryServerAsync (query, token));
				} else {
					Assert.ThrowsAsync<InvalidOperationException> (() => source.QueryServerAsync (query, token));
				}

				Assert.That (owner.Store.ReadPendingImapEdits (), Is.Empty);
				return Task.CompletedTask;
			});
		}

		/// <summary>
		/// A server without MOVE or UIDPLUS permits only flag deletion. Keep the flagged row visible
		/// after restart and never send a mailbox-wide expunge.
		/// </summary>
		[Test]
		public async Task DeleteWithoutUidPlusOrMoveMarksOnlyTheSelectedUid ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "test", "example.test", 993);
			var book = new AccountBook (directory.FullName);
			var owner = new ReplicaAccount (account, directory.FullName, book, reader);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook, false);

			listener.Start ();
			var peer = ServeAsync (listener, token, commands, gmail: false);
			try {
				using var client = new ReplicaImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				reader.Keep (account.Id, client);
				await owner.SynchronizeAsync ("INBOX", token);
				var reopened = new ReplicaAccount (account, directory.FullName, book, reader);
				var source = new ReplicaFolderSource (reopened, "INBOX", true);
				var result = await source.QueryCachedAsync (query, token);
				var targets = result.FilingTargets!;

				Assert.That (targets.CanTransfer, Is.False);
				Assert.That (await source.QueueFilingAsync (result, [(1, 2)], [], [], targets.Special (SpecialFolder.Trash)!, token), Is.Null);
				Assert.That (await reopened.ReplayAsync (token), Is.Null);
				var current = await source.QueryCachedAsync (query, token);

				Assert.That (current.Count, Is.EqualTo (3));
				Assert.That (((InboxRow) (await current.ReadRangeAsync (1, 1, token))[1]).Deleted, Is.True);
				Assert.That (commands.Where (c => c.StartsWith ("UID STORE ") || c.Contains ("EXPUNGE")),
					Is.EqualTo (new[] { "UID STORE 7 +FLAGS.SILENT (\\Deleted)" }));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A pending label changes local matches across restart. Replay patches only the named
		/// label and verifies the addition and removal without changing any folder UID.
		/// </summary>
		[Test]
		public async Task GmailLabelSearchFollowsQueuedAndVerifiedChanges ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var book = new AccountBook (directory.FullName);
			var owner = new ReplicaAccount (account, directory.FullName, book, reader);
			var source = new ReplicaFolderSource (owner, "INBOX", true);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var tagged = query.WithPlan (MailSearchPlan.ParseGmailReplica ("tag:\"Needs review\" label:Work", SearchSyntax.Gmail, [])!);
			var untagged = query.WithPlan (MailSearchPlan.ParseGmailReplica ("NOT tag:\"Needs review\"", SearchSyntax.Outlook, [])!);

			try {
				var (store, key) = owner.Bind ("INBOX");

				await PopulateAsync (store, key, token);
				var all = await source.QueryCachedAsync (query, token);
				var row = (InboxRow) (await all.ReadRangeAsync (1, 1, token))[1];

				Assert.That (await source.ReadGmailLabelsAsync (all, row, token), Is.EqualTo (new[] { "Work" }));
				Assert.That ((await source.QueryCachedAsync (tagged, token)).Count, Is.Zero);
				foreach (var system in new[] { "\\Trash", "INBOX", "[Gmail]/All Mail", "[GoogleMail]/Spam" })
					Assert.ThrowsAsync<ArgumentException> (() => source.QueueGmailLabelAsync (all, [], [row], system, true, token));
				Assert.That (store.ReadPendingImapEdits (), Is.Empty);
				await source.QueueGmailLabelAsync (all, [], [row], "Needs review", true, token);
				Assert.ThrowsAsync<InvalidOperationException> (() => source.QueueGmailLabelAsync (all, [(0, 2)], [], "Work", false, token));

				var reopened = new ReplicaAccount (account, directory.FullName, book, reader);
				var restored = new ReplicaFolderSource (reopened, "INBOX", true);

				// The test account has no saved sign-in. A failed open must leave the edits searchable.
				Assert.ThrowsAsync<KeyNotFoundException> (() => reopened.SynchronizeAsync ("INBOX", token));
				Assert.That (reader.For (account.Id), Is.Null);
				Assert.That (reopened.Bind ("INBOX").Key, Is.EqualTo (key));
				var pending = await restored.QueryCachedAsync (tagged, token);
				var match = (InboxRow) (await pending.ReadRangeAsync (0, 1, token))[0];

				Assert.That (pending.Count, Is.EqualTo (1));
				Assert.That (match.Key, Is.EqualTo (row.Key));
				Assert.That (await restored.ReadGmailLabelsAsync (pending, match, token), Is.EquivalentTo (new[] { "Work", "Needs review" }));
				Assert.That ((await restored.QueryCachedAsync (untagged, token)).Count, Is.EqualTo (1));
				listener.Start ();
				var peer = ServeAsync (listener, token, commands);

				try {
					using var client = new ReplicaImapClient ();

					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					reader.Keep (account.Id, client);
					Assert.That (await reopened.SynchronizeAsync ("INBOX", token), Is.Null);
					var verified = await restored.QueryCachedAsync (tagged, token);

					Assert.That (verified.Count, Is.EqualTo (1));
					await restored.QueueGmailLabelAsync (verified, [(0, 1)], [], "Needs review", false, token);
					Assert.That ((await restored.QueryCachedAsync (tagged, token)).Count, Is.Zero);
					Assert.That (await reopened.ReplayAsync (token), Is.Null);
				} finally {
					await peer;
				}

				var remaining = await restored.QueryCachedAsync (untagged, token);
				var current = (InboxRow) (await remaining.ReadRangeAsync (1, 1, token))[1];

				Assert.That (current.Key, Is.EqualTo (row.Key));
				Assert.That (await restored.ReadGmailLabelsAsync (remaining, current, token), Is.EqualTo (new[] { "Work" }));
				Assert.That (commands.Where (c => c.StartsWith ("UID STORE ")), Is.EqualTo (new[] {
					"UID STORE 7 +X-GM-LABELS.SILENT (\"Needs review\")", "UID STORE 7 -X-GM-LABELS.SILENT (\"Needs review\")"
				}));
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Mixed searches must not submit local labels as raw Gmail queries to another account,
		/// even when a saved expression hides the label or the other account is also Gmail.
		/// </summary>
		[AvaloniaTest]
		public void MixedLabelSearchStaysInTheSelectedAccount ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var other = account with { Id = Guid.NewGuid (), Login = "other" };
			var area = new SearchArea (SearchScope.AllAccounts, false);
			var target = new Location (Destination.Inbox);
			var saved = new SavedSearch ("Tagged", "tag:Work", SearchSyntax.Outlook, area, "all", FolderFilter.All, MailSortField.Date, true);

			try {
				using var archive = new LocalStore (directory.FullName);
				var tree = new FolderTreeView (new Preferences (Path.Combine (directory.FullName, "settings.json")));

				archive.Connect ("localhost");
				tree.Populate ([account, other], archive.GetFolders (), []);
				tree.UpdateBranches (account, Array.Empty<ImapFolderInfo> ());
				tree.UpdateBranches (other, Array.Empty<ImapFolderInfo> ());

				foreach (var (text, syntax) in new[] { ("label:Work", SearchSyntax.Gmail), ("tag:Work", SearchSyntax.Outlook),
					("query:Tagged", SearchSyntax.Outlook), ("thread:(query:Tagged)", SearchSyntax.Outlook) }) {
					var plan = MailSearchPlan.ParseGmailReplica (text, syntax, [saved], mixedAccounts: true)!;
					var query = FolderQuery.ForGmailReplica (account.Id, plan, true, text, MailSortField.Date, true, FolderFilter.All, syntax, [saved]);
					var folder = tree.SearchFolders (target, area, query).Single ();

					Assert.That (folder.Target.Account, Is.EqualTo (account));
					Assert.That (folder.Query.CanSearchCache, Is.True);
					Assert.That (query.ForAccount (other).CanMatch, Is.False);
					Assert.That (query.ForAccount (null).CanMatch, Is.False);
					Assert.Throws<InvalidOperationException> (() => folder.Query.Criteria (false));
					Assert.Throws<InvalidOperationException> (() => query.ForAccount (other).Criteria (false));

					var both = FolderQuery.ForGmailReplica (new HashSet<Guid> { account.Id, other.Id }, plan, true, text,
						MailSortField.Date, true, FolderFilter.All, syntax, [saved]);
					var scopes = tree.SearchFolders (target, area, both).ToArray ();

					Assert.That (scopes.Select (scope => scope.Target.Account), Is.EquivalentTo (new[] { account, other }));
					Assert.That (scopes.All (scope => scope.Query.CanSearchReplica), Is.True);
				}

				var native = saved with { Text = "category:updates label:Work", Syntax = SearchSyntax.Gmail };

				Assert.Throws<FormatException> (() => MailSearchPlan.ParseGmailReplica (native.Text, native.Syntax, [], mixedAccounts: true));
				Assert.Throws<FormatException> (() => MailSearchPlan.ParseGmailReplica ("query:Tagged", SearchSyntax.Outlook, [native], mixedAccounts: true));
				var portable = MailSearchPlan.ParseGmailReplica ("subject:Work", SearchSyntax.Gmail, [], mixedAccounts: true)!;
				var mixed = FolderQuery.ForGmailReplica (account.Id, portable, true, "subject:Work", MailSortField.Date, true,
					FolderFilter.All, SearchSyntax.Gmail, []);
				var accounts = tree.SearchFolders (target, area, mixed).Select (item => item.Target.Account?.Id).Distinct ();

				Assert.That (accounts, Is.EquivalentTo (new Guid?[] { account.Id, other.Id, null }));
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// An ordinary IMAP copy shares the MIME identifier but not its pin, flags or filing target.
		/// Resolve both displayed rows against their own generations after a combined re-sort.
		/// </summary>
		[Test]
		public async Task CombinedSearchFilesIndependentImapCopies ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var inbox = new Location (Destination.Account, account, "INBOX");
			var projects = inbox with { Folder = "Projects" };
			var query = FolderQuery.Parse ("subject:Update", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Outlook, true);

			listener.Start ();
			var peer = ServeAsync (listener, token, gmail: false, uidPlus: true);
			try {
				using (var client = new ReplicaImapClient ()) {
					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					await owner.KeepAsync (client, token);
					await owner.SynchronizeAsync ("INBOX", token);
					var destination = await client.GetFolderAsync ("Projects", token);

					await client.Inbox.CopyToAsync (new UniqueId (17, 7), destination, token);
					await owner.SynchronizeAsync ("Projects", token);
					await owner.SynchronizeAsync ("Bin", token);
				}

				var search = new ReplicaSearch (owner, [(inbox, "Inbox", query), (projects, "Projects", query)], true, token);
				var hits = SearchHit.Sort (search.ReadHits (token), query with { Descending = false });

				Assert.That (hits.Select (hit => hit.Folder), Is.EqualTo (new[] { projects, inbox }));
				Assert.That (hits[0].MessageId, Is.EqualTo (hits[1].MessageId));
				Assert.That (hits[0].Replica?.Message, Is.Not.EqualTo (hits[1].Replica?.Message));
				var copiesFolder = new ReplicaFolderSource (owner, projects.Folder, true);
				var originalFolder = new ReplicaFolderSource (owner, inbox.Folder, true);

				copiesFolder.SetContentPinned ((InboxRow) hits[0].Entry, true);
				Assert.That (copiesFolder.IsContentPinned ((InboxRow) hits[0].Entry), Is.True);
				Assert.That (originalFolder.IsContentPinned ((InboxRow) hits[1].Entry), Is.False);

				var thread = FolderQuery.Parse ("thread:(subject:Update)", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Outlook, true);
				var copies = new ReplicaSearch (owner, [(inbox, "Inbox", thread), (projects, "Projects", thread)], true, token);

				Assert.That (copies.ReadHits (token).Select (hit => hit.Replica?.Message),
					Is.EquivalentTo (hits.Select (hit => hit.Replica?.Message)));
				var context = search.ReadContext ([(inbox, "Inbox"), (projects, "Projects")], hits, hits[0], true, token);

				Assert.That (context.Cards, Is.EquivalentTo (hits));
				var (page, keys) = search.Resolve (hits.Select (hit => (hit.Folder, ((InboxRow) hit.Entry).Uid, hit.Entry as InboxRow)), token);
				var filing = search.Targets (inbox)!.Special (SpecialFolder.Trash)!;
				var operation = ReplicaFolderSource.QueueFiling (search.Store, page, keys, filing, token);
				var receipts = search.Store.ReadImapFiling (operation!.Value);

				Assert.That (receipts.Select (item => (item.SourceFolderKey, item.SourceUid.Validity, item.SourceUid.Id)), Is.EquivalentTo (new[] {
					(owner.Bind ("INBOX").Key, 17u, 7u), (owner.Bind ("Projects").Key, 18u, 5u)
				}));
				Assert.That (File.Exists (Path.Combine (directory.FullName, "account.db")), Is.False);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A read parent in Inbox and a label placement in All Mail can satisfy different thread
		/// conditions. Only the unread placement selected by the outer folder is an action target.
		/// </summary>
		[AvaloniaTest]
		public async Task ConversationSearchResolvesEachMailboxBeforeGmailGrouping ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listed = new CancellationTokenSource ();
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var inbox = new Location (Destination.Account, account, "INBOX");
			var all = inbox with { Folder = "Tous" };
			var area = new SearchArea (SearchScope.CurrentAccount, false);
			const string text = "folder:Tous thread:(folder:Inbox subject:Parent label:Work) thread:(folder:Tous ext:pdf) -thread:(subject:Discard)";
			var plan = MailSearchPlan.ParseGmailReplica (text, SearchSyntax.Gmail, [])!;
			var query = FolderQuery.ForGmailReplica (account.Id, plan, false, text, MailSortField.Date, true, FolderFilter.Unread, SearchSyntax.Gmail, []);

			listener.Start ();
			var peer = ServeAsync (listener, token, yieldAfterAll: listed);
			try {
				using var archive = new LocalStore (directory.FullName);
				var tree = new FolderTreeView (new Preferences (Path.Combine (directory.FullName, "settings.json")));

				archive.Connect ("localhost");
				tree.Populate ([account], archive.GetFolders (), []);
				using (var client = new ReplicaImapClient ()) {
					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					await owner.KeepAsync (client, token);
					await owner.SynchronizeAsync ("INBOX", token);
					await owner.DiscoverAfterSelectionAsync (token);
					tree.UpdateBranches (account, owner.ReadFolders ().Where (folder => folder.FullName is "INBOX" or "Tous").ToArray ());
					var negative = FolderQuery.Parse ("-thread:(folder:Tous)", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook, true);
					var incomplete = new ReplicaSearch (owner, tree.SearchFolders (inbox, area, negative).ToArray (), true, token);

					Assert.That (incomplete.Snapshot.IsComplete, Is.False);
					Assert.That (incomplete.ReadHits (token), Is.Empty);
					await owner.SynchronizeAsync ("Tous", token);
				}

				var scope = tree.SearchFolders (inbox, area, query).ToArray ();
				var search = new ReplicaSearch (owner, scope, true, token);
				var hit = search.ReadHits (token).Single ();
				var row = (InboxRow) hit.Entry;
				var (page, keys) = search.Resolve ([(all, row.Uid, row)], token);
				var member = page.Messages.Single ().Memberships.Single ();

				Assert.That (search.Complete, Is.True);
				Assert.That (hit.Folder, Is.EqualTo (all));
				Assert.That (hit.Subject, Is.EqualTo ("Update"));
				Assert.That (member.FolderKey, Is.EqualTo (owner.Bind ("Tous").Key));
				Assert.That ((member.UniqueId.Validity, member.UniqueId.Id), Is.EqualTo ((18u, 5u)));
				Assert.That (keys.Single (), Is.EqualTo (row.Key));
				Assert.Throws<MailboxPositionsChangedException> (() => search.Resolve ([(inbox, row.Uid, row)], token));
				Assert.That (new ReplicaSearch (owner, scope, false, token).ReadHits (token), Is.Empty);

				var uncertain = FolderQuery.Parse ("thread:(subject:Parent) (folder:Tous OR body:missing)", MailSortField.Date, true,
					FolderFilter.All, SearchSyntax.Outlook, true);
				var partial = new ReplicaSearch (owner, tree.SearchFolders (inbox, area, uncertain).ToArray (), true, token);

				Assert.That (partial.Snapshot.Unconfirmed, Is.EqualTo (1));
				Assert.That (partial.ReadHits (token).Single ().Folder, Is.EqualTo (all));
				Assert.That (partial.Snapshot.Read (0, 1, token).Messages.Single ().Memberships.Single ().Key, Is.EqualTo (row.Key));
				Assert.That (partial.Targets (all), Is.Null);
				Assert.Throws<InvalidOperationException> (() => partial.Resolve ([(all, row.Uid, row)], token));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A confirmed body hit on a read parent settles the group for unread replies. A missing
		/// reply body cannot establish a negative, even for the parent whose body is available.
		/// </summary>
		[Test]
		public async Task ReplicaThreadBodyEvidenceSurvivesNegationAndViewFilters ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var folder = Guid.NewGuid ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;

			try {
				var store = new OfflineMailStore (directory.FullName, Guid.NewGuid ());
				var source = new ReplicaFolderSource (store, folder, "INBOX", true);
				var positive = FolderQuery.Parse ("thread:(body:Offline)", MailSortField.Subject, false, FolderFilter.Unread, SearchSyntax.Outlook, true);
				var negative = FolderQuery.Parse ("NOT thread:(body:missing)", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook, true);

				await PopulateAsync (store, folder, token);
				var found = await source.QueryCachedAsync (positive, token);
				var undecided = await source.QueryCachedAsync (negative, token);

				Assert.That (found.UnknownCount, Is.Zero);
				Assert.That (found.Replica!.Coverage, Is.Not.Null);
				Assert.That ((await found.ReadReplicaSelectionAsync (0, found.Count, token)).Messages.Single ().Memberships.Single ().UniqueId.Id, Is.EqualTo (7));
				Assert.That (undecided.Count, Is.Zero);
				Assert.That (undecided.UnknownCount, Is.EqualTo (2));
				Assert.That (undecided.CoverageWarning, Is.Not.Null);
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A folder predicate applies before grouping. The displayed placement and all other
		/// confirmed occurrences survive an offline reopen, but an incomplete scope cannot be edited.
		/// </summary>
		[Test]
		public async Task CombinedSearchKeepsOnlyMatchingGmailOccurrences ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listed = new CancellationTokenSource ();
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var book = new AccountBook (directory.FullName);
			var owner = new ReplicaAccount (account, directory.FullName, book, reader);
			var inbox = new Location (Destination.Account, account, "INBOX");
			var all = inbox with { Folder = "Tous" };
			var query = FolderQuery.Parse (string.Empty, MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail, true);
			var tagged = query.WithPlan (MailSearchPlan.ParseGmailReplica ("label:Work", SearchSyntax.Gmail, [])!);

			listener.Start ();
			var peer = ServeAsync (listener, token, yieldAfterAll: listed);
			try {
				using (var client = new ReplicaImapClient ()) {
					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					await owner.KeepAsync (client, token);
					await owner.SynchronizeAsync ("INBOX", token);
					await owner.DiscoverAfterSelectionAsync (token);
					var partial = new ReplicaSearch (owner, [(inbox, "Inbox", tagged), (all, "All Mail", tagged)], true, token);
					var first = (InboxRow) partial.ReadHits (token)[0].Entry;

					Assert.That (partial.Complete, Is.False);
					Assert.That (first.Uid.Id, Is.EqualTo (7));
					Assert.Throws<InvalidOperationException> (() => partial.Resolve ([(inbox, first.Uid, first)], token));
					await owner.SynchronizeAsync ("Tous", token);
				}

				owner = new ReplicaAccount (account, directory.FullName, book, reader);
				var search = new ReplicaSearch (owner, [(inbox, "Inbox", tagged), (all, "All Mail", tagged)], true, token);
				var hits = search.ReadHits (token);
				var update = (InboxRow) hits[0].Entry;
				var parent = (InboxRow) hits[1].Entry;

				Assert.That (search.Complete, Is.True);
				Assert.That (hits.Select (hit => hit.Subject), Is.EqualTo (new[] { "Update", "Parent" }));
				Assert.That (hits[0].Folder, Is.EqualTo (all));
				Assert.That (hits[0].Path, Is.EqualTo ("All Mail"));
				Assert.That (update.Uid.Id, Is.EqualTo (5));
				Assert.That (update.FetchedTypes, Does.Contain ("PDF"));
				Assert.That (search.ReadGmailLabels (hits[0], token), Is.EqualTo (new[] { "Work" }));
				Assert.Throws<MailboxPositionsChangedException> (() => search.Resolve ([(inbox, update.Uid, update)], token));
				var (page, keys) = search.Resolve ([(inbox, parent.Uid, parent), (all, update.Uid, update)], token);

				Assert.That (keys, Is.EqualTo (new[] { update.Key, parent.Key }));
				Assert.That (page.Messages[0].Memberships.Select (m => m.UniqueId.Id), Is.EquivalentTo (new uint[] { 5, 7 }));
				var plan = MailSearchPlan.Parse ("folder:Inbox OR subject:Parent", SearchSyntax.Outlook);
				var filtered = new ReplicaSearch (owner, [
					(inbox, "Inbox", query.WithPlan (plan.ForFolder ("Inbox", "Inbox", "INBOX"))),
					(all, "All Mail", query.WithPlan (plan.ForFolder ("All Mail", "All Mail", "Tous")))
				], true, token);

				var matching = filtered.ReadHits (token)[0];
				var context = filtered.ReadContext ([(inbox, "Inbox"), (all, "All Mail")], [matching], matching, true, token);

				Assert.That (matching.Folder, Is.EqualTo (inbox));
				Assert.Throws<MailboxPositionsChangedException> (() => search.ReadGmailLabels (matching, token));
				Assert.That (context.Cards, Has.Length.EqualTo (2));
				Assert.That (context.Cards[0], Is.SameAs (matching));
				Assert.That (context.Matches.Single (), Is.EqualTo (ConversationRow.Key (matching)));
				Assert.That (filtered.Snapshot.Read (0, 1, token).Messages.Single ().Memberships.Single ().UniqueId.Id, Is.EqualTo (7));
				var allMail = new ReplicaFolderSource (owner, all.Folder, true);
				var inboxFolder = new ReplicaFolderSource (owner, inbox.Folder, true);

				allMail.SetContentPinned (update, true);
				Assert.That (inboxFolder.IsContentPinned ((InboxRow) matching.Entry), Is.True);
				Assert.Throws<InvalidOperationException> (() => inboxFolder.SetContentPinned (update, false));
				Assert.That (allMail.IsContentPinned (update), Is.True);
				inboxFolder.SetContentPinned ((InboxRow) matching.Entry, false);
				Assert.That (allMail.IsContentPinned (update), Is.False);
				Assert.That (search.Store.ReadPendingImapEdits (), Is.Empty);

				var uncertain = query.WithPlan (MailSearchPlan.Parse ("subject:Update OR body:missing", SearchSyntax.Outlook));
				var body = new ReplicaSearch (owner, [(inbox, "Inbox", uncertain), (all, "All Mail", uncertain)], true, token);

				Assert.That (body.ReadHits (token).Single ().Subject, Is.EqualTo ("Update"));
				Assert.That (body.Snapshot.Unconfirmed, Is.EqualTo (1));
				Assert.That (body.Complete, Is.False);
				search.Store.QueueGmailLabelBatch (page, keys, "Review", true, token);
				Assert.That (search.Store.ReadPendingImapEdits ().Select (edit => edit.MembershipKey), Is.EquivalentTo (keys));
				Assert.Throws<MailboxPositionsChangedException> (() => search.Resolve ([(inbox, parent.Uid, parent)], token));
				var changed = new ReplicaSearch (owner, [(inbox, "Inbox", tagged), (all, "All Mail", tagged)], true, token);
				var updated = changed.ReadHits (token);

				Assert.That (updated.Select (hit => changed.ReadGmailLabels (hit, token)), Has.All.EquivalentTo (new[] { "Work", "Review" }));
				var removal = changed.Resolve ([(all, update.Uid, (InboxRow) updated[0].Entry)], token);

				changed.Store.QueueGmailLabel (removal.Page, update.Key, "Work", false);
				var remaining = new ReplicaSearch (owner, [(inbox, "Inbox", tagged), (all, "All Mail", tagged)], true, token);

				Assert.That (remaining.ReadHits (token).Single ().Subject, Is.EqualTo ("Parent"));
				Assert.That (File.Exists (Path.Combine (directory.FullName, "account.db")), Is.False);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A label filter is resolved on the logical Gmail message. It must not duplicate a
		/// journal entry or discard a matching occurrence when the displayed UID differs.
		/// </summary>
		[Test]
		public async Task GroupedLabelSearchPreservesBothOccurrences ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var directory = Directory.CreateTempSubdirectory ();
			var key = Guid.NewGuid ();
			var token = stop.Token;

			try {
				var store = new OfflineMailStore (directory.FullName, Guid.NewGuid ());
				var source = new ReplicaFolderSource (store, key, "INBOX", true);
				var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
				var saved = new SavedSearch ("Review", "label:Review", SearchSyntax.Gmail, default, "test", FolderFilter.All, MailSortField.Index, false);

				await PopulateAsync (store, key, token, repeated: true);
				var all = await source.QueryCachedAsync (query, token);
				var row = (InboxRow) (await all.ReadRangeAsync (0, 1, token))[0];

				await source.QueueGmailLabelAsync (all, [], [row], "Review", true, token);
				Assert.That (store.ReadPendingImapEdits ().Single ().MembershipKey, Is.EqualTo (row.Key));
				var plan = MailSearchPlan.ParseGmailReplica ("query:Review -tag:review", SearchSyntax.Gmail, [saved]);
				var result = await source.QueryCachedAsync (query.WithPlan (plan!), token);
				var page = await result.ReadReplicaSelectionAsync (0, 1, token);

				Assert.That (result.Count, Is.EqualTo (1));
				Assert.That (page.Messages.Single ().Memberships.Select (m => m.UniqueId.Id), Is.EqualTo (new uint[] { 4, 7 }));
				Assert.That (MailSearchPlan.ParseGmailReplica ("label:Review category:updates", SearchSyntax.Gmail, []), Is.Null);
				Assert.That (FolderQuery.Parse ("label:Review", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true).CanSearchCache, Is.False);
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Developer mode is not a cutover: all accounts, or a subset, must be explicitly selected.
		/// </summary>
		[Test]
		public void ReplicaRequiresAnExplicitAccount ()
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "test", "example.test", 993);
			var id = account.Id.ToString ("N");
			var other = account with { Id = Guid.NewGuid () };
			var selected = $"{other.Id}, {id}";

			Assert.That (ReplicaAccount.IsSelected (account, null), Is.False);
			Assert.That (ReplicaAccount.IsSelected (account, "1"), Is.False);
			Assert.That (ReplicaAccount.IsSelected (account, Guid.NewGuid ().ToString ()), Is.False);
			Assert.That (ReplicaAccount.IsSelected (account with { Provider = MailHost.Pop3 }, id), Is.False);
			Assert.That (ReplicaAccount.IsSelected (account, id), Is.True);
			Assert.That (ReplicaAccount.IsSelected (account, selected), Is.True);
			Assert.That (ReplicaAccount.IsSelected (other, selected), Is.True);
			Assert.That (ReplicaAccount.IsSelected (account with { Id = Guid.NewGuid () }, selected), Is.False);
			Assert.That (ReplicaAccount.IsSelected (account, "*"), Is.True);
			Assert.That (ReplicaAccount.IsSelected (account with { Provider = MailHost.Pop3 }, "*"), Is.False);
			Assert.That (ReplicaAccount.IsSelected (other, $"*,{id}"), Is.False);
		}

		/// <summary>
		/// Equal Gmail IDs, labels, UIDs and IMAP mailbox names in different accounts must
		/// produce distinct handles. A pending label removal changes only the first account.
		/// </summary>
		[Test]
		public async Task AgentSearchKeepsReplicaAccountsSeparate ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;

			try {
				using var archive = new LocalStore (directory.FullName);
				var book = new AccountBook (directory.FullName);
				var first = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "first", "example.test", 993);
				var second = first with { Id = Guid.NewGuid (), Login = "second" };
				var owners = new[] { first, second }.ToDictionary (account => account.Id, account =>
					new ReplicaAccount (account, directory.CreateSubdirectory (account.Login).FullName, book, reader));
				var accounts = owners.Values.ToDictionary (owner => owner.Account.Id.ToString ("N"), owner => new AgentAccount (owner.Account));
				var folders = owners.Values.Select (owner => new AgentFolder (new Location (Destination.Account, owner.Account, "INBOX"),
					owner.Account.Login, "Inbox")).ToArray ();
				var session = new AgentSession ();
				var mailbox = new AgentMailbox (session, archive, target => new ReplicaFolderSource (owners[target.Account!.Id], target.Folder, true),
					(target, query) => query.ForAccount (target.Account), (_, _) => Assert.Fail ("Unexpected preview"));
				Func<string, AgentRequest, string?, Dictionary<string, string>, CancellationToken, Task<AgentGrant?>> allow =
					(_, request, _, _, _) => Task.FromResult<AgentGrant?> (new AgentGrant (accounts.Keys.ToHashSet (), request.Required, true));
				var query = AgentTests.Call ("search_messages", new JsonObject { ["query"] = "label:Work subject:Update" });

				archive.Connect ("localhost");
				foreach (var owner in owners.Values)
					await PopulateAsync (owner.Store, owner.Bind ("INBOX").Key, token);

				var found = await session.ExecuteAsync (query, accounts, folders, allow, mailbox.ExecuteAsync, token);
				var messages = found["messages"]!.AsArray ();

				Assert.That (messages.Select (hit => hit!["accountId"]!.GetValue<string> ()), Is.EquivalentTo (accounts.Keys));
				Assert.That (messages.Select (hit => hit!["messageId"]!.GetValue<string> ()).Distinct ().Count (), Is.EqualTo (2));

				var store = owners[first.Id].Store;
				var page = store.CaptureImapResults ([owners[first.Id].Bind ("INBOX").Key], MailSortField.Index, false).Read (1, 1);

				store.QueueGmailLabel (page, page.Messages.Single ().Memberships.Single ().Key, "Work", false);
				var remaining = await session.ExecuteAsync (query, accounts, folders, allow, mailbox.ExecuteAsync, token);

				Assert.That (remaining["messages"]!.AsArray ().Single ()!["accountId"]!.GetValue<string> (), Is.EqualTo (second.Id.ToString ("N")));
				Assert.That (owners[second.Id].Store.ReadPendingImapEdits (), Is.Empty);
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Reopening the account recovers its mailbox key and pending edits. Only a writable
		/// selection may replay, and the second change to the same message must wait for the first.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task OfflineEditsSurviveReopenAndReplayInOrder (bool writable)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var token = stop.Token;
			var directory = Directory.CreateTempSubdirectory ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var commands = new List<string> ();

			try {
				var book = new AccountBook (directory.FullName);
				using var reader = new ReaderConnection ();
				var owner = new ReplicaAccount (account, directory.FullName, book, reader);
				var source = new ReplicaFolderSource (owner, "INBOX", true);
				var (store, key) = owner.Bind ("INBOX");

				Assert.That (owner.Bind ("INBOX").Store, Is.SameAs (store));
				Assert.That (owner.Bind ("INBOX").Key, Is.EqualTo (key));
				Assert.That (owner.Bind ("Work").Key, Is.Not.EqualTo (key));
				await PopulateAsync (store, key, token);
				var result = await source.QueryCachedAsync (query, token);
				var row = (InboxRow) (await result.ReadRangeAsync (1, 1, token))[1];
				var first = await source.QueueFlagsAsync (result, [], [row], MessageFlags.Seen, true, token);

				Assert.ThrowsAsync<InvalidOperationException> (() => source.QueueFlagsAsync (result, [(1, 2)], [], MessageFlags.Flagged, false, token));
				var next = await source.QueryCachedAsync (query, token);
				var second = await source.QueueFlagsAsync (next, [(1, 2)], [], MessageFlags.Flagged, false, token);
				var pending = await owner.ReplayAsync (token);

				Assert.That (pending?.Id, Is.EqualTo (first.Single ()));
				Assert.That (store.ReadPendingImapEdits ().Select (edit => edit.Id), Is.EqualTo (first.Concat (second)));
				Assert.That (store.ReadImapFlagReplayFolders (), Is.EqualTo (new[] { (key, "INBOX") }));

				var reopened = new ReplicaAccount (account, directory.FullName, book, reader);
				var restored = new ReplicaFolderSource (reopened, "INBOX", true);
				var offline = await restored.QueryCachedAsync (query, token);
				var preview = (InboxRow) (await offline.ReadRangeAsync (1, 1, token))[1];

				Assert.That (preview.Key, Is.EqualTo (row.Key));
				Assert.That (preview.Unread, Is.False);
				Assert.That (preview.Flagged, Is.False);
				listener.Start ();
				var peer = ServeAsync (listener, token, commands, writable);
				try {
					using var client = new ReplicaImapClient ();

					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					reader.Keep (account.Id, client);
					var remaining = await reopened.WaitForUpdateAsync ("INBOX", token, token);

					Assert.That (remaining?.Id, Is.EqualTo (writable ? null : first.Single ()));
					Assert.That (reader.For (account.Id), Is.SameAs (client));
				} finally {
					await peer;
				}

				Assert.That (commands.Where (c => c.StartsWith ("UID STORE ")), Is.EqualTo (writable ?
					new[] { "UID STORE 7 +FLAGS.SILENT (\\Seen)", "UID STORE 7 -FLAGS.SILENT (\\Flagged)" } : Array.Empty<string> ()));
				var refreshed = await restored.QueryCachedAsync (query, token);
				var current = (await refreshed.ReadReplicaSelectionAsync (1, 1, token)).Messages.Single ().Memberships.Single ();

				Assert.That (current.HasPendingEdits, Is.EqualTo (!writable));
				Assert.That (current.Flags, Is.EqualTo (MessageFlags.Seen | MessageFlags.Answered));
				Assert.That (File.Exists (Path.Combine (directory.FullName, "account.db")), Is.False);
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// The two scopes edit different policies. An original already includes its files;
		/// inheritance removes an override instead of copying the present account default.
		/// </summary>
		[AvaloniaTest]
		public void OfflineDownloadChoicesKeepInheritanceSeparateFromOnDemand ()
		{
			var account = new ImapDownloadPolicy (ImapDownloadWindow.ThirtyDays, ImapDownloadLevel.TextAndRelated, true);
			var folder = new ImapDownloadPolicy (ImapDownloadWindow.OnDemand);
			var coverage = new ImapBodyCoverage (Guid.NewGuid (), 1, 2, true, 12, 3, 4, 0, 0, 0);
			var dialog = new OfflineDownloadsWindow ("test", "INBOX", account, folder, coverage);

			Assert.That (dialog.Policy, Is.EqualTo (folder));
			Assert.That (dialog.Level.IsEnabled, Is.False);
			dialog.Inherit.IsChecked = true;
			Assert.That (dialog.Policy, Is.Null);
			Assert.That (dialog.Options.IsEnabled, Is.False);
			dialog.Scope.SelectedIndex = 1;
			Assert.That (dialog.AccountDefault, Is.True);
			Assert.That (dialog.Policy, Is.EqualTo (account));
			dialog.Level.SelectedIndex = 2;
			Assert.That (dialog.Policy, Is.EqualTo (account with { Level = ImapDownloadLevel.Original, IncludeAttachments = false }));
			dialog.Scope.SelectedIndex = 0;
			Assert.That (dialog.Policy, Is.EqualTo (folder));
			dialog.Close ();
		}

		/// <summary>
		/// A pin set offline survives reopening and a zero-byte trim. Unpinning releases the
		/// content for a future trim, not for immediate deletion, and never queues server work.
		/// </summary>
		[Test]
		public async Task ReplicaContentPinProtectsTheDisplayedMessageAcrossRestart ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var directory = Directory.CreateTempSubdirectory ();
			var account = Guid.NewGuid ();
			var folder = Guid.NewGuid ();
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook, false);

			try {
				var store = new OfflineMailStore (directory.FullName, account);
				var source = new ReplicaFolderSource (store, folder, "INBOX", true);

				await PopulateAsync (store, folder, stop.Token, gmail: false);
				var result = await source.QueryCachedAsync (query, stop.Token);
				var rows = await result.ReadRangeAsync (0, 2, stop.Token);
				var row = (InboxRow) rows[0];
				var other = (InboxRow) rows[1];

				Assert.That (source.IsContentPinned (row), Is.False);
				source.SetContentPinned (row, true);
				Assert.Throws<InvalidOperationException> (() => source.SetContentPinned (row with { Uid = new UniqueId (18, row.Uid.Id) }, false));
				Assert.Throws<InvalidOperationException> (() => source.SetContentPinned (other with { ReplicaMessageKey = row.ReplicaMessageKey }, false));
				Assert.Throws<InvalidOperationException> (() => source.IsContentPinned (row with { Headers = row.Headers with { AccountId = Guid.NewGuid () } }));

				var reopened = new OfflineMailStore (directory.FullName, account);
				var restored = new ReplicaFolderSource (reopened, folder, "INBOX", true);

				Assert.That (restored.IsContentPinned (row), Is.True);
				Assert.That (reopened.TrimImapContent (0, DateTimeOffset.UtcNow).UnmetBytes, Is.EqualTo (Original.Length));
				restored.SetContentPinned (row, false);
				Assert.That (restored.IsContentPinned (row), Is.False);
				Assert.That (reopened.ReadImapCacheUsage (DateTimeOffset.UtcNow).ReclaimableBytes, Is.EqualTo (Original.Length));
				Assert.That (reopened.TrimImapContent (0, DateTimeOffset.UtcNow).RemovedBytes, Is.EqualTo (Original.Length));
				Assert.That (reopened.ReadPendingImapEdits (), Is.Empty);
			} finally {
				directory.Delete (true);
			}
		}

		static async Task UpdateCacheAsync (ReplicaCacheWindow dialog, Action update, CancellationToken cancellationToken)
		{
			var ready = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			dialog.RefreshButton.PropertyChanged += (_, e) => {
				if (e.Property == Control.IsEnabledProperty && dialog.RefreshButton.IsEnabled)
					ready.TrySetResult ();
			};
			update ();
			await ready.Task.WaitAsync (cancellationToken);
		}

		static Button ConfirmCacheRemoval (ReplicaCacheWindow dialog)
		{
			dialog.TrimButton.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));

			var prompt = dialog.OwnedWindows.Single ();
			var text = prompt.GetLogicalDescendants ().OfType<SelectableTextBlock> ().Single ().Text;
			var buttons = prompt.GetLogicalDescendants ().OfType<Button> ().ToArray ();

			Assert.That (text, Does.Contain (dialog.AccountLabel.Text).And.Contain ("Mail on the server and other accounts are not affected"));
			Assert.That (buttons.Single (button => button.IsDefault).Content, Is.EqualTo (Localization.Common.No));
			return buttons.Single (button => Equals (button.Content, Localization.Common.Yes));
		}

		/// <summary>
		/// A confirmation cannot discard a later queued edit, even when the oldest request
		/// finishes while the modal warning is open. Refreshing permits a new decision.
		/// </summary>
		[AvaloniaTest]
		[SetUICulture ("en")]
		public async Task RecoveryRequiresTheSameReviewedChange ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var directory = Directory.CreateTempSubdirectory ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var key = Guid.NewGuid ();
			var dialog = new ReplicaCacheWindow (account, directory.FullName);

			try {
				var store = new OfflineMailStore (directory.FullName, account.Id);
				var source = new ReplicaFolderSource (store, key, "INBOX", true);
				var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);

				await PopulateAsync (store, key, stop.Token);
				var result = await source.QueryCachedAsync (query, stop.Token);

				await source.QueueFlagsAsync (result, [(1, 2)], [], MessageFlags.Seen, true, stop.Token);
				result = await source.QueryCachedAsync (query, stop.Token);
				await source.QueueGmailLabelAsync (result, [(1, 2)], [], "Review", true, stop.Token);
				var edits = store.ReadPendingImapEdits ();

				Assert.Throws<InvalidOperationException> (() => store.DiscardImapEdit (edits[0] with { RemovalStep = ImapRemovalStep.Expunge }));
				await UpdateCacheAsync (dialog, dialog.Show, stop.Token);
				Assert.That (dialog.PendingChanges.ItemCount, Is.EqualTo (2), dialog.Status.Text);
				Assert.That (dialog.EditDetails.Text, Does.Contain ("INBOX").And.Contain ("UID 7").And.Contain ("\\Seen"));
				dialog.PendingChanges.SelectedIndex = 1;
				Assert.That (dialog.DiscardButton.IsEnabled, Is.False);
				Assert.That (dialog.EditDetails.Text, Does.Contain ("Review"));
				dialog.PendingChanges.SelectedIndex = 0;
				dialog.DiscardButton.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				var prompt = dialog.OwnedWindows.Single ();
				var buttons = prompt.GetLogicalDescendants ().OfType<Button> ().ToArray ();

				Assert.That (buttons.Single (button => button.IsDefault).Content, Is.EqualTo (Localization.Common.No));
				Assert.That (prompt.GetLogicalDescendants ().OfType<SelectableTextBlock> ().Single ().Text,
					Does.Contain (account.Label).And.Contain ("cannot undo"));
				store.DiscardImapEdit (edits[0]);
				await UpdateCacheAsync (dialog, () => buttons.Single (button => Equals (button.Content, Localization.Common.Yes))
					.RaiseEvent (new RoutedEventArgs (Button.ClickEvent)), stop.Token);
				Assert.That (dialog.Status.Text, Does.Contain ("no longer matches"));
				Assert.That (store.ReadPendingImapEdits ().Single ().Id, Is.EqualTo (edits[1].Id));

				await UpdateCacheAsync (dialog, () => dialog.RefreshButton.RaiseEvent (new RoutedEventArgs (Button.ClickEvent)), stop.Token);
				dialog.DiscardButton.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				var yes = dialog.OwnedWindows.Single ().GetLogicalDescendants ().OfType<Button> ().Single (button => Equals (button.Content, Localization.Common.Yes));

				await UpdateCacheAsync (dialog, () => yes.RaiseEvent (new RoutedEventArgs (Button.ClickEvent)), stop.Token);
				Assert.That (dialog.EditsChanged, Is.True, dialog.Status.Text);
				Assert.That (dialog.ReviewPanel.IsVisible, Is.False);
				Assert.That (store.ReadPendingImapEdits (), Is.Empty);
			} finally {
				dialog.Close ();
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Recovery must not send a second COPY after a lost acknowledgement, even when the
		/// user explicitly synchronizes the queue. Keep the unresolved receipt visible.
		/// </summary>
		[AvaloniaTest]
		[SetUICulture ("en")]
		public async Task RecoverySyncOnlyVerifiesAnInterruptedCopy ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var dialog = new ReplicaCacheWindow (account, directory.FullName) {
				SyncChangesAsync = (store, token) => owner.ReplayCombinedAsync (token, store)
			};
			var commands = new List<string> ();
			var token = stop.Token;

			listener.Start ();
			try {
				var port = ((IPEndPoint) listener.LocalEndpoint).Port;
				var peer = ServeAsync (listener, token, commands, gmail: false, uidPlus: true, interruptCopy: true);

				try {
					using var client = new ReplicaImapClient ();

					await client.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.None, token);
					reader.Keep (account.Id, client);
					await owner.SynchronizeAsync ("INBOX", token);
					await owner.SynchronizeAsync ("Projects", token);
					var page = owner.Store.CaptureImapResults ([owner.Bind ("INBOX").Key], MailSortField.Index, false).Read (1, 1);

					owner.Store.QueueImapFiling (page, [page.Messages.Single ().Memberships.Single ().Key], owner.Bind ("Projects").Key, false, token);
					await Assert.ThatAsync (() => owner.ReplayAsync (token), Throws.TypeOf<ImapProtocolException> ());
				} finally {
					await peer;
				}

				await UpdateCacheAsync (dialog, dialog.Show, token);
				Assert.That (dialog.EditDetails.Text, Does.Contain ("Uncertain").And.Contain ("Projects").And.Contain ("UID 7"));
				Assert.That (dialog.SyncButton.IsVisible, Is.True);
				peer = ServeAsync (listener, token, commands, gmail: false, uidPlus: true);

				try {
					using var client = new ReplicaImapClient ();

					await client.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.None, token);
					reader.Keep (account.Id, client);
					dialog.SyncButton.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
					var yes = dialog.OwnedWindows.Single ().GetLogicalDescendants ().OfType<Button> ().Single (button => Equals (button.Content, Localization.Common.Yes));

					await UpdateCacheAsync (dialog, () => yes.RaiseEvent (new RoutedEventArgs (Button.ClickEvent)), token);
					Assert.That (dialog.Status.Text, Is.Empty);
					Assert.That (dialog.EditDetails.Text, Does.Contain ("Uncertain"));
					Assert.That (dialog.EditsChanged, Is.True);
					Assert.That (commands.Count (command => command.StartsWith ("UID COPY ")), Is.EqualTo (1));
					Assert.That (commands, Does.Contain ("UID SEARCH UID 7"));
				} finally {
					await peer;
				}
			} finally {
				dialog.Close ();
				directory.Delete (true);
			}
		}

		/// <summary>
		/// The scope command reports the selected inventory even after a query with no hits.
		/// Only a payload change or a change to the selected mailboxes changes the report.
		/// </summary>
		[AvaloniaTest]
		[SetUICulture ("en")]
		public async Task OfflineCoverageIgnoresSearchMatchesAndSyntax ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var inbox = new Location (Destination.Account, account, "INBOX");
			var token = stop.Token;

			try {
				var (store, key) = owner.Bind (inbox.Folder);
				var source = new ReplicaFolderSource (owner, inbox.Folder, true);
				var first = FolderQuery.Parse ("body:Offline", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail, true);
				var second = FolderQuery.Parse ("body:absent", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Outlook, true);

				await PopulateAsync (store, key, token);
				Assert.That ((await source.QueryCachedAsync (first, token)).Count, Is.EqualTo (1));
				var before = OfflineCoverageWindow.ReadCoverage (owner, ["INBOX"], false, token);

				Assert.That (before, Does.Contain ("1 complete, 0 partial, 2 missing"));
				Assert.That ((await source.QueryCachedAsync (second, token)).Count, Is.Zero);
				var dialog = new OfflineCoverageWindow ("Inbox", default, [inbox], [owner]);
				var ready = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

				dialog.Report.PropertyChanged += (_, e) => {
					if (e.Property == TextBlock.TextProperty)
						ready.TrySetResult ();
				};
				dialog.Show ();
				try {
					await ready.Task.WaitAsync (token);
					Assert.That (dialog.Report.Text, Is.EqualTo (before));
				} finally {
					dialog.Close ();
				}

				Assert.That (OfflineCoverageWindow.ReadCoverage (owner, ["INBOX", "Other"], false, token),
					Does.Contain (Localization.Folders.DownloadPartialInventory));
				store.TrimImapContent (0, DateTimeOffset.UtcNow, token);
				Assert.That (OfflineCoverageWindow.ReadCoverage (owner, ["INBOX"], false, token), Does.Contain ("0 complete, 0 partial, 3 missing"));
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Account identity, not the login or folder key, scopes a confirmed trim. Only replica
		/// files count toward disk usage, including the sidecars while another reader is open.
		/// </summary>
		[AvaloniaTest]
		[SetUICulture ("en")]
		public async Task ReplicaCacheTrimsOnlyTheConfirmedAccount ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var directory = Directory.CreateTempSubdirectory ();
			var other = directory.CreateSubdirectory ("other");
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var folder = Guid.NewGuid ();
			var dialog = new ReplicaCacheWindow (account, directory.FullName);

			try {
				var store = new OfflineMailStore (directory.FullName, account.Id);
				var second = new OfflineMailStore (other.FullName, Guid.NewGuid ());
				var path = Path.Combine (directory.FullName, "replica.db");
				var legacy = Path.Combine (directory.FullName, "account.db");
				using var reader = new SqliteConnection ($"Data Source={path};Pooling=False");
				using var command = reader.CreateCommand ();

				File.WriteAllBytes (legacy, new byte[8192]);
				reader.Open ();
				command.CommandText = "SELECT count(*) FROM sqlite_schema";
				command.ExecuteScalar ();

				await PopulateAsync (store, folder, stop.Token);
				await PopulateAsync (second, folder, stop.Token);
				var before = second.ReadImapCacheUsage (DateTimeOffset.UtcNow);

				await UpdateCacheAsync (dialog, dialog.Show, stop.Token);
				var disk = new FileInfo (path).Length + new FileInfo (path + "-wal").Length + new FileInfo (path + "-shm").Length;

				Assert.That (dialog.DiskUsage.Text, Does.Contain ($"{disk / 1024d:N1} KiB"));
				Assert.That (dialog.ContentUsage.Text, Does.Contain ($"Available to remove: {Original.Length} B"));
				Assert.That (dialog.TrimButton.IsEnabled, Is.True);
				dialog.TargetSize.Value = 1;
				Assert.That (dialog.TrimButton.IsEnabled, Is.False);
				dialog.TargetSize.Value = null;
				Assert.That (dialog.TrimButton.IsEnabled, Is.False);
				dialog.TargetSize.Value = 0;
				ConfirmCacheRemoval (dialog);
				dialog.OwnedWindows.Single ().Close ();
				Assert.That (store.ReadImapCacheUsage (DateTimeOffset.UtcNow), Is.EqualTo (before));

				var yes = ConfirmCacheRemoval (dialog);

				await UpdateCacheAsync (dialog, () => yes.RaiseEvent (new RoutedEventArgs (Button.ClickEvent)), stop.Token);
				Assert.That (dialog.ContentRemoved, Is.True, dialog.Status.Text);
				Assert.That (dialog.Status.Text, Does.Contain ($"Removed {Original.Length} B"));
				Assert.That (dialog.TrimButton.IsEnabled, Is.False);
				Assert.That (store.ReadImapCacheUsage (DateTimeOffset.UtcNow).StoredBytes, Is.Zero);
				Assert.That (store.ReadImapBodyCoverage ([folder]).Complete, Is.Zero);
				Assert.That (store.ReadImapPage ([folder], 0, 1).Messages, Has.Count.EqualTo (1));
				Assert.That (second.ReadImapCacheUsage (DateTimeOffset.UtcNow), Is.EqualTo (before));
				Assert.That (second.ReadImapBodyCoverage ([folder]).Complete, Is.EqualTo (1));
				Assert.That (File.ReadAllBytes (legacy), Is.EqualTo (new byte[8192]));
			} finally {
				dialog.Close ();
				directory.Delete (true);
			}
		}

		/// <summary>
		/// The presence of a database file is not proof that it belongs to the selected profile.
		/// A failed identity check must not expose a trim action for another account.
		/// </summary>
		[AvaloniaTest]
		public async Task ReplicaCacheRejectsAnotherAccountsDatabase ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var directory = Directory.CreateTempSubdirectory ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var dialog = new ReplicaCacheWindow (account, directory.FullName);

			try {
				var store = new OfflineMailStore (directory.FullName, Guid.NewGuid ());

				await PopulateAsync (store, Guid.NewGuid (), stop.Token);
				await UpdateCacheAsync (dialog, dialog.Show, stop.Token);
				Assert.That (dialog.Status.Text, Is.Not.Empty);
				Assert.That (dialog.ContentUsage.Text, Is.Empty);
				Assert.That (dialog.TrimButton.IsEnabled, Is.False);
				Assert.That (store.ReadImapCacheUsage (DateTimeOffset.UtcNow).ReclaimableBytes, Is.EqualTo (Original.Length));
			} finally {
				dialog.Close ();
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A policy applied while confirmation is open protects the original. The dialog must
		/// show why the target was missed instead of claiming the original was removed.
		/// </summary>
		[AvaloniaTest]
		[SetUICulture ("en")]
		public async Task ReplicaCacheRechecksRetentionBeforeRemoval ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var directory = Directory.CreateTempSubdirectory ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var dialog = new ReplicaCacheWindow (account, directory.FullName);
			var policy = new ImapDownloadPolicy (ImapDownloadWindow.All, ImapDownloadLevel.Original);

			try {
				Assert.That (ReplicaCacheWindow.IsAvailable (account, directory.FullName), Is.False);
				Assert.That (directory.GetFiles (), Is.Empty);

				var store = new OfflineMailStore (directory.FullName, account.Id);

				Assert.That (ReplicaCacheWindow.IsAvailable (account with { Provider = MailHost.Pop3 }, directory.FullName), Is.False);
				await PopulateAsync (store, Guid.NewGuid (), stop.Token);
				await UpdateCacheAsync (dialog, dialog.Show, stop.Token);
				var yes = ConfirmCacheRemoval (dialog);

				store.SetImapDownloadPolicy (policy);
				await UpdateCacheAsync (dialog, () => yes.RaiseEvent (new RoutedEventArgs (Button.ClickEvent)), stop.Token);
				Assert.That (dialog.ContentRemoved, Is.False);
				Assert.That (dialog.Status.Text, Does.Contain ($"{Original.Length} B over the target"));
				Assert.That (dialog.ContentUsage.Text, Does.Contain ($"Kept by download settings: {Original.Length} B"));
				Assert.That (dialog.TrimButton.IsEnabled, Is.False);
				Assert.That (store.ReadImapDownloadPolicy (), Is.EqualTo (policy));
				Assert.That (store.ReadImapCacheUsage (DateTimeOffset.UtcNow).StoredBytes, Is.EqualTo (Original.Length));
			} finally {
				dialog.Close ();
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A saved policy can select a previously unopened folder. Download only through
		/// that mailbox, then reuse its Gmail text from the on-demand Inbox.
		/// </summary>
		[Test]
		public async Task DiscoveredDownloadsRespectFolderOverridesAfterRestart ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var signal = new CancellationTokenSource ();
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var book = new AccountBook (directory.FullName);
			var store = new OfflineMailStore (directory.FullName, account.Id);
			var inbox = Guid.NewGuid ();
			var all = Guid.NewGuid ();

			store.SaveImapHierarchy ([(inbox, "INBOX", '/', FolderAttributes.Inbox, null), (all, "Tous", '/', FolderAttributes.All, null)], token);
			store.SetImapDownloadPolicy (new ImapDownloadPolicy (ImapDownloadWindow.All));
			store.SetImapDownloadPolicy (new ImapDownloadPolicy (ImapDownloadWindow.OnDemand), inbox);

			listener.Start ();
			var peer = ServeAsync (listener, token, commands, yieldAfterAll: signal, content: new DownloadPeer (signal));
			try {
				using var client = new ReplicaImapClient ();
				var owner = new ReplicaAccount (account, directory.FullName, book, reader);

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await owner.KeepAsync (client, token);
				await owner.SynchronizeAsync ("INBOX", token);
				var folders = await owner.DiscoverAfterSelectionAsync (token);

				Assert.That (folders.Single (f => f.Key == all).HasInventory, Is.False);
				Assert.That (folders.Single (f => f.Key == inbox).DownloadsEnabled, Is.False);
				await owner.WaitForUpdateAsync ("INBOX", token, token);
				await owner.WaitForUpdateAsync ("INBOX", token, token);

				Assert.That (client.Inbox.IsOpen, Is.True);
				Assert.That (commands.Where (c => c.Contains ("(BODY.PEEK[")), Is.Not.Empty.And.All.StartsWith ("UID FETCH 5 "));
				Assert.That (store.ReadImapBodyCoverage ([inbox], token).Complete, Is.EqualTo (1));
				Assert.That (store.ReadImapBodyCoverage ([all], token).Complete, Is.EqualTo (1));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A handoff preserves the committed prefix, not a displayable body. After resuming,
		/// the reader needs neither a connection grant nor a reconstructed original.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public async Task BackgroundSectionsResumeAndRenderOffline (bool includeFiles)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var handoff = CancellationTokenSource.CreateLinkedTokenSource (stop.Token);
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			using var timing = ActionTiming.Start ("test.replica.sections");
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var commands = new List<string> ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var policy = new ImapDownloadPolicy (ImapDownloadWindow.All,
				includeFiles ? ImapDownloadLevel.TextAndRelated : ImapDownloadLevel.Text, includeFiles);
			var blocked = new TaskCompletionSource ().Task;
			var path = Path.Combine (directory.FullName, "file.bin");

			listener.Start ();
			var peer = ServeAsync (listener, token, commands, content: new DownloadPeer (handoff));
			try {
				using var client = new ReplicaImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await owner.KeepAsync (client, token);
				await owner.SynchronizeAsync ("INBOX", token);
				var (store, key) = owner.Bind ("INBOX");
				var offline = new ReplicaFolderSource (store, key, "INBOX", true);
				var result = await offline.QueryCachedAsync (query, token);
				var row = (InboxRow) (await result.ReadRangeAsync (1, 1, token))[1];

				owner.SetDownloadPolicy (key, policy);
				Assert.CatchAsync<OperationCanceledException> (() => owner.WaitForUpdateAsync ("INBOX", handoff.Token, token));
				Assert.That (store.ReadImapBodyCoverage ([key], token).Partial, Is.EqualTo (1));
				Assert.ThrowsAsync<FileNotFoundException> (() => offline.ReadAsync (row, token, timing, new MessageReadProgress (), blocked));
				Assert.That (client.Inbox.IsOpen, Is.True);
				await owner.WaitForUpdateAsync ("INBOX", token, token);
				Assert.That (owner.BackgroundProblem, Is.Null);
				Assert.That (commands.Count (c => c.Contains ("BODY.PEEK[1.1]<0.")), Is.EqualTo (1));
				Assert.That (commands.Any (c => c.Contains ("BODY.PEEK[1.1]<262144.")), Is.True);
				Assert.That (commands.Any (c => c.Contains ("BODY.PEEK[2]")), Is.EqualTo (includeFiles));
				Assert.That (store.ReadImapBodyCoverage ([key], token).Complete, Is.EqualTo (3));

				owner.SetDownloadPolicy (key, null);
				var reopened = new OfflineMailStore (directory.FullName, account.Id);
				var source = new ReplicaFolderSource (reopened, key, "INBOX", true);
				var content = await source.ReadAsync (row, token, timing, new MessageReadProgress (), blocked);

				Assert.That (reopened.ReadImapDownloadPolicy (key), Is.Null);
				Assert.That (content.Headers.IsBodyOnly, Is.True);
				Assert.That (content.Headers.Subject, Is.EqualTo ("Update"));
				Assert.That (content.BodyMarkup.ToString (), Does.Contain ("Cached \u00e9").And.Not.Contain ("unsafe").And.Not.Contain ("Plain alternative"));
				Assert.That (content.RemoteImages.Values.Single ().AbsoluteUri, Is.EqualTo ("https://example.test/remote.gif"));
				Assert.That (content.Images.Count, Is.EqualTo (includeFiles ? 1 : 0));
				if (includeFiles)
					Assert.That (content.Images.Values.Single ().Bytes, Is.EqualTo (Encoding.ASCII.GetBytes ("GIF89a")));
				Assert.Throws<FileNotFoundException> (() => source.OpenContent (row));
				Assert.ThrowsAsync<FileNotFoundException> (() => source.ReadAsync (row with { Uid = new UniqueId (18, 7) },
					token, timing, new MessageReadProgress (), blocked));
				Assert.That (content.Attachments.Select (file => file.Name), Is.EqualTo (new[] { "same.bin", "same.bin" }));

				var second = content.Attachments[1];

				if (!includeFiles) {
					Assert.ThrowsAsync<FileNotFoundException> (() => second.SaveAsync (section => source.OpenSectionAsync (row, section, token), path));
					Assert.That (File.Exists (path), Is.False);
					var attached = new ReplicaFolderSource (owner, "INBOX", true);

					await second.SaveAsync (section => attached.OpenSectionAsync (row, section, token), path);
				}

				await second.SaveAsync (section => source.OpenSectionAsync (row, section, token), path);
				Assert.That (File.ReadAllText (path), Is.EqualTo ("two"));
				Assert.That (commands.Count (c => c.Contains ("BODY.PEEK[3]")), Is.EqualTo (1));
				Assert.That (commands.Any (c => c.Contains ("BODY.PEEK[]")), Is.False);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		static string NormalizedBody (MessageContent content)
		{
			return content.BodyMarkup.ToString ().Replace (content.Images.Keys.Single (), "embedded")
				.Replace (content.RemoteImages.Keys.Single (), "blocked");
		}

		static async Task WithReaderAsync (DownloadPeer data, Func<ReplicaFolderSource, InboxRow, DirectoryInfo, CancellationToken, Task> read,
			bool includeAllMail = false)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (30));
			using var listed = includeAllMail ? new CancellationTokenSource () : null;
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			var token = stop.Token;
			var directory = Directory.CreateTempSubdirectory ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var source = new ReplicaFolderSource (owner, "INBOX", true);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);

			listener.Start ();
			var peer = ServeAsync (listener, token, content: data, yieldAfterAll: listed);
			try {
				using var client = new ReplicaImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await owner.KeepAsync (client, token);
				await owner.SynchronizeAsync (source.Name, token);
				if (includeAllMail) {
					await owner.DiscoverAfterSelectionAsync (token);
					await owner.SynchronizeAsync ("Tous", token);
				}

				var result = await source.QueryCachedAsync (query, token);
				var row = (InboxRow) (await result.ReadRangeAsync (1, 1, token))[1];

				using (var warmup = new MemoryStream (Encoding.ASCII.GetBytes (data.Message!)))
					MessageContent.Read (warmup, token);

				await read (source, row, directory, token);
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Reader sections can supply a selected conversation but only a visible original
		/// can become evidence. Recheck filters and the exact cited Gmail placement.
		/// </summary>
		[Test]
		public Task ScoutVerifiesReplicaSectionsAndRechecksTheCitedOccurrence ()
		{
			var data = new DownloadPeer (64, false);

			return WithReaderAsync (data, async (source, row, directory, token) => {
				using var archive = new LocalStore (directory.FullName);
				using var encoder = new ReplicaEncoder ();
				var owner = source.Account!;
				var inbox = new Location (Destination.Account, owner.Account, source.Name);
				var all = inbox with { Folder = "Tous" };
				(Location Target, string Path)[] folders = [(inbox, "Inbox"), (all, "All Mail")];
				var search = new ScoutSearch (archive, target => new ReplicaFolderSource (owner, target.Folder, false)) {
					IndexFor = (account, profile) => new SemanticIndex (directory.FullName, account, profile: profile)
				};

				archive.Connect ("localhost");
				Assert.That (await search.FindAsync ("Preview", folders, null, ScoutSearchMode.Exact, token), Is.Empty);
				Assert.That (data.Transfer.Rounds, Is.Zero);

				using var plain = await source.OpenSectionAsync (row, "1.1", token);

				Assert.That (await search.FindAsync ("Plain alternative", folders, null, ScoutSearchMode.Exact, token), Is.Empty);
				using var html = await source.OpenSectionAsync (row, "1.2.2", token);
				var conversation = ScoutMail.FromCachedConversation ([row], member => ScoutMail.ReadCached (source, member, token), token);

				Assert.That (conversation!.Messages.Single (), Is.EqualTo ("Cached \u00e9"));
				Assert.That (await search.FindAsync ("Cached", folders, null, ScoutSearchMode.Exact, token), Is.Empty);
				Assert.That (data.Transfer.Rounds, Is.EqualTo (2));
				Assert.That (await source.DownloadOriginalAsync (row, token), Is.True);
				var citation = (await search.FindAsync ("unread mail about Cached", folders, null, token)).Single ();
				var literal = (await search.FindAsync ("Cached", folders, null, ScoutSearchMode.Exact, token)).Single ();

				Assert.That (citation.Hit.Folder, Is.EqualTo (all));
				Assert.That (citation.Passage, Is.EqualTo ("Cached \u00e9"));
				Assert.That (await search.FindAsync ("Plain alternative", folders, null, ScoutSearchMode.Exact, token), Is.Empty);
				Assert.That (await search.ReadAsync (citation, token), Is.EqualTo (citation.Passage));
				var semantic = await search.FindAsync ("Cached", folders, encoder, ScoutSearchMode.Semantic, token);
				int splits = encoder.PartsSplit;
				var scoped = await search.FindAsync ("Cached", [(inbox, "Inbox")], encoder, ScoutSearchMode.Semantic, token);

				Assert.That (semantic.Single ().Hit.Folder, Is.EqualTo (all));
				Assert.That (scoped.Single ().Hit.Folder, Is.EqualTo (inbox));
				Assert.That (splits, Is.Positive);
				Assert.That (encoder.PartsSplit, Is.EqualTo (splits));

				var query = FolderQuery.Parse (string.Empty, MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail, false);
				var result = await source.QueryCachedAsync (query, token);
				var current = (InboxRow) (await result.ReadRangeAsync (0, 1, token))[0];

				await source.QueueFlagsAsync (result, [], [current], MessageFlags.Seen, true, token);
				Assert.That (await search.ReadAsync (citation, token), Is.Null);
				Assert.That (await search.ReadAsync (literal, token), Is.EqualTo (literal.Passage));
				owner.RenameFolder (all.Folder, "Renamed", '/');
				Assert.That (await search.ReadAsync (literal, token), Is.Null);
				Assert.That (await search.FindAsync ("Cached", [(inbox, "Inbox")], null, ScoutSearchMode.Exact, token), Has.Length.EqualTo (1));
				Assert.That (data.Transfer.Rounds, Is.EqualTo (3));
			}, includeAllMail: true);
		}

		/// <summary>
		/// Agent searches group matching Gmail occurrences within the grant. Only an approved
		/// single read fetches content, and the resulting handle cannot follow a different label.
		/// </summary>
		[Test]
		public Task AgentReadsReplicaMailOnlyWithinTheApprovedScope ()
		{
			var data = new DownloadPeer (64, false);

			return WithReaderAsync (data, async (source, row, directory, token) => {
				using var archive = new LocalStore (directory.FullName);
				var owner = source.Account!;
				var inbox = new Location (Destination.Account, owner.Account, source.Name);
				var all = inbox with { Folder = "Tous" };
				AgentFolder[] folders = [new AgentFolder (inbox, "inbox", "Inbox"), new AgentFolder (all, "all", "All Mail")];
				var accounts = new Dictionary<string, AgentAccount> { [folders[0].AccountId] = new AgentAccount (owner.Account) };
				var session = new AgentSession ();
				string? opened = null;
				var mailbox = new AgentMailbox (session, archive, target => new ReplicaFolderSource (owner, target.Folder, true),
					(target, query) => query.ForAccount (target.Account), (_, text) => opened = text) {
					DownloadMessageAsync = (hit, stop) => {
						Assert.That (hit.Folder, Is.EqualTo (all));
						var folder = new ReplicaFolderSource (owner, hit.Folder.Folder, true);

						return folder.DownloadOriginalAsync ((InboxRow) hit.Entry, stop);
					}
				};
				Func<string, AgentRequest, string?, Dictionary<string, string>, CancellationToken, Task<AgentGrant?>> allow =
					(_, request, _, _, _) => Task.FromResult<AgentGrant?> (new AgentGrant ([folders[0].AccountId], request.Required, true));
				var query = AgentTests.Call ("search_messages", new JsonObject { ["query"] = "label:Work subject:Update" });

				archive.Connect ("localhost");
				var results = await session.ExecuteAsync (query, accounts, folders, allow, mailbox.ExecuteAsync, token);
				var match = results["messages"]!.AsArray ().Single ()!;
				var id = match["messageId"]!.GetValue<string> ();
				var read = AgentTests.Call ("get_message", new JsonObject { ["messageId"] = id });
				var open = AgentTests.Call ("open_message", new JsonObject { ["messageId"] = id });
				var conversation = AgentTests.Call ("get_conversation", new JsonObject { ["messageId"] = id });
				var exact = AgentTests.Call ("search_messages", new JsonObject { ["query"] = "Cached", ["mode"] = "exact" });

				Assert.That (match["folder"]!.GetValue<string> (), Is.EqualTo ("All Mail"));
				var empty = AgentTests.Call ("search_messages", new JsonObject { ["query"] = "subject:missing" });

				Assert.That ((await session.ExecuteAsync (empty, accounts, folders, allow, mailbox.ExecuteAsync, token))["messages"]!.AsArray (), Is.Empty);
				Assert.That ((await session.ExecuteAsync (exact, accounts, folders, allow, mailbox.ExecuteAsync, token))["messages"]!.AsArray (), Is.Empty);
				Assert.That ((await session.ExecuteAsync (open, accounts, folders, allow, mailbox.ExecuteAsync, token))["error"], Is.Not.Null);
				var thread = await session.ExecuteAsync (conversation, accounts, folders, allow, mailbox.ExecuteAsync, token);

				Assert.That (thread["messages"]!.AsArray (), Has.Count.EqualTo (2));
				Assert.That (thread["messages"]![0]!["text"], Is.Null);
				var denied = await session.ExecuteAsync (read, accounts, folders, (_, _, _, _, _) => Task.FromResult<AgentGrant?> (null),
					mailbox.ExecuteAsync, token);

				Assert.That (denied["error"], Is.Not.Null);
				Assert.That (data.Transfer.Rounds, Is.Zero);
				var first = await session.ExecuteAsync (read, accounts, folders, allow, mailbox.ExecuteAsync, token);
				var cached = await session.ExecuteAsync (read, accounts, folders, allow, mailbox.ExecuteAsync, token);

				Assert.That (first["cachedOnly"]!.GetValue<bool> (), Is.False);
				Assert.That (cached["cachedOnly"]!.GetValue<bool> (), Is.True);
				Assert.That (cached["messages"]![0]!["text"]!.GetValue<string> (), Does.Contain ("Cached \u00e9").And.Not.Contain ("same.bin"));
				Assert.That (cached["messages"]![0]!["unread"]!.GetValue<bool> (), Is.True);
				await session.ExecuteAsync (open, accounts, folders, allow, mailbox.ExecuteAsync, token);
				Assert.That (opened, Does.Contain ("Cached \u00e9"));

				exact["arguments"]!["folderId"] = "inbox";
				exact["arguments"]!["includeExcerpts"] = true;
				var scoped = await session.ExecuteAsync (exact, accounts, folders, allow, mailbox.ExecuteAsync, token);
				var only = scoped["messages"]!.AsArray ().Single ()!;

				Assert.That (only["folder"]!.GetValue<string> (), Is.EqualTo ("Inbox"));
				Assert.That (only["excerpt"]!.GetValue<string> (), Is.EqualTo ("Cached \u00e9"));
				conversation["arguments"]!["messageId"] = only["messageId"]!.GetValue<string> ();
				thread = await session.ExecuteAsync (conversation, accounts, folders, allow, mailbox.ExecuteAsync, token);
				Assert.That (thread["messages"]!.AsArray (), Has.Count.EqualTo (2));
				Assert.That (thread["messages"]![0]!["folder"]!.GetValue<string> (), Is.EqualTo ("Inbox"));
				Assert.That (thread["messages"]![0]!["text"]!.GetValue<string> (), Does.Contain ("Cached \u00e9"));

				owner.RenameFolder (all.Folder, "Renamed", '/');
				Assert.That ((await session.ExecuteAsync (read, accounts, folders, allow, mailbox.ExecuteAsync, token))["error"], Is.Not.Null);
				Assert.That (source.ReadCachedBody (row, token).MissingImapText, Is.False);
				Assert.That (data.Transfer.Rounds, Is.EqualTo (1));
				Assert.That (File.Exists (Path.Combine (directory.FullName, "account.db")), Is.False);
			}, includeAllMail: true);
		}

		/// <summary>
		/// Indexes only the selected replica, picking up later text without fetching the
		/// other alternative or using an older snapshot to act on a newly ranked message.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public Task SemanticSearchUsesOnlyCommittedReplicaText (bool persistBodies)
		{
			var data = new DownloadPeer (64, false);

			return WithReaderAsync (data, async (source, row, directory, token) => {
				using var encoder = new ReplicaEncoder ();
				var owner = source.Account!;
				var account = owner.Account;
				var inbox = new Location (Destination.Account, account, source.Name);
				var query = FolderQuery.ByMeaning ("Cached", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook);
				var index = new SemanticIndex (directory.FullName, account.Id, profile: encoder.Profile) {
					Storage = persistBodies ? SemanticStorage.Passages : SemanticStorage.Summaries
				};
				var progress = new List<int> ();
				var worker = new SemanticIndexer (index, encoder.Encode, encoder.Passages, progress.Add);
				var prompt = new SemanticPrompt ("Cached", encoder, token);
				var ranking = new SemanticSearch ();
				var before = new ReplicaSearch (owner, [(inbox, "Inbox", query)], true, token);

				encoder.Encoded.Clear ();
				await worker.UpdateReplicaAsync (owner.Store, token);
				await worker.UpdateReplicaAsync (owner.Store, token);
				Assert.That (progress, Is.EqualTo (new[] { 3 }));
				Assert.That (encoder.Encoded, Does.Contain ("Update\nPreview 7"));
				Assert.That (source.ReadCachedBody (row, token).MissingImapText, Is.True);
				Assert.That (data.Transfer.Rounds, Is.Zero);

				using var html = await source.OpenSectionAsync (row, "1.2.2", token);

				Assert.That (before.Snapshot.Read (0, 1, token).IsCurrent, Is.False);
				Assert.ThrowsAsync<MailboxPositionsChangedException> (() => before.RankAsync (ranking, prompt, encoder, new Progress<int> (), token, index, null));
				Assert.Throws<InvalidOperationException> (() => source.ReadCachedBody (row with { Uid = new UniqueId (18, row.Uid.Id) }, token));
				Assert.Throws<InvalidOperationException> (() => source.ReadCachedBody (row with { ReplicaMessageKey = Guid.NewGuid () }, token));

				var partial = source.ReadCachedBody (row, token);

				Assert.That (partial.MissingImapText, Is.True);
				Assert.That (partial.Parts.Single ().Text.Trim (), Is.EqualTo ("Cached \u00e9"));
				encoder.Encoded.Clear ();
				await worker.UpdateReplicaAsync (owner.Store, token);
				Assert.That (progress.Count, Is.EqualTo (persistBodies ? 2 : 1));
				Assert.That (encoder.Encoded.Count, Is.EqualTo (persistBodies ? 1 : 0));

				var current = new ReplicaSearch (owner, [(inbox, "Inbox", query)], true, token);
				var (matches, scored) = await current.RankAsync (new SemanticSearch (), prompt, encoder, new Progress<int> (), token, index, null);
				var hit = (SearchHit) matches[0].Row;

				Assert.That (scored, Is.EqualTo (2));
				Assert.That (matches[0].Excerpt, Is.EqualTo ("Cached \u00e9"));
				Assert.That (hit.Replica?.Search, Is.SameAs (current));
				Assert.That (((InboxRow) hit.Entry).Key, Is.EqualTo (row.Key));
				Assert.That (encoder.Encoded, Is.EqualTo (new[] { "Cached \u00e9" }));
				Assert.That (data.Transfer.Rounds, Is.EqualTo (1));
				Assert.That (File.Exists (Path.Combine (directory.FullName, "account.db")), Is.False);

				using var original = await source.OpenSectionAsync (row, string.Empty, token);
				var full = source.ReadCachedBody (row, token);

				Assert.That (full.MissingImapText, Is.False);
				Assert.That (full.Parts.Select (part => part.Text.Trim ()), Is.EquivalentTo (new[] { "Plain alternative", "Cached \u00e9" }));
				Assert.Throws<MailboxPositionsChangedException> (() => current.Resolve ([(inbox, row.Uid, (InboxRow) hit.Entry)], token));
			});
		}

		/// <summary>
		/// Ranks one Gmail message once across folders and excludes an example even when
		/// the combined result displays its other occurrence. No model or live client is needed.
		/// </summary>
		[Test]
		public async Task ReplicaMeaningSearchKeepsGmailBindingsAndExcludesTheLogicalExample ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listed = new CancellationTokenSource ();
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			using var encoder = new ReplicaEncoder ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var inbox = new Location (Destination.Account, account, "INBOX");
			var all = inbox with { Folder = "Tous" };
			var query = FolderQuery.Parse ("semantic:Update", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail, true);
			var ranking = new SemanticSearch ();
			var progress = new Progress<int> ();

			listener.Start ();
			var peer = ServeAsync (listener, token, yieldAfterAll: listed);
			try {
				using (var client = new ReplicaImapClient ()) {
					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					await owner.KeepAsync (client, token);
					await owner.SynchronizeAsync ("INBOX", token);
					await owner.DiscoverAfterSelectionAsync (token);
					await owner.SynchronizeAsync ("Tous", token);
				}

				var source = new ReplicaFolderSource (owner, inbox.Folder, true);
				var filtered = await source.QueryCachedAsync (query with { Filter = FolderFilter.Flagged }, token);
				var row = (InboxRow) (await filtered.ReadRangeAsync (0, 1, token))[0];
				var example = new MainWindow.SimilarMessage (row, account, source);
				var combined = new ReplicaSearch (owner, [(inbox, "Inbox", query), (all, "All Mail", query)], true, token);
				var prompt = new SemanticPrompt (query.Natural!.Topic, encoder, token);
				var (matches, scored) = await combined.RankAsync (ranking, prompt, encoder, progress, token, null, null);
				var hit = (SearchHit) matches[0].Row;
				var representative = (InboxRow) hit.Entry;

				Assert.That (filtered.Count, Is.EqualTo (1));
				Assert.That (scored, Is.EqualTo (2));
				Assert.That (hit.Subject, Is.EqualTo ("Update"));
				Assert.That (hit.Folder, Is.EqualTo (all));
				Assert.That (representative.Key, Is.Not.EqualTo (row.Key));
				Assert.That (combined.Resolve ([(all, representative.Uid, representative)], token).Keys.Single (), Is.EqualTo (representative.Key));

				var byExample = ranking.ForMessage (row, source.ReadCachedBody (row, token), encoder, token);
				var others = await combined.RankAsync (ranking, byExample, encoder, progress, token, null, example.IsSource);

				Assert.That (others.Scored, Is.EqualTo (1));
				Assert.That (others.Matches.Single ().Row.Subject, Is.EqualTo ("Parent"));
			} finally {
				await peer;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Measures cold document preparation, then counts all post-display traffic separately.
		/// A signed message needs a full original, an unsigned one only a header probe.
		/// </summary>
		[TestCase (64, true, false)]
		[TestCase (256, true, false)]
		[TestCase (512, true, true)]
		[TestCase (1024, false, true)]
		[TestCase (4096, true, true)]
		public Task FirstRenderTransfer (int fileKiB, bool signed, bool bodyFirst)
		{
			var data = new DownloadPeer (fileKiB * 1024, signed) { Throttle = true };

			return WithReaderAsync (data, async (source, row, directory, token) => {
				using var timing = ActionTiming.Start ("test.replica.first-render");
				var watch = Stopwatch.StartNew ();
				var content = await source.ReadAsync (row, token, timing, new MessageReadProgress (), Task.CompletedTask);
				var first = watch.ElapsedMilliseconds;
				var parts = data.Transfer;

				Assert.That (content.BodyMarkup.ToString (), Does.Contain ("Cached \u00e9").And.Not.Contain ("unsafe").And.Not.Contain ("Plain alternative"));
				Assert.That (content.Images.Values.Single ().Bytes, Is.EqualTo (Encoding.ASCII.GetBytes ("GIF89a")));
				Assert.That (content.RemoteImages.Values.Single ().AbsoluteUri, Is.EqualTo ("https://example.test/remote.gif"));
				Assert.That (content.Attachments.Select (file => file.Name), Is.EqualTo (new[] { "same.bin", "same.bin" }));
				Assert.That (content.NeedsOriginalHeaders, Is.EqualTo (bodyFirst));
				Assert.That (content.Headers.IsBodyOnly, Is.EqualTo (bodyFirst));

				var cached = await source.ReadAsync (row, token, timing, new MessageReadProgress (), new TaskCompletionSource ().Task);

				Assert.That (cached.NeedsOriginalHeaders, Is.False);
				Assert.That (NormalizedBody (cached), Is.EqualTo (NormalizedBody (content)));
				Assert.That (data.Transfer, Is.EqualTo (parts));
				TestContext.Progress.WriteLine ($"{fileKiB} KiB: first render {first} ms, {parts.Rounds} FETCH, {parts.Bytes} B");

				if (!bodyFirst) {
					Assert.That (parts.Bytes, Is.EqualTo (data.Message!.Length));
					Assert.That (parts.Rounds, Is.EqualTo (fileKiB / 256 + 1));
					Assert.That (content.Headers.HasAuthenticationHeaders, Is.True);
					return;
				}

				Assert.Throws<FileNotFoundException> (() => source.OpenContent (row));
				Assert.That (parts.Rounds, Is.EqualTo (3));
				Assert.That (parts.Bytes, Is.LessThan (1024));
				Assert.ThrowsAsync<FileNotFoundException> (() => source.OpenForChecksAsync (row with { Uid = new UniqueId (18, 7) }, token));
				Assert.That (data.Transfer, Is.EqualTo (parts));

				var checks = await source.OpenForChecksAsync (row, token);
				using var original = checks.Original;
				var total = data.Transfer;

				TestContext.Progress.WriteLine ($"With checks: {total.Rounds} FETCH, {total.Bytes} B");
				if (!signed) {
					Assert.That (original, Is.Null);
					Assert.That (total.Rounds, Is.EqualTo (parts.Rounds + 1));
					Assert.Throws<FileNotFoundException> (() => source.OpenContent (row));
					var path = Path.Combine (directory.FullName, "file.bin");

					await content.Attachments[1].SaveAsync (section => source.OpenSectionAsync (row, section, token), path);
					Assert.That (File.ReadAllText (path), Is.EqualTo ("two"));
					Assert.That (data.Transfer.Bytes, Is.EqualTo (total.Bytes + 4));
					return;
				}

				Assert.That (original, Is.Not.Null);
				using var text = new StreamReader (original!, Encoding.ASCII);

				Assert.That (await text.ReadToEndAsync (token), Is.EqualTo (data.Message));
				Assert.That (total.Rounds, Is.EqualTo (parts.Rounds + 1 + fileKiB / 256 + 1));
				Assert.That (total.Bytes, Is.EqualTo (parts.Bytes + data.Message!.Length + data.Message.IndexOf ("\r\n\r\n", StringComparison.Ordinal) + 4));

				var full = await source.ReadAsync (row, token, timing, new MessageReadProgress (), new TaskCompletionSource ().Task);

				Assert.That (full.Headers.IsBodyOnly, Is.False);
				Assert.That (full.Headers.HasAuthenticationHeaders, Is.True);
				Assert.That (NormalizedBody (full), Is.EqualTo (NormalizedBody (content)));

				var saved = Path.Combine (directory.FullName, "cached.bin");

				await content.Attachments[1].SaveAsync (section => source.OpenSectionAsync (row, section, token), saved);
				Assert.That (File.ReadAllText (saved), Is.EqualTo ("two"));
				Assert.That (data.Transfer, Is.EqualTo (total));
			});
		}

		/// <summary>
		/// Measures the original-only baseline independently of the first-render policy.
		/// </summary>
		[TestCase (512)]
		[TestCase (4096)]
		public Task OriginalTransferBaseline (int fileKiB)
		{
			var data = new DownloadPeer (fileKiB * 1024, true) { Throttle = true };

			return WithReaderAsync (data, async (source, row, _, token) => {
				var watch = Stopwatch.StartNew ();
				using var stream = await source.OpenSectionAsync (row, string.Empty, token);
				var full = MessageContent.Read (stream, token);

				TestContext.Progress.WriteLine ($"{fileKiB} KiB: original {watch.ElapsedMilliseconds} ms, {data.Transfer.Rounds} FETCH, {data.Transfer.Bytes} B");
				Assert.That (full.Headers.HasAuthenticationHeaders, Is.True);
				Assert.That (data.Transfer.Bytes, Is.EqualTo (data.Message!.Length));
			});
		}

		/// <summary>
		/// Switching messages during the original fetch leaves a usable body but no complete source.
		/// </summary>
		[Test]
		public Task CancelOriginalAfterFirstRender ()
		{
			var interrupt = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var data = new DownloadPeer (1024 * 1024, true) { Interrupt = interrupt };

			return WithReaderAsync (data, async (source, row, _, token) => {
				using var timing = ActionTiming.Start ("test.replica.cancel");
				using var selection = CancellationTokenSource.CreateLinkedTokenSource (token);
				var content = await source.ReadAsync (row, token, timing, new MessageReadProgress (), Task.CompletedTask);
				var checks = source.OpenForChecksAsync (row, selection.Token);

				await interrupt.Task.WaitAsync (token);
				selection.Cancel ();
				Assert.CatchAsync<OperationCanceledException> (() => checks);
				Assert.Throws<FileNotFoundException> (() => source.OpenContent (row));

				var cached = await source.ReadAsync (row, token, timing, new MessageReadProgress (), new TaskCompletionSource ().Task);

				Assert.That (NormalizedBody (cached), Is.EqualTo (NormalizedBody (content)));
				Assert.That (cached.NeedsOriginalHeaders, Is.False);
			});
		}

		/// <summary>
		/// Only the winning alternative and its enclosing resource groups are needed.
		/// A repeated CID resolves in the nearest group; a location can resolve in an outer one.
		/// </summary>
		[Test]
		public void NestedRelatedScopesFollowTheSelectedAlternative ()
		{
			const string html = "<img src=\"cid:logo@example.test\"><img src=\"https://example.test/outer.gif\">";
			var outer = new BodyPartMultipart (new ContentType ("multipart", "related"), string.Empty);
			var choices = new BodyPartMultipart (new ContentType ("multipart", "alternative"), "1");
			var inner = new BodyPartMultipart (new ContentType ("multipart", "related"), "1.2");
			var data = new Dictionary<string, string> {
				["1.1"] = "Earlier HTML", ["1.2.1"] = html, ["1.2.2"] = "inner", ["2"] = "outer"
			};
			var parts = data.Select (pair => new ImapMimeSection (pair.Key, pair.Key is "1.1" or "1.2.1" ?
				ImapSectionKind.BodyText : ImapSectionKind.RelatedResource, pair.Value.Length, 0, false)).ToArray ();
			var summary = new ImapReplicaSummary (new Envelope (), outer, 1000000, null, new HeaderSet (), new HeaderList (), null, null);

			outer.BodyParts.Add (choices);
			outer.BodyParts.Add (new BodyPartBasic (new ContentType ("image", "gif"), "2") {
				ContentId = "<logo@example.test>", ContentLocation = new Uri ("https://example.test/outer.gif"), ContentTransferEncoding = "7bit", Octets = 5
			});
			choices.BodyParts.Add (new BodyPartText (new ContentType ("text", "html"), "1.1") {
				ContentTransferEncoding = "7bit", Octets = (uint) data["1.1"].Length
			});
			choices.BodyParts.Add (inner);
			inner.BodyParts.Add (new BodyPartText (new ContentType ("text", "html"), "1.2.1") {
				ContentTransferEncoding = "7bit", Octets = (uint) html.Length
			});
			inner.BodyParts.Add (new BodyPartBasic (new ContentType ("image", "gif"), "1.2.2") {
				ContentId = "<logo@example.test>", ContentTransferEncoding = "7bit", Octets = 5
			});

			Assert.That (ReplicaMessage.Read (summary, parts, _ => throw new AssertionException ("Unexpected section read."), default, out var missing), Is.Null);
			Assert.That (missing.Select (p => p.Section), Is.EquivalentTo (new[] { "1.2.1", "1.2.2", "2" }));

			var cached = parts.Select (p => missing.Contains (p) ? p with { IsComplete = true, Available = p.Expected } : p).ToArray ();
			var content = ReplicaMessage.Read (summary, cached, section => new MemoryStream (Encoding.ASCII.GetBytes (data[section])), default, out _);

			Assert.That (content, Is.Not.Null);
			Assert.That (content!.Images.Values.Select (image => Encoding.ASCII.GetString (image.Bytes)), Is.EquivalentTo (new[] { "inner", "outer" }));
			Assert.That (content.RemoteImages, Is.Empty);
		}

		/// <summary>
		/// Never present the unverified inner text of a protected body as ordinary mail.
		/// </summary>
		[TestCase ("signed")]
		[TestCase ("encrypted")]
		public void ProtectedBodiesRequireTheOriginal (string subtype)
		{
			var body = new BodyPartMultipart (new ContentType ("multipart", subtype), string.Empty);
			var text = new BodyPartText (new ContentType ("text", "plain"), "1") { ContentTransferEncoding = "7bit", Octets = 5 };
			var summary = new ImapReplicaSummary (new Envelope (), body, 120, null, new HeaderSet (), new HeaderList (), null, null);
			var part = new ImapMimeSection ("1", ImapSectionKind.BodyText, 5, 5, true);

			body.BodyParts.Add (text);
			Assert.That (ReplicaMessage.Read (summary, [part], _ => throw new AssertionException ("Unexpected section read."), default, out var missing), Is.Null);
			Assert.That (missing, Is.Empty);
		}

		/// <summary>
		/// A foreground miss cannot fetch until the queue lends its connection. Later reads of
		/// the verified original work with that connection gone and no grant.
		/// </summary>
		[Test]
		public async Task AttachedReaderWaitsForTheQueueOnlyOnAMiss ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var reader = new ReaderConnection ();
			using var timing = ActionTiming.Start ("test.replica.reader");
			var token = stop.Token;
			var directory = Directory.CreateTempSubdirectory ();
			var commands = new List<string> ();
			var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "test", "example.test", 993);
			var owner = new ReplicaAccount (account, directory.FullName, new AccountBook (directory.FullName), reader);
			var source = new ReplicaFolderSource (owner, "INBOX", true);
			var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);
			var grant = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			listener.Start ();
			var peer = ServeAsync (listener, token, commands);
			try {
				InboxRow row;

				try {
					using var client = new ReplicaImapClient ();

					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					reader.Keep (account.Id, client);
					Assert.That (await owner.SynchronizeAsync (source.Name, token), Is.Null);
					var result = await source.QueryCachedAsync (query, token);

					row = (InboxRow) (await result.ReadRangeAsync (0, 1, token))[0];
					var progress = new MessageReadProgress ();
					var read = source.ReadAsync (row, token, timing, progress, grant.Task);

					while (!read.IsCompleted && progress.Current.Label != "Waiting for IMAP connection")
						await Task.Delay (1, token);
					Assert.That (read.IsCompleted, Is.False);
					grant.SetResult ();
					Assert.That ((await read).Html, Does.Contain ("Offline original"));
				} finally {
					await peer;
				}

				var cached = await source.ReadAsync (row, token, timing, new MessageReadProgress (), new TaskCompletionSource ().Task);

				Assert.That (cached.Html, Does.Contain ("Offline original"));
				Assert.That (commands.Count (c => c.Contains ("BODY.PEEK[]")), Is.EqualTo (1));
				Assert.That (commands.Any (c => c.StartsWith ("SELECT ")), Is.False);
			} finally {
				directory.Delete (true);
			}
		}

		static async Task PopulateAsync (OfflineMailStore store, Guid folder, CancellationToken cancellationToken, bool repeated = false, bool gmail = true)
		{
			using var listener = new TcpListener (IPAddress.Loopback, 0);

			listener.Start ();
			var peer = ServeAsync (listener, cancellationToken, repeated: repeated, gmail: gmail);

			try {
				using var client = new ReplicaImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, cancellationToken);
				await client.Inbox.OpenAsync (FolderAccess.ReadOnly, cancellationToken);
				await store.SynchronizeImapFolderAsync (folder, client.Inbox, client.Capabilities, cancellationToken);
				var member = store.CaptureImapResults ([folder], MailSortField.Index, false).Read (0, 1).Messages.Single ().Memberships.Single (m => m.UniqueId.Id == 4);

				await store.DownloadImapSectionAsync (store.AccountId, member.Key, client.Inbox, string.Empty, int.MaxValue, cancellationToken);
			} finally {
				await peer;
			}
		}

		/// <summary>
		/// The displayed occurrence can differ from the first UID of a grouped Gmail result.
		/// Explicit rows and range selections must both target that occurrence just once.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public async Task SharedFlagUsesTheDisplayedOccurrenceOnce (bool range)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var directory = Directory.CreateTempSubdirectory ();
			var key = Guid.NewGuid ();
			var token = stop.Token;

			try {
				var store = new OfflineMailStore (directory.FullName, Guid.NewGuid ());
				var source = new ReplicaFolderSource (store, key, "INBOX", true);
				var query = FolderQuery.Parse (string.Empty, MailSortField.Index, false, FolderFilter.All, SearchSyntax.Gmail, true);

				await PopulateAsync (store, key, token, repeated: true);
				var result = await source.QueryCachedAsync (query, token);
				var row = (InboxRow) (await result.ReadRangeAsync (0, 1, token))[0];

				Assert.That (result.Count, Is.EqualTo (1));
				Assert.That (row.Uid.Id, Is.EqualTo (7));
				await source.QueueFlagsAsync (result, range ? [(0, 1)] : [], range ? [] : [row], MessageFlags.Flagged, false, token);
				Assert.That (store.ReadPendingImapEdits ().Single ().MembershipKey, Is.EqualTo (row.Key));
				var updated = await source.QueryCachedAsync (query, token);
				var members = (await updated.ReadReplicaSelectionAsync (0, 1, token)).Messages.Single ().Memberships;

				Assert.That (members.Count, Is.EqualTo (2));
				Assert.That (members.All (m => m.HasPendingEdits && !m.Flags.HasFlag (MessageFlags.Flagged)), Is.True);
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A bad later slot rejects the entire action. A valid disjoint selection journals only
		/// the two requested memberships, never the intervening one.
		/// </summary>
		[Test]
		public async Task SparseEditsValidateEveryRangeAndExplicitIdentityBeforeCommit ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var directory = Directory.CreateTempSubdirectory ();
			var key = Guid.NewGuid ();
			var token = stop.Token;

			try {
				var store = new OfflineMailStore (directory.FullName, Guid.NewGuid ());
				var source = new ReplicaFolderSource (store, key, "INBOX", false);
				var query = FolderQuery.Parse (string.Empty, MailSortField.Index, true, FolderFilter.All, SearchSyntax.Gmail, true);

				await PopulateAsync (store, key, token);
				var result = await source.QueryCachedAsync (query, token);
				var rows = await result.ReadRangeAsync (0, 3, token);
				var first = (InboxRow) rows[0];
				var last = (InboxRow) rows[2];

				Assert.ThrowsAsync<ArgumentException> (() => source.QueueFlagsAsync (result, [(0, 1), (2, 4)], [], MessageFlags.Seen, true, token));
				Assert.ThrowsAsync<InvalidOperationException> (() => source.QueueFlagsAsync (result, [],
					[first, last with { Uid = new UniqueId (18, last.Uid.Id) }], MessageFlags.Seen, true, token));
				Assert.That (store.ReadPendingImapEdits (), Is.Empty);
				await source.QueueFlagsAsync (result, [(0, 1), (2, 3)], [], MessageFlags.Flagged, true, token);
				Assert.That (store.ReadPendingImapEdits ().Select (item => item.UniqueId.Id), Is.EqualTo (new uint[] { 8, 4 }));
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A seeded root and a narrow scan of a disconnected Gmail reply must use the same
		/// thread ID. The scan must not repeat the viewport's display-envelope read.
		/// </summary>
		[AvaloniaTest]
		public async Task VirtualConversationReadsOnlyTheSelectedBranchOffline ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var folder = Guid.NewGuid ();
			var list = new MessageListView ();
			var directory = Directory.CreateTempSubdirectory ();

			try {
				var store = new OfflineMailStore (directory.FullName, Guid.NewGuid ());
				IFolderSource source = new ReplicaFolderSource (store, folder, "INBOX", true);
				var query = FolderQuery.Parse (string.Empty, MailSortField.Subject, false, FolderFilter.All, SearchSyntax.Gmail, true);
				int pages = 0;

				await PopulateAsync (store, folder, stop.Token);
				var result = await source.QueryCachedAsync (query, stop.Token);
				var seed = await result.ReadRangeAsync (0, 1, stop.Token);
				var root = (InboxRow) seed[0];

				Assert.That (result.Count, Is.EqualTo (2));
				Assert.That (root.Headers.AccountId, Is.EqualTo (store.AccountId));
				Assert.That (root.Headers.SenderAddress, Is.EqualTo ("pat@example.test"));
				Assert.That (root.ListIdHeader, Is.EqualTo ("Updates <updates.example.test>"));
				Assert.That (root.Preview, Is.EqualTo ("Preview 4"));
				Assert.That (root.Unread, Is.False);
				list.SetThreaded (true);
				list.SetConversationSource (result with {
					ReadRangeAsync = (start, count, token) => {
						pages++;
						return result.ReadRangeAsync (start, count, token);
					}
				}, seed, ex => throw ex, () => { });
				await list.ConversationWork.WaitAsync (stop.Token);

				Assert.That (pages, Is.EqualTo (1), "Only the viewport should request a display page.");
				Assert.That (list.Messages.ItemCount, Is.EqualTo (1));
				list.Messages.SelectedIndex = 0;
				var branch = list.CollapsedSelection!;

				Assert.That (branch.DisplayStatus, Is.EqualTo (ConversationStatus.All));
				var hidden = new List<(int Position, UniqueId Uid)> ();

				Assert.That (list.CaptureCollapsedReplies (null, hidden)!.Single ().Id, Is.EqualTo (7));
				Assert.That (hidden.Single ().Position, Is.EqualTo (1));
				Assert.That (hidden.Single ().Uid.Validity, Is.EqualTo (17));
				var members = await list.ReadConversationAsync (branch, stop.Token);

				Assert.That (members[1], Is.SameAs (root));
				Assert.That (((InboxRow) members[0]).Uid.Validity, Is.EqualTo (17));
				Assert.Throws<FileNotFoundException> (() => source.OpenContent (members[0]));
				Assert.Throws<FileNotFoundException> (() => source.OpenContent (root with { Uid = new UniqueId (18, 4) }));
				using var timing = ActionTiming.Start ("test.replica.reader");
				var content = await source.ReadAsync (root, stop.Token, timing, new MessageReadProgress (), new TaskCompletionSource ().Task);

				Assert.That (content.Html, Does.Contain ("Offline original"));
			} finally {
				list.ItemsSource = null;
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Refine a disconnected folder before paging it. Display, threading and a bulk
		/// range edit must use the same reduced positions, including after pending flag changes.
		/// </summary>
		[Test]
		public async Task ReplicaRefinementsUseTheDisplayedMembershipsOffline ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var folder = Guid.NewGuid ();
			var directory = Directory.CreateTempSubdirectory ();
			var token = stop.Token;
			var people = new SearchRefinement.People (new HashSet<string> (), new HashSet<string> { "pat@example.test" }, null);
			var context = new SearchRefinement.Source (new SearchRefinement.Choice (SearchRefinement.Field.Accounts, "Work"),
				new SearchRefinement.Choice (SearchRefinement.Field.Folders, "Inbox"), people);
			var pdf = new SearchRefinement.Choice (SearchRefinement.Field.Attachments, "PDF");
			var flagged = new SearchRefinement.Choice (SearchRefinement.Field.Status, "Flagged");
			var query = FolderQuery.Parse ("from:pat", MailSortField.Index, false, FolderFilter.All, SearchSyntax.Outlook, false);

			try {
				var store = new OfflineMailStore (directory.FullName, Guid.NewGuid ());
				var source = new ReplicaFolderSource (store, folder, "INBOX", true);

				await PopulateAsync (store, folder, token, gmail: false);
				var full = await source.QueryCachedAsync (query, token);
				var details = full.ReadDetails! (context, null, token);
				var filter = SearchRefinement.Apply (details, [pdf, flagged], true, token);

				Assert.That (details, Has.Length.EqualTo (2));
				Assert.That (details[0].Known, Is.True);
				Assert.That (details[0].Domains, Is.EqualTo (new[] { "example.test" }));
				Assert.That (details[0].ListId, Is.EqualTo ("updates.example.test"));
				Assert.That (details[1].Answered, Is.True);
				Assert.That (filter.Partial, Is.False);
				Assert.That (filter.Positions, Is.EqualTo (new[] { 1 }));
				var subset = full.SelectPositions! (filter.Positions!, token);
				var selected = (InboxRow) (await subset.ReadRangeAsync (0, 1, token))[0];
				var thread = subset.Replica!.ReadThreads (0, 1, token).Single ();

				Assert.That (selected.Uid.Id, Is.EqualTo (7));
				Assert.That (selected.ReplicaPosition, Is.Zero);
				Assert.That (thread.MembershipKey, Is.EqualTo (selected.Key));
				Assert.That (thread.Position, Is.Zero);
				Assert.That (full.Replica!.FindPosition (subset.Replica, 0), Is.EqualTo (1));
				Assert.That (full.SelectPositions ([], token).Count, Is.Zero);
				await source.QueueFlagsAsync (subset, [(0, 1)], [], MessageFlags.Flagged, false, token);
				Assert.That (store.ReadPendingImapEdits ().Single ().MembershipKey, Is.EqualTo (selected.Key));
				Assert.Throws<MailboxPositionsChangedException> (() => full.ReadDetails (context, null, token));
				Assert.ThrowsAsync<InvalidOperationException> (() => subset.ReadReplicaSelectionAsync (0, 1, token));
				var updated = await source.QueryCachedAsync (query, token);
				var refreshed = updated.ReadDetails! (context, details, token);

				Assert.That (SearchRefinement.Apply (refreshed, [pdf, flagged], false, token).Positions, Is.Empty);
				Assert.That (SearchRefinement.Apply (refreshed, [pdf], false, token).Positions, Is.EqualTo (new[] { 1 }));
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Selection resolves the captured membership, not a UID derived from the row number.
		/// Refresh flags for display after an edit without reauthorizing the old result.
		/// </summary>
		[Test]
		public async Task FilteredSelectionRequiresCurrentCompleteEvidence ()
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
			var folder = Guid.NewGuid ();
			var directory = Directory.CreateTempSubdirectory ();

			try {
				var store = new OfflineMailStore (directory.FullName, Guid.NewGuid ());
				var source = new ReplicaFolderSource (store, folder, "INBOX", true);
				var query = FolderQuery.Parse ("filename:report.pdf", MailSortField.Date, true, FolderFilter.Flagged, SearchSyntax.Gmail, true);
				var missing = await source.QueryCachedAsync (query, stop.Token);

				Assert.That (missing.CoverageWarning, Is.Not.Null);
				Assert.That (await missing.ReadRangeAsync (0, 0, stop.Token), Is.Empty);
				await PopulateAsync (store, folder, stop.Token);
				var result = await source.QueryCachedAsync (query, stop.Token);
				var row = (InboxRow) (await result.ReadRangeAsync (0, 1, stop.Token))[0];
				var page = await result.ReadReplicaSelectionAsync (0, 1, stop.Token);

				Assert.That (row.MatchingAttachment, Is.EqualTo ("report.pdf"));
				Assert.That (row.Key, Is.EqualTo (page.Messages.Single ().Memberships.Single ().Key));
				Assert.That (row.Uid.Id, Is.EqualTo (7));
				store.QueueImapFlag (page, row.Key, MessageFlags.Flagged, false);
				Assert.That (((InboxRow) (await result.ReadRangeAsync (0, 1, stop.Token))[0]).Flagged, Is.False);
				Assert.ThrowsAsync<InvalidOperationException> (() => result.ReadReplicaSelectionAsync (0, 1, stop.Token));
				Assert.That ((await source.QueryCachedAsync (query, stop.Token)).Count, Is.Zero);

				var partial = await source.QueryCachedAsync (FolderQuery.Parse ("subject:Parent OR body:missing", MailSortField.Index,
					false, FolderFilter.All, SearchSyntax.Gmail, true), stop.Token);

				Assert.That (partial.Count, Is.EqualTo (1));
				Assert.That (partial.UnknownCount, Is.EqualTo (1));
				Assert.ThrowsAsync<InvalidOperationException> (() => partial.ReadReplicaSelectionAsync (0, 1, stop.Token));
				var narrowed = partial.SelectPositions! ([], stop.Token);

				Assert.That (narrowed.Count, Is.Zero);
				Assert.That (narrowed.UnknownCount, Is.EqualTo (1));
				Assert.That (narrowed.CoverageWarning, Is.Not.Null);
				Assert.That (narrowed.Replica!.Coverage, Is.EqualTo (partial.Replica!.Coverage));
				Assert.ThrowsAsync<InvalidOperationException> (() => narrowed.ReadReplicaSelectionAsync (0, 1, stop.Token));
			} finally {
				directory.Delete (true);
			}
		}
	}
}
