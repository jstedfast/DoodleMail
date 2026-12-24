# Doodle Mail and Notmuch: comparing email search

Doodle Mail and Notmuch can both find **unread messages in conversations
you joined**, even when the unread message and your reply are in different
folders. The biggest difference is what you search and what you get back.
Doodle Mail is a desktop mail client. It searches selected local and IMAP
mailboxes and lists matching folder copies. Notmuch searches a local
index of messages. By default, `notmuch search` summarizes the threads
that contain those messages.

Doodle Mail has more built-in ways to distinguish recipients, accounts,
received dates and attachment names. Notmuch has more ways to match text,
organize mail with tags and use search results in scripts.

This compares Doodle Mail's desktop search with the
[Notmuch 0.40](https://notmuchmail.org/news/release-0.40/) command line.
Notmuch frontends, such as Emacs, can present results differently.
Enter Doodle Mail examples in the search box using Gmail-style syntax
unless marked otherwise. For Notmuch, pass each query as one shell argument,
as in `notmuch search 'from:maya and tag:unread'`.

Jump to the [search criteria reference](#search-criteria-reference),
[scope and copies](#scope-copies-and-offline-mail) or
[saved searches](#reusing-a-search).

## Reading a conversation versus searching one

Suppose Maya sends you a proof. You reply from `alex@example.org`, Maya
follows up, and Noah gives the final approval. Your reply is in Sent and
the other three messages are in Inbox. Assume both tools see all four
messages as one thread, with no duplicates or exclusions.

| What you want | Doodle Mail | Notmuch |
| --- | --- | --- |
| Only Maya's messages | `from:maya` | `notmuch search --output=messages 'from:maya'` |
| Read those messages with the surrounding replies | Select a result, then **Show conversation** | `notmuch show --entire-thread=true 'from:maya'` |
| Make all four messages match | `thread:(from:maya)` | `notmuch search --output=messages 'thread:"{from:maya}"'` |

In Doodle Mail, choose **Current account** so both Inbox and Sent are in
scope. **Show conversation** displays **2 of 4 matched** and labels each
card **Match** or **Context** with its source folder. Opening your Sent
reply leaves Maya's message selected. **Select All** and bulk actions
still affect only the search results. Running `thread:(from:maya)` instead
puts all four messages in the results, so all four are eligible for actions.

In Notmuch, `notmuch search 'from:maya'` already gives one summary line
for this thread, with `[2/4]` and the authors. The summary distinguishes
authors of matching messages from other authors. `--output=messages`
prints matching message IDs instead. `notmuch show --entire-thread=false`
shows just the matching messages.

The distinction matters for automation, too. `notmuch tag +review 'from:maya'`
tags only Maya's two messages, even though `notmuch search` summarizes the
whole thread. `notmuch tag +review 'thread:"{from:maya}"'` tags all four
messages currently in the thread. Neither command sets a rule for future
replies.

### Which message has to satisfy each condition?

| Find | Doodle Mail | Notmuch query |
| --- | --- | --- |
| Conversations where both Maya and Noah wrote | `thread:(from:maya) AND thread:(from:noah)` | `thread:"{from:maya}" and thread:"{from:noah}"` |
| Conversations where Maya sent an attachment | `thread:(from:maya has:attachment)` | `thread:"{from:maya and tag:attachment}"` |
| Messages with attachments from anyone in a conversation Maya joined | `thread:(from:maya) has:attachment` | `thread:"{from:maya}" and tag:attachment` |
| Unread messages in conversations you joined | `thread:(from:me) is:unread` | `thread:"{from:alex@example.org}" and tag:unread` |
| Inbox messages in threads where you have mail in Sent | `folder:Inbox thread:(folder:Sent from:me)` | `folder:INBOX and thread:"{folder:Sent and from:alex@example.org}"` |
| Conversation containing a known message | `thread:(messageid:abc@example.org)` | `thread:"{id:abc@example.org}"` |

Inside one group, **the same message** must meet all conditions. Separate
groups can match different messages. Outside a group, a condition limits
which individual messages match. Doodle Mail doesn't allow nested `thread:`
groups. Notmuch also accepts its own thread IDs, such as
`thread:0000000000063c10`. Those aren't Internet Message-IDs.

## Search criteria reference

[Text and logic](#text-and-boolean-operators) |
[People and headers](#people-and-headers) |
[IDs, threads and folders](#identifiers-conversations-and-location) |
[Flags, tags and properties](#flags-tags-and-message-properties) |
[Attachments and size](#attachment-names-mime-types-and-size) |
[Dates](#dates-and-age) |
[Gmail server criteria](#additional-gmail-server-criteria) |
[S-expressions](#notmuch-s-expression-criteria)

The tables cover Doodle Mail's built-in fields and aliases, the native
Gmail criteria it recognizes, and Notmuch's documented infix prefixes
and optional S-expression operators. User-defined tags, properties,
headers and saved queries are open-ended, so the examples show how to
search them rather than enumerating their names.

**Doodle Mail** means both Gmail-style and Outlook-style syntax unless
specified. Both work with Local Folders and IMAP. **Gmail only** means
the search actually needs Google's server, not just Gmail-style syntax.
**None** means no built-in test for that criterion. Where a query is
broader or depends on configuration, the table says so.

For example, these all ask for unread invoices from Amy:

| Interface | Query |
| --- | --- |
| Doodle Mail, Gmail-style | `from:amy subject:invoice is:unread` |
| Doodle Mail, Outlook-style | `from:amy subject:invoice read:no` |
| Notmuch, infix | `from:amy and subject:invoice and tag:unread` |
| Notmuch, S-expression | `(and (from amy) (subject invoice) (tag unread))` |

### Text and Boolean operators

| Criterion | Doodle Mail | Notmuch |
| --- | --- | --- |
| All messages | Clear the search and select the **All** list filter | `*` |
| Unqualified text | `invoice` searches Subject, From and body | `invoice` also searches recipient headers |
| Phrase | `release notes` or `"release notes"` | `"release notes"` |
| Both terms, any order | `release AND notes` | `release notes` or `release and notes` |
| Either term | `amy OR lee`; Gmail-style also accepts `{amy lee}` | `amy or lee` |
| Exclusion | `NOT from:amy` or `-from:amy` | `not from:amy`; `-from:amy` only after another term |
| Exactly one condition | No `XOR`; combine `AND`, `OR` and `NOT` | `tag:work xor tag:personal` |
| Grouped expression | `(from:amy OR from:lee) NOT subject:draft` | `(from:amy or from:lee) and not subject:draft` |
| Subject | `subject:"release notes"` | `subject:"release notes"` |
| Both words in one field | `subject:(release notes)` | `subject:"(release notes)"` or `subject:release and subject:notes` |
| Body only | `body:invoice` in either syntax; Outlook-style also accepts `content:invoice` | `body:invoice` |
| Word prefix | `optim*` | `optim*` |
| Word ending or part of a word | `*tion` or `*tim*` | No leading wildcard in a term prefix |
| Exact word versus stemming | `+invoice` (Gmail only); local text matches substrings, not word boundaries | `"invoice"` disables stemming; not a literal punctuation match |
| Nearby words, either order | `budget NEAR/5 forecast` or Gmail-style `budget AROUND 5 forecast` | `budget NEAR/5 forecast` |
| Nearby words, in order | `budget ADJ/5 forecast` or Gmail-style `"budget AROUND 5 forecast"` | `budget ADJ/5 forecast` |
| Approximate text | `fuzzy:invoice` or `fuzzy:(from:amy OR subject:invoice)` requires IMAP `SEARCH=FUZZY` | None; stemming and prefix matching are different tests |
| Regular expression | `regex:(subject:"^Re:")` or `regex:(from:"@example[.]org$")` | `subject:"/^Re:/"` or `from:"/@example[.]org/"` |

In Doodle Mail, `/5` permits five intervening words and `/0` means adjacent.
Gmail's own matching rules apply when it runs a native `AROUND` query.

**Implicit operators differ.** Doodle Mail treats plain `release notes` as
one phrase. In a structured query, adjacent terms imply `AND`. Use uppercase
`NOT`, `AND`, `OR`, in that order of precedence. Notmuch normally implies
`and` but can combine terms with a common prefix using `or`. Spell out the
operator when repeating a field, especially in `tag:work and tag:review`.

**Text matching differs too.** Doodle Mail's local literal search matches
substrings, so `subject:invoice` also finds `invoices` and `reinvoice`.
`subject:invoice*` finds `invoices` but not `reinvoice`. Notmuch generally
ignores punctuation and stems lowercase English words. Capitalizing a word
or quoting a phrase disables stemming. `NEAR` and `ADJ` default to a
ten-word window; don't
assume Gmail counts distances the same way. Notmuch's infix regex forms
are `from:`, `subject:`, `tag:`/`is:`, `mid:`, `folder:` and `path:`.
Use `mid:` rather than `id:` for a Message-ID regex in Notmuch.

Doodle Mail uses `regex:(...)` in both dialects, not slash delimiters. Its
case-insensitive .NET non-backtracking patterns support `(?-i)` for case
sensitivity, but not backreferences or lookarounds. They work on the address
fields (names and addresses separately), `subject:`, `body:`, `header:`,
`listid:`, `messageid:`, `references:`, `filename:`, `ext:`, `mimetype:`,
`account:` and `folder:`. Without a field they test Subject, From and body.
For example, `regex:(body:"invoice\s+\d+")` searches visible text in local
or cached IMAP bodies. Unavailable text can leave results incomplete even
under negation. Notmuch doesn't offer body regex matching.

Doodle Mail accepts grouped values for address and text fields, `account:`,
`folder:`, `filename:`, `ext:` and `mimetype:`. A `fuzzy:` group accepts
only text and address conditions. Use an explicit address instead of `me`
and keep other criteria outside, as in `fuzzy:invoice ext:pdf`.

### People and headers

| Criterion | Doodle Mail | Notmuch |
| --- | --- | --- |
| Author (From) | `from:amy` | `from:amy` |
| To only | `to:amy` | `to:amy` is broader; configure a To prefix to isolate it |
| Cc only | `cc:amy` | Configure a Cc prefix |
| Bcc only, when stored | `bcc:amy` | Configure a Bcc prefix |
| Any To, Cc or Bcc recipient | `recipient:amy` | `to:amy` |
| Author or any recipient | `participant:amy` | `from:amy or to:amy` |
| Explicit Sender, not From | `sender:relay` | Configure a Sender prefix |
| Explicit Reply-To | `replyto:support` | Configure a Reply-To prefix |
| My identities | `from:me`, `recipient:me -to:me` | Supply addresses explicitly or use a named query such as `query:MyAddresses` |
| Any named header | `header:X-Mailer:Thunderbird` | Configure a prefix for that header, then e.g. `Mailer:Thunderbird` |
| Complete List-Id | `listid:gcc.gcc.gnu.org` | Configured `List:gcc.gcc.gnu.org` searches terms, not the exact identifier |
| Mailing list by address | `list:team@example.org` (Gmail only) | No built-in list-address test; a configured list header may help |
| Delivery address | `deliveredto:amy@example.org` (Gmail only); `header:Delivered-To:amy@example.org` searches the stored header | Configure a Delivered-To prefix for the stored header |

Doodle Mail resolves `me` in all eight portable address fields using the
account address and cached sending aliases. Local Folders use all configured
identities. `participant:` does not include Sender or Reply-To.

For example, to give Notmuch separate Cc and List-Id criteria, define
prefixes before indexing:

```sh
notmuch config set index.header.CopyTo Cc
notmuch config set index.header.List List-Id
```

After indexing (or reindexing existing mail), `CopyTo:amy` and
`List:gcc.gcc.gnu.org` search those headers. Doodle Mail's `header:` takes
the header name at query time and searches each occurrence separately.

### Identifiers, conversations and location

| Criterion | Doodle Mail | Notmuch |
| --- | --- | --- |
| Complete Message-ID | `messageid:abc@example.org`; Gmail-style alias `rfc822msgid:` | `id:abc@example.org` or `mid:abc@example.org` |
| Part of a Message-ID | `header:Message-ID:example.org` | `mid:"/@example[.]org$/"` |
| ID in References or In-Reply-To | `references:abc@example.org` | No built-in reference test; configured header prefixes are term searches |
| Just one reply header | `header:In-Reply-To:abc@example.org` or `header:References:abc@example.org` | Configure the corresponding header prefix |
| Thread containing a match | `thread:(from:amy)` | `thread:"{from:amy}"` |
| Thread by internal ID | None; use `thread:(messageid:abc@example.org)` with a known member | `thread:0000000000063c10` |
| Account name or address | `account:work` matches a substring | No account field; `path:work/**` works if the mail store is organized by account |
| Folder | `folder:Archive` matches that leaf name at any depth | `folder:Archive` matches that specific Maildir or MH folder |
| Full folder path | `folder:"Projects/Archive"` | `folder:Projects/Archive` for a filesystem-style Maildir |
| Directory on disk | None | `path:INBOX/cur` targets just that directory; `path:""` targets the mail root |
| Whole subtree | Choose **Subfolders** in the scope selector | `path:Projects/**` includes the directory and its descendants |
| Saved criteria | `query:Patches` | `query:Patches` |

Doodle Mail accepts Message-IDs with or without angle brackets. Omit
them in Notmuch. A reference search can find indirect replies that
still mention the ID, but unlike a thread search it won't automatically
include the original or siblings. Notmuch folder names depend on the
mail layout: in Maildir++, `folder:""` is the inbox and nested folders
can look like `folder:.Projects.Archive`.

### Flags, tags and message properties

| Criterion | Gmail-style | Outlook-style | Notmuch |
| --- | --- | --- | --- |
| Unread | `is:unread` | `read:no` or `unread:yes` | `tag:unread` |
| Read | `is:read` | `read:yes` or `unread:no` | `not tag:unread` |
| Flagged | `is:starred` or `is:flagged` | `flagged:yes` | `tag:flagged` |
| Not flagged | `is:unstarred` or `is:unflagged` | `flagged:no` | `not tag:flagged` |
| Answered | `is:answered` | `answered:yes` | `tag:replied` |
| Unanswered | `is:unanswered` | `answered:no` | `not tag:replied` |
| Draft or forwarded status | No portable flag test; `in:drafts` is a Gmail location | None | `tag:draft` or `tag:passed` |
| Signed | `is:signed` | `signed:yes` | `tag:signed` |
| Encrypted | `is:encrypted` | `encrypted:yes` | `tag:encrypted` |
| Has attachments | `has:attachment` | `hasattachment:yes` | `tag:attachment` |
| No attachments | `-has:attachment` | `hasattachment:no` | `not tag:attachment` |
| Arbitrary tag | No general tag field; `label:review` is Gmail only | None | `tag:review` or `is:review` |
| Key/value property | None | None | `property:index.decryption=success` |
| Last database modification | None | None | `lastmod:100..200`, `lastmod:100..` or `lastmod:-5..` |

Outlook-style Boolean values accept `yes`/`no` and `true`/`false`.
Aliases are `isread:` for `read:`, `isunread:` for `unread:`,
`isflagged:`, `flag:` and `hasflag:` for `flagged:`, `isanswered:` for
`answered:`, `issigned:` for `signed:`, `isencrypted:` for `encrypted:`
and `hasattachments:` for `hasattachment:`.

In Notmuch, **`is:` means `tag:`**. For example, `is:read` looks for a
tag literally named `read`, not the absence of `unread`. The mappings
above assume conventional tags. `maildir.synchronize_flags` synchronizes
`draft`, `flagged`, `passed`, `replied` and `unread` with Maildir flags.
Neither Notmuch's `tag:replied` nor Doodle Mail's `is:answered` searches
Sent for a reply. Notmuch assigns `attachment`, `signed` and `encrypted` during
indexing; Doodle Mail checks MIME structure, not editable tags.

`property:` matches a stored key/value pair. A message can have several
values for one key, including both `index.decryption=success` and
`index.decryption=failure` for different parts. `lastmod:` uses database
revisions, not timestamps; negative bounds are relative to the latest
revision. Changing tags or filenames can change that revision.

### Attachment names, MIME types and size

| Criterion | Doodle Mail | Notmuch |
| --- | --- | --- |
| Attachment name | `filename:report` matches a substring | `attachment:report` matches an indexed filename term |
| Whole filename pattern | `filename:gcc-*.tar.*` | No whole-name glob; `attachment:gcc*` is a word prefix |
| Final extension | `ext:pdf` or `ext:.pdf`; `ext:(pdf OR docx)` for either | `attachment:pdf` can also match `report.pdf.bak` |
| Declared MIME type | `mimetype:application/pdf` checks a leaf part's type | `mimetype:application/pdf` searches indexed content-type terms |
| MIME type family | `mimetype:image/*` | `mimetype:image` searches a term, not a type/subtype pattern |
| Larger than 5 MiB | Gmail-style `larger:5M`; Outlook-style `messagesize:>5MB` | None |
| Smaller than 500 KiB | Gmail-style `smaller:500K`; Outlook-style `messagesize:<500 KB` | None |
| Gmail size threshold | `size:1000000` (Gmail only) | None |

An inline image can satisfy a MIME test without being an attachment.
Doodle Mail's filename `*` matches zero or more characters. Its portable
size tests compare the **whole message**, not the matching part, and
exclude equality. Use bytes or `B`, `K`/`KB`, `M`/`MB`, `G`/`GB` in
powers of 1,024.

### Dates and age

| Criterion | Gmail-style | Outlook-style | Notmuch |
| --- | --- | --- | --- |
| Received on or after June 1 | `after:2026-06-01` or `newer:2026-06-01` | `received:2026-06-01..` | No mailbox receipt date |
| Received before July 1 | `before:2026-07-01` or `older:2026-07-01` | `received:..2026-06-30` | No mailbox receipt date |
| Received in June | `after:2026-06 before:2026-07` | `received:2026-06` | No mailbox receipt date |
| Sent on a day | None | `sent:2026-06-01` | `date:2026-06-01` |
| Sent in a range | None | `sent:2026-06-01..2026-06-30` | `date:2026-06-01..2026-06-30` |
| Received within a rolling interval | `newer_than:7d` | Calendar ranges only | `date:7days..` uses sent time instead |
| Received at least this long ago | `older_than:30d` | Calendar ranges only | `date:..30days` uses sent time instead |
| Time of day or sub-day interval | None | None | `date:2hours..`, `date:today_09:00..today_17:00` |
| Unix timestamp range | None | None | `date:@1704067200..@1704153599` or legacy `1704067200..1704153599` |

Notmuch's `date:` and Doodle Mail's `sent:` use the message's Date header.
A letter sent in 2020 and imported in 2026 can match `received:2026` in
Doodle Mail and `date:2020-01-01..2020-12-31` in Notmuch. `date:`, `sent:`
and `received:` accept inclusive ranges with either endpoint omitted.

Doodle Mail accepts `YYYY`, `YYYY-MM`, `YYYY-MM-DD`, `MM/DD/YYYY` and
(Gmail-style) `YYYY/MM/DD`. Named periods are `today`, `yesterday`, and
`this` or `last` followed by `week`, `month` or `year`. Quote spaces as
in `received:"last week"`. Gmail-style boundaries use the **first day**
of each period. `newer_than:` and `older_than:` take positive counts of
24-hour days (`d`); months (`m`), years (`y`) and more than 24,855 days
require Gmail. Notmuch also accepts natural dates, times and time zones.
In Notmuch relative dates, `m` means minutes and `M` means months.

### Additional Gmail server criteria

These are the remaining named values Doodle Mail recognizes in Gmail-style
syntax on a server advertising `X-GM-EXT-1`. Each value below takes the
prefix in its row, for example `has:green-check`. Notmuch doesn't query
Gmail. A folder or tag can stand in only if the corresponding information
has been brought into the local store.

| Criterion | Gmail prefix | Accepted values | Closest Notmuch test |
| --- | --- | --- | --- |
| Location | `in:` | `anywhere`, `archive`, `snoozed`, `inbox`, `sent`, `drafts`, `spam`, `trash`, `scheduled` | `folder:INBOX` or `tag:inbox` depending on layout; no general Gmail location test |
| Inbox category | `category:` | `primary`, `social`, `promotions`, `updates`, `forums`, `reservations`, `purchases` | A corresponding tag, if assigned |
| Label name | `label:` | A label such as `travel` | `tag:travel` if mapped |
| Has or lacks custom labels | `has:` | `userlabels`, `nouserlabels` | No distinction between user and system tags |
| Importance or muted conversation | `is:` | `important`, `muted` | Corresponding tags, if assigned |
| Linked services and documents | `has:` | `youtube`, `drive`, `document`, `spreadsheet`, `presentation` | No service-specific test |
| Colored stars | `has:` | `yellow-star`, `orange-star`, `red-star`, `purple-star`, `blue-star`, `green-star` | `tag:flagged` doesn't distinguish colors |
| Other markers | `has:` | `red-bang`, `orange-guillemet`, `yellow-bang`, `green-check`, `blue-info`, `purple-question` | No built-in marker distinctions |

Even `in:anywhere` doesn't expand Doodle Mail's selected scope. Native
Gmail criteria can't always be mixed directly with client-side ones.
For example, save `label:travel` as **Travel**, then use
`query:Travel ext:pdf` rather than `label:travel ext:pdf`.

### Notmuch S-expression criteria

On builds with `built_with.sexp_queries` enabled, use
`notmuch search --query=sexp '(and (from amy) (tag unread))'`.
This syntax reuses the fields above but adds ways to combine them.

| Criterion | Notmuch S-expression | Doodle Mail comparison |
| --- | --- | --- |
| Match all; test for a nonempty field | `()`; `(subject *)` | Clear the search; no general field-presence operator |
| No tags | `(not (tag *))` | No general tag test; Gmail's `has:nouserlabels` ignores system labels |
| Logical operations | `(and (from amy) (or (tag unread) (tag flagged)) (not (tag replied)))` | `from:amy (is:unread OR is:flagged) NOT is:answered` |
| Range with an open end | `(date 2026-06-01 *)` or `(lastmod 100 *)` | Outlook-style `sent:2026-06-01..`; no revision field |
| Prefix | `(subject (starts-with optim))` | `subject:optim*` |
| Regex | `(subject (rx "^Re:"))`; `regex` is an alias for `rx` | `regex:(subject:"^Re:")` |
| Expand a match to a thread | `(thread (matching (from amy)))` | `thread:(from:amy)` |
| Expand by another field | `(folder (of (id abc@example.org)))` | No query for all folders containing a given message |
| Reuse an infix query | `(query Patches)` or `(infix "tag:unread and from:amy")` | `query:Patches` can use a different saved dialect; no inline dialect switch |
| Embed an S-expression in infix | `sexp:"(not (tag *))"` | None |
| Parameterized saved query | `squery.ByAuthor` defined as `(macro (who) (from ,who))`, invoked as `(ByAuthor amy)` | Saved searches don't take arguments |

`of` and `matching` are synonyms. They use the values of a field on
matching messages to select other messages. The supported fields differ
by modifier:

| Modifier | Supported fields in Notmuch S-expressions |
| --- | --- |
| `of` / `matching` | `attachment`, `folder`, `from`, `is`, `mimetype`, `property`, `subject`, `tag`, `thread`, `to` |
| `regex` / `rx` | `folder`, `from`, `id`, `is`, `mid`, `path`, `property`, `subject`, `tag`, `thread` |
| `starts-with` / `*` | Unqualified terms, custom header fields and all fields in the two rows above; not `body`, `date` or `lastmod` |

## Scope, copies and offline mail

| | Doodle Mail | Notmuch |
| --- | --- | --- |
| Search boundary | Current folder, subfolders, current account or all accounts. `account:work folder:Inbox` narrows the chosen scope. | One database, which can contain several accounts. Use the actual mail layout, such as `folder:work/INBOX` or recursive `path:work/**`, or your own tags. |
| Exclusions | Broader scopes skip Outbox and omit Junk and Trash unless included. The **All**, **Unread** or **Flagged** list filter also applies. | `search.exclude_tags` controls exclusions, often `deleted` and `spam`. Naming an excluded tag explicitly overrides its exclusion. `--exclude=false` disables all tag exclusions. |
| Copies | Each folder membership can match separately and has its own flags. Conversations never cross account boundaries. | Files with the same Message-ID normally represent one message with shared tags. `folder:` matches if any copy is there. Threads can span folders in the database. |
| Local index | SQLite FTS5 narrows the candidates. Doodle Mail checks original values and scans local mail still waiting for indexing. | Xapian searches indexed local mail. A separate tool can synchronize IMAP mail; `notmuch new` incorporates new files. |
| Incomplete data | Doodle Mail can ask IMAP to resolve unknowns. It reports partial coverage rather than treating missing content as a nonmatch. | Queries see the current database. Mail not yet synchronized or indexed won't appear, even if it exists on the server. |

Suppose you read the Inbox copy of a message but leave the Archive copy
unread. In Doodle Mail, `folder:Inbox is:unread` misses it and
`folder:Archive is:unread` finds it. In Notmuch, `folder:INBOX and tag:unread`
and `folder:Archive and tag:unread` either both match that message or
neither does. The tag belongs to the message, not to a particular file.
Even `notmuch search --output=files 'folder:INBOX'` can list the Archive
copy because the folder condition selects the message.

The scope also determines which messages can establish a conversation
match in Doodle Mail. If a `thread:` search can't check a folder even
after asking the IMAP server, Doodle Mail withholds that account's results.
For example, a missing Sent folder could otherwise make
`NOT thread:(from:me)` appear to match a conversation you joined.

**Indexing policy matters.** Notmuch can index selected attachment types
as text with `index.as_text` and can index decrypted content according to
`index.decrypt`. That can expose sensitive text through the index. Doodle Mail's
local body search skips attachments and attached messages, and its indexer
doesn't decrypt mail. `is:signed` and `is:encrypted` check the outer MIME
wrapper, not signature validity or the contents. Notmuch's `tag:signed`
and `tag:encrypted` are tags assigned during indexing.

## Working with results

Doodle Mail provides operator and value suggestions, **Search options**
with a query preview, and **Find messages like this**. Highlights, body
excerpts and matching attachment names show why a result appeared.
Doodle Mail won't download a body just to make an excerpt.

Notmuch can return IDs, files, tags and JSON for scripts. These examples
count threads, count files rather than messages, and list senders with
their occurrence counts:

```sh
notmuch count --output=threads 'tag:unread'
notmuch count --output=files 'folder:INBOX'
notmuch address --output=count 'tag:inbox'
```

## Reusing a search

To keep a list of unread patches, save `ext:(patch OR diff) OR subject:"[PATCH]"`
as **Patches** in Doodle Mail. Use `query:Patches is:unread` in Gmail-style
syntax or `query:Patches read:no` in Outlook-style syntax. Opening the saved
search restores its scope and sort order. Referencing it with `query:` keeps
the current scope and sort order. Pin it as a smart folder for a cache-only
unread count (`+` means partial, `?` means unavailable).

In Notmuch, define a named query and combine it with a tag:

```sh
notmuch config set query.Patches 'attachment:patch or attachment:diff or subject:patch'
notmuch search 'query:Patches and tag:unread'
```

This is a broader text match: `subject:patch` doesn't require brackets.
The Emacs frontend also offers saved searches with counts on its start page.

## Further reading

- Notmuch: [Search terms](https://notmuchmail.org/doc/latest/man7/notmuch-search-terms.html),
  [S-expression queries](https://notmuchmail.org/doc/latest/man7/notmuch-sexp-queries.html)
  and [configuration](https://notmuchmail.org/doc/latest/man1/notmuch-config.html)
- Notmuch results: [search](https://notmuchmail.org/doc/latest/man1/notmuch-search.html),
  [show](https://notmuchmail.org/doc/latest/man1/notmuch-show.html),
  [count](https://notmuchmail.org/doc/latest/man1/notmuch-count.html)
  and [address](https://notmuchmail.org/doc/latest/man1/notmuch-address.html)
- Notmuch behavior: [Duplicate messages](https://notmuchmail.org/faq/),
  [special tags](https://notmuchmail.org/special-tags/),
  [message properties](https://notmuchmail.org/doc/latest/man7/notmuch-properties.html) and
  [Emacs saved searches](https://notmuchmail.org/doc/latest/notmuch-emacs.html#notmuch-hello)
- Google: [Gmail search operators](https://support.google.com/mail/answer/7190?hl=en)
