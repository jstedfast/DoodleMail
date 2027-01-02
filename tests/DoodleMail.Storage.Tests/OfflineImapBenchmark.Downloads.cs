// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		sealed class MultipartPeer
		{
			internal const uint Uid = 21;
			internal readonly Dictionary<string, string> Sections = new Dictionary<string, string> ();
			internal readonly List<(string Section, int Offset, int Count)> Requests = [];
			internal readonly string Original;
			internal readonly string Structure;
			internal bool Interrupt;

			/// <summary>
			/// Builds matching IMAP literals, BODYSTRUCTURE and original bytes with a non-first related root.
			/// </summary>
			internal MultipartPeer ()
			{
				string plain = string.Join ("\r\n", Enumerable.Repeat ("Plain alternative for offline search.", 128));
				const string html = "<p>HTML alternative</p><img src=\"cid:logo@example.test\">";
				const string image = "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==";
				var payload = new byte[2 * 1024 * 1024];

				new Random (21).NextBytes (payload);
				string file = Convert.ToBase64String (payload, Base64FormattingOptions.InsertLineBreaks);

				Sections.Add ("1.1", plain);
				Sections.Add ("1.2.1", image);
				Sections.Add ("1.2.2", html);
				Sections.Add ("2", file);
				Original = "Message-Id: <m21@example.test>\r\nSubject: Project 21 update 6\r\nMIME-Version: 1.0\r\n" +
					"Content-Type: multipart/mixed; boundary=mix\r\n\r\n--mix\r\n" +
					"Content-Type: multipart/alternative; boundary=alt\r\n\r\n--alt\r\n" +
					$"Content-Type: text/plain\r\n\r\n{plain}\r\n--alt\r\n" +
					"Content-Type: multipart/related; boundary=rel; start=\"<root@example.test>\"\r\n\r\n--rel\r\n" +
					"Content-Type: image/gif\r\nContent-ID: <logo@example.test>\r\nContent-Location: logo.gif\r\n" +
					$"Content-Transfer-Encoding: base64\r\n\r\n{image}\r\n--rel\r\n" +
					$"Content-Type: text/html\r\nContent-ID: <root@example.test>\r\n\r\n{html}\r\n--rel--\r\n--alt--\r\n--mix\r\n" +
					"Content-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=large.bin\r\n" +
					$"Content-Transfer-Encoding: base64\r\n\r\n{file}\r\n--mix--\r\n";
				Sections.Add (string.Empty, Original);
				Structure = $"(((\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" {plain.Length} 128)" +
					$"((\"IMAGE\" \"GIF\" NIL \"<logo@example.test>\" NIL \"BASE64\" {image.Length} NIL NIL NIL \"logo.gif\")" +
					$"(\"TEXT\" \"HTML\" NIL \"<root@example.test>\" NIL \"7BIT\" {html.Length} 1)" +
					" \"RELATED\" (\"BOUNDARY\" \"rel\" \"START\" \"<root@example.test>\")) \"ALTERNATIVE\" (\"BOUNDARY\" \"alt\"))" +
					$"(\"APPLICATION\" \"OCTET-STREAM\" NIL NIL NIL \"BASE64\" {file.Length} NIL (\"ATTACHMENT\" (\"FILENAME\" \"large.bin\")))" +
					" \"MIXED\" (\"BOUNDARY\" \"mix\"))";
			}

			/// <summary>
			/// Records and returns the requested range of transfer-encoded BODY bytes, never decoded offsets.
			/// </summary>
			internal void AppendRange (StringBuilder response, string items)
			{
				int end = items.IndexOf ("]<", StringComparison.Ordinal);
				string section = items["(BODY.PEEK[".Length..end];
				string[] range = items[(end + 2)..^2].Split ('.');
				int offset = int.Parse (range[0], CultureInfo.InvariantCulture);
				int count = int.Parse (range[1], CultureInfo.InvariantCulture);
				string data = Sections[section];

				Requests.Add ((section, offset, count));
				count = Math.Min (count, data.Length - offset);
				response.Append ($" BODY[{section}]<{offset}> {{{count}}}\r\n").Append (data, offset, count);
			}
		}

		static void RegisterMultipart (SqliteConnection db, BaseRow row, CancellationToken token)
		{
			if (!BodyPart.TryParse (row.Structure, out var body) || body is not BodyPartMultipart mixed)
				throw new InvalidDataException ("Missing multipart structure.");

			Assert.That (VisibleAttachments.BodyText (mixed, token).Select (part => part.PartSpecifier), Is.EqualTo (new[] { "1.1", "1.2.2" }));
			Assert.That (VisibleAttachments.Names (mixed), Is.EqualTo (new[] { "large.bin" }));
			long owner = Scalar (db, $"SELECT owner FROM targets WHERE folder=0 AND uid={row.Uid}");
			using var tx = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();
			using var iter = new BodyPartIterator (mixed);

			cmd.Transaction = tx;
			cmd.CommandText = "INSERT INTO parts(owner,section,role,expected) VALUES ($owner,$section,$role,$expected)";
			cmd.Parameters.AddWithValue ("$owner", owner);
			var section = cmd.Parameters.Add ("$section", SqliteType.Text);
			var role = cmd.Parameters.Add ("$role", SqliteType.Integer);
			var expected = cmd.Parameters.Add ("$expected", SqliteType.Integer);

			while (iter.MoveNext ()) {
				if (iter.Current is not BodyPartBasic part)
					continue;

				section.Value = part.PartSpecifier;
				role.Value = (int) (part.PartSpecifier switch {
					"1.1" => PartUse.Text,
					"1.2.1" => PartUse.Render,
					"1.2.2" => PartUse.Text | PartUse.Render,
					"2" => PartUse.Attachment,
					_ => throw new InvalidDataException ("Unexpected multipart section.")
				});
				expected.Value = part.Octets;
				cmd.ExecuteNonQuery ();
			}

			section.Value = string.Empty;
			role.Value = (int) PartUse.Original;
			expected.Value = row.Size;
			cmd.ExecuteNonQuery ();
			tx.Commit ();
		}

		static async Task FetchPrefixAsync (SqliteConnection db, IMailFolder folder, BaseRow row, string section, int limit, CancellationToken token)
		{
			using var cmd = db.CreateCommand ();
			const string binding = """
				FROM targets t JOIN parts p ON p.owner=t.owner
				WHERE t.member=$key AND t.folder=0 AND t.validity=$validity AND t.uid=$uid AND p.section=$section
				""";
			long offset, count;

			cmd.CommandText = "SELECT coalesce(p.available,0),p.expected,p.complete " + binding;
			cmd.Parameters.AddWithValue ("$key", row.Key);
			cmd.Parameters.AddWithValue ("$validity", folder.UidValidity);
			cmd.Parameters.AddWithValue ("$uid", row.Uid);
			cmd.Parameters.AddWithValue ("$section", section);
			using (var reader = cmd.ExecuteReader ()) {
				if (!reader.Read ())
					throw new InvalidOperationException ("The MIME section or membership is stale.");
				if (reader.GetBoolean (2))
					return;
				offset = reader.GetInt64 (0);
				count = Math.Min (limit, reader.GetInt64 (1) - offset);
			}

			var uid = new UniqueId (folder.UidValidity, row.Uid);
			using var stream = section.Length == 0 ? await folder.GetStreamAsync (uid, offset, count, token) :
				await folder.GetStreamAsync (uid, section, offset, count, token);
			using var buffer = new MemoryStream ();

			await stream.CopyToAsync (buffer, token);
			if (buffer.Length != count || folder.UidValidity != uid.Validity)
				throw new InvalidDataException ("Incomplete range or changed mailbox generation.");

			cmd.CommandText = "INSERT INTO chunks(part,position,data) SELECT p.id,$offset,$bytes " + binding;
			cmd.Parameters.AddWithValue ("$offset", offset);
			cmd.Parameters.AddWithValue ("$bytes", buffer.ToArray ());
			token.ThrowIfCancellationRequested ();
			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The MIME section was detached during transfer.");
		}

		static byte[] ReadCompletePart (SqliteConnection db, long owner, string section)
		{
			using var cmd = db.CreateCommand ();
			using var buffer = new MemoryStream ();

			cmd.CommandText = """
				SELECT position,data,expected FROM parts p JOIN chunks c ON c.part=p.id
				WHERE owner=$owner AND section=$section AND complete ORDER BY position
				""";
			cmd.Parameters.AddWithValue ("$owner", owner);
			cmd.Parameters.AddWithValue ("$section", section);
			using var reader = cmd.ExecuteReader ();
			long expected = -1;

			while (reader.Read ()) {
				if (reader.GetInt64 (0) != buffer.Length)
					throw new InvalidDataException ("Non-contiguous MIME section.");
				buffer.Write ((byte[]) reader[1]);
				expected = reader.GetInt64 (2);
			}
			if (buffer.Length != expected)
				throw new InvalidDataException ("MIME section is not complete.");
			return buffer.ToArray ();
		}

		static void CheckMultipartState (SqliteConnection db, long owner, int ready, bool render, bool files, bool original)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT texts,ready,render,files,original FROM availability WHERE owner=$owner";
			cmd.Parameters.AddWithValue ("$owner", owner);
			using var reader = cmd.ExecuteReader ();

			Assert.That (reader.Read (), Is.True);
			Assert.That ((reader.GetInt32 (0), reader.GetInt32 (1), reader.GetBoolean (2), reader.GetBoolean (3), reader.GetBoolean (4)),
				Is.EqualTo ((2, ready, render, files, original)));
			if (Scalar (db, "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='facts'") != 0)
				CheckTotals (db);
		}

		static async Task ExerciseMultipartAsync (string path, MultipartPeer multipart, BaseRow row, int count, CancellationToken token)
		{
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var server = new Server (count, objectId: false) { Gmail = true, Multipart = multipart };

			multipart.Requests.Clear ();
			listener.Start ();
			for (int pass = 0; pass < 2; pass++) {
				multipart.Interrupt = false;
				var peer = server.ServeAsync (listener, token);

				try {
					using var client = new ImapClient ();
					using var db = OpenCandidate (path);

					await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
					await client.Inbox.OpenAsync (FolderAccess.ReadOnly, token);
					if (pass == 0) {
						RegisterMultipart (db, row, token);
						await FetchPrefixAsync (db, client.Inbox, row, "1.1", 1024, token);
						multipart.Interrupt = true;
						Assert.ThrowsAsync<ImapProtocolException> (async () => await FetchPrefixAsync (db, client.Inbox, row, "1.1", 1024, token));
					} else {
						long owner = Scalar (db, $"SELECT owner FROM targets WHERE folder=0 AND uid={row.Uid}");

						await ResumeMultipartAsync (db, client.Inbox, row, owner, multipart, token);
						await client.DisconnectAsync (true, token);
					}
				} finally {
					await peer;
				}
			}

			using var offline = OpenCandidate (path);
			long saved = Scalar (offline, $"SELECT owner FROM targets WHERE folder=0 AND uid={row.Uid}");
			var raw = ReadCompletePart (offline, saved, string.Empty);
			using var stream = new MemoryStream (raw);
			using var message = MimeMessage.Load (stream, token);
			using var decoded = new MemoryStream ();

			Assert.That (raw.AsSpan ().SequenceEqual (Encoding.ASCII.GetBytes (multipart.Original)), Is.True);
			Assert.That (VisibleAttachments.BodyText (message, token).Count (), Is.EqualTo (2));
			var attachment = (MimePart) VisibleAttachments.Enumerate (message, token).Single ().Part;

			attachment.Content!.DecodeTo (decoded, token);
			var body = ReadCompletePart (offline, saved, "2");
			var bytes = Convert.FromBase64String (Encoding.ASCII.GetString (body));

			Assert.That (bytes.Length, Is.EqualTo (2 * 1024 * 1024));
			Assert.That (bytes.AsSpan ().SequenceEqual (decoded.ToArray ()), Is.True);
		}

		static async Task ResumeMultipartAsync (SqliteConnection db, IMailFolder inbox, BaseRow row, long owner, MultipartPeer peer, CancellationToken token)
		{
			using var invalid = db.CreateCommand ();

			CheckMultipartState (db, owner, 0, false, false, false);
			Assert.Throws<InvalidDataException> (() => ReadCompletePart (db, owner, "1.1"));
			Assert.ThrowsAsync<InvalidOperationException> (async () => await FetchPrefixAsync (db, inbox, row with { Key = Guid.NewGuid () }, "1.1", 1024, token));
			invalid.CommandText = "INSERT INTO chunks SELECT id,$start,X'01' FROM parts WHERE owner=$owner AND section='1.1'";
			invalid.Parameters.AddWithValue ("$owner", owner);
			var start = invalid.Parameters.Add ("$start", SqliteType.Integer);

			foreach (int position in new[] { 1023, 1025 }) {
				start.Value = position;
				var error = Assert.Throws<SqliteException> (() => invalid.ExecuteNonQuery ());

				Assert.That (error?.SqliteErrorCode, Is.EqualTo (19));
			}

			await FetchPrefixAsync (db, inbox, row, "1.1", int.MaxValue, token);
			Assert.That (peer.Requests.Select (request => request.Offset), Is.EqualTo (new[] { 0, 1024, 1024 }));
			Assert.That (Encoding.ASCII.GetString (ReadCompletePart (db, owner, "1.1")), Is.EqualTo (peer.Sections["1.1"]));
			CheckMultipartState (db, owner, 1, false, false, false);

			await FetchPrefixAsync (db, inbox, row, "1.2.2", int.MaxValue, token);
			CheckMultipartState (db, owner, 2, false, false, false);
			await FetchPrefixAsync (db, inbox, row, "1.2.1", int.MaxValue, token);
			CheckMultipartState (db, owner, 2, true, false, false);
			Assert.That (peer.Requests.Any (request => request.Section is "" or "2"), Is.False);
			long retained = Scalar (db, $"SELECT bytes FROM availability WHERE owner={owner}");

			foreach (string section in new[] { "1.2.1", "1.2.2" })
				Assert.That (Encoding.ASCII.GetString (ReadCompletePart (db, owner, section)), Is.EqualTo (peer.Sections[section]));
			TestContext.Progress.WriteLine ($"Text + related: {peer.Requests.Count} requests including interruption, {retained} retained bytes, original {peer.Original.Length}");

			await FetchPrefixAsync (db, inbox, row, "2", int.MaxValue, token);
			CheckMultipartState (db, owner, 2, true, true, false);
			long image = Scalar (db, $"SELECT id FROM parts WHERE owner={owner} AND section='1.2.1'");

			Assert.That (EvictUnwanted (db, image), Is.EqualTo (1));
			CheckMultipartState (db, owner, 2, false, true, false);
			await FetchPrefixAsync (db, inbox, row, string.Empty, 4096, token);
			Assert.Throws<InvalidDataException> (() => ReadCompletePart (db, owner, string.Empty));
			CheckMultipartState (db, owner, 2, false, true, false);
			await FetchPrefixAsync (db, inbox, row, string.Empty, int.MaxValue, token);
			CheckMultipartState (db, owner, 2, false, true, true);
		}
	}
}
