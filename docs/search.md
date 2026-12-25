# Search syntax

Choose **Settings → Mail → Search → Search syntax** to switch between
**Gmail-style** (the default) and **Outlook-style**. You can use either
syntax with any account, including Local Folders. The setting changes how
Doodle Mail reads your query, not which mailboxes it searches.

For example, to find unread PDF invoices from Amy, try:

| Syntax | Query |
| --- | --- |
| Gmail | `from:amy subject:invoice ext:pdf is:unread` |
| Outlook | `from:amy subject:invoice ext:pdf read:no` |

Choose **Current folder**, **Subfolders**, **Current account** or **All
accounts** to the left of the search box. Broader scopes skip the Outbox
and exclude Junk and Trash unless you include them. The active message
filter also applies. A message filed in two folders can appear twice, with
different read or flagged states.

Type part of a field name or a colon to see suggestions. **Tab** accepts
the first suggestion, **Up** and **Down** select another, and **Enter**
searches when no suggestion is selected. **Esc** dismisses suggestions
before it clears the search. To build a query visually, open **Search
options** and try **Advanced options**. The preview shows the equivalent
text without running the search.

## Refining results

Starting a search opens **Refine results** by default. To keep the folder
tree visible instead, turn off **Switch to Refine results when a search
starts** in **Settings → Mail → Search**. You can still choose **Refine**
above the message list or **Refine results** next to **Folders**.

You can choose filters while a search is still running. Counts update as
more matches arrive. If IMAP replaces the cached preview, Doodle Mail
applies your choices to the new results, even if their order changes.

Select several senders to see mail from **any** of them. Under
**Attachments**, choose **Documents**, then **PDF** to keep only messages
from those senders with a PDF. Counts include the other groups' filters, so you can see how
many messages another sender would contribute. Choose **Show more** to
see more than the first 15 choices. Sections that can't narrow the results
disappear unless they have an active filter. Doodle Mail remembers which
sections you expand or collapse across searches and restarts.

**Date range** groups messages by the day you received them in your local
time zone. The chart runs from oldest to newest. Hover over a bar to see
the message count, click it to narrow the results, or drag across bars to
select a range. You can also choose a year, month, week or day from the
list. The pane skips levels when the results already fit in one period.
Weeks follow your regional settings and stop at the month boundary. Use the back link
to widen the range one step, or enter **From** and **To** dates directly
and choose **Apply**. Both days are included. Removing the date filter leaves
your other filters in place.

**Current folder** hides both **Accounts** and **Folders**. Searching
subfolders or the current account offers **Folders** only. Searching the
**Unified Inbox** offers **Accounts** instead, since each account contributes
one Inbox. **All accounts** offers both.

Choose a domain under **Sender domains** to narrow the list of **Senders**.
With BIMI enabled, a domain's initial gives way to its logo if Doodle Mail
has already loaded it for a message. The pane doesn't request logos, and
a domain logo doesn't authenticate other messages in the group. **Senders**
shows the sender's photo or initials and uses the email address
when there's no display name. **Folders** groups folders by account using
the names in the folder tree. Hover over a sender or folder to see the
full address or path.

**Contacts** checks the sender against device contacts and the receiving
account's cached contacts. **Addressed to** recognizes the account's own
addresses and sending aliases. Local Folders uses all accounts' identities
and device contacts. **Only me** means you're in To and all visible recipients
are your own addresses. **Recipients** counts each address once per message
across To, Cc and any available Bcc. **Mailing lists** uses the `List-Id`
header, not the list's display name.

**Message status** includes read, unread, flagged, replied and unanswered.
**Message size** uses the whole message, not just attachments. **Importance**
uses priority headers. **Security** reports declared MIME protection, not
signature verification. A visible signature around encrypted content can
count in both groups. Doodle Mail doesn't decrypt messages to find hidden
signatures.

