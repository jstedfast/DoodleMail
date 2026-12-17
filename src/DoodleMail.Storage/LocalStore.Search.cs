// SPDX-License-Identifier: GPL-3.0-only

using MailKit.Search;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Utils;

namespace DoodleMail.Storage {
	public sealed partial class LocalStore
	{
		/// <summary>
		/// Holds the indexed fields needed to evaluate a search before opening the message.
		/// </summary>
		/// <param name="Email">The archive-wide identifier of the immutable MIME file.</param>
		/// <param name="Subject">The decoded subject header.</param>
		/// <param name="Sender">The decoded From header.</param>
		/// <param name="ListIds">List-Id header values, empty if absent, or null if not yet indexed.</param>
		/// <param name="Unread">Whether this membership is unread.</param>
		/// <param name="Flagged">Whether this membership is flagged.</param>
		/// <param name="Size">The archived MIME file length in bytes.</param>
		/// <param name="InternalTicks">The archive's receipt instant in UTC ticks.</param>
		/// <param name="ReferenceTime">The reference time shared by all rows in the query.</param>
		readonly record struct SearchRow (Guid Email, string Subject, string Sender, string? ListIds, bool Unread, bool Flagged, long Size, long InternalTicks, DateTimeOffset ReferenceTime);

		static bool UsesMessageHeaders (SearchQuery? query)
		{
			return query switch {
				BinarySearchQuery binary => UsesMessageHeaders (binary.Left) || UsesMessageHeaders (binary.Right),
				UnarySearchQuery unary => UsesMessageHeaders (unary.Operand),
				_ => query?.Term is SearchTerm.ToContains or SearchTerm.CcContains or SearchTerm.BccContains or
					SearchTerm.SentOn or SearchTerm.SentSince or SearchTerm.SentBefore or SearchTerm.HeaderContains
			};
		}

		static bool MatchesDate (DateSearchQuery query, DateTime date)
		{
			return query.Term switch {
				SearchTerm.SentOn or SearchTerm.DeliveredOn => date == query.Date.Date,
				SearchTerm.SentBefore or SearchTerm.DeliveredBefore => date < query.Date.Date,
				SearchTerm.SentSince or SearchTerm.DeliveredAfter => date >= query.Date.Date,
				_ => throw new NotSupportedException ($"Unsupported local date term: {query.Term}.")
			};
		}

		// Null means the available metadata cannot decide this subtree yet.
		static bool? Matches (SearchQuery? query, SearchRow row, HeaderList? headers, MimeMessage? message, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			switch (query?.Term) {
			case null: return false;
			case SearchTerm.All: return true;
			case SearchTerm.Seen: return !row.Unread;
			case SearchTerm.NotSeen: return row.Unread;
			case SearchTerm.Flagged: return row.Flagged;
			case SearchTerm.NotFlagged: return !row.Flagged;
			case SearchTerm.LargerThan when query is NumericSearchQuery larger:
				return (ulong) row.Size > larger.Value;
			case SearchTerm.SmallerThan when query is NumericSearchQuery smaller:
				return (ulong) row.Size < smaller.Value;
			case SearchTerm.Older or SearchTerm.Younger when query is NumericSearchQuery age:
				return MailSearchPlan.MatchesAge (age, row.ReferenceTime, new DateTimeOffset (row.InternalTicks, TimeSpan.Zero));
			case SearchTerm.DeliveredOn or SearchTerm.DeliveredAfter or SearchTerm.DeliveredBefore when query is DateSearchQuery delivered:
				return MatchesDate (delivered, new DateTimeOffset (row.InternalTicks, TimeSpan.Zero).ToLocalTime ().Date);
			case SearchTerm.SentOn or SearchTerm.SentSince or SearchTerm.SentBefore when query is DateSearchQuery sent:
				if (headers == null)
					return null;

				return DateUtils.TryParse (headers[HeaderId.Date], out var date) && MatchesDate (sent, date.Date);
			case SearchTerm.And or SearchTerm.Or when query is BinarySearchQuery binary:
				var left = Matches (binary.Left, row, headers, message, cancellationToken);

				if (binary.Term == SearchTerm.And) {
					if (left == false)
						return false;

					return left & Matches (binary.Right, row, headers, message, cancellationToken);
				}

				if (left == true)
					return true;

				return left | Matches (binary.Right, row, headers, message, cancellationToken);
			case SearchTerm.Not when query is UnarySearchQuery unary:
				return !Matches (unary.Operand, row, headers, message, cancellationToken);
			case SearchTerm.SubjectContains when query is TextSearchQuery subject:
				return row.Subject.Contains (subject.Text, StringComparison.OrdinalIgnoreCase);
			case SearchTerm.FromContains when query is TextSearchQuery from:
				return row.Sender.Contains (from.Text, StringComparison.OrdinalIgnoreCase);
			case SearchTerm.HeaderContains when query is HeaderSearchQuery { Field: "List-Id" } list:
				return row.ListIds?.Contains (list.Value, StringComparison.OrdinalIgnoreCase);
			case SearchTerm.ToContains or SearchTerm.CcContains or SearchTerm.BccContains when query is TextSearchQuery recipient:
				var id = recipient.Term == SearchTerm.ToContains ? HeaderId.To :
					recipient.Term == SearchTerm.CcContains ? HeaderId.Cc : HeaderId.Bcc;

				return headers?.Any (header => header.Id == id && header.Value.Contains (recipient.Text, StringComparison.OrdinalIgnoreCase));
			case SearchTerm.BodyContains when query is TextSearchQuery body:
				return message == null ? null : BodyContains (message, body.Text, cancellationToken);
			default:
				throw new NotSupportedException ($"Unsupported local search term: {query.Term}.");
			}
		}

