// SPDX-License-Identifier: GPL-3.0-only

using System.Reflection;
using DoodleMail.Desktop;
using MailKit;
using MailKit.Search;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ImapFilingTests
	{
		public class FolderPeer : DispatchProxy
		{
			public readonly List<HeaderList> Stored = [];
			public readonly List<MimeMessage> Messages = [];
			public MessageFlags Flags;
			public MessageFlags ExpectedFlag = MessageFlags.Answered;
			public bool AcknowledgeAppend;
			public int Expunges;
			public uint Validity = 9;
			public UniqueId Original = new UniqueId (9, 21);
			public int Writes;

			protected override object? Invoke (MethodInfo? method, object?[]? args)
			{
				switch (method!.Name) {
				case nameof (IMailFolder.OpenAsync):
					return Task.FromResult ((FolderAccess) args![0]!);
				case "get_UidValidity":
					return Validity;
				case "get_PermanentFlags":
					return MessageFlags.Answered | MessageFlags.Deleted;
				case nameof (IMailFolder.FetchAsync):
					var ids = (IList<UniqueId>) args![0]!;
					return Task.FromResult<IList<IMessageSummary>> (Expunges == 0 && ids.Contains (Original)
						? [new MessageSummary (0) { UniqueId = Original, Flags = Flags }] : []);
				case nameof (IMailFolder.StoreAsync):
					Assert.That (args![0], Is.EqualTo (Original));
					var update = (IStoreFlagsRequest) args[1]!;
					Assert.That (update.Action, Is.EqualTo (StoreAction.Add));
					Assert.That (update.Flags, Is.EqualTo (ExpectedFlag));
					Flags |= update.Flags;
					Writes++;
					return Task.FromResult (true);
				case nameof (IMailFolder.SearchAsync):
					var query = (HeaderSearchQuery) (args![0] is BinarySearchQuery binary ? binary.Right : args[0]!);
					return Task.FromResult<IList<UniqueId>> (Stored.Select ((headers, index) => (headers, index))
						.Where (x => x.headers[query.Field]?.Contains (query.Value, StringComparison.OrdinalIgnoreCase) == true)
						.Select (x => new UniqueId ((uint) x.index + 1)).ToList ());
				case nameof (IMailFolder.GetHeadersAsync):
					return Task.FromResult (Stored[(int) ((UniqueId) args![0]!).Id - 1]);
				case nameof (IMailFolder.GetMessageAsync):
					using (var stream = new MemoryStream ()) {
						Messages[(int) ((UniqueId) args![0]!).Id - 1].WriteTo (stream);
						stream.Position = 0;
						return Task.FromResult (MimeMessage.Load (stream));
					}
				case nameof (IMailFolder.ExpungeAsync):
					Assert.That (args![0], Is.EqualTo (new[] { Original }));
					Expunges++;
					return Task.CompletedTask;
				case nameof (IMailFolder.AppendAsync):
					var request = (IAppendRequest) args![0]!;
					Flags = request.Flags;
					Stored.Add (request.Message.Headers);
					Messages.Add (request.Message);
					if (AcknowledgeAppend)
						return Task.FromResult<UniqueId?> (new UniqueId (Validity, (uint) Stored.Count));
					return Task.FromException<UniqueId?> (new IOException ("Connection lost after storing APPEND."));
				default:
					throw new NotSupportedException (method.Name);
				}
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task DraftCleanupNeverExpungesOtherDeletedMessages (bool uidPlus)
		{
			var folder = DispatchProxy.Create<IMailFolder, FolderPeer> ();
			var peer = (FolderPeer) folder;
			peer.ExpectedFlag = MessageFlags.Deleted;

			await AccountSignIn.DeleteDraftAsync (folder, new UniqueId (8, 21), () => uidPlus, default);
			Assert.That (peer.Writes, Is.Zero);
			Assert.That (peer.Expunges, Is.Zero);
			await AccountSignIn.DeleteDraftAsync (folder, peer.Original, () => uidPlus, default);
			Assert.That (peer.Writes, Is.EqualTo (1));
			Assert.That (peer.Expunges, Is.EqualTo (uidPlus ? 1 : 0));
		}

		[Test]
		public async Task OnlyAppendResponseSuppliesDeletionReceiptAndForgedMarkerCannotSuppressRealDraft ()
		{
			var id = Guid.NewGuid ();
			var folder = DispatchProxy.Create<IMailFolder, FolderPeer> ();
			var peer = (FolderPeer) folder;
			using var draft = new MimeMessage { Subject = "needed", Body = new TextPart ("plain") { Text = "my changes" } };
			using var forged = new MimeMessage { Subject = "needed", Body = new TextPart ("plain") { Text = "different changes" } };

			forged.Headers.Replace (AccountSignIn.FilingHeader, id.ToString ("N"));
			peer.Messages.Add (forged);
			peer.Stored.Add (forged.Headers);
			peer.AcknowledgeAppend = true;

			var receipt = await AccountSignIn.AppendDraftAsync (folder, draft, id, true, default);
			Assert.That (receipt!.Value.Id, Is.EqualTo (2));
			Assert.That (receipt.Value.Validity, Is.EqualTo (peer.Validity));
			Assert.That (await AccountSignIn.AppendDraftAsync (folder, draft, id, true, default), Is.Null);
			Assert.That (peer.Stored.Count, Is.EqualTo (2));
		}

		[Test]
		public async Task AnsweringUsesExactMembershipAndCanBeReplayed ()
		{
			var folder = DispatchProxy.Create<IMailFolder, FolderPeer> ();
			var peer = (FolderPeer) folder;
			peer.Flags = MessageFlags.Flagged;

			Assert.That (await AccountSignIn.MarkAnsweredAsync (folder, new UniqueId (8, 21), default), Is.False);
			Assert.That (await AccountSignIn.MarkAnsweredAsync (folder, new UniqueId (9, 22), default), Is.False);
			Assert.That (peer.Writes, Is.Zero);
			Assert.That (await AccountSignIn.MarkAnsweredAsync (folder, peer.Original, default), Is.True);
			Assert.That (await AccountSignIn.MarkAnsweredAsync (folder, peer.Original, default), Is.True);
			Assert.That (peer.Writes, Is.EqualTo (1));
			Assert.That (peer.Flags, Is.EqualTo (MessageFlags.Answered | MessageFlags.Flagged));
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task RetryFindsAcceptedAppendWithoutConfusingSubstringOrMessageId (bool draft)
		{
			var id = Guid.NewGuid ();
			const string header = "X-DoodleMail-Filing-Id";
			var folder = DispatchProxy.Create<IMailFolder, FolderPeer> ();
			var peer = (FolderPeer) folder;
			const string messageId = "same@example.org";
			using var first = new MimeMessage { MessageId = messageId };
			using var retry = new MimeMessage { MessageId = messageId };
			peer.Stored.Add (new HeaderList { { header, $"prefix-{id:N}" }, { "Message-Id", $"<{first.MessageId}>" } });

			Assert.ThrowsAsync<IOException> (async () => await AccountSignIn.AppendCopyAsync (folder, first, id, draft, default));
			Assert.That (peer.Flags, Is.EqualTo (draft ? MessageFlags.Draft | MessageFlags.Seen : MessageFlags.Seen));
			Assert.That (first.Headers[header], Is.EqualTo (id.ToString ("N")));
			await AccountSignIn.AppendCopyAsync (folder, retry, id, draft, default);
			Assert.That (peer.Stored.Count, Is.EqualTo (2));
		}
	}
}
