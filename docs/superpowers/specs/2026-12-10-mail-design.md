# Mail — Design

A native Windows mail app for one Gmail account. Rust core, WinUI 2.8 UI with the smooth resizing of Messages.
Spark's way of managing mail. Flectar Mail's way of rendering HTML: Blitz, in Rust, with no WebView.

## Intent

Devin wants a light, native mail app that is not a web browser in a window. Spark has the best triage model
(smart inbox, Done, pin, snooze, Gatekeeper) but it is Electron and uses ~300 MB. Flectar Mail proves email HTML
can be drawn by a Rust engine (Blitz) with no browser. Messages (D:\messages) proves the WinUI 2.8 XAML Islands
shell gives UWP-quality synced resizing from a plain .NET exe. Mail combines the three.

The user said to work alone, overnight, without questions. Every call below that was not in the request is marked
**(call)**.

## Goals

- Gmail only, signed in with an address and a Google app password. No OAuth.
- Core in Rust: IMAP sync, SMTP send, local store, smart categorization, Gatekeeper, HTML rendering.
- UI in C# with WinUI 2.8 (system XAML in XAML Islands), reusing the Messages windowing layer for synced resize.
- Spark triage: Smart Inbox sections, Done (archive), Pin, Snooze, Gatekeeper (accept or block new senders),
  per-sender category override, VIP (priority) senders.