		static bool? MatchesWithoutBody (MailSearchPlan plan, SearchRow row, HeaderList? headers, CancellationToken cancellationToken)
		{
			var with = Matches (plan.WithAttachments, row, headers, null, cancellationToken);

			if (ReferenceEquals (plan.WithAttachments, plan.WithoutAttachments) || !with.HasValue)
				return with;

			var without = Matches (plan.WithoutAttachments, row, headers, null, cancellationToken);

			return with == without ? with : null;
		}

		static bool HasAttachments (MimeMessage message, CancellationToken cancellationToken)
		{
			foreach (var part in message.BodyParts) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (part.IsAttachment)
					return true;
			}

			return false;
		}

		bool MatchesPlan (MailSearchPlan plan, SearchRow row, bool usesHeaders, Dictionary<Guid, string> backfill, CancellationToken cancellationToken)
		{
			if (row.ListIds == null && backfill.TryGetValue (row.Email, out var cached))
				row = row with { ListIds = cached };

			if (MatchesWithoutBody (plan, row, null, cancellationToken) is bool result)
				return result;

			using var file = OpenMessage (row.Email);

			if (usesHeaders) {
				var headers = HeaderList.Load (file, cancellationToken);

				if (row.ListIds == null) {
					var listIds = ReadListIdHeaders (headers);

					backfill.Add (row.Email, listIds);
					row = row with { ListIds = listIds };
				}

				if (MatchesWithoutBody (plan, row, headers, cancellationToken) is bool headerResult)
					return headerResult;

				file.Position = 0;
			}

			using var message = MimeMessage.Load (file, MimeContentStorage.Source, cancellationToken);
			var query = ReferenceEquals (plan.WithAttachments, plan.WithoutAttachments) || HasAttachments (message, cancellationToken) ?
				plan.WithAttachments : plan.WithoutAttachments;

			return Matches (query, row, message.Headers, message, cancellationToken) == true;
		}

		static void SaveListIdHeaders (SqliteConnection db, Dictionary<Guid, string> backfill, CancellationToken cancellationToken)
		{
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();
			var id = cmd.Parameters.Add ("$id", SqliteType.Text);
			var lists = cmd.Parameters.Add ("$lists", SqliteType.Text);

			cmd.Transaction = transaction;
			cmd.CommandText = "UPDATE emails SET list_id_headers=$lists WHERE id=$id AND list_id_headers IS NULL";

			foreach (var pair in backfill) {
				cancellationToken.ThrowIfCancellationRequested ();
				id.Value = pair.Key.ToString ("N");
				lists.Value = pair.Value;
				cmd.ExecuteNonQuery ();
			}

			transaction.Commit ();
		}

		/// <summary>
		/// Evaluates a parsed search against memberships in archive sort order.
		/// </summary>
		/// <remarks>
		/// Indexed flags, sender, subject, List-Id, size and receipt time are checked before opening the MIME file.
		/// Legacy archives acquire the List-Id index for a message when a search first needs its headers.
		/// Received-date tests use the local day of receipt; sent-date tests use the day in the original
		/// Date header. A missing or invalid Date header cannot satisfy a sent-date test. Each MIME file
		/// stays open only during its evaluation. Neither flags nor MIME files are changed.
		/// </remarks>
		/// <param name="mailbox">The persistent mailbox ID.</param>
		/// <param name="plan">The attachment-dependent search predicates.</param>
		/// <param name="field">The primary sort key.</param>
		/// <param name="descending">True to return larger keys first.</param>
		/// <param name="filter">The required membership state.</param>
		/// <param name="cancellationToken">A token checked while scanning the folder and reading MIME data.</param>
		/// <returns>Matching folder-local UIDs at query time.</returns>
		/// <exception cref="InvalidOperationException">
		/// A remaining predicate requires server-defined fuzzy matching, which the archive cannot evaluate.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested; no partial UID array is returned.
		/// </exception>
		internal long[] GetResultUids (long mailbox, MailSearchPlan plan, MailSortField field, bool descending, FolderFilter filter, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if (plan.RequiresFuzzy)
				throw new InvalidOperationException ("The local archive does not support fuzzy search. Choose an IMAP account that supports SEARCH=FUZZY.");

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();
			var usesHeaders = UsesMessageHeaders (plan.WithAttachments) || UsesMessageHeaders (plan.WithoutAttachments);

			cmd.CommandText = "SELECT uid,id,subject,sender,unread,flagged,size,internal_ticks,list_id_headers FROM memberships JOIN emails ON email=id WHERE mailbox=$mailbox" +
				MembershipPredicate (filter) + OrderBy (db, mailbox, field, descending);
			cmd.Parameters.AddWithValue ("$mailbox", mailbox);

			var uids = new List<long> ();
			var backfill = new Dictionary<Guid, string> ();

			using (var reader = cmd.ExecuteReader ()) {
				while (reader.Read ()) {
					var row = new SearchRow (Guid.ParseExact (reader.GetString (1), "N"), reader.GetString (2), reader.GetString (3),
						reader.IsDBNull (8) ? null : reader.GetString (8), reader.GetBoolean (4), reader.GetBoolean (5),
						reader.GetInt64 (6), reader.GetInt64 (7), plan.ReferenceTime);

					if (MatchesPlan (plan, row, usesHeaders, backfill, cancellationToken))
						uids.Add (reader.GetInt64 (0));
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();

			if (backfill.Count != 0)
				SaveListIdHeaders (db, backfill, cancellationToken);

			return uids.ToArray ();
		}
	}
}
