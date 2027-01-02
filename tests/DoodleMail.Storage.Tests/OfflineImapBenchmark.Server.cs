// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Net.Sockets;
using System.Text;
using MailKit;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		// Keep the wire data independent of MailKit's generated local keys and the system clock.
		sealed class Server
		{
			const int OriginalSize = 8192;
			static readonly DateTime first = new DateTime (2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			readonly int initial;
			readonly bool objectId;
			readonly HashSet<uint> seen = new HashSet<uint> ();
			int last, removed;
			string selected = "INBOX";

			internal int Arrivals;
			internal int Expunges;
			internal int Stores;
			internal bool InterruptStore;
			internal bool VarySortFields;
			internal bool DisablePreview;
			internal bool Gmail;
			internal int? Archived;
			internal bool QuickResync;
			internal bool RejectQuickResync;
			internal ulong? HighestModSeq;
			internal readonly Dictionary<uint, ulong> Flagged = new Dictionary<uint, ulong> ();
			internal bool Replay;
			internal int Moves;
			internal int Appends;
			internal AddressPeer? Addresses;
			internal MultipartPeer? Multipart;
			internal FilingPeer? Filing;
			internal Action<string, StringBuilder>? BeforeReply;
			internal Func<string, string>? StoreReply;

			/// <summary>
			/// Creates the same UID range and unread prefix with or without the OBJECTID extension.
			/// </summary>
			internal Server (int count, bool objectId)
			{
				this.objectId = objectId;
				initial = last = count;

				for (uint uid = (uint) (count / 100 + 1); uid <= count; uid++) {
					if (uid % 3 != 0)
						seen.Add (uid);
				}
			}

			static UniqueIdSet ParseSet (string text)
			{
				if (!UniqueIdSet.TryParse (text, out var ids))
					throw new InvalidDataException ($"Unexpected UID set: {text}");

				return ids;
			}

			void AppendHeaders (StringBuilder response, string fields, uint id)
			{
				var headers = new StringBuilder ();

				if (fields.Contains ("REFERENCES") && (id % 4 != 1 || selected == "Sent"))
					headers.Append ($"References: <m{id - (id - 1) % 4}@example.test>\r\n");
				if (fields.Contains ("IMPORTANCE") && id % 13 == 0)
					headers.Append ("Importance: high\r\n");
				if (id % 20 == 0) {
					if (fields.Contains ("LIST-ID"))
						headers.Append ("List-Id: Updates <updates.example.test>\r\n");
					if (fields.Contains ("LIST-UNSUBSCRIBE"))
						headers.Append ("List-Unsubscribe: <https://example.test/leave>\r\n");
				}

				headers.Append ("\r\n");
				response.Append ($" BODY[{fields}] {{{headers.Length}}}\r\n").Append (headers);
			}

			void Fetch (StringBuilder response, string command)
			{
				var parts = command.Split (' ', 4);
				var items = parts[3];
				int start = items.IndexOf ("HEADER.FIELDS", StringComparison.Ordinal);
				var fields = start < 0 ? null : items[start..items.IndexOf (']', start)];
				bool inbox = selected == "INBOX";
				bool projects = Gmail && selected == "Projects";
				bool all = selected == "Tous";
				int total = last + Archived.GetValueOrDefault ();
				int modifier = items.IndexOf ("CHANGEDSINCE ", StringComparison.Ordinal);
				ulong since = modifier < 0 ? 0 : ulong.Parse (items[(modifier + "CHANGEDSINCE ".Length)..].Split (' ', ')')[0], CultureInfo.InvariantCulture);

				if (Addresses != null) {
					Addresses.Fetch (response, ParseSet (parts[2]), items);
					return;
				}

				foreach (var uid in ParseSet (parts[2])) {
					uint id = projects ? uid.Id * 5 : uid.Id;
					long index = inbox ? id - removed : uid.Id;

					if (all && Archived is int archived)
						id = (uint) (uid.Id <= archived ? last + uid.Id : uid.Id - archived);
					if (selected == "Indesirables" || selected == "Corbeille")
						id = (uint) total + (selected == "Indesirables" ? 1u : 2u);
					if (Filing != null) {
						if (inbox && Filing.Removed.Contains (uid.Id))
							continue;
						if (selected == "Projects" && !Filing.Projects.TryGetValue (uid.Id, out id))
							continue;
						index = inbox ? uid.Id - Filing.Removed.Count (i => i < uid.Id) :
							selected == "Projects" ? Filing.Projects.Keys.Count (i => i <= uid.Id) : uid.Id;
					}
					bool flagged = Flagged.TryGetValue (Filing != null ? uid.Id : id, out ulong version);
					ulong modseq = flagged ? version : id > initial ? HighestModSeq ?? 1 : 1;
					bool deleted = (inbox || selected == "Projects" && Filing?.SpecialUse is "\\Trash" or "\\Junk") &&
						Filing != null && Filing.Deleted.ContainsKey (uid.Id);

					if (deleted)
						modseq = Filing!.Deleted[uid.Id];
					if (inbox ? id <= removed || id > last : projects || all ? id > total : Filing == null && uid.Id != 1)
						continue;
					if (modifier >= 0 && modseq <= since)
						continue;

					uint thread = (id - 1) / 4 + 1;
					string message = selected == "Sent" ? "reply" : Gmail && id == 200 ? "m100" : $"m{id}";
					string subject = selected == "Sent" ? "Re: Project 1 update 1" :
						id % 100 == 0 ? $"Invoice {id}" : $"Project {id % 97} update {thread}";

					response.Append ($"* {index} FETCH (UID {uid.Id}");
					if (items.Contains ("MODSEQ") && HighestModSeq > 0)
						response.Append ($" MODSEQ ({modseq})");
					if (items.Contains ("FLAGS")) {
						bool read = Gmail ? id % 100 != 0 && seen.Contains (id) : inbox ? seen.Contains (id) : selected == "Projects";

						if (deleted)
							response.Append (read ? " FLAGS (\\Seen \\Deleted)" : " FLAGS (\\Deleted)");
						else
							response.Append (flagged ? " FLAGS (\\Flagged Review)" : read ? " FLAGS (\\Seen)" : " FLAGS ()");
					}
					if (Gmail && items.Contains ("X-GM-MSGID"))
						response.Append ($" X-GM-MSGID {ulong.MaxValue - (id - 1)}");
					if (Gmail && items.Contains ("X-GM-THRID"))
						response.Append ($" X-GM-THRID {thread}");
					if (Gmail && items.Contains ("X-GM-LABELS")) {
						response.Append (" X-GM-LABELS (");
						if (selected == "Indesirables" || selected == "Corbeille")
							response.Append (selected == "Indesirables" ? "\\Spam" : "\\Trash");
						else if (id > removed && id <= last && Filing?.Removed.Contains (id) != true)
							response.Append ("\\Inbox");
						if (Filing != null) {
							response.Append (" \"Keep\"");
							if (Filing.Projects.ContainsValue (id) && Filing.SpecialUse != "\\All")
								response.Append (' ').Append (Filing.SpecialUse ?? "\"Projects\"");
						} else if (id <= total && id % 5 == 0) {
							response.Append (" \"Projects\"");
						}
						if (id % 10 == 0)
							response.Append (" \"Later\"");
						if (flagged)
							response.Append (" \"Work\"");
						response.Append (')');
					}
					var multipart = (inbox || all) && id == MultipartPeer.Uid ? Multipart : null;

					if (items.Contains ("INTERNALDATE") && !items.Contains ("ENVELOPE")) {
						var received = first.AddMinutes (id).AddSeconds (30);

						response.Append (" INTERNALDATE \"").Append (received.ToString ("dd-MMM-yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture)).Append ('"');
					}
					if (items.Contains ("ENVELOPE")) {
						var date = first.AddMinutes (id);
						var sent = date.ToString ("dd MMM yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture);
						var received = date.AddSeconds (30);
						string to = "((\"Reader\" NIL \"reader\" \"example.test\"))";

						if (VarySortFields && inbox) {
							// Batches arrive together; some older mail is appended out of order.
							received = received.AddMinutes (-(int) ((id - 1) % 4)).AddDays (id % 7 == 0 ? -7 : 0);
							if (id % 101 == 0)
								to = "NIL";
							else if (id % 3 != 0)
								to = $"((\"Team {id % 23}\" NIL \"team{id % 997}\" \"example.test\")(\"Reader\" NIL \"reader\" \"example.test\"))";
						}

						var arrival = received.ToString ("dd-MMM-yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture);

						response.Append ($" INTERNALDATE \"{arrival}\" RFC822.SIZE {multipart?.Original.Length ?? OriginalSize} ENVELOPE (\"{sent}\" \"{subject}\" " +
							$"((\"Author {id % 701}\" NIL \"user{id % 701}\" \"example.test\")) NIL NIL " +
							$"{to} NIL NIL NIL \"<{message}@example.test>\")");
						if (objectId)
							response.Append ($" EMAILID ({message}) THREADID (t{thread})");
						string structure = Multipart != null && (id - 1) % 100 is >= 30 and < 40 ?
							"(\"APPLICATION\" \"OCTET-STREAM\" NIL NIL NIL \"BASE64\" 8000 NIL (\"ATTACHMENT\" (\"FILENAME\" \"data.bin\")))" :
							"(\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 8000 1)";

						response.Append (" BODYSTRUCTURE ").Append (multipart?.Structure ?? structure);
					}
					if (items.Contains ("PREVIEW"))
						response.Append ($" PREVIEW \"Summary of message {id} in project thread {thread}.\"");
					if (fields != null)
						AppendHeaders (response, fields, id);
					if (multipart != null && items.StartsWith ("(BODY.PEEK[", StringComparison.Ordinal)) {
						multipart.AppendRange (response, items);
					} else if (items.Contains ("BODY.PEEK[]")) {
						var source = $"Message-Id: <{message}@example.test>\r\nSubject: {subject}\r\nContent-Type: text/plain\r\n\r\nMessage {id}\r\n";

						response.Append ($" BODY[] {{{OriginalSize}}}\r\n").Append (source.PadRight (OriginalSize));
					}
					response.Append (")\r\n");
				}
			}

			void AppendChanges (StringBuilder response, string command)
			{
				int start = command.IndexOf ("(QRESYNC (", StringComparison.Ordinal);

				if (start < 0 || selected != "INBOX" || HighestModSeq is null or 0)
					return;
				var args = command[(start + "(QRESYNC (".Length)..].TrimEnd (')').Split (' ');
				ulong since = ulong.Parse (args[1], CultureInfo.InvariantCulture);

				if (since >= HighestModSeq)
					return;
				if (removed > 0)
					response.Append ($"* VANISHED (EARLIER) 1:{removed}\r\n");
				foreach (var (uid, version) in Flagged) {
					if (uid > removed && version > since)
						response.Append ($"* {uid - removed} FETCH (UID {uid} FLAGS (\\Flagged Review) MODSEQ ({version}))\r\n");
				}
				for (int uid = initial + 1; uid <= last; uid++)
					response.Append ($"* {uid - removed} FETCH (UID {uid} FLAGS () MODSEQ ({HighestModSeq}))\r\n");
			}

			bool Respond (StringBuilder response, string command)
			{
				if (!objectId && (command.Contains ("MAILBOXID") || command.Contains ("EMAILID") || command.Contains ("THREADID")))
					throw new InvalidDataException ($"Unexpected OBJECTID request: {command}");

				if (QuickResync && command == "ENABLE QRESYNC CONDSTORE") {
					response.Append ("* ENABLED QRESYNC CONDSTORE\r\n");
				} else if (command == "NAMESPACE") {
					response.Append ("* NAMESPACE ((\"\" \"/\")) NIL NIL\r\n");
				} else if (command.StartsWith ("LIST ", StringComparison.Ordinal)) {
					foreach (var name in new[] { "INBOX", "Projects", Gmail && Filing != null ? "Keep" : "Sent" }) {
						var role = name == "Projects" && Filing?.SpecialUse is string special ? " " + special : string.Empty;

						response.Append ($"* LIST (\\HasNoChildren{role}) \"/\" {name}\r\n");
						if (objectId && command.Contains ("STATUS"))
							response.Append ($"* STATUS {name} (MAILBOXID (box{name}))\r\n");
					}
					if (Archived.HasValue) {
						response.Append ("* LIST (\\All) \"/\" Tous\r\n");
						response.Append ("* LIST (\\Junk) \"/\" Indesirables\r\n");
						response.Append ("* LIST (\\Trash) \"/\" Corbeille\r\n");
					}
				} else if (command.StartsWith ("SELECT ", StringComparison.Ordinal) || command.StartsWith ("EXAMINE ", StringComparison.Ordinal)) {
					selected = command.Split (' ')[1].Trim ('"');
					bool inbox = selected == "INBOX";
					bool projects = (Gmail || Filing != null) && selected == "Projects";
					int total = initial + Archived.GetValueOrDefault ();
					int count = inbox ? last - removed - Moves : projects ? total / 5 + Moves + Appends : selected == "Tous" ? total : 1;
					uint validity = projects ? Validity + 1 : selected == "Tous" ? Validity + 2 : Validity;
					string flags = Replay ? "\\Seen \\Flagged \\Draft" : "\\Seen";

					if (Filing is { AllowDelete: true })
						flags += " \\Deleted";
					if (Filing != null)
						count = inbox ? last - Filing.Removed.Count : projects ? Filing.Projects.Count : last;
					long next = Filing != null && projects ? Filing.Projects.Keys.Max () + 1 : (inbox ? last : count) + 1;

					response.Append ($"* {count} EXISTS\r\n* FLAGS ({flags})\r\n* OK [PERMANENTFLAGS ({flags})] flags\r\n" +
						$"* OK [UIDVALIDITY {validity}] valid\r\n* OK [UIDNEXT {next}] next\r\n");
					if (objectId)
						response.Append ($"* OK [MAILBOXID (box{selected})] id\r\n");
					if (HighestModSeq.HasValue)
						response.Append (HighestModSeq == 0 ? "* OK [NOMODSEQ] unsupported\r\n" : $"* OK [HIGHESTMODSEQ {HighestModSeq}] highest\r\n");
					AppendChanges (response, command);
				} else if (Filing != null && Gmail && command.StartsWith ("UID SEARCH X-GM-MSGID ", StringComparison.Ordinal)) {
					ulong id = ulong.Parse (command.Split (' ')[3], CultureInfo.InvariantCulture);

					response.Append ("* SEARCH");
					if (selected != "Projects") {
						for (uint uid = 1; uid <= last; uid++) {
							if ((selected != "INBOX" || !Filing.Removed.Contains (uid)) && ulong.MaxValue - (uid - 1) == id)
								response.Append (' ').Append (uid);
						}
					} else {
						foreach (var (uid, original) in Filing.Projects) {
							if (ulong.MaxValue - (original - 1) == id)
								response.Append (' ').Append (uid);
						}
					}
					response.Append ("\r\n");
				} else if (Filing != null && (command == "UID SEARCH ALL" || command.StartsWith ("UID SEARCH UID ", StringComparison.Ordinal))) {
					var filter = command == "UID SEARCH ALL" ? null : ParseSet (command.Split (' ')[3]);
					IEnumerable<uint> uids = selected == "Projects" ? Filing.Projects.Keys : Enumerable.Range (1, last).Select (i => (uint) i);

					response.Append ("* SEARCH");
					foreach (uint uid in uids) {
						if (selected == "INBOX" && Filing.Removed.Contains (uid))
							continue;
						if (filter == null || filter.Contains (new UniqueId (uid)))
							response.Append (' ').Append (uid);
					}
					response.Append ("\r\n");
				} else if (command == "UID SEARCH ALL") {
					int total = initial + Archived.GetValueOrDefault ();
					int end = selected == "INBOX" ? last : Gmail && selected == "Projects" ? total / 5 : selected == "Tous" ? total : 1;

					response.Append ("* SEARCH");
					for (int i = selected == "INBOX" ? removed + 1 : 1; i <= end; i++)
						response.Append (' ').Append (i);
					response.Append ("\r\n");
				} else if (command.StartsWith ("UID FETCH ", StringComparison.Ordinal)) {
					Fetch (response, command);
				} else if (Addresses != null && command.StartsWith ("UID SORT ", StringComparison.Ordinal)) {
					Addresses.Sort (response, command);
				} else if (Replay && selected == "INBOX" && command == "UID MOVE 2 Projects") {
					Moves++;
					response.Append ($"* OK [COPYUID {Validity + 1} 2 {initial / 5 + Moves}] moved\r\n* 2 EXPUNGE\r\n");
				} else if (Replay && selected == "Projects" && command == $"UID STORE {initial / 5 + 1} +FLAGS.SILENT (\\Flagged)") {
					Stores++;
				} else if (selected == "INBOX" && command.StartsWith ("UID STORE ", StringComparison.Ordinal) && command.EndsWith ("FLAGS.SILENT (\\Seen)", StringComparison.Ordinal)) {
					Stores++;
					foreach (var uid in ParseSet (command.Split (' ')[2])) {
						if (command.Contains ("+FLAGS"))
							seen.Add (uid.Id);
						else
							seen.Remove (uid.Id);
					}
					if (InterruptStore)
						return false;
				} else if (command == "NOOP") {
					last = initial + Arrivals;
					while (removed < Expunges) {
						response.Append (QuickResync ? $"* VANISHED {removed + 1}\r\n" : "* 1 EXPUNGE\r\n");
						removed++;
					}
					response.Append ($"* {last - removed} EXISTS\r\n");
				} else if (command == "LOGOUT") {
					response.Append ("* BYE done\r\n");
				} else {
					throw new InvalidDataException ($"Unexpected benchmark command: {command}");
				}

				return true;
			}

			/// <summary>
			/// Serves a single preauthenticated loopback connection, preserving remote state across reconnects.
			/// </summary>
			internal async Task ServeAsync (TcpListener listener, CancellationToken cancellationToken)
			{
				using var socket = await listener.AcceptTcpClientAsync (cancellationToken);
				using var stream = socket.GetStream ();
				using var reader = new StreamReader (stream, Encoding.ASCII);
				var response = new StringBuilder ();
				string extension = objectId ? " OBJECTID" : Addresses?.Capabilities ?? string.Empty;
				if (Gmail)
					extension += " X-GM-EXT-1";
				if (HighestModSeq.HasValue)
					extension += " CONDSTORE";
				if (QuickResync)
					extension += " ENABLE QRESYNC";
				if (Replay)
					extension += Filing is { NativeMove: false } ? " UIDPLUS LITERAL+" : " MOVE UIDPLUS LITERAL+";
				if (!DisablePreview)
					extension += " PREVIEW";
				string greeting = $"* PREAUTH [CAPABILITY IMAP4rev1 NAMESPACE LIST-EXTENDED LIST-STATUS{extension}] ready\r\n";

				socket.NoDelay = true;
				await stream.WriteAsync (Encoding.ASCII.GetBytes (greeting), cancellationToken);

				while (await reader.ReadLineAsync (cancellationToken) is { } line) {
					var parts = line.Split (' ', 2);
					string command = parts[1];

					response.Clear ();
					if (Filing != null && (selected == "INBOX" || selected == "Projects" && Filing.SpecialUse is "\\Trash" or "\\Junk") &&
						(command.StartsWith ("UID COPY ", StringComparison.Ordinal) ||
						command.StartsWith ("UID MOVE ", StringComparison.Ordinal) || command.StartsWith ("UID EXPUNGE ", StringComparison.Ordinal))) {
						Filing.Commands.Add (command);
						string? reply = Filing.Reply (command);

						if (reply == null)
							return;
						await stream.WriteAsync (Encoding.ASCII.GetBytes ($"{parts[0]} {reply}\r\n"), cancellationToken);
						continue;
					}
					if (Filing is { InterruptVerification: true } && command.StartsWith ("UID SEARCH UID ", StringComparison.Ordinal))
						return;
					if (Filing is { MissingDestination: true } && command.StartsWith ("EXAMINE Projects", StringComparison.Ordinal)) {
						await stream.WriteAsync (Encoding.ASCII.GetBytes ($"{parts[0]} NO [NONEXISTENT] no mailbox\r\n"), cancellationToken);
						continue;
					}
					if (StoreReply != null && command.StartsWith ("UID STORE ", StringComparison.Ordinal)) {
						Stores++;
						string reply = StoreReply (command);

						if (InterruptStore)
							return;
						await stream.WriteAsync (Encoding.ASCII.GetBytes ($"{parts[0]} {reply}\r\n"), cancellationToken);
						continue;
					}
					if (RejectQuickResync && command.Contains ("(QRESYNC (", StringComparison.Ordinal)) {
						BeforeReply?.Invoke (command, response);
						await stream.WriteAsync (Encoding.ASCII.GetBytes ($"{parts[0]} BAD QRESYNC unavailable\r\n"), cancellationToken);
						continue;
					}
					if (Replay && command.StartsWith ("APPEND Projects (\\Draft) {", StringComparison.Ordinal) && command.EndsWith ("+}", StringComparison.Ordinal)) {
						int size = int.Parse (command[(command.LastIndexOf ('{') + 1)..^2], CultureInfo.InvariantCulture);
						var literal = new char[size];

						// The synthetic original is ASCII. Accept it, but lose the tagged reply.
						if (await reader.ReadBlockAsync (literal, cancellationToken) != size || await reader.ReadLineAsync (cancellationToken) != string.Empty)
							throw new InvalidDataException ("Incomplete APPEND literal.");
						Appends++;
						return;
					}
					if (!Respond (response, command))
						return;
					BeforeReply?.Invoke (command, response);
					if (Multipart is { Interrupt: true } && command.StartsWith ("UID FETCH ", StringComparison.Ordinal)) {
						// Disconnect in the literal, before the client can commit this range.
						await stream.WriteAsync (Encoding.ASCII.GetBytes (response.ToString (0, response.Length / 2)), cancellationToken);
						return;
					}

					string status = command.StartsWith ("EXAMINE ", StringComparison.Ordinal) ? "[READ-ONLY] " :
						command.StartsWith ("SELECT ", StringComparison.Ordinal) ? "[READ-WRITE] " : string.Empty;

					response.Append ($"{parts[0]} OK {status}done\r\n");
					await stream.WriteAsync (Encoding.ASCII.GetBytes (response.ToString ()), cancellationToken);
					if (command == "LOGOUT")
						return;
				}
			}
		}
	}
}