Each folder copy counts separately. A message with two PDFs counts once
under **PDF**. Attachment categories use the final filename extension.
When the category can't narrow the results, the pane shows extensions
directly. **Other** includes attachments with no extension.

**Not cached** means the information isn't available. For example, a message
whose `List-Id` hasn't been checked doesn't count as ordinary correspondence.
Unknown dates aren't included in a specific date range. Opening the pane
doesn't download missing IMAP data.

Switching to **Folders** keeps the filters active. Remove a filter above the
results or choose **Clear all** in the pane. Filters apply to the current
results, including **Select all**, without editing or saving the query.

## Reading the results

Select a result and choose **Show conversation** in the reading pane to see
the messages around it. **2 of 5 matched** means two messages in that
conversation were in the search results. Each card says **Match** or
**Context** and, for a multi-folder search, shows its source folder.
Choose **Hide conversation** to return to the selected result.

The conversation stays within the selected search scope and the result's
account. For example, if the scope includes Inbox and Sent, `folder:Inbox`
can show a Sent reply as context. Doodle Mail checks IMAP if threading
headers are missing and won't show a count for an incomplete search of
that account. Opening a card doesn't change the list selection. **Select
All** and bulk actions still apply only to search results.

The message list highlights matching words and phrases in the subject,
displayed sender or recipients, and preview. Highlights follow the applied
search, not edits in the search box. For example, `subject:invoice` only
highlights the subject. Negated and fuzzy terms are not highlighted.

Under **Settings → Mail → Search → Highlight color**, open **Choose color**
to pick one of the composer's 18 swatches. The default is magenta (`#FF00FF`).
High contrast mode uses the system selection colors instead.

With previews enabled, a local body match shows a short excerpt from the
matching text. If the subject or sender already settled the search, Doodle Mail
doesn't open the message just to make a snippet. For IMAP, the list first
looks for a match in the preview. If none is visible, Doodle Mail looks in
the cached original or cached text parts for the displayed rows. It never
downloads a message or part just for a snippet, so a server-only match
may appear without a highlight.

For `filename:` and `ext:` searches, the preview shows the first matching
attachment name instead of body text. For example, `filename:regression`
shows **Attachment:** gcc-**regression**-fix.patch. Wildcard searches
highlight the literal parts of the pattern. Doodle Mail uses indexed names
or IMAP message structure, without downloading the attachment.

## Accounts and folders

In either syntax, `account:` and `folder:` narrow the selected scope. They
never add folders to it. To search across mailboxes, choose **All accounts**
first. Both fields ignore case.

| Example | Matches within the selected scope |
| --- | --- |
| `account:work` | Accounts whose name or email address contains `work` |
| `account:"Local Folders"` | Local mail, including POP downloads |
| `folder:archives` | Every folder named `Archives`, including `Projects/Archives` and `[Gmail]/Archives` |
| `folder:"[Gmail]/Archives"` | The full path `[Gmail]/Archives` |
| `account:work folder:(Inbox OR "Sent Items")` | Either folder in matching work accounts |

Use the complete folder name or the full path starting below the account
heading. Separate levels with `/` or use the server's own path delimiter.
`folder:archives` does not match `Old Archives` or `Archives/2026`. If several
folders have the same name, Doodle Mail searches all of them, even within
one account. Type `folder:` to see names and paths from the folder tree.

## Words, phrases and groups

Plain text such as `release notes` searches for the **whole phrase** in the
subject, sender or body. Once you add an operator, adjacent terms mean
`AND`. Use quotes to keep words together.

| Find | Example |
| --- | --- |
| One phrase from a particular sender | `from:amy "release notes"` |
| Both words, in either order | `release AND notes` |
| Both words in the subject | `subject:(release notes)` |
| Either subject, from Amy only | `from:amy (subject:invoice OR subject:receipt)` |
| Neither drafts nor reminders in the subject | `NOT subject:(draft OR reminder)` |
| Literal field-like text in the subject | `subject:"query:Receipts"` |

