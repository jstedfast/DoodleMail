// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MailKit;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ImapSortCacheTests
	{
		[TestCase (MailSortField.From)]
		[TestCase (MailSortField.To)]
		[TestCase (MailSortField.Subject)]
		[TestCase (MailSortField.Date)]
		[TestCase (MailSortField.Size)]
		public async Task OnlyMissingUidsAreFetchedAndReusedAfterReopen (MailSortField field)
		{
			var dir = Directory.CreateTempSubdirectory ("doodlemail-sort-");
			var folder = Guid.NewGuid ();
			var cached = Summary (1);
			var remote = Summary (2);
			UniqueId[] batch = [cached.UniqueId, remote.UniqueId];

			try {
				using (var cache = new ImapSortCache (dir.FullName, folder, 10)) {
					var values = await cache.ResolveAsync (batch, field, _ => [(cached, new HeaderSet ())], (uids, request) => {
						Assert.That (uids, Is.EqualTo (new[] { remote.UniqueId }));
						var expected = field == MailSortField.Date ? MessageSummaryItems.InternalDate :
							field == MailSortField.Size ? MessageSummaryItems.Size : MessageSummaryItems.Envelope;
						Assert.That (request.Items, Is.EqualTo (MessageSummaryItems.UniqueId | expected));
						return Task.FromResult<IList<IMessageSummary>> ([remote, Summary (3)]);
					}, default);
					Assert.That (values.Keys, Is.EquivalentTo (batch));
				}

				using var reopened = new ImapSortCache (dir.FullName, folder, 10);
				var next = field == MailSortField.From ? MailSortField.Subject : field;
				var saved = await reopened.ResolveAsync ([remote.UniqueId], next, _ => throw new AssertionException ("Unexpected summary read"),
					(_, _) => throw new AssertionException ("Unexpected FETCH"), default);
				Assert.That (saved[remote.UniqueId], Is.EqualTo (ImapSortCache.Value (remote, next)));

				using var changed = new ImapSortCache (dir.FullName, folder, 11);
				var result = await changed.ResolveAsync ([new UniqueId (11, 2)], next, _ => [], (_, _) => Task.FromResult<IList<IMessageSummary>> ([]), default);
				Assert.That (result, Is.Empty);
			} finally {
				dir.Delete (true);
			}
		}

		sealed class FetchSummary : MessageSummary
		{
			public FetchSummary (uint id, MessageSummaryItems fields) : base ((int) id)
			{
				UniqueId = new UniqueId (10, id);
				Fields = fields | MessageSummaryItems.UniqueId;
			}
		}

		static MessageSummary Summary (uint id) => new FetchSummary (id, MessageSummaryItems.Size | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate) {
			Size = 0, InternalDate = DateTimeOffset.UnixEpoch, Envelope = new Envelope { Subject = "Re: example" }
		};

		[Test]
		public async Task ImportanceOnlyFetchesUncheckedHeaderNames ()
		{
			var dir = Directory.CreateTempSubdirectory ("doodlemail-sort-");
			var known = Summary (1);
			var partial = Summary (2);
			var response = new FetchSummary (2, MessageSummaryItems.Headers);
			known.Headers = new HeaderList ();
			partial.Headers = new HeaderList { { "Priority", "low" } };
			response.Headers = new HeaderList ();

			try {
				using var cache = new ImapSortCache (dir.FullName, Guid.NewGuid (), 10);
				var values = await cache.ResolveAsync ([known.UniqueId, partial.UniqueId], MailSortField.Importance,
					_ => [(known, new HeaderSet (ImapSortCache.ImportanceHeaders)), (partial, new HeaderSet (["Importance", "Priority"]))],
					(uids, request) => {
						Assert.That (uids, Is.EqualTo (new[] { partial.UniqueId }));
						Assert.That (request.Headers, Is.EquivalentTo (new[] { "X-PRIORITY", "X-MSMAIL-PRIORITY" }).IgnoreCase);
						return Task.FromResult<IList<IMessageSummary>> ([response]);
					}, default);
				Assert.That (values[known.UniqueId].Number, Is.Zero);
				Assert.That (values[partial.UniqueId].Number, Is.EqualTo (-1));
			} finally {
				dir.Delete (true);
			}
		}
	}
}
