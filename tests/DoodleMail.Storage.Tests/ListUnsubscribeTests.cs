// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text;
using DoodleMail.Desktop;
using MailKit;
using MimeKit;
using MimeKit.Cryptography;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace DoodleMail.Storage.Tests {
	public class ListUnsubscribeTests
	{
		const string Endpoint = "https://news.example.test/leave?token=a%2Bb,c";
		const string Email = "mailto:leave@example.test?subject=Unsubscribe";
		const string Post = "List-Unsubscribe=One-Click";

		sealed class Resolver : IDnsResolver
		{
			readonly Ed25519PrivateKeyParameters key = new Ed25519PrivateKeyParameters (new SecureRandom ());

			public void Sign (MimeMessage message, params HeaderId[] fields)
			{
				var signer = new DkimSigner (key, "example.test", "news", DkimSignatureAlgorithm.Ed25519Sha256);

				signer.Sign (message, fields);
			}

			public DnsTxtResponse QueryTxt (string domain, CancellationToken cancellationToken = default)
			{
				cancellationToken.ThrowIfCancellationRequested ();
				return new DnsTxtResponse (["v=DKIM1; k=ed25519; p=" + Convert.ToBase64String (key.GeneratePublicKey ().GetEncoded ())]);
			}

			public Task<DnsTxtResponse> QueryTxtAsync (string domain, CancellationToken cancellationToken = default)
			{
				return Task.FromResult (QueryTxt (domain, cancellationToken));
			}
		}

		sealed class Transport : HttpMessageHandler
		{
			public HttpStatusCode Status { get; set; } = HttpStatusCode.NoContent;
			public int Requests { get; private set; }

			protected override async Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				cancellationToken.ThrowIfCancellationRequested ();
				Requests++;
				Assert.That (request.Method, Is.EqualTo (HttpMethod.Post));
				Assert.That (request.RequestUri!.AbsoluteUri, Is.EqualTo (Endpoint));
				Assert.That (request.Headers.Authorization, Is.Null);
				Assert.That (request.Headers.Referrer, Is.Null);
				Assert.That (request.Headers.Contains ("Cookie"), Is.False);
				Assert.That (request.Content!.Headers.ContentType!.MediaType, Is.EqualTo ("application/x-www-form-urlencoded"));
				Assert.That (await request.Content.ReadAsStringAsync (cancellationToken), Is.EqualTo (Post));

				var response = new HttpResponseMessage (Status);

				response.Headers.Location = new Uri ("https://other.example.test/");
				return response;
			}
		}

		static MimeMessage CreateMessage ()
		{
			var message = new MimeMessage { Body = new TextPart ("plain") { Text = "News\r\n" } };

			message.From.Add (MailboxAddress.Parse ("news@example.test"));
			message.Headers.Add (HeaderId.ListUnsubscribe, $"<{Email}>, <{Endpoint}>");
			message.Headers.Add (HeaderId.ListUnsubscribePost, Post);
			message.Headers.Add (HeaderId.ListId, "News <news.example.test>");
			message.Prepare (EncodingConstraint.SevenBit);
			return message;
		}

		static async Task<OneClickUnsubscribe?> VerifyAsync (MimeMessage message, Resolver resolver)
		{
			using var stream = new MemoryStream ();
			var command = ListUnsubscribe.FromHeaders (message.Headers);

			message.WriteTo (stream);
			stream.Position = 0;
			return await OneClickUnsubscribe.VerifyAsync (command!, stream, resolver, default);
		}

		[TestCase ("<javascript:alert(1)>")]
		[TestCase ("<file:///tmp/test>")]
		[TestCase ("<https://user@news.example.test/>")]
		[TestCase ("<https://127.0.0.1/>")]
		[TestCase ("<mailto:>")]
		[TestCase ("<mailto:leave@example.test?bcc=another@example.test>")]
		[TestCase ("<mailto:leave@example.test?subject=Leave%0D%0ABcc:other@example.test>")]
		[TestCase ("https://news.example.test/leave")]
		[TestCase ("<https://news.example.test/leave>,")]
		public void RejectsUnusableCommands (string value)
		{
			using var stream = new MemoryStream (Encoding.ASCII.GetBytes ($"List-Unsubscribe: {value}\r\n\r\n"));

			Assert.That (ListUnsubscribe.FromHeaders (HeaderList.Load (stream)), Is.Null);
		}

		[Test]
		public void IgnoresCommentsAndFoldingWithinListCommands ()
		{
			const string field = "List-Unsubscribe: (web (preferred)) <https://news.example.test/leave?token=a%2B\r\n\tb,c> (not <https://other.test>),\r\n <mailto:leave@example.test>\r\n\r\n";
			using var stream = new MemoryStream (Encoding.ASCII.GetBytes (field));
			var command = ListUnsubscribe.FromHeaders (HeaderList.Load (stream));

			Assert.That (command?.Manual, Is.EqualTo (Endpoint));
			Assert.That (command?.OneClick, Is.Null);
		}

		[Test]
		public void DuplicateFieldsNeverAuthorizeAmbiguousActions ()
		{
			using var message = CreateMessage ();
			var resolver = new Resolver ();

			resolver.Sign (message, HeaderId.From, HeaderId.ListUnsubscribe, HeaderId.ListUnsubscribePost);
			message.Headers.Add (HeaderId.ListId, "<other.example.test>");
			Assert.That (ListUnsubscribe.FromHeaders (message.Headers)!.ListId, Is.Null);
			Assert.That (ListUnsubscribe.FromHeaders (message.Headers)!.CleanupUri, Is.Null);
			message.Headers.Add (HeaderId.ListUnsubscribePost, Post);
			Assert.That (ListUnsubscribe.FromHeaders (message.Headers)!.OneClick, Is.Null);
			message.Headers.Add (HeaderId.ListUnsubscribe, $"<{Endpoint}>");
			Assert.That (ListUnsubscribe.FromHeaders (message.Headers), Is.Null);
		}

		[TestCase ("<http://news.example.test/leave>", Post)]
		[TestCase ("<https://news.example.test/leave>, <https://other.example.test/leave>", Post)]
		[TestCase ("<https://news.example.test/leave>", "List-Unsubscribe=Wrong")]
		[TestCase ("<mailto:leave@example.test>", Post)]
		public void SignatureDoesNotPromoteManualCommands (string value, string post)
		{
			using var message = CreateMessage ();
			var resolver = new Resolver ();

			message.Headers[HeaderId.ListUnsubscribe] = value;
			message.Headers[HeaderId.ListUnsubscribePost] = post;
			resolver.Sign (message, HeaderId.From, HeaderId.ListUnsubscribe, HeaderId.ListUnsubscribePost);

			var command = ListUnsubscribe.FromHeaders (message.Headers)!;

			Assert.That (command.OneClick, Is.Null);
			Assert.That (command.Manual, Is.EqualTo (value.Split ('>')[0][1..]));
		}

		[Test]
		public async Task RequiresOnePassingSignatureCoveringBothFields ()
		{
			using var message = CreateMessage ();
			var resolver = new Resolver ();

			resolver.Sign (message, HeaderId.From, HeaderId.ListUnsubscribe);
			resolver.Sign (message, HeaderId.From, HeaderId.ListUnsubscribePost);
			Assert.That (await VerifyAsync (message, resolver), Is.Null);
			resolver.Sign (message, HeaderId.From, HeaderId.ListUnsubscribe, HeaderId.ListUnsubscribePost);
			Assert.That (await VerifyAsync (message, resolver), Is.Not.Null);
			message.Headers[HeaderId.ListUnsubscribe] = "<https://changed.example.test/leave>";
			Assert.That (await VerifyAsync (message, resolver), Is.Null);
		}

		[Test]
		public async Task OnlySuccessfulPostAcknowledgesUnsubscribe ()
		{
			using var message = CreateMessage ();
			var resolver = new Resolver ();
			var transport = new Transport ();
			using var http = new HttpClient (transport);

			resolver.Sign (message, HeaderId.From, HeaderId.ListUnsubscribe, HeaderId.ListUnsubscribePost);
			var command = ListUnsubscribe.FromHeaders (message.Headers)!;
			var verified = await VerifyAsync (message, resolver);

			Assert.That (command.Manual, Is.EqualTo (Email));
			Assert.That (verified, Is.Not.Null);
			await verified!.PostAsync (http, default);
			transport.Status = HttpStatusCode.TemporaryRedirect;
			Assert.ThrowsAsync<HttpRequestException> (() => verified.PostAsync (http, default));
			transport.Status = HttpStatusCode.BadRequest;
			Assert.ThrowsAsync<HttpRequestException> (() => verified.PostAsync (http, default));
			Assert.CatchAsync<OperationCanceledException> (() => verified.PostAsync (http, new CancellationToken (true)));
			Assert.That (transport.Requests, Is.EqualTo (3));
		}

		static ArchiveRow Import (LocalFolder folder, string? list, string link = Endpoint)
		{
			var id = list == null ? "" : $"List-Id: {list}\r\n";
			using var stream = new MemoryStream (Encoding.ASCII.GetBytes ($"From: news@example.test\r\n{id}List-Unsubscribe: <{link}>\r\n\r\nNews"));

			return folder.Import (stream);
		}

		[Test]
		public async Task MissingListIdMatchesOnlyTheExactUnsubscribeUri ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				using var message = CreateMessage ();
				var resolver = new Resolver ();

				message.Headers.RemoveAll (HeaderId.ListId);
				resolver.Sign (message, HeaderId.From, HeaderId.ListUnsubscribe, HeaderId.ListUnsubscribePost);
				var command = ListUnsubscribe.FromHeaders (message.Headers)!;

				Assert.That (command.CleanupUri, Is.EqualTo (Endpoint));
				Assert.That (await VerifyAsync (message, resolver), Is.Not.Null);

				store.Connect ("localhost");
				var folder = store.Inbox;
				var first = Import (folder, null);
				var folded = Import (folder, null, $"{Email}>,\r\n <https://news.example.test/leave?token=a%2B\r\n b,c");

				Import (folder, null, Endpoint + "&list=other");
				Import (folder, null, Endpoint.Replace ("a%2B", "A%2B"));
				Import (folder, null, Endpoint.Replace ("leave", "%6Ceave"));
				Import (folder, null, $"{Endpoint}>, <https://other.example.test/leave");
				Import (folder, "<other.example.test>");
				Import (folder, "malformed");
				Import (store.CreateFolder ("Other"), null);

				var ids = await ListCleanup.FindAsync (folder, command, default);

				Assert.That (ids.Select (id => (long) id.Id), Is.EquivalentTo (new[] { first.Uid, folded.Uid }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public async Task CleanupOnlyMovesConfirmedMembershipsFromTheOpenFolder ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				using var message = CreateMessage ();

				store.Connect ("localhost");
				var folder = store.CreateFolder ("Newsletters");
				var first = Import (folder, "News <NEWS.example.test>");
				var second = Import (folder, "Renamed\r\n <news.example.test>", Endpoint + "&new");
				var other = Import (folder, "\"<news.example.test>\" <other.example.test>");
				var duplicate = Import (folder, "<news.example.test>\r\nList-Id: <other.example.test>");
				var noId = Import (folder, null);
				var copy = folder.CopyTo (first.Uid, store.Inbox);

				folder.SetUnread (second.Uid, false);
				var ids = await ListCleanup.FindAsync (folder, ListUnsubscribe.FromHeaders (message.Headers)!, default);
				var later = Import (folder, "<news.example.test>");

				Assert.That (ids.Select (id => (long) id.Id), Is.EquivalentTo (new[] { first.Uid, second.Uid }));
				await FolderActions.MoveSelectionAsync (folder, store.GetFolder (SpecialFolder.Trash), ids, default);
				Assert.That (folder.Query ("", MailSortField.Index, false, default), Is.EquivalentTo (new[] { other.Uid, duplicate.Uid, noId.Uid, later.Uid }));
				Assert.That (store.Inbox.ReadRows ([copy]).Single ().EmailId, Is.EqualTo (first.EmailId));
			} finally {
				root.Delete (true);
			}
		}
	}
}
