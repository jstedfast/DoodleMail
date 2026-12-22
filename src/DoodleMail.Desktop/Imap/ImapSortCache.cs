// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Retains immutable sort values fetched outside folder sync, without publishing partial message-list summaries.
	/// </summary>
	/// <remarks>
	/// Values persist in the account's supplemental SQLite database, keyed by folder, UIDVALIDITY, field and UID.
	/// Disposing the cache closes its own connection without discarding committed keys.
	/// </remarks>
	internal sealed class ImapSortCache : IDisposable
	{
		/// <summary>
		/// Priority headers in precedence order, including ones whose absence must be known.
		/// </summary>
		internal static readonly string[] ImportanceHeaders = ["Importance", "X-Priority", "X-MSMail-Priority", "Priority"];
		readonly SqliteConnection db;
		readonly string folder;
		readonly uint validity;

		/// <summary>
		/// Opens the account's supplemental sort cache for a single verified folder generation.
		/// </summary>
		/// <remarks>
		/// Opening removes stale values for this folder's other generations and leaves other folders untouched.
		/// Dispose the instance when the sort is complete.
		/// </remarks>
		/// <param name="directory">The account cache directory containing the supplemental database.</param>
		/// <param name="folder">The persistent offline folder key, not the mailbox name.</param>
		/// <param name="validity">The selected mailbox's verified UIDVALIDITY.</param>
		/// <exception cref="SqliteException">
		/// The database could not be opened, initialized or pruned.
		/// </exception>
		internal ImapSortCache (string directory, Guid folder, uint validity)
		{
			this.folder = folder.ToString ("N");
			this.validity = validity;

			db = new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = Path.Combine (directory, "sort.db"), Pooling = false
			}.ToString ());

			try {
				db.Open ();

				using var cmd = db.CreateCommand ();

				cmd.CommandText = """
					CREATE TABLE IF NOT EXISTS sort_values(folder TEXT,validity INTEGER,field INTEGER,uid INTEGER,number INTEGER,text TEXT,
						PRIMARY KEY(folder,validity,field,uid)) WITHOUT ROWID;
					DELETE FROM sort_values WHERE folder=$folder AND validity<>$validity
					""";
				BindFolder (cmd);

				cmd.ExecuteNonQuery ();
			} catch {
				db.Dispose ();
				throw;
			}
		}

		void BindFolder (SqliteCommand cmd)
		{
			cmd.Parameters.AddWithValue ("$folder", folder);
			cmd.Parameters.AddWithValue ("$validity", (long) validity);
		}

		/// <summary>
		/// Resolves one batch of server search hits from saved sort values and cached summaries before fetching any missing fields.
		/// </summary>
		/// <remarks>
		/// The caller checks UIDVALIDITY around network reads. Unsolicited FETCH responses are ignored.
		/// A cached empty value is a hit, including an importance header previously checked and found absent.
		/// Fetched groups commit independently, so cancellation preserves groups already saved.
		/// </remarks>
		/// <param name="batch">The matching UIDs in this cache's mailbox generation.</param>
		/// <param name="field">The primary sort field to resolve.</param>
		/// <param name="read">Reads offline summaries and identifies headers already fetched, including absent ones.</param>
		/// <param name="fetch">Requests missing fields for a group of UIDs on the caller's connection.</param>
		/// <param name="token">Cancels processing of cached and returned rows.</param>
		/// <returns>Resolved numeric or text keys by UID. UIDs absent from the server response may remain unresolved.</returns>
		/// <exception cref="MailKit.Net.Imap.ImapProtocolException">
		/// A returned summary for a requested UID lacks the required sort field.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested field has no supported sort key or fetch request.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Sort key resolution was canceled.
		/// </exception>
		internal async Task<Dictionary<UniqueId, (long Number, string? Text)>> ResolveAsync (UniqueId[] batch, MailSortField field,
			Func<UniqueId[], IEnumerable<(IMessageSummary Summary, HeaderSet FetchedHeaders)>> read,
			Func<UniqueId[], FetchRequest, Task<IList<IMessageSummary>>> fetch, CancellationToken token)
		{
			var values = new Dictionary<UniqueId, (long Number, string? Text)> ();
			using var cmd = db.CreateCommand ();

			BindFolder (cmd);

			cmd.Parameters.AddWithValue ("$field", (int) field);
			cmd.CommandText = $"SELECT uid,number,text FROM sort_values WHERE folder=$folder AND validity=$validity AND field=$field AND uid IN ({string.Join (",", batch.Select (u => u.Id))})";

			using (var reader = cmd.ExecuteReader ()) {
				while (reader.Read ())
					values.Add (new UniqueId (validity, (uint) reader.GetInt64 (0)), (reader.GetInt64 (1), reader.IsDBNull (2) ? null : reader.GetString (2)));
			}

			var missing = batch.Where (uid => !values.ContainsKey (uid)).ToArray ();

			if (missing.Length == 0)
				return values;

			var cached = read (missing).ToDictionary (row => row.Summary.UniqueId);
			var groups = new Dictionary<int, List<UniqueId>> ();

			foreach (var uid in missing) {
				token.ThrowIfCancellationRequested ();

				cached.TryGetValue (uid, out var row);

				var summary = row.Summary;
				int mask = 0;

				if (field == MailSortField.Importance) {
					for (int i = 0; i < ImportanceHeaders.Length; i++) {
						if (row.FetchedHeaders?.Contains (ImportanceHeaders[i]) != true)
							mask |= 1 << i;
					}
				}

				if (summary != null && mask == 0 && Known (summary, field)) {
					values.Add (uid, Value (summary, field));
					continue;
				}

				if (!groups.TryGetValue (mask, out var group))
					groups.Add (mask, group = []);

				group.Add (uid);
			}

			foreach (var (mask, group) in groups) {
				var names = ImportanceHeaders.Where ((_, i) => (mask & 1 << i) != 0).ToArray ();
				var items = MessageSummaryItems.UniqueId | Items (field);
				var request = names.Length == 0 ? new FetchRequest (items) : new FetchRequest (MessageSummaryItems.UniqueId, names);
				var wanted = group.ToHashSet ();
				var summaries = await fetch (group.ToArray (), request).ConfigureAwait (false);
				using var transaction = db.BeginTransaction ();

				cmd.Transaction = transaction;
				cmd.CommandText = "INSERT OR REPLACE INTO sort_values VALUES ($folder,$validity,$field,$uid,$number,$text)";

				foreach (var summary in summaries) {
					token.ThrowIfCancellationRequested ();

					if (!wanted.Remove (summary.UniqueId))
						continue;

					if ((summary.Fields & items) != items || !Known (summary, field))
						throw new MailKit.Net.Imap.ImapProtocolException ("The server omitted a requested sort key.");

					var value = Value (summary, field);

					if (field == MailSortField.Importance && cached.TryGetValue (summary.UniqueId, out var partial)) {
						var headers = new HeaderList ();

						if (partial.Summary.Headers != null) {
							foreach (var header in partial.Summary.Headers)
								headers.Add (header);
						}

						foreach (var header in summary.Headers!)
							headers.Add (header);

						value = (MailImportance.Parse (headers), null);
					}

					values.Add (summary.UniqueId, value);
					Save (cmd, summary.UniqueId, field, value);

					if (Items (field) == MessageSummaryItems.Envelope) {
						foreach (var other in EnvelopeFields) {
							if (other != field)
								Save (cmd, summary.UniqueId, other, Value (summary, other));
						}
					}
				}

				transaction.Commit ();
			}

			return values;
		}

		static readonly MailSortField[] EnvelopeFields = [MailSortField.From, MailSortField.To, MailSortField.Subject];

		static MessageSummaryItems Items (MailSortField field)
		{
			return field switch {
				MailSortField.Date => MessageSummaryItems.InternalDate,
				MailSortField.Size => MessageSummaryItems.Size,
				MailSortField.Importance => MessageSummaryItems.Headers,
				MailSortField.From or MailSortField.To or MailSortField.Subject => MessageSummaryItems.Envelope,
				_ => throw new ArgumentOutOfRangeException (nameof (field))
			};
		}

		/// <summary>
		/// Checks whether the summary supplies the requested sort value.
		/// </summary>
		/// <remarks>
		/// For importance, callers must also verify which priority headers were requested.
		/// </remarks>
		internal static bool Known (IMessageSummary summary, MailSortField field)
		{
			return field switch {
				MailSortField.Date => summary.InternalDate.HasValue,
				MailSortField.Size => summary.Size.HasValue,
				MailSortField.Importance => summary.Headers != null,
				_ => summary.Envelope != null
			};
		}

		/// <summary>
		/// Extracts the same primary key used by the local summary indexes; the caller breaks ties by UID.
		/// </summary>
		/// <param name="summary">The message summary containing the selected field.</param>
		/// <param name="field">The field to compare, using the numeric UID for mailbox order.</param>
		/// <returns>A numeric key with null text, or a text key with a zero numeric component.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The field is not a supported message sort field.
		/// </exception>
		internal static (long Number, string? Text) Value (IMessageSummary summary, MailSortField field)
		{
			return field switch {
				MailSortField.Date => (summary.InternalDate?.UtcTicks ?? 0, null),
				MailSortField.Size => (summary.Size ?? 0, null),
				MailSortField.From => (0, summary.Envelope?.From.Mailboxes.FirstOrDefault ()?.LocalPart ?? string.Empty),
				MailSortField.To => (0, summary.Envelope?.To.Mailboxes.FirstOrDefault ()?.LocalPart ?? string.Empty),
				MailSortField.Subject => (0, summary.NormalizedSubject),
				MailSortField.Importance => (MailImportance.Parse (summary.Headers), null),
				MailSortField.Index => (summary.UniqueId.Id, null),
				_ => throw new ArgumentOutOfRangeException (nameof (field))
			};
		}

		static void Save (SqliteCommand cmd, UniqueId uid, MailSortField field, (long Number, string? Text) value)
		{
			cmd.Parameters["$field"].Value = (int) field;

			if (!cmd.Parameters.Contains ("$uid")) {
				cmd.Parameters.Add ("$uid", SqliteType.Integer);
				cmd.Parameters.Add ("$number", SqliteType.Integer);
				cmd.Parameters.Add ("$text", SqliteType.Text);
			}

			cmd.Parameters["$uid"].Value = (long) uid.Id;
			cmd.Parameters["$number"].Value = value.Number;
			cmd.Parameters["$text"].Value = (object?) value.Text ?? DBNull.Value;
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Closes the supplemental database without affecting the folder sync cache.
		/// </summary>
		public void Dispose ()
		{
			db.Dispose ();
		}
	}
}