Use uppercase `AND`, `OR` and `NOT`. Negation binds first, then `AND`,
then `OR`. `-from:amy` is shorthand for `NOT from:amy`. In Gmail syntax,
`{from:amy from:lee}` means `from:amy OR from:lee`. Inside a quoted value,
write `\"` for a literal quote and `\\` for a backslash.

## Word wildcards

In either syntax, put `*` at the start or end of an unquoted word, or
both. Matching ignores case. Each star stands for zero or more characters
within that word, never across punctuation or spaces.

| Find | Search |
| --- | --- |
| Words starting with “compil”, such as compiler or compilation | `compil*` |
| Subject words ending in “tion” | `subject:*tion` |
| Body words containing “pil”, including recompile | `body:*pil*` |
| Senders at example.org, excluding subdomains | `from:*@example.org` |
| The literal text “compil*” in a subject | `subject:"compil*"` |

Without a field, Doodle Mail checks Subject, From and body. Address fields
check words in names and addresses separately. The special `*@example.org`
form checks only the actual mailbox domain, never a display name.

Use the search box or **Current query** in Advanced options. A wildcard
makes the query structured, so `compil* regression` requires both terms.
An asterisk alone, repeated stars and internal stars such as `com*ler`
remain literal. `filename:`, `mimetype:`, `regex:`, `fuzzy:` and proximity
searches keep their own rules.

Body wildcards search visible text, not HTML markup. On IMAP they use
only cached originals or text sections. A missing body can leave results
incomplete even when the wildcard is negated.

## Nearby words

In either syntax, use uppercase `NEAR/n` for either order or `ADJ/n` for
the order you typed. The number is the maximum count of **intervening
words**. Zero means adjacent. Punctuation and whitespace separate words
but don't count toward the gap.

| Find | Search |
| --- | --- |
| Budget and forecast with up to five words between them | `budget NEAR/5 forecast` |
| A subject containing “release notes” followed by “draft” with at most one word between | `subject:("release notes" ADJ/1 draft)` |
| Invoice immediately followed by total, even in “Invoice: total” | `body:(invoice ADJ/0 total)` |
| Exclude senders named Amy Lee or Lee Amy | `-from:(amy NEAR/0 lee)` |

Local matching ignores case and matches whole words, not substrings.
Both operands must occur in the same subject, mailbox name, address or
visible body part. Without a field, Doodle Mail checks Subject, From and
body. Quote each phrase separately. A pair is one condition for `NOT`,
`AND` and `OR`. In **Advanced options**, it stays in **Current query**.

In Gmail syntax, `budget AROUND 5 forecast` allows either order. Quoting
the entire expression (`"budget AROUND 5 forecast"`) requires that order.
When the whole query can run natively on Gmail, Gmail decides the match.
Otherwise Doodle Mail uses the local word-gap rules. Use `NEAR/n` or `ADJ/n`
to request those rules even on Gmail.

Local Folders index both HTML source and the visible text produced by
MimeKit's `HtmlToText`. Proximity checks only visible text, not attributes,
attachments or embedded messages. On IMAP the portable matcher uses cached
originals or text sections without downloading bodies. Missing text can
leave results incomplete, even under `NOT`.

## Regular expressions

Use `regex:(...)` in either syntax, or choose **matches regex**
in **Advanced options**. Only values inside the group are patterns.
`subject:"[PATCH]"` still looks for the literal brackets, and slashes
never turn a value into a pattern.

| Find | Search |
| --- | --- |
| Versioned patch subjects | `regex:(subject:"^\[PATCH v\d+\]")` |
| Replies or forwarded mail, excluding automatic replies | `regex:(subject:"^Re:" OR subject:"^Fwd:") -subject:"automatic reply"` |
| Mail from a GNU subdomain | `regex:(from:"@.+\.gnu\.org$")` |
| Thunderbird version in a header | `regex:(header:X-Mailer:"Thunderbird/\d+")` |
| Versioned source archives | `regex:(filename:"^gcc-[0-9.]+\.tar\.xz$")` |
| Invoice number in visible body text | `regex:(body:"invoice\s+#?\d+")` |
| A conversation with a patch | `thread:(regex:(subject:"^\[(RFC )?PATCH"))` |