- Read, reply, reply all, forward, compose new, with plain text and simple HTML.
- Remote images blocked until the user allows them per message (Flectar's privacy default).
- Tested: Rust unit and integration tests (fake IMAP and SMTP servers), FlaUI UI tests against seeded data.

## Non-goals

- Other providers, OAuth, multiple accounts, calendar, contacts UI, teams, AI features.
- Server-side drafts, labels editor, rules, attachments upload in compose (call: attachments can be opened and saved,
  not attached, in v1).
- MSI installer and auto-update (call: Messages has these; add later by porting its `installer/`).

## Anti-goals

- No WebView, no Chromium, no Electron, at any layer.
- No slop: no dead abstraction, no speculative extension points, no comments that restate code. Comments only where
  the reason is not obvious, in ASD-STE100 Simplified Technical English (short sentences, one instruction per
  sentence, active voice, approved words), as Messages already does.

## Research findings

### Spark (Electron, reverse engineered from its bundled agent docs in `resources/agent-skills`)

- Categories: `priority`, `personal` (People), `notification`, `newsletter`, `invitation`.
- Contact actions: change category for a sender, mark sender primary (priority), accept / block sender or domain.
- Message actions: pin, snooze (until date), set aside, archive / mark as done, move to inbox, trash, seen / unseen,
  mark thread as priority, unsubscribe.
- Gatekeeper "explicit mode": mail from new senders is kept out of the Inbox and counted under "New Senders" until
  accepted or blocked.
- Categorization and Gatekeeper run in Spark's cloud. Mail does them locally from headers (call).

### Flectar Mail (Rust, AGPL, open source)

- Renders mail with Blitz (`blitz-html`, `blitz-dom`, `blitz-paint`) and Vello CPU. No script execution.
- Remote images blocked by default.
- No reverse engineering needed. Mail uses the upstream crates, not Flectar's code, so Mail is not bound by AGPL.
- Spike (scratchpad): `HtmlDocument::from_html` → `resolve_at_time_origin` → `blitz_paint::paint_scene` into
  `VelloCpuImageRenderer` gives correct RGBA (premultiplied, transparent background). Content height comes from
  `root_element().final_layout().size.height`. Verified visually.

### Messages (D:\messages)

- .NET 10, `UseUwp`, unpackaged exe, Native AOT, WinUI 2.8 through the `Microsoft.UI.Xaml.2.8` framework package as
  a dynamic dependency. `Windowing/` (XamlHost, XamlWindow, WindowInterop, TitleBarInput, PointerCursor) does the
  resize sync with private user32 / XAML calls. Builds only with Visual Studio MSBuild.
- UI tests: FlaUI drives the real exe with `--test-data-dir`, Debug-only test hooks.

## Approaches considered

1. **Rust cdylib + C# WinUI 2.8 shell over a C ABI with JSON messages (chosen).** One small FFI surface
   (`mail_call(json) -> json`, plus render calls that hand back pixel buffers). Reuses Messages' proven shell as is.
   JSON costs microseconds per call, far below IMAP latency.
2. **Rust core + WinRT component (windows-rs implementing WinRT classes).** Typed, but needs WinMD authoring,
   registration for an unpackaged app, and much more glue. No gain for this size.
3. **All-Rust UI (Slint, like Flectar).** Rejected by the request: the UI must be WinUI 2.8.

## Architecture

```
D:\mail
  Mail.sln
  core\                Rust crate mail-core (cdylib mail_core.dll + rlib for tests)
  src\Mail.App\        C# WinUI 2.8 app (Windowing\ copied from Messages)
  src\Mail.App.UITests\FlaUI tests
  docs\
```

### Rust core modules

| Module | Owns |
|---|---|
| `store` | SQLite (rusqlite, bundled). Messages, threads, senders (category override, VIP, accepted/blocked), local state (snooze until), sync state (uidvalidity, last uid, modseq). |
| `mime` | Parse RFC 822 with `mail-parser`: headers, text, HTML, inline `cid:` parts, attachments list, calendar part. |
| `smart` | Categorize a message and decide Gatekeeper state. Pure functions, heavily tested. |
| `imap` | Gmail IMAP over TLS: sync `[Gmail]/All Mail` with `X-GM-LABELS`, `X-GM-THRID`, `X-GM-MSGID`; actions as label and flag stores. |
| `smtp` | Send with `lettre` to `smtp.gmail.com:465`. |
| `compose` | Build reply / forward / new messages (In-Reply-To, References, quoted body). |
| `render` | Prepare mail HTML (strip scripts, inline cid images, block remote images) and paint it with Blitz to BGRA tiles; hit-test links. |
| `creds` | App password in Windows Credential Manager (`keyring`). |
| `ffi` | The C ABI. JSON in, JSON out. One background sync thread; a callback tells C# that data changed. |

### Sync (call)

- One mailbox: `[Gmail]/All Mail`. Gmail labels give Inbox (`\Inbox`), Sent (`\Sent`), Starred (`\Flagged` flag).
- First sync: newest 1,000 UIDs, full body for the newest 300, headers for the rest; bodies of others load on open.
- Later syncs: new UIDs above last uid; flag and label changes with CONDSTORE `CHANGEDSINCE`. UIDVALIDITY change
  resets the store.
- Every 60 s and on demand. `ponytail:` polling, IDLE when push latency matters.
- Trash: Gmail `\Trash` special-use folder.

### Spark mapping (call)

| Spark | Mail |
|---|---|
| Done / archive | remove `\Inbox` label |
| Pin | Gmail star (`\Flagged`), so it syncs both ways |
| Snooze | local: hidden from Inbox until a time, then back on top and unread |
| Mark as priority (thread) / primary (sender) | local flags in the store |
| Change category for sender | local sender override |
| Gatekeeper | setting, off by default. A sender is new when not accepted, never mailed by the user, and with no earlier mail in the store. Accept: known forever. Block: archived and hidden, now and later. |

Category rules, first match wins: sender override → invitation (`text/calendar` part) → newsletter (`List-Unsubscribe`
or `List-Id` or `Precedence: bulk|list`) → notification (`Auto-Submitted` not `no`, or no-reply style local part,
or `X-Auto-Response-Suppress`) → personal. Priority is a separate flag (VIP sender or priority thread).

### Smart Inbox layout

Sections in order: Pinned, Priority, People (personal and invitations), Notifications, Newsletters. Notifications and
Newsletters show as collapsible groups with a count, as in Spark. Left nav: Smart Inbox, New Senders (when Gatekeeper
is on), Pinned, Snoozed, Sent, Done, Trash, Settings. Search box filters the local store.

### Rendering

- HTML part, or plain text escaped into `<pre style="white-space:pre-wrap">` with linkified URLs.
- Scripts and event attributes removed before parse (Blitz does not run them; this keeps the DOM clean).
- `cid:` images inlined as data URIs. Remote images: off until "Show images", then a net provider loads them.
- Mail draws on a white "paper" card in both themes (call: email HTML assumes white).
- Rust keeps the laid-out document per open message. C# asks for tiles (width × 1024 px) in BGRA premultiplied and
  shows them in a ScrollViewer. On width change the document relays out; the old tiles stretch until the new ones
  arrive, so resize stays smooth.
- Link click: C# sends the point, Rust hit-tests and returns the `href`, C# opens the default browser.

### C# app

- Copy of Messages' `Windowing\`, `Program.cs` single-instance pattern, `XamlHost` dynamic dependency, Mica, title bar.
- No tray, no notifications in v1 (call: add when the app runs in the background).
- `CoreClient` wraps the FFI (LibraryImport, source-generated System.Text.Json for AOT).
- Views: `SignInPage`, `MainWindow` (nav, list, reader), `ComposePane`, `SettingsPage`.
- Debug test hooks: `--test-data-dir` (store path, no network, no Credential Manager).

## Testing

- Rust: unit tests per module; integration tests with a scripted fake IMAP server and a fake SMTP server on
  localhost (plain TCP; TLS is a connection setting); render tests on fixture HTML (height, non-empty pixels, link
  hit-test, cid inlining, remote image blocking).
- UI: FlaUI tests drive Mail.exe on a seeded store: sign-in page shows without data; Smart Inbox sections; open a
  message renders tiles; archive / pin / snooze move the item; Gatekeeper accept; compose opens and validates; window
  resize keeps the reader filled.
- Live Gmail is not tested here: no app password is available. A manual checklist is in the README.

## Left to the builder

Crate versions, exact XAML, exact SQL schema, tile size tuning, keyboard shortcuts (call: Spark's: E archive,
# trash, R reply, Shift+R reply all, F forward, C/N compose, S pin, H snooze, / search, J/K next/previous).
