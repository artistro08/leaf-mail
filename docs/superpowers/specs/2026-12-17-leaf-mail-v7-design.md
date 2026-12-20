# Leaf Mail v7 — Design

## Intent

v6 shipped on 2026-12-17. v7 is the user's next round of 15 items from the Raycast note "Leaf Mail Improvements". Three are rendering bugs with one root cause: USPS Informed Delivery and about a third of the user's HTML mail have an XHTML doctype, and Blitz parses them as XML, which leaves them blank or cut short. The user also asked to learn how Flectar Mail renders mail; v7 adopts five of its ideas, written from scratch (Flectar is AGPL). The rest match Spark: a loading spinner, quoted history rolled up behind "…", a contact card, Left/Right between emails, Esc out of search, three-line new-mail notifications, ellipsis in group rows. Three are list and layout fixes (the list-mode header, the date labels, and rows in true time order), one carries attachments into a forward, and one makes focus rings show only for Tab, the WinUI way.

Source of truth: `.superpowers/sdd/2026-12-17-leaf-mail-v7/user-request.md` (the 15 items verbatim, rulings R1–R15, and the user's item-15 screenshots `user-r15-leafmail.png` and `user-r15-spark.png`). The rulings are decisions; this spec turns them into behavior and adds sub-rulings (R5a, R5b, R7a, R7b, R9a, R12a, R12b, R15a) where the code needed one. Standing v3–v6 rulings still hold.

Copy marked **(Spark copy)** is verbatim from Spark; it is the R14 list, **approved by the user on 2026-12-17**. **(user's words)** is verbatim from the request. Existing strings stay verbatim. **No other new UI text is added.** Where a control would normally get new text (an accessible name, a tooltip), this spec says "flagged" and the control ships without it; the final report lists each flagged string for the user.

References: Spark — `spark-v7-findings.md`; Flectar — `flectar-findings.md`; causes and probes — `bugs-findings.md`; layout and focus research — `ui-findings.md` (all in the v7 sdd folder).

## Requests → rulings → what v6 does → section

| # | Request (short) | Ruling | v6 state (checked in code) | Section |
|---|---|---|---|---|
| 1 | Loading screen when opening an email | R1 | Reader blank until `thread` returns; paper blank until `render_open` returns | Reader loading and header |
| 2, 6 | USPS Informed Delivery doesn't load / shows nothing | R2 | XHTML doctype → Blitz XML parser → 0 px tall | Rendering |
| 3 | Back, email buttons and text aligned to Back's top, list view only | R3 | Back and actions top 9; subject line box top 15 (`PageEdge.TitleTop`) | Reader loading and header |
| 4 | Forwarded emails' attachments in the attachment list | R4 | Forward drops attachments with the note "Attachments aren't included when you forward."; reader lists only top-level parts | Forward attachments |
| 5 | Previous email content isn't rolled up | R5 | Reader shows all quoted history; roll-up exists only in compose | Quoted history |
| 7 | Render like Flectar Mail | R6 | No doctype fix, floats off, root-box height, no depth/node limit, up to 5 s wait for remote images | Rendering |
| 8 | Contact card on click, like Spark | R7 | None; sender name has the address as a tooltip | Contact card |
| 9 | Left/Right between emails of the list it was opened from | R8 | J/K step on a Thread page; no Left/Right; bundle rows not skipped | List keys |
| 10 | Focus rings still show; turn off the WinUI way | R9 | Any key turns on Keyboard focus (`XamlWindow.RaiseKey`) | Focus rings |
| 11 | Today/Yesterday aligned with the avatars | R10 | Date labels at x 16; avatars at 36/40 | List layout |
| 12 | Esc leaves the search bar | R11 | Esc clears and calls `FocusList`, which fails on a Thread page and races `GoAsync` | List keys |
| 13 | Notifications with email summaries like Spark | R12 | Toast = sender, subject, snippet; filler characters, no fallbacks | Notifications |
| 14 | Ellipsis for cut-off text in groups | R13 | Bundle chips line clipped hard; split sender pushes time out | List layout |
| 15 | Emails in chronological order no matter the group, list and split view | R15, R15a | Rows and bundles already sort by their newest message's `date`, but `date` is the sender's `Date:` header | Row order |

## Rendering (R2, R6)

All in the core. `render_open` stays the only path that feeds Blitz (`service.rs` `render_open`).

### Doctype (R2, R6a)

- `prepare::to_html` ends by: stripping a leading BOM and white space, then any leading `<?xml …?>` and `<!DOCTYPE …>` declarations (case-insensitive, repeated until none is left), then putting `<!DOCTYPE html>\n` first. `plain_to_html` output gets the same prefix.
- Result: Blitz always takes the HTML parser. This also covers `<html xmlns="http://www.w3.org/1999/xhtml">` with no doctype, because the sniff only looks at the start of the input.
- Signatures go through the same path and get the same prefix.

### Floats (R6b)

- `core/Cargo.toml`: `blitz-dom` gets the `floats` feature. Default features stay (svg is used by dark-mode tests).

### Height from content (R6c)

- `RenderedDoc::height_px()` = the maximum of the root box bottom and the lowest bottom edge of any laid-out node or text line that is not `display:none` and not `visibility:hidden`, capped at the current surface cap. Width keeps its v6 rule.
- An absolutely positioned or floated body can no longer give a 0 px mail.

### Limits (R6d)

- After parsing, a document deeper than **96** element levels or with more than **30,000** nodes is dropped, and the message renders as plain text: `mime::plain_text` of the parsed mail through `plain_to_html` (the same `<pre>` path that `prepare` uses when lol_html fails). The reply is a normal document.
- The render thread is started with `thread::Builder::stack_size(16 MiB)`.
- Neither limit changes any mail of the seeded set or the probe set.

### Remote images do not block opening (R6e)

- `render_open` no longer waits for remote images (`REMOTE_BUDGET` and `settle`'s wait go). It replies with the layout it has at once.
- One shared net provider for the renderer (one runtime, not one per document). When fetched images arrive for an open document, the renderer resolves and lays it out again on its thread, then the core emits `{"event": "render_changed", "doc": n, "width": px, "height": px}` (device pixels; one event per settle burst, at most one per 100 ms per document).
- `MailCanvas` on `render_changed` for its doc: takes the new size, drops its tiles and paints the ones in view again. No resize call. An image that arrives after the canvas closed is ignored (the doc is gone).
- Image fetch rules stay v6's: http/https only, the same allowlist and size handling.
- Deferred (ledger, not v7): the sender's dark-mode CSS, table-layout patches, image byte and pixel budgets, link `user@host` refusal, tile caching.

## Reader loading and header (R1, R3)

### Loading spinner (R1)

- **Thread call:** `ReaderPane.Show` starts a 300 ms timer when it sends `ThreadRequest`. If the reply has not come when it fires, a `muxc:ProgressRing` (indeterminate, 46 × 46 epx, AutomationId `ReaderLoading`) shows centered horizontally under the header, with 100 epx above and below it. The reply (or an error) hides it. No text.
- **Body render:** `MailCanvas.Open` does the same on its message's `Paper`: after 300 ms without the `render_open` reply, a 46 epx ring (AutomationId `MailLoading_<id>`) shows centered in the paper's width, 100 epx above and below (the paper is at least 246 epx tall while it shows). `Opened` or `Failed` hides it.
- Errors: unchanged; the ring hides and the existing error bar shows the core's message (for example "Mail is offline."). No new copy.
- Accessible name for the rings: flagged ("Loading"); not added. UIA still names the control type.
- Test hook: `--open-delay <ms>` (app, `EnableTestHooks`) → core `Config.open_delay_ms` (`test-fixtures`), which delays the `thread` and `render_open` replies by that much.

### List-mode thread page header (R3)

- New `PageEdge.BackTop = 9`. On a Thread page in list mode (`ReaderPane._page` and not the narrow "subject under the actions" case), the header's top padding is `BackTop`, so the subject's first line box starts at y 9: the top of `ReaderBack` and of `ThreadActions`.
- `TopBarActions.Padding` top and the `PageBackButtonStyle` top margin read `BackTop` (same value as today: they do not move).
- Split view keeps `PageEdge.TitleTop` (15). The group page header is unchanged.

## Quoted history (R5)

### What counts as history

Shared detection in `mime.rs` (also used by `code_text` / `html_without_quotes`, so compose and one-time codes keep one list):

- HTML: `div.gmail_quote_container`, `div.gmail_quote`, `blockquote[type=cite]`, `div.moz-cite-prefix` + the following `blockquote`; Outlook `#appendonsend`, `#divRplyFwdMsg` and the `hr`/`border-top` divider right before it, and every later sibling of that block inside its parent.
- Plain text: from the first line that starts an "On … wrote:" header (wrapped up to 3 lines, the `code_text` rule), a `>` line, a `-----Original Message-----` line, or an Outlook block of 2+ consecutive lines starting `From:` then `Sent:`/`Date:`/`To:`/`Subject:`; to the end.
- **Forwarded content is never history (R5a):** a candidate block whose text starts (white space ignored) with `---------- Forwarded message`, `Begin forwarded message:` or `-------- Original Message --------` inside `moz-forward-container`, or any Outlook block of a message whose subject starts with `Fw:`, `Fwd:` or `WG:` (case-insensitive), stays visible.

- **Only trailing history hides (R5b):** history hides only when no new text follows it outside history blocks (an inline reply that answers between quotes shows whole), and never when hiding would leave the message with no visible text (a mail that is only a quote shows whole). Such mail gets no "…".

### Core

- `render_open` gains `show_quote: bool` (default `true`, so the signature path and older callers are unchanged). With `false`, `prepare` removes the history blocks. With `true` and history present, `prepare` puts an empty `<div data-leaf-quote-gap style="height:32px"></div>` right before the first history block.
- Reply gains `has_quote: bool` (history found, either way) and `quote_top: number|null` (device px of the gap's top; `null` when `show_quote` is false or no history). `render_resize` replies `quote_top` too.
- Thread JSON: a plain-text message's `text` is the text before the history and a new `quote` field holds the history (`null` when none).

### App (`MessageView`)

- Each expanded message starts with history hidden (`show_quote: false`). Not remembered across opens.
- When `has_quote` or `quote` is set, a frameless button (AutomationId `HistoryButton_<id>`, glyph `E712` "…" in `TextFillColorTertiaryBrush`, hover secondary, 32 × 20 epx, `ToolTip` "History" **(Spark copy)**, accessible name "History") sits under the body and the attachments, at the card's left text edge.
- Click: HTML reopens the canvas with `show_quote: true` (same doc width and scroll position kept); plain text appends the `quote` text in the same `RichTextBlock` style. The "…" button hides. A text button "Hide history" **(Spark copy)** (AutomationId `HideHistory_<id>`, 12 px, SemiBold, `AccentTextFillColorPrimaryBrush`, no frame) shows right above the history: HTML — laid over the canvas at `quote_top` (the 32 px gap); plain text — between the new text and the quote.
- "Hide history" goes back to the hidden state.
- Collapsed card snippets are unchanged.

## Contact card (R7)

### Which rows ship (checked in code)

| Spark row | Leaf Mail feature behind it | Ships |
|---|---|---|
| "Compose an Email" | `OpenCompose("new", …)`; v7 adds a To prefill | Yes |
| "Search Emails from" | v6 search keyword `from:` (`core/src/search.rs`) | Yes |
| Category pick: "People" / "Notifications" / "Newsletters" | `sender` op `set_category` → `personal` / `notification` / `newsletter` (`senders.category_override`) | Yes |
| "Mark as Priority" | `sender` op `set_vip` / `clear_vip` (`senders.vip`; VIP senders go to the Priority section, `store.rs` `priority_thread_or_vip_goes_to_priority_section`) | Yes |
| "Accept Sender" / "Block Sender" | `sender` op `accept` / `block` (Gatekeeper) | Yes, only for a new sender (see below) |
| "Group Emails" | none | No |
| "Show in Primary List" | none | No |
| "Notifications" (per-sender switch) | none | No |
| "Autosummary", "Disable Auto-Drafts" | AI, none | No |

### Core

- New op `sender_card {account, address}` → `{"category": "personal"|"notification"|"newsletter"|"invitation", "vip": bool, "new_sender": bool}`.
  - `category`: the override when set, else the stored category of the newest message from that address, else `personal`.
  - `new_sender`: Gatekeeper is on for the account and the address passes the same rule as the New Senders list (`store.rs` `new_sender`).

### Opening (R7a)

- In an expanded message header, `SenderText` (the sender name; its tooltip is the address) opens the card on a **left click and a right click**. It is the only part of the header that does not collapse the message (as buttons don't). Everywhere else the header keeps v6's click-to-collapse. Leaf Mail shows no separate address line, so the name is the target (R7a). Recipients ("to …") are one joined string and open nothing (non-goal).
- Keyboard: none in v7 (flagged as a gap for the user; Shift+F10 on the header keeps the v6 behavior).

### Card

- A WinUI `Flyout` (AutomationId `ContactCard`), 325 epx wide, `Placement="Bottom"` on `SenderText` (WinUI flips it above when there is no room). Flyout presenter padding 0.
- Top block: padding 20/20/20/16, grid `50 | *`, column gap 8, min height 110.
  - Avatar 50 × 50 circle: the sender's photo (`Photos.Get`) or the initials on the avatar color.
  - Name (`ContactCardName`): only when the sender has a name; 15 px SemiBold, up to 3 lines, selectable.
  - Address (`ContactCardAddress`): 14 px `AccentTextFillColorPrimaryBrush`, followed by a 16 px copy glyph `E8C8`. A click copies the address (`TextMenu.Copy`; test runs record `copied-text.txt`), closes the card and shows the toast "Email copied" **(Spark copy)** (`ShowToast(text)`, no Undo). Tooltip "Copy" (Spark) is flagged, not added.
  - Category (`ContactCardCategory`): a `ComboBox` under the address with "People", "Notifications", "Newsletters" **(Spark copy)**, showing `category` (no selection for `invitation`). A pick runs `set_category`.
- 1 px divider (`DividerStrokeColorDefaultBrush`), then rows (padding 10, row gap 4; each row 32 epx min, a 24 epx glyph column, text 14 px secondary, hover `SubtleFillColorSecondaryBrush`, radius 4):
  - "Compose an Email" **(Spark copy)** (`ContactCardCompose`, glyph `E70F`): opens New message from the message's account with To = the address.
  - "Search Emails from" **(Spark copy)** (`ContactCardSearch`, glyph `E721`, 45 epx min), the address on a second line (12 px, tertiary): sets the search box to `from: <address>` and runs the search.
  - "Mark as Priority" **(Spark copy)** (`ContactCardPriority`, glyph `E735`): a `ToggleSwitch` (no On/Off text) showing `vip`; toggling runs `set_vip` / `clear_vip`.
  - When `new_sender`: "Accept Sender" **(Spark copy)** (`ContactCardAccept`, `SystemFillColorSuccessBrush` text) and "Block Sender" **(Spark copy)** (`ContactCardBlock`, `SystemFillColorCriticalBrush` text): run `accept` / `block` (R7b: same visibility rule as the reader's Gatekeeper preview Accept/Block).
- Sender actions go through the existing sender path (moved from `MailListView.RunSender` to take an account and an address), so they keep their existing undo toasts ("Sender set to Notification", "Sender marked as VIP", …).
- Closes on any row action, the copy, Esc, a click outside, a window resize, or navigation.
- "Contact Card" (Spark's accessible name) is flagged, not added; the Flyout has its AutomationId only.

## Forward attachments (R4)

### Compose

- `compose::prefill` of a Forward lists the original's attachments in a new `Draft.attachments: [{index, name, size, mime}]`; `drops_attachments` and the note `ForwardNote` ("Attachments aren't included when you forward.") are removed.
- `ComposePane` shows them in an attachment list under the body (AutomationId `ComposeAttachments`): one chip per file (`ComposeAttachment_<n>`) with the name, the size in the reader's existing format, and a remove button (glyph `E711`, AutomationId `RemoveAttachment_<n>`; accessible name flagged, not added). Removing one drops it from this forward. No file picker.
- `SendRequest` and `DraftSaveRequest` gain `forward_attachments: [index]` (the kept indexes; empty = none). `compose::message` adds each as an attachment part (`multipart/mixed` around the existing body) with the bytes from `mime::attachment_bytes(source_raw, index)`, its name and MIME type. A source part that is gone gives an `invalid` error with an existing core error string (no new copy).
- Drafts: the draft carries the same parts (so Gmail shows them) and a header `X-Leaf-Forward-Attachments: 0,2` next to `X-Leaf-Forward`; `draft_open` reads it back and the reopened compose shows the same chips.
- Undo send: the kept indexes are part of `ComposeState`, so Undo reopens with the same chips.

### Reader

- `mime::parse` lists attachments by a depth-first walk: a top-level attachment, and for a `message/rfc822` part, the `.eml` entry itself followed by the inner message's attachments (recursively, depth ≤ 3). `index` becomes the walk-order number; `attachment_bytes(raw, index)` and `save_attachment` use the same walk.
- The reader keeps one flat list per message (Spark). The attached message's body is not shown (non-goal).

## List keys (R8, R11)

### Left/Right (R8)

- On a Thread page (list mode), with no modifier and not typing: **Right = next email (as J), Left = previous email (as K)** via `StepPage(+1/-1)`. They walk the list the page was opened from (view, bundle page, search results, label). At the ends nothing happens.
- `MailListView.MoveSelection` skips non-`SummaryItem` rows (bundle rows) also outside X-selection, so J/K/Left/Right never stop on a bundle row.
- Split view: Left/Right unchanged (no binding); the list's Up/Down still move.

### Esc in the search box (R11)

On Esc in `Main.Search` (`OnSearchKeyDown`):

1. Suggestions open → close them (`IsSuggestionListOpen = false`), cancel a pending contacts lookup (`_suggestCall++`). Done.
2. Else the box has text → clear it and stay in the box; the list goes back to the page under search (the same `Search("")` as today). Done.
   > Superseded by the user's ruling R11 (fix wave 1): the clear stays in search. The results stay, and the list goes back only at step 3.
3. Else (empty box) → leave search: focus moves to what shows — the reader's first focusable element on a Thread page, else the selected row or the list, else the nav pane — **after** `GoAsync` finishes.

An email opened from results closes first by the existing Esc → Back when focus is in the reader (unchanged).

## Focus rings (R9)

- `XamlWindow.RaiseKey`: Tab and F6 (with or without Shift) set `InputMode.Keyboard = true`. Any other non-modifier key sets it to `false`. Pointer, pen, touch and title-bar presses set it to `false` (unchanged).
- One `GotFocus` handler on the island content (next to `OnContentGotFocus`) runs on every focus change: when `!InputMode.Keyboard` and the focused element is a `Control` whose `FocusState` is `Keyboard`, it calls `Focus(FocusState.Pointer)` on it. This removes rings from J/K, arrows in native lists and NavigationView, Esc → Back, CommandBar returns and MessageView copies. The `_hostFocus` start gate folds into it.
- `InputMode.Focus` keeps its API (Keyboard only after Tab/F6 now).
- No brush overrides, no `UseSystemFocusVisuals="False"`: Tab still shows rings (R9a, WCAG 2.4.7).

## List layout (R10, R13)

### Date labels on the avatar edge (R10)

- `ListGroup.HeaderInset` = `Thickness(AccountColors.ShowRings ? 20 : 24, 16, 0, 4)`; the date header grid binds its padding to it. The Pinned/Priority block header padding uses the same left value. Date labels, block glyphs, bundle icons and avatars share one left edge (36 with rings, 40 without, from the list island).
- Row times are unchanged (flush right, Spark).

### Ellipsis (R13)

- Bundle row sender line: one `RichTextBlock` (`MaxLines 1`, `NoWrap`, `CharacterEllipsis`, not selectable, AutomationId `BundleSenders_<section>`) filled per row from `BundleItem.Senders`: per chip an `InlineUIContainer` (dot + 16 px avatar/photo, keeps `BundleChipPhoto_<address>`), a `Run` name, a smaller tertiary `Run` count, 12 epx gap. The line ends with "…" at the row edge, as in `user-r15-spark.png`. If the photo AutomationIds don't resolve inside `InlineUIContainer`, the fallback is a panel that hides chips that don't fit and trims the last name (`CharacterEllipsis`); the task reports which.
- Bundle title: `TextTrimming="CharacterEllipsis"`, title and count in a `Grid` (`*`, `Auto`).
- Split row sender: the column becomes `*` (no `MaxWidth`), the name trims with "…", and the time column always shows.

## Row order (R15)

### How rows are ordered today (read from code)

- Core: `store.rs` `list` takes the newest message of each thread (`ROW_NUMBER() … ORDER BY m.date DESC`) and sorts with `list_order` = (section, newest first by `snoozed_until` or `date`). Smart Inbox sections come from `section_of`: Pinned, Priority, People, Notifications, Newsletters.
- App: `MailListView.Cards` puts the Pinned and Priority blocks first, then one timeline of date groups. A Notifications or Newsletters bundle row is one entry dated by its newest member (`BundleItem.Date` = max `Summary.Date`) and sorted with the People rows of its day, newest first. Bundle pages (`DateGroups`) keep the core order, newest first. The split view uses the same groups.
- So the code already orders by "newest email", yet `user-r15-leafmail.png` shows both bundles above Brian Stoll 11:01 AM and Green, Jazmin 10:02 AM, while `user-r15-spark.png` shows them below the same two threads.

### Cause (R15a)

- `messages.date` is the sender's `Date:` header (`sync::save` → `parsed.date`). Spark sorts and shows the time **Gmail received** the mail: the same Green, Jazmin thread shows 10:03 AM in Spark and 10:02 AM in Leaf Mail. Automated senders often stamp a wrong or shifted `Date:` (a time zone error puts it hours ahead), so one notification or newsletter with a late header lifts its whole bundle to the top of Today.
- Fix (R15a): order and show every row by Gmail's received time (IMAP `INTERNALDATE`), as Spark. Cost if wrong: if the screenshot has another cause, the bundles still move only by received time; the task's report says what it saw.

### Change

- `imap.rs` `META` adds `INTERNALDATE`; `Fetched` gains `received: Option<i64>` (Unix seconds). `sync::save` stores `received` in `messages.date`, falling back to the `Date:` header when the server sends none (no schema change).
- Stored rows get their received time once: a sync step fetches `UID FETCH 1:* (UID INTERNALDATE)` per synced mailbox and updates `date` for rows with a known UID, then writes the account setting `received_dates` = `1`. It runs in the background sync like the categorizer pass; failure leaves the setting unset and retries on the next sync.
- Outbox rows (`gm_msgid < 0`) keep their send time; Gmail's copy brings its received time.
- List order rule (unchanged code, now on received time): Pinned block on top (Spark), Priority block next (unchanged, not named by the user), then date groups; inside each date group every row — single emails, threads, the Notifications and Newsletters bundles — newest first by its newest message; a bundle sits where its newest member falls. Bundle pages and every other view list newest first. List mode and split view share this.
- Row times and date labels show the same received time.

## Notifications (R12)

### Cause (read from code)

`Notifier.ShowThread` (`Background/Notifier.cs:357`) already sends three lines: sender (title), subject, `NewMail.Snippet`. The core sets that snippet with `mime::snippet` at save time (`sync.rs` `save`), and new mail is fetched in full, so the snippet exists at notify time. Why the user sees no summary:

1. **Invisible filler.** Marketing and transactional HTML pads its preheader with `&#847;` (U+034F), `&zwnj;` (U+200C), soft hyphens (U+00AD) and similar. `mime::snippet` collapses only `char::is_whitespace`, so the 200-character snippet is mostly filler: the toast's third line shows a few words or looks empty. The same filler fills list snippets.
2. **No fallbacks.** An empty snippet (image-only or attachment-only mail) or empty subject drops the line (`Show` skips empty lines), so the toast has only the sender.
3. Bursts of more than 3 new mails in 10 s give one count toast ("N new emails"), by design (R12a: kept; it is the storm guard; cost if wrong: one constant).

### Fix

- `mime::snippet` removes U+034F, U+00AD, U+180E, U+200B–U+200F, U+2028–U+202E, U+2060–U+2064 and U+FEFF before collapsing white space. Stored snippets are refreshed once: `CATEGORIZER_VERSION` becomes `"3"`, and the existing once-per-version pass also stores the new snippet of every message with a raw body (R12b; no schema change).
- The `new_mail` event gains `attachments: "none"|"images"|"files"` (`images` when every attachment is `image/*`).
- `Notifier.ShowThread` lines: title = sender; line 2 = subject, or "No subject" **(Spark copy)** when empty; line 3 = the snippet, or when it is empty: "Sent you an image" **(Spark copy)** for `images`, "Attachment" **(Spark copy)** for `files`, else no line.
- Not AI. Spark's toast has no AI summary; AI needs Spark's paid cloud (tell the user in the final report).
- Test hook: `--new-mail-kind preheader|image|attachment|nosubject` → `DebugNewMail.kind`, one new message of that shape.

## Data and migration

- No store schema change; `user_version` stays 5. `settings` key `categorizer_version` goes to `"3"` once.
- New op `sender_card`; new event `render_changed`; `render_open` request gains `show_quote`, reply gains `has_quote`, `quote_top`; `render_resize` reply gains `quote_top`; thread JSON message gains `quote`; compose prefill gains `attachments` and loses `drops_attachments`; `send`/`draft_save` gain `forward_attachments`; `new_mail` threads gain `attachments`. Every new or changed JSON type is in the app's source-generated JSON context.
- `messages.date` holds Gmail's received time for new mail; the account `settings` key `received_dates` marks the one-time backfill. Fake IMAP servers in tests send `INTERNALDATE`.
- Core `Config` gains `open_delay_ms` under `test-fixtures`. `DebugNewMail` gains `kind`. New seed `fixtures::seed_v7` (app flag `--seed-v7`).

## Security and privacy

- Forcing the HTML parser only changes how sender markup is parsed; the sanitizer runs before it, unchanged.
- The depth/node limits and the bigger stack stop hostile nesting from aborting the app.
- Forward attachments come only from the user's own stored source message.
- The contact card reads only the user's own store; copy writes only the address the user clicked.
- Notifications never log the snippet; tests read `notifications.jsonl` only.

## Edge cases

- XHTML mail that is really well-formed: parses the same as HTML.
- A deep mail over the limit: shows its plain text; images and links of the HTML are gone for that mail.
- Remote images arriving while the user scrolls: tiles in view repaint; the scroll offset stays (content below grows).
- History toggle while images load: the reopen starts a new doc; the old doc's late `render_changed` is ignored.
- Forward of a message whose body was never fetched: `compose` fetches it as today; the attachments come from that body.
- A forward over Gmail's size limit: SMTP refuses → v6 path puts it in Drafts with the "Couldn't send…" toast.
- Contact card for the user's own address: no Accept/Block (`new_sender` false).
- Left/Right on the last email: nothing. On a page opened from a notification: walks the loaded view (v6).
- Esc in search with suggestions open and text typed: first press closes the list only.
- Tab then J: the ring goes away at J.
- A bundle with one sender whose name is longer than the row: "…" inside the name.

## Tests

Each plan task lists failing tests with assertions. Fixtures are synthetic (`core/tests/fixtures/*.eml`, `fixtures::seed_v7`), never copies of the user's mail.

- Rendering: XHTML doctype + body `<style>` with `<` in a comment → height > 0 and text "Hello there"; xmlns-only variant; floats side by side; absolute-only body height > 0; deep nesting falls back to text without a crash; open returns before a slow remote image, then `render_changed` with a new height.
- Reader: `ReaderLoading` and `MailLoading_<id>` show with `--open-delay 1500`, not with 0; list-mode subject top == `ReaderBack` top; split unchanged.
- History: Gmail, Apple, Outlook, plain-text replies hide history; forwards don't; "…" shows and toggles; "Hide history" sits above the history.
- Contact card: rows, copy toast, compose To, search, category, priority, Accept/Block only for new senders, closes on Esc.
- Forward: chips, remove, sent MIME has the PDF, draft round trip, Undo keeps chips; nested rfc822 PDF listed and saved.
- Keys: Left/Right per scope, skip bundle rows; Esc steps in search, focus leaves the box on every page.
- Rings: no Keyboard focus after J, arrows, Esc → Back, Ctrl+K return; Tab gives a ring.
- List layout: date label left == avatar left; bundle line ends inside the row; split time visible.
- Notifications: preheader filler gone; fallbacks; "No subject".
- Row order: a message whose `Date:` header is 3 h ahead of its `INTERNALDATE` sorts by `INTERNALDATE`; backfill runs once; the Today group of the seeded `user-r15-spark.png` scene lists Brian Stoll 11:01, Green, Jazmin 10:03, Notifications, Newsletters in that order, in list and split view.

## Non-goals

Sender dark-mode CSS, Blitz table patches, image budgets, tile caching (deferred, R6). AI summaries. A file picker in compose. Showing an attached message's body in the reader. Contact cards for recipients or list rows. Keyboard opening of the card. Remembering the history state. Left/Right in split view. Hiding rings for Tab users. Mixing Pinned or Priority rows into the timeline.

## Left to the builder

The exact node walk for content height; how the shared net provider is scheduled on the render thread (within the event rules above); the history gap marker's exact attribute name; the RichTextBlock vs panel choice for R13 (report which); glyphs not named above.
