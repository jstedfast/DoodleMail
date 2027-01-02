// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Imap;

namespace DoodleMail.Storage
{
	/// <summary>
	/// Creates IMAP folders that preserve the server's BODY origin for verified offline downloads.
	/// </summary>
	/// <remarks>
	/// The caller owns the connection and serializes folder work. Ordinary IMAP inventory and
	/// replay also work with a standard ImapClient; GetStreamAsync alone does not expose the
	/// returned range offset needed to validate a resumed transfer.
	/// </remarks>
	public sealed class ReplicaImapClient : ImapClient
	{
		/// <summary>
		/// Gets the maximum number of payload octets committed per verified BODY request.
		/// The final request probes one additional octet to verify the declared length.
		/// </summary>
		public static int MaximumRangeSize => 256 * 1024;

		/// <summary>
		/// Creates a folder that can verify partial BODY responses before publishing bytes.
		/// </summary>
		/// <param name="args">The mailbox binding supplied by MailKit.</param>
		/// <returns>A folder owned by this connection.</returns>
		protected override ImapFolder CreateImapFolder (ImapFolderConstructorArgs args)
		{
			return new ReplicaFolder (args);
		}

		internal sealed class ReplicaFolder : ImapFolder
		{
			sealed class RangeStream : MemoryStream
			{
				internal readonly long Offset;

				/// <summary>
				/// Retains the origin from the actual FETCH response, independent of UID item ordering.
				/// </summary>
				internal RangeStream (long offset, int length) : base (length)
				{
					Offset = offset;
				}
			}

			/// <summary>
			/// Binds a download-capable mailbox to the client's IMAP engine.
			/// </summary>
			internal ReplicaFolder (ImapFolderConstructorArgs args) : base (args)
			{
			}

			/// <summary>
			/// Captures the wire offset on bounded literals, leaving large foreground reads to MailKit.
			/// </summary>
			protected override Stream CreateStream (UniqueId? uid, string section, long offset, long length)
			{
				return length <= MaximumRangeSize + 1 ? new RangeStream (offset, (int) length) : base.CreateStream (uid, section, offset, length);
			}

			/// <summary>
			/// Fetches one transfer-encoded range without marking the message seen. MailKit matches
			/// UID and section; the returned stream must also match the requested origin and length.
			/// </summary>
			internal async Task<byte[]> FetchRangeAsync (UniqueId uid, ImapMimeSection part, int limit, CancellationToken cancellationToken)
			{
				long remaining = part.Expected - part.Available;
				long count = Math.Min (remaining, Math.Min (MaximumRangeSize, limit));
				// Probe one octet past the declared end, including for a zero-length section.
				long request = remaining == count ? count + 1 : count;
				using var stream = await GetStreamAsync (uid, part.Section, part.Available, request, cancellationToken).ConfigureAwait (false);

				if (stream is not RangeStream range || range.Offset != part.Available || range.Length != count)
					throw new InvalidDataException ("The server returned a different IMAP section range or size.");

				return range.ToArray ();
			}
		}
	}
}
