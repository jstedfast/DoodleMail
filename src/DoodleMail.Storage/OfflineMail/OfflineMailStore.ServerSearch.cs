// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;

namespace DoodleMail.Storage
{
	public sealed partial class OfflineMailStore
	{
		sealed class ServerMatches : FilterSearchQuery
		{
			internal readonly Guid Incarnation, Folder;
			internal readonly long Revision;
			internal readonly string Matches;
			internal readonly SearchQuery? Local;

			/// <summary>
			/// Records a complete server decision for one mailbox at a fixed replica revision.
			/// Literal text answers only fill gaps in the local substring evidence.
			/// </summary>
			internal ServerMatches (Guid incarnation, Guid folder, long revision, string uids, SearchQuery term) : base ("server")
			{
				Incarnation = incarnation;
				Folder = folder;
				Revision = revision;
				Matches = uids;
				Local = MailSearchPlan.CanCompleteImapText (term) ? term : null;
			}
		}

		/// <summary>
		/// Resolves native Gmail, fuzzy and literal body or header operands on a synchronized IMAP selection.
		/// </summary>
		/// <remarks>
		/// The caller owns and serializes the authenticated connection. Resolve folder and
		/// conversation conditions first. Only the individual live operands go on the wire;
		/// Boolean combinations, local patterns, attachment branches and queued flags remain
		/// in the replica. No transaction spans SEARCH. Interruption yields no partial plan.
		/// Use the result only for this folder at the same revision.
		/// </remarks>
		public async Task<MailSearchPlan> ResolveImapSearchAsync (Guid folderKey, IMailFolder folder, ImapCapabilities capabilities,
			SearchQuery? withAttachments, SearchQuery? withoutAttachments, DateTimeOffset reference, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (folder);
			ArgumentNullException.ThrowIfNull (capabilities);

			cancellationToken.ThrowIfCancellationRequested ();

			using var selection = new Selection (folder);
			var answers = new Dictionary<SearchQuery, SearchQuery> ();
			FolderVersion version;
			long revision;

			using (var db = Open ())
				(revision, version, _) = ReadCheckpoint (db, folderKey, folder, capabilities);

			if (version.Validity == 0 || version.UidNext != folder.UidNext?.Id)
				throw new InvalidOperationException ("Synchronize the selected mailbox before searching.");

			selection.Check (version.Validity, version.Count);

			foreach (var term in ServerTerms (withAttachments).Concat (ServerTerms (withoutAttachments)).Distinct ()) {
				if (term.Term == SearchTerm.Fuzzy && !capabilities.Contains (ImapCapability.FuzzySearch))
					throw new InvalidOperationException ("This search requires an online IMAP server advertising SEARCH=FUZZY.");

				if (term.Term == SearchTerm.GMailRaw && !capabilities.Contains (ImapCapability.GMailExt1))
					throw new InvalidOperationException ("This search requires an online Gmail folder.");

				var found = await folder.SearchAsync (term, cancellationToken).ConfigureAwait (false);

				selection.Check (version.Validity, version.Count);

				if (found.Count > version.Count || found.Any (uid => !uid.IsValid || uid.Validity != version.Validity))
					throw new InvalidDataException ("SEARCH returned UIDs outside the selected mailbox.");

				var uids = JsonSerializer.Serialize (found.Select (uid => (long) uid.Id).ToArray (), StorageJson.Default.Int64Array);
				using var db = Open ();
				using var cmd = db.CreateCommand ();

				cmd.CommandText = """
					SELECT count(*) FROM imap_members p JOIN imap_folders f ON f.id=p.folder AND p.validity=f.validity
					WHERE f.stable=$folder AND p.retired=0 AND p.uid IN (SELECT value FROM json_each($uids))
					""";
				cmd.Parameters.AddWithValue ("$folder", folderKey);
				cmd.Parameters.AddWithValue ("$uids", uids);

				if ((long) cmd.ExecuteScalar ()! != found.Count)
					throw new InvalidDataException ("SEARCH returned duplicate or unknown UIDs.");

				answers.Add (term, new ServerMatches (incarnation, folderKey, revision, uids, term));
			}

			cancellationToken.ThrowIfCancellationRequested ();

			selection.Check (version.Validity, version.Count);

			using (var db = Open ()) {
				if (version.UidNext != folder.UidNext?.Id || ReadCheckpoint (db, folderKey, folder, capabilities).Revision != revision)
					throw new InvalidOperationException ("The replica changed during IMAP search.");
			}

			var yes = BindAnswers (withAttachments, answers);
			var no = withAttachments == withoutAttachments ? yes : BindAnswers (withoutAttachments, answers);

			return MailSearchPlan.FromImapResults (yes, no, reference);
		}

		static IEnumerable<SearchQuery> ServerTerms (SearchQuery? query)
		{
			return query switch {
				{ Term: SearchTerm.Fuzzy or SearchTerm.GMailRaw } => [query],
				{ } when MailSearchPlan.CanCompleteImapText (query) => [query],
				BinarySearchQuery binary => ServerTerms (binary.Left).Concat (ServerTerms (binary.Right)),
				UnarySearchQuery { Term: SearchTerm.Not } not => ServerTerms (not.Operand),
				_ => []
			};
		}

		[return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull (nameof (query))]
		static SearchQuery? BindAnswers (SearchQuery? query, Dictionary<SearchQuery, SearchQuery> answers)
		{
			if (query == null)
				return null;

			if (answers.TryGetValue (query, out var answer))
				return answer;

			return query switch {
				BinarySearchQuery binary => new BinarySearchQuery (binary.Term, BindAnswers (binary.Left, answers), BindAnswers (binary.Right, answers)),
				UnarySearchQuery unary => new UnarySearchQuery (unary.Term, BindAnswers (unary.Operand, answers)),
				_ => query
			};
		}
	}
}
