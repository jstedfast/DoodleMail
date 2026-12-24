# DoodleMail

## Build and test

The desktop app uses Avalonia 12 and runs on Windows and Linux (natively on Wayland, falling back to X11) with the .NET 11 SDK (or newer). Message bodies, the HTML composer and the emoji picker use Avalonia NativeWebView; `Web/HtmlView.cs` owns the native adapter. On Linux it renders WebKitGTK offscreen so Avalonia owns focus and input, and `Web/WebKitGtkKeyboard.cs` delivers keys with the correct shift level. On NixOS, run commands inside `nix-shell` from the repository root, which provides the native libraries Avalonia and WebKitGTK load.

```bash
git submodule update --init --recursive
dotnet build DoodleMail.slnx
dotnet run --project src/DoodleMail.Desktop

tests=tests/DoodleMail.Storage.Tests/DoodleMail.Storage.Tests.csproj
dotnet test $tests
dotnet test $tests --filter 'FullyQualifiedName=DoodleMail.Storage.Tests.OutboxSubmissionTests.FilingFailureRollsBackTheDequeueWithoutResending'
```

MailKit's offline IMAP library and MimeKit build from pinned submodules. To try a different MailKit checkout, pass `-p:MailKitSourceRoot=/path/to/MailKit` to a **project** build. For edits inside either dependency, follow its own `.github\copilot-instructions.md`. The DoodleMail NUnit project also links UI-free desktop code: composer serialization, filing, scheduling and cache behavior can be exercised there without opening a window or using a real mailbox.

## Architecture

- **Local mail:** `LocalStore` and `LocalFolder` expose a SQLite-backed archive through MailKit's store/folder APIs. `Connect("localhost")` establishes a local session, not a network connection. Each archived message has immutable `.eml` bytes and an archive-wide ID; each folder membership has its own UID and flags. A copy shares the bytes, not the read state. Keep both identities distinct from the MIME `Message-Id`.
- **IMAP reading:** `MainWindow` coordinates folder work; `IFolderSource` separates local and IMAP reads from the Avalonia list. Reader operations borrow the authenticated IMAP client through the serialized folder-work queue. `VirtualMessageList` indexes must not perform I/O: page requests load cached summaries first, fetch missing rows, and leave full MIME bodies for the reader. IMAP sequence positions are valid only for the mailbox snapshot they came from.
- **Composition and filing:** `ComposerMessage` serializes with MimeKit; `OutboxDispatcher` starts from a committed Outbox entry, not from the composer window. Persist SMTP acceptance **before** filing. After restart, retry filing for accepted mail, never SMTP; hold an interrupted send with unknown outcome for explicit review. IMAP uses mapped remote Sent/Drafts folders; skip a duplicate Sent append when the server saves its own copy. IMAP drafts stay staged locally until upload succeeds. POP3 uses local folders.
- **Rendering and diagnostics:** `MessageContent` prepares sanitized HTML and MIME resources for the reader's `HtmlView`, which serves them from memory and blocks every other request. Keep embedded resources distinct from external URLs. Preferences live in `settings.json`, profiles and caller-protected credentials in `accounts.db`, and mail in the archive or per-account IMAP cache. Use `ActionTiming` for local performance measurements without logging addresses, subjects or message content. See the README before sharing parser diagnostics: the default launch profile enables developer mode.

## C# and documentation conventions

Follow `.editorconfig`: tabs, block-scoped namespaces and a space before method call/declaration parentheses. Use ordinary constructors on classes, spell out the type in `new` expressions, and put named helpers on the containing type rather than declaring local functions. Prefer `string.Empty` over `""` unless a compile-time constant is required.

Use blank lines to group a method into logical steps. Keep related local declarations together (including `using var`), then leave one blank line before the statements that use them. Keep statements that perform one step adjacent; add a blank line when the purpose changes. For example, `AccountBook.ReadCredential` groups the database and command declarations, separates them from the SQL and parameter setup, then leaves a blank line before executing the query and returning its result.

DoodleMail is intended to showcase MailKit and MimeKit. Document public and internal methods and properties, including those on nested types. Write self-contained documentation for overrides and interface implementations; do not use `<inheritdoc/>`. A developer reading the implementation should not have to open the base declaration to learn its contract. Use remarks to explain stream or client ownership, UID versus index, cache validity, and what survives cancellation or restart. Document each partial type once. Put `<remarks>` immediately after `<summary>`, before parameter, return or value tags. Put the opening and closing `summary`, `remarks` and `exception` tags on their own `///` lines.
