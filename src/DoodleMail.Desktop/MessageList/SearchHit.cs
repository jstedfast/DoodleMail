// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Keeps a cross-folder result bound to the mailbox that supplied its membership.
	/// </summary>
	/// <remarks>
	/// Two local copies can have the same archive ID and UID. The display identity distinguishes
	/// them even then; only the original row and folder may be used for storage operations.
	/// </remarks>
	internal sealed class SearchHit : IFolderEntry, IMessageListItem, INotifyPropertyChanged
	{
		/// <summary>
		/// Creates a result from a single mailbox's summary, without reading its MIME content.
		/// </summary>
		internal SearchHit (Location folder, string path, IFolderEntry entry, MailSearchHighlights? highlights)
		{
			Folder = folder;
			Path = path;
			Entry = entry;
			Highlights = highlights;
		}

		/// <summary>
		/// Gets the terms shared by hits from this folder after resolving account and folder restrictions.
		/// </summary>
		internal MailSearchHighlights? Highlights { get; }

		/// <summary>
		/// Gets the unique display key within this result.
		/// </summary>
		internal Guid Key { get; } = Guid.NewGuid ();

		/// <summary>
		/// Identifies the same membership across cache, server and filter results, independently of its list position.
		/// </summary>
		internal (Location Folder, (Guid Id, long Uid) Key) Identity {
			get { return (Folder, ConversationRow.Key (Entry)); }
		}

		/// <summary>
		/// Gets the only folder in which the underlying UID is valid.
		/// </summary>
		internal Location Folder { get; }

		/// <summary>
		/// Gets the account and folder path shown with the match.
		/// </summary>
		internal string Path { get; }

		/// <summary>
		/// Retains only compact filter metadata when a progressive search reuses this membership.
		/// </summary>
		internal SearchRefinement.Row? Refinement { get; set; }

		/// <summary>
		/// Gets the archive or IMAP membership, including local flag changes.
		/// </summary>
		internal IFolderEntry Entry { get; private set; }

		/// <summary>
		/// Gets the subject of the matching message.
		/// </summary>
		public string Subject { get { return Entry.Subject; } }

		/// <summary>
		/// Gets the original sender for the list and its tooltip.
		/// </summary>
		public string Sender { get { return Entry.Sender; } }

		/// <summary>
		/// Gets the read state of this copy only.
		/// </summary>
		public bool Unread { get { return Entry.Unread; } }

		/// <summary>
		/// Gets the message's Internet Message-Id, not its storage key.
		/// </summary>
		public string? MessageId { get { return Entry.MessageId; } }

		/// <summary>
		/// Gets the cached threading references.
		/// </summary>
		public string[] ThreadReferences { get { return Entry.ThreadReferences; } }

		/// <summary>
		/// Gets the available preview without fetching a body.
		/// </summary>
		public string? Preview { get { return ((IMessageListItem) Entry).Preview; } }

		/// <summary>
		/// Gets the receipt time used to interleave folder results.
		/// </summary>
		public DateTimeOffset? Received { get { return ((IMessageListItem) Entry).Received; } }

		/// <summary>
		/// Notifies realized rows when this membership's flags change.
		/// </summary>
		public event PropertyChangedEventHandler? PropertyChanged;

		/// <summary>
		/// Reflects a committed flag change without replacing the selected display item.
		/// </summary>
		internal void UpdateFlags (bool? unread = null, bool? flagged = null, bool? answered = null)
		{
			if (Refinement is { } row) {
				Refinement = row with {
					Seen = !unread ?? row.Seen, Flagged = flagged ?? row.Flagged, Answered = answered ?? row.Answered
				};
			}

			if (Entry is ArchiveRow local) {
				Entry = local with { Unread = unread ?? local.Unread, Flagged = flagged ?? local.Flagged, Answered = answered ?? local.Answered };
			} else if (Entry is InboxRow remote) {
				remote.SetUnread (unread ?? remote.Unread);
				remote.Flagged = flagged ?? remote.Flagged;
				remote.Answered = answered ?? remote.Answered;
			}

			PropertyChanged?.Invoke (this, new PropertyChangedEventArgs (null));
		}

		/// <summary>
		/// Orders all matches together. Mailbox indexes have no shared meaning, so use receipt time instead.
		/// </summary>
		internal static SearchHit[] Sort (IEnumerable<SearchHit> hits, FolderQuery query)
		{
			var ordered = query.Field switch {
				MailSortField.From => hits.OrderBy (h => h.Sender, StringComparer.OrdinalIgnoreCase),
				MailSortField.To => hits.OrderBy (h => h.Entry is InboxRow r ? r.Headers.To : ((ArchiveRow) h.Entry).To, StringComparer.OrdinalIgnoreCase),
				MailSortField.Subject => hits.OrderBy (h => h.Subject, StringComparer.OrdinalIgnoreCase),
				MailSortField.Size => hits.OrderBy (h => h.Entry is InboxRow r ? r.Size : ((ArchiveRow) h.Entry).Size),
				MailSortField.Importance => hits.OrderBy (h => h.Entry is InboxRow r ? r.Importance : ((ArchiveRow) h.Entry).Importance),
				MailSortField.Index or MailSortField.Date => hits.OrderBy (h => h.Received),
				_ => throw new ArgumentOutOfRangeException (nameof (query))
			};

			return (query.Descending ? ordered.Reverse () : ordered).ToArray ();
		}
	}
}
