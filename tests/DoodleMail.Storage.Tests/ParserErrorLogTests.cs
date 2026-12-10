// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MimeKit;
using MimeKit.Text;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[NonParallelizable]
	public class ParserErrorLogTests
	{
		[TestCase (null)]
		[TestCase ("0")]
		[TestCase ("1")]
		public void CapturesHandledParserErrors (string? setting)
		{
			const string variable = "DOODLEMAIL_DEVELOPER";
			var previous = Environment.GetEnvironmentVariable (variable);
			var dir = Directory.CreateTempSubdirectory ("doodlemail-parser-");
			try {
				Environment.SetEnvironmentVariable (variable, setting);
				ParseException parse;
				using (var log = new ParserErrorLog (dir.FullName)) {
					parse = Assert.Throws<ParseException> (() => MailboxAddress.Parse ("private@example.org <"))!;
					using var html = new HtmlWriter (TextWriter.Null, true);
					for (int i = 0; i < 2; i++)
						Assert.Throws<ArgumentException> (() => html.WriteStartTag ("invalid\tprivate@example.org\n"));
					Assert.Throws<ArgumentException> (() => throw new ArgumentException ("unrelated"));
				}

				var lines = File.ReadAllLines (dir.GetFiles ("parser-errors-*.tsv").Single ().FullName);
				Assert.That (lines, Has.Length.EqualTo (3));
				Assert.That (lines[1], Does.Contain ("MimeKit.ParseException\t"));
				Assert.That (lines[1], Does.Contain ("MimeKit.MailboxAddress."));
				if (setting == "1") {
					Assert.That (lines[1], Does.EndWith ($"\t{parse.TokenIndex}\t{parse.ErrorIndex}"));
					Assert.That (lines[2], Does.Contain (@"invalid\tprivate@example.org\n"));
				} else {
					Assert.That (lines[1].Split ('\t'), Has.Length.EqualTo (3));
					Assert.That (lines[2], Does.Not.Contain ("private@example.org"));
				}
			} finally {
				Environment.SetEnvironmentVariable (variable, previous);
				dir.Delete (true);
			}
		}
	}
}