Quote patterns containing spaces, parentheses, braces or search operators.
Write regex escapes directly: `\d` matches a digit, `\\` matches a backslash,
and `\"` inserts a quote. Matching ignores case by default. For case-sensitive
matching use `regex:(subject:"(?-i)Invoice")`. Doodle Mail uses the .NET
non-backtracking engine and reports invalid or unsupported patterns, including
lookarounds and backreferences. Use ordinary Boolean grouping and negation,
but don't nest `regex:` or `fuzzy:` inside either type of group.

An unqualified pattern searches Subject, From and body. You can also use
`to:`, `cc:`, `bcc:`, `recipient:`, `participant:`, `sender:`, `replyto:`,
`header:`, `listid:`, `messageid:`, `references:`, `filename:`, `ext:`,
`mimetype:`, `account:` and `folder:`. Address fields test decoded names
and addresses separately; `me` is pattern text, not an alias. Identifiers
exclude angle brackets. `ext:` tests the final extension without its dot.
Put other filters outside the group, as in `is:unread regex:(subject:^Re:)`.

Body patterns test each visible text part separately, skipping attachments,
embedded messages and HTML markup. IMAP searches can fetch missing headers,
envelopes and MIME structure, but never download bodies to evaluate a pattern.
If cached originals or text sections can't settle the result, Doodle Mail
reports partial coverage. `NOT regex:(body:invoice)` won't include a message
just because its body is missing. A matching subject in an `OR` can still
confirm a result without the body.

## People, subjects and mailing lists

| Field | Example | Matches |
| --- | --- | --- |
| `from:` | `from:"Amy Lee"` | Name or address in From |
| `to:` | `to:team@example.org` | To recipients only |
| `cc:` | `cc:(amy OR lee)` | Either name in Cc |
| `bcc:` | `bcc:amy@example.org` | Bcc, when present in the message |
| `recipient:` | `recipient:amy` | To, Cc or Bcc |
| `participant:` | `participant:amy` | From, To, Cc or Bcc |
| `sender:` | `sender:notifications` | The Sender header, not From |
| `replyto:` | `replyto:support@example.org` | The Reply-To header |
| `subject:` | `subject:"[PATCH]"` | Text in the subject |
| `listid:` | `listid:gcc.gcc.gnu.org` | The complete List-Id identifier, not the list's display name |
| `body:` | `body:"order number"` | Message body only; Outlook-style syntax also accepts `content:` |

In either syntax, `from:amy body:(invoice OR receipt)` requires one of
those words in the body, not just in the subject or sender. `body:` is a
Doodle Mail extension to Gmail-style syntax, not a native Gmail operator.

Use `participant:amy participant:lee` to find messages involving both
people, regardless of who wrote them. To find messages where Amy was
copied but wasn't in To, use `recipient:amy -to:amy`.

`sender:` and `replyto:` match only explicit headers. If a mailing list
sends a message on Amy's behalf, `from:amy` can match the author while
`sender:` matches the list and `replyto:` matches its discussion address.
Neither extra address counts toward `participant:`.

In either syntax, use `me` in any of the address fields above. For example,
`recipient:me -to:me` finds messages where you were copied but weren't in To.
Doodle Mail uses each account's configured address and cached sending aliases.
Local Folders can contain mail from several accounts, so they use all those
addresses. Use an explicit address inside `fuzzy:(...)`.

To find a list identifier without reading headers, right-click a message
and choose **Find messages like this...**. Doodle Mail suggests its List-Id
or, if unavailable, its From address.

## Search any message header

Use `header:Name:text` in either syntax. For example:

