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
			internal AddressPeer? Addresses;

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

				if (Addresses != null) {
					Addresses.Fetch (response, ParseSet (parts[2]), items);
					return;
				}

				foreach (var uid in ParseSet (parts[2])) {
					uint id = uid.Id;

					if (inbox ? id <= removed || id > last : id != 1)
						continue;

					uint thread = (id - 1) / 4 + 1;
					string message = selected == "Sent" ? "reply" : $"m{id}";
					string subject = selected == "Sent" ? "Re: Project 1 update 1" :
						id % 100 == 0 ? $"Invoice {id}" : $"Project {id % 97} update {thread}";

					response.Append ($"* {(inbox ? id - removed : 1)} FETCH (UID {id}");
					if (items.Contains ("FLAGS")) {
						bool read = inbox ? seen.Contains (id) : selected == "Projects";

						response.Append (read ? " FLAGS (\\Seen)" : " FLAGS ()");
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

						response.Append ($" INTERNALDATE \"{arrival}\" RFC822.SIZE {OriginalSize} ENVELOPE (\"{sent}\" \"{subject}\" " +
							$"((\"Author {id % 701}\" NIL \"user{id % 701}\" \"example.test\")) NIL NIL " +
							$"{to} NIL NIL NIL \"<{message}@example.test>\")");
						if (objectId)
							response.Append ($" EMAILID ({message}) THREADID (t{thread})");
						response.Append (" BODYSTRUCTURE (\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 8000 1)");
					}
					if (items.Contains ("PREVIEW"))
						response.Append ($" PREVIEW \"Summary of message {id} in project thread {thread}.\"");
					if (fields != null)
						AppendHeaders (response, fields, id);
					if (items.Contains ("BODY.PEEK[]")) {
						var source = $"Message-Id: <{message}@example.test>\r\nSubject: {subject}\r\nContent-Type: text/plain\r\n\r\nMessage {id}\r\n";

						response.Append ($" BODY[] {{{OriginalSize}}}\r\n").Append (source.PadRight (OriginalSize));
					}
					response.Append (")\r\n");
				}
			}

			bool Respond (StringBuilder response, string command)
			{
				if (!objectId && (command.Contains ("MAILBOXID") || command.Contains ("EMAILID") || command.Contains ("THREADID")))
					throw new InvalidDataException ($"Unexpected OBJECTID request: {command}");

				if (command == "NAMESPACE") {
					response.Append ("* NAMESPACE ((\"\" \"/\")) NIL NIL\r\n");
				} else if (command.StartsWith ("LIST ", StringComparison.Ordinal)) {
					foreach (var name in new[] { "INBOX", "Projects", "Sent" }) {
						response.Append ($"* LIST (\\HasNoChildren) \"/\" {name}\r\n");
						if (objectId && command.Contains ("STATUS"))
							response.Append ($"* STATUS {name} (MAILBOXID (box{name}))\r\n");
					}
				} else if (command.StartsWith ("SELECT ", StringComparison.Ordinal) || command.StartsWith ("EXAMINE ", StringComparison.Ordinal)) {
					selected = command.Split (' ')[1].Trim ('"');
					bool inbox = selected == "INBOX";

					response.Append ($"* {(inbox ? last - removed : 1)} EXISTS\r\n* FLAGS (\\Seen)\r\n* OK [PERMANENTFLAGS (\\Seen)] flags\r\n" +
						$"* OK [UIDVALIDITY {Validity}] valid\r\n* OK [UIDNEXT {(inbox ? last + 1 : 2)}] next\r\n");
					if (objectId)
						response.Append ($"* OK [MAILBOXID (box{selected})] id\r\n");
				} else if (command == "UID SEARCH ALL" && selected == "INBOX") {
					response.Append ("* SEARCH");
					for (int i = removed + 1; i <= last; i++)
						response.Append (' ').Append (i);
					response.Append ("\r\n");
				} else if (command.StartsWith ("UID FETCH ", StringComparison.Ordinal)) {
					Fetch (response, command);
				} else if (Addresses != null && command.StartsWith ("UID SORT ", StringComparison.Ordinal)) {
					Addresses.Sort (response, command);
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
						response.Append ("* 1 EXPUNGE\r\n");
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
			internal async Task ServeAsync (TcpListener listener, CancellationToken token)
			{
				using var socket = await listener.AcceptTcpClientAsync (token);
				using var stream = socket.GetStream ();
				using var reader = new StreamReader (stream, Encoding.ASCII);
				var response = new StringBuilder ();
				string extension = objectId ? " OBJECTID" : Addresses?.Capabilities ?? string.Empty;
				string greeting = $"* PREAUTH [CAPABILITY IMAP4rev1 NAMESPACE LIST-EXTENDED LIST-STATUS{extension} PREVIEW] ready\r\n";

				socket.NoDelay = true;
				await stream.WriteAsync (Encoding.ASCII.GetBytes (greeting), token);

				while (await reader.ReadLineAsync (token) is { } line) {
					var parts = line.Split (' ', 2);
					string command = parts[1];

					response.Clear ();
					if (!Respond (response, command))
						return;

					string status = command.StartsWith ("EXAMINE ", StringComparison.Ordinal) ? "[READ-ONLY] " :
						command.StartsWith ("SELECT ", StringComparison.Ordinal) ? "[READ-WRITE] " : string.Empty;

					response.Append ($"{parts[0]} OK {status}done\r\n");
					await stream.WriteAsync (Encoding.ASCII.GetBytes (response.ToString ()), token);
					if (command == "LOGOUT")
						return;
				}
			}
		}
	}
}
