// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.CompilerServices;
using MailKit;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Selects arrivals for background IMAP downloads. Values are persisted in the account replica.
	/// </summary>
	public enum ImapDownloadWindow
	{
		/// <summary>
		/// Download only on an explicit request.
		/// </summary>
		OnDemand = 0,

		/// <summary>
		/// Include the last seven days.
		/// </summary>
		SevenDays = 7,

		/// <summary>
		/// Include the last thirty days.
		/// </summary>
		ThirtyDays = 30,

		/// <summary>
		/// Include the last ninety days.
		/// </summary>
		NinetyDays = 90,

		/// <summary>
		/// Include arrivals since the same UTC date and time one year earlier.
		/// </summary>
		OneYear = 365,

		/// <summary>
		/// Include every arrival in the mailbox.
		/// </summary>
		All = -1
	}

	/// <summary>
	/// Selects which representation to fetch automatically, independently of attachment sections.
	/// </summary>
	public enum ImapDownloadLevel
	{
		/// <summary>
		/// Download all eligible body text alternatives.
		/// </summary>
		Text = 0,

		/// <summary>
		/// Download body text and embedded related resources, never external URLs.
		/// </summary>
		TextAndRelated = 1,

		/// <summary>
		/// Download the exact message, including any enclosed attachments, instead of separate body sections.
		/// </summary>
		Original = 2
	}

	/// <summary>
	/// Describes future downloads, not the bytes currently held in the account.
	/// </summary>
	/// <param name="Window">Rolling window based on the occurrence's INTERNALDATE.</param>
	/// <param name="Level">Body sections or the byte-exact original.</param>
	/// <param name="IncludeAttachments">Whether to also download individually addressable attachment sections.</param>
	public sealed record ImapDownloadPolicy (ImapDownloadWindow Window, ImapDownloadLevel Level = ImapDownloadLevel.Text,
		bool IncludeAttachments = false);

	/// <summary>
	/// Identifies a committed background transfer and the resulting section coverage.
	/// </summary>
	/// <param name="MessageKey">Logical owner of the bytes.</param>
	/// <param name="MembershipKey">Live occurrence used to fetch this range.</param>
	/// <param name="Section">Durable prefix after this request.</param>
	public sealed record ImapDownloadProgress (Guid MessageKey, Guid MembershipKey, ImapMimeSection Section);

	public sealed partial class OfflineMailStore
	{
		// Use the same placement predicate for planning, range publication and retention.
		static readonly string WantsSection = $"""
			f.days<>{(int) ImapDownloadWindow.OnDemand} AND (f.days={(int) ImapDownloadWindow.All} OR p.received>=CASE WHEN f.days={(int) ImapDownloadWindow.OneYear}
				THEN $year ELSE $now-f.days*{TimeSpan.TicksPerDay} END)
			AND ((s.kind={(int) ImapSectionKind.BodyText} AND f.level IN ({(int) ImapDownloadLevel.Text},{(int) ImapDownloadLevel.TextAndRelated}))
				OR (s.kind={(int) ImapSectionKind.RelatedResource} AND f.level={(int) ImapDownloadLevel.TextAndRelated})
				OR (s.kind={(int) ImapSectionKind.Original} AND f.level={(int) ImapDownloadLevel.Original})
				OR (s.kind={(int) ImapSectionKind.Attachment} AND f.attachments))
			""";

		static void BindWindow (SqliteCommand cmd, DateTimeOffset asOf)
		{
			var utc = asOf.UtcDateTime;

			cmd.Parameters.AddWithValue ("$now", utc.Ticks);
			cmd.Parameters.AddWithValue ("$year", utc.Year == 1 ? 0 : utc.AddYears (-1).Ticks);
		}

		/// <summary>
		/// Sets the account default or replaces a mailbox's entire download override.
		/// </summary>
		/// <remarks>
		/// Narrowing the window or switching to on-demand never removes cached bytes. Use
		/// <see cref="TrimImapContent"/> separately to reclaim eligible content.
		/// </remarks>
		/// <param name="policy">New policy, or null to restore inheritance or the account's on-demand default.</param>
		/// <param name="folderKey">Stable inventoried mailbox key, or null for the account default.</param>
		public void SetImapDownloadPolicy (ImapDownloadPolicy? policy, Guid? folderKey = null)
		{
			if (folderKey == Guid.Empty)
				throw new ArgumentOutOfRangeException (nameof (folderKey));

			if (policy != null && (!Enum.IsDefined (policy.Window) || !Enum.IsDefined (policy.Level)))
				throw new ArgumentOutOfRangeException (nameof (policy));

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			if (folderKey.HasValue) {
				cmd.CommandText = """
					UPDATE imap_folders SET download_days=$days,download_level=$level,download_attachments=$attachments
					WHERE stable=$key AND EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation)
					""";
				cmd.Parameters.AddWithValue ("$key", folderKey.Value);
			} else {
				policy ??= new ImapDownloadPolicy (ImapDownloadWindow.OnDemand);
				cmd.CommandText = """
					UPDATE replica SET download_days=$days,download_level=$level,download_attachments=$attachments
					WHERE incarnation=$incarnation
					""";
			}

			cmd.Parameters.AddWithValue ("$incarnation", incarnation);
			cmd.Parameters.AddWithValue ("$days", policy == null ? DBNull.Value : (int) policy.Window);
			cmd.Parameters.AddWithValue ("$level", policy == null ? DBNull.Value : (int) policy.Level);
			cmd.Parameters.AddWithValue ("$attachments", policy == null ? DBNull.Value : policy.IncludeAttachments);

			if (cmd.ExecuteNonQuery () != 1)
				throw new InvalidOperationException ("The replica or download mailbox no longer exists.");
		}

		/// <summary>
		/// Reads the account default or an explicit folder override, without inspecting cached content.
		/// </summary>
		/// <param name="folderKey">Stable mailbox key, or null for the account.</param>
		/// <returns>The stored policy, or null when the mailbox inherits the account default.</returns>
		public ImapDownloadPolicy? ReadImapDownloadPolicy (Guid? folderKey = null)
		{
			if (folderKey == Guid.Empty)
				throw new ArgumentOutOfRangeException (nameof (folderKey));

			using var db = Open ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = folderKey.HasValue ? """
				SELECT download_days,download_level,download_attachments FROM imap_folders
				WHERE stable=$key AND EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation)
				""" : "SELECT download_days,download_level,download_attachments FROM replica WHERE incarnation=$incarnation";
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);

			if (folderKey.HasValue)
				cmd.Parameters.AddWithValue ("$key", folderKey.Value);

			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				throw new InvalidOperationException ("The replica or download mailbox no longer exists.");

			return reader.IsDBNull (0) ? null : new ImapDownloadPolicy ((ImapDownloadWindow) reader.GetInt32 (0),
				(ImapDownloadLevel) reader.GetInt32 (1), reader.GetBoolean (2));
		}

		readonly record struct DownloadTarget (long Uid, long Id, Guid Message, Guid Member, string Section);

		List<DownloadTarget> ReadDownloadBatch (SqliteConnection db, Guid key, IMailFolder folder, DateTimeOffset asOf, long before, long after,
			CancellationToken cancellationToken)
		{
			using var tx = db.BeginTransaction (deferred: true);
			using var cmd = Command (tx, """
				SELECT id FROM imap_folders WHERE stable=$key AND name=$name AND mailbox_id IS $mailbox
					AND validity=$validity AND complete AND EXISTS (SELECT 1 FROM replica WHERE incarnation=$incarnation)
				""");
			var targets = new List<DownloadTarget> ();

			cmd.Parameters.AddWithValue ("$key", key);
			cmd.Parameters.AddWithValue ("$name", folder.FullName);
			cmd.Parameters.AddWithValue ("$mailbox", (object?) folder.Id ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$validity", folder.UidValidity);
			cmd.Parameters.AddWithValue ("$incarnation", incarnation);

			if (!folder.IsOpen || cmd.ExecuteScalar () is not long mailbox)
				throw new InvalidOperationException ("Background downloads require a synchronized, selected mailbox.");

			cmd.CommandText = $"""
				SELECT p.uid,s.id,m.stable,p.stable,s.section FROM imap_download_folders f
				JOIN imap_members p ON p.folder=f.id AND p.validity=f.validity AND NOT p.retired
				JOIN messages m ON m.id=p.message JOIN mime_sections s ON s.message=p.message
				WHERE f.id=$folder AND p.uid<=$before AND (p.uid<$before OR s.id>$after) AND NOT s.complete
					AND {WantsSection}
				ORDER BY p.uid DESC,s.id LIMIT 128
				""";
			cmd.Parameters.Clear ();
			cmd.Parameters.AddWithValue ("$folder", mailbox);
			cmd.Parameters.AddWithValue ("$before", before);
			cmd.Parameters.AddWithValue ("$after", after);
			BindWindow (cmd, asOf);

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();
				targets.Add (new DownloadTarget (reader.GetInt64 (0), reader.GetInt64 (1), reader.GetGuid (2), reader.GetGuid (3), reader.GetString (4)));
			}

			return targets;
		}

		/// <summary>
		/// Fills missing sections selected by this folder's policy, yielding after each committed range.
		/// </summary>
		/// <remarks>
		/// The caller serializes access to the borrowed selection on a <see cref="ReplicaImapClient"/>.
		/// Each pass owns one SQLite connection, but no command or transaction spans a yield.
		/// Stop to service another folder; the next pass resumes durable prefixes, skips complete
		/// shared sections and reevaluates the current policy.
		/// A pass visits descending UIDs, not sequence numbers. Arrivals during a pass wait for the next pass.
		/// </remarks>
		/// <param name="authenticatedAccount">Account owning the authenticated connection.</param>
		/// <param name="folderKey">Stable key of the synchronized folder.</param>
		/// <param name="folder">Open mailbox, owned by the caller.</param>
		/// <param name="asOf">Common instant for the rolling arrival windows in this pass.</param>
		/// <param name="cancellationToken">Stops work without losing previously committed ranges.</param>
		/// <returns>The logical owner, transfer occurrence and coverage of each fetched range.</returns>
		public async IAsyncEnumerable<ImapDownloadProgress> PrefetchImapFolderAsync (Guid authenticatedAccount, Guid folderKey,
			IMailFolder folder, DateTimeOffset asOf, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			ArgumentOutOfRangeException.ThrowIfEqual (folderKey, Guid.Empty);
			ArgumentNullException.ThrowIfNull (folder);

			if (authenticatedAccount != accountId || folder is not ReplicaImapClient.ReplicaFolder selected || !selected.IsOpen)
				throw new InvalidOperationException ("Select a mailbox on this account's ReplicaImapClient.");

			cancellationToken.ThrowIfCancellationRequested ();

			// Avoid a last-connection WAL checkpoint between consecutive ranges.
			using var db = Open ();
			uint validity = selected.UidValidity;
			long before = long.MaxValue, after = 0;

			while (true) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (selected.UidValidity != validity)
					throw new InvalidOperationException ("The mailbox generation changed during background downloads.");

				var batch = ReadDownloadBatch (db, folderKey, selected, asOf, before, after, cancellationToken);

				if (batch.Count == 0)
					yield break;

				foreach (var target in batch) {
					before = target.Uid;
					after = target.Id;

					while (true) {
						var part = await DownloadRangeAsync (db, target.Member, selected, target.Section, int.MaxValue, asOf, cancellationToken).ConfigureAwait (false);

						if (part == null)
							break;

						yield return new ImapDownloadProgress (target.Message, target.Member, part);

						if (part.IsComplete)
							break;
					}
				}
			}
		}
	}
}