| Find | Search |
| --- | --- |
| Mail sent with Thunderbird | `header:X-Mailer:Thunderbird` |
| A phrase in any Received header | `header:Received:"from mail.example.org"` |
| Part of a Message-ID | `header:Message-ID:example.org` |
| A custom field containing a colon | `header:"X-Status:review: pending"` |

In **Advanced options**, choose **Header** and enter `Name:text` in the
value box. The name and text are case-insensitive. Each occurrence is
searched separately, not combined with other headers or message body text.
Unlike `references:`, `header:References:` only searches References, not
In-Reply-To.

Local searches reuse indexed fields or read the message's outer headers
on demand. IMAP searches use cached headers or the server's `HEADER` search.
An unfetched header is unknown offline, even when the search is negated.

Local Folders build a search index in the background. You can search immediately:
messages waiting to be indexed are scanned directly. The index narrows down
possible matches for ASCII substrings of three or more characters. Shorter
terms and Unicode text still work. Body searches check each decoded text part
separately and skip attachments and attached messages.

## Find a message and its replies

Use the complete **Message-ID** from a message's headers, with or without
the angle brackets. Both syntaxes accept these searches:

| Find | Example |
| --- | --- |
| The original message, including copies in the selected scope | `messageid:abc@example.org` |
| Messages that mention its ID in References or In-Reply-To | `references:<abc@example.org>` |
| The original and replies that reference it | `messageid:abc@example.org OR references:abc@example.org` |

`references:` can find later replies as well as direct replies, but only
if the message still lists that ID. Neither field searches subjects, body
text, folder UIDs or archive IDs. Type part of an ID to see suggestions
from loaded messages and their thread references.

Use `messageid:` across accounts. On Gmail, Doodle Mail translates it to
`rfc822msgid:` automatically, including in searches such as
`label:work messageid:abc@example.org`. Gmail-style syntax also accepts
`rfc822msgid:` as an alias, even for local mail and other providers.

## Search conversations

In either syntax, `thread:(...)` matches every message in a conversation
if at least one message satisfies the entire expression in parentheses.
Separate groups can match different messages. Conditions outside the
groups still apply to each result.

| Find | Example |
| --- | --- |
| Conversations where Alice and Bob both wrote | `thread:(from:alice) thread:(from:bob)` |
| Conversations where Alice sent a PDF | `thread:(from:alice ext:pdf)` |
| Messages with PDFs from anyone in a conversation Alice joined | `thread:(from:alice) ext:pdf` |
| Conversations with no messages from Bob | `NOT thread:(from:bob)` |
| Unread messages in conversations you joined | `thread:(from:me) is:unread` (Gmail) or `thread:(from:me) read:no` (Outlook) |
| Inbox messages with a reply from you in Sent | `folder:Inbox thread:(folder:Sent from:me)` |

Use parentheses and don't nest `thread:` groups. Only folders in the selected
scope contribute. To include Sent replies when searching Inbox, choose a
scope that includes both folders. A `folder:` inside a group limits which
messages can satisfy that group; outside it, `folder:` limits the results.

Conversations never cross accounts. Doodle Mail links folders using server
thread IDs, message IDs and reply headers, not a shared subject alone.
If the IMAP cache lacks a complete inventory, threading headers or enough
information to decide a condition, Doodle Mail checks the server. If a
folder still can't be searched, results for that account are withheld
rather than treating missing messages as nonmatches.

## Message state and attachments

| Find | Gmail | Outlook |
| --- | --- | --- |
| Unread | `is:unread` | `read:no` or `unread:yes` |
| Read | `is:read` | `read:yes` |
| Starred or flagged | `is:starred` or `is:flagged` | `flagged:yes` |
| Not flagged | `is:unstarred` or `is:unflagged` | `flagged:no` |
| Answered | `is:answered` | `answered:yes` |
| Unanswered | `is:unanswered` | `answered:no` |
| Draft | `is:draft` | `draft:yes` |
| Forwarded | `is:forwarded` | `forwarded:yes` |
| Digitally signed | `is:signed` | `signed:yes` |
| Encrypted | `is:encrypted` | `encrypted:yes` |
| Has an attachment | `has:attachment` | `hasattachment:yes` |
| No attachment | `-has:attachment` | `hasattachment:no` |

