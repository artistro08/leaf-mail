# Leaf Mail v8 — Design

## Intent

v7 shipped on 2026-12-17. v8 is the user's next round of 18 items from the Raycast note "Leaf Mail Improvements". Six are layout fixes that make the window read as one surface: mail paper takes the window's color, one title position for every page, a little more room under the scroll line, rounded hover fills in the Pinned and Priority blocks, avatars that are not cut, and action hover fills that are not cut. Four are scrolling and input fixes: a sideways wheel never scrolls up or down, the wheel over the page title scrolls the list, a right-click keeps the text selection, and no stock "Copy text" popup. Three are reader rendering fixes: wide mail (a Steam receipt) shrinks to fit, Google Voice link buttons paint as buttons, and attachments show Windows file icons and open on click. Two are state fixes: Undo works for every action at any time in the session (not for a send), and a thread marked undone stays in the inbox. One is a new feature: Gmail emoji reactions, sent and shown.

Source of truth: `.superpowers/sdd/2026-12-18-leaf-mail-v8/user-request.md` (the 18 items verbatim, the approved copy, the item 4 decision) and `progress.md` (the "Ruling:" lines). Both are binding. The user's screenshots `user-img10-smart-inbox.png` (Smart Inbox) and `user-img11-notifications.png` (the Notifications page with Back) are the context for items 5 and 6 and show the item 4 offset (title at y≈95 vs y≈118). Standing v3–v7 rulings still hold, except where item 4 supersedes v7 R3's "Back square to the corner" for the vertical position.

Research with file:line causes: `layout-findings.md` (items 1, 2, 4, 5, 6, 9, 15, 16, 17, 18), `behavior-findings.md` (7, 8, 10, 11, 12, 13), `reactions-findings.md` (14), all in the v8 sdd folder. This spec takes the fix each one recommends unless it says otherwise.

**Copy.** Approved by the user on 2026-12-18, verbatim: "Reaction", "More emoji", "{names} reacted with {emoji}", "You", "{emoji}\n\n{your name} reacted to your message.", "You can't react to this message.", "Reaction sent", "Marked as read", "Marked as unread", "Open", "Save…" (with U+2026), "Windows blocked this file from opening. Save it instead.". Existing strings stay verbatim. **No other new UI text is added.** Where a control would need other new text, this spec says **flagged**; the control ships without it and the final report lists it.

## Requests → decision → section

| # | Request (short) | Decision | Section |
|---|---|---|---|
| 1 | Default white/black paper should match the window | Ruling: transparent paper only for mail with no background of its own; old tiles go as new ones land | Mail paper and fit |
| 2 | Sideways scrolling scrolls vertically | Sideways wheel never scrolls up/down; it scrolls an outer sideways scroller or nothing | Wheel |
| 3 | Gatekeeper needs avatar images too | New-sender cards show the sender photo, as rows do | Avatars and blocks |
| 4 | Smart Inbox and group page titles at different heights | Approved: titles at the Smart Inbox/Pinned position; Back moves up beside them | Page top |
| 5 | More space under the scroll line | List top padding 4 → 8 | Page top |
| 6 | Steam email cut off at small widths | Ruling: shrink to fit the reader width, floor 50%, then scroll sideways | Mail paper and fit |
| 7 | Undo all the time, except send | Ruling: every action has Undo; Ctrl+Z/Z undoes the last action at any time in the session | Undo |
| 8 | Marked undone shows in inbox at once | Ruling: sync skips label/flag writes for messages with a waiting change | Undo |
| 9 | Some avatars cut off | Logos fit inside the circle | Avatars and blocks |
| 10 | Right-click on selection shows "copy text" popup | Ruling: `SelectionFlyout` null | Reader text and attachments |
| 11 | Right-click clears the selection | Ruling: right-click never clears the selection | Reader text and attachments |
| 12 | Google Voice buttons don't show right | Ruling: `MAIL_CSS` inline-block for padded/colored links; dark mode keeps light text on saturated backgrounds | Link buttons |
| 13 | Click opens attachment; right-click Save to a folder | Ruling: click opens a temp copy with Mark of the Web; right-click "Open" / "Save…" | Reader text and attachments |
| 14 | Gmail reactions | Ruling: reactions fold into their parent everywhere (thread, list preview, count) | Reactions |
| 15 | Pinned/Priority nested rows need a rounded top | Hover/selection fill gets its own 8 px radius | Avatars and blocks |
| 16 | Wheel over the title scrolls the list | Header forwards the wheel to the list | Wheel |
| 17 | Real Windows file icons for attachments | Shell icon by extension | Reader text and attachments |
| 18 | Hover state for email actions is cut off | Action row spans two rows; Back/actions at `BarTop` | Page top |

