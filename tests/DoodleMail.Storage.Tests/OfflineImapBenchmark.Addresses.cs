// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests
{
	public partial class OfflineImapBenchmark
	{
		const int AddressExampleCount = 8;
		readonly record struct AddressRows (SortRow LocalPart, SortRow FullAddress, SortRow Display);

		/// <summary>
		/// Compares three alternative From/To projections over the same 250,000 parsed IMAP envelopes.
		/// </summary>
		/// <remarks>
		/// One fixed Inbox generation, no OBJECTID. The loopback fetch includes parsing and extracting
		/// all three alternatives. Each timed database stores and indexes only one of them.
		/// </remarks>
		[Test, Explicit ("Measures local address sorting without SORT=DISPLAY for #67.")]
		public Task CandidateAddressSorts ()
		{
			return CompareAddressSortsAsync (250000);
		}

		/// <summary>
		/// Checks address sort keys, native and fallback orders, coverage and index reads on small fixtures.
		/// </summary>
		[Test, Explicit ("Checks the address comparison without estimating performance.")]
		public Task SmokeAddressSorts ()
		{
			return CompareAddressSortsAsync (2000);
		}

		static string DisplayKey (InternetAddressList addresses)
		{
			// RFC 5957 uses the first address structure, not every mailbox inside a group.
			if (addresses.Count == 0)
				return string.Empty;

			var first = addresses[0];

			if (!string.IsNullOrEmpty (first.Name))
				return first.Name;

			return first is MailboxAddress mailbox ? mailbox.Address : string.Empty;
		}

		static AddressRows CaptureAddresses (IMessageSummary summary)
		{
			var envelope = summary.Envelope ?? throw new InvalidDataException ("Missing address sort envelope.");
			var local = new SortRow (Guid.NewGuid (), 0, summary.UniqueId.Id, 0, SortText (summary, MailSortField.From),
				SortText (summary, MailSortField.To), SortText (summary, MailSortField.Subject));
			var full = local with {
				From = envelope.From.Mailboxes.FirstOrDefault ()?.Address ?? string.Empty,
				To = envelope.To.Mailboxes.FirstOrDefault ()?.Address ?? string.Empty
			};
			var display = local with { From = DisplayKey (envelope.From), To = DisplayKey (envelope.To) };

			return new AddressRows (local, full, display);
		}

		static async Task FetchAddressKeysAsync (IMailFolder inbox, UniqueId[] missing, Dictionary<UniqueId, AddressRows> cache, CancellationToken token)
		{
			foreach (var batch in missing.Chunk (256)) {
				var summaries = await inbox.FetchAsync (batch, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope, token);

				if (!summaries.Select (row => row.UniqueId).SequenceEqual (batch))
					throw new InvalidDataException ("Incomplete or unexpected address sort batch.");

				foreach (var row in summaries)
					cache.Add (row.UniqueId, CaptureAddresses (row));
			}
		}

		// A complete local projection wins. For this fixed, unfiltered Inbox never substitute
		// SORT FROM/TO or combine a server order with a differently collated local order.
		static async Task<IList<UniqueId>?> PrepareDisplayOrderAsync (ImapClient client, UniqueId[] inventory,
			Dictionary<UniqueId, AddressRows> cache, OrderBy order, bool compatibleCollation, CancellationToken token)
		{
			var missing = inventory.Where (uid => !cache.ContainsKey (uid)).ToArray ();

			if (missing.Length == 0)
				return null;

			if (compatibleCollation && client.Capabilities.Contains (ImapCapability.Sort) && client.Capabilities.Contains (ImapCapability.SortDisplay))
				return await client.Inbox.SortAsync (SearchQuery.All, [order], token);

			await FetchAddressKeysAsync (client.Inbox, missing, cache, token);
			return null;
		}

		static async Task CompareAddressSortsAsync (int count)
		{
			using var stop = new CancellationTokenSource (TimeSpan.FromHours (1));
			var token = stop.Token;
			var display = new AddressPeer (" SORT SORT=DISPLAY");
			var native = await ReadAddressesAsync (AddressExampleCount, display, true, token);

			Assert.That (native, Is.Empty);
			Assert.That (display.Sorts, Is.EqualTo (4));
			Assert.That (display.Fetches, Is.Zero);

			foreach (var (capabilities, compatible) in new[] { (string.Empty, true), (" SORT", true), (" SORT SORT=DISPLAY", false) }) {
				var local = await ReadAddressesAsync (AddressExampleCount, new AddressPeer (capabilities), compatible, token);

				Assert.That (local, Has.Length.EqualTo (AddressExampleCount));
				Assert.That (local[4].Display.From, Is.EqualTo ("\u00c9lodie"));
				Assert.That (local[4].Display.To, Is.EqualTo ("Team"));
				Assert.That (local[3].Display.From, Is.EqualTo ("bob@other.test"));
				Assert.That (local.Take (4).Select (row => row.LocalPart.From).Distinct (), Is.EqualTo (new[] { "bob" }));
				Assert.That (local.Take (4).Select (row => row.FullAddress.From).Distinct (), Is.EqualTo (new[] { "bob@example.test", "bob@other.test" }));
			}

			var captured = await ReadAddressesAsync (count, new AddressPeer (" SORT"), true, token);
			var fields = SortFields.Where (item => item.Field is MailSortField.From or MailSortField.To).ToArray ();
			(string Name, Func<AddressRows, SortRow> Select)[] trials = [
				("LocalPart", row => row.LocalPart), ("FullAddress", row => row.FullAddress), ("Display", row => row.Display)
			];
			var directory = Directory.CreateTempSubdirectory ("doodlemail-addresses-");

			try {
				int run = 0;

				foreach (var (name, select) in trials.Concat (trials.Reverse ())) {
					token.ThrowIfCancellationRequested ();
					var rows = captured.Select (select).ToArray ();
					var path = directory.CreateSubdirectory ($"{++run}-{name}").FullName;
					using var meter = new WalMeter (path);

					TestContext.Progress.WriteLine ($"{name}: {count} messages, WAL/FULL, " +
						$"distinct From={rows.Select (row => row.From).Distinct (StringComparer.OrdinalIgnoreCase).Count ()}, " +
						$"To={rows.Select (row => row.To).Distinct (StringComparer.OrdinalIgnoreCase).Count ()}");
					using (var db = OpenMaintenance (path))
						MeasureProjection (db, meter, rows, rows, fields);
					await ReportIndexSizesAsync (path);
				}
			} finally {
				directory.Delete (true);
			}
		}

		static async Task<AddressRows[]> ReadAddressesAsync (int count, AddressPeer addresses, bool compatibleCollation, CancellationToken token)
		{
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var server = new Server (count, objectId: false) { Addresses = addresses };
			var cache = new Dictionary<UniqueId, AddressRows> (count);

			listener.Start ();
			var peer = server.ServeAsync (listener, token);

			try {
				using var client = new ImapClient ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
				await client.Inbox.OpenAsync (FolderAccess.ReadOnly, token);
				var inventory = (await client.Inbox.SearchAsync (SearchQuery.All, token)).ToArray ();

				Assert.That (client.Inbox.UidValidity, Is.EqualTo (Validity));
				Assert.That (inventory, Has.Length.EqualTo (count));
				if (count == AddressExampleCount) {
					await CheckDisplayOrdersAsync (client, inventory, cache, compatibleCollation, token);
				} else {
					var seed = inventory[..(count * 99 / 100)];
					var timer = Stopwatch.StartNew ();

					await FetchAddressKeysAsync (client.Inbox, seed, cache, token);
					TestContext.Progress.WriteLine ($"Seed {cache.Count} envelopes: {addresses.Fetches} FETCH, {timer.Elapsed.TotalMilliseconds:F2} ms");
					Assert.That (cache, Has.Count.EqualTo (seed.Length));

					int before = addresses.Fetches;

					timer.Restart ();
					await PrepareDisplayOrderAsync (client, inventory, cache, OrderBy.DisplayFrom, compatibleCollation, token);
					TestContext.Progress.WriteLine ($"Fill {count - seed.Length} gaps: {addresses.Fetches - before} FETCH, {timer.Elapsed.TotalMilliseconds:F2} ms");
					Assert.That (cache, Has.Count.EqualTo (count));

					before = addresses.Fetches;
					await PrepareDisplayOrderAsync (client, inventory, cache, OrderBy.ReverseDisplayTo, compatibleCollation, token);
					Assert.That (addresses.Fetches, Is.EqualTo (before));
				}

				await client.DisconnectAsync (true, token);
				if (cache.Count == 0)
					return [];

				Assert.That (addresses.Sorts, Is.Zero);
				Assert.That (addresses.Envelopes, Is.EqualTo (count));
				return inventory.Select (uid => cache[uid]).ToArray ();
			} finally {
				await peer;
			}
		}

		static async Task CheckDisplayOrdersAsync (ImapClient client, UniqueId[] inventory, Dictionary<UniqueId, AddressRows> cache,
			bool compatibleCollation, CancellationToken token)
		{
			(OrderBy Order, MailSortField Field, bool Descending, uint[] Expected)[] cases = [
				(OrderBy.DisplayFrom, MailSortField.From, false, [7, 8, 1, 3, 4, 2, 5, 6]),
				(OrderBy.ReverseDisplayFrom, MailSortField.From, true, [5, 6, 2, 4, 3, 1, 8, 7]),
				(OrderBy.DisplayTo, MailSortField.To, false, [2, 1, 3, 8, 4, 7, 5, 6]),
				(OrderBy.ReverseDisplayTo, MailSortField.To, true, [6, 5, 7, 4, 8, 1, 3, 2])
			];

			foreach (var (order, field, descending, expected) in cases) {
				var native = await PrepareDisplayOrderAsync (client, inventory, cache, order, compatibleCollation, token);

				if (native != null) {
					Assert.That (native.Select (uid => uid.Id), Is.EqualTo (expected));
				} else {
					var rows = inventory.Select (uid => cache[uid].Display).ToArray ();
					var ordered = ExpectedOrder (rows, field, descending);

					Assert.That (ordered, Is.EqualTo (expected.Select (uid => rows[uid - 1].Member)));
				}
			}
		}

		sealed class AddressPeer
		{
			internal readonly string Capabilities;
			internal int Fetches, Envelopes, Sorts;

			/// <summary>
			/// Selects the SORT capabilities for an immutable synthetic Inbox.
			/// </summary>
			internal AddressPeer (string capabilities)
			{
				Capabilities = capabilities;
			}

			/// <summary>
			/// Returns the independent display orders for the eight-message protocol fixture.
			/// </summary>
			internal void Sort (StringBuilder response, string command)
			{
				if (!Capabilities.Contains ("SORT=DISPLAY", StringComparison.Ordinal))
					throw new InvalidDataException ($"Unexpected server sort: {command}");

				Sorts++;
				response.Append ("* SORT ").Append (command switch {
					"UID SORT (DISPLAYFROM) US-ASCII ALL" => "7 8 1 3 4 2 5 6",
					"UID SORT (REVERSE DISPLAYFROM) US-ASCII ALL" => "5 6 2 4 3 1 8 7",
					"UID SORT (DISPLAYTO) US-ASCII ALL" => "2 1 3 8 4 7 5 6",
					"UID SORT (REVERSE DISPLAYTO) US-ASCII ALL" => "6 5 7 4 8 1 3 2",
					_ => throw new InvalidDataException ($"Unexpected address sort: {command}")
				}).Append ("\r\n");
			}

			/// <summary>
			/// Supplies the same wire-format address structures for envelope-only and full replica fetches.
			/// </summary>
			internal static (string From, string To) Addresses (uint id)
			{
				const string encoded = "=?utf-8?Q?=C3=89lodie?=";
				const string bob = "NIL \"bob\" \"example.test\"";

				switch (id) {
				case 1:
					return ($"((\"Bob Smith\" {bob}))", "((\"Alice\" NIL \"z\" \"example.test\")(\"Aaron\" NIL \"a\" \"example.test\"))");
				case 2:
					return ($"((\"Smith, Bob\" {bob}))", "NIL");
				case 3:
					return ($"((NIL {bob}))", "((\"ALICE\" NIL \"a\" \"example.test\"))");
				case 4:
					return ("((\"\" NIL \"bob\" \"other.test\"))", "((NIL NIL \"editor\" \"example.test\"))");
				case 5:
					return ($"((\"{encoded}\" NIL \"a\" \"example.test\"))", "((NIL NIL \"Team\" NIL)(\"Aaron\" NIL \"a\" \"example.test\")(NIL NIL NIL NIL))");
				case 6:
					return ("((\"=?utf-8?Q?=C3=A9LODIE?=\" NIL \"z\" \"example.test\"))", $"((\"{encoded}\" NIL \"z\" \"example.test\"))");
				case 7:
					return ("NIL", "((NIL NIL \"editor\" \"other.test\"))");
				case 8:
					return ("((\"Alice\" NIL \"z\" \"example.test\"))", $"((\"\" {bob}))");
				}

				string domain = id % 7 == 0 ? "other.test" : "example.test";
				string author = (id % 10) switch {
					0 => "NIL",
					1 => $"\"{encoded}\"",
					2 => $"\"{id % 701}, Author\"",
					_ => $"\"Author {id % 701}\""
				};
				string recipient = id % 5 == 0 ? "NIL" : $"\"Team {id % 23}\"";
				string to = id % 101 == 0 ? "NIL" : id % 3 == 0 ? "((\"Reader\" NIL \"reader\" \"example.test\"))" :
					$"(({recipient} NIL \"team{id % 997}\" \"{domain}\")(\"Reader\" NIL \"reader\" \"example.test\"))";

				return ($"(({author} NIL \"user{id % 701}\" \"{domain}\"))", to);
			}

			/// <summary>
			/// Serves only requested envelopes. This fixture has no holes, so sequence numbers equal UIDs.
			/// </summary>
			internal void Fetch (StringBuilder response, UniqueIdSet ids, string items)
			{
				if (items != "(UID ENVELOPE)")
					throw new InvalidDataException ($"Unexpected address sort fields: {items}");

				Fetches++;
				foreach (var uid in ids) {
					var (from, to) = Addresses (uid.Id);

					Envelopes++;
					response.Append ($"* {uid.Id} FETCH (UID {uid.Id} ENVELOPE (NIL \"Message {uid.Id}\" {from} NIL NIL {to} NIL NIL NIL \"<m{uid.Id}@example.test>\"))\r\n");
				}
			}
		}
	}
}