Outlook Boolean fields accept `yes`/`no` or `true`/`false`. Aliases include
`isread:`, `isunread:`, `isflagged:`, `flag:`, `hasflag:`, `isanswered:`,
`isdraft:`, `isforwarded:`, `issigned:`, `isencrypted:` and `hasattachments:`.

Answered searches check the **Answered** flag on that copy of the message.
They don't look for a reply in Sent or elsewhere in the conversation.

Draft searches check the IMAP `\Draft` flag in any folder. In Local Folders
they match the recorded draft saved by the composer, not an arbitrary copy
in Drafts. Older local drafts saved without an account or reply target may
have no draft record.

Forwarded searches find the **original** message marked with the IMAP
`$Forwarded` keyword, not a message with `Fwd:` in its subject. Not all
clients set this keyword. Doodle Mail doesn't set it when forwarding, and
Local Folders don't store forwarding history.

Signed and encrypted searches check only the outer MIME type. They recognize
`multipart/signed`, `multipart/encrypted` and S/MIME `application/pkcs7-mime`
or `application/x-pkcs7-mime` with a `smime-type` of `signed-data`,
`enveloped-data` or `authEnveloped-data`. They don't verify signatures,
decrypt messages or inspect inline PGP or attachments. For example, a signed
message inside an encrypted wrapper matches `is:encrypted` but not `is:signed`.
Use `-is:signed` or `signed:no` to exclude messages with a signed wrapper.

These attachment and MIME fields work in **both** syntaxes:

| Example | Matches |
| --- | --- |
| `filename:"quarterly report"` | That phrase anywhere in a decoded attachment name |
| `filename:gcc-*.tar.*` | The whole filename, with each `*` matching zero or more characters |
| `ext:(pdf OR docx)` | A final extension of `.pdf` or `.docx`; not `report.pdf.zip` |
| `mimetype:application/pdf` | A part declared as PDF, even without a filename |
| `mimetype:image/*` | Any image part, including inline images |

`mimetype:` checks the declared type of a MIME part, not the contents of
an attachment. For example, `mimetype:text/calendar` can find an invitation
even when `has:attachment` would not.

## Dates and sizes

| Find | Gmail | Outlook |
| --- | --- | --- |
| Received on June 1 | `after:2026/06/01 before:2026/06/02` | `received:2026-06-01` |
| Received during June | `after:2026-06 before:2026-07` | `received:2026-06` |
| Received last week | `after:"last week" before:"this week"` | `received:"last week"` |
| Received since the start of 2025 | `after:2025` | `received:2025..` |
| Received through June 2026 | `before:2026-07` | `received:..2026-06` |
| Sent during June | No separate sent-date field | `sent:2026-06-01..2026-06-30` |
| Larger than 5 MB | `larger:5M` | `messagesize:>5MB` |
| Smaller than 500 KB | `smaller:500K` | `messagesize:<500 KB` |

Both syntaxes accept `YYYY`, `YYYY-MM`, `YYYY-MM-DD` and `MM/DD/YYYY`;
Gmail also accepts `YYYY/MM/DD`. Received dates use the mailbox's internal
date, usually the import date for archived mail. `sent:` uses the message's
Date header.

For dates that move each time you search, use `today`, `yesterday`,
`"this week"`, `"last week"`, `"this month"`, `"last month"`, `"this year"`
or `"last year"`. Doodle Mail uses your local date and your region's first
day of the week. Choosing **Yesterday** in the calendar instead inserts a
**fixed date**.