> Item 3 note: no findings file covers it; the cause was read from code for this spec (`MailListView.xaml:1203-1209`: the card's `PersonPicture` binds only `Initials`).

## Mail paper and fit (items 1, 6)

### Transparent default paper (item 1)

- Core `RenderedDoc` (`render.rs:833-840` `Doc::paper`): when the mail has no paper of its own (`own_paper` is unset), the paper is **none**. `tile` then writes the Vello pixels as they are: premultiplied BGRA from `[px[2], px[1], px[0], px[3]]`, alpha kept. The `paper` string in every reply (`render_open`, `render_resize`, signature render) is `""`.
- Mail that is dark by itself (`own_paper`) keeps its opaque paper and today's blend. Backgrounds the mail sets on `body`, tables or blocks still paint, because Blitz paints the document's own backgrounds.
- Dark mode keeps `dark::map` for text and explicit backgrounds (an explicit white block still maps to #262626). `dark::paper()` is used only for `own_paper` mail.
- `MailCanvas.ShowPaper`: `""` → `Colors.Transparent` (today an unparsable value becomes White). `MessageView.ShowColors` and the Compose signature preview take it from there with no other change.
- **Ghost guard:** `MailCanvas` keeps the old tile layer under the new one during a resize. With transparent tiles, it removes the old layer as soon as the first new tile in view is drawn (a brief blank band, never double text). `MailScroll_<id>` ItemStatus `layers:N` (exists) reports it.
- Selection rectangles are an overlay and do not change.

### Shrink to fit (item 6)

- After layout at width `w` DIP, when `content_width > w + 1`: `fit = clamp(w / content_width, 0.5, 1)`; lay out **once** more with the same device width and `scale * fit`, and keep `self.scale = scale * fit`. The CSS width becomes `w / fit`. No second pass.
- All hit, selection, link and paint conversions already divide by `self.scale` and stay correct.
- `RenderedDoc::content_width` reports DIP (`width_px / outer scale`), so the canvas sees a fitted mail as exactly `w` wide and shows no sideways scroll.
- Below the floor (`content_width > 2w`), the mail lays out at `scale * 0.5` and the rest scrolls sideways in `MailScroll_<id>` as today.
- `render_resize` runs the same rule, so a fitted mail refits as the window changes.
- The "content is never scaled" comments (`render.rs:203`, `MailCanvas.cs:27-30`) are updated to this rule.
- A Steam-like receipt fixture (synthetic, a 640 px fixed table) is added: `core/tests/fixtures/receipt_wide.eml`.

## Link buttons (item 12)

- `MAIL_CSS` (`render.rs:60`) gains `a[style*="padding"], a[style*="background"] { display: inline-block; }`. It is a UA rule, so an author `display` wins. With a `ponytail:` note: a colored link inside running text no longer wraps; the upgrade path is to make Blitz's `draw_inline_backgrounds` paint padding and radius.
- Dark mode (`DarkScene::draw_glyphs`): text keeps its **original** color when its nearest ancestor with an opaque background has an original OKLCH chroma > 0.08 and original lightness < 0.7. Plain text still maps. Result: white on Google blue stays white on the mapped blue.
- `prepare.rs` is unchanged (inline `style` already survives).

## Page top (items 4, 5, 18)

### One title position (item 4, approved)

Every page uses the Smart Inbox position. Back and the window actions move up to `BarTop`; the left and right edges from v7 stay.

- `PageEdge`: Back's top becomes `BarTop` (9). The horizontal corner gap stays 28 (`Avatar - 8`) under a new name `BackInset`; `BackTop` and `TitleBesideBack` are deleted. Every use is renamed (`MailListView.xaml.cs:2153`, `MainWindow.xaml.cs:987-989`, `ReaderPane.xaml.cs:209-211`, `App.xaml:53-54`) and the class doc says Back is no longer square to the corner (v8 item 4).
- `App.xaml` `PageBackButtonStyle` margin `28,9,0,0`.
- `MailListView.ShowHeaderMargin`: top is always `TitleTop - 4` (the title's first line box starts at 15 on every page). The left stays `AfterBack` with Back, `Avatar` without.
- `MainWindow`: `TopBarActions.Padding` top is always `BarTop`; right stays 28 (`BackInset`).
- `ReaderPane`: a list-mode Thread page puts the subject at `TitleTop` (centered on Back, as the split subject is on the action row); the narrow "under" layout uses `BarTop + 47`.
- Result: the title, subtitle and first line of every page sit at the same y; the 32 px Back (9–41) is centered on the title's first line (15–35).

### Space under the scroll line (item 5)

- "Scroll line" is the 1 px `ScrollEdge.List` divider shown when the list is scrolled.
- `MailListView.xaml.cs:2166` `List.Padding` top 4 → 8. The Gatekeeper strip, the Pinned block and a bundle page's first date header all start 16 under the line (was 12). The line stays 12 under the header.

### Action hover not cut (item 18)

- `MainWindow.xaml` `TopBarActions` gets `Grid.RowSpan="2"`, so its hover and pressed fills are never clipped by the 56 px row 0, whatever its padding. With item 4 the row needs 53 px anyway.
- Other action rows were checked and are not clipped (`layout-findings.md` item 18).

## Wheel (items 2, 16)

### Sideways input never scrolls vertically (item 2)

- `HorizontalScroll.OnWheel` (the implicit-style hook on every `ScrollViewer`, `App.xaml:62-64`) gains a branch before its current test. A wheel is **sideways** when `IsHorizontalMouseWheel`, or Shift is held with a normal wheel.
  - This scroller can scroll sideways (`ScrollableWidth > 0` and `HorizontalScrollMode != Disabled`): return, the system scrolls it sideways.
  - Else: `e.Handled = true`; the nearest outer scroller that can scroll sideways (`OuterSideways`, the horizontal twin of `Outer`) gets `ChangeView(HorizontalOffset + delta * PixelsPerDelta, null, null, true)` (positive delta = right); with none, nothing moves.
- Covers the list, the reader, Settings, sign-in, the command bar, Compose, `MailScroll_<id>` and `AttachmentScroller`. Precision touchpads arrive as the same event in an island; the user checks the touchpad by hand once (final report).

### Wheel over the title (item 16)

- `ListRoot` gets `Background="Transparent"` (hit-testable) and a `PointerWheelChanged` handler: sideways input is ignored (item 2); a vertical wheel scrolls the list's `ScrollViewer` and is handled. Wheels over the list never bubble here.
- One shared step: `internal static void HorizontalScroll.ScrollUpDown(ScrollViewer viewer, int delta)` (moved out of `OnWheel`, same `PixelsPerDelta` and clamp) is used by both.
- The reader `Header` (`ReaderPane.xaml:29`) does the same, forwarding to `Scroller`.

## Avatars and blocks (items 3, 9, 15)

### Photos on new-sender cards (item 3)

- Cause: the Gatekeeper strip card (`MailListView.xaml:1203-1209`) is a `muxc:PersonPicture` with `Initials` only; `NewSenderItem` never asks `Photos`. Rows of the New Senders view already ask (`SummaryItem.RequestPhoto`, no new-sender guard), so asking from the card sends no new lookups.
- `NewSenderItem` implements `INotifyPropertyChanged`, asks `Photos.Get(Account, Address, ready)` once when its card is realized and `Photos.Release` when it is dropped (as `SummaryItem.RequestPhoto`/`ReleasePhoto`), and exposes `Photo` (`FrameworkElement?` from `Photos.Avatar(image, logo, 40)`).
- The card shows the photo element over the initials when `Photo` is set. AutomationId `GkAvatar_<account>_<id>`, ItemStatus "Photo" or "Initials" (as row avatars).

### Logos fit the circle (item 9)

- Core `photos.rs`: a hit from the site-icon step is cached as `<name>.logo.img` / `<name>.logo.svg`; `Photos::reply` adds `"logo": true` for those. Other sources are unchanged.
- App: one helper `Photos.Avatar(ImageSource source, bool logo, double size) -> FrameworkElement` used at all four sites (`SummaryItem.cs:281`, `:720`, `MessageView.xaml.cs:133`, `ContactCard.cs:202`).
  - Photo (square bitmap, not logo): today's circle with `ImageBrush Stretch=UniformToFill`.
  - Logo, or any bitmap with `PixelWidth != PixelHeight`: a white (`#FFFFFF`, both themes) circle of `size`, holding a centered square of `size * 0.7` filled with `ImageBrush Stretch=Uniform` (a square of 70% fits wholly inside the circle).
  - SVGs set only `RasterizePixelWidth`, so their natural aspect stays.
- The ring and column sizes stay (they fit; `layout-findings.md` item 9).

### Rounded hover fill in blocks (item 15)

- The four block styles (`PinnedItemStyle`, `PriorityItemStyle`, `*EndItemStyle`) get a `Template`: a `Grid` with a `Border` (Background and CornerRadius from the container: the block tint and block corners) under a `ListViewItemPresenter` with `CornerRadius="8"`, `RevealBackground=Transparent`, `PointerOverBackground` / `SelectedBackground` from the style.
- Hover and selection fills of every block row now have 8 px rounded corners; the tint keeps square joins between rows and rounded outer block corners.
- `PresenterOf` finds the presenter by walking `VisualTreeHelper` children with `GetValue`, no type test of the template root (AOT rule).
- Plain rows keep the stock template.

## Undo (items 7, 8)

### Every action has Undo (item 7)

- `MailListView.ActionText`: `"mark_read" => "Marked as read"`, `"mark_unread" => "Marked as unread"`. This gives a toast and Undo to the top bar, U, row hover, command bar and the notification "Mark as read". `UndoTests.MarkUnreadShowsNoToast` is replaced.
- Opening a thread still marks it read with no toast (by design, Spark).

### Undo at any time in the session (item 7)

**App (`MainWindow`):**
- The toast still hides after 3 s (and at the 4.5 s deadline). Hiding no longer clears `_undoTokens`. The tokens of the last action stay until a new action replaces them or the app closes.
- Z, the "Undo" shortcut and the "Undo" command list entry test `_undoTokens.Count > 0` only (not toast visibility).
- **Send is the exception:** a send toast (and a reaction toast, see Reactions) clears its tokens when its hold ends, as today. After that, Z does nothing.
- `ShowToast` with an expired window keeps the tokens of a non-send action.
- Failures use the existing copy ("Can't undo anymore.", "Undid only part of it. …").

**Core:**
- Tokens of `action`, `move`, `sweep` and `sender` live `UNDO_SESSION` = 24 h (`service.keep_undo`); `Shared::touch` keeps keys for `UNDO_SESSION` too, so the "a later action changed the same values" rule still holds. Send tokens keep `hold + UNDO_SLACK`. `ponytail:` 24 h stands for "the session"; the app drops older tokens.
- `Account::undo(undo)`:
  1. **Fast path (unchanged):** every pending change of the snapshot still waits → `Store::undo` restores and deletes them.
  2. **Late path (new):** some pending change is due, taken by a flush, or gone. In one transaction:
     a. delete the snapshot's pending rows still in the queue and not taken;
     b. read the current value of each snapshot field (`Store::current(snapshot)`), then restore the snapshot (`Store::undo_late`: like `undo` without the "waiting" check; a restored `Location` or `Trashed` sets `uid = 0`, as `move_mailbox` does, until the change's reply gives the new UID);
     c. when step a deleted fewer rows than the snapshot had, queue the **inverse changes** below, due now (no defer). They get higher ids, so the flush runs them after the original (`take_pending` orders by id).
  3. A message of the snapshot still moving (`uid = 0` before the undo and needed for a UID change) → refuse with the existing "This message is still moving. Try again in a moment.".
- **Inverse changes** (derived from the snapshot, per message, only where the current value differs from the snapshot value):

| Snapshot field | Before → now | Inverse server change |
|---|---|---|
| `Label("\\Inbox")` | on → off | `Uids(uids, MoveToInbox)` |
| `Label("\\Inbox")` | off → on | `Uids(uids, Archive)` |
| `Flag("\\Seen")` | on → off / off → on | `Uids(uids, MarkRead)` / `Uids(uids, MarkUnread)` |
| `Flag("\\Flagged")` | on → off / off → on | `Uids(uids, Pin)` / `Uids(uids, Unpin)` |
| `Trashed` | none → set | **new** `Untrash(msgids, inbox)`, `inbox` = the snapshot's `\Inbox` |
| `Location` | `all` → `spam` | `NotSpam(msgids, inbox)` (gains the `inbox` flag) |
| `Location` | `spam` → `all` | `ReportSpam(msgids)` |
| user label (`labels`) | off → on | **new** `RemoveLabel(uids, label)` |
| `Label("\\Trash")`, `Snooze`, thread priority, senders | — | none (local only, or covered by `Trashed`) |

  The `\Inbox` row is skipped for a message whose `Trashed` or `Location` row applies (that change sets the inbox itself).
- New server changes:
  - `ServerChange::Untrash(Vec<u64>, bool)`, store name `"untrash"`, the bool in the queue's `address` column as `"inbox"` / `"done"`. `Imap::untrash(msgids, inbox) -> Result<Vec<(u64, u32)>>`: in the Trash folder find each Gmail id, `UID MOVE` to `INBOX`, then find the All Mail UIDs by Gmail id; when `!inbox`, archive them. A Gmail id not found in Trash counts as done.
  - `ServerChange::NotSpam(Vec<u64>, bool)`: existing queue rows have `address` NULL and mean `inbox = true`. When `!inbox`, archive the new All Mail UIDs after the move.
  - `ServerChange::RemoveLabel(Vec<u32>, String)`, store name `"remove_label"`, label in `address`. `Imap::remove_label(uids, label)` = `-X-GM-LABELS (<label>)` (same encoding as `add_label`).
- Inverses that need no new op (sweep = archive, accept + done, read/unread, pin, priority, snooze, VIP, category) fall out of the table.
- A change made on Gmail elsewhere after the action is overwritten by a late undo for the fields of the snapshot. Accepted: the user asked for "all the time".

### Marked undone stays in the inbox (item 8)

- `Store::waiting_ids() -> Result<(HashSet<u32>, HashSet<u64>)>`: the UIDs (`uids_json`) and Gmail ids (`msgids_json`) of every row in `pending` except `send`.
- `sync::run` skips `set_labels` / `set_flags` for a change whose UID or Gmail id is waiting. The local state wins until the change is sent; then the message's modseq moves past the stored one and the next sync reads it again (self-heals).
- `tick` already flushes before `sync::run`, so only still-deferred changes are protected.

## Reader text and attachments (items 10, 11, 13, 17)

### No stock text popup (item 10)

- `MessageView.ShowPlainText`: `PlainText.SelectionFlyout = null` next to `ContextFlyout = null`. Same for the selectable `TextBlock`s in `ContactCard.cs:132` and Compose `SignatureText` (`ComposePane.xaml:442`): `SelectionFlyout = null`.
- Leaf Mail has no "Copy text" string. If the popup still shows after this, it is from Windows (text actions / Click to Do) or another app; the task checks the popup's process in a Debug run (Inspect/FlaUI) and reports it.

### Right-click keeps the selection (item 11)

- `MailCanvas.OnContextRequested`: no `keep` test and no `ClearSelection()`; `canCopy` = `HasSelection`.
- `MessageView.OnPlainTextContextRequested`: no `ClearSelection()`; `canCopy` = `PlainText.SelectedText.Length > 0`.
- The menu stays `TextMenu` ("Copy", "Select all"; "Open link", "Copy link" over a link). A right press still never starts a selection.

### Click opens, right-click saves (item 13)

- **Click:** `OpenAsync(attachment)`:
  - Folder `Path.Combine(Path.GetTempPath(), "Leaf Mail", "Attachments", $"{account}-{messageId}-{index}")`, file = folder + the same sanitized name `Save` uses. Never under `%LOCALAPPDATA%\Mail`.
  - The existing core `save_attachment` writes it (with Mark of the Web, `ZoneId=3`). No new core op.
  - `Launcher.LaunchFileAsync(await StorageFile.GetFileFromPathAsync(path))`, as `GoogleSignIn.OpenHelpAsync`. When it returns false (blocked type, no app): `_showError("Windows blocked this file from opening. Save it instead.")`.
  - Test runs (`EnableTestHooks`): write the path to `opened-file.txt` in the test data dir and skip the launch (as `opened-link.txt`).
  - Startup: delete subfolders of `%TEMP%\Leaf Mail\Attachments` older than 24 h, best effort (skip files in use).
- **Right-click:** `chip.ContextFlyout` = a `MenuFlyout` from `MailListView.MenuItem`: "Open" (`MenuOpenAttachment`) → `OpenAsync`; "Save…" (`MenuSaveAttachment`) → the existing `Save` (picker, `InitializeWithWindow`).
- Chip text: the tooltip becomes "Open" (approved). The accessible name becomes `"{name}, {size}"` (the existing "Select to save." is now wrong and is dropped). **Flagged:** "Select to open." and "Open {name}" would match the old pattern but are not approved.

### Windows file icons (item 17)

- New `src/Mail.App/Views/FileIcons.cs`, `internal static ImageSource? FileIcons.For(string fileName, int sizeEpx, double scale)`: `SHGetFileInfoW(".ext", FILE_ATTRIBUTE_NORMAL, …, SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES)` (no file touched), HICON → 32-bpp BGRA via `GetIconInfo` + `GetDIBits` (or `DrawIconEx` into a DIB section) → premultiplied `WriteableBitmap`, as `MailCanvas` fills one. `DestroyIcon`/`DeleteObject` every handle. Cache by `(extension lowercased, pixel size)`. UI thread only.
- `LibraryImport`s go in `Background/BackgroundInterop.cs` (next to `DestroyIcon`); `SHFILEINFOW` is blittable (`fixed char`).
- Reader chips: a 20 epx `Image` (AutomationId `AttachmentIcon_<index>`); Compose chips: 16 epx. `null` (no extension, failed call) keeps today's glyph.
- No `IShellItemImageFactory` (needs a real file and COM).

## Reactions (item 14)

### Format (Google "Email reactions")

A reaction is a mail whose MIME tree holds a non-attachment `text/vnd.google.email-reaction+json` part with `{"version":1,"emoji":"…"}`; `In-Reply-To` names the reacted-to message. Leaf Mail sends `multipart/alternative` = `text/plain`, the reaction part, `text/html`.

### Core: parse

- `mime::Parsed` gains `reaction: Option<String>`. `parse` sets it from the first part with that content type when its JSON has `version` == integer 1 and `emoji` a non-empty string with no ASCII letters or digits (`ponytail:` not a full TR51 check; add `unicode-segmentation` with a one-grapheme check if bad reactions pass). Malformed → `None` (the mail is ordinary mail).
- **Stray attachment fix:** the reaction part is never listed in `attachments` (any mail, valid or not), so `has_attachments` and the reader's chip list leave it out.
- `pub fn mime::can_react(p: &Parsed, me: &str, mine: usize) -> bool`: false when `headers.list_id || headers.list_post`; more than 20 distinct addresses in To + Cc; `me` in neither To nor Cc; `reply_to` set and different from `from_address`; `mine >= 20`. Admin off, alias and client-side encryption are not detectable over IMAP; Gmail handles those.

### Core: fold everywhere (ruling)

- New `Category::Reaction` (stored `"reaction"`). `smart::categorize` returns it **first** (before a sender override) when `p.reaction.is_some() && p.in_reply_to.is_some()`. `CATEGORIZER_VERSION` → `"4"`, so the once-per-version pass re-parses stored mail and marks old reactions. No schema change.
- **List** (`Store::list_where`): a reaction row is left out when its thread has a non-reaction message in the same mailbox:
  `AND NOT (m.category = 'reaction' AND EXISTS (SELECT 1 FROM messages p WHERE p.gm_thrid = m.gm_thrid AND p.mailbox = m.mailbox AND p.category <> 'reaction' AND NOT <draft p>))`.
  So the row's sender, subject, snippet, date and unread dot come from the newest real message; a reaction never moves a thread up. A thread that is only reactions still lists (as mail).
- **Count:** the thread count subquery adds `AND x.category <> 'reaction'`, with `MAX(1, …)`.
- `unread_inbox_threads` leaves out reaction rows the same way, so a reaction does not make a thread unread or keep a notification.
- `new_mail` uses `list_where`, so a reaction raises no new-mail notification.
- `Store::sender_card` skips reaction rows when it reads "the newest message from that address".
- The sender's own sent reaction is an outbox row saved through `sync::save`, so it is categorized `reaction` and folded the same way.

### Core: thread JSON

- `Account::thread()` already parses every message. After that: map `message_id → message`; a message with `reaction` whose `in_reply_to` is in that map is **not** listed as a message; it is added to the parent's `"reactions": [{"emoji", "from_name", "from_address", "mine"}]` (`mine` = from the account's own address). A reaction whose parent is not in the thread stays a normal message (Google's rule).
- Each message gains `"can_react": mime::can_react(parsed, own_address, mine_count)` where `mine_count` = own reactions on it.

### Core: send

- `compose::Outgoing` gains `reaction: Option<String>`; `message()` builds `multipart/alternative` of `SinglePart::plain(text)`, the reaction `SinglePart` (`text/vnd.google.email-reaction+json; charset=utf-8`, body `{"version":1,"emoji":…}` from `serde_json::json!`), `SinglePart::html(html)`.
- `SendRequest` gains `#[serde(default)] reaction: Option<String>`; `message_of` copies it.
- New request `React { account: u32, id: MessageId, emoji: String }` (op `"react"`) → `Account::react(id, &emoji) -> Result<(Undo, Duration)>`:
  1. `self.original(Some(id))`; `mime::can_react` false → `Error::Invalid("You can't react to this message.")`.
  2. To/Cc/Subject from `compose::prefill(ComposeKind::ReplyAll, Some(&orig), self.email())`; `reply_to_id: Some(id)` (gives `In-Reply-To` and `References`).
  3. Body: text `"{emoji}\n\n{your name} reacted to your message."` (`your name` = the account's display name, else its address); html = `compose::to_html` of the same text.
  4. The existing `send()`: outbox row, undo-send hold, SMTP. Reply like `send`: `{"undo": token, "hold_ms": …}`, token kept `hold + UNDO_SLACK`. Gmail removes a reaction only by Undo Send, so this matches.

### App UI

- `CoreModels.cs`: `internal sealed record Reaction(string Emoji, string FromName, string FromAddress, bool Mine)`; `ThreadMessage` gains `IReadOnlyList<Reaction>? Reactions = null, bool CanReact = false`; `ReactRequest(uint Account, long Id, string Emoji)` with reply `SendReply` (existing undo + hold shape). All in the JSON context.
- `MessageView.xaml`: a row under `AttachmentScroller`, above `HistoryButton`, at the card's text edge:
  - `ReactionList_<id>`: one chip per emoji (grouped, in first-seen order): a `Button` with the emoji and the count (count only when > 1), AutomationId `Reaction_<id>_<n>`. Tooltip and accessible name: "{names} reacted with {emoji}", names joined with ", ", "You" first for your own. Your own chip uses the accent-tinted style.
  - The reaction button `ReactButton_<id>`: a `Button` with glyph `E76E` (Emoji2), tooltip and accessible name "Reaction". Visible only when `CanReact` and the reader is not in Trash, Spam or a Gatekeeper preview (`ReaderPane.ReplyId != null`).
- Reaction flyout (`ReactionFlyout`): 6 emoji buttons (`ReactionPick_<n>`; accessible name = the emoji), the user's most used first (counts in `app.json` `reaction_counts`), filled to 6 from the starter set 👍 ❤️ 😂 😮 😢 🎉; then a text button "More emoji" (`ReactionMore`) that focuses a hidden `TextBox` (`ReactionInput`) and opens the Windows emoji panel (`CoreInputView.GetForCurrentView().TryShow(CoreInputViewKind.Emoji)`; in the island this can fail, then send Win+. with `SendInput` while the box has focus). The first grapheme typed into `ReactionInput` sends that emoji.
- Clicking a chip of someone else's emoji sends that emoji. Clicking your own chip while its hold runs runs Undo; after the hold it does nothing.
- `MessageView.ReactRequested` (`Action<long, string>`) → `ReaderPane`: `CoreClient.CallAsync<SendReply>(new ReactRequest(ReplyAccount, id, emoji))`, then the toast "Reaction sent" with Undo for the hold (no countdown ring, no compose reopen; tokens cleared when the hold ends, like a send), then reload the thread so the chip shows. A core error shows in the existing error bar ("You can't react to this message.").

## Data and migration

- No schema change: `user_version` stays 5. `categorizer_version` → `"4"` once. `messages.category` may hold `"reaction"`.
- Queue: new store names `untrash`, `remove_label`; `not_spam` reads its `address` column (`NULL`/`"inbox"` = inbox, `"done"` = archive).
- New op `react`; `send` gains `reaction`; thread JSON messages gain `reactions`, `can_react`; photo replies gain `logo`; render replies may carry `paper: ""`. Every new or changed JSON type is in the source-generated context.
- `app.json` gains `reaction_counts` (emoji → count).
- Temp files live only under `%TEMP%\Leaf Mail\Attachments`.
- New seed `fixtures::seed_v8` (app flag `--seed-v8`): a reaction thread (two people, one own reaction, one orphan reaction, one malformed), the wide receipt, link-button mail A/B/C, a mail with `.pdf`, `.docx`, `.zzz` attachments.

## Security and privacy

- Opened attachments carry Mark of the Web and live in `%TEMP%`; Windows' own policy blocks dangerous types; the app never runs a file itself.
- Reactions go only to the people already on the thread (reply-all of the parent), only when `can_react`.
- Late undo sends only label, flag and folder changes the user's own action made.
- Never log tokens, mail text, reaction emoji or attachment names.

## Edge cases

- Transparent paper + mail with only a `<table bgcolor>`: the table paints; the margins show the card.
- A fitted mail that the user widens: refits toward 1.0, never above.
- Undo after the app restarts: no tokens, nothing happens (session only).
- Undo of a Trash after Gmail emptied it: the Gmail id is not in Trash; the store copy comes back locally and the next sync removes it (the existing tombstone rule).
- Undone while a sync runs: the inverse changes are waiting, so item 8's skip protects them.
- Reaction to a message whose parent was deleted: shows as a normal message.
- A thread whose parent is archived and a reaction arrives in the inbox: the thread does not come back to the inbox (folded). Flagged in "Open".
- Attachment with no extension: generic shell icon; opening uses Windows' "pick an app" handling or the blocked message.

## Tests

Each plan task lists failing tests with assertions. Fixtures are synthetic (`core/tests/fixtures/*.eml`, `fixtures::seed_v8`). UI tests that check pointer behavior use the real mouse.

## Non-goals

Reaction notifications. Removing a reaction after its hold. An in-flyout emoji search grid. "Save to Downloads", "Copy" for attachments. Undo across app restarts. Undo for a send after its hold. Touchpad gestures the island does not report as wheel events.

## Left to the builder

The exact DIB conversion calls for icons; the hidden-box mechanics of "More emoji" within the rule above; the OKLCH helper for the dark-text rule; the per-tile "first new tile in view" test for the ghost guard; glyphs not named above.

## Open

1. **Reaction on an archived thread** (edge cases): folding means it does not bring the thread back to the inbox. Gmail's behavior is undocumented.
2. **Attachment chip copy:** "Select to open." / "Open {name}" are flagged, not added.