In Gmail syntax, `after:` includes the first day of the period and `before:`
excludes that day. `newer:` and `older:` are aliases. In Outlook syntax,
`received:` and `sent:` match the entire period. Ranges include both
endpoints, and you can leave either one open. If a range contains spaces,
quote the whole value, as in `sent:"last month..yesterday"`.

In Gmail syntax, `newer_than:7d` means the last seven 24-hour periods and
`older_than:30d` means at least 30 days old. These move with each search.
Month and year intervals such as `older_than:1y` require online Gmail.

Sizes refer to the entire message, not an individual attachment. Comparisons
are strict. Use a whole number of bytes or a suffix: `B`, `K`/`KB`, `M`/`MB`
or `G`/`GB`. Each unit is 1,024 times the preceding one.

## Reuse a saved search with `query:`

Use the bookmark menu's **Save current search...** command to save these
two searches in either syntax:

| Name | Search |
| --- | --- |
| GCC | `listid:gcc.gcc.gnu.org` |
| Patches | `ext:(patch OR diff) OR subject:"[PATCH]"` |

Now try `query:GCC AND query:Patches is:unread` in Gmail syntax, or
`query:GCC AND query:Patches read:no` in Outlook syntax. Each reference
acts as one grouped condition, so the subject alternative in **Patches**
cannot bypass the mailing list or unread requirement.

Type `query:` to see saved names, or choose **Saved search** in Advanced
options. Names ignore case. Quote names containing spaces, as in
`query:"Work mail"`. `NOT query:"Work mail"` excludes those matches.

**Opening** a bookmark or pinned smart folder restores its original scope
and sort order. **Referencing** it with `query:` keeps the current scope
and sort order. Each reference uses its own saved syntax and message
filter, even if the outer query uses the other syntax. Relative dates are
evaluated again each time. You can save a query that references another
one. Missing names and circular references produce errors.

## Server requirements and offline results

Doodle Mail checks local mail and cached IMAP data first when possible.
Missing data is not a negative match: for example, a message whose MIME
structure is unknown cannot yet be counted as having no attachments.

For ordinary text searches, a definite local match or nonmatch takes
precedence over the server's text matching. If the cache is incomplete,
Doodle Mail can still ask IMAP which messages are present, check flags
and obtain the sort order. It asks the server to match text only for
messages it cannot decide locally, including new arrivals. Native Gmail
and fuzzy searches use the server's matching rules.

While searching, **still unconfirmed** counts cached messages that could
neither be matched nor ruled out. It is specific to the query, not a count
of downloaded bodies. For example, a subject match can settle a plain-text
search even if the body is missing.

Across folders, the status bar counts fully searched folders in the selected
scope. A folder with provisional matches counts only once the search is
complete. If the search ends with partial results, expand **Incomplete
folders and accounts** to see which folders or account listings were
unavailable. **No confirmed matches** does not mean there are no matches.

Smart folder unread counts use cached data only: `+` indicates a partial
count and `?` means a count is unavailable.

**Online Gmail.** Native searches include `label:travel`, `in:inbox`,
`category:promotions`, `list:team@example.org`,
`deliveredto:amy@example.org`, `is:important`,
`has:drive` and `+invoice`. They require Gmail
syntax and a server supporting `X-GM-EXT-1`. They do not expand the selected
folder scope. Doodle Mail cannot send a mixed expression such as
`label:travel ext:pdf` directly to Gmail. Save `label:travel` as **Travel**
and use `query:Travel ext:pdf` to evaluate the label on Gmail and the
extension in Doodle Mail.

**Fuzzy matching.** In either syntax, `fuzzy:invoice` or
`fuzzy:(subject:invoice OR from:amy)` requests approximate text matching
from an IMAP server supporting `SEARCH=FUZZY`. Keep non-text filters
outside the group, as in `fuzzy:invoice ext:pdf`. Doodle Mail reports when
fuzzy matching is unavailable rather than substituting an exact search.
